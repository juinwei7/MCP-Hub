import AppKit
import SwiftUI

/// MCP Hub 的 macOS 外殼 —— app 狀態、視窗、生命週期。
///
/// 職責:啟動並監督 Python 後端、在選單列顯示狀態、提供一個最小視窗。
/// 主視窗的實作在 MainWindow.swift。

@MainActor
final class AppState: ObservableObject {
    @Published var backend: BackendSupervisor.State = .stopped
    @Published var servers: [HubClient.Server] = []
    @Published var actions: [HubClient.Action] = []
    @Published var customTools: [HubClient.CustomTool] = []
    @Published var compositeTools: [HubClient.CompositeTool] = []
    @Published var categories: HubClient.CategoryOverview?
    @Published var clients: [HubClient.ClientTarget] = []
    @Published var lastError: String?
    /// Hub 層級的暫停。和「把每台下游停用」不同 —— 它不動下游的啟用狀態。
    @Published var paused = false
    /// 預設開啟 —— 這個快捷鍵存在的理由就是選單列圖示可能看不到,
    /// 要人先找到設定才能打開它,等於沒解決問題。
    @Published var hotKeyEnabled =
        UserDefaults.standard.object(forKey: AppState.hotKeyDefaultsKey) as? Bool ?? true

    fileprivate static let hotKeyDefaultsKey = "globalHotKeyEnabled"

    /// 底部的短提示:做完、不用處理的事(「已新增「X」,抓到 12 個工具」)。
    /// 錯誤不走這裡 —— 錯誤要留著、要能處理,寫在列上或 AlertLine。
    @Published var toast: ToastMessage?
    /// 「全部檢查」那一批還沒連完的下游。按鈕在這段期間寫「檢查中…」並停用。
    @Published private(set) var checkAllBatch: Set<String> = []
    @Published private(set) var checkAllSending = false

    let supervisor = BackendSupervisor()
    let notifier = Notifier()
    private var refreshTask: Task<Void, Never>?
    private var eventsTask: Task<Void, Never>?
    private var toastTask: Task<Void, Never>?
    private var refreshing: Task<Void, Never>?
    private var refreshAgain = false
    /// 事件連線通著沒。斷著的時候,有下游在連就改成兩秒輪詢一次,別讓「連線中…」掛著。
    private var eventsConnected = false
    /// 重新整理自己失敗時留下的訊息。成功時只清掉這一則 —— 動作失敗的原因要留到
    /// 使用者按掉為止,不能被緊接著(現在一有事件就跑)的重新整理蓋掉。
    private var refreshError: String?

    var client: HubClient { HubClient(token: supervisor.token) }

    var healthy: Int { servers.filter { $0.enabled && $0.isHealthy }.count }
    var errored: Int { servers.filter { $0.enabled && $0.isErrored }.count }

    var checkingAll: Bool {
        checkAllSending || servers.contains { checkAllBatch.contains($0.slug) && $0.isChecking }
    }

    var pendingCount: Int { actions.filter(\.isWaiting).count }
    var totalTools: Int { servers.compactMap(\.toolCount).reduce(0, +) }

    func boot() {
        notifier.onDecision = { [weak self] id, approve in
            Task { await self?.decide(id, approve: approve) }
        }
        notifier.start()
        supervisor.onStateChange = { [weak self] state in
            Task { @MainActor in
                self?.backend = state
                if state == .ready { self?.startRefreshing() }
            }
        }
        applyHotKeySetting()
        supervisor.start()
    }

    /// 快捷鍵只在後端就緒時才有意義,但註冊本身跟後端無關 —— 先註冊,
    /// 按下去時如果還沒就緒就什麼也不做,比「有時候有、有時候沒有」好預測。
    func applyHotKeySetting() {
        #if DEBUG
        if DebugControl.isActive { return }   // 測試版不跟正式的 Hub 搶同一個快捷鍵
        #endif
        UserDefaults.standard.set(hotKeyEnabled, forKey: Self.hotKeyDefaultsKey)
        guard hotKeyEnabled else {
            GlobalHotKey.shared.unregister()
            return
        }
        if let problem = GlobalHotKey.shared.register({ [weak self] in
            guard let self, case .ready = self.backend else { return }
            Task { await self.setPaused(!self.paused) }
        }) {
            lastError = problem
            hotKeyEnabled = false   // 註冊失敗就別讓設定顯示成「開著」
            UserDefaults.standard.set(false, forKey: Self.hotKeyDefaultsKey)
        }
    }

    private func startRefreshing() {
        refreshTask?.cancel()
        refreshTask = Task { [weak self] in
            while !Task.isCancelled {
                await self?.refresh()
                let fast = self.map { !$0.eventsConnected && $0.servers.contains(where: \.isChecking) } ?? false
                try? await Task.sleep(for: .seconds(fast ? 2 : 10))
            }
        }
        startListening()
    }

    // ── 即時事件 ──────────────────────────────────────────
    /// 讀後端的 /events。斷線一秒後重連;輪詢一直都在,漏掉的事件只是慢一點,不會錯。
    private func startListening() {
        eventsTask?.cancel()
        eventsTask = Task { [weak self] in
            while !Task.isCancelled {
                guard let stream = self?.client.events() else { return }
                do {
                    for try await event in stream { self?.handle(event) }
                } catch {}
                self?.eventsConnected = false
                try? await Task.sleep(for: .seconds(1))
            }
        }
    }

    private func handle(_ event: HubEvent) {
        switch event.name {
        case "ready":
            eventsConnected = true   // (重新)連上了;斷線那段時間可能漏了事件,下面補一次重新整理
        case "server_status":
            if let status = try? JSONDecoder().decode(ServerStatusEvent.self, from: event.data) {
                // 自己按的失敗,原因就寫在那一列上,不另外跳「下游異常」(Spec 010 C-5)。
                // 一定要在重新整理之前:重新整理會拿新的清單去比,決定要不要通知。
                if status.isUserInitiated && status.status == "error" {
                    notifier.acknowledge(status.slug)
                }
                if let text = status.toastText { showToast(text) }
            }
        default:
            break
        }
        Task { await refresh() }
    }

    func showToast(_ text: String, kind: ToastMessage.Kind = .done) {
        let message = ToastMessage(text: text, kind: kind)
        toast = message
        // 提示幾秒就消失,看不到畫面的人來不及去找它 —— 直接唸出來
        NSAccessibility.post(element: NSApp as Any, notification: .announcementRequested,
                             userInfo: [.announcement: text,
                                        .priority: NSAccessibilityPriorityLevel.medium.rawValue])
        toastTask?.cancel()
        toastTask = Task { [weak self] in
            try? await Task.sleep(for: .seconds(3.5))
            guard !Task.isCancelled, self?.toast?.id == message.id else { return }
            self?.toast = nil
        }
    }

    /// 重新整理。同時只跑一個:跑的途中又有人要(事件、輪詢、彈窗),跑完再補跑一次。
    ///
    /// 事件一來就重新整理,而事件常常一次來好幾個(全部檢查)。各跑各的話,先送出的
    /// 請求可能晚回來,把比較新的狀態蓋回「連線中…」。排成一列就不會。
    func refresh() async {
        if let running = refreshing {
            refreshAgain = true
            await running.value
            return
        }
        let task = Task { [weak self] in
            guard let self else { return }
            repeat {
                self.refreshAgain = false
                await self.fetchEverything()
            } while self.refreshAgain
            self.refreshing = nil
        }
        refreshing = task
        await task.value
    }

    private func fetchEverything() async {
        do {
            // 工具數也一起抓:側邊欄一直顯示著這兩個計數,只在點進分頁時才載入的話,
            // 在那之前它們會是 0 —— 錯的數字比沒有數字更糟。
            let (srv, act, custom, comp, isPaused) = try await (
                client.servers(), client.actions(),
                client.customTools(), client.compositeTools(), client.paused())
            servers = srv
            actions = act
            customTools = custom
            compositeTools = comp
            paused = isPaused
            if lastError != nil && lastError == refreshError { lastError = nil }
            refreshError = nil
            if !checkAllSending && !checkingAll { checkAllBatch = [] }

            notifier.sync(actions: act, servers: srv)
        } catch {
            refreshError = error.localizedDescription
            lastError = refreshError
        }
    }

    /// 先改本地狀態再送出:選單列按下去要立刻反映,不能等一輪 round trip。
    /// 失敗就回捲,並把原因留在 lastError。
    func setPaused(_ want: Bool) async {
        let before = paused
        paused = want
        do {
            paused = try await client.setPaused(want)
        } catch {
            paused = before
            lastError = error.localizedDescription
        }
    }

    func loadClients() async {
        do { clients = try await client.clients() }
        catch { lastError = error.localizedDescription }
    }

    func loadCustomTools() async {
        do { customTools = try await client.customTools() }
        catch { lastError = error.localizedDescription }
    }

    /// 複合工具的步驟可以挑的工具清單。
    struct StepTool: Identifiable {
        let name: String
        let hint: String
        var id: String { name }
    }

    @Published var availableStepTools: [StepTool] = []

    func loadAvailableStepTools() async {
        do {
            availableStepTools = try await client.stepTools().map {
                let params = $0.params.map(\.name).joined(separator: ", ")
                let bits = [$0.description, params.isEmpty ? "" : "參數:\(params)"]
                return StepTool(name: $0.name,
                                hint: bits.filter { !$0.isEmpty }.joined(separator: " · "))
            }
        } catch { lastError = error.localizedDescription }
    }

    func loadCompositeTools() async {
        do { compositeTools = try await client.compositeTools() }
        catch { lastError = error.localizedDescription }
    }

    func loadCategories() async {
        do { categories = try await client.categories() }
        catch { lastError = error.localizedDescription }
    }

    func decide(_ id: String, approve: Bool) async {
        do { _ = try await client.decide(id, approve: approve) }
        catch { lastError = error.localizedDescription }
        await refresh()
    }

    /// 每台啟用的下游都在背景連,各自完成就各自更新(後端推事件)。
    func checkAll() async {
        checkAllSending = true
        defer { checkAllSending = false }
        do {
            // 後端檢查的是「當下啟用的」那些,這裡記同一批;回應只說有幾台
            let batch = Set(servers.filter(\.enabled).map(\.slug))
            _ = try await client.checkAll()
            checkAllBatch = batch
        } catch {
            lastError = error.localizedDescription
        }
        await refresh()
    }

    func openAdmin() {
        NSWorkspace.shared.open(URL(string: "http://localhost:\(BackendSupervisor.port)/")!)
    }

    func shutdown() {
        refreshTask?.cancel()
        eventsTask?.cancel()
        supervisor.stop()
    }
}

/// 主視窗的持有者。選單列 app 沒有 Dock 圖示,視窗要自己管。
@MainActor
final class WindowController {
    private var window: NSWindow?
    private let state: AppState

    init(state: AppState) { self.state = state }

    func show() {
        if window == nil {
            let w = NSWindow(
                contentRect: NSRect(x: 0, y: 0, width: 1060, height: 680),
                styleMask: [.titled, .closable, .miniaturizable, .resizable],
                backing: .buffered, defer: false)
            w.title = "MCP Hub"
            w.contentView = NSHostingView(rootView: MainWindow(state: state))
            w.isReleasedWhenClosed = false   // 關掉只是隱藏,選單列還要能再開
            // 側邊欄 196 + 分頁內欄 272 + 編輯區,再窄下去右邊的表單就開始換行
            w.minSize = NSSize(width: 940, height: 580)
            w.center()
            // 記住使用者調過的大小,下次開回同一個位置
            w.setFrameAutosaveName("MCPHubMainWindow")
            window = w
        }
        #if DEBUG
        // 驗證用的測試版:不搶前景、不出現在使用者的畫面上(見 DebugControl)
        if DebugControl.isActive {
            window?.level = DebugControl.desktopLevel
            window?.orderFrontRegardless()
            return
        }
        #endif
        // accessory 政策下要主動搶焦點,否則視窗會開在背景
        NSApp.activate(ignoringOtherApps: true)
        window?.makeKeyAndOrderFront(nil)
    }
}

@MainActor
final class AppDelegate: NSObject, NSApplicationDelegate {
    let state = AppState()
    private var menuBar: MenuBarController?
    private var windows: WindowController?

    func applicationDidFinishLaunching(_ notification: Notification) {
        let windows = WindowController(state: state)
        self.windows = windows
        #if DEBUG
        DebugControl.install(state: state)
        // 測試版不在使用者的選單列多放一個圖示(會點錯)
        if !DebugControl.isActive { menuBar = MenuBarController(state: state, windows: windows) }
        #else
        menuBar = MenuBarController(state: state, windows: windows)
        #endif
        // 提醒面板上的「開啟」要能把視窗叫出來
        state.notifier.onOpenWindow = { [weak windows] in windows?.show() }
        state.boot()
        windows.show()   // 第一次啟動先把視窗打開,不然只有選單列圖示會讓人以為沒反應
        installSignalHandlers()
    }

    /// app 結束時一定要把子程序收掉 —— 這是整個外殼最重要的職責。
    func applicationWillTerminate(_ notification: Notification) {
        state.shutdown()
    }

    func applicationShouldTerminateAfterLastWindowClosed(_ sender: NSApplication) -> Bool {
        false   // 關掉視窗不等於結束 —— 選單列還在
    }

    /// 在 Finder 再開一次 app 就把視窗叫回來。
    ///
    /// 沒有這個的話會有一個走不出來的死角:LSUIElement 沒有 Dock 圖示,關掉視窗
    /// 又不會結束程序,而選單列圖示在擁擠的選單列上(或被 Ice / Bartender 這類
    /// 工具收起來時)可能根本看不到 —— app 跑著,但使用者沒有任何入口。
    /// 預設的 reopen 行為救不回來:視窗物件還在(isReleasedWhenClosed = false),
    /// 但 AppKit 不會自己把它 order front。
    func applicationShouldHandleReopen(_ sender: NSApplication,
                                       hasVisibleWindows: Bool) -> Bool {
        if !hasVisibleWindows { windows?.show() }
        return true
    }

    /// 從終端機跑時會收到 SIGINT/SIGTERM,預設行為不會經過 applicationWillTerminate。
    /// SIGKILL 攔不住,那條路徑靠 PID 檔在下次啟動時接管。
    private func installSignalHandlers() {
        for sig in [SIGINT, SIGTERM] {
            signal(sig, SIG_IGN)
            let source = DispatchSource.makeSignalSource(signal: sig, queue: .main)
            source.setEventHandler { [weak self] in
                // queue 就是 main,所以這裡確實在 main actor 上
                MainActor.assumeIsolated {
                    self?.state.shutdown()
                    exit(0)
                }
            }
            source.resume()
            signalSources.append(source)
        }
    }

    private var signalSources: [DispatchSourceSignal] = []
}

/// 啟動整個 app。放在 library target 裡,讓可測試的邏輯不必跟頂層程式碼綁在一起。
public func runApp() {
    MainActor.assumeIsolated {
        let delegate = AppDelegate()
        let app = NSApplication.shared
        app.delegate = delegate
        app.setActivationPolicy(.accessory)   // 選單列 app,不佔 Dock
        app.mainMenu = makeMainMenu()
        objc_setAssociatedObject(app, "mcphub.delegate", delegate, .OBJC_ASSOCIATION_RETAIN)
        app.run()
    }
}

/// 選單列 app 沒有主選單,⌘V、⌘C、⌘A 這些快捷鍵沒有選單項目可以接,輸入框(含 token 的 SecureField)貼不上。
/// accessory 政策下這個選單不會出現在選單列,只負責把快捷鍵送給正在輸入的欄位。
@MainActor
func makeMainMenu() -> NSMenu {
    let main = NSMenu()
    main.addItem(NSMenuItem())   // 第一個項目會被當成 app 選單,留空
    let edit = NSMenu(title: "編輯")
    edit.addItem(withTitle: "還原", action: Selector(("undo:")), keyEquivalent: "z")
    edit.addItem(withTitle: "重做", action: Selector(("redo:")), keyEquivalent: "z").keyEquivalentModifierMask = [.command, .shift]
    edit.addItem(.separator())
    edit.addItem(withTitle: "剪下", action: #selector(NSText.cut(_:)), keyEquivalent: "x")
    edit.addItem(withTitle: "拷貝", action: #selector(NSText.copy(_:)), keyEquivalent: "c")
    edit.addItem(withTitle: "貼上", action: #selector(NSText.paste(_:)), keyEquivalent: "v")
    edit.addItem(withTitle: "全選", action: #selector(NSText.selectAll(_:)), keyEquivalent: "a")
    let editItem = NSMenuItem()
    editItem.submenu = edit
    main.addItem(editItem)
    return main
}
