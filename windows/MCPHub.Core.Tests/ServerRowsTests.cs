using MCPHub.Core;
using Xunit;

namespace MCPHub.Core.Tests;

/// <summary>下游那一列的樣子、編輯器能不能存、「全部檢查」什麼時候算跑完。</summary>
public class ServerRowsTests
{
    private static HubClient.Server Server(
        string slug = "s1", string status = "ok", bool enabled = true, string detail = "") =>
        new(slug, slug, "http://x/mcp", "http", "none", enabled, status, detail, false, 12);

    // ── 列 ────────────────────────────────────────────────

    [Fact]
    public void CheckingRowIsGreyWithTheBackendsLabel()
    {
        var look = ServerRowLook.For(Server(status: "checking", detail: "抓工具中…"), working: null);
        Assert.Equal(RowHealth.Checking, look.Health);
        Assert.Equal("抓工具中…", look.Progress);
        Assert.False(look.Broken);
        Assert.False(look.CanRecheck);
        Assert.False(look.Busy);   // 後端在連不擋操作:還是可以編輯、可以關掉
    }

    [Fact]
    public void CheckingWithoutALabelSaysConnecting()
    {
        Assert.Equal("連線中…", ServerRowLook.For(Server(status: "checking"), null).Progress);
    }

    [Fact]
    public void FailedRowIsBrokenAndOffersARecheck()
    {
        var look = ServerRowLook.For(Server(status: "error", detail: "401 未授權:金鑰不對或沒有給"), null);
        Assert.Equal(RowHealth.Down, look.Health);
        Assert.Null(look.Progress);
        Assert.True(look.Broken);
        Assert.True(look.CanRecheck);
    }

    [Fact]
    public void HealthyRowHasNoRecheck()
    {
        var look = ServerRowLook.For(Server(), null);
        Assert.Equal(RowHealth.Ok, look.Health);
        Assert.False(look.Broken);
        Assert.False(look.CanRecheck);
    }

    [Fact]
    public void UnknownRowCanBeChecked()
    {
        // 後端剛啟動、還沒檢查過:琥珀色,可以直接檢查這一台
        var look = ServerRowLook.For(Server(status: "unknown"), null);
        Assert.Equal(RowHealth.Warn, look.Health);
        Assert.True(look.CanRecheck);
        Assert.False(look.Broken);
    }

    [Fact]
    public void OwnActionInFlightWinsOverTheBackendState()
    {
        // 按了刪除、還沒回來:就算後端說它壞了,這一列寫的是「刪除中…」,不再催人修
        var look = ServerRowLook.For(Server(status: "error", detail: "逾時"), "刪除中…");
        Assert.Equal(RowHealth.Checking, look.Health);
        Assert.Equal("刪除中…", look.Progress);
        Assert.False(look.Broken);
        Assert.False(look.CanRecheck);
        Assert.True(look.Busy);
    }

    [Fact]
    public void DisabledRowHasNoColourEvenWhileSwitchingOn()
    {
        // 停用的不給顏色;打開的那一下寫「啟用中…」,但色條要等後端回來才有意義
        var look = ServerRowLook.For(Server(enabled: false, status: "error"), "啟用中…");
        Assert.Equal(RowHealth.Off, look.Health);
        Assert.Equal("啟用中…", look.Progress);
        Assert.False(look.Broken);
    }

    [Fact]
    public void DisabledRowIsNeverBroken()
    {
        // 使用者自己停用的不該被當成「壞了要修」
        var look = ServerRowLook.For(Server(enabled: false, status: "error", detail: "x"), null);
        Assert.Equal(RowHealth.Off, look.Health);
        Assert.False(look.Broken);
        Assert.False(look.CanRecheck);
        Assert.Null(look.Progress);
    }

    [Fact]
    public void DisabledRowLeftCheckingShowsNoSpinner()
    {
        // 停用的下游沒有人在連它(健康檢查只看啟用的),不能掛著「連線中…」
        Assert.Null(ServerRowLook.For(Server(enabled: false, status: "checking"), null).Progress);
    }

    // ── 編輯器 ────────────────────────────────────────────

    [Theory]
    [InlineData("", "http", "https://x/mcp", "", "還沒填名稱")]
    [InlineData("   ", "http", "https://x/mcp", "", "還沒填名稱")]
    [InlineData("雲端", "http", "", "", "還沒填網址")]
    [InlineData("雲端", "http", "  ", "npx", "還沒填網址")]
    [InlineData("檔案", "stdio", "https://x/mcp", "", "還沒填指令")]
    [InlineData("雲端", "http", "https://x/mcp", "", null)]
    [InlineData("檔案", "stdio", "", "npx", null)]
    public void SaysWhatIsMissing(string name, string transport, string url, string command,
                                  string? expected)
    {
        Assert.Equal(expected, ServerForm.Missing(name, transport, url, command));
    }

    // ── 全部檢查 ──────────────────────────────────────────

    [Fact]
    public void CheckAllRunsWhileSendingAndUntilTheBatchIsDone()
    {
        var t = new CheckAllTracker();
        var before = new[] { Server("a"), Server("b") };
        Assert.False(t.IsRunning(before));

        t.BeginSending();
        Assert.True(t.IsRunning(before));   // 還沒回來就要寫「檢查中…」

        t.Accepted(new[] { "a", "b" });
        t.EndSending();
        var halfway = new[] { Server("a"), Server("b", status: "checking") };
        t.Settle(halfway);
        Assert.True(t.IsRunning(halfway));

        var done = new[] { Server("a"), Server("b", status: "error") };
        t.Settle(done);
        Assert.False(t.IsRunning(done));
    }

    [Fact]
    public void AServerConnectingOnItsOwnIsNotACheckAll()
    {
        // 剛新增的一台在連線中,「全部檢查」不該跟著變成「檢查中…」
        var t = new CheckAllTracker();
        Assert.False(t.IsRunning(new[] { Server("new", status: "checking") }));
    }

    [Fact]
    public void FinishedBatchIsForgotten()
    {
        // 這一批連完後,同一台之後單獨被檢查,也不算「全部檢查」
        var t = new CheckAllTracker();
        t.BeginSending();
        t.Accepted(new[] { "a" });
        t.EndSending();
        t.Settle(new[] { Server("a") });
        Assert.False(t.IsRunning(new[] { Server("a", status: "checking") }));
    }

    [Fact]
    public void SettleDoesNotForgetWhileStillSending()
    {
        // 送出前就開始的一輪重新整理(還沒有人在 checking)晚回來,不能把這一批清掉
        var t = new CheckAllTracker();
        t.BeginSending();
        t.Accepted(new[] { "a" });
        t.Settle(new[] { Server("a") });
        t.EndSending();
        Assert.True(t.IsRunning(new[] { Server("a", status: "checking") }));
    }
}
