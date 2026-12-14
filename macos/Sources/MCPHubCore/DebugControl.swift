#if DEBUG
import AppKit
import SwiftUI

/// 驗證用的控制通道。只在 DEBUG 建置編進來,而且要設 `MCPHUB_DEBUG_CHANNEL` 才啟用。
///
/// 使用者常常同時開著正式的 Hub、也正在用這台電腦,所以在真的 app 上驗證時不能搶前景、
/// 不能送按鍵、不能動滑鼠。啟用時測試版:
///   - 視窗開在桌面層(被所有視窗蓋住,`screencapture -l` 照樣截得到),不啟動 app
///   - 不放選單列圖示、不跳提醒面板
/// 操作從外面送 distributed notification 進來(`scripts/debugctl.sh`),在 app 裡
/// 走輔助使用的元件樹按按鈕 —— 跟從外面用 AX 按的是同一條路 —— 用欄位編輯器填字
/// (不經過輸入法)。
///
/// 指令(參數以 U+001F 分隔):
///   level desktop|normal          所有視窗放到桌面層 / 放回一般層
///   appearance light|dark|system  只改這個 app 的外觀
///   press <標籤> [第幾個] [結果.json]  走輔助使用的元件樹按按鈕(要有輔助使用的用戶端
///                                 連上、SwiftUI 才會建這棵樹;桌面層的視窗外面看不到,通常不成)
///   click <x> <y> [視窗編號]      在視窗裡點一下(點,左上原點,含標題列;預設最上面的彈窗或主視窗)。
///                                 先讓那個視窗在 app 內變成 key(不啟動 app,使用者的鍵盤照樣在他的
///                                 app),再把按下、放開排進事件佇列 —— 跟真的點一下走同一條路
///   type <提示字> <文字> [第幾個]  單行輸入框換成這段文字
///   row <slug> <edit|check|refresh|oauth|delete|confirmdelete|on|off>
///                                 「⋯」選單裡的那一項(選單是系統選單,不能在背景打開)
///   state <輸出.json>             下游、提示、視窗
///   axdump <輸出.txt>             輔助使用的元件樹,找 press 要用的標籤
///   shot <視窗編號> <輸出.png>    app 自己把視窗畫成圖(螢幕上鎖時的備案)
enum DebugControl {
    static let channel = ProcessInfo.processInfo.environment["MCPHUB_DEBUG_CHANNEL"]
    static var isActive: Bool { channel != nil }
    static let rowAction = Notification.Name("MCPHub.debug.rowAction")
    static let desktopLevel = NSWindow.Level(rawValue: Int(CGWindowLevelForKey(.desktopWindow)))

    @MainActor private static weak var state: AppState?
    @MainActor private static var keepDesktop = true
    @MainActor private static var enforcer: Timer?

    @MainActor
    static func install(state: AppState) {
        guard let channel else { return }
        self.state = state
        DistributedNotificationCenter.default().addObserver(
            forName: Notification.Name("MCPHub.debug.\(channel)"), object: nil, queue: .main
        ) { note in
            guard let command = note.object as? String else { return }
            let args = command.split(separator: "\u{1F}", omittingEmptySubsequences: false).map(String.init)
            MainActor.assumeIsolated { handle(args) }
        }
        // 彈窗(sheet)是另一個視窗,出現的那一刻也要在桌面層 —— 不能閃到使用者的畫面上
        enforcer = Timer.scheduledTimer(withTimeInterval: 0.02, repeats: true) { _ in
            MainActor.assumeIsolated {
                guard keepDesktop else { return }
                for window in NSApp.windows where window.level != desktopLevel {
                    // 看得見又不在桌面層的視窗代表它可能閃到使用者的畫面上過 —— 記下來查
                    if window.isVisible {
                        FileHandle.standardError.write(Data(
                            "[DebugControl] 視窗 \(window.windowNumber) 可見但在層級 \(window.level.rawValue)\n".utf8))
                    }
                    window.level = desktopLevel
                }
            }
        }
    }

    @MainActor
    private static func handle(_ args: [String]) {
        guard let name = args.first else { return }
        switch name {
        case "level":
            keepDesktop = args.count > 1 && args[1] == "desktop"
            for window in NSApp.windows { window.level = keepDesktop ? desktopLevel : .normal }
        case "appearance":
            NSApp.appearance = args[1] == "light" ? NSAppearance(named: .aqua)
                : args[1] == "dark" ? NSAppearance(named: .darkAqua) : nil
        case "press":
            let matches = buttons(label: args[1])
            let index = args.count > 2 ? Int(args[2]) ?? 0 : 0
            let pressed = matches.indices.contains(index) && matches[index].accessibilityPerformPress()
            if args.count > 3 { write(["found": matches.count, "pressed": pressed], to: args[3]) }
        case "click":
            guard args.count > 2, let x = Double(args[1]), let y = Double(args[2]) else { return }
            let target = args.count > 3
                ? NSApp.windows.first { "\($0.windowNumber)" == args[3] }
                : (NSApp.windows.first { $0.isVisible && $0.isSheet } ?? NSApp.windows.first { $0.isVisible })
            guard let window = target else { return }
            if !window.isKeyWindow { window.makeKey() }
            let point = NSPoint(x: x, y: window.frame.height - y)
            for type in [NSEvent.EventType.leftMouseDown, .leftMouseUp] {
                if let event = NSEvent.mouseEvent(
                    with: type, location: point, modifierFlags: [],
                    timestamp: ProcessInfo.processInfo.systemUptime, windowNumber: window.windowNumber,
                    context: nil, eventNumber: 0, clickCount: 1, pressure: type == .leftMouseDown ? 1 : 0) {
                    NSApp.postEvent(event, atStart: false)
                }
            }
        case "type":
            let index = args.count > 3 ? Int(args[3]) ?? 0 : 0
            guard args.count > 2, let field = textFields(placeholder: args[1]).dropFirst(index).first,
                  field.window?.makeFirstResponder(field) == true,
                  let editor = field.currentEditor() as? NSTextView else { return }
            editor.selectAll(nil)
            editor.insertText(args[2], replacementRange: editor.selectedRange())
        case "row":
            guard args.count > 2 else { return }
            NotificationCenter.default.post(name: rowAction, object: [args[1], args[2]])
        case "state":
            write(snapshot(), to: args[1])
        case "axdump":
            var lines: [String] = []
            func dump(_ element: NSAccessibilityProtocol, depth: Int) {
                guard depth < 60 else { return }
                lines.append(String(repeating: "  ", count: depth)
                    + "\(element.accessibilityRole()?.rawValue ?? "?") label=\(element.accessibilityLabel() ?? "")"
                    + " title=\(element.accessibilityTitle() ?? "")")
                for child in element.accessibilityChildren() ?? [] {
                    if let child = child as? NSAccessibilityProtocol { dump(child, depth: depth + 1) }
                }
            }
            for window in NSApp.windows where window.isVisible { dump(window, depth: 0) }
            try? lines.joined(separator: "\n").write(toFile: args[1], atomically: true, encoding: .utf8)
        case "shot":
            guard args.count > 2, let window = NSApp.windows.first(where: { "\($0.windowNumber)" == args[1] })
            else { return }
            shot(window, to: args[2])
        default:
            break
        }
    }

    // ── 找元件 ────────────────────────────────────────────
    @MainActor
    private static func buttons(label: String) -> [NSAccessibilityProtocol] {
        var found: [NSAccessibilityProtocol] = []
        func walk(_ element: NSAccessibilityProtocol, depth: Int) {
            guard depth < 60 else { return }
            if element.accessibilityRole() == .button,
               element.accessibilityLabel() == label || element.accessibilityTitle() == label {
                found.append(element)
            }
            for child in element.accessibilityChildren() ?? [] {
                if let child = child as? NSAccessibilityProtocol { walk(child, depth: depth + 1) }
            }
        }
        // 彈窗在前:同一個字(例如「取消」)兩邊都有時,要按的通常是彈窗裡的
        let windows = NSApp.windows.filter(\.isVisible).sorted { ($0.isSheet ? 0 : 1) < ($1.isSheet ? 0 : 1) }
        for window in windows { walk(window, depth: 0) }
        return found
    }

    @MainActor
    private static func textFields(placeholder: String) -> [NSTextField] {
        func find(_ view: NSView) -> [NSTextField] {
            var out: [NSTextField] = []
            if let field = view as? NSTextField, field.isEditable, field.placeholderString == placeholder {
                out.append(field)
            }
            for sub in view.subviews { out += find(sub) }
            return out
        }
        return NSApp.windows.filter(\.isVisible).flatMap { $0.contentView.map(find) ?? [] }
    }

    // ── 讀狀態 ────────────────────────────────────────────
    @MainActor
    private static func snapshot() -> [String: Any] {
        let servers: [[String: Any]] = (state?.servers ?? []).map {
            ["slug": $0.slug, "name": $0.name, "enabled": $0.enabled, "status": $0.status,
             "detail": $0.statusDetail, "tool_count": $0.toolCount ?? -1]
        }
        let windows: [[String: Any]] = NSApp.windows.map {
            ["number": $0.windowNumber, "title": $0.title, "visible": $0.isVisible, "sheet": $0.isSheet,
             "level": $0.level.rawValue, "key": $0.isKeyWindow,
             "frame": [$0.frame.origin.x, $0.frame.origin.y, $0.frame.width, $0.frame.height]]
        }
        return ["servers": servers, "toast": state?.toast?.text ?? "",
                "checkingAll": state?.checkingAll ?? false, "lastError": state?.lastError ?? "",
                "active": NSApp.isActive, "windows": windows]
    }

    private static func write(_ object: [String: Any], to path: String) {
        guard JSONSerialization.isValidJSONObject(object),
              let data = try? JSONSerialization.data(withJSONObject: object, options: [.prettyPrinted, .sortedKeys])
        else { return }
        try? data.write(to: URL(fileURLWithPath: path), options: .atomic)
    }

    /// 視窗的底色是視窗伺服器畫的,cacheDisplay 畫不出來 —— 先鋪底色再疊上內容。
    @MainActor
    private static func shot(_ window: NSWindow, to path: String) {
        guard let view = window.contentView, let rep = view.bitmapImageRepForCachingDisplay(in: view.bounds)
        else { return }
        view.cacheDisplay(in: view.bounds, to: rep)
        guard let output = NSBitmapImageRep(
            bitmapDataPlanes: nil, pixelsWide: rep.pixelsWide, pixelsHigh: rep.pixelsHigh,
            bitsPerSample: 8, samplesPerPixel: 4, hasAlpha: true, isPlanar: false,
            colorSpaceName: .deviceRGB, bytesPerRow: 0, bitsPerPixel: 0) else { return }
        output.size = view.bounds.size
        NSGraphicsContext.saveGraphicsState()
        NSGraphicsContext.current = NSGraphicsContext(bitmapImageRep: output)
        window.effectiveAppearance.performAsCurrentDrawingAppearance {
            NSColor.windowBackgroundColor.setFill()
            view.bounds.fill()
        }
        rep.draw(in: view.bounds, from: .zero, operation: .sourceOver, fraction: 1,
                 respectFlipped: true, hints: nil)
        NSGraphicsContext.restoreGraphicsState()
        try? output.representation(using: .png, properties: [:])?.write(to: URL(fileURLWithPath: path))
    }
}
#endif
