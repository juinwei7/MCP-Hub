using System.Diagnostics;
using MCPHub.Core;
using Xunit;

namespace MCPHub.Core.Tests;

/// <summary>
/// 後端的輸出一定要有人讀。
///
/// 以前 stdout / stderr 導向了卻沒人讀:管線的緩衝區一滿,後端寫下一行記錄時就停住,
/// 整個 Hub 不再回應任何請求。這裡用一個大量輸出的子程序重現 —— 沒有 Drain 的話,
/// 它會卡在寫入、永遠不結束。
/// </summary>
public class BackendDrainTests
{
    private const int Lines = 20000;   // 兩個管線各寫約 200 KB,遠超過緩衝區

    private static ProcessStartInfo Chatty()
    {
        var info = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("cmd.exe")
            : new ProcessStartInfo("/bin/sh");
        if (OperatingSystem.IsWindows())
        {
            info.ArgumentList.Add("/d");
            info.ArgumentList.Add("/c");
            info.ArgumentList.Add($"for /L %i in (1,1,{Lines}) do @(echo out %i & echo err %i 1>&2)");
        }
        else
        {
            info.ArgumentList.Add("-c");
            info.ArgumentList.Add($"i=1; while [ $i -le {Lines} ]; do echo out $i; echo err $i >&2; i=$((i+1)); done");
        }
        info.UseShellExecute = false;
        info.CreateNoWindow = true;
        info.RedirectStandardOutput = true;
        info.RedirectStandardError = true;
        return info;
    }

    [Fact]
    public void ChattyChildDoesNotBlockWhenDrained()
    {
        var tail = new OutputTail(5);
        using var proc = Process.Start(Chatty())!;
        BackendSupervisor.Drain(proc, tail);

        Assert.True(proc.WaitForExit(TimeSpan.FromSeconds(90)), "子程序卡住了:輸出沒有被讀掉");
        proc.WaitForExit();   // 等非同步讀取把最後幾行送完
        Assert.Contains(tail.Lines, l => l.TrimEnd().EndsWith($" {Lines}", StringComparison.Ordinal));
        Assert.True(tail.Lines.Count <= 5);
    }

    [Fact]
    public void TailKeepsOnlyTheLastLinesAndSkipsBlanks()
    {
        var tail = new OutputTail(3);
        foreach (var line in new[] { "a", "", null, "b", "  ", "c", "d" }) tail.Add(line);
        Assert.Equal(new[] { "b", "c", "d" }, tail.Lines);
        Assert.Equal("\n最後的輸出:\nb\nc\nd", tail.Note());
        Assert.Equal("", new OutputTail(3).Note());
    }
}
