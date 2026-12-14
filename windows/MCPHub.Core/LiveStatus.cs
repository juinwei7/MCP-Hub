using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MCPHub.Core;

/// <summary>
/// 後端推過來的即時事件(<c>GET /events</c>,SSE)—— macOS 版 LiveStatus.swift 的對應實作。
///
/// 輪詢 10 秒一次,對「按下新增之後幾秒就連好」太慢:那一列會一直寫著「連線中…」,
/// 明明早就連好了。所以下游狀態一變後端就推一個 <c>server_status</c>,app 收到就重新整理。
/// </summary>
/// <param name="Data">事件的 JSON 內容,要用時再解成具體型別。</param>
public sealed record HubEvent(string Name, string Data);

/// <summary>
/// <c>server_status</c> 的內容。reason 說是為什麼連的,app 靠它分辨「這是我剛按的」還是
/// 背景健康檢查 —— 決定要不要給提示、要不要跳異常通知。
/// </summary>
public sealed record ServerStatusEvent(
    [property: JsonPropertyName("slug")] string Slug,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("detail")] string Detail,
    [property: JsonPropertyName("reason")] string Reason,
    [property: JsonPropertyName("tool_count")] int ToolCount)
{
    /// <summary>使用者自己按的(新增、編輯、檢查、重抓、全部檢查、打開開關、授權),不是背景健康檢查。</summary>
    public bool IsUserInitiated => Reason != "health";

    /// <summary>
    /// 做完時給的短提示。只有新增、編輯、授權這三種「換了設定、想知道成不成」的才給;
    /// 檢查、重抓的結果就是那一列本身,不另外說。失敗不給提示 —— 原因留在列上。
    /// </summary>
    public string? ToastText
    {
        get
        {
            if (Status != "ok") return null;
            var tools = ToolCount > 0 ? $"抓到 {ToolCount} 個工具" : "但它沒有提供任何工具";
            return Reason switch
            {
                "added" => $"已新增「{Name}」,{tools}",
                "updated" => $"已更新「{Name}」,{tools}",
                "oauth" => $"「{Name}」授權完成,{tools}",
                _ => null,
            };
        }
    }

    /// <summary>解不開(欄位缺了、不是 JSON)就回 null —— 事件只是提早通知,漏一個還有輪詢。</summary>
    public static ServerStatusEvent? TryParse(string json)
    {
        try
        {
            var e = JsonSerializer.Deserialize<ServerStatusEvent>(json);
            return e is { Slug: not null, Status: not null } ? e with
            {
                Name = e.Name ?? e.Slug,
                Detail = e.Detail ?? "",
                Reason = e.Reason ?? "",
            } : null;
        }
        catch (JsonException) { return null; }
    }
}

/// <summary>
/// 把 SSE 的一行一行組成事件。
///
/// 後端每個事件剛好是一行 <c>event:</c> 接一行 <c>data:</c>(<c>api._sse</c>),收到 <c>data:</c>
/// 就送出,不等規格裡代表事件結束的空行 —— 和 macOS 版同一個規則,那邊的行讀取器會把空行吃掉。
/// </summary>
public sealed class SseParser
{
    private string _name = "message";

    public HubEvent? Feed(string line)
    {
        if (line.Length == 0)
        {
            _name = "message";
            return null;
        }
        if (line.StartsWith("event:", StringComparison.Ordinal))
        {
            _name = line["event:".Length..].Trim();
            return null;
        }
        if (line.StartsWith("data:", StringComparison.Ordinal))
        {
            var ev = new HubEvent(_name, line["data:".Length..].Trim());
            _name = "message";
            return ev;
        }
        return null;   // 註解(: 開頭)、id、retry 都用不到
    }
}

public sealed partial class HubClient
{
    /// <summary>
    /// 開一條 <c>/events</c> 連線,一直讀到斷線為止。斷線由呼叫端決定要不要重連。
    ///
    /// 另開一個沒有逾時的 HttpClient:一般請求的 15 秒上限是整個回應的上限,
    /// 而事件可能隔好幾分鐘才來一個。
    /// </summary>
    public async IAsyncEnumerable<HubEvent> EventsAsync(
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        using var http = new HttpClient { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
        using var req = new HttpRequestMessage(HttpMethod.Get,
            new Uri($"http://127.0.0.1:{_port}/api/v1/events"));
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

        HttpResponseMessage resp;
        try
        {
            // ResponseHeadersRead:不然 HttpClient 會等整個回應讀完才交出來 —— 而這個回應不會結束
            resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct)
                             .ConfigureAwait(false);
        }
        catch (HttpRequestException e)
        {
            throw new HubException($"事件連線失敗:{e.Message}");
        }

        using (resp)
        {
            if (!resp.IsSuccessStatusCode)
            {
                throw new HubException($"事件連線 HTTP {(int)resp.StatusCode}");
            }
            await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var parser = new SseParser();
            while (true)
            {
                string? line;
                try
                {
                    line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                }
                catch (IOException) { yield break; }   // 後端結束、連線被切斷
                if (line is null) yield break;
                if (parser.Feed(line) is { } ev) yield return ev;
            }
        }
    }
}
