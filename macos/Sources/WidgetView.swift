import SwiftUI
import AppKit

// MARK: - Small building blocks

struct FlatButton: View {
    let title: String
    var size: CGFloat = 12
    var weight: Font.Weight = .regular
    var icon: Bool = false
    var color: Color
    var hoverColor: Color
    var minWidth: CGFloat? = nil
    var minHeight: CGFloat = 30
    var horizontalPadding: CGFloat? = nil
    let action: () -> Void
    @State private var hovering = false

    var body: some View {
        Button(action: action) {
            Text(title)
                .font(.system(size: size, weight: weight))
                .foregroundColor(color)
                .frame(minWidth: minWidth, minHeight: minHeight)
                .padding(.horizontal, horizontalPadding ?? (icon ? 0 : 7))
                .background(RoundedRectangle(cornerRadius: 7).fill(hovering ? hoverColor : Color.clear))
                .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .onHover { hovering = $0 }
    }
}

struct RingMark: View {
    let color: Color
    var size: CGFloat = 13
    var body: some View {
        RoundedRectangle(cornerRadius: 8, style: .continuous)
            .strokeBorder(color, lineWidth: 3)
            .frame(width: size, height: size)
    }
}

struct EllipsisMenuButton: View {
    let theme: Theme
    var minHeight: CGFloat = 30
    @EnvironmentObject var env: WidgetEnvironment

    var body: some View {
        FlatButton(title: "⋯", size: 16, icon: true, color: theme.subtle, hoverColor: theme.hover,
                   minWidth: 29, minHeight: minHeight, horizontalPadding: 0) {
            env.coordinator?.showContextMenu(anchorView: nil)
        }
        .help("打开菜单")
    }
}

final class WidgetEnvironment: ObservableObject {
    weak var coordinator: AppCoordinator?
}

// MARK: - Root widget view

struct WidgetView: View {
    @ObservedObject var store: QuotaStore
    @ObservedObject var windowBox: WindowBox
    @Environment(\.colorScheme) private var systemScheme
    @EnvironmentObject var env: WidgetEnvironment
    @State private var dragOrigin: NSPoint? = nil

    private var effectiveDark: Bool {
        switch store.prefs.Theme {
        case "dark": return true
        case "light": return false
        default: return systemScheme == .dark
        }
    }

    var body: some View {
        let dark = effectiveDark
        let theme = Theme(dark: dark)
        let compact = store.isCompact
        let radius: CGFloat = compact ? 13 : 18
        let width: CGFloat = compact ? 168 : 298

        VStack(alignment: .leading, spacing: 0) {
            if compact {
                CompactCard(store: store, theme: theme)
            } else {
                StandardCard(store: store, theme: theme)
            }
        }
        .frame(width: width, alignment: .topLeading)
        .background(
            RoundedRectangle(cornerRadius: radius, style: .continuous)
                .fill(theme.surface)
                .overlay(
                    RoundedRectangle(cornerRadius: radius, style: .continuous)
                        .strokeBorder(theme.line, lineWidth: 1)
                )
        )
        .contentShape(RoundedRectangle(cornerRadius: radius, style: .continuous))
        .background(WindowAccessor(box: windowBox))
        .onTapGesture(count: 2) { store.toggleCompact() }
        .gesture(dragGesture)
        .onHover { inside in store.hoverChanged(inside) }
        .preferredColorScheme(store.prefs.Theme == "system" ? nil : (store.prefs.Theme == "dark" ? .dark : .light))
        .environmentObject(env)
        .id(store.demo ? "demo" : "live")
    }

    private var dragGesture: some Gesture {
        DragGesture(minimumDistance: 4, coordinateSpace: .global)
            .onChanged { value in
                guard !store.prefs.Locked, let win = windowBox.window else { return }
                if dragOrigin == nil { dragOrigin = win.frame.origin }
                if let origin = dragOrigin {
                    win.setFrameOrigin(NSPoint(x: origin.x + value.translation.width,
                                               y: origin.y - value.translation.height))
                }
            }
            .onEnded { _ in
                dragOrigin = nil
                if !store.prefs.Locked { env.coordinator?.dragEnded() }
            }
    }
}

// MARK: - Standard card

struct StandardCard: View {
    @ObservedObject var store: QuotaStore
    let theme: Theme

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            HStack(alignment: .center, spacing: 0) {
                HStack(spacing: 8) {
                    RingMark(color: theme.green)
                    Text("ChatGPT")
                        .font(.system(size: 15, weight: .semibold))
                        .foregroundColor(theme.foreground)
                }
                Spacer(minLength: 0)
                HStack(spacing: 0) {
                    FlatButton(title: "↻", size: 16, icon: true, color: theme.subtle, hoverColor: theme.hover,
                               minWidth: 29, minHeight: 30, horizontalPadding: 0) {
                        store.refreshSoonManual()
                    }
                    .help("立即刷新（F5）")
                    FlatButton(title: "−", size: 16, icon: true, color: theme.subtle, hoverColor: theme.hover,
                               minWidth: 29, minHeight: 30, horizontalPadding: 0) {
                        store.toggleCompact()
                    }
                    .help("收起卡片（也可双击）")
                    EllipsisMenuButton(theme: theme)
                }
            }

            Text(identityLine)
                .font(.system(size: 12))
                .foregroundColor(theme.subtle)
                .lineLimit(1)
                .truncationMode(.tail)
                .padding(.top, 2)
                .padding(.bottom, 9)
                .help(identityLine)

            if !store.scopeText.isEmpty && !store.demo {
                Text(store.scopeText)
                    .font(.system(size: 11, weight: .semibold))
                    .foregroundColor(theme.green)
                    .padding(.bottom, 4)
            }

            if let d = store.data {
                ForEach(Array(d.primary.windows.enumerated()), id: \.offset) { _, window in
                    StandardLimitRow(store: store, window: window, theme: theme)
                }
            } else if store.error != nil {
                ErrorActionView(store: store, theme: theme)
                    .padding(.bottom, 6)
            }

            VStack(alignment: .leading, spacing: 0) {
                Rectangle().fill(theme.line).frame(height: 1)
                    .padding(.top, 8)
                HStack(alignment: .center, spacing: 4) {
                    Text(store.statusText())
                        .font(.system(size: 11))
                        .foregroundColor(store.error != nil ? theme.amber : theme.subtle)
                        .lineLimit(store.data == nil ? nil : 1)
                        .fixedSize(horizontal: false, vertical: true)
                        .help(store.error ?? store.statusText())
                    Spacer(minLength: 4)
                    FlatButton(title: store.pinned ? "收起详情" : "详情 ›", size: 12,
                               color: theme.subtle, hoverColor: theme.hover,
                               minHeight: 26, horizontalPadding: 7) {
                        store.toggleDetails()
                    }
                }
                .padding(.top, 2)
            }

            if store.detail {
                DetailsSection(store: store, theme: theme)
            }
        }
        .padding(.leading, 15)
        .padding(.trailing, 15)
        .padding(.top, 8)
        .padding(.bottom, 10)
    }

    private var identityLine: String {
        if let a = store.account, a.isChatGpt {
            return a.display + "  ·  " + planLabel(a.plan)
        }
        return "ChatGPT 账号"
    }
}

struct StandardLimitRow: View {
    @ObservedObject var store: QuotaStore
    let window: WindowLimit
    let theme: Theme

    var body: some View {
        let value: Double? = window.awaitingReset ? nil : window.remaining
        let tone: Color = {
            if store.error != nil || value == nil { return theme.subtle }
            let v = value!
            if v <= 5 { return theme.red }
            if v <= 20 { return theme.amber }
            return theme.green
        }()
        let normal = store.error == nil && value != nil && value! > 20

        VStack(alignment: .leading, spacing: 0) {
            HStack(alignment: .firstTextBaseline, spacing: 4) {
                Text(window.label + "剩余")
                    .font(.system(size: 13))
                    .foregroundColor(theme.foreground)
                Spacer(minLength: 0)
                Text(WindowLimit.percent(value))
                    .font(.system(size: 24, weight: .semibold))
                    .monospacedDigit()
                    .foregroundColor(tone)
            }
            GeometryReader { geo in
                ZStack(alignment: .leading) {
                    RoundedRectangle(cornerRadius: 3).fill(theme.line)
                    if let v = value, v > 0 {
                        RoundedRectangle(cornerRadius: 3).fill(tone)
                            .frame(width: geo.size.width * CGFloat(min(1.0, max(0.0, v) / 100.0)))
                    }
                }
            }
            .frame(height: 5)
            .padding(.top, 4)
            .padding(.bottom, 4)
            Text(resetLine(value))
                .font(.system(size: 11))
                .foregroundColor(normal ? theme.subtle : tone)
        }
        .padding(.top, 8)
        .padding(.bottom, 4)
    }

    private func resetLine(_ value: Double?) -> String {
        var s = window.resetLabel
        if store.hasRecoveryReminder(window) {
            s += "  ·  已预约恢复提醒"
        } else if store.error == nil, let v = value {
            if v <= 5 { s += "  ·  告急" } else if v <= 20 { s += "  ·  偏低" }
        }
        return s
    }
}

struct ErrorActionView: View {
    @ObservedObject var store: QuotaStore
    let theme: Theme

    var body: some View {
        let kind = store.connectionError?.kind ?? .service
        let missingManual = kind == .missing && !store.prefs.Cli.isEmpty
        let label: String = {
            if missingManual { return "恢复自动查找 Codex" }
            if kind == .missing || kind == .start || kind == .unsupported { return "安装或更新 Codex ↗" }
            if kind == .signedOut { return "用 ChatGPT 登录 Codex…" }
            if kind == .otherLogin { return "查看登录说明 ↗" }
            return "重试"
        }()
        FlatButton(title: label, size: 12, weight: .semibold, color: theme.foreground, hoverColor: theme.hover,
                   minHeight: 28, horizontalPadding: 9) {
            if label == "重试" {
                store.refreshSoonManual()
            } else if missingManual {
                store.resetAutoCodex()
            } else if kind == .signedOut {
                store.loginToCodex()
            } else {
                store.browse(Codex.setupLink)
            }
        }
    }
}

// MARK: - Details

struct DetailsSection: View {
    @ObservedObject var store: QuotaStore
    let theme: Theme

    var body: some View {
        ScrollView(.vertical, showsIndicators: true) {
            VStack(alignment: .leading, spacing: 2) {
                if let e = store.error {
                    Text(e)
                        .font(.system(size: 11))
                        .foregroundColor(theme.amber)
                        .fixedSize(horizontal: false, vertical: true)
                        .padding(.vertical, 2)
                }
                if let d = store.data {
                    UsageSummaryView(store: store, theme: theme)
                    infoLine(store.demo ? "模拟额度" : "来源  " + (store.selectedCodex?.label ?? "Codex App Server"))
                    infoLine("上次成功  " + dateString(d.fetched))
                    ForEach(Array(([d.primary] + d.extras).enumerated()), id: \.offset) { _, quota in
                        ForEach(Array(quota.windows.enumerated()), id: \.offset) { _, w in
                            infoLine(quotaLine(quota, w))
                        }
                    }
                }
                if !store.demo {
                    FlatButton(title: "官方用量说明 ↗", size: 12, color: theme.subtle, hoverColor: theme.hover,
                               minHeight: 26, horizontalPadding: 7) {
                        store.browse(Codex.usageLink)
                    }
                    .padding(.top, 2)
                }
            }
            .frame(maxWidth: .infinity, alignment: .leading)
        }
        .frame(maxHeight: 264)
        .padding(.top, 5)
    }

    private func infoLine(_ text: String) -> some View {
        Text(text)
            .font(.system(size: 11))
            .foregroundColor(theme.subtle)
            .fixedSize(horizontal: false, vertical: true)
            .padding(.vertical, 2)
    }

    private func dateString(_ date: Date) -> String {
        let f = DateFormatter()
        f.locale = Locale(identifier: "en_US_POSIX")
        f.dateFormat = "MM-dd HH:mm:ss"
        return f.string(from: date)
    }

    private func quotaLine(_ quota: QuotaBucket, _ w: WindowLimit) -> String {
        let base = quota.display + " · " + w.label
        if w.awaitingReset { return base + "，等待确认重置" }
        return base + "，已用 " + WindowLimit.percent(w.used) + "，剩余 " +
            WindowLimit.percent(w.remaining) + "，" + w.resetLabel
    }
}

struct UsageSummaryView: View {
    @ObservedObject var store: QuotaStore
    let theme: Theme

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            HStack(alignment: .center, spacing: 4) {
                Text("近 24 小时")
                    .font(.system(size: 12, weight: .semibold))
                    .foregroundColor(theme.foreground)
                Spacer(minLength: 0)
                FlatButton(title: "打开用量报告 ↗", size: 12, weight: .semibold,
                           color: theme.green, hoverColor: theme.hover, minHeight: 24, horizontalPadding: 6) {
                    store.openUsageReport()
                }
            }
            let recent = recentSamples
            if let d = store.data {
                ForEach(Array(uniqueMinutes(d).enumerated()), id: \.offset) { _, minutes in
                    let values = recent.flatMap { $0.Readings ?? [] }.filter { $0.Minutes == minutes }.map { $0.Used }
                    let peak: String = values.isEmpty ? "—" : WindowLimit.percent(values.max())
                    let label = d.primary.windows.first(where: { $0.minutes == minutes })?.label ?? "\(minutes) 分钟"
                    HStack {
                        Text(label + "已用峰值")
                            .font(.system(size: 11))
                            .foregroundColor(theme.subtle)
                        Spacer(minLength: 0)
                        Text(peak)
                            .font(.system(size: 15, weight: .semibold))
                            .monospacedDigit()
                            .foregroundColor(theme.foreground)
                    }
                    .padding(.vertical, 2)
                }
            }
            Text("\(recent.count) 次" + (store.demo ? "模拟" : "") + "采样")
                .font(.system(size: 11))
                .foregroundColor(theme.subtle)
                .padding(.top, 2)
        }
        .padding(.horizontal, 10)
        .padding(.top, 3)
        .padding(.bottom, 5)
        .background(RoundedRectangle(cornerRadius: 9).fill(theme.hover))
        .padding(.top, 1)
        .padding(.bottom, 6)
    }

    private var recentSamples: [UsageSample] {
        let cutoff = Date().timeIntervalSince1970 - 24 * 3600
        return store.samplesSnapshot.filter { Double($0.Time) >= cutoff }
    }

    private func uniqueMinutes(_ d: QuotaData) -> [Int] {
        var seen = Set<Int>()
        var out: [Int] = []
        for w in d.primary.windows where !seen.contains(w.minutes) {
            seen.insert(w.minutes)
            out.append(w.minutes)
        }
        return out
    }
}

// MARK: - Compact card

struct CompactCard: View {
    @ObservedObject var store: QuotaStore
    let theme: Theme

    var body: some View {
        VStack(alignment: .leading, spacing: 0) {
            if let d = store.data {
                ForEach(Array(d.primary.windows.enumerated()), id: \.offset) { _, window in
                    CompactLimitRow(store: store, window: window, theme: theme)
                }
            } else {
                Text(store.error ?? "正在连接…")
                    .font(.system(size: 11))
                    .foregroundColor(store.error == nil ? theme.subtle : theme.amber)
                    .fixedSize(horizontal: false, vertical: true)
                    .padding(.top, 3)
                    .padding(.bottom, 4)
            }
            CompactConnection(store: store, theme: theme)
        }
        .padding(.leading, 12)
        .padding(.trailing, 10)
        .padding(.top, 6)
        .padding(.bottom, 3)
    }
}

struct CompactLimitRow: View {
    @ObservedObject var store: QuotaStore
    let window: WindowLimit
    let theme: Theme

    var body: some View {
        let value: Double? = window.awaitingReset ? nil : window.remaining
        let tone: Color = {
            if store.error != nil || value == nil { return theme.subtle }
            let v = value!
            if v <= 5 { return theme.red }
            if v <= 20 { return theme.amber }
            return theme.green
        }()
        VStack(alignment: .leading, spacing: 0) {
            HStack(alignment: .firstTextBaseline, spacing: 4) {
                Text(window.shortLabel + "剩余")
                    .font(.system(size: 12))
                    .foregroundColor(theme.foreground)
                Spacer(minLength: 0)
                Text(WindowLimit.percent(value))
                    .font(.system(size: 17, weight: .semibold))
                    .monospacedDigit()
                    .foregroundColor(tone)
            }
            Text(window.compactReset + (store.hasRecoveryReminder(window) ? " · 已预约" : ""))
                .font(.system(size: 10.5))
                .foregroundColor(theme.subtle)
                .lineLimit(1)
                .help(window.resetLabel + (store.hasRecoveryReminder(window) ? " · 已预约恢复提醒" : ""))
        }
        .padding(.top, 4)
    }
}

struct CompactConnection: View {
    @ObservedObject var store: QuotaStore
    let theme: Theme

    var body: some View {
        let online = store.error == nil && store.data != nil
        let tone: Color = online ? theme.green : (store.error == nil ? theme.subtle : theme.amber)
        let label: String = {
            if store.loading { return "连接中" }
            if online { return "\(max(1, store.data?.latencyMs ?? 1)) ms" }
            if store.error == nil { return "待连接" }
            return store.data == nil ? "连接异常" : "离线 · 旧值"
        }()
        VStack(spacing: 0) {
            Rectangle().fill(theme.line).frame(height: 1)
                .padding(.top, 5)
            HStack(alignment: .center, spacing: 0) {
                Circle()
                    .fill(store.loading ? theme.subtle : tone)
                    .frame(width: 6, height: 6)
                    .padding(.trailing, 6)
                Text(label)
                    .font(.system(size: 10, weight: online ? .semibold : .regular))
                    .foregroundColor(store.loading ? theme.subtle : tone)
                    .help(store.error ?? (store.demo ? "模拟延时" : (online ? "额度接口响应耗时" : "等待响应")))
                Spacer(minLength: 0)
                EllipsisMenuButton(theme: theme, minHeight: 26)
            }
            .padding(.top, 1)
        }
    }
}
