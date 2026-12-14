"""
JSON API —— 給原生 client(macOS / Windows app)用的介面。

職責只有三件事:驗證請求、把 HTTP 參數轉成既有函式的呼叫、把結果序列化成 JSON。
**不含任何業務邏輯** —— 一律呼叫 store / hub / auth 既有的函式,與網頁管理台走同一條路。
設計決策見本檔各段註解。

與網頁管理台掛在同一個 FastAPI app、同一個 port,原因有二:
  1. OAuth 的 redirect_uri 綁在 8765,而 callback 由 web.py 提供;拆成兩個程序會把
     授權流程切開(ConsoleOAuthFlow 的 state 表是行程內的字典,跨程序找不到)。
  2. 原生 app 只需監督一個子程序。

沒設 MCP_HUB_API_TOKEN 就等於不開放 API(回 503),但網頁管理台不受影響。
"""

import asyncio
import hmac
import json

from fastapi import APIRouter, Body, Depends, HTTPException, Request, Response

from gateway import store, hub, auth
from gateway.config import API_TOKEN, DB_PATH


def _fail(status, code, message):
    """統一的錯誤形狀:code 給程式判斷(穩定),message 給人看(可變動)。"""
    raise HTTPException(status_code=status, detail={"error": code, "message": message})


def install_error_handler(app):
    """
    把 API 的錯誤攤平成 {"error", "message"},不要 FastAPI 預設的 {"detail": {...}} 巢狀。

    只處理 detail 是我們自己那個形狀的情況,其餘一律交回預設行為 —— 不能影響
    網頁管理台既有的錯誤處理。
    """
    from fastapi.exception_handlers import http_exception_handler
    from fastapi.responses import JSONResponse

    @app.exception_handler(HTTPException)
    async def _flatten(request, exc):
        detail = exc.detail
        if isinstance(detail, dict) and "error" in detail:
            return JSONResponse(status_code=exc.status_code, content=detail)
        return await http_exception_handler(request, exc)


async def require_token(request: Request):
    """
    驗證每個 API 請求。

    既有管理台沒有登入,只靠綁定 127.0.0.1 —— 那在「只有瀏覽器會連」的前提下勉強成立,
    但 API 的呼叫者是程式,同機任何程序都打得到。這裡不延續那個弱點。
    """
    if not API_TOKEN:
        _fail(503, "api_disabled", "未設定 MCP_HUB_API_TOKEN,API 未開放。")
    supplied = request.headers.get("authorization", "")
    prefix = "bearer "
    if not supplied.lower().startswith(prefix):
        _fail(401, "unauthorized", "缺少 Authorization: Bearer <token>。")
    # 常數時間比對:計時側通道是零成本就能避免的問題。
    if not hmac.compare_digest(supplied[len(prefix):], API_TOKEN):
        _fail(401, "unauthorized", "token 不正確。")


# 兩個 router:health 免驗證(app 要靠它判斷子程序起來沒),其餘一律驗證。
# 由 web.py 分別掛上,不互相巢狀 —— 巢狀會讓前綴變成 /api/v1/api/v1。
router = APIRouter(prefix="/api/v1")
guarded = APIRouter(prefix="/api/v1", dependencies=[Depends(require_token)])


# ── 啟動前檢查 ────────────────────────────────────────────
OAUTH_PORT = 8765   # auth.py 把 {BASE_URL}/oauth/callback 註冊成 OAuth redirect_uri


def preflight(host, port):
    """
    啟動前檢查 port,回傳 (ok, message)。

    port 不能隨便換:授權伺服器會把 client_id 綁在註冊時的 redirect_uri 上,而那個
    URL 是從 port 推導出來的。換 port 等於所有 OAuth 下游的動態註冊全部失效,
    使用者每次開 app 都要重新授權一次 —— 所以寧可明確失敗,也不要默默改用別的 port。
    """
    import socket

    if port != OAUTH_PORT:
        return True, (f"警告:目前使用 port {port},非預設的 {OAUTH_PORT}。"
                      f"OAuth 下游的 redirect_uri 綁在 port 上,換 port 會讓既有授權失效,"
                      f"需要重新授權。")
    with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as s:
        # 必須跟 uvicorn 一樣設 SO_REUSEADDR。少了它,剛重啟過的 port 會因為舊 socket
        # 還在 TIME_WAIT 而綁不上 —— 檢查比實際伺服器更嚴格,就會擋掉本來能啟動的情況。
        s.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        try:
            s.bind((host, port))
        except OSError as e:
            return False, (f"port {port} 無法綁定({e})。可能已有另一個 MCP Hub 在執行,"
                           f"或被其他程式佔用。請先關閉它 —— 這裡不會自動改用其他 port,"
                           f"因為那會讓 OAuth 授權失效。")
    return True, ""


# ── 序列化 ────────────────────────────────────────────────
# store 回傳的 server dict 帶著「已解密的」bearer_token 與 env,
# 直接序列化就會把密鑰送出去。一律白名單輸出,只回報有無設定。
def _server_out(row, tool_count=None):
    out = {
        "slug": row["slug"],
        "name": row["name"],
        "base_url": row["base_url"],
        "transport": row.get("transport") or "http",
        "auth_type": row["auth_type"],
        "enabled": bool(row["enabled"]),
        "status": row.get("status") or "unknown",
        "status_detail": row.get("status_detail") or "",
        "checked_at": row.get("checked_at") or "",
        "created_at": row["created_at"],
        "command": row.get("command") or "",
        "args": _loads(row.get("args"), []),
        "has_token": bool(row.get("bearer_token")),
        "has_env": bool(_loads(row.get("env"), {})),
    }
    if tool_count is not None:
        out["tool_count"] = tool_count
    return out


def _tool_out(row):
    return {
        "name": row["name"],
        "description": row["description"] or "",
        "desc_override": row.get("desc_override") or "",
        "input_schema": _loads(row.get("input_schema"), None),
        "enabled": bool(row["enabled"]),
        "needs_confirm": bool(row["needs_confirm"]),
    }


def _log_out(row):
    return {
        "id": row["id"],
        "time": row["time"],
        "server_slug": row["server_slug"] or "",
        "tool": row["tool"] or "",
        "arguments": _loads(row.get("arguments"), None),
        "status": row["status"],
        "duration_ms": row["duration_ms"],
        "error": row["error"] or "",
    }


def _action_out(row):
    # list_actions 的 result 是原始 JSON 字串,get_action 的已解析 —— 這裡統一。
    result = row.get("result")
    return {
        "id": row["id"],
        "tool": row["tool"],
        "arguments": row["arguments"] if isinstance(row["arguments"], (dict, list)) else _loads(row["arguments"], None),
        "status": row["status"],
        "result": result if isinstance(result, (dict, list)) else _loads(result, None),
        "created_at": row["created_at"],
        "decided_at": row.get("decided_at") or "",
    }


def _loads(raw, fallback):
    if not raw:
        return fallback
    if isinstance(raw, (dict, list)):
        return raw
    try:
        return json.loads(raw)
    except Exception:
        return fallback


def _get_server_or_404(slug):
    srv = store.get_server(slug)
    if srv is None:
        _fail(404, "server_not_found", f"找不到下游 {slug}。")
    return srv


def _json_field(raw, kind, field):
    """stdio 的 args / env 必須是合法 JSON,且型別要對。錯了就明講,不要默默吞掉。"""
    if raw is None:
        return None
    if isinstance(raw, kind):
        return json.dumps(raw, ensure_ascii=False)
    _fail(400, "invalid_json", f"{field} 必須是 {'陣列' if kind is list else '物件'}。")


# ── 健康檢查(免驗證)────────────────────────────────────
# app 要靠這個判斷子程序何時可以接受請求,而那時它還不確定 token 是否被接受。
# 回應刻意不含任何敏感資訊。
@router.get("/health")
def health():
    return {
        "ready": True,
        "db_path": str(DB_PATH),
        "api_enabled": bool(API_TOKEN),
    }


# ── 總開關 ────────────────────────────────────────────────
# 暫停是 Hub 層級的,不動每台下游的啟用狀態 —— 恢復時才知道本來哪幾台是開的。
@guarded.get("/paused")
def get_paused():
    return {"paused": store.is_paused()}


@guarded.put("/paused")
def put_paused(body: dict = Body(...)):
    paused = bool(body.get("paused"))
    store.set_paused(paused)
    publish("paused_changed", {"paused": paused})
    return {"paused": paused}


# ── 下游 ──────────────────────────────────────────────────
@guarded.get("/servers")
def list_servers():
    return [_server_out(s, store.count_tools(s["slug"])) for s in store.list_servers()]


# 字面路徑要宣告在 /servers/{slug} 之前,避免被當成 slug 吃掉。
@guarded.post("/servers/check-all", status_code=202)
async def check_all():
    """
    每台啟用的下游都標成 checking、各自在背景連,立刻回應。

    以前是全部連完才回 —— 最慢的那台決定整個請求多久,而 app 的請求 15 秒就放棄,
    於是「全部檢查」常常以錯誤收場,其實檢查都做完了。現在每台一完成就推自己的
    server_status,畫面一列一列更新。
    """
    servers = [s for s in store.list_servers() if s["enabled"]]
    for srv in servers:
        _start_probe(srv["slug"], "check_all")
    return {"checked": len(servers)}


@guarded.post("/servers", status_code=201)
async def add_server(payload: dict):
    name = (payload.get("name") or "").strip()
    if not name:
        _fail(400, "invalid_request", "name 不可為空。")

    base = store.slugify(payload.get("slug") or name)
    existing = {s["slug"] for s in store.list_servers()}
    if payload.get("slug") and base in existing:
        _fail(409, "slug_conflict", f"slug {base} 已存在。")
    slug, i = base, 2
    while slug in existing:
        slug, i = f"{base}_{i}", i + 1

    transport = payload.get("transport") or "http"
    args_json = _json_field(payload.get("args"), list, "args") or "[]"
    env_json = _json_field(payload.get("env"), dict, "env") or "{}"

    store.add_server(
        slug, name, (payload.get("base_url") or "").strip(),
        payload.get("auth_type") or "none", payload.get("bearer_token") or None,
        transport, (payload.get("command") or "").strip(), args_json, env_json,
    )
    # 存好就回,連線在背景。以前在這裡等連完:下游慢或連不上時,app 的請求先逾時、
    # 顯示「新增失敗」,但下游其實已經存了 —— 再按一次就多出一台 _2。
    _start_probe(slug, "added")
    return _server_out(store.get_server(slug), store.count_tools(slug))


@guarded.get("/servers/{slug}")
def get_server(slug: str):
    srv = _get_server_or_404(slug)
    out = _server_out(srv, store.count_tools(slug))
    out["tools"] = [_tool_out(t) for t in store.list_cached_tools(slug)]
    return out


@guarded.patch("/servers/{slug}")
async def update_server(slug: str, payload: dict):
    srv = _get_server_or_404(slug)

    def pick(key, current):
        return current if key not in payload else payload[key]

    # bearer_token 省略代表「不動」,不是「清空」—— 編輯表單不該意外清掉密鑰。
    token = srv["bearer_token"] if "bearer_token" not in payload else (payload["bearer_token"] or None)
    args_json = _json_field(payload.get("args"), list, "args") or (srv.get("args") or "[]")
    env_json = _json_field(payload.get("env"), dict, "env") or (srv.get("env") or "{}")

    store.update_server(
        slug, pick("name", srv["name"]), (pick("base_url", srv["base_url"]) or "").strip(),
        pick("auth_type", srv["auth_type"]), token,
        pick("transport", srv.get("transport") or "http"),
        (pick("command", srv.get("command") or "") or "").strip(), args_json, env_json,
    )
    _start_probe(slug, "updated")
    return _server_out(store.get_server(slug), store.count_tools(slug))


# 用到 _start_probe 的端點一律是 async def:背景 task 要建在事件迴圈上,而同步的
# 端點(def)是 FastAPI 丟到執行緒池跑的,那裡沒有事件迴圈。
@guarded.delete("/servers/{slug}", status_code=204)
async def delete_server(slug: str):
    _get_server_or_404(slug)
    _cancel_probe(slug)
    store.delete_server(slug)
    publish("server_changed", {"slug": slug, "deleted": True})


@guarded.patch("/servers/{slug}/enabled")
async def set_enabled(slug: str, payload: dict):
    srv = _get_server_or_404(slug)
    if "enabled" not in payload:
        _fail(400, "invalid_request", "必須提供 enabled。")
    # 明確值而非 toggle:兩個 client 同時 toggle 會互相抵銷。
    enabled = bool(payload["enabled"])
    store.set_server_enabled(slug, enabled)
    publish("server_changed", {"slug": slug})
    # 打開就是「要開始用它了」,當場連一次 —— 不然那一列顯示的是停用前(可能是
    # 很久以前)的狀態,要等下一輪健康檢查才知道現在通不通。
    if enabled and not srv["enabled"]:
        _start_probe(slug, "enabled")
    return _server_out(store.get_server(slug), store.count_tools(slug))


@guarded.post("/servers/{slug}/check", status_code=202)
async def check_server(slug: str):
    _get_server_or_404(slug)
    _start_probe(slug, "check")
    return _probe_ack(slug)


@guarded.post("/servers/{slug}/refresh", status_code=202)
async def refresh_server(slug: str):
    _get_server_or_404(slug)
    _start_probe(slug, "refresh", "抓工具中…")
    return _probe_ack(slug)


def _probe_ack(slug):
    """檢查 / 重抓的回應。保留原本的鍵,舊的 client 解碼不會壞,只是拿到的是 checking。"""
    srv = store.get_server(slug)
    return {"status": srv["status"], "detail": srv["status_detail"] or "",
            "tool_count": store.count_tools(slug)}


# ── 背景連下游 ────────────────────────────────────────────
# 新增、編輯、檢查、重抓、全部檢查、打開開關都走這裡:先標成 checking 並推事件,
# 端點立刻回應;連線在背景做完再推一次結果。畫面靠事件即時更新,不必等輪詢。
CHECKING = "checking"
_probes = {}   # slug → 正在連它的 asyncio.Task;同一台同時只留最新的一個


def _start_probe(slug, reason, label="連線中…"):
    """標成 checking、推事件、開背景 task。回傳那個 task(測試用來等它做完)。"""
    _cancel_probe(slug)   # 編輯後舊設定的結果沒有意義;重複按檢查也只要最後一次的
    store.set_server_status(slug, CHECKING, label)
    publish_status(slug, CHECKING, label, reason)
    task = asyncio.get_running_loop().create_task(_probe(slug, reason))
    _probes[slug] = task
    task.add_done_callback(lambda t: _probes.pop(slug, None) if _probes.get(slug) is t else None)
    return task


def _cancel_probe(slug):
    task = _probes.pop(slug, None)
    if task is not None and not task.done():
        task.cancel()


async def _probe(slug, reason):
    srv = store.get_server(slug)
    if srv is None:
        return
    status, detail, tools = await hub.check_server(srv)
    # 等的這段時間可能被更新的檢查取代、或下游被刪了:那就什麼都不寫。
    # 被取代的通常已經被 cancel,這裡是保險 —— 刪掉的下游寫進工具快取會留下孤兒。
    if _probes.get(slug) is not asyncio.current_task() or store.get_server(slug) is None:
        return
    if tools is not None:
        store.cache_tools(slug, [(t.name, t.description, t.inputSchema) for t in tools])
    store.set_server_status(slug, status, detail)
    publish_status(slug, status, detail, reason)


def publish_status(slug, status, detail, reason):
    """
    下游狀態變了。reason 說是為什麼連的(added / updated / check / refresh /
    check_all / enabled / oauth / health)—— client 靠它分辨「這是我剛按的」還是
    背景健康檢查,決定要不要給提示、要不要跳異常通知。name 與 tool_count 一起帶上,
    提示不必再查一次。
    """
    srv = store.get_server(slug)
    publish("server_status", {
        "slug": slug, "name": srv["name"] if srv else slug,
        "status": status, "detail": detail, "reason": reason,
        "tool_count": store.count_tools(slug),
    })


# ── 下游工具 ──────────────────────────────────────────────
@guarded.get("/servers/{slug}/tools")
def list_tools(slug: str):
    _get_server_or_404(slug)
    return [_tool_out(t) for t in store.list_cached_tools(slug)]


@guarded.patch("/servers/{slug}/tools")
def set_all_tools(slug: str, payload: dict):
    _get_server_or_404(slug)
    if "enabled" not in payload:
        _fail(400, "invalid_request", "必須提供 enabled。")
    store.set_all_tools_enabled(slug, bool(payload["enabled"]))
    return [_tool_out(t) for t in store.list_cached_tools(slug)]


@guarded.patch("/servers/{slug}/tools/{tool}")
def set_tool(slug: str, tool: str, payload: dict):
    _get_server_or_404(slug)
    if store.get_tool(slug, tool) is None:
        _fail(404, "tool_not_found", f"{slug} 沒有工具 {tool}。")
    if "enabled" in payload or "needs_confirm" in payload:
        store.set_tool_flag(
            slug, tool,
            enabled=None if "enabled" not in payload else bool(payload["enabled"]),
            needs_confirm=None if "needs_confirm" not in payload else bool(payload["needs_confirm"]),
        )
    if "desc_override" in payload:
        # 空字串代表還原成下游原始描述,這是既有語意。
        store.set_tool_desc(slug, tool, (payload["desc_override"] or "").strip())
    return _tool_out(store.get_tool(slug, tool))


# ── 呼叫記錄 ──────────────────────────────────────────────
@guarded.get("/logs")
def list_logs(page: int = 1, per_page: int = 50, errors_only: bool = False):
    per_page = max(1, min(per_page, 200))
    total = store.count_logs(errors_only=errors_only)
    pages = max(1, (total + per_page - 1) // per_page)
    page = max(1, min(page, pages))
    rows = store.list_logs(per_page, (page - 1) * per_page, errors_only=errors_only)
    return {
        "rows": [_log_out(r) for r in rows],
        "page": page, "pages": pages, "per_page": per_page,
        "total": total, "errors": store.count_logs(errors_only=True),
    }


# ── 人工確認 ──────────────────────────────────────────────
@guarded.get("/actions")
def list_actions(status: str = ""):
    rows = store.list_actions()
    if status:
        rows = [r for r in rows if r["status"] == status]
    return [_action_out(r) for r in rows]


@guarded.get("/actions/{action_id}")
def get_action(action_id: str):
    a = store.get_action(action_id)
    if a is None:
        _fail(404, "action_not_found", f"找不到票券 {action_id}。")
    return _action_out(a)


@guarded.post("/actions/{action_id}/decision")
def decide_action(action_id: str, payload: dict):
    """
    只把票券從 WAITING 移到 APPROVED / REJECTED,不執行工具。

    實際執行發生在另一個程序(hub_server._resume),由 agent 呼叫 check_action 觸發。
    在這裡執行會是新行為,不是鏡像 —— 邊界要守住。
    """
    a = store.get_action(action_id)
    if a is None:
        _fail(404, "action_not_found", f"找不到票券 {action_id}。")
    if "approve" not in payload:
        _fail(400, "invalid_request", "必須提供 approve。")
    if a["status"] != store.WAITING:
        # store.decide 帶 AND status='WAITING' 但不回報 rowcount,所以先自己判斷。
        _fail(409, "action_not_waiting", f"票券狀態是 {a['status']},無法再次決定。")
    store.decide(action_id, approve=bool(payload["approve"]))
    publish("action_decided", {"id": action_id})
    return _action_out(store.get_action(action_id))


# ── 即時推送 ──────────────────────────────────────────────
# 行程內廣播,不輪詢 DB。用 SSE 而非 WebSocket:事件是單向的,兩端都簡單得多,
# 而且自動重連是協定內建的。
#
# 已知限制:hub_server 是獨立程序,它寫入的呼叫記錄不會觸發這裡的廣播。
# client 需要時自行重新查詢補足。
_subscribers = set()
_loops = {}   # 訂閱者的佇列 → 它所在的事件迴圈


def publish(event, data=None):
    """
    對所有訂閱者送一個事件。滿了就丟棄 —— 慢的 client 不該拖住健檢迴圈。

    同步的端點(def)跑在 FastAPI 的執行緒池,從那裡直接 put_nowait 不是執行緒安全的:
    等在 /events 的那一頭不會被叫醒,事件要等事件迴圈剛好有別的事才送出去。
    所以從別的執行緒來時,交給佇列所在的迴圈去放。
    """
    item = (event, data or {})
    try:
        here = asyncio.get_running_loop()
    except RuntimeError:
        here = None
    for q in list(_subscribers):
        loop = _loops.get(q)
        if loop is not None and loop is not here and loop.is_running():
            loop.call_soon_threadsafe(_offer, q, item)
        else:
            _offer(q, item)


def _offer(q, item):
    try:
        q.put_nowait(item)
    except asyncio.QueueFull:
        pass


@guarded.get("/events")
async def events():
    from fastapi.responses import StreamingResponse

    q = asyncio.Queue(maxsize=100)
    _loops[q] = asyncio.get_running_loop()
    _subscribers.add(q)

    async def stream():
        try:
            yield _sse("ready", {"subscribers": len(_subscribers)})
            while True:
                event, data = await q.get()
                yield _sse(event, data)
        finally:
            _subscribers.discard(q)   # 斷線一定要清掉,否則連線會累積
            _loops.pop(q, None)

    return StreamingResponse(stream(), media_type="text/event-stream",
                             headers={"Cache-Control": "no-cache"})


def _sse(event, data):
    return f"event: {event}\ndata: {json.dumps(data, ensure_ascii=False)}\n\n"


# ── OAuth ─────────────────────────────────────────────────
@guarded.delete("/servers/{slug}/oauth", status_code=204)
def oauth_reset(slug: str):
    """
    忘掉這台下游的 OAuth 註冊與 token,下次授權會重跑一次動態註冊。

    為什麼需要一個明確的動作:授權伺服器可能已經忘了我們註冊過的 client
    (註冊過期、資料庫重建、換環境)。那種情況下 client_info 在結構上仍然合法,
    所以自動清除的判斷看不出來 —— 使用者按「OAuth 授權」只會在瀏覽器看到
    invalid_client,而 app 裡沒有任何辦法修復,只能把整台下游刪掉重加,
    連帶失去工具開關和分類。
    """
    _get_server_or_404(slug)
    store.clear_oauth(slug)
    store.set_server_status(slug, "unknown", "已清除授權,需要重新授權")
    publish("server_changed", {"slug": slug})
    return Response(status_code=204)


@guarded.post("/servers/{slug}/oauth/start")
async def oauth_start(slug: str):
    """
    回傳授權網址,由 client 以系統授權視窗開啟(既有 HTML 路由是直接轉址)。

    callback 仍由 web.py 的 /oauth/callback 接收,靠 ConsoleOAuthFlow 行程內的
    state 表找回這個流程 —— 這也是 API 必須與管理台同程序的原因。
    """
    srv = _get_server_or_404(slug)
    if (srv.get("transport") or "http") != "http":
        _fail(400, "unsupported_transport", "只有 http 下游支援 OAuth 授權。")

    flow = auth.ConsoleOAuthFlow.start(slug)
    came_back = asyncio.Event()

    async def callback_handler():
        result = await flow.callback_handler()
        # 瀏覽器那邊按了允許、被導回來了 —— 接下來換 token、抓工具是 Hub 自己的事,
        # 那一列從這裡開始寫「連線中」。以前這段完全沒有回饋,做完也不抓工具,
        # 要使用者自己想到去按「重抓工具」。
        came_back.set()
        store.set_server_status(slug, CHECKING, "授權完成,連線中…")
        publish_status(slug, CHECKING, "授權完成,連線中…", "oauth")
        return result

    provider = await auth.provider_for(srv, flow.redirect_handler, callback_handler)
    err_box = {}

    async def run():
        try:
            async with hub._http_session(srv["base_url"], auth=provider) as s:
                tools = (await s.list_tools()).tools
            if store.get_server(slug) is not None:
                store.cache_tools(slug, [(t.name, t.description, t.inputSchema) for t in tools])
                store.set_server_status(slug, "ok", f"{len(tools)} 個工具")
                publish_status(slug, "ok", f"{len(tools)} 個工具", "oauth")
        except Exception as e:
            err_box["err"] = e
            # 還沒回來就失敗的(開不出授權網址)由下面的 502 回報;回來之後才失敗的
            # (換 token 被拒、連不上)只有這裡知道,寫在那一列上。
            if came_back.is_set() and store.get_server(slug) is not None:
                detail = f"授權失敗:{hub.exception_details(e) or '未知錯誤'}"[:200]
                store.set_server_status(slug, "error", detail)
                publish_status(slug, "error", detail, "oauth")
        finally:
            auth.persist_discovered_metadata(slug, provider)
            flow.close()

    task = asyncio.create_task(run())
    url_fut = flow.auth_url
    await asyncio.wait({url_fut, task}, timeout=15, return_when=asyncio.FIRST_COMPLETED)
    if url_fut.done() and not url_fut.cancelled() and url_fut.exception() is None:
        # 背景任務繼續等 callback,不能取消。
        return {"authorization_url": str(url_fut.result())}
    if task.done() and "err" not in err_box:
        # 已經有有效的 token,不用到瀏覽器就連上了(工具也抓好了)。以前這條路
        # 會掉到下面回 502「未知錯誤」。
        return {"authorization_url": ""}

    if not task.done():
        task.cancel()
        await asyncio.gather(task, return_exceptions=True)
    flow.close()
    from gateway.web import _oauth_error_hint   # 延遲匯入避免循環
    _fail(502, "oauth_start_failed", _oauth_error_hint(err_box.get("err")))
