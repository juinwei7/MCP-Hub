"""
Hub 的下游連線層 —— Hub 當 MCP *client* 去連遠端/本機的 MCP server。

支援兩種下游:
    http  → streamablehttp_client(遠端 URL;授權:無 / bearer / oauth)
    stdio → stdio_client(啟動本機指令,像 Claude Desktop 設定的 command/args/env)

連線策略仍是「每次操作開一條」(對 http 沒問題;對 stdio 每次會啟動子程序,
正確但非最省——常駐連線池是之後的優化)。搭配管理台的背景健康檢查,
掛掉的下游恢復後會自動變綠、呼叫自動恢復。
"""

import os
import json
import asyncio
from contextlib import asynccontextmanager

import httpx
from mcp.client.streamable_http import streamablehttp_client
from mcp.client.stdio import stdio_client, StdioServerParameters
from mcp.client.session import ClientSession

from gateway.config import PROBE_TIMEOUT


def headers_for(server):
    """靜態 bearer token → Authorization header;其餘 None。"""
    if server.get("auth_type") == "bearer" and server.get("bearer_token"):
        return {"Authorization": f"Bearer {server['bearer_token']}"}
    return None


async def connect_kwargs(server):
    """http 下游的連線參數(headers / auth)。"""
    if server.get("auth_type") == "oauth":
        from gateway import auth  # 延遲匯入避免循環
        return {"auth": await auth.provider_for(server)}
    headers = headers_for(server)
    return {"headers": headers} if headers else {}


@asynccontextmanager
async def _http_session(url, headers=None, auth=None):
    async with streamablehttp_client(url, headers=headers, auth=auth) as (read, write, _get_sid):
        async with ClientSession(read, write) as session:
            await session.initialize()
            yield session


@asynccontextmanager
async def _stdio_session(command, args, env):
    params = StdioServerParameters(command=command, args=args, env={**os.environ, **env})
    async with stdio_client(params) as (read, write):
        async with ClientSession(read, write) as session:
            await session.initialize()
            yield session


@asynccontextmanager
async def _session(server):
    """依 transport 開一條已 initialize 的 session。"""
    if server.get("transport") == "stdio":
        async with _stdio_session(
            server.get("command") or "",
            json.loads(server.get("args") or "[]"),
            json.loads(server.get("env") or "{}"),
        ) as s:
            yield s
    else:
        kw = await connect_kwargs(server)
        async with _http_session(server["base_url"], headers=kw.get("headers"), auth=kw.get("auth")) as s:
            yield s


async def fetch_tools(server):
    """回傳下游的工具清單(list[Tool])。"""
    async with _session(server) as s:
        return (await s.list_tools()).tools


async def call_tool(server, name, arguments):
    """把一次工具呼叫轉發給下游,回傳 CallToolResult。"""
    async with _session(server) as s:
        return await s.call_tool(name, arguments or {})


def exception_details(err):
    """
    把 ExceptionGroup / TaskGroup 解開成真正的原因。

    MCP SDK 的連線走 anyio task group,任何下游錯誤都會被包成 ExceptionGroup,
    直接 str() 只會得到「unhandled errors in a TaskGroup (1 sub-exception)」——
    使用者看不懂,也無從判斷是網址錯、沒授權、還是對方掛了。
    """
    if err is None:
        return ""
    nested = getattr(err, "exceptions", None)
    if nested:
        parts = [exception_details(child) for child in nested]
        return " | ".join(dict.fromkeys(part for part in parts if part))
    # HTTP 錯誤的 str() 是「Client error '401 Unauthorized' for url '…' For more
    # information check: https://developer.mozilla.org/…」—— 一大串,真正有用的只有
    # 那個數字。列上只放得下一行,所以直接講那個數字代表什麼。
    if isinstance(err, httpx.HTTPStatusError):
        return _http_hint(err.response.status_code)
    # 有些例外的 str() 是空的 —— 逾時(TimeoutError)就是,而逾時偏偏是最常見的
    # 一種失敗。空字串會一路傳到呼叫記錄跟 AI 看到的訊息,變成「呼叫下游失敗:」
    # 這種什麼都沒說的句子,所以至少把類別名稱補上。
    return str(err) or _friendly(err)


_HTTP_HINTS = {
    401: "401 未授權:金鑰不對或沒有給",
    403: "403 沒有權限:這把金鑰不能用這台下游",
    404: "404 找不到:網址可能打錯了",
    405: "405 這個網址不收 MCP 請求:網址可能打錯了",
}


def _http_hint(code):
    if code in _HTTP_HINTS:
        return _HTTP_HINTS[code]
    if code >= 500:
        return f"{code} 下游自己出錯了"
    return f"HTTP {code}"


_FRIENDLY = {
    "TimeoutError": "下游逾時沒有回應",
    "CancelledError": "操作被取消",
    "ClosedResourceError": "連線已關閉",
    "BrokenResourceError": "連線中斷",
    "EndOfStream": "連線被對方關閉",
}


def _friendly(err):
    name = type(err).__name__
    return _FRIENDLY.get(name, name)


async def check_server(server, timeout=None):
    """
    連一次下游、抓工具:回傳 (status, detail, tools_or_None)。

    全程有上限(預設 PROBE_TIMEOUT)。畫面上那一列在結果出來前一直寫著「連線中…」,
    背景健康檢查也是一台接一台等 —— 沒有上限的話,一台「連得上但不回應」的下游
    可以讓那一列轉五分鐘(SDK 的 SSE 讀取逾時),也讓整圈健康檢查停在它身上。
    """
    try:
        tools = await _within(fetch_tools(server), PROBE_TIMEOUT if timeout is None else timeout)
        return "ok", f"{len(tools)} 個工具", tools
    except Exception as e:
        return "error", (exception_details(e) or str(e))[:200], None


_CLEANUP_GRACE = 2   # 逾時後給連線收攤(關 socket、結束 stdio 子程序)的時間


async def _within(coro, seconds):
    """
    最多等 seconds 秒,超過就取消並丟 TimeoutError。

    連線放在**自己的 task** 裡跑,不在呼叫者的 task 裡用 wait_for 取消:MCP 的連線
    內部是 anyio 的 task group,cancel scope 要在同一個 task 裡進出(pool.py 的教訓一)。
    取消之後只再給它一點時間收攤,收不完也不等 —— 呼叫者要的是準時的答案。
    """
    task = asyncio.ensure_future(coro)
    task.add_done_callback(_consume)
    try:
        done, _ = await asyncio.wait({task}, timeout=seconds)
    except asyncio.CancelledError:
        task.cancel()   # 呼叫者被取消(例如同一台下游有更新的檢查),連線也不用做了
        raise
    if task in done:
        return task.result()
    task.cancel()
    await asyncio.wait({task}, timeout=_CLEANUP_GRACE)
    raise TimeoutError(f"下游 {seconds:g} 秒內沒有回應")


def _consume(task):
    """被丟下的 task 結束時把例外取走,不然 asyncio 會印「exception was never retrieved」。"""
    if not task.cancelled():
        task.exception()
