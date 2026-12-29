import Foundation
import AppKit
import UserNotifications

struct RecoveryChoice {
    let label: String
    let action: (() -> Void)?
}

final class QuotaStore: ObservableObject {
    let demo: Bool

    @Published var prefs: Preferences
    @Published var data: QuotaData?
    @Published var account: Identity?
    @Published var connectionError: CodexConnectionError?
    @Published var error: String?
    @Published var loading = false
    @Published var detail = false
    @Published var pinned = false
    @Published var selectedCodex: CodexSource?
    @Published var samplesSnapshot: [UsageSample] = []
    @Published var loginInProgress = false
    @Published var tickRevision = 0
    @Published var prefsRevision = 0

    let history = UsageHistory()
    var confirmed: Identity?
    var confirmedBucket: String?
    var alerted = Set<String>()
    var failures = 0
    var nextRead = Date.distantPast
    var lastAttempt = Date.distantPast
    var lastTick = Date()
    weak var coordinator: AppCoordinator?

    private var refreshInFlight = false
    private var shuttingDown = false
    private let retryMinutes = [1, 2, 5, 15]
    private let timeFormatter: DateFormatter = {
        let f = DateFormatter()
        f.locale = Locale(identifier: "en_US_POSIX")
        f.dateFormat = "HH:mm"
        return f
    }()

    init(demo: Bool) {
        self.demo = demo
        if demo {
            prefs = Preferences()
        } else {
            var p = PreferencesStore.read()
            p.RecoveryReminders = p.RecoveryReminders.filter { !$0.Scope.isEmpty }
            prefs = p
        }
        if demo { loadDemo() }
    }

    // MARK: - Derived state

    var isCompact: Bool { prefs.Compact && !detail }
    var isPetMode: Bool { prefs.PetMode && !detail }

    var hasSharedLabel: Bool {
        guard let d = data, let a = account else { return false }
        return a.matches(confirmed) && confirmedBucket == d.primary.id
    }

    var scopeText: String {
        if demo { return "演示数据" }
        guard let d = data else { return "" }
        return hasSharedLabel ? "共享额度" : d.primary.display + " 额度"
    }

    func hhmm(_ date: Date) -> String { timeFormatter.string(from: date) }

    func statusText() -> String {
        if demo { return "演示数据" }
        if loading { return "正在刷新…" }
        if let e = error {
            if let d = data { return "旧数据 · " + hhmm(d.fetched) }
            return e
        }
        if let d = data, d.primary.windows.contains(where: { $0.awaitingReset }) { return "重置待确认" }
        if let d = data { return "更新于 " + hhmm(d.fetched) }
        return "准备读取…"
    }

    private func uniqueWindows(_ d: QuotaData) -> [WindowLimit] {
        var counts: [Int: Int] = [:]
        for w in d.primary.windows { counts[w.minutes, default: 0] += 1 }
        var seen = Set<Int>()
        var out: [WindowLimit] = []
        for w in d.primary.windows where counts[w.minutes] == 1 && !seen.contains(w.minutes) {
            seen.insert(w.minutes)
            out.append(w)
        }
        return out
    }

    // MARK: - Preferences

    @discardableResult
    func savePrefs() -> Bool {
        if demo { return true }
        return PreferencesStore.save(prefs)
    }

    func bumpPrefs() {
        prefsRevision += 1
        savePrefs()
        coordinator?.scheduleFit()
    }

    func setTheme(_ key: String) {
        prefs.Theme = key
        bumpPrefs()
    }

    func toggleLocked() {
        prefs.Locked.toggle()
        bumpPrefs()
        coordinator?.petRoamingChanged()
    }

    func toggleTopmost() {
        prefs.Topmost.toggle()
        bumpPrefs()
        coordinator?.applyTopmost()
    }

    func toggleMuted() {
        prefs.Muted.toggle()
        bumpPrefs()
    }

    func toggleCompact() {
        prefs.Compact.toggle()
        prefs.PetMode = false
        pinned = false
        detail = false
        savePrefs()
        coordinator?.modeChanged()
    }

    func toggleDetails() {
        pinned.toggle()
        detail = pinned
        coordinator?.scheduleFit()
    }

    func closeDetailsByEscape() {
        if detail {
            pinned = false
            detail = false
            coordinator?.scheduleFit()
        }
    }

    func toTray() {
        hoverWork?.cancel()
        pinned = false
        detail = false
        coordinator?.hidePanel()
        if failures == 0 && !demo {
            nextRead = Date().addingTimeInterval(900)
            scheduleRecoveryCheck()
        }
        coordinator?.scheduleFit()
    }

    func layoutChanged() {
        coordinator?.scheduleFit()
    }

    private var hoverWork: DispatchWorkItem?

    func hoverChanged(_ inside: Bool) {
        hoverWork?.cancel()
        if inside {
            guard !pinned, !isCompact, !isPetMode, data != nil else { return }
            let work = DispatchWorkItem { [weak self] in
                guard let self = self else { return }
                guard !self.pinned, !self.isCompact, !self.isPetMode, self.data != nil else { return }
                self.detail = true
                self.coordinator?.scheduleFit()
            }
            hoverWork = work
            DispatchQueue.main.asyncAfter(deadline: .now() + 0.4, execute: work)
        } else if !pinned && detail {
            detail = false
            coordinator?.scheduleFit()
        }
    }

    // MARK: - Refresh

    func refreshSoonManual() {
        refresh(manual: true)
    }

    func refresh(manual: Bool) {
        if demo {
            if manual {
                loadDemo()
                tickRevision += 1
                coordinator?.scheduleFit()
            }
            return
        }
        if refreshInFlight || shuttingDown { return }
        let now = Date()
        if manual && error == nil && now >= lastAttempt && now.timeIntervalSince(lastAttempt) < 10 { return }
        refreshInFlight = true
        loading = true
        lastAttempt = now
        let preferred = prefs.Cli
        let previous = selectedCodex
        coordinator?.scheduleFit()
        DispatchQueue.global(qos: .userInitiated).async { [weak self] in
            guard let self = self else { return }
            do {
                let updated = try Codex.read(preferred: preferred, previous: previous, onIdentity: { identity in
                    DispatchQueue.main.sync { self.acceptIdentity(identity) }
                }, isCancelled: { self.shuttingDown })
                DispatchQueue.main.async { self.finishSuccess(updated) }
            } catch {
                DispatchQueue.main.async { self.finishFailure(error) }
            }
        }
    }

    private func finishSuccess(_ updated: QuotaData) {
        refreshInFlight = false
        loading = false
        if let old = data, old.accountId != updated.accountId {
            confirmed = nil
            alerted.removeAll()
        }
        if data == nil || data!.primary.id != updated.primary.id ||
            data!.primary.windows.map({ $0.minutes }) != updated.primary.windows.map({ $0.minutes }) {
            confirmed = nil
        }
        let previous = data
        data = updated
        selectedCodex = updated.source
        connectionError = nil
        error = nil
        failures = 0
        history.record(updated)
        samplesSnapshot = history.samples
        let windowSummary = updated.primary.windows.map { w in
            "\(w.minutes)m used=\(w.used.map { String(format: "%.0f", $0) } ?? "-") reset=\(w.reset.map { Int($0.timeIntervalSince1970) } ?? 0)"
        }.joined(separator: "; ")
        AppLog.write("success account=\(updated.account.display) plan=\(updated.account.plan) source=\((updated.source?.path) ?? "-") latency=\(updated.latencyMs)ms windows=[\(windowSummary)]")
        nextRead = Date().addingTimeInterval((coordinator?.panelVisible ?? true) ? 300 : 900)
        alertIfNeeded()
        checkRecovery(previous)
        scheduleRecoveryCheck()
        coordinator?.quotaUpdated()
        coordinator?.scheduleFit()
    }

    private func finishFailure(_ err: Error) {
        refreshInFlight = false
        loading = false
        if err is AccountTransitionError {
            connectionError = nil
            error = "账号正在切换，稍后重试"
            nextRead = Date().addingTimeInterval(10)
            coordinator?.scheduleFit()
            return
        }
        if let ce = err as? CodexConnectionError {
            connectionError = ce
            error = ce.message
            AppLog.write("failure kind=\(ce.kind) message=\(ce.message) checks=\(ce.checks)")
        } else if let we = err as? WidgetError {
            connectionError = nil
            error = we.message
            AppLog.write("failure message=\(we.message)")
        } else {
            connectionError = nil
            error = "无法获取额度，请重试"
            AppLog.write("failure unexpected=\(err)")
        }
        let idx = min(failures, retryMinutes.count - 1)
        nextRead = Date().addingTimeInterval(Double(retryMinutes[idx]) * 60)
        if failures < retryMinutes.count { failures += 1 }
        coordinator?.scheduleFit()
    }

    func acceptIdentity(_ next: Identity?) {
        if next == nil || account == nil || !(account?.matches(next) ?? false) {
            data = nil
            confirmed = nil
            confirmedBucket = nil
            alerted.removeAll()
            history.clearView()
            samplesSnapshot = []
        }
        account = next
        coordinator?.scheduleFit()
    }

    func tick() {
        if demo { return }
        let now = Date()
        let woke = now.timeIntervalSince(lastTick) > 30 || now < lastTick
        lastTick = now
        var crossedReset = false
        if let d = data {
            crossedReset = d.primary.windows.contains { w in
                w.awaitingReset && (w.reset ?? .distantPast) > d.fetched
            }
        }
        if woke || now >= nextRead || (crossedReset && failures == 0 && now.timeIntervalSince(lastAttempt) > 60) {
            refresh(manual: false)
        }
        tickRevision += 1
    }

    // MARK: - Alerts & recovery reminders

    private func alertIfNeeded() {
        guard let d = data else { return }
        var notices: [String] = []
        var activeKeys = Set<String>()
        for (i, window) in d.primary.windows.enumerated() {
            guard !window.awaitingReset, let reset = window.reset, let remaining = window.remaining else { continue }
            let key = "\(d.primary.id)/\(i)/\(Int64(reset.timeIntervalSince1970))"
            activeKeys.insert(key + "/5")
            activeKeys.insert(key + "/20")
            if remaining <= 5 {
                if alerted.insert(key + "/5").inserted {
                    alerted.insert(key + "/20")
                    notices.append(window.label + " 剩余 " + WindowLimit.percent(remaining) + "，" + window.resetLabel)
                }
            } else if remaining <= 20 && alerted.insert(key + "/20").inserted {
                notices.append(window.label + " 剩余 " + WindowLimit.percent(remaining) + "，" + window.resetLabel)
            }
        }
        alerted.formIntersection(activeKeys)
        if !prefs.Muted && !notices.isEmpty {
            notify(title: "ChatGPT 额度提醒", body: notices.joined(separator: "\n"))
        }
    }

    func notify(title: String, body: String) {
        guard Bundle.main.bundleIdentifier != nil else { return }
        let center = UNUserNotificationCenter.current()
        center.requestAuthorization(options: [.alert, .sound]) { granted, _ in
            guard granted else { return }
            let content = UNMutableNotificationContent()
            content.title = title
            content.body = body
            let request = UNNotificationRequest(identifier: UUID().uuidString, content: content, trigger: nil)
            center.add(request, withCompletionHandler: nil)
        }
    }

    func recoveryChoices() -> [RecoveryChoice] {
        var out: [RecoveryChoice] = []
        let requests = prefs.RecoveryReminders
        let scope = data.flatMap { UsageHistory.scopeKey($0) }
        var canAdd = false
        if let scope = scope, let d = data {
            for w in uniqueWindows(d) {
                if let existing = requests.first(where: { $0.Scope == scope && $0.Minutes == w.minutes }) {
                    out.append(RecoveryChoice(label: "取消 " + w.label + " 恢复提醒", action: { [weak self] in
                        self?.removeReminder(existing)
                    }))
                } else if !loading && error == nil, let remaining = w.remaining, remaining <= 20, let reset = w.reset {
                    canAdd = true
                    let request = RecoveryReminder(Scope: scope, Minutes: w.minutes,
                                                   ResetEpoch: reset.timeIntervalSince1970, Remaining: remaining)
                    out.append(RecoveryChoice(label: w.label + " · 恢复后提醒我", action: { [weak self] in
                        self?.addReminder(request)
                    }))
                }
            }
        }
        if !requests.isEmpty {
            out.append(RecoveryChoice(label: "取消全部恢复提醒（\(requests.count)）", action: { [weak self] in
                self?.removeReminder(nil)
            }))
        } else if !canAdd {
            out.append(RecoveryChoice(label: "剩余 20% 或更低时可预约", action: nil))
        }
        return out
    }

    func hasRecoveryReminder(_ window: WindowLimit) -> Bool {
        guard !prefs.RecoveryReminders.isEmpty, let d = data, let scope = UsageHistory.scopeKey(d) else { return false }
        return prefs.RecoveryReminders.contains { $0.Minutes == window.minutes && $0.Scope == scope }
    }

    private func addReminder(_ request: RecoveryReminder) {
        guard let d = data, UsageHistory.scopeKey(d) == request.Scope else { return }
        var updated = prefs.RecoveryReminders.filter { $0.Scope != request.Scope || $0.Minutes != request.Minutes }
        updated.append(request)
        saveReminders(updated)
    }

    private func removeReminder(_ request: RecoveryReminder?) {
        let updated: [RecoveryReminder]
        if let r = request {
            updated = prefs.RecoveryReminders.filter { !($0.Scope == r.Scope && $0.Minutes == r.Minutes) }
        } else {
            updated = []
        }
        saveReminders(updated)
    }

    private func saveReminders(_ updated: [RecoveryReminder]) {
        let previous = prefs.RecoveryReminders
        prefs.RecoveryReminders = updated
        prefsRevision += 1
        if !savePrefs() {
            prefs.RecoveryReminders = previous
            return
        }
        scheduleRecoveryCheck()
        coordinator?.scheduleFit()
    }

    func scheduleRecoveryCheck() {
        guard !demo, let d = data, failures == 0, let scope = UsageHistory.scopeKey(d) else { return }
        let minutes = uniqueWindows(d).map { $0.minutes }
        let nowEpoch = Date().timeIntervalSince1970
        let fetchedEpoch = d.fetched.timeIntervalSince1970
        for r in prefs.RecoveryReminders where r.Scope == scope && minutes.contains(r.Minutes) {
            var target = r.ResetEpoch
            // Keep polling when the service still reports the old limit after reset.
            if target <= fetchedEpoch { target = fetchedEpoch + 60 }
            if target < nextRead.timeIntervalSince1970 {
                nextRead = target <= nowEpoch ? Date() : Date(timeIntervalSince1970: target)
            }
        }
    }

    private func checkRecovery(_ previous: QuotaData?) {
        guard let d = data, let scope = UsageHistory.scopeKey(d) else { return }
        var notices: [String] = []
        var recovered = false
        var earlier: [WindowLimit] = []
        if let p = previous, UsageHistory.scopeKey(p) == scope { earlier = uniqueWindows(p) }
        for w in uniqueWindows(d) {
            if let idx = prefs.RecoveryReminders.firstIndex(where: { $0.Scope == scope && $0.Minutes == w.minutes }) {
                let request = prefs.RecoveryReminders[idx]
                if request.isConfirmed(window: w, fetched: d.fetched) {
                    prefs.RecoveryReminders.remove(at: idx)
                    notices.append(w.label + "剩余 " + WindowLimit.percent(w.remaining))
                    recovered = true
                }
            }
            if let old = earlier.first(where: { $0.minutes == w.minutes }),
               let oldReset = old.reset, let oldRemaining = old.remaining {
                let cycle = RecoveryReminder(Scope: scope, Minutes: w.minutes,
                                             ResetEpoch: oldReset.timeIntervalSince1970, Remaining: oldRemaining)
                if cycle.isConfirmed(window: w, fetched: d.fetched) { recovered = true }
            }
        }
        if !notices.isEmpty {
            savePrefs()
            notify(title: demo ? "额度已恢复 · 演示" : "ChatGPT 额度已恢复", body: notices.joined(separator: "，"))
        }
        if recovered { coordinator?.beginPetDance() }
    }

    // MARK: - Actions

    func openUsageReport() {
        guard let d = data else { return }
        if let url = UsageReport.write(data: d, samples: samplesSnapshot, demo: demo, stale: error != nil) {
            NSWorkspace.shared.open(url)
        } else {
            let alert = NSAlert()
            alert.messageText = "额度用量报告"
            alert.informativeText = "无法写入本地用量报告，请检查可用磁盘空间。"
            alert.runModal()
        }
    }

    func browse(_ link: String) {
        if let url = URL(string: link) { NSWorkspace.shared.open(url) }
    }

    func diagnosticsMessage() -> String {
        if demo { return "当前为演示模式。" }
        var message = statusText()
        if let ce = connectionError {
            var seen = Set<String>()
            let checks = ce.checks.filter { seen.insert($0).inserted }
            if !checks.isEmpty { message = ce.message + "\n\n" + checks.joined(separator: "\n") }
            if ce.kind == .signedOut || ce.kind == .otherLogin {
                message += "\n\n请用同一个 ChatGPT 账号登录 Codex，再核对账号和工作区。"
            } else if ce.kind == .start || ce.kind == .missing || ce.kind == .unsupported {
                message += "\n\n请安装或更新官方 Codex CLI，然后刷新。也可以手动选择 codex 可执行文件。"
            }
        } else if let s = selectedCodex {
            message += "\n\n额度来源  " + s.label
        }
        return message
    }

    private func configurationChanged() {
        selectedCodex = nil
        connectionError = nil
        data = nil
        account = nil
        confirmed = nil
        confirmedBucket = nil
        history.clearView()
        samplesSnapshot = []
        alerted.removeAll()
        savePrefs()
        nextRead = .distantPast
        refresh(manual: false)
        coordinator?.scheduleFit()
    }

    func pickCli() {
        let panel = NSOpenPanel()
        panel.canChooseFiles = true
        panel.canChooseDirectories = false
        panel.allowsMultipleSelection = false
        panel.treatsFilePackagesAsDirectories = true
        panel.message = "选择 codex 可执行文件"
        if panel.runModal() == .OK, let url = panel.url {
            prefs.Cli = url.path
            prefsRevision += 1
            configurationChanged()
        }
    }

    func resetAutoCodex() {
        prefs.Cli = ""
        prefsRevision += 1
        configurationChanged()
    }

    func loginToCodex() {
        guard !loginInProgress, let failure = connectionError,
              failure.kind == .signedOut, let source = failure.source else { return }
        loginInProgress = true
        DispatchQueue.global(qos: .userInitiated).async { [weak self] in
            let process = Process()
            process.executableURL = URL(fileURLWithPath: source.path)
            process.arguments = ["login"]
            process.currentDirectoryURL = FileManager.default.homeDirectoryForCurrentUser
            var env = ProcessInfo.processInfo.environment
            if (env["CODEX_HOME"] ?? "").trimmingCharacters(in: .whitespaces).isEmpty {
                env["CODEX_HOME"] = FileManager.default.homeDirectoryForCurrentUser
                    .appendingPathComponent(".codex").path
            }
            process.environment = env
            do {
                try process.run()
                process.waitUntilExit()
            } catch {
                // Fall through to refresh; the alert below is shown from the main thread.
            }
            DispatchQueue.main.async {
                guard let self = self else { return }
                self.loginInProgress = false
                self.lastAttempt = .distantPast
                self.refresh(manual: true)
            }
        }
    }

    func confirmShared() {
        guard let d = data, !loading, error == nil, !account!.email.isEmpty else { return }
        let alert = NSAlert()
        alert.messageText = "核对共享额度"
        alert.informativeText = "请在 ChatGPT 的「设置 → 用量」核对当前账号和工作区，确认各周期的剩余比例及重置时间与卡片一致。\n\n确认后，本次运行将当前额度标注为「共享额度」。"
        alert.addButton(withTitle: "确认")
        alert.addButton(withTitle: "取消")
        if alert.runModal() == .alertFirstButtonReturn {
            confirmed = account
            confirmedBucket = d.primary.id
            coordinator?.scheduleFit()
            prefsRevision += 1
        }
    }

    func clearShared() {
        confirmed = nil
        prefsRevision += 1
        coordinator?.scheduleFit()
    }

    func openMenu(from view: NSView?) {
        coordinator?.showContextMenu(anchorView: view)
    }

    // MARK: - Demo

    func loadDemo() {
        let demoAccount = Identity(type: "chatgpt", email: "preview@example.com", plan: "plus", workspace: "", workspaceName: "")
        account = demoAccount
        let bucket = QuotaBucket(id: "codex")
        bucket.windows.append(WindowLimit(minutes: 300, used: 32, reset: Date().addingTimeInterval(2 * 3600)))
        bucket.windows.append(WindowLimit(minutes: 10080, used: 68, reset: Date().addingTimeInterval(2 * 86400)))
        data = QuotaData(account: demoAccount, accountId: "", primary: bucket, extras: [], fetched: Date(), latencyMs: 112)
        confirmed = demoAccount
        confirmedBucket = bucket.id
        history.clearView()

        let now = Int64(Date().timeIntervalSince1970)
        let samplesCount = UsageHistory.retentionDays * 24 * 4
        var samples: [UsageSample] = []
        samples.reserveCapacity(samplesCount + 1)
        for i in 0...samplesCount {
            let time = now - Int64(samplesCount - i) * 15 * 60
            var shortReset = now + 2 * 3600
            shortReset -= (shortReset - time - 1) / (5 * 3600) * (5 * 3600)
            var weekReset = now + 2 * 86400
            weekReset -= (weekReset - time - 1) / (7 * 86400) * (7 * 86400)
            let shortFraction = 1.0 - Double(shortReset - time) / (5.0 * 3600)
            let cycle = (now + 2 * 3600 - shortReset) / (5 * 3600)
            let shortBase: Int64 = cycle == 0 ? 53 : (44 + (cycle * 17) % 41)
            let shortUsed = floor(shortFraction * Double(shortBase))
            let weeklyUsed = floor((1.0 - Double(weekReset - time) / (7.0 * 86400)) * 95.3)
            samples.append(UsageSample(Time: time, Readings: [
                UsageReading(Minutes: 300, Used: shortUsed, Reset: shortReset),
                UsageReading(Minutes: 10080, Used: weeklyUsed, Reset: weekReset)
            ]))
        }
        history.setSamples(samples)
        samplesSnapshot = samples
    }

    func previewRecovery(_ restore: Bool) {
        guard let d = data, let first = d.primary.windows.first else { return }
        if (first.remaining ?? 0) > 20 { first.used = 95 }
        if restore {
            let previous = d
            let fetched = (first.reset ?? Date()).addingTimeInterval(1)
            let bucket = QuotaBucket(id: d.primary.id)
            bucket.windows.append(WindowLimit(minutes: first.minutes, used: 8,
                                              reset: fetched.addingTimeInterval(Double(first.minutes) * 60)))
            if d.primary.windows.count > 1 {
                let second = d.primary.windows[1]
                bucket.windows.append(WindowLimit(minutes: second.minutes, used: second.used, reset: second.reset))
            }
            data = QuotaData(account: d.account, accountId: d.accountId, primary: bucket,
                             extras: d.extras, fetched: fetched, latencyMs: d.latencyMs)
            checkRecovery(previous)
        }
        coordinator?.scheduleFit()
    }
}
