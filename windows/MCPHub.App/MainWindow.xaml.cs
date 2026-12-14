using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using MCPHub.App.Controls;
using MCPHub.Core;

namespace MCPHub.App;

public partial class MainWindow : Window
{
    internal enum Section { Servers, Tools, Logs, Actions, Custom, Composite, Settings }

    private readonly AppState _state;
    private Section _section = Section.Servers;

    /// <summary>
    /// XAML 建好之前不要重畫。RadioButton 的 IsChecked="True" 會在
    /// InitializeComponent() 進行中就觸發 Checked,那時具名元素都還是 null。
    /// </summary>
    private bool _ready;

    public MainWindow(AppState state)
    {
        _state = state;
        InitializeComponent();
        BuildNav();
        _ready = true;
        _state.Changed += Refresh;
        Closed += (_, _) => _state.Changed -= Refresh;
        Refresh();
    }

    /// <summary>截圖用:直接切到某個區域。正常操作走側邊欄。</summary>
    internal void Select(Section section) => Nav(section).IsChecked = true;

    // ── 側邊欄 ────────────────────────────────────────────
    //
    // 不放圖示。macOS 版有 SF Symbols,Windows 對應的是 Segoe Fluent Icons,
    // 但碼位猜錯就會渲染成一個空方框 —— 而我沒有 Windows 可以先看一眼。
    // 錯的圖示比沒有圖示糟,文字加計數本來就讀得懂。

    private readonly Dictionary<Section, TextBlock> _navCounts = [];

    private RadioButton Nav(Section s) => s switch
    {
        Section.Servers => NavServers,
        Section.Tools => NavTools,
        Section.Logs => NavLogs,
        Section.Actions => NavActions,
        Section.Custom => NavCustom,
        Section.Composite => NavComposite,
        _ => NavSettings,
    };

    private static string Label(Section s) => s switch
    {
        Section.Servers => "下游",
        Section.Tools => "工具",
        Section.Logs => "記錄",
        Section.Actions => "待確認",
        Section.Custom => "自訂工具",
        Section.Composite => "複合工具",
        _ => "設定",
    };

    private void BuildNav()
    {
        foreach (var s in Enum.GetValues<Section>())
        {
            var grid = new Grid();
            grid.ColumnDefinitions.Add(
                new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var label = new TextBlock
            {
                Text = Label(s),
                FontFamily = (FontFamily)FindResource("UiFont"),
                FontSize = 13,
                VerticalAlignment = VerticalAlignment.Center,
            };
            // 側邊欄只建一次:用固定的筆刷的話,系統從深色切到淺色後字還是深色那組的近白色,
            // 在淺色底上幾乎看不見。資源參照才會跟著主題換。
            label.SetResourceReference(TextBlock.ForegroundProperty, "Ink");
            var count = new TextBlock
            {
                Style = Ui.Style(this, "MonoNumber"),
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(count, 1);
            grid.Children.Add(label);
            grid.Children.Add(count);

            Nav(s).Content = grid;
            _navCounts[s] = count;
        }
    }

    private void OnNavChanged(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        foreach (var s in Enum.GetValues<Section>())
        {
            if (ReferenceEquals(sender, Nav(s))) { _section = s; break; }
        }
        ResetSectionState();
        Refresh();
    }

    private void OnSupplyToggled(object sender, RoutedEventArgs e) =>
        _ = _state.SetPausedAsync(SupplySwitch.IsChecked != true);

    private void OnResume(object sender, RoutedEventArgs e) => _ = _state.SetPausedAsync(false);

    private void OnDismissError(object sender, RoutedEventArgs e) => _state.ClearError();

    private void OnToastClicked(object sender, MouseButtonEventArgs e) => _state.DismissToast();

    // ── 重畫 ──────────────────────────────────────────────

    // ── 右邊的面板 ────────────────────────────────────────
    //
    // 畫面是整個重建的,而現在一有事件就重新整理(全部檢查會一口氣來好幾個)。
    // 右邊的編輯器跟著重建的話,打到一半的字、游標、焦點全部不見 —— 去瀏覽器複製
    // token 回來,剛填的網址已經被洗掉了。所以右邊顯示的還是同一個東西時,整塊留著。

    /// <summary>右邊面板現在顯示的是什麼(「server:」= 新增下游、「server:abc」= 編輯 abc…)。</summary>
    private string? _detailKey;
    private bool _detailClaimed;

    /// <summary>
    /// 這一頁要用右邊的面板顯示 key。回傳 true 代表它本來就在顯示 key,整塊留著 ——
    /// 呼叫端不用再畫一次。keep = false 時一律重建。
    /// </summary>
    private bool ClaimDetail(string key, bool keep = true)
    {
        _detailClaimed = true;
        if (keep && _detailKey == key && Detail.Children.Count > 0) return true;
        Detail.Children.Clear();
        _detailKey = key;
        return false;
    }

    /// <summary>
    /// 使用者正在右邊的某個輸入框裡打字(焦點在那裡,視窗切到背景也算)。
    /// 給內容會跟著資料變的面板(設定)用:沒在打字就照常重建,資料才會更新。
    /// </summary>
    private bool TypingInDetail()
    {
        if (FocusManager.GetFocusedElement(this) is not DependencyObject focused) return false;
        if (focused is not (TextBoxBase or PasswordBox)) return false;
        for (DependencyObject? d = focused; d is not null;
             d = VisualTreeHelper.GetParent(d) ?? LogicalTreeHelper.GetParent(d))
        {
            if (ReferenceEquals(d, Detail)) return true;
        }
        return false;
    }

    private void Refresh()
    {
        if (!_ready) return;
        RefreshChrome();
        Rows.Children.Clear();
        PageActions.Children.Clear();
        ShowDetail(false);
        PageTitle.Text = Label(_section);
        FooterText.Text = "";
        _detailClaimed = false;

        if (_state.Backend != BackendSupervisor.State.Ready)
        {
            PageTitle.Text = "後端";
            Rows.Children.Add(BackendNotReady());
        }
        else
        {
            switch (_section)
            {
                case Section.Servers: BuildServers(); break;
                case Section.Tools: BuildTools(); break;
                case Section.Logs: BuildLogs(); break;
                case Section.Actions: BuildActions(); break;
                case Section.Custom: BuildCustom(); break;
                case Section.Composite: BuildComposite(); break;
                default: BuildSettings(); break;
            }
        }

        // 這一輪沒有人要右邊的面板:收掉
        if (!_detailClaimed)
        {
            Detail.Children.Clear();
            _detailKey = null;
        }

        // 清單是空的、而右邊正開著編輯器時,左邊那一欄就只是一塊佔著寬度的空白。
        // 讓編輯器吃掉整個寬度 —— 表單本來就需要位置。
        if (DetailCol.Width.Value > 0 && Rows.Children.Count == 0)
        {
            ListCol.Width = new GridLength(0);
            SplitCol.Width = new GridLength(0);
            DetailCol.Width = new GridLength(1, GridUnitType.Star);
        }
        else
        {
            ListCol.Width = new GridLength(1, GridUnitType.Star);
        }
    }

    /// <summary>
    /// 右邊的編輯區。沒有東西要編時整欄收成 0,清單就佔滿整個寬度 ——
    /// 空的編輯區和空的清單欄是同一件事講兩次。
    /// </summary>
    private void ShowDetail(bool on, double width = 430)
    {
        DetailCol.Width = on ? new GridLength(width) : new GridLength(0);
        SplitCol.Width = on ? new GridLength(1) : new GridLength(0);
    }

    /// <summary>側邊欄計數、總開關、兩條警示線 —— 和目前在哪一頁無關。</summary>
    private void RefreshChrome()
    {
        Count(Section.Servers, _state.Servers.Count);
        Count(Section.Tools, _state.TotalTools);
        Count(Section.Logs, null);
        // 待確認是唯一需要動手的東西 —— 有值時著色,沒值時連 0 都不放
        Count(Section.Actions, _state.PendingCount, attention: true);
        Count(Section.Custom, _state.CustomTools.Count);
        Count(Section.Composite, _state.CompositeTools.Count);
        Count(Section.Settings, null);

        SupplySwitch.IsChecked = !_state.Paused;
        SupplyDot.Fill = _state.Paused ? Ui.Brush(this, "Off") : Ui.Brush(this, "Ok");
        SupplyLabel.Text = _state.Paused ? "已暫停" : "供應中";
        SupplyLabel.Foreground = _state.Paused
            ? Ui.Brush(this, "Ink3") : Ui.Brush(this, "Ink2");

        // 有事才浮上來。一切正常時這兩行完全不存在
        PausedAlert.Text = "已暫停 —— Claude 目前看不到任何工具";
        PausedAlert.Visibility = _state.Paused ? Visibility.Visible : Visibility.Collapsed;

        ErrorAlert.Text = _state.LastError ?? "";
        ErrorAlert.Visibility = _state.LastError is null
            ? Visibility.Collapsed : Visibility.Visible;

        UpdateToast();
    }

    // ── 底部提示 ──────────────────────────────────────────

    private Guid? _toastShown;
    private static readonly Duration ToastFade = TimeSpan.FromMilliseconds(180);

    private void UpdateToast()
    {
        var toast = _state.Toast;
        if (toast?.Id == _toastShown) return;
        _toastShown = toast?.Id;
        // 系統設定關掉了動畫效果就直接出現、直接消失
        var animate = SystemParameters.ClientAreaAnimation;

        if (toast is null)
        {
            if (!animate || ToastHost.Visibility != Visibility.Visible)
            {
                ToastHost.Visibility = Visibility.Collapsed;
                return;
            }
            var fade = new DoubleAnimation(0, ToastFade);
            fade.Completed += (_, _) =>
            {
                if (_state.Toast is null) ToastHost.Visibility = Visibility.Collapsed;
            };
            ToastHost.BeginAnimation(OpacityProperty, fade);
            return;
        }

        ToastText.Text = toast.Text;
        // Segoe Fluent Icons:E73E 打勾(做完了)、E8A7 開到別的視窗(接下來在瀏覽器)
        ToastGlyph.Text = toast.Kind == ToastKind.Done ? "\uE73E" : "\uE8A7";
        ToastHost.Visibility = Visibility.Visible;
        if (animate)
        {
            ToastHost.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, ToastFade));
            ToastShift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(8, 0, ToastFade)
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            });
        }
        else
        {
            ToastHost.BeginAnimation(OpacityProperty, null);
            ToastHost.Opacity = 1;
        }

        // 提示幾秒就消失,看不到畫面的人來不及去找它 —— 請螢幕報讀直接唸出來
        if (AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
        {
            UIElementAutomationPeer.CreatePeerForElement(ToastText)
                ?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        }
    }

    /// <summary>底部狀態列。alert 是要人注意的那一段(「2 台連不上」),紅字接在後面。</summary>
    private void SetFooter(string text, string? alert = null)
    {
        FooterText.Inlines.Clear();
        FooterText.Inlines.Add(new Run(text));
        if (alert is null) return;
        FooterText.Inlines.Add(new Run("\u2003"));
        FooterText.Inlines.Add(new Run(alert) { Foreground = Ui.Brush(this, "Down") });
    }

    private void Count(Section s, int? value, bool attention = false)
    {
        var box = _navCounts[s];
        var hot = attention && value > 0;
        box.Text = value is null || (attention && value == 0) ? "" : value.Value.ToString();
        box.Foreground = hot ? Ui.Brush(this, "Warn") : Ui.Brush(this, "Ink3");
        box.FontWeight = hot ? FontWeights.SemiBold : FontWeights.Normal;
    }

    // ── 待確認 ────────────────────────────────────────────

    private void BuildActions()
    {
        var waiting = _state.Actions.Where(a => a.IsWaiting).ToList();
        foreach (var a in waiting)
        {
            var id = a.Id;
            Rows.Children.Add(new HubRow
            {
                // 待確認一律是琥珀:它不是壞掉,是在等人
                Health = Controls.Health.Warn,
                Title = a.Tool,
                Detail = Moment(a.CreatedAt),
                DetailIsMachine = true,
                Trailing = Ui.Row(
                    Ui.Button(this, "拒絕", "Quiet", () => _ = _state.DecideAsync(id, false)),
                    Ui.Button(this, "核准", "Primary", () => _ = _state.DecideAsync(id, true))),
            });
        }

        if (waiting.Count == 0)
        {
            Rows.Children.Add(Ui.Empty(this, "沒有待確認的操作",
                "被標記成「需人工確認」的工具,Claude 呼叫時會停在這裡等你核准。"));
        }

        FooterText.Text = $"{waiting.Count} 筆待處理,共 {_state.Actions.Count} 筆";
    }

    // ── 零件 ──────────────────────────────────────────────

    /// <summary>
    /// 後端回的是 ISO 8601。那個 T 是給機器看的分隔符,人讀起來只是噪音 ——
    /// 換成空格。解析不了就原樣顯示,不要為了好看把資訊吃掉。
    /// </summary>
    private static string Moment(string iso) =>
        DateTime.TryParse(iso, out var t) ? t.ToString("yyyy-MM-dd HH:mm:ss") : iso;

    private UIElement BackendNotReady()
    {
        var text = _state.Backend switch
        {
            BackendSupervisor.State.Starting => "後端啟動中…",
            BackendSupervisor.State.Failed => _state.Supervisor.FailureReason,
            _ => "後端未啟動",
        };
        var panel = Ui.Empty(this,
            _state.Backend == BackendSupervisor.State.Failed ? "後端啟動失敗" : "正在啟動",
            text);
        if (_state.Backend == BackendSupervisor.State.Failed)
        {
            panel.Children.Add(Ui.Button(this, "重試", "Primary",
                () => _state.Supervisor.Start()));
        }
        return panel;
    }
}
