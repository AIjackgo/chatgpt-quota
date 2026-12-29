import SwiftUI
import AppKit

extension Theme {
    var page: Color { contrast ? Color(nsColor: .windowBackgroundColor) : Color(hex: dark ? 0x142235 : 0xF9FBFD) }
    var rail: Color { contrast ? Color(nsColor: .windowBackgroundColor) : Color(hex: dark ? 0x101B2A : 0xF0F4F8) }
    var paper: Color { contrast ? Color(nsColor: .windowBackgroundColor) : Color(hex: dark ? 0x1B2C41 : 0xFFFFFF) }
    var tint: Color { contrast ? Color(nsColor: .windowBackgroundColor) : Color(hex: dark ? 0x203F41 : 0xD8F1EB) }
    var danger: Color { contrast ? Color(nsColor: .labelColor) : Color(hex: dark ? 0xFFABB1 : 0xB53649) }
    var onAccent: Color { contrast ? Color(nsColor: .alternateSelectedControlTextColor) : (dark ? Color(hex: 0x0B2924) : Color.white) }
}

enum IdeasField: Hashable { case draft, search }

enum IdeaButtonKind { case primary, secondary, ghost }

struct IdeaButton: View {
    let title: String
    var kind: IdeaButtonKind = .secondary
    var enabled: Bool = true
    var theme: Theme
    var height: CGFloat = 34
    var horizontal: CGFloat = 14
    let action: () -> Void
    @State private var hovering = false

    var body: some View {
        Button(action: action) {
            Text(title)
                .font(.system(size: 13, weight: kind == .primary ? .semibold : .regular))
                .foregroundColor(foreground)
                .padding(.horizontal, horizontal)
                .frame(minHeight: height)
                .background(background)
                .overlay(
                    RoundedRectangle(cornerRadius: 8)
                        .strokeBorder(kind == .primary ? Color.clear : theme.line, lineWidth: 1)
                )
                .contentShape(RoundedRectangle(cornerRadius: 8))
        }
        .buttonStyle(.plain)
        .disabled(!enabled)
        .opacity(enabled ? 1 : 0.42)
        .onHover { hovering = $0 }
    }

    private var foreground: Color {
        switch kind {
        case .primary: return theme.onAccent
        case .secondary: return theme.foreground
        case .ghost: return theme.subtle
        }
    }

    private var background: Color {
        switch kind {
        case .primary: return hovering && enabled ? theme.green.opacity(0.88) : theme.green
        case .secondary: return hovering && enabled ? theme.tint : theme.paper
        case .ghost: return hovering && enabled ? theme.hover : Color.clear
        }
    }
}

struct IdeaRow: View {
    let item: Idea
    let selected: Bool
    let theme: Theme
    let action: () -> Void
    @State private var hovering = false

    var body: some View {
        Button(action: action) {
            VStack(alignment: .leading, spacing: 3) {
                Text(item.heading)
                    .font(.system(size: 13.5, weight: .semibold))
                    .foregroundColor(theme.foreground)
                    .lineLimit(1)
                Text(item.detail)
                    .font(.system(size: 11.5))
                    .foregroundColor(theme.subtle)
                    .lineLimit(1)
            }
            .frame(maxWidth: .infinity, alignment: .leading)
            .padding(.horizontal, 10)
            .padding(.vertical, 8)
            .background(
                RoundedRectangle(cornerRadius: 8)
                    .fill(selected ? theme.tint : (hovering ? theme.paper : Color.clear))
            )
            .contentShape(RoundedRectangle(cornerRadius: 8))
        }
        .buttonStyle(.plain)
        .onHover { hovering = $0 }
    }
}

struct IdeasView: View {
    @ObservedObject var model: IdeasModel
    @Environment(\.colorScheme) private var scheme
    @FocusState private var focus: IdeasField?

    var body: some View {
        GeometryReader { geo in
            let theme = Theme(dark: scheme == .dark)
            let width = geo.size.width
            let height = geo.size.height
            let narrow = width < 740
            let libraryVisible = narrow ? model.showNarrowList : !model.focused
            let mainVisible = !narrow || !libraryVisible
            let libWidth: CGFloat = narrow ? width : (width < 900 ? 236 : 284)
            let available = width - (libraryVisible ? libWidth : 0)

            HStack(spacing: 0) {
                if libraryVisible {
                    IdeasLibraryPane(model: model, theme: theme, width: libWidth, height: height, focus: $focus)
                }
                if mainVisible {
                    IdeasMainPane(model: model, theme: theme, narrow: narrow, available: available,
                                  height: height, libraryVisible: libraryVisible, focus: $focus)
                }
            }
            .frame(width: width, height: height, alignment: .topLeading)
            .background(theme.page)
            .onAppear {
                model.updateSize(width: width, height: height)
                applyFocus()
            }
            .onChange(of: geo.size) { _, size in
                model.updateSize(width: size.width, height: size.height)
            }
            .onChange(of: model.focusTicket) { _, _ in applyFocus() }
            .onChange(of: model.selectAllTicket) { _, _ in selectAll() }
        }
        .frame(minWidth: 420, minHeight: 400)
    }

    private func applyFocus() {
        let target = model.pendingFocus
        DispatchQueue.main.async {
            focus = target == .draft ? .draft : .search
        }
    }

    private func selectAll() {
        DispatchQueue.main.async {
            NSApp.sendAction(#selector(NSText.selectAll(_:)), to: nil, from: nil)
        }
    }
}

struct IdeasLibraryPane: View {
    @ObservedObject var model: IdeasModel
    let theme: Theme
    let width: CGFloat
    let height: CGFloat
    var focus: FocusState<IdeasField?>.Binding

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            if height >= 465 {
                Text("灵感暂存")
                    .font(.system(size: 24, weight: .bold))
                    .foregroundColor(theme.foreground)
                Text("下次想问 ChatGPT 什么？先记下来")
                    .font(.system(size: 12))
                    .foregroundColor(theme.subtle)
                    .padding(.top, 4)
                    .padding(.bottom, 14)
            }
            HStack(spacing: 8) {
                IdeaButton(title: "+ 新建", kind: .secondary, theme: theme, height: 30, horizontal: 12) {
                    model.newIdea()
                }
                Spacer(minLength: 0)
            }
            .padding(.bottom, 10)

            HStack(spacing: 6) {
                Image(systemName: "magnifyingglass")
                    .font(.system(size: 12))
                    .foregroundColor(theme.subtle)
                TextField("", text: Binding(get: { model.search }, set: { model.setSearch($0) }))
                    .textFieldStyle(.plain)
                    .font(.system(size: 13))
                    .focused(focus, equals: .search)
                    .onSubmit { model.focusDraft() }
                    .onExitCommand { model.clearSearchAndFocusDraft() }
                if !model.search.isEmpty {
                    Button(action: { model.clearSearchAndFocusDraft() }) {
                        Text("✕").font(.system(size: 11)).foregroundColor(theme.subtle)
                    }
                    .buttonStyle(.plain)
                }
            }
            .padding(.horizontal, 10)
            .frame(height: 34)
            .background(
                RoundedRectangle(cornerRadius: 8).fill(theme.paper)
                    .overlay(RoundedRectangle(cornerRadius: 8).strokeBorder(theme.line, lineWidth: 1))
            )
            .overlay(alignment: .leading) {
                if model.search.isEmpty {
                    Text("搜索灵感    ⌘F")
                        .font(.system(size: 13))
                        .foregroundColor(theme.subtle.opacity(0.7))
                        .padding(.leading, 28)
                        .allowsHitTesting(false)
                }
            }

            Text(model.totalText)
                .font(.system(size: 11.5))
                .foregroundColor(theme.subtle)
                .padding(.top, 8)
                .padding(.bottom, 6)

            if model.filtered.isEmpty {
                Text(model.emptyText)
                    .font(.system(size: 12.5))
                    .foregroundColor(theme.subtle)
                    .lineSpacing(3)
                    .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)
                    .padding(.top, 12)
            } else {
                ScrollViewReader { proxy in
                    ScrollView {
                        LazyVStack(alignment: .leading, spacing: 4) {
                            ForEach(model.filtered) { item in
                                IdeaRow(item: item, selected: model.current?.id == item.id, theme: theme) {
                                    model.clickRow(item)
                                }
                                .id(item.id)
                            }
                        }
                        .padding(.trailing, 2)
                    }
                    .onChange(of: model.current?.id) { _, id in
                        if let id = id {
                            withAnimation { proxy.scrollTo(id, anchor: .center) }
                        }
                    }
                }
                .frame(maxHeight: .infinity)
            }

            if height >= 460 {
                Text("灵感仅保存在这台 Mac 上")
                    .font(.system(size: 11))
                    .foregroundColor(theme.subtle)
                    .padding(.top, 8)
                Text("快捷键 ⌃⌥⇧J")
                    .font(.system(size: 11))
                    .foregroundColor(theme.subtle)
                    .padding(.top, 2)
            }
        }
        .padding(.horizontal, 18)
        .padding(.top, height >= 465 ? 22 : 12)
        .padding(.bottom, height >= 465 ? 16 : 8)
        .frame(width: width, alignment: .leading)
        .background(theme.rail)
    }
}

struct IdeasMainPane: View {
    @ObservedObject var model: IdeasModel
    let theme: Theme
    let narrow: Bool
    let available: CGFloat
    let height: CGFloat
    let libraryVisible: Bool
    var focus: FocusState<IdeasField?>.Binding

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            header
            editor
            if model.draft.isEmpty && model.current == nil {
                templates
            }
            actions
            Text(model.status)
                .font(.system(size: 12))
                .foregroundColor(model.statusWarning ? theme.danger : theme.subtle)
                .padding(.top, 10)
                .lineLimit(2)
                .fixedSize(horizontal: false, vertical: true)
        }
        .padding(.horizontal, available < 560 ? 16 : 30)
        .padding(.top, available < 560 ? 16 : 24)
        .padding(.bottom, available < 560 ? 12 : 18)
        .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)
    }

    private var header: some View {
        HStack(alignment: .center, spacing: 10) {
            if narrow {
                IdeaButton(title: "‹ 灵感列表", kind: .ghost, theme: theme, height: 30, horizontal: 8) {
                    model.toggleFocus()
                }
            }
            Text(model.headingText)
                .font(.system(size: 23, weight: .semibold))
                .foregroundColor(theme.foreground)
            Text(model.stateText)
                .font(.system(size: 11.5, weight: .semibold))
                .foregroundColor(model.dirty ? theme.green : theme.subtle)
                .padding(.horizontal, 9)
                .padding(.vertical, 3)
                .background(Capsule().fill(model.dirty ? theme.tint : theme.rail))
            Spacer(minLength: 0)
            if available >= 485 {
                Text(model.countText())
                    .font(.system(size: 12))
                    .monospacedDigit()
                    .foregroundColor(model.over ? theme.danger : theme.subtle)
            }
            if available >= 395 {
                IdeaButton(title: libraryVisible ? "专注写作" : "灵感列表", kind: .ghost, theme: theme,
                           height: 30, horizontal: 8) {
                    model.toggleFocus()
                }
                .help(libraryVisible ? "隐藏列表  F6" : "显示列表  F6")
            }
            if !libraryVisible {
                IdeaButton(title: "+ 新建", kind: .secondary, theme: theme, height: 30, horizontal: 12) {
                    model.newIdea()
                }
            }
        }
        .padding(.bottom, 14)
    }

    private var editor: some View {
        ZStack(alignment: .topLeading) {
            RoundedRectangle(cornerRadius: 12, style: .continuous)
                .fill(theme.paper)
                .overlay(
                    RoundedRectangle(cornerRadius: 12, style: .continuous)
                        .strokeBorder(theme.line, lineWidth: 1)
                )
            TextEditor(text: Binding(get: { model.draft }, set: { model.setDraft($0) }))
                .font(.system(size: 15))
                .lineSpacing(3)
                .scrollContentBackground(.hidden)
                .background(Color.clear)
                .padding(.horizontal, 6)
                .padding(.vertical, 6)
                .focused(focus, equals: .draft)
            if model.draft.isEmpty {
                Text("下次想问 ChatGPT 什么？")
                    .font(.system(size: 15))
                    .foregroundColor(theme.subtle.opacity(0.7))
                    .padding(.leading, 13)
                    .padding(.top, 12)
                    .allowsHitTesting(false)
            }
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity)
    }

    private var templates: some View {
        HStack(spacing: 8) {
            Text("模板")
                .font(.system(size: 12))
                .foregroundColor(theme.subtle)
            templateButton("任务提纲", "任务目标\r\n\r\n背景与材料\r\n\r\n具体要求\r\n\r\n期望交付物\r\n")
            templateButton("继续任务", "请先核对当前进度，跳过已经完成的步骤，继续以下任务。\r\n\r\n已完成\r\n\r\n待完成\r\n\r\n验收标准\r\n")
            templateButton("对比方案", "需要解决的问题\r\n\r\n备选方案\r\n\r\n比较维度\r\n\r\n请用表格比较各方案，给出建议和理由。")
            Spacer(minLength: 0)
            if available >= 460 {
                Text("Enter 换行　 ⌘↩ 保存")
                    .font(.system(size: 11))
                    .foregroundColor(theme.subtle)
                    .lineLimit(1)
            }
        }
        .padding(.top, 10)
    }

    private func templateButton(_ title: String, _ text: String) -> some View {
        IdeaButton(title: title, kind: .secondary, theme: theme, height: 28, horizontal: 10) {
            model.templateText(text)
        }
    }

    private var actions: some View {
        HStack(spacing: 8) {
            if model.current != nil {
                IdeaButton(title: "删除", kind: .secondary, enabled: model.canSave && !model.dirty, theme: theme) {
                    model.deleteIdea()
                }
            }
            IdeaButton(title: model.saveTitle, kind: .primary, enabled: model.canSaveNow, theme: theme) {
                _ = model.saveIdea()
            }
            IdeaButton(title: "复制全文", kind: .secondary, enabled: model.hasText, theme: theme) {
                model.copyIdea()
            }
            Spacer(minLength: 0)
            if available >= 395 {
                Text("⌘S 保存 · ⌘N 新建 · ⌘F 搜索 · F6 专注")
                    .font(.system(size: 11))
                    .foregroundColor(theme.subtle)
                    .lineLimit(1)
            }
        }
        .padding(.top, 14)
    }
}

// MARK: - Window controller

final class IdeasWindowController: NSObject, NSWindowDelegate {
    let store: QuotaStore
    let model: IdeasModel
    var window: NSWindow?
    var keyMonitor: Any?
    var terminating = false

    init(store: QuotaStore) {
        self.store = store
        self.model = IdeasModel(demo: store.demo)
        super.init()
    }

    func show(focusDraft: Bool) {
        if window == nil { makeWindow() }
        guard let win = window else { return }
        if win.isMiniaturized { win.deminiaturize(nil) }
        NSApp.activate(ignoringOtherApps: true)
        win.makeKeyAndOrderFront(nil)
        model.focusDraft()
    }

    private func makeWindow() {
        let prefs = store.prefs
        let work = (NSScreen.main ?? NSScreen.screens.first)?.visibleFrame
            ?? NSRect(x: 0, y: 0, width: 1200, height: 800)
        let minW = min(420, work.width)
        let minH = min(400, work.height)
        var w = CGFloat(prefs.IdeasWidth > 0 ? prefs.IdeasWidth : 1060)
        var h = CGFloat(prefs.IdeasHeight > 0 ? prefs.IdeasHeight : 720)
        w = max(minW, min(w, work.width * 0.96))
        h = max(minH, min(h, work.height * 0.94))
        let rect = NSRect(x: work.midX - w / 2, y: work.midY - h / 2, width: w, height: h)
        let win = NSWindow(contentRect: rect, styleMask: [.titled, .closable, .miniaturizable, .resizable],
                           backing: .buffered, defer: false)
        win.title = store.demo ? "灵感暂存 · 演示" : "灵感暂存"
        win.minSize = NSSize(width: minW, height: minH)
        win.isReleasedWhenClosed = false
        win.delegate = self
        win.tabbingMode = .disallowed
        switch prefs.Theme {
        case "dark": win.appearance = NSAppearance(named: .darkAqua)
        case "light": win.appearance = NSAppearance(named: .aqua)
        default: win.appearance = nil
        }
        win.contentView = NSHostingView(rootView: IdeasView(model: model))
        window = win
        if prefs.IdeasMaximized { win.zoom(nil) }

        keyMonitor = NSEvent.addLocalMonitorForEvents(matching: .keyDown) { [weak self] event in
            guard let self = self, let w = self.window, event.window === w else { return event }
            let flags = event.modifierFlags.intersection([.command, .control, .option, .shift])
            if event.keyCode == 97 && flags.isEmpty { // F6
                self.model.toggleFocus()
                return nil
            }
            if flags == .command {
                switch event.keyCode {
                case 1, 36: // Cmd+S / Cmd+Return
                    if self.model.canSaveNow { _ = self.model.saveIdea() }
                    return nil
                case 45: // Cmd+N
                    self.model.newIdea()
                    return nil
                case 3: // Cmd+F
                    self.model.focusSearch()
                    return nil
                default:
                    break
                }
            }
            return event
        }
    }

    func windowShouldClose(_ sender: NSWindow) -> Bool {
        if terminating { return true }
        guard model.leaveDraft() else { return false }
        store.prefs.IdeasWidth = Int(sender.frame.width)
        store.prefs.IdeasHeight = Int(sender.frame.height)
        store.prefs.IdeasMaximized = sender.isZoomed
        store.bumpPrefs()
        return true
    }
}
