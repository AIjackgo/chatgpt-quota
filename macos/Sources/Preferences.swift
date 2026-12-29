import Foundation

struct Preferences: Codable {
    var Compact: Bool = false
    var Locked: Bool = false
    var Muted: Bool = false
    var PetMode: Bool = false
    var PetRoaming: Bool = true
    var PetFreeWalk: Bool = false
    var IdeasHotkey: Bool = true
    var IdeasWidth: Int = 0
    var IdeasHeight: Int = 0
    var IdeasMaximized: Bool = false
    var RecoveryReminders: [RecoveryReminder] = []
    var PreventSleep: Bool = false
    var NightStart: String = "23:00"
    var NightEnd: String = "07:00"
    var Topmost: Bool = true
    var Theme: String = "system"
    var Cli: String = ""
    var X: Int? = nil
    var Y: Int? = nil
    var PetX: Int? = nil
    var PetY: Int? = nil

    enum CodingKeys: String, CodingKey {
        case Compact, Locked, Muted, PetMode, PetRoaming, PetFreeWalk, IdeasHotkey
        case IdeasWidth, IdeasHeight, IdeasMaximized, RecoveryReminders
        case PreventSleep, NightStart, NightEnd, Topmost, Theme, Cli, X, Y, PetX, PetY
    }

    init() {}

    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        Compact = try c.decodeIfPresent(Bool.self, forKey: .Compact) ?? false
        Locked = try c.decodeIfPresent(Bool.self, forKey: .Locked) ?? false
        Muted = try c.decodeIfPresent(Bool.self, forKey: .Muted) ?? false
        PetMode = try c.decodeIfPresent(Bool.self, forKey: .PetMode) ?? false
        PetRoaming = try c.decodeIfPresent(Bool.self, forKey: .PetRoaming) ?? true
        PetFreeWalk = try c.decodeIfPresent(Bool.self, forKey: .PetFreeWalk) ?? false
        IdeasHotkey = try c.decodeIfPresent(Bool.self, forKey: .IdeasHotkey) ?? true
        IdeasWidth = try c.decodeIfPresent(Int.self, forKey: .IdeasWidth) ?? 0
        IdeasHeight = try c.decodeIfPresent(Int.self, forKey: .IdeasHeight) ?? 0
        IdeasMaximized = try c.decodeIfPresent(Bool.self, forKey: .IdeasMaximized) ?? false
        RecoveryReminders = try c.decodeIfPresent([RecoveryReminder].self, forKey: .RecoveryReminders) ?? []
        PreventSleep = try c.decodeIfPresent(Bool.self, forKey: .PreventSleep) ?? false
        NightStart = try c.decodeIfPresent(String.self, forKey: .NightStart) ?? "23:00"
        NightEnd = try c.decodeIfPresent(String.self, forKey: .NightEnd) ?? "07:00"
        Topmost = try c.decodeIfPresent(Bool.self, forKey: .Topmost) ?? true
        Theme = try c.decodeIfPresent(String.self, forKey: .Theme) ?? "system"
        Cli = try c.decodeIfPresent(String.self, forKey: .Cli) ?? ""
        X = try c.decodeIfPresent(Int.self, forKey: .X)
        Y = try c.decodeIfPresent(Int.self, forKey: .Y)
        PetX = try c.decodeIfPresent(Int.self, forKey: .PetX)
        PetY = try c.decodeIfPresent(Int.self, forKey: .PetY)
    }
}

enum AppPaths {
    static let support: URL = {
        if let custom = ProcessInfo.processInfo.environment["CHATGPTQUOTA_DATA_DIR"], !custom.isEmpty {
            let dir = URL(fileURLWithPath: custom, isDirectory: true)
            try? FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
            return dir
        }
        let base = FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask).first
            ?? URL(fileURLWithPath: NSHomeDirectory()).appendingPathComponent("Library/Application Support")
        let dir = base.appendingPathComponent("ChatGPTQuota", isDirectory: true)
        try? FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        return dir
    }()

    static var settingsFile: URL { support.appendingPathComponent("settings.json") }
    static var ideasFile: URL { support.appendingPathComponent("ideas.json") }
    static var historyDir: URL {
        let dir = support.appendingPathComponent("history", isDirectory: true)
        try? FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        return dir
    }
    static var reportDir: URL {
        let dir = support.appendingPathComponent("report", isDirectory: true)
        try? FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        return dir
    }
}

enum PreferencesStore {
    static func read() -> Preferences {
        guard let data = try? Data(contentsOf: AppPaths.settingsFile) else { return Preferences() }
        if let p = try? JSONDecoder().decode(Preferences.self, from: data) { return p }
        return Preferences()
    }

    @discardableResult
    static func save(_ prefs: Preferences) -> Bool {
        do {
            try FileManager.default.createDirectory(at: AppPaths.support, withIntermediateDirectories: true)
            let data = try JSONEncoder().encode(prefs)
            try data.write(to: AppPaths.settingsFile, options: .atomic)
            return true
        } catch {
            return false
        }
    }
}
