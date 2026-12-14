using System.Windows;
using MCPHub.Core;

namespace MCPHub.App;

/// <summary>
/// 整個 app 共用的狀態。
///
/// 刻意不用 MVVM 的資料繫結,而是一個 Changed 事件加上各畫面自己重畫。
/// 原因很實際:開發機是 macOS,沒有辦法執行這個 app —— 繫結寫錯是執行期
/// 才會靜靜失敗的那種錯(WPF 的繫結失敗預設只寫到 Debug 輸出,不丟例外),
/// 而直接呼叫的程式碼編譯器抓得到。
/// </summary>
public sealed class AppState : IDisposable
{
    private readonly System.Threading.CancellationTokenSource _cts = new();
    private Task? _loop;
    private Task? _events;
    private readonly SerialRunner _refresher;
    private readonly CheckAllTracker _checkAll = new();

    /// <summary>事件連線通著沒。斷著的時候,有下游在連就改成兩秒輪詢一次,別讓「連線中…」掛著。</summary>
    private volatile bool _eventsConnected;

    /// <summary>
    /// 重新整理自己失敗時留下的訊息。成功時只清掉這一則 —— 動作失敗的原因要留到使用者
    /// 按掉為止,不能被緊接著(現在一有事件就跑)的重新整理蓋掉。
    /// </summary>
    private string? _refreshError;

    public AppState() => _refresher = new SerialRunner(FetchEverythingAsync);

    public BackendSupervisor Supervisor { get; } = new();

    public BackendSupervisor.State Backend => Supervisor.Current;
    public IReadOnlyList<HubClient.Server> Servers { get; private set; } = [];
    public IReadOnlyList<HubClient.HubAction> Actions { get; private set; } = [];
    public bool Paused { get; private set; }
    public string? LastError { get; private set; }

    /// <summary>
    /// 底部的短提示:做完、不用處理的事(「已新增「X」,抓到 12 個工具」)。幾秒後自己消失。
    /// 錯誤不走這裡 —— 錯誤要留著、要能處理,寫在列上或警示線。
    /// </summary>
    public ToastMessage? Toast { get; private set; }

    /// <summary>
    /// 決定該不該跳「下游異常」「有工具需要你確認」。放在這裡而不是系統匣:使用者自己按的
    /// 連線要在送出的當下就先確認掉(見 NotificationGate.Acknowledge)。只在 UI 執行緒上碰。
    /// </summary>
    public NotificationGate Notifications { get; } = new();

    public IReadOnlyList<HubClient.CustomTool> CustomTools { get; private set; } = [];
    public IReadOnlyList<HubClient.CompositeTool> CompositeTools { get; private set; } = [];
    public IReadOnlyList<HubClient.StepTool> StepTools { get; private set; } = [];
    public HubClient.CategoryOverview? Categories { get; private set; }
    public HubClient.ClaudePreview? ClaudePreview { get; private set; }
    public IReadOnlyList<HubClient.ClientTarget> Clients { get; private set; } = [];
    public HubClient.LogPage? Logs { get; private set; }
    public bool LogsErrorsOnly { get; private set; }

    /// <summary>每台下游的工具清單各自載入 —— 一次全抓要對每台開連線,很慢。</summary>
    private readonly Dictionary<string, IReadOnlyList<HubClient.Tool>> _tools = [];

    public IReadOnlyList<HubClient.Tool>? ToolsFor(string slug) =>
        _tools.TryGetValue(slug, out var t) ? t : null;

    /// <summary>狀態變了,畫面該重畫。一律在 UI 執行緒上發出。</summary>
    public event Action? Changed;

    public HubClient NewClient() => new(Supervisor.Token);

    public int Healthy => Servers.Count(s => s.Enabled && s.IsHealthy);
    public int Errored => Servers.Count(s => s.Enabled && s.IsErrored);
    public int PendingCount => Actions.Count(a => a.IsWaiting);
    public int TotalTools => Servers.Sum(s => s.ToolCount ?? 0);

    /// <summary>「全部檢查」那一批還沒連完。按鈕在這段期間寫「檢查中…」並停用。</summary>
    public bool CheckingAll => _checkAll.IsRunning(Servers);

    public void Boot()
    {
        Supervisor.StateChanged += _ =>
        {
            Raise();
            if (Supervisor.Current == BackendSupervisor.State.Ready) StartRefreshing();
        };
        Supervisor.Start();
    }

    private void StartRefreshing()
    {
        if (_loop is not null) return;
        _loop = Task.Run(async () =>
        {
            while (!_cts.IsCancellationRequested)
            {
                await RefreshAsync().ConfigureAwait(false);
                // 事件斷著、又有下游在連:兩秒看一次。平常靠事件,輪詢只是保險
                var fast = !_eventsConnected && Servers.Any(s => s.IsChecking);
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(fast ? 2 : 10), _cts.Token)
                              .ConfigureAwait(false);
                }
                catch (OperationCanceledException) { return; }
            }
        });
        StartListening();
    }

    // ── 即時事件 ──────────────────────────────────────────

    /// <summary>讀後端的 /events。斷線一秒後重連;輪詢一直都在,漏掉的事件只是慢一點,不會錯。</summary>
    private void StartListening()
    {
        if (_events is not null) return;
        var ct = _cts.Token;
        _events = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    using var c = NewClient();
                    await foreach (var ev in c.EventsAsync(ct).ConfigureAwait(false))
                    {
                        // 切回 UI 執行緒處理:通知的判斷只在那裡碰,BeginInvoke 也保住了事件的順序
                        OnUi(() => Handle(ev));
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                // 後端重啟中、還沒起來、連線被切斷:都是等一下再連。這個迴圈不能因為任何一種
                // 例外就此結束 —— 結束了也不會有人發現,只是畫面從此退回十秒輪詢。
                catch (Exception) { }
                _eventsConnected = false;
                try { await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
            }
        }, ct);
    }

    private void Handle(HubEvent ev)
    {
        switch (ev.Name)
        {
            case "ready":
                // (重新)連上了;斷線那段時間可能漏了事件,下面補一次重新整理
                _eventsConnected = true;
                break;
            case "server_status":
                if (ServerStatusEvent.TryParse(ev.Data) is { } status)
                {
                    // 自己按的失敗,原因就寫在那一列上,不另外跳「下游異常」。
                    // 一定要在重新整理之前:重新整理完系統匣會拿新的清單去比,決定要不要通知。
                    if (status.IsUserInitiated && status.Status == "error")
                    {
                        Notifications.Acknowledge(status.Slug);
                    }
                    if (status.ToastText is { } text) ShowToast(text);
                }
                break;
        }
        _ = RefreshAsync();
    }

    /// <summary>
    /// 給「使用者自己按的」連線用:送出前先確認掉,失敗時不跳「下游異常」。
    /// 只能在 UI 執行緒上呼叫(按鈕、系統匣選單都是)。
    /// </summary>
    public void UserIsWatching(string slug) => Notifications.Acknowledge(slug);

    public void ShowToast(string text, ToastKind kind = ToastKind.Done)
    {
        var message = new ToastMessage(Guid.NewGuid(), text, kind);
        Toast = message;
        Raise();
        _ = Task.Delay(TimeSpan.FromSeconds(3.5)).ContinueWith(_ =>
        {
            if (Toast?.Id != message.Id) return;   // 已經換成下一則了
            Toast = null;
            Raise();
        }, TaskScheduler.Default);
    }

    public void DismissToast()
    {
        if (Toast is null) return;
        Toast = null;
        Raise();
    }

    /// <summary>
    /// 重新整理。同時只跑一個:跑的途中又有人要(事件、輪詢、按鈕),跑完再補跑一次。
    ///
    /// 事件一來就重新整理,而事件常常一次來好幾個(全部檢查)。各跑各的話,先送出的
    /// 請求可能晚回來,把比較新的狀態蓋回「連線中…」。排成一列就不會。
    /// </summary>
    public Task RefreshAsync() => _refresher.RunAsync();

    private async Task FetchEverythingAsync()
    {
        try
        {
            using var c = NewClient();
            // 一次抓完再一起更新。分開抓會讓畫面短暫出現「下游已經更新、
            // 待確認還是舊的」那種對不起來的中間狀態。
            var servers = await c.ServersAsync(_cts.Token).ConfigureAwait(false);
            var actions = await c.ActionsAsync(_cts.Token).ConfigureAwait(false);
            var paused = await c.PausedAsync(_cts.Token).ConfigureAwait(false);
            // 工具數也一起抓:側邊欄一直顯示著這兩個計數,只在點進去時才載入的話,
            // 在那之前它們會是 0 —— 錯的數字比沒有數字更糟
            var custom = await c.CustomToolsAsync(_cts.Token).ConfigureAwait(false);
            var composite = await c.CompositeToolsAsync(_cts.Token).ConfigureAwait(false);

            Servers = servers;
            Actions = actions;
            Paused = paused;
            CustomTools = custom;
            CompositeTools = composite;
            if (LastError is not null && LastError == _refreshError) LastError = null;
            _refreshError = null;
            _checkAll.Settle(servers);
        }
        catch (OperationCanceledException) { return; }
        catch (Exception e) when (e is HubClient.HubException or System.Text.Json.JsonException)
        {
            _refreshError = e.Message;
            LastError = _refreshError;
        }
        Raise();
    }

    /// <summary>
    /// 先改本地狀態再送出:按下去要立刻反映,不能等一輪 round trip。
    /// 失敗就回捲,並把原因留在 LastError。
    /// </summary>
    public async Task SetPausedAsync(bool want)
    {
        var before = Paused;
        Paused = want;
        Raise();
        try
        {
            using var c = NewClient();
            Paused = await c.SetPausedAsync(want, _cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { return; }
        catch (HubClient.HubException e)
        {
            Paused = before;
            LastError = e.Message;
        }
        Raise();
    }

    public async Task SetServerEnabledAsync(string slug, bool enabled)
    {
        // 打開會讓後端當場連一次 —— 使用者正看著,連不上就寫在列上
        if (enabled) UserIsWatching(slug);
        try
        {
            using var c = NewClient();
            await c.SetEnabledAsync(slug, enabled, _cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { return; }
        catch (HubClient.HubException e) { LastError = e.Message; }
        await RefreshAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// 每台啟用的下游都在背景連,各自完成就各自更新(後端推事件)。
    /// 後端收下就回應;這裡記住是哪一批,「檢查中…」一直寫到這一批都有結果。
    /// </summary>
    public async Task CheckAllAsync()
    {
        if (CheckingAll) return;
        // 後端檢查的是「當下啟用的」那些,這裡記同一批
        var batch = Servers.Where(s => s.Enabled).Select(s => s.Slug).ToList();
        foreach (var slug in batch) UserIsWatching(slug);
        _checkAll.BeginSending();
        Raise();
        try
        {
            using var c = NewClient();
            await c.CheckAllAsync(_cts.Token).ConfigureAwait(false);
            _checkAll.Accepted(batch);
        }
        catch (OperationCanceledException) { _checkAll.EndSending(); return; }
        catch (HubClient.HubException e) { LastError = e.Message; }
        // 等這一輪重新整理(看得到 checking)再放開「送出中」,按鈕才不會閃回「全部檢查」
        await RefreshAsync().ConfigureAwait(false);
        _checkAll.EndSending();
        Raise();
    }

    public async Task CheckAsync(string slug)
    {
        UserIsWatching(slug);
        try
        {
            using var c = NewClient();
            await c.CheckAsync(slug, _cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { return; }
        catch (HubClient.HubException e) { LastError = e.Message; }
        await RefreshAsync().ConfigureAwait(false);
    }

    public async Task DecideAsync(string id, bool approve)
    {
        try
        {
            using var c = NewClient();
            await c.DecideAsync(id, approve, _cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { return; }
        catch (HubClient.HubException e) { LastError = e.Message; }
        await RefreshAsync().ConfigureAwait(false);
    }

    // ── 各區域自己的資料 ──────────────────────────────────

    public async Task LoadToolsAsync(string slug)
    {
        try
        {
            using var c = NewClient();
            _tools[slug] = await c.ToolsAsync(slug, _cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { return; }
        catch (HubClient.HubException e) { LastError = e.Message; }
        Raise();
    }

    public async Task LoadLogsAsync(int page = 1, bool errorsOnly = false)
    {
        try
        {
            using var c = NewClient();
            Logs = await c.LogsAsync(page, 50, errorsOnly, _cts.Token).ConfigureAwait(false);
            LogsErrorsOnly = errorsOnly;
        }
        catch (OperationCanceledException) { return; }
        catch (HubClient.HubException e) { LastError = e.Message; }
        Raise();
    }

    public async Task LoadCategoriesAsync(bool force = false)
    {
        if (Categories is not null && !force) return;
        try
        {
            using var c = NewClient();
            Categories = await c.CategoriesAsync(_cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { return; }
        catch (HubClient.HubException e) { LastError = e.Message; }
        Raise();
    }

    public async Task LoadClaudePreviewAsync(bool force = false)
    {
        if (ClaudePreview is not null && !force) return;
        try
        {
            using var c = NewClient();
            ClaudePreview = await c.PeekClaudeConfigAsync(_cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { return; }
        catch (HubClient.HubException e) { LastError = e.Message; }
        Raise();
    }

    public async Task LoadClientsAsync()
    {
        try
        {
            using var c = NewClient();
            Clients = await c.ClientsAsync(_cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { return; }
        catch (HubClient.HubException e) { LastError = e.Message; }
        Raise();
    }

    public async Task LoadStepToolsAsync()
    {
        try
        {
            using var c = NewClient();
            StepTools = await c.StepToolsAsync(_cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { return; }
        catch (HubClient.HubException e) { LastError = e.Message; }
        Raise();
    }

    /// <summary>把一則訊息送進視窗層級的警示線。錯誤是全域的,不屬於某一頁。</summary>
    public void Report(string message)
    {
        LastError = message;
        Raise();
    }

    public void ClearError()
    {
        LastError = null;
        Raise();
    }

    /// <summary>
    /// 輪詢跑在背景執行緒,但畫面只能在 UI 執行緒上動 —— 統一在這裡切回去,
    /// 訂閱者才不必各自記得這件事。
    /// </summary>
    private void Raise()
    {
        var app = Application.Current;
        if (app is null) return;
        if (app.Dispatcher.CheckAccess()) Changed?.Invoke();
        else app.Dispatcher.BeginInvoke(() => Changed?.Invoke());
    }

    /// <summary>
    /// 輪詢與事件在背景執行緒,通知的判斷與提示的計時要回到 UI 執行緒。
    /// 沒有 Application 的時候(單元測試)直接執行。
    /// </summary>
    private static void OnUi(Action action)
    {
        var app = Application.Current;
        if (app is null || app.Dispatcher.CheckAccess()) action();
        else app.Dispatcher.BeginInvoke(action);
    }

    public void Dispose()
    {
        _cts.Cancel();
        Supervisor.Dispose();
        _cts.Dispose();
    }
}

public enum ToastKind
{
    /// <summary>做完了(打勾)。</summary>
    Done,
    /// <summary>接下來在別的地方(例如瀏覽器)繼續。</summary>
    Info,
}

/// <summary>底部短提示的內容。Id 讓同一句話連續出現兩次時也會重新計時、重新出現。</summary>
public sealed record ToastMessage(Guid Id, string Text, ToastKind Kind);
