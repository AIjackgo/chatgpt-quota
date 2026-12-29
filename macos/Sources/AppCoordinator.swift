import AppKit
import SwiftUI
import Combine
import Carbon

// MARK: - Window plumbing

final class WindowBox: ObservableObject {
    weak var window: NSWindow?
}

struct WindowAccessor: NSViewRepresentable {
    let box: WindowBox

    func makeNSView(context: Context) -> NSView {
        let view = NSView()
        DispatchQueue.main.async { [box] in box.window = view.window }
        return view
    }

    func updateNSView(_ nsView: NSView, context: Context) {
        DispatchQueue.main.async { [box] in
            if box.window !== nsView.window { box.window = nsView.window }
        }
    }
}

final class WidgetPanel: NSPanel {
    override var canBecomeKey: Bool { true }
    override var canBecomeMain: Bool { false }

    init() {
        super.init(contentRect: NSRect(x: 0, y: 0, width: 298, height: 180),
                   styleMask: [.borderless, .nonactivatingPanel],
                   backing: .buffered, defer: false)
        isFloatingPanel = true
        level = .floating
        isOpaque = false
        backgroundColor = .clear
        hasShadow = true
        hidesOnDeactivate = false
        isMovableByWindowBackground = false
        collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary]
        isReleasedWhenClosed = false
        animationBehavior = .none
    }
}

// MARK: - Menu helper

final class ActionItem: NSMenuItem {
    private let handler: () -> Void

    init(_ title: String, enabled: Bool = true, state: Bool? = nil, handler: @escaping () -> Void) {
        self.handler = handler
        super.init(title: title, action: #selector(fire), keyEquivalent: "")
        self.target = self
        self.isEnabled = enabled
        if let s = state { self.state = s ? .on : .off }
    }

    required init(coder: NSCoder) {
        self.handler = {}
        super.init(coder: coder)
    }

    @objc private func fire() { handler() }
}

// MARK: - Single instance lock

enum SingleInstance {
    private static var fd: Int32 = -1

    static func acquire(_ name: String) -> Bool {
        let path = AppPaths.support.appendingPathComponent("\(name).lock").path
        let f = open(path, O_CREAT | O_RDWR, 0o644)
        if f < 0 { return true }
        if flock(f, LOCK_EX | LOCK_NB) != 0 {
            close(f)
            return false
        }
        fd = f
        return true
    }
}

// MARK: - Global hotkey

final class GlobalHotKey {
    private var ref: EventHotKeyRef?
    private var handler: EventHandlerRef?
    private var callback: (() -> Void)?

    init?(keyCode: UInt32, modifiers: UInt32, callback: @escaping () -> Void) {
        self.callback = callback
        var eventType = EventTypeSpec(eventClass: OSType(kEventClassKeyboard),
                                      eventKind: UInt32(kEventHotKeyPressed))
        let selfPtr = Unmanaged.passUnretained(self).toOpaque()
        let status = InstallEventHandler(GetApplicationEventTarget(), { (_, _, userData) -> OSStatus in
            guard let userData = userData else { return noErr }
            let obj = Unmanaged<GlobalHotKey>.fromOpaque(userData).takeUnretainedValue()
            DispatchQueue.main.async { obj.callback?() }
            return noErr
        }, 1, &eventType, selfPtr, &handler)
        if status != noErr { return nil }
        let hotKeyID = EventHotKeyID(signature: OSType(0x43515441), id: 1)
        let reg = RegisterEventHotKey(keyCode, modifiers, hotKeyID, GetApplicationEventTarget(), 0, &ref)
        if reg != noErr { return nil }
    }

    deinit {
        if let ref = ref { UnregisterEventHotKey(ref) }
        if let handler = handler { RemoveEventHandler(handler) }
    }
}

// MARK: - Coordinator

final class AppCoordinator: NSObject, NSApplicationDelegate, NSMenuDelegate {
    let demo: Bool
    var store: QuotaStore!
    var panel: WidgetPanel!
    let windowBox = WindowBox()
    let env = WidgetEnvironment()
    var statusItem: NSStatusItem?
    var tickTimer: Timer?
    var fitScheduled = false
    var rightAligned = false
    var havePosition = false
    var ideas: IdeasWindowController?
    var hotKey: GlobalHotKey?
    var cancellable: AnyCancellable?
    var revealObserver: NSObjectProtocol?
    var keyMonitor: Any?

    override init() {
        demo = CommandLine.arguments.contains("--demo")
        super.init()
    }

    func applicationDidFinishLaunching(_ notification: Notification) {
        let lockName = demo ? "ChatGPTQuota-demo" : "ChatGPTQuota"
        if !SingleInstance.acquire(lockName) {
            DistributedNotificationCenter.default().postNotificationName(
                Notification.Name("ChatGPTQuotaReveal-" + lockName), object: nil, userInfo: nil,
                deliverImmediately: true)
            DispatchQueue.main.asyncAfter(deadline: .now() + 0.2) { exit(0) }
            return
        }

        store = QuotaStore(demo: demo)
        env.coordinator = self
        store.coordinator = self
        AppLog.write("launch demo=\(demo) args=\(CommandLine.arguments.joined(separator: " "))")

        setupMainMenu()
        createPanel()
        setupStatusItem()
        setupObservers()
        applyTopmost()
        showInitial()
        startTimer()

        if !demo {
            store.refresh(manual: false)
            if store.prefs.IdeasHotkey { registerHotKey() }
        }
        scheduleSnapshotIfNeeded()
    }

    private func scheduleSnapshotIfNeeded() {
        let args = CommandLine.arguments
        var delay = 6.0
        if let di = args.firstIndex(of: "--snapshot-delay"), di + 1 < args.count, let d = Double(args[di + 1]) {
            delay = max(0.5, d)
        }
        if let idx = args.firstIndex(of: "--snapshot"), idx + 1 < args.count {
            let path = args[idx + 1]
            DispatchQueue.main.asyncAfter(deadline: .now() + delay) { [weak self] in
                self?.capture(view: self?.panel.contentView, to: path)
            }
        }
        if let idx = args.firstIndex(of: "--snapshot-ideas"), idx + 1 < args.count {
            let path = args[idx + 1]
            DispatchQueue.main.asyncAfter(deadline: .now() + 2.0) { [weak self] in
                self?.openIdeas()
                DispatchQueue.main.asyncAfter(deadline: .now() + 1.5) {
                    self?.capture(view: self?.ideas?.window?.contentView, to: path)
                }
            }
        }
        if let idx = args.firstIndex(of: "--snapshot-compact"), idx + 1 < args.count {
            let path = args[idx + 1]
            DispatchQueue.main.asyncAfter(deadline: .now() + max(0.5, delay - 1.2)) { [weak self] in
                self?.store.toggleCompact()
                DispatchQueue.main.asyncAfter(deadline: .now() + 1.2) {
                    self?.capture(view: self?.panel.contentView, to: path)
                }
            }
        }
        if let idx = args.firstIndex(of: "--snapshot-details"), idx + 1 < args.count {
            let path = args[idx + 1]
            DispatchQueue.main.asyncAfter(deadline: .now() + max(0.5, delay - 1.2)) { [weak self] in
                self?.store.toggleDetails()
                DispatchQueue.main.asyncAfter(deadline: .now() + 1.2) {
                    self?.capture(view: self?.panel.contentView, to: path)
                }
            }
        }
    }

    private func capture(view: NSView?, to path: String) {
        guard let view = view else {
            AppLog.write("snapshot: no view")
            exit(1)
        }
        view.layoutSubtreeIfNeeded()
        view.displayIfNeeded()
        let bounds = view.bounds
        guard bounds.width > 1, bounds.height > 1,
              let rep = view.bitmapImageRepForCachingDisplay(in: bounds) else {
            AppLog.write("snapshot: rep failed bounds=\(bounds)")
            exit(2)
        }
        view.cacheDisplay(in: bounds, to: rep)
        guard let png = rep.representation(using: .png, properties: [:]) else { exit(3) }
        do {
            try png.write(to: URL(fileURLWithPath: path))
            AppLog.writeSync("snapshot: wrote \(path) bytes=\(png.count) size=\(bounds.size)")
        } catch {
            AppLog.writeSync("snapshot: write failed \(error)")
        }
        exit(0)
    }

    func applicationShouldTerminate(_ sender: NSApplication) -> NSApplication.TerminateReply {
        ideas?.terminating = true
        return .terminateNow
    }

    func applicationWillTerminate(_ notification: Notification) {
        tickTimer?.invalidate()
        if let monitor = keyMonitor { NSEvent.removeMonitor(monitor) }
        if let obs = revealObserver { DistributedNotificationCenter.default().removeObserver(obs) }
    }

    func applicationShouldTerminateAfterLastWindowClosed(_ sender: NSApplication) -> Bool { false }

    // MARK: Panel

    private func setupMainMenu() {
        // Accessory apps still need an Edit menu for Cmd+C/V/X/A in text fields.
        let main = NSMenu()
        let appItem = NSMenuItem()
        main.addItem(appItem)
        let appMenu = NSMenu()
        appMenu.addItem(withTitle: "关于 ChatGPTQuota",
                        action: #selector(NSApplication.orderFrontStandardAboutPanel(_:)), keyEquivalent: "")
        appMenu.addItem(.separator())
        appMenu.addItem(withTitle: "隐藏 ChatGPTQuota", action: #selector(NSApplication.hide(_:)), keyEquivalent: "h")
        appMenu.addItem(.separator())
        appMenu.addItem(withTitle: "退出 ChatGPTQuota", action: #selector(NSApplication.terminate(_:)), keyEquivalent: "q")
        appItem.submenu = appMenu

        let editItem = NSMenuItem()
        main.addItem(editItem)
        let edit = NSMenu(title: "编辑")
        edit.addItem(withTitle: "撤销", action: Selector(("undo:")), keyEquivalent: "z")
        edit.addItem(withTitle: "重做", action: Selector(("redo:")), keyEquivalent: "Z")
        edit.addItem(.separator())
        edit.addItem(withTitle: "剪切", action: #selector(NSText.cut(_:)), keyEquivalent: "x")
        edit.addItem(withTitle: "复制", action: #selector(NSText.copy(_:)), keyEquivalent: "c")
        edit.addItem(withTitle: "粘贴", action: #selector(NSText.paste(_:)), keyEquivalent: "v")
        edit.addItem(withTitle: "全选", action: #selector(NSText.selectAll(_:)), keyEquivalent: "a")
        editItem.submenu = edit

        let winItem = NSMenuItem()
        main.addItem(winItem)
        let win = NSMenu(title: "窗口")
        win.addItem(withTitle: "关闭", action: #selector(NSWindow.performClose(_:)), keyEquivalent: "w")
        winItem.submenu = win

        NSApp.mainMenu = main
    }

    private func createPanel() {
        panel = WidgetPanel()
        let root = WidgetView(store: store, windowBox: windowBox).environmentObject(env)
        let hosting = NSHostingView(rootView: root)
        hosting.frame = NSRect(x: 0, y: 0, width: store.isCompact ? 168 : 298, height: 180)
        panel.contentView = hosting
        panel.setContentSize(NSSize(width: store.isCompact ? 168 : 298, height: 180))

        keyMonitor = NSEvent.addLocalMonitorForEvents(matching: .keyDown) { [weak self] event in
            guard let self = self, let panel = self.panel, event.window === panel else { return event }
            if event.keyCode == 96 { // F5
                self.store.refreshSoonManual()
                return nil
            }
            if event.keyCode == 53 { // Esc
                self.store.closeDetailsByEscape()
                return nil
            }
            return event
        }

        cancellable = store.objectWillChange.sink { [weak self] _ in
            self?.scheduleFit()
        }
    }

    var panelVisible: Bool { panel?.isVisible ?? true }

    func scheduleFit() {
        if fitScheduled { return }
        fitScheduled = true
        DispatchQueue.main.async { [weak self] in
            self?.fitScheduled = false
            self?.fitPanel()
        }
    }

    private func fitPanel() {
        guard let panel = panel, let hosting = panel.contentView else { return }
        let size = hosting.fittingSize
        guard size.width > 10, size.height > 10 else { return }
        let old = panel.frame
        if abs(old.width - size.width) > 0.5 || abs(old.height - size.height) > 0.5 {
            let top = old.maxY
            let frame = NSRect(x: old.minX, y: top - size.height, width: size.width, height: size.height)
            panel.setFrame(frame, display: true)
        }
        if havePosition { reposition(snap: false) }
    }

    private func placeInitial() {
        let size = panel.frame.size
        if let x = store.prefs.X, let y = store.prefs.Y {
            let frame = NSRect(x: CGFloat(x), y: CGFloat(y), width: size.width, height: size.height)
            let visible = NSScreen.screens.contains { s in
                let i = NSIntersectionRect(s.visibleFrame, frame)
                return i.width > 20 && i.height > 20
            }
            if visible {
                panel.setFrameOrigin(NSPoint(x: CGFloat(x), y: CGFloat(y)))
                if let scr = NSScreen.screens.first(where: { $0.visibleFrame.intersects(frame) }) {
                    rightAligned = scr.visibleFrame.maxX - frame.maxX <= 27
                }
                havePosition = true
                reposition(snap: true)
                return
            }
        }
        resetPosition()
    }

    func resetPosition() {
        guard let panel = panel, let screen = NSScreen.main ?? NSScreen.screens.first else { return }
        let area = screen.visibleFrame
        let gap: CGFloat = 12
        let size = panel.frame.size
        rightAligned = true
        let x = area.maxX - size.width - gap
        let y = area.maxY - size.height - gap
        panel.setFrameOrigin(NSPoint(x: x, y: y))
        havePosition = true
        rememberPosition()
    }

    private func reposition(snap: Bool) {
        guard let panel = panel else { return }
        let frame = panel.frame
        let gap: CGFloat = 12
        let visibleScreen = NSScreen.screens.first { s in
            let i = NSIntersectionRect(s.visibleFrame, frame)
            return i.width > 20 && i.height > 20
        }
        guard let screen = visibleScreen ?? NSScreen.main else { return }
        if visibleScreen == nil && havePosition {
            resetPosition()
            return
        }
        let area = screen.visibleFrame
        var x = max(area.minX, min(frame.minX, area.maxX - frame.width))
        var y = max(area.minY, min(frame.minY, area.maxY - frame.height))
        if snap {
            rightAligned = area.maxX - x - frame.width <= gap * 2
            if x - area.minX <= gap * 2 { x = area.minX + gap }
            if y - area.minY <= gap * 2 { y = area.minY + gap }
            else if area.maxY - y - frame.height <= gap * 2 { y = area.maxY - frame.height - gap }
        }
        if rightAligned { x = area.maxX - frame.width - gap }
        if x != frame.minX || y != frame.minY {
            panel.setFrameOrigin(NSPoint(x: x, y: y))
        }
    }

    private func rememberPosition() {
        guard let panel = panel else { return }
        store.prefs.X = Int(panel.frame.minX.rounded())
        store.prefs.Y = Int(panel.frame.minY.rounded())
        if !demo { PreferencesStore.save(store.prefs) }
    }

    func dragEnded() {
        reposition(snap: true)
        rememberPosition()
    }

    func modeChanged() {
        scheduleFit()
        DispatchQueue.main.async { [weak self] in
            self?.fitPanel()
            self?.reposition(snap: false)
        }
    }

    private func showInitial() {
        placeInitial()
        panel.orderFrontRegardless()
        havePosition = true
    }

    func reveal() {
        AppLog.write("reveal")
        panel.orderFrontRegardless()
        scheduleFit()
        if Date() >= store.nextRead { store.refresh(manual: false) }
    }

    func hidePanel() {
        panel.orderOut(nil)
    }

    func applyTopmost() {
        panel.level = store.prefs.Topmost ? .floating : .normal
    }

    // MARK: Observers & timer

    private func setupObservers() {
        revealObserver = DistributedNotificationCenter.default().addObserver(
            forName: Notification.Name("ChatGPTQuotaReveal-" + (demo ? "ChatGPTQuota-demo" : "ChatGPTQuota")),
            object: nil, queue: .main) { [weak self] _ in
                self?.reveal()
            }
        NotificationCenter.default.addObserver(self, selector: #selector(screensChanged),
                                               name: NSApplication.didChangeScreenParametersNotification,
                                               object: nil)
    }

    @objc private func screensChanged() {
        DispatchQueue.main.async { [weak self] in
            self?.reposition(snap: true)
            self?.rememberPosition()
        }
    }

    private func startTimer() {
        let timer = Timer(timeInterval: 5, repeats: true) { [weak self] _ in
            self?.store.tick()
        }
        RunLoop.main.add(timer, forMode: .common)
        tickTimer = timer
    }

    // MARK: Status item

    private func setupStatusItem() {
        let item = NSStatusBar.system.statusItem(withLength: NSStatusItem.squareLength)
        if let button = item.button {
            if let image = NSImage(systemSymbolName: "gauge.with.dots.needle.50percent",
                                   accessibilityDescription: "ChatGPT 额度") {
                image.isTemplate = true
                button.image = image
            } else {
                button.title = "额"
            }
            button.toolTip = demo ? "ChatGPT 额度 · 演示" : "ChatGPT 额度"
        }
        let menu = NSMenu()
        menu.autoenablesItems = false
        menu.delegate = self
        item.menu = menu
        statusItem = item
    }

    func menuNeedsUpdate(_ menu: NSMenu) {
        menu.removeAllItems()
        buildMenu(menu)
    }

    // MARK: Context menu

    func showContextMenu(anchorView: NSView?) {
        let menu = NSMenu()
        menu.autoenablesItems = false
        buildMenu(menu)
        let view = anchorView ?? panel.contentView
        guard let target = view else { return }
        let mouse = NSEvent.mouseLocation
        let windowPoint = panel.convertPoint(fromScreen: mouse)
        let point = target.convert(windowPoint, from: nil)
        menu.popUp(positioning: nil, at: point, in: target)
    }

    private func addSubmenu(_ title: String, to menu: NSMenu, build: (NSMenu) -> Void) {
        let item = NSMenuItem(title: title, action: nil, keyEquivalent: "")
        let sub = NSMenu()
        sub.autoenablesItems = false
        build(sub)
        item.submenu = sub
        menu.addItem(item)
    }

    func buildMenu(_ menu: NSMenu) {
        menu.removeAllItems()
        let prefs = store.prefs
        let s = store!

        menu.addItem(ActionItem("显示悬浮窗") { [weak self] in self?.reveal() })
        menu.addItem(.separator())
        menu.addItem(ActionItem("立即刷新（F5）", enabled: !s.loading) { s.refreshSoonManual() })
        menu.addItem(ActionItem("迷你模式", state: prefs.Compact && !prefs.PetMode) { s.toggleCompact() })

        addSubmenu("额度恢复提醒", to: menu) { sub in
            for choice in s.recoveryChoices() {
                sub.addItem(ActionItem(choice.label, enabled: choice.action != nil) { choice.action?() })
            }
        }

        menu.addItem(.separator())
        menu.addItem(ActionItem("灵感暂存…") { [weak self] in self?.openIdeas() })
        menu.addItem(ActionItem("灵感暂存全局快捷键", enabled: !demo, state: prefs.IdeasHotkey) { [weak self] in
            self?.toggleIdeasHotkey()
        })

        if demo {
            menu.addItem(.separator())
            menu.addItem(ActionItem("演示：额度偏低") { s.previewRecovery(false) })
            menu.addItem(ActionItem("演示：额度恢复") { s.previewRecovery(true) })
        }

        menu.addItem(ActionItem("固定详情", enabled: !prefs.PetMode, state: s.pinned) { s.toggleDetails() })
        menu.addItem(ActionItem("打开用量报告（HTML）", enabled: s.data != nil) { s.openUsageReport() })
        menu.addItem(ActionItem("置顶显示", state: prefs.Topmost) { s.toggleTopmost() })
        menu.addItem(ActionItem("锁定位置", state: prefs.Locked) { s.toggleLocked() })
        menu.addItem(ActionItem("静音低额度提醒", state: prefs.Muted) { s.toggleMuted() })

        addSubmenu("主题", to: menu) { sub in
            for key in ["system", "dark", "light"] {
                let label = key == "system" ? "跟随系统" : key == "dark" ? "深色" : "浅色"
                sub.addItem(ActionItem(label, state: prefs.Theme == key) { s.setTheme(key) })
            }
        }

        menu.addItem(.separator())
        menu.addItem(ActionItem("核对并标注共享额度…",
                                enabled: !demo && !s.loading && s.error == nil && s.data != nil &&
                                    !s.hasSharedLabel && !((s.account?.email ?? "").isEmpty)) { s.confirmShared() })
        menu.addItem(ActionItem("清除共享额度标注", enabled: !demo && s.hasSharedLabel) { s.clearShared() })
        menu.addItem(ActionItem("官方用量说明") { s.browse(Codex.usageLink) })
        menu.addItem(ActionItem("打开官方用量页面 ↗") { s.browse(Codex.usageSettingsLink) })
        menu.addItem(ActionItem("连接诊断…") { [weak self] in self?.showDiagnostics() })

        if let ce = s.connectionError, ce.kind == .signedOut, ce.source != nil {
            menu.addItem(ActionItem("用 ChatGPT 登录 Codex…", enabled: !s.loginInProgress) { s.loginToCodex() })
        }
        menu.addItem(ActionItem("选择 codex 可执行文件…", enabled: !demo && !s.loading) { s.pickCli() })
        menu.addItem(ActionItem("恢复自动查找 Codex", enabled: !demo && !s.loading && !prefs.Cli.isEmpty) {
            s.resetAutoCodex()
        })
        menu.addItem(ActionItem("Codex 安装与登录说明") { s.browse(Codex.setupLink) })

        menu.addItem(.separator())
        menu.addItem(ActionItem("重置窗口位置") { [weak self] in self?.resetPosition() })
        menu.addItem(ActionItem("隐藏到托盘") { s.toTray() })
        menu.addItem(ActionItem("退出") { NSApp.terminate(nil) })
    }

    func showDiagnostics() {
        NSApp.activate(ignoringOtherApps: true)
        let alert = NSAlert()
        alert.messageText = "连接诊断"
        alert.informativeText = store.diagnosticsMessage()
        alert.addButton(withTitle: "好")
        alert.runModal()
    }

    // MARK: Ideas

    func openIdeas() {
        if ideas == nil {
            ideas = IdeasWindowController(store: store)
        }
        ideas?.show(focusDraft: true)
    }

    func toggleIdeasHotkey() {
        store.prefs.IdeasHotkey.toggle()
        PreferencesStore.save(store.prefs)
        store.bumpPrefs()
        if store.prefs.IdeasHotkey {
            registerHotKey()
        } else {
            hotKey = nil
        }
    }

    private func registerHotKey() {
        hotKey = nil
        hotKey = GlobalHotKey(keyCode: UInt32(kVK_ANSI_J),
                              modifiers: UInt32(controlKey | optionKey | shiftKey)) { [weak self] in
            self?.openIdeas()
        }
        AppLog.write(hotKey != nil ? "hotkey: registered Ctrl+Option+Shift+J" : "hotkey: registration failed")
    }

    // MARK: Pet hooks (placeholder for optional desktop pet)

    func petRoamingChanged() {}
    func beginPetDance() {}
    func quotaUpdated() {}
}
