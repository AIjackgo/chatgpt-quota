import Foundation

// MARK: - Errors & failure kinds

enum ConnectionFailure {
    case service, missing, start, proto, unsupported, signedOut, otherLogin
}

struct WidgetError: Error {
    let message: String
    let kind: ConnectionFailure
    init(_ message: String, _ kind: ConnectionFailure = .service) {
        self.message = message
        self.kind = kind
    }
}

struct AccountTransitionError: Error {}

struct CodexConnectionError: Error {
    let reason: WidgetError
    let source: CodexSource?
    let checks: [String]
    var message: String { reason.message }
    var kind: ConnectionFailure { reason.kind }
}

final class CodexSource: Equatable {
    let path: String
    let label: String
    init(path: String, label: String) {
        self.path = path
        self.label = label
    }
    static func == (lhs: CodexSource, rhs: CodexSource) -> Bool {
        lhs.path == rhs.path && lhs.label == rhs.label
    }
}

// MARK: - Identity

struct Identity: Equatable {
    var type: String = "none"
    var email: String = ""
    var plan: String = ""
    var workspace: String = ""
    var workspaceName: String = ""

    var isChatGpt: Bool { type == "chatgpt" || type == "chatgptAuthTokens" }

    func matches(_ other: Identity?) -> Bool {
        guard let o = other else { return false }
        return type == o.type && email == o.email && plan == o.plan &&
            workspace == o.workspace && workspaceName == o.workspaceName
    }

    var display: String {
        guard let at = email.firstIndex(of: "@"), at != email.startIndex else { return "ChatGPT 账号" }
        let domain = String(email[email.index(after: at)...])
        let first = domain.isEmpty ? "" : String(domain.prefix(1))
        let tld = domain.lastIndex(of: ".").map { String(domain[$0...]) } ?? ""
        return String(email.prefix(1)) + "***@" + first + "***" + tld
    }
}

// MARK: - Quota model

final class WindowLimit {
    var minutes: Int
    var used: Double?
    var reset: Date?

    init(minutes: Int, used: Double? = nil, reset: Date? = nil) {
        self.minutes = minutes
        self.used = used
        self.reset = reset
    }

    var remaining: Double? { used.map { 100 - $0 } }

    var awaitingReset: Bool {
        guard let r = reset else { return false }
        return r <= Date()
    }

    var shortLabel: String {
        if minutes == 10080 { return "周" }
        if minutes == 0 { return "额度" }
        if minutes % 1440 == 0 { return "\(minutes / 1440)d" }
        if minutes % 60 == 0 { return "\(minutes / 60)h" }
        return "\(minutes)m"
    }

    var label: String {
        if minutes == 10080 { return "周额度" }
        if minutes == 0 { return "额度" }
        if minutes % 1440 == 0 { return "\(minutes / 1440) 天" }
        if minutes % 60 == 0 { return "\(minutes / 60) 小时" }
        return "\(minutes) 分钟"
    }

    static func percent(_ value: Double?) -> String {
        guard let n = value else { return "—" }
        if n > 0 && n < 1 { return "<1%" }
        if n > 99 && n < 100 { return ">99%" }
        var s = String(format: "%.1f", locale: Locale(identifier: "en_US_POSIX"), n)
        if s.hasSuffix(".0") { s.removeLast(2) }
        return s + "%"
    }

    var resetLabel: String {
        if awaitingReset { return "等待确认重置" }
        guard let d = reset else { return "重置时间未知" }
        let cal = Calendar.current
        let f = DateFormatter()
        f.locale = Locale(identifier: "en_US_POSIX")
        if cal.isDateInToday(d) {
            f.dateFormat = "HH:mm"
            return "今天 \(f.string(from: d)) 重置"
        }
        f.dateFormat = "MM-dd HH:mm"
        return "\(f.string(from: d)) 重置"
    }

    var compactReset: String {
        if awaitingReset { return "重置待确认" }
        guard let d = reset else { return "重置未知" }
        let cal = Calendar.current
        let f = DateFormatter()
        f.locale = Locale(identifier: "en_US_POSIX")
        f.dateFormat = cal.isDateInToday(d) ? "HH:mm" : "MM-dd HH:mm"
        return "重置 \(f.string(from: d))"
    }
}

final class QuotaBucket {
    var id: String
    var name: String
    var windows: [WindowLimit] = []

    init(id: String, name: String = "") {
        self.id = id
        self.name = name
    }

    var display: String {
        if id == "codex" { return "Codex" }
        return name.isEmpty ? id : name
    }
}

final class QuotaData {
    var account: Identity
    var accountId: String
    var primary: QuotaBucket
    var extras: [QuotaBucket]
    var fetched: Date
    var latencyMs: Int64
    var source: CodexSource?

    init(account: Identity, accountId: String, primary: QuotaBucket, extras: [QuotaBucket],
         fetched: Date, latencyMs: Int64, source: CodexSource? = nil) {
        self.account = account
        self.accountId = accountId
        self.primary = primary
        self.extras = extras
        self.fetched = fetched
        self.latencyMs = latencyMs
        self.source = source
    }
}

// MARK: - Usage history models

struct UsageReading: Codable {
    var Minutes: Int
    var Used: Double
    var Reset: Int64?
}

struct UsageSample: Codable {
    var Time: Int64
    var Readings: [UsageReading]?
}

// MARK: - Recovery reminder

struct RecoveryReminder: Codable {
    var Scope: String
    var Minutes: Int
    var ResetEpoch: Double
    var Remaining: Double

    init(Scope: String, Minutes: Int, ResetEpoch: Double, Remaining: Double) {
        self.Scope = Scope
        self.Minutes = Minutes
        self.ResetEpoch = ResetEpoch
        self.Remaining = Remaining
    }

    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        Scope = try c.decodeIfPresent(String.self, forKey: .Scope) ?? ""
        Minutes = try c.decodeIfPresent(Int.self, forKey: .Minutes) ?? 0
        ResetEpoch = try c.decodeIfPresent(Double.self, forKey: .ResetEpoch) ?? 0
        Remaining = try c.decodeIfPresent(Double.self, forKey: .Remaining) ?? 0
    }

    func isConfirmed(window: WindowLimit, fetched: Date) -> Bool {
        let remaining = window.remaining ?? -Double.infinity
        guard fetched.timeIntervalSince1970 >= ResetEpoch, remaining > Remaining else { return false }
        if let reset = window.reset { return reset > fetched }
        return window.used == 0
    }
}

// MARK: - Helpers

func formatNumber(_ n: Int) -> String {
    let f = NumberFormatter()
    f.numberStyle = .decimal
    f.groupingSeparator = ","
    return f.string(from: NSNumber(value: n)) ?? "\(n)"
}

func planLabel(_ plan: String) -> String {
    if plan.trimmingCharacters(in: .whitespaces).isEmpty { return "套餐未知" }
    let cleaned = plan.replacingOccurrences(of: "_", with: " ").replacingOccurrences(of: "-", with: " ")
    return cleaned.split(separator: " ").map { word -> String in
        let s = String(word)
        return s.prefix(1).uppercased() + s.dropFirst()
    }.joined(separator: " ")
}
