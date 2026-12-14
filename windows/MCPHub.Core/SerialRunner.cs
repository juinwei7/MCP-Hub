namespace MCPHub.Core;

/// <summary>
/// 同時只跑一個的工作:跑的途中又有人要,跑完再補跑一次(只補一次,不管中間要了幾次)。
///
/// 給重新整理用。事件一來就重新整理,而事件常常一次來好幾個(全部檢查)。各跑各的話,
/// 先送出的請求可能晚回來,把比較新的狀態蓋回「連線中…」。排成一列就不會 ——
/// 和 macOS 版 AppState.refresh() 同一個做法。
///
/// 中途要的人拿到的是同一個 Task,它在「補跑的那一次」結束後才完成:按完一個動作後
/// await 重新整理,看到的一定是動作之後的狀態,不會是剛好在跑的那一份舊的。
/// </summary>
public sealed class SerialRunner
{
    private readonly Func<Task> _work;
    private readonly object _lock = new();
    private Task? _running;
    private bool _again;

    public SerialRunner(Func<Task> work) => _work = work;

    public Task RunAsync()
    {
        lock (_lock)
        {
            if (_running is not null)
            {
                _again = true;
                return _running;
            }
            // Task.Run:迴圈不在呼叫者的執行緒(可能是 UI 執行緒)上開始,也不在鎖裡面跑
            _running = Task.Run(Loop);
            return _running;
        }
    }

    private async Task Loop()
    {
        while (true)
        {
            try
            {
                await _work().ConfigureAwait(false);
            }
            catch
            {
                lock (_lock) { _running = null; _again = false; }
                throw;
            }

            // 判斷「要不要再跑」和「宣告跑完了」要在同一把鎖裡:分開的話,中間進來的
            // 請求會看到一個正要結束的 _running,掛上 _again 卻沒有人再跑。
            lock (_lock)
            {
                if (!_again)
                {
                    _running = null;
                    return;
                }
                _again = false;
            }
        }
    }
}
