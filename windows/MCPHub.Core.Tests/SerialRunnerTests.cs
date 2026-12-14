using MCPHub.Core;
using Xunit;

namespace MCPHub.Core.Tests;

/// <summary>重新整理排成一列:舊的結果不能蓋掉新的。</summary>
public class SerialRunnerTests
{
    /// <summary>每跑一次就停在一個閘門前,測試決定什麼時候放行。</summary>
    private sealed class GatedWork
    {
        private readonly object _lock = new();
        private readonly List<TaskCompletionSource> _gates = [];
        private readonly SemaphoreSlim _started = new(0);
        public int Runs;
        public int Concurrent;
        public int MaxConcurrent;

        public async Task Run()
        {
            TaskCompletionSource gate;
            lock (_lock)
            {
                Runs++;
                Concurrent++;
                MaxConcurrent = Math.Max(MaxConcurrent, Concurrent);
                gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _gates.Add(gate);
            }
            _started.Release();
            await gate.Task;
            lock (_lock) Concurrent--;
        }

        public async Task WaitStarted()
        {
            Assert.True(await _started.WaitAsync(TimeSpan.FromSeconds(5)), "工作沒有開始");
        }

        public void ReleaseLatest()
        {
            lock (_lock) _gates[^1].TrySetResult();
        }
    }

    [Fact]
    public async Task SingleCallRunsOnce()
    {
        var work = new GatedWork();
        var runner = new SerialRunner(work.Run);
        var t = runner.RunAsync();
        await work.WaitStarted();
        work.ReleaseLatest();
        await t.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, work.Runs);
    }

    [Fact]
    public async Task RequestsDuringARunCauseExactlyOneMoreRun()
    {
        var work = new GatedWork();
        var runner = new SerialRunner(work.Run);
        var first = runner.RunAsync();
        await work.WaitStarted();

        // 跑的途中來了三次(例如全部檢查一口氣推來三個事件)
        var a = runner.RunAsync();
        var b = runner.RunAsync();
        var c = runner.RunAsync();
        work.ReleaseLatest();

        await work.WaitStarted();   // 補跑的那一次
        Assert.False(a.IsCompleted, "中途要的人要等補跑完才算數");
        work.ReleaseLatest();
        await Task.WhenAll(first, a, b, c).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(2, work.Runs);
        Assert.Equal(1, work.MaxConcurrent);
    }

    [Fact]
    public async Task NewCallAfterFinishingStartsAgain()
    {
        var work = new GatedWork();
        var runner = new SerialRunner(work.Run);
        var t1 = runner.RunAsync();
        await work.WaitStarted();
        work.ReleaseLatest();
        await t1.WaitAsync(TimeSpan.FromSeconds(5));

        var t2 = runner.RunAsync();
        await work.WaitStarted();
        work.ReleaseLatest();
        await t2.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, work.Runs);
    }

    [Fact]
    public async Task FailureIsReportedAndTheRunnerRecovers()
    {
        var fail = true;
        var runs = 0;
        var runner = new SerialRunner(() =>
        {
            runs++;
            return fail ? Task.FromException(new InvalidOperationException("壞了")) : Task.CompletedTask;
        });

        await Assert.ThrowsAsync<InvalidOperationException>(() => runner.RunAsync());
        fail = false;
        await runner.RunAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, runs);
    }

    [Fact]
    public async Task ManyCallersNeverRunConcurrently()
    {
        var concurrent = 0;
        var max = 0;
        var runner = new SerialRunner(async () =>
        {
            var now = Interlocked.Increment(ref concurrent);
            InterlockedMax(ref max, now);
            await Task.Delay(2);
            Interlocked.Decrement(ref concurrent);
        });

        await Task.WhenAll(Enumerable.Range(0, 200).Select(_ => Task.Run(runner.RunAsync)))
                  .WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(1, max);
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        do
        {
            current = target;
            if (value <= current) return;
        } while (Interlocked.CompareExchange(ref target, value, current) != current);
    }
}
