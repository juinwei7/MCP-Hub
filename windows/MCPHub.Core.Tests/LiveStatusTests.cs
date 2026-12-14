using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using MCPHub.Core;
using Xunit;

namespace MCPHub.Core.Tests;

/// <summary>
/// 即時事件的解析、提示的字 —— 對照 macOS 版的 LiveStatusTests.swift,
/// 再加上 Windows 自己的事件連線(真的開一個 socket 送 SSE)。
/// </summary>
public class LiveStatusTests
{
    // ── SSE ───────────────────────────────────────────────

    [Fact]
    public void ParsesEventThenData()
    {
        var parser = new SseParser();
        Assert.Null(parser.Feed("event: server_status"));
        var ev = parser.Feed("""data: {"slug":"a"}""");
        Assert.Equal("server_status", ev?.Name);
        Assert.Equal("""{"slug":"a"}""", ev?.Data);
    }

    [Fact]
    public void WorksWithoutBlankLines()
    {
        // 兩個事件之間沒有空行也要分得開(macOS 的行讀取器會吃掉空行,規則兩邊一致)
        var parser = new SseParser();
        var names = new List<string>();
        foreach (var line in new[] { "event: ready", "data: {}", "event: server_status", "data: {}" })
        {
            if (parser.Feed(line) is { } e) names.Add(e.Name);
        }
        Assert.Equal(new[] { "ready", "server_status" }, names);
    }

    [Fact]
    public void BlankLineResetsTheEventName()
    {
        var parser = new SseParser();
        parser.Feed("event: ready");
        parser.Feed("");
        Assert.Equal("message", parser.Feed("data: {}")?.Name);
    }

    [Fact]
    public void DataWithoutEventIsAMessage()
    {
        Assert.Equal("message", new SseParser().Feed("data: {}")?.Name);
    }

    [Fact]
    public void CommentsAreIgnored()
    {
        var parser = new SseParser();
        Assert.Null(parser.Feed(": keep-alive"));
        Assert.Null(parser.Feed("retry: 1000"));
    }

    // ── server_status ─────────────────────────────────────

    private static ServerStatusEvent Status(string status, string reason, int tools = 12) =>
        ServerStatusEvent.TryParse($$"""
            {"slug":"cloud","name":"拾音雲端","status":"{{status}}","detail":"",
             "reason":"{{reason}}","tool_count":{{tools}}}
            """)!;

    [Fact]
    public void ToastForAddUpdateAndOAuth()
    {
        Assert.Equal("已新增「拾音雲端」,抓到 12 個工具", Status("ok", "added").ToastText);
        Assert.Equal("已更新「拾音雲端」,抓到 12 個工具", Status("ok", "updated").ToastText);
        Assert.Equal("「拾音雲端」授權完成,抓到 12 個工具", Status("ok", "oauth").ToastText);
    }

    [Fact]
    public void NoToastForChecksFailuresOrProgress()
    {
        // 檢查的結果就是那一列本身;失敗的原因留在列上,不用提示說
        Assert.Null(Status("ok", "check").ToastText);
        Assert.Null(Status("ok", "check_all").ToastText);
        Assert.Null(Status("ok", "health").ToastText);
        Assert.Null(Status("error", "added").ToastText);
        Assert.Null(Status("checking", "added").ToastText);
    }

    [Fact]
    public void ZeroToolsIsSaidPlainly()
    {
        Assert.Equal("已新增「拾音雲端」,但它沒有提供任何工具", Status("ok", "added", tools: 0).ToastText);
    }

    [Fact]
    public void HealthIsNotUserInitiated()
    {
        Assert.False(Status("error", "health").IsUserInitiated);
        Assert.True(Status("error", "check_all").IsUserInitiated);
        Assert.True(Status("error", "enabled").IsUserInitiated);
    }

    [Fact]
    public void BrokenEventPayloadIsIgnored()
    {
        Assert.Null(ServerStatusEvent.TryParse("not json"));
        Assert.Null(ServerStatusEvent.TryParse("""{"name":"沒有 slug"}"""));
    }

    [Fact]
    public void MissingOptionalFieldsGetDefaults()
    {
        // 舊一點的後端只送 slug / status / detail
        var e = ServerStatusEvent.TryParse("""{"slug":"a","status":"ok","detail":"3 個工具"}""");
        Assert.NotNull(e);
        Assert.Equal("a", e!.Name);
        Assert.Equal("", e.Reason);
        Assert.Null(e.ToastText);
    }

    [Fact]
    public void ServerKnowsWhenChecking()
    {
        var server = JsonSerializer.Deserialize<HubClient.Server>("""
            {"slug":"a","name":"A","base_url":"http://x/mcp","transport":"http","auth_type":"none",
             "enabled":true,"status":"checking","status_detail":"連線中…","checked_at":"",
             "created_at":"2026-12-14T10:00:00","command":"","args":[],"has_token":false,"has_env":false}
            """)!;
        Assert.True(server.IsChecking);
        Assert.False(server.IsErrored);
        Assert.False(server.IsHealthy);
    }

    // ── 事件連線 ──────────────────────────────────────────

    /// <summary>
    /// 一個只會回一次的假後端:讀完請求標頭,交給 respond 寫回應。
    /// 用裸的 socket 而不是 HttpListener:要控制「先送一個事件、停住、再送下一個」。
    /// </summary>
    private static (int Port, Task<string> Request) FakeBackend(Func<Stream, Task> respond)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var request = Task.Run(async () =>
        {
            try
            {
                using var client = await listener.AcceptTcpClientAsync();
                using var stream = client.GetStream();
                var head = new StringBuilder();
                var buf = new byte[1];
                while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
                {
                    if (await stream.ReadAsync(buf) == 0) break;
                    head.Append((char)buf[0]);
                }
                await respond(stream);
                return head.ToString();
            }
            finally
            {
                listener.Stop();
            }
        });
        return (port, request);
    }

    private static Task Write(Stream s, string text) =>
        s.WriteAsync(Encoding.UTF8.GetBytes(text)).AsTask().ContinueWith(_ => s.FlushAsync()).Unwrap();

    [Fact]
    public async Task EventsArriveAsTheyAreSentNotWhenTheStreamEnds()
    {
        // 第二個事件要等 client 收到第一個才送 —— 如果 client 把回應整個緩衝起來,
        // 第一個永遠到不了,測試會逾時。這正是「即時」的意思。
        var firstSeen = new TaskCompletionSource();
        var (port, request) = FakeBackend(async s =>
        {
            await Write(s, "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\n" +
                           "Cache-Control: no-cache\r\nConnection: close\r\n\r\n");
            await Write(s, "event: ready\ndata: {\"subscribers\": 1}\n\n");
            await firstSeen.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Write(s, "event: server_status\ndata: {\"slug\": \"a\", \"status\": \"ok\"}\n\n");
        });

        using var client = new HubClient("tok", port);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var got = new List<HubEvent>();
        await foreach (var ev in client.EventsAsync(cts.Token))
        {
            got.Add(ev);
            firstSeen.TrySetResult();
        }

        Assert.Equal(new[] { "ready", "server_status" }, got.Select(e => e.Name));
        Assert.Equal("a", ServerStatusEvent.TryParse(got[1].Data)?.Slug);

        var head = await request;
        Assert.StartsWith("GET /api/v1/events ", head);
        Assert.Contains("Authorization: Bearer tok", head);
    }

    [Fact]
    public async Task RejectedEventConnectionThrowsHubException()
    {
        var (port, _) = FakeBackend(s => Write(s,
            "HTTP/1.1 401 Unauthorized\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"));

        using var client = new HubClient("wrong", port);
        var e = await Assert.ThrowsAsync<HubClient.HubException>(async () =>
        {
            await foreach (var _ in client.EventsAsync()) { }
        });
        Assert.Contains("401", e.Message);
    }

    [Fact]
    public async Task NothingListeningThrowsHubException()
    {
        // 後端還沒起來或剛結束:呼叫端靠 HubException 決定「等一秒再連」
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();

        using var client = new HubClient("tok", port);
        await Assert.ThrowsAsync<HubClient.HubException>(async () =>
        {
            await foreach (var _ in client.EventsAsync()) { }
        });
    }
}
