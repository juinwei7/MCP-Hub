"""
連下游改成背景做之後的行為(Spec 010)。

跑法:./.venv/bin/python -m unittest tests.test_live_status -v

直接在事件迴圈裡呼叫 API 函式,不經過 TestClient:TestClient 每個請求開一個自己的
事件迴圈、請求結束就收掉,背景的連線 task 會跟著被取消,測不到「做完之後」。
下游用假的 fetch_tools 代替(要多慢、回什麼、丟什麼都由測試決定),只有逾時那一條
用真的 socket,確認真的 MCP client 卡住時也收得回來。
"""
import asyncio
import threading
import time
import types
import unittest

from tests._env import DB_PATH as _TMP_DB  # noqa: F401  必須在 import gateway 之前

import httpx  # noqa: E402

from gateway import api, auth, hub, store, web  # noqa: E402


def setUpModule():
    store.init_db()


def _tools(n):
    return [types.SimpleNamespace(name=f"t{i}", description=f"第 {i} 個", inputSchema={})
            for i in range(n)]


class LiveStatusTest(unittest.IsolatedAsyncioTestCase):
    """每個測試自己決定假下游的行為,並收集這段時間推出去的事件。"""

    async def asyncSetUp(self):
        self._real_fetch = hub.fetch_tools
        self._real_timeout = hub.PROBE_TIMEOUT
        self.events = asyncio.Queue(maxsize=200)
        api._subscribers.add(self.events)
        self.calls = 0

    async def asyncTearDown(self):
        api._subscribers.discard(self.events)
        for task in list(api._probes.values()):
            task.cancel()
        await asyncio.gather(*api._probes.values(), return_exceptions=True)
        hub.fetch_tools = self._real_fetch
        hub.PROBE_TIMEOUT = self._real_timeout

    def fake(self, n=0, delay=0.0, error=None):
        async def fetch(server):
            self.calls += 1
            await asyncio.sleep(delay)
            if error:
                raise error
            return _tools(n)
        hub.fetch_tools = fetch

    def mkserver(self, slug, **kw):
        store.add_server(slug, slug, kw.get("base_url", "http://example.invalid/mcp"),
                         "none", None, "http", "", "[]", "{}")
        if kw.get("enabled") is False:
            store.set_server_enabled(slug, False)
        self.addCleanup(store.delete_server, slug)

    async def add(self, name, **payload):
        out = await api.add_server({"name": name, "base_url": "http://example.invalid/mcp", **payload})
        self.addCleanup(store.delete_server, out["slug"])
        return out

    async def settle(self, slug):
        task = api._probes.get(slug)
        if task is not None:
            await asyncio.wait_for(asyncio.shield(task), 5)

    def drain(self, slug=None):
        out = []
        while not self.events.empty():
            event, data = self.events.get_nowait()
            if event == "server_status" and (slug is None or data["slug"] == slug):
                out.append(data)
        return out


# ── A. 新增 / 編輯立刻回應 ────────────────────────────────
class TestAddAndUpdate(LiveStatusTest):
    async def test_add_returns_checking_immediately(self):
        self.fake(n=3, delay=5)
        started = time.monotonic()
        out = await self.add("Slow One")
        self.assertLess(time.monotonic() - started, 0.5, "新增不該等下游")
        self.assertEqual(out["status"], "checking")
        self.assertEqual(out["status_detail"], "連線中…")
        self.assertEqual(store.get_server(out["slug"])["status"], "checking")

    async def test_add_finishes_in_background_with_tool_count(self):
        self.fake(n=3)
        out = await self.add("Fine One")
        await self.settle(out["slug"])
        srv = store.get_server(out["slug"])
        self.assertEqual(srv["status"], "ok")
        self.assertEqual(srv["status_detail"], "3 個工具")
        self.assertEqual(store.count_tools(out["slug"]), 3)

    async def test_add_publishes_checking_then_result(self):
        self.fake(n=2)
        out = await self.add("Evented")
        await self.settle(out["slug"])
        events = self.drain(out["slug"])
        self.assertEqual([e["status"] for e in events], ["checking", "ok"])
        self.assertTrue(all(e["reason"] == "added" for e in events))
        self.assertEqual(events[-1]["tool_count"], 2)
        self.assertEqual(events[-1]["name"], "Evented")   # 提示「已新增「X」」要用

    async def test_unreachable_records_legible_reason_and_add_still_succeeds(self):
        out = await self.add("Nobody Home", base_url="http://127.0.0.1:1/mcp")
        self.assertEqual(out["status"], "checking")     # 新增本身成功
        await self.settle(out["slug"])
        srv = store.get_server(out["slug"])
        self.assertEqual(srv["status"], "error")
        self.assertTrue(srv["status_detail"].strip())
        self.assertNotIn("TaskGroup", srv["status_detail"])
        self.assertEqual(self.drain(out["slug"])[-1]["status"], "error")

    async def test_timeout_does_not_fail_add(self):
        hub.PROBE_TIMEOUT = 0.2
        self.fake(n=1, delay=5)
        started = time.monotonic()
        out = await self.add("Too Slow")
        self.assertEqual(out["status"], "checking")
        await self.settle(out["slug"])
        self.assertLess(time.monotonic() - started, 3, "逾時要準時收回來")
        srv = store.get_server(out["slug"])
        self.assertEqual(srv["status"], "error")
        self.assertIn("秒內沒有回應", srv["status_detail"])
        self.assertIsNotNone(store.get_server(out["slug"]), "逾時不能讓下游消失")

    async def test_update_returns_checking_and_reprobes(self):
        self.mkserver("editme")
        self.fake(n=4)
        out = await api.update_server("editme", {"name": "改過了"})
        self.assertEqual(out["status"], "checking")
        await self.settle("editme")
        self.assertEqual(store.get_server("editme")["status_detail"], "4 個工具")
        events = self.drain("editme")
        self.assertEqual(events[-1]["reason"], "updated")
        self.assertEqual(events[-1]["name"], "改過了")


# ── B. 同一台只留最新的連線 ───────────────────────────────
class TestSupersede(LiveStatusTest):
    async def test_newer_probe_wins(self):
        self.mkserver("twice")

        async def fetch(server):
            self.calls += 1
            if self.calls == 1:
                await asyncio.sleep(5)    # 第一次很慢,會被第二次取代
                return _tools(1)
            return _tools(7)
        hub.fetch_tools = fetch

        first = api._start_probe("twice", "check")
        await asyncio.sleep(0.05)
        await api.check_server("twice")
        await self.settle("twice")
        await asyncio.gather(first, return_exceptions=True)
        self.assertTrue(first.cancelled())
        self.assertEqual(store.get_server("twice")["status_detail"], "7 個工具")
        self.assertEqual(store.count_tools("twice"), 7)

    async def test_delete_cancels_probe_without_orphan_tools(self):
        self.fake(n=5, delay=0.3)
        out = await self.add("Short Lived")
        task = api._probes[out["slug"]]
        await api.delete_server(out["slug"])
        await asyncio.gather(task, return_exceptions=True)
        self.assertIsNone(store.get_server(out["slug"]))
        self.assertEqual(store.count_tools(out["slug"]), 0)


# ── C. 檢查、重抓、全部檢查、開關 ─────────────────────────
class TestOtherProbes(LiveStatusTest):
    async def test_check_and_refresh_acknowledge_with_labels(self):
        self.mkserver("labels")
        self.fake(n=1, delay=5)
        out = await api.check_server("labels")
        self.assertEqual((out["status"], out["detail"]), ("checking", "連線中…"))
        self.assertIn("tool_count", out)   # 舊的 client 解碼要用到的鍵都還在
        out = await api.refresh_server("labels")
        self.assertEqual((out["status"], out["detail"]), ("checking", "抓工具中…"))

    async def test_refresh_reports_through_status_not_502(self):
        self.mkserver("refreshme")
        self.fake(error=RuntimeError("壞掉了"))
        await api.refresh_server("refreshme")
        await self.settle("refreshme")
        srv = store.get_server("refreshme")
        self.assertEqual((srv["status"], srv["status_detail"]), ("error", "壞掉了"))
        self.assertEqual(self.drain("refreshme")[-1]["reason"], "refresh")

    async def test_check_all_marks_every_enabled_server_at_once(self):
        for s in list(store.list_servers()):   # 別的測試留下的不算
            store.set_server_enabled(s["slug"], False)
            self.addCleanup(store.set_server_enabled, s["slug"], bool(s["enabled"]))
        self.mkserver("ca_a")
        self.mkserver("ca_b")
        self.mkserver("ca_off", enabled=False)
        self.fake(n=2, delay=0.2)
        out = await api.check_all()
        self.assertEqual(out, {"checked": 2})
        self.assertEqual(store.get_server("ca_a")["status"], "checking")
        self.assertEqual(store.get_server("ca_b")["status"], "checking")
        self.assertEqual(store.get_server("ca_off")["status"], "unknown")
        await self.settle("ca_a")
        await self.settle("ca_b")
        self.assertEqual(store.get_server("ca_a")["status"], "ok")
        reasons = {e["reason"] for e in self.drain() if e["slug"] in ("ca_a", "ca_b")}
        self.assertEqual(reasons, {"check_all"})

    async def test_turning_on_connects_turning_off_does_not(self):
        self.mkserver("switchy", enabled=False)
        self.fake(n=3)
        out = await api.set_enabled("switchy", {"enabled": True})
        self.assertEqual(out["status"], "checking")
        await self.settle("switchy")
        self.assertEqual(store.get_server("switchy")["status"], "ok")
        self.drain()
        out = await api.set_enabled("switchy", {"enabled": False})
        self.assertEqual(out["status"], "ok")
        self.assertNotIn("switchy", api._probes)


# ── D. 背景健康檢查不蓋掉正在連的 ─────────────────────────
class TestHealthLoop(LiveStatusTest):
    async def test_skips_server_being_connected(self):
        self.mkserver("busy")
        store.set_server_status("busy", "checking", "連線中…")
        self.fake(n=1)
        await web._health_check("busy")
        self.assertEqual(self.calls, 0)
        self.assertEqual(store.get_server("busy")["status"], "checking")

    async def test_stale_result_is_dropped_if_edit_started_meanwhile(self):
        self.mkserver("raced")

        async def fetch(server):
            store.set_server_status("raced", "checking", "連線中…")   # 檢查途中有人按了編輯
            return _tools(9)
        hub.fetch_tools = fetch
        await web._health_check("raced")
        self.assertEqual(store.get_server("raced")["status"], "checking")
        self.assertEqual(store.count_tools("raced"), 0)
        self.assertEqual(self.drain("raced"), [])

    async def test_health_events_say_health(self):
        self.mkserver("healthy")
        self.fake(n=2)
        await web._health_check("healthy")
        self.assertEqual(self.drain("healthy")[-1]["reason"], "health")

    async def test_restart_clears_leftover_checking(self):
        self.mkserver("leftover")
        store.set_server_status("leftover", "checking", "連線中…")
        store.reset_checking()
        self.assertEqual(store.get_server("leftover")["status"], "unknown")


# ── E. 真的 MCP client 卡住時也收得回來 ──────────────────
class TestRealTimeout(unittest.IsolatedAsyncioTestCase):
    async def test_silent_server_times_out_on_schedule(self):
        """接受連線、讀請求,但永遠不回 —— 「連得上但不回應」的下游。"""
        held = []

        async def swallow(reader, writer):
            held.append(writer)
            await reader.read(65536)
            await asyncio.sleep(30)

        server = await asyncio.start_server(swallow, "127.0.0.1", 0)
        port = server.sockets[0].getsockname()[1]
        try:
            srv = {"slug": "silent", "transport": "http", "auth_type": "none",
                   "base_url": f"http://127.0.0.1:{port}/mcp"}
            started = time.monotonic()
            status, detail, tools = await hub.check_server(srv, timeout=0.5)
            self.assertLess(time.monotonic() - started, 4)
            self.assertEqual(status, "error")
            self.assertIn("0.5 秒內沒有回應", detail)
            self.assertIsNone(tools)
        finally:
            for w in held:
                w.close()
            server.close()


# ── F. 事件要準時送出 ─────────────────────────────────────
class TestPublishAcrossThreads(unittest.TestCase):
    def test_publish_from_worker_thread_wakes_subscriber(self):
        """
        同步端點跑在執行緒池,從那裡 publish 時,等在 /events 的那頭要馬上醒來。

        跟真的後端一樣:訂閱者的事件迴圈在一個執行緒,publish 從另一個執行緒來。
        以前直接 put_nowait:不是執行緒安全的,等的那頭不會被叫醒,要等迴圈剛好
        有別的事(這裡是 1 秒的逾時)才收到。
        """
        loop = asyncio.new_event_loop()
        waiting = threading.Event()
        got = {}

        async def subscriber():
            q = asyncio.Queue(maxsize=10)
            api._loops[q] = asyncio.get_running_loop()
            api._subscribers.add(q)
            try:
                waiting.set()
                started = time.monotonic()
                got["item"] = await asyncio.wait_for(q.get(), 1)
                got["after"] = time.monotonic() - started
            except asyncio.TimeoutError:
                pass
            finally:
                api._subscribers.discard(q)
                api._loops.pop(q, None)

        runner = threading.Thread(target=loop.run_until_complete, args=(subscriber(),))
        runner.start()
        try:
            self.assertTrue(waiting.wait(2))
            time.sleep(0.05)   # 讓它真的停在 q.get() 上
            api.publish("server_changed", {"slug": "x"})
            runner.join(3)
        finally:
            loop.call_soon_threadsafe(lambda: None)
            runner.join(3)
            loop.close()
        self.assertEqual(got.get("item"), ("server_changed", {"slug": "x"}))
        self.assertLess(got["after"], 0.5, "事件等到逾時才被收到")


# ── G. OAuth:回呼到了之後那一列要動、做完要抓工具 ────────
class TestOAuthCompletion(LiveStatusTest):
    """授權伺服器、瀏覽器都換成假的,只留 Hub 自己的流程。"""

    async def asyncSetUp(self):
        await super().asyncSetUp()
        self._real = (auth.provider_for, auth.persist_discovered_metadata, hub._http_session)
        self.list_tools_error = None
        self.already_authorized = False
        handlers = {}

        async def provider_for(server, redirect_handler=None, callback_handler=None):
            handlers["redirect"], handlers["callback"] = redirect_handler, callback_handler
            return types.SimpleNamespace()

        test = self

        class _Session:
            async def list_tools(self):
                if test.list_tools_error:
                    raise test.list_tools_error
                return types.SimpleNamespace(tools=_tools(6))

        from contextlib import asynccontextmanager

        @asynccontextmanager
        async def session(url, headers=None, auth=None):
            if not test.already_authorized:
                state = "st-" + url.rsplit("/", 1)[-1]
                await handlers["redirect"]("https://auth.example/authorize?state=" + state)
                await handlers["callback"]()
            yield _Session()

        auth.provider_for = provider_for
        auth.persist_discovered_metadata = lambda slug, provider: None
        hub._http_session = session

    async def asyncTearDown(self):
        auth.provider_for, auth.persist_discovered_metadata, hub._http_session = self._real
        await super().asyncTearDown()

    async def next_status(self, slug, status):
        while True:
            event, data = await asyncio.wait_for(self.events.get(), 3)
            if event == "server_status" and data["slug"] == slug and data["status"] == status:
                return data

    async def test_callback_marks_checking_then_caches_tools(self):
        self.mkserver("oauth_ok", base_url="http://x/oauth_ok")
        out = await api.oauth_start("oauth_ok")
        self.assertTrue(out["authorization_url"].startswith("https://auth.example/"))
        self.assertNotEqual(store.get_server("oauth_ok")["status"], "checking",
                            "使用者還在瀏覽器,不該寫「連線中」")
        await auth.ConsoleOAuthFlow.resolve_callback("the-code", "st-oauth_ok")
        checking = await self.next_status("oauth_ok", "checking")
        self.assertEqual((checking["reason"], checking["detail"]), ("oauth", "授權完成,連線中…"))
        done = await self.next_status("oauth_ok", "ok")
        self.assertEqual((done["reason"], done["tool_count"]), ("oauth", 6))
        self.assertEqual(store.count_tools("oauth_ok"), 6)

    async def test_failure_after_callback_is_written_on_the_row(self):
        self.mkserver("oauth_bad", base_url="http://x/oauth_bad")
        self.list_tools_error = RuntimeError("invalid_grant")
        await api.oauth_start("oauth_bad")
        await auth.ConsoleOAuthFlow.resolve_callback("the-code", "st-oauth_bad")
        failed = await self.next_status("oauth_bad", "error")
        self.assertEqual(failed["reason"], "oauth")
        self.assertEqual(store.get_server("oauth_bad")["status_detail"], "授權失敗:invalid_grant")

    async def test_already_authorized_is_success_not_502(self):
        self.mkserver("oauth_done", base_url="http://x/oauth_done")
        self.already_authorized = True
        out = await api.oauth_start("oauth_done")
        self.assertEqual(out, {"authorization_url": ""})
        self.assertEqual(store.get_server("oauth_done")["status"], "ok")


# ── H. 錯誤原因看得懂 ─────────────────────────────────────
class TestLegibleHttpErrors(unittest.TestCase):
    def _err(self, code):
        req = httpx.Request("POST", "http://example.invalid/mcp")
        return httpx.HTTPStatusError("x", request=req, response=httpx.Response(code, request=req))

    def test_401_says_key_is_wrong(self):
        self.assertEqual(hub.exception_details(self._err(401)), "401 未授權:金鑰不對或沒有給")

    def test_wrapped_in_task_group_still_legible(self):
        group = BaseExceptionGroup("unhandled errors in a TaskGroup", [self._err(404)])
        self.assertIn("404", hub.exception_details(group))
        self.assertNotIn("developer.mozilla.org", hub.exception_details(group))

    def test_server_errors_keep_the_code(self):
        self.assertEqual(hub.exception_details(self._err(503)), "503 下游自己出錯了")


if __name__ == "__main__":
    unittest.main()
