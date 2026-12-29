import Foundation

enum SelfTest {
    static var passed = 0
    static var failed = 0

    static func check(_ name: String, _ ok: Bool) {
        if ok {
            passed += 1
            print("PASS  \(name)")
        } else {
            failed += 1
            print("FAIL  \(name)")
        }
    }

    static func run() -> Int32 {
        print("ChatGPTQuota macOS selftest, data=\(AppPaths.support.path)")
        testPreferences()
        testWindowLimits()
        testParseLimits()
        testIdentity()
        testReminders()
        testIdeas()
        testHistoryAndReport()
        print("SELFTEST \(failed == 0 ? "OK" : "FAILED") passed=\(passed) failed=\(failed)")
        return failed == 0 ? 0 : 1
    }

    // MARK: Preferences

    private static func testPreferences() {
        let prefs = Preferences()
        check("prefs defaults", prefs.Compact == false && prefs.Topmost && prefs.IdeasHotkey && prefs.Theme == "system")
        var p = Preferences()
        p.Compact = true
        p.Theme = "dark"
        p.X = 120
        p.Y = 240
        p.RecoveryReminders = [RecoveryReminder(Scope: "scope-a", Minutes: 300, ResetEpoch: 1234.5, Remaining: 10)]
        check("prefs save", PreferencesStore.save(p))
        let q = PreferencesStore.read()
        check("prefs read", q.Compact && q.Theme == "dark" && q.X == 120 && q.Y == 240)
        check("prefs reminder roundtrip", q.RecoveryReminders.count == 1 &&
              q.RecoveryReminders.first?.Scope == "scope-a" && q.RecoveryReminders.first?.Remaining == 10)
        try? FileManager.default.removeItem(at: AppPaths.settingsFile)
    }

    // MARK: Window limits

    private static func testWindowLimits() {
        let w = WindowLimit(minutes: 300, used: 56, reset: Date().addingTimeInterval(3600))
        check("remaining", w.remaining == 44)
        check("percent 44", WindowLimit.percent(44) == "44%")
        check("percent 33.3", WindowLimit.percent(33.333) == "33.3%")
        check("percent <1", WindowLimit.percent(0.4) == "<1%")
        check("percent >99", WindowLimit.percent(99.6) == ">99%")
        check("percent nil", WindowLimit.percent(nil) == "—")
        check("labels", w.label == "5 小时" && w.shortLabel == "5h")
        check("week labels", WindowLimit(minutes: 10080).label == "周额度" && WindowLimit(minutes: 10080).shortLabel == "周")
        check("day labels", WindowLimit(minutes: 1440).label == "1 天" && WindowLimit(minutes: 1440).shortLabel == "1d")
        let expired = WindowLimit(minutes: 300, used: 5, reset: Date().addingTimeInterval(-60))
        check("awaitingReset", expired.awaitingReset && expired.resetLabel == "等待确认重置" && expired.compactReset == "重置待确认")
        let unknown = WindowLimit(minutes: 300, used: 5, reset: nil)
        check("reset unknown", unknown.resetLabel == "重置时间未知" && !unknown.awaitingReset)
        check("today label", w.resetLabel.contains("今天 ") && w.resetLabel.hasSuffix(" 重置"))
    }

    // MARK: Codex response parsing

    private static func testParseLimits() {
        let identity = Identity(type: "chatgpt", email: "defe@example.com", plan: "plus")
        let result: [String: Any] = [
            "rateLimits": [
                "limitId": "codex",
                "primary": ["usedPercent": 56, "windowDurationMins": 300, "resetsAt": 1797854651],
                "secondary": ["usedPercent": 9, "windowDurationMins": 10080, "resetsAt": 1798441451],
                "planType": "plus"
            ],
            "accountId": "e755b84c"
        ]
        do {
            let d = try Codex.parseLimits(result, identity: identity)
            check("parse primary id", d.primary.id == "codex")
            check("parse windows", d.primary.windows.count == 2)
            check("parse 300m", d.primary.windows[0].minutes == 300 && d.primary.windows[0].used == 56 && d.primary.windows[0].remaining == 44)
            check("parse 10080m", d.primary.windows[1].minutes == 10080 && d.primary.windows[1].used == 9)
            check("parse reset", d.primary.windows[0].reset?.timeIntervalSince1970 == 1797854651)
            check("parse accountId", d.accountId == "e755b84c")
            check("parse extras", d.extras.isEmpty)
        } catch {
            check("parse limits threw \(error)", false)
        }

        let multi: [String: Any] = [
            "rateLimitsByLimitId": [
                "codex": ["primary": ["usedPercent": 10, "windowDurationMins": 300, "resetsAt": 1],
                          "secondary": ["usedPercent": 20, "windowDurationMins": 10080, "resetsAt": 2]],
                "other": ["limitName": "Other", "primary": ["usedPercent": 30, "windowDurationMins": 60, "resetsAt": 3]]
            ]
        ]
        if let d2 = try? Codex.parseLimits(multi, identity: identity) {
            check("byLimitId primary", d2.primary.id == "codex" && d2.primary.windows.count == 2)
            check("byLimitId extras", d2.extras.count == 1 && d2.extras[0].id == "other" && d2.extras[0].display == "Other")
        } else {
            check("byLimitId parsed", false)
        }

        let empty: [String: Any] = ["rateLimits": ["primary": NSNull()]]
        var threw = false
        do { _ = try Codex.parseLimits(empty, identity: identity) } catch { threw = true }
        check("empty limits throws", threw)

        let clamped: [String: Any] = [
            "rateLimits": ["primary": ["usedPercent": 143, "windowDurationMins": 300, "resetsAt": 0]]
        ]
        if let d3 = try? Codex.parseLimits(clamped, identity: identity) {
            check("used clamped", d3.primary.windows[0].used == 100 && d3.primary.windows[0].reset == nil)
        } else {
            check("clamped parsed", false)
        }
    }

    // MARK: Identity

    private static func testIdentity() {
        let a = Identity(type: "chatgpt", email: "defe@example.com", plan: "plus")
        check("mask email", a.display == "d***@e***.com")
        check("empty identity", Identity().display == "ChatGPT 账号" && !Identity().isChatGpt)
        check("identity matches", a.matches(a) && !a.matches(Identity(type: "chatgpt", email: "x@y.com", plan: "plus")))
        check("isChatGpt", a.isChatGpt && Identity(type: "chatgptAuthTokens").isChatGpt)
        check("plan label", planLabel("plus") == "Plus" && planLabel("pro_tier") == "Pro Tier" && planLabel("") == "套餐未知")
    }

    // MARK: Recovery reminders

    private static func testReminders() {
        let now = Date()
        let reset = now.addingTimeInterval(-10)
        let fired = RecoveryReminder(Scope: "s", Minutes: 300, ResetEpoch: reset.timeIntervalSince1970, Remaining: 5)
        let fresh = WindowLimit(minutes: 300, used: 8, reset: now.addingTimeInterval(3600))
        check("reminder confirmed", fired.isConfirmed(window: fresh, fetched: now))
        let barelyUsed = WindowLimit(minutes: 300, used: 97, reset: now.addingTimeInterval(3600))
        check("reminder needs more remaining", !fired.isConfirmed(window: barelyUsed, fetched: now))
        let notYet = RecoveryReminder(Scope: "s", Minutes: 300, ResetEpoch: now.addingTimeInterval(3600).timeIntervalSince1970, Remaining: 5)
        check("reminder not yet due", !notYet.isConfirmed(window: fresh, fetched: now))
        let stale = WindowLimit(minutes: 300, used: 8, reset: now.addingTimeInterval(-30))
        check("reminder waits for new window", !fired.isConfirmed(window: stale, fetched: now))
        let noReset = WindowLimit(minutes: 300, used: 0, reset: nil)
        check("reminder no reset and zero used", fired.isConfirmed(window: noReset, fetched: now))
        let noResetUsed = WindowLimit(minutes: 300, used: 3, reset: nil)
        check("reminder no reset but used", !fired.isConfirmed(window: noResetUsed, fetched: now))
    }

    // MARK: Ideas

    private static func testIdeas() {
        let fm = FileManager.default
        try? fm.removeItem(at: AppPaths.ideasFile)

        let item = Idea(Text: "标题行\n第二行")
        check("idea heading/detail", item.heading == "标题行" && item.detail == "第二行")
        check("idea single line detail", Idea(Text: "只有一行").detail.hasSuffix("字符"))
        let crlf = Idea(Text: "标题行\r\n第二行\r\n第三行")
        check("idea crlf heading/detail", crlf.heading == "标题行" && crlf.detail == "第二行")
        let crOnly = Idea(Text: "标题\r正文")
        check("idea cr heading/detail", crOnly.heading == "标题" && crOnly.detail == "正文")

        let m = IdeasModel(demo: false)
        check("ideas empty start", m.entries.isEmpty && m.canSave && !m.dirty && !m.canSaveNow)
        m.setDraft("第一条灵感\n第二行内容")
        check("ideas dirty", m.dirty && m.canSaveNow && m.stateText == "未保存")
        check("ideas save", m.saveIdea())
        check("ideas saved", m.current != nil && !m.dirty && m.entries.count == 1 &&
              m.entries[0].heading == "第一条灵感" && m.stateText == "已保存")
        let raw = (try? String(contentsOf: AppPaths.ideasFile, encoding: .utf8)) ?? ""
        check("ideas file json", raw.contains("\"Text\"") && raw.contains("第一条灵感"))

        // Reload from disk
        let reload = IdeasModel(demo: false)
        check("ideas reload", reload.entries.count == 1 && reload.entries[0].heading == "第一条灵感")

        m.setDraft("   \n  ")
        check("ideas blank blocked", !m.canSaveNow && !m.saveIdea())
        m.setDraft(String(repeating: "a", count: IdeasModel.maxTextLength + 1))
        check("ideas over limit", m.over && !m.canSaveNow && !m.saveIdea())
        m.loadIdea(nil)
        check("ideas cleared editor", m.current == nil && m.draft.isEmpty && !m.dirty)

        m.templateText("模板内容\r\n细节")
        check("ideas template applied", m.draft == "模板内容\r\n细节" && m.canSaveNow)
        check("ideas template saved", m.saveIdea() && m.entries.count == 2 && m.entries[0].heading == "模板内容")
        let older = m.entries[1]
        m.select(older)
        check("ideas select", m.current?.id == older.id && m.draft == older.Text && !m.dirty)

        m.setSearch("模板")
        check("ideas search", m.filtered.count == 1 && m.filtered[0].heading == "模板内容" && m.totalText.contains("1"))
        m.setSearch("不存在")
        check("ideas search empty", m.filtered.isEmpty && !m.emptyText.isEmpty)
        m.setSearch("")
        m.updateSize(width: 500, height: 600)
        check("ideas narrow", m.narrow)
        m.updateSize(width: 1060, height: 720)
        check("ideas wide", !m.narrow)

        let before = m.entries.count
        m.removeCurrent()
        check("ideas delete", m.entries.count == before - 1 && m.current == nil && m.entries[0].heading == "模板内容")

        // Limit of 250 entries
        var many: [Idea] = []
        for i in 0..<IdeasModel.maxIdeas { many.append(Idea(Text: "entry \(i)")) }
        if let data = try? JSONEncoder().encode(many) {
            try? data.write(to: AppPaths.ideasFile)
        }
        let m2 = IdeasModel(demo: false)
        m2.setDraft("第 251 条")
        check("ideas max 250", m2.entries.count == 250 && !m2.saveIdea() && m2.entries.count == 250)

        // Corrupt file → read-only mode
        try? "not json".data(using: .utf8)?.write(to: AppPaths.ideasFile)
        let m3 = IdeasModel(demo: false)
        m3.setDraft("新内容")
        check("ideas corrupt read-only", !m3.canSave && !m3.saveIdea() && m3.statusWarning)

        try? fm.removeItem(at: AppPaths.ideasFile)
        let dm = IdeasModel(demo: true)
        dm.setDraft("演示灵感")
        check("ideas demo saves in memory", dm.saveIdea() && dm.entries.count == 1 && !fm.fileExists(atPath: AppPaths.ideasFile.path))
        try? fm.removeItem(at: AppPaths.ideasFile)
    }

    // MARK: History & report

    private static func testHistoryAndReport() {
        let fm = FileManager.default
        let now = Date().timeIntervalSince1970
        let base = (now / 60).rounded(.down) * 60
        let identity = Identity(type: "chatgpt", email: "defe@example.com", plan: "plus")

        func makeData(fetched: TimeInterval, used5h: Double = 42, usedWeek: Double = 11) -> QuotaData {
            let bucket = QuotaBucket(id: "codex")
            bucket.windows.append(WindowLimit(minutes: 300, used: used5h, reset: Date(timeIntervalSince1970: now + 3600)))
            bucket.windows.append(WindowLimit(minutes: 10080, used: usedWeek, reset: Date(timeIntervalSince1970: now + 86400)))
            return QuotaData(account: identity, accountId: "acc-1", primary: bucket, extras: [],
                             fetched: Date(timeIntervalSince1970: fetched), latencyMs: 120)
        }

        let data1 = makeData(fetched: base)
        let key = UsageHistory.scopeKey(data1) ?? ""
        check("scope key sha256", key.count == 64)
        let dataOther = QuotaData(account: identity, accountId: "acc-2", primary: makeData(fetched: base).primary,
                                  extras: [], fetched: Date(), latencyMs: 1)
        check("scope key differs by account", UsageHistory.scopeKey(dataOther) != key)
        let noAccount = QuotaData(account: Identity(), accountId: "", primary: QuotaBucket(id: "codex"),
                                  extras: [], fetched: Date(), latencyMs: 1)
        check("scope key nil without identity", UsageHistory.scopeKey(noAccount) == nil)

        let hist = UsageHistory()
        hist.record(data1)
        check("history recorded", hist.samples.count == 1 && hist.samples[0].Readings?.count == 2)
        let file = AppPaths.historyDir.appendingPathComponent(key + ".json")
        check("history file saved", fm.fileExists(atPath: file.path))

        let hist2 = UsageHistory()
        hist2.record(makeData(fetched: base + 20))
        check("history loads and replaces same minute", hist2.samples.count == 1 && hist2.samples[0].Time == Int64(base + 20))
        hist2.record(makeData(fetched: base + 120))
        check("history appends new minute", hist2.samples.count == 2)

        var withOld = hist2.samples
        withOld.insert(UsageSample(Time: Int64(base - 31 * 86400),
                                   Readings: [UsageReading(Minutes: 300, Used: 10, Reset: nil)]), at: 0)
        hist2.setSamples(withOld)
        hist2.record(makeData(fetched: base + 180, used5h: 48))
        let cutoff = Int64(base + 180) - Int64(30 * 86400)
        check("history prunes beyond 30 days", hist2.samples.count == 3 && hist2.samples.allSatisfy { $0.Time >= cutoff })
        let latest = hist2.samples.last
        check("history latest reading", latest?.Time == Int64(base + 180) &&
              latest?.Readings?.first(where: { $0.Minutes == 300 })?.Used == 48)

        // Awaiting-reset windows are not recorded as readings
        let aw = QuotaBucket(id: "codex")
        aw.windows.append(WindowLimit(minutes: 300, used: 5, reset: Date(timeIntervalSince1970: now - 60)))
        let dataAwaiting = QuotaData(account: identity, accountId: "acc-await", primary: aw, extras: [],
                                     fetched: Date(), latencyMs: 1)
        let histAw = UsageHistory()
        histAw.record(dataAwaiting)
        check("history skips awaiting-reset windows", histAw.samples.isEmpty)

        // HTML report
        let reportURL = AppPaths.support.appendingPathComponent("usage-selftest.html")
        let out = UsageReport.write(data: makeData(fetched: base + 180), samples: hist2.samples,
                                    demo: false, stale: true, destination: reportURL)
        let html = out.flatMap { try? String(contentsOf: $0, encoding: .utf8) } ?? ""
        check("report written", out != nil && fm.fileExists(atPath: reportURL.path) && html.count > 10_000)
        check("report placeholder replaced", !html.contains("__REPORT_DATA__"))

        let marker = "<script id=\"payload\" type=\"application/octet-stream\">"
        if let start = html.range(of: marker)?.upperBound,
           let end = html.range(of: "</script>", range: start..<html.endIndex) {
            let b64 = String(html[start..<end.lowerBound]).trimmingCharacters(in: .whitespacesAndNewlines)
            if let decoded = Data(base64Encoded: b64),
               let obj = try? JSONSerialization.jsonObject(with: decoded) as? [String: Any] {
                let samples = obj["samples"] as? [Any]
                let periods = obj["periods"] as? [Int]
                check("report payload samples", samples?.count == hist2.samples.count)
                check("report payload meta", (obj["retention"] as? Int) == UsageHistory.retentionDays &&
                      (obj["stale"] as? Bool) == true && (obj["demo"] as? Bool) == false &&
                      (obj["source"] as? String) == "Codex")
                check("report payload periods", periods == [300, 10080])
                check("report payload current", (obj["current"] as? [Any])?.count == 2)
            } else {
                check("report payload decode", false)
            }
        } else {
            check("report payload block", false)
        }
        try? fm.removeItem(at: reportURL)
        check("report dir exists", fm.fileExists(atPath: AppPaths.reportDir.path))
    }
}
