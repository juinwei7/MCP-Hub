namespace MCPHub.Core;

/// <summary>下游那一列的狀態色條。和 App 的 Health 一一對應,放在這裡是為了能測。</summary>
public enum RowHealth
{
    Ok,
    /// <summary>還不知道(啟動後還沒檢查過)。</summary>
    Warn,
    Down,
    /// <summary>停用。不是壞掉,不給顏色。</summary>
    Off,
    /// <summary>正在連,還不知道結果 —— 灰色,不給任何語意色(它沒壞,也還沒好)。</summary>
    Checking,
}

/// <summary>
/// 下游那一列該長什麼樣子 —— macOS 版 ServersView 裡 progressText / health / broken 的對應。
///
/// 抽成純函式:畫面每次都整個重建,判斷寫在建畫面的程式裡就只能用眼睛驗。
/// </summary>
/// <param name="Progress">正在做的事(「連線中…」「刪除中…」)。有值時取代工具數的位置:小轉圈 + 灰字。</param>
/// <param name="Broken">連不上:第二行寫原因,工具數讓位給「重新檢查」(那個數字是上一次的,不是現在的)。</param>
/// <param name="CanRecheck">列上直接放「重新檢查」:連不上的、還不知道狀態的。連好的不用 —— 有「全部檢查」。</param>
/// <param name="Busy">自己送出的動作還沒回來:動作按鈕收起來、開關停用,免得重複按。</param>
public sealed record ServerRowLook(RowHealth Health, string? Progress, bool Broken,
                                   bool CanRecheck, bool Busy)
{
    /// <param name="working">這一列自己送出、還沒回來的動作(「刪除中…」「啟用中…」);沒有就是 null。</param>
    public static ServerRowLook For(HubClient.Server s, string? working)
    {
        // 自己送出中的動作優先,其次是後端說它正在連(標籤是後端給的:連線中… / 抓工具中…)
        var progress = working
            ?? (s.Enabled && s.IsChecking
                ? (string.IsNullOrEmpty(s.StatusDetail) ? "連線中…" : s.StatusDetail)
                : null);

        var health = !s.Enabled ? RowHealth.Off
                   : working is not null || s.IsChecking ? RowHealth.Checking
                   : s.IsHealthy ? RowHealth.Ok
                   : s.IsErrored ? RowHealth.Down
                   : RowHealth.Warn;

        var broken = progress is null && s.Enabled && s.IsErrored;
        var canRecheck = progress is null && s.Enabled && !s.IsHealthy;
        return new ServerRowLook(health, progress, broken, canRecheck, working is not null);
    }
}

/// <summary>下游編輯器的檢查。不能存的時候說為什麼,不要只是把按鈕灰掉。</summary>
public static class ServerForm
{
    /// <summary>還缺什麼。null 代表可以存。</summary>
    public static string? Missing(string name, string transport, string url, string command)
    {
        if (string.IsNullOrWhiteSpace(name)) return "還沒填名稱";
        if (transport == "http" && string.IsNullOrWhiteSpace(url)) return "還沒填網址";
        if (transport == "stdio" && string.IsNullOrWhiteSpace(command)) return "還沒填指令";
        return null;
    }
}

/// <summary>
/// 「全部檢查」那一批還沒連完沒。按鈕在這段期間寫「檢查中…」並停用。
///
/// 只看這一批:剛新增的一台在連線中,不代表「全部檢查」在跑。
/// UI 執行緒按按鈕、背景執行緒重新整理,所以上鎖。
/// </summary>
public sealed class CheckAllTracker
{
    private readonly object _lock = new();
    private HashSet<string> _batch = new(StringComparer.Ordinal);
    private bool _sending;

    /// <summary>請求送出中(還沒回來)。</summary>
    public void BeginSending()
    {
        lock (_lock) _sending = true;
    }

    /// <summary>後端收下了:記住這一批(後端檢查的是「當下啟用的」那些)。</summary>
    public void Accepted(IEnumerable<string> slugs)
    {
        lock (_lock) _batch = slugs.ToHashSet(StringComparer.Ordinal);
    }

    public void EndSending()
    {
        lock (_lock) _sending = false;
    }

    public bool IsRunning(IEnumerable<HubClient.Server> servers)
    {
        lock (_lock)
        {
            return _sending || servers.Any(s => _batch.Contains(s.Slug) && s.IsChecking);
        }
    }

    /// <summary>重新整理之後呼叫:那一批都連完了就忘掉,下一台單獨在連的不會被算進來。</summary>
    public void Settle(IEnumerable<HubClient.Server> servers)
    {
        lock (_lock)
        {
            if (!_sending && !servers.Any(s => _batch.Contains(s.Slug) && s.IsChecking))
            {
                _batch.Clear();
            }
        }
    }
}
