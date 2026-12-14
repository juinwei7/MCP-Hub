using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using MCPHub.App.Controls;
using MCPHub.Core;

namespace MCPHub.App;

/// <summary>下游:清單、新增、編輯。</summary>
public partial class MainWindow
{
    private string? _editingServer;      // null = 沒在編輯;"" = 新增
    private string _toolsServer = "";    // 「工具」那頁目前看的是哪一台

    /// <summary>
    /// 截圖用:把「新增」的編輯器打開。編輯器是這個 app 最複雜的版面,
    /// 而示範資料裡沒有自訂 / 複合工具,不主動打開的話那些表單一張圖都渲染不到。
    /// </summary>
    internal void OpenNewEditor()
    {
        switch (_section)
        {
            case Section.Servers: _editingServer = ""; break;
            case Section.Custom: _customEditing = ""; break;
            case Section.Composite: _compositeEditing = ""; break;
            default: return;
        }
        Refresh();
    }

    /// <summary>換頁時把各區域自己的暫存狀態清掉,免得切回來看到上次的編輯中內容。</summary>
    private void ResetSectionState()
    {
        _editingServer = null;
        _customEditing = null;
        _compositeEditing = null;
        _settingsTab = SettingsTab.General;
    }

    // ── 清單 ──────────────────────────────────────────────

    /// <summary>
    /// 這一列正在送出、還沒回來的動作(刪除、開關、準備授權)。連下游的進度不在這裡 ——
    /// 那是後端的 checking 狀態,系統匣、其他 client 看到的是同一件事。
    /// </summary>
    private readonly Dictionary<string, string> _working = new(StringComparer.Ordinal);

    private void BuildServers()
    {
        var checkingAll = _state.CheckingAll;
        var nothingToCheck = !_state.Servers.Any(s => s.Enabled);
        var checkAll = Ui.Button(this, checkingAll ? "檢查中…" : "全部檢查", "Quiet",
            () => _ = _state.CheckAllAsync());
        checkAll.IsEnabled = !checkingAll && !nothingToCheck;
        checkAll.ToolTip = nothingToCheck ? "沒有啟用中的下游" : "重新連每一台啟用中的下游";
        ToolTipService.SetShowOnDisabled(checkAll, true);
        var checkAllHost = Ui.WithSpinner(checkAll, out var showSpinner);
        showSpinner(checkingAll);
        PageActions.Children.Add(checkAllHost);
        PageActions.Children.Add(Ui.Button(this, "新增下游", "Primary", () =>
        {
            _editingServer = "";
            Refresh();
        }));

        foreach (var s in _state.Servers)
        {
            Rows.Children.Add(ServerRow(s));
        }

        if (_state.Servers.Count == 0 && _editingServer is null)
        {
            Rows.Children.Add(Ui.Empty(this, "還沒有下游",
                "下游是 Claude 實際要用的 MCP server。加進來之後,它們的工具會一起從 Hub 出去。"));
        }

        // 連不上的那一列自己就是紅的、寫原因、帶「編輯」「重新檢查」;上面不再多一條同樣內容的
        // 警示線。列表長到那一列捲出畫面時,底部的狀態列還寫著幾台連不上。
        var on = _state.Servers.Count(s => s.Enabled);
        var troubled = _state.Servers.Count(s => s.Enabled && s.IsErrored);
        SetFooter($"{_state.Servers.Count} 台,{on} 台啟用",
                  troubled > 0 ? $"{troubled} 台連不上" : null);

        if (_editingServer is not null) BuildServerEditor(_editingServer);
    }

    private HubRow ServerRow(HubClient.Server s)
    {
        var slug = s.Slug;
        var look = ServerRowLook.For(s, _working.GetValueOrDefault(slug));
        var trailing = new StackPanel { Orientation = Orientation.Horizontal };

        if (look.Progress is not null)
        {
            // 小轉圈 + 灰字,佔掉工具數的位置
            trailing.Children.Add(new Spinner(12) { Margin = new Thickness(0, 0, 6, 0) });
            trailing.Children.Add(new TextBlock
            {
                Text = look.Progress,
                Style = Ui.Style(this, "Meta"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 12, 0),
            });
        }
        else if (!look.Broken && s.ToolCount is int n)
        {
            // 壞掉的那一列不放工具數:那是上一次連上時的數字,不是現在的
            trailing.Children.Add(new TextBlock
            {
                Text = $"{n} 工具",
                Style = Ui.Style(this, "Meta"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 12, 0),
            });
        }

        // 自己送出的動作還沒回來時,動作按鈕先收起來,免得重複按
        if (!look.Busy)
        {
            // 連不上(或還不知道)的那一列直接帶修復的入口,不用去找
            if (look.CanRecheck)
            {
                trailing.Children.Add(Ui.Button(this, "重新檢查", "Quiet", () => Check(slug)));
            }
            // OAuth 的下游要能重新授權 —— token 會過期,而過期之後除了重新授權
            // 沒有別的辦法。表單裡本來就寫著「用 OAuth 授權完成登入」,
            // 沒有這顆按鈕的話那句話是在指一個不存在的東西。
            if (s.Transport == "http" && s.AuthType == "oauth")
            {
                trailing.Children.Add(Ui.Button(this, "OAuth 授權", "Quiet",
                    () => _ = StartOAuth(slug, s.Name)));
                // 授權伺服器可能已經忘了我們註冊過的 client(註冊過期、資料庫重建、
                // 換環境)。那時 client_info 結構上仍然合法,自動清除看不出來 ——
                // 使用者只會在瀏覽器看到 invalid_client。沒有這顆的話,唯一的辦法
                // 是刪掉整台下游重加,連帶失去工具開關與分類。
                trailing.Children.Add(Ui.Button(this, "清除授權", "Quiet",
                    () => _ = ResetOAuth(slug, s.Name)));
            }
            var edit = Ui.Button(this, "編輯", "Quiet", () =>
            {
                _editingServer = slug;
                Refresh();
            });
            edit.ToolTip = "改網址、金鑰或指令";
            trailing.Children.Add(edit);
        }

        trailing.Children.Add(new Border { Width = 10 });
        var toggle = Ui.Switch(this, s.Enabled, on => SetEnabled(slug, on));
        toggle.IsEnabled = !look.Busy;
        System.Windows.Automation.AutomationProperties.SetName(toggle, $"啟用「{s.Name}」");
        trailing.Children.Add(toggle);

        var row = new HubRow
        {
            Health = look.Health switch
            {
                RowHealth.Ok => Controls.Health.Ok,
                RowHealth.Down => Controls.Health.Down,
                RowHealth.Off => Controls.Health.Off,
                RowHealth.Checking => Controls.Health.Checking,
                _ => Controls.Health.Warn,
            },
            Title = s.Name,
            // 異常時第二行從等寬的網址換成系統字的錯誤原因 —— 字體本身就說明了那是給人看的
            // 訊息,不是機器產生的識別碼。連線中仍然顯示網址:那正是它在連的地方。
            Detail = look.Broken && s.StatusDetail.Length > 0 ? s.StatusDetail : Target(s),
            DetailIsMachine = !(look.Broken && s.StatusDetail.Length > 0),
            Dimmed = !s.Enabled,
            Trailing = trailing,
        };
        System.Windows.Automation.AutomationProperties.SetName(row, s.Name);
        return row;
    }

    // ── 列上的動作 ────────────────────────────────────────
    // 連下游的那些(檢查、打開開關)後端會先標成 checking 再回應,所以送出之後重新整理
    // 一次,那一列就從後端的狀態接手顯示進度;做完時後端推事件,再更新一次。

    private void SetEnabled(string slug, bool on) =>
        _ = RunRow(slug, on ? "啟用中…" : "停用中…", () => _state.SetServerEnabledAsync(slug, on));

    private void Check(string slug) =>
        _ = RunRow(slug, "連線中…", () => _state.CheckAsync(slug));

    /// <summary>
    /// 這一列送出一個動作:送出到回來之間寫著 label、動作按鈕收起來;回來時後端的狀態接手。
    /// 失敗的原因交給 op 自己放進警示線(AppState 的動作都會這樣做)。
    /// </summary>
    private async Task RunRow(string slug, string label, Func<Task> op)
    {
        _working[slug] = label;
        Refresh();
        try
        {
            await op().ConfigureAwait(true);
        }
        catch (HubClient.HubException e) { Fail(e.Message); }
        finally
        {
            _working.Remove(slug);
            Refresh();
        }
    }

    /// <summary>清單上顯示的位址。http 顯示主機,stdio 顯示指令。</summary>
    private static string Target(HubClient.Server s)
    {
        if (s.Transport == "stdio") return s.BaseUrl;
        // 協定對辨識沒有幫助,而且會把有用的路徑擠掉
        var url = s.BaseUrl;
        foreach (var prefix in new[] { "https://", "http://" })
        {
            if (url.StartsWith(prefix, StringComparison.Ordinal)) return url[prefix.Length..];
        }
        return url;
    }

    // ── 編輯器 ────────────────────────────────────────────
    //
    // 表單依 transport 換欄位。http 要網址與授權方式,stdio 要指令、參數、
    // 環境變數 —— 兩者同時顯示的話,永遠有一半是灰的,看起來像壞掉。

    private void BuildServerEditor(string slug)
    {
        var isNew = slug.Length == 0;
        var existing = isNew ? null : _state.Servers.FirstOrDefault(s => s.Slug == slug);
        if (!isNew && existing is null) { _editingServer = null; return; }

        ShowDetail(true);
        // 同一個編輯器還開著:整塊留著(打到一半的字、焦點都在),不重建
        if (ClaimDetail($"server:{slug}")) return;

        Detail.Children.Add(Ui.Heading(this, isNew ? "新增下游" : $"編輯「{existing!.Name}」"));

        var name = Ui.Input(this, existing?.Name ?? "");
        Detail.Children.Add(Ui.Field(this, "名稱", name));

        var slugBox = Ui.Input(this, isNew ? "" : slug);
        slugBox.IsEnabled = isNew;
        Detail.Children.Add(Ui.Field(this, "識別碼", slugBox,
            isNew ? "留空自動從名稱產生。建立後不可更改。" : "識別碼建立後不可更改。"));

        var transport = Ui.Choice(this, ["http", "stdio"], existing?.Transport ?? "http");
        Detail.Children.Add(Ui.Field(this, "連線方式", transport));

        // 依 transport 換欄位。用一個容器裝,切換時只重建這一塊
        var variable = new StackPanel();
        Detail.Children.Add(variable);

        var url = Ui.Input(this, existing?.Transport == "stdio" ? "" : existing?.BaseUrl ?? "");
        var auth = Ui.Choice(this, ["none", "bearer", "oauth"], existing?.AuthType ?? "none");
        // token 用圓點顯示:它是金鑰,不該攤在畫面上
        var token = Ui.Password(this);
        var command = Ui.Input(this, existing?.Transport == "stdio" ? existing.BaseUrl : "");
        var args = Ui.Code(this, "[]", 60);
        var env = Ui.Code(this, "{}", 60);

        void Rebuild()
        {
            variable.Children.Clear();
            if ((string)transport.SelectedItem == "http")
            {
                variable.Children.Add(Ui.Field(this, "網址", url, "例如 https://example.com/mcp"));
                variable.Children.Add(Ui.Field(this, "授權", auth));
                if ((string)auth.SelectedItem == "bearer")
                {
                    variable.Children.Add(Ui.Field(this, "Token", token,
                        existing?.HasToken == true
                            ? "已設定。留空代表不動,想清除就填一個空白後儲存。"
                            : "會加密後存在本機。"));
                }
                else if ((string)auth.SelectedItem == "oauth")
                {
                    variable.Children.Add(Ui.Text(this,
                        "建立之後回到清單,用「OAuth 授權」完成登入。", "Meta", wrap: true));
                }
            }
            else
            {
                variable.Children.Add(Ui.Field(this, "指令", command, "例如 npx"));
                variable.Children.Add(Ui.Field(this, "參數", args,
                    """JSON 陣列,例如 ["-y", "@modelcontextprotocol/server-filesystem", "C:\\path"]"""));
                variable.Children.Add(Ui.Field(this, "環境變數", env,
                    existing?.Transport == "stdio"
                        ? "JSON 物件。已設定的值不會顯示在這裡 —— 那是金鑰。留空儲存會保留原本的。"
                        : "JSON 物件,裡面可能有金鑰,會加密後存在本機。"));
                variable.Children.Add(Ui.Text(this,
                    "指令會在這台機器上執行,所需的執行環境(node、git 等)要先裝好。",
                    "Meta", wrap: true));
            }
        }

        Detail.Children.Add(Ui.Divider(this));

        // 底下一排:左邊是刪除(編輯時)和「還缺什麼」,右邊是取消、儲存
        var bar = new Grid();
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        if (!isNew)
        {
            var del = Ui.Button(this, "刪除", "Quiet", () => _ = DeleteServer(slug, existing!.Name));
            // 跟著主題換:編輯器開著時不重建,固定的筆刷在切換淺色 / 深色後會留在舊的那一組
            del.SetResourceReference(ForegroundProperty, "Down");
            del.Margin = new Thickness(0, 0, 8, 0);
            bar.Children.Add(del);
        }

        // 不能存的時候說為什麼,不要只是把按鈕灰掉
        var missing = new TextBlock
        {
            Style = Ui.Style(this, "Meta"),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(4, 0, 8, 0),
        };
        Grid.SetColumn(missing, 1);
        bar.Children.Add(missing);

        var cancel = Ui.Button(this, "取消", "Quiet", () =>
        {
            _editingServer = null;
            Refresh();
        });
        var saveLabel = isNew ? "新增" : "儲存";
        Button? save = null;
        Action<bool> showSpinner = _ => { };
        save = Ui.Button(this, saveLabel, "Primary", () =>
        {
            // 存檔只是一瞬間的事:按下去存好就關,連下游在背景做,清單那一列會寫「連線中…」。
            // 存的那一下還是要有回饋 —— 只把按鈕灰掉看起來像當掉。
            save!.Content = isNew ? "新增中…" : "儲存中…";
            save.IsEnabled = false;
            cancel.IsEnabled = false;
            showSpinner(true);
            _ = SaveServer(isNew, slug, name.Text, slugBox.Text,
                           (string)transport.SelectedItem, url.Text,
                           (string)auth.SelectedItem, token.Password,
                           command.Text, args.Text, env.Text,
                           restore: () =>
                           {
                               save.Content = saveLabel;
                               cancel.IsEnabled = true;
                               showSpinner(false);
                               Validate();
                           });
        });
        var actions = new StackPanel { Orientation = Orientation.Horizontal };
        actions.Children.Add(cancel);
        actions.Children.Add(Ui.WithSpinner(save, out showSpinner));
        Grid.SetColumn(actions, 2);
        bar.Children.Add(actions);
        Detail.Children.Add(bar);

        void Validate()
        {
            var why = ServerForm.Missing(name.Text, (string)transport.SelectedItem,
                                         url.Text, command.Text);
            missing.Text = why ?? "";
            if (cancel.IsEnabled) save.IsEnabled = why is null;   // 存檔中不要被打開
        }

        transport.SelectionChanged += (_, _) => { Rebuild(); Validate(); };
        auth.SelectionChanged += (_, _) => Rebuild();
        name.TextChanged += (_, _) => Validate();
        url.TextChanged += (_, _) => Validate();
        command.TextChanged += (_, _) => Validate();
        Rebuild();
        Validate();
    }

    private async Task SaveServer(bool isNew, string slug, string name, string wantedSlug,
                                  string transport, string url, string auth, string token,
                                  string command, string argsJson, string envJson,
                                  Action restore)
    {
        var body = new Dictionary<string, object?>
        {
            ["name"] = name.Trim(),
            ["transport"] = transport,
            ["base_url"] = transport == "http" ? url.Trim() : "",
            ["auth_type"] = transport == "http" ? auth : "none",
            ["command"] = transport == "stdio" ? command.Trim() : "",
        };

        if (transport == "stdio")
        {
            if (!TryJson<JsonArray>(argsJson, "參數", out var parsedArgs)) { restore(); return; }
            body["args"] = parsedArgs;
            // 省略 env 代表不動;有填才送,免得把既有的金鑰清成空的
            var envText = envJson.Trim();
            if (envText.Length > 0 && envText != "{}")
            {
                if (!TryJson<JsonObject>(envText, "環境變數", out var parsedEnv)) { restore(); return; }
                body["env"] = parsedEnv;
            }
        }
        else
        {
            body["args"] = new JsonArray();
        }

        // bearer_token 省略代表不動,送空字串代表清除
        if (transport == "http" && auth == "bearer" && token.Length > 0)
        {
            body["bearer_token"] = token.Trim();
        }

        try
        {
            using var c = _state.NewClient();
            // 後端存好就回(連線在背景),所以這裡很快;連不上的原因會寫在那一列上
            var saved = isNew
                ? await c.CreateServerAsync(WithSlug(body, wantedSlug)).ConfigureAwait(true)
                : await c.UpdateServerAsync(slug, body).ConfigureAwait(true);
            _state.UserIsWatching(saved.Slug);
            _editingServer = null;
            Refresh();
            await _state.RefreshAsync().ConfigureAwait(true);
        }
        catch (HubClient.HubException e)
        {
            Fail(e.Message);
            restore();
        }
    }

    private static Dictionary<string, object?> WithSlug(Dictionary<string, object?> body,
                                                        string wantedSlug)
    {
        var s = wantedSlug.Trim();
        if (s.Length > 0) body["slug"] = s;
        return body;
    }

    /// <summary>
    /// 開瀏覽器完成 OAuth。授權視窗一定要是使用者自己的瀏覽器 ——
    /// 內嵌 webview 看起來比較整合,但使用者沒辦法確認網址列,
    /// 那正是釣魚最愛的形狀。
    ///
    /// 授權完由後端接住 callback、自己連線抓工具,推事件回來:那一列寫「授權完成,連線中…」,
    /// 連好時底部提示「「X」授權完成,抓到 N 個工具」。不用再回來按什麼。
    /// </summary>
    private Task StartOAuth(string slug, string name) =>
        // 後端要先探查授權伺服器、動態註冊,可能要好幾秒
        RunRow(slug, "準備授權…", async () =>
        {
            _state.UserIsWatching(slug);
            using var c = _state.NewClient();
            var start = await c.StartOAuthAsync(slug).ConfigureAwait(true);
            // 網址是空的:已經有有效的 token,不用到瀏覽器(後端已經連好,事件會帶結果)
            if (start.AuthorizationUrl.Length == 0) return;
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = start.AuthorizationUrl,
                    UseShellExecute = true,
                });
                _state.ShowToast($"已在瀏覽器打開「{name}」的授權頁,完成後會自動連線", ToastKind.Info);
            }
            catch (System.ComponentModel.Win32Exception e)
            {
                Fail($"打不開瀏覽器:{e.Message}");
            }
        });

    private async Task ResetOAuth(string slug, string name)
    {
        if (MessageBox.Show(
                $"清除「{name}」的 OAuth 註冊與 token?\n\n"
                + "下游本身與它的工具設定都會保留。清除後要再按一次「OAuth 授權」。",
                "MCP Hub", MessageBoxButton.OKCancel, MessageBoxImage.Warning)
            != MessageBoxResult.OK) return;
        await RunRow(slug, "清除授權中…", async () =>
        {
            using var c = _state.NewClient();
            await c.ResetOAuthAsync(slug).ConfigureAwait(true);
            // 做完了、不用處理:是提示,不是錯誤
            _state.ShowToast($"已清除「{name}」的授權,再按一次「OAuth 授權」會重新註冊");
            await _state.RefreshAsync().ConfigureAwait(true);
        }).ConfigureAwait(true);
    }

    private async Task DeleteServer(string slug, string name)
    {
        var confirm = MessageBox.Show(
            $"刪除「{name}」?連同它的工具設定與授權一起移除,無法復原。",
            "MCP Hub", MessageBoxButton.OKCancel, MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.OK) return;

        // 編輯器先關,那一列寫「刪除中…」直到它從清單上消失
        _editingServer = null;
        await RunRow(slug, "刪除中…", async () =>
        {
            using var c = _state.NewClient();
            await c.DeleteServerAsync(slug).ConfigureAwait(true);
            await _state.RefreshAsync().ConfigureAwait(true);
        }).ConfigureAwait(true);
    }

    // ── 共用 ──────────────────────────────────────────────

    /// <summary>把錯誤送進視窗層級的警示線。錯誤是全域的,不該只在某一頁看得到。</summary>
    private void Fail(string message)
    {
        _state.Report(message);
    }

    /// <summary>
    /// 解析使用者填的 JSON。失敗時講清楚是哪一個欄位 ——
    /// 只說「JSON 格式錯誤」的話,表單上有三個 JSON 欄位,等於沒說。
    /// </summary>
    private bool TryJson<T>(string text, string field, out T? value) where T : JsonNode
    {
        value = null;
        var trimmed = text.Trim();
        if (trimmed.Length == 0)
        {
            value = (T?)(JsonNode?)(typeof(T) == typeof(JsonArray)
                ? new JsonArray() : new JsonObject());
            return true;
        }
        try
        {
            if (JsonNode.Parse(trimmed) is T parsed) { value = parsed; return true; }
            Fail($"「{field}」必須是 {(typeof(T) == typeof(JsonArray) ? "JSON 陣列" : "JSON 物件")}");
            return false;
        }
        catch (JsonException e)
        {
            Fail($"「{field}」不是合法的 JSON:{e.Message}");
            return false;
        }
    }
}
