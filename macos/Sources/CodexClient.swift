import Foundation
import CoreFoundation

// MARK: - Discovery

enum CodexInstallations {
    static func find(preferred: String, previous: CodexSource?) -> [CodexSource] {
        let fm = FileManager.default
        let trimmed = preferred.trimmingCharacters(in: .whitespacesAndNewlines)
        if !trimmed.isEmpty {
            return fm.isExecutableFile(atPath: trimmed)
                ? [CodexSource(path: trimmed, label: "手动选择的 Codex")] : []
        }

        var sources: [CodexSource] = []
        if let p = previous, fm.isExecutableFile(atPath: p.path) { sources.append(p) }

        let home = fm.homeDirectoryForCurrentUser.path
        let env = ProcessInfo.processInfo.environment

        func addDirectory(_ dir: String?, _ label: String) {
            guard let dir = dir, !dir.isEmpty else { return }
            let p = (dir as NSString).appendingPathComponent("codex")
            if fm.isExecutableFile(atPath: p) { sources.append(CodexSource(path: p, label: label)) }
        }
        func addExact(_ path: String?, _ label: String) {
            guard let path = path else { return }
            if fm.isExecutableFile(atPath: path) { sources.append(CodexSource(path: path, label: label)) }
        }

        if let res = Bundle.main.resourceURL?.path { addDirectory(res, "便携目录") }
        if let dir = env["CODEX_INSTALL_DIR"] {
            addDirectory(dir, "独立 CLI 自定义目录")
            addDirectory((dir as NSString).appendingPathComponent("bin"), "独立 CLI 自定义目录")
        }

        // ChatGPT / Codex desktop app bundled CLI (macOS)
        let desktopCli = "Contents/Resources/codex-cli/bin/codex"
        for app in ["/Applications/ChatGPT.app", "\(home)/Applications/ChatGPT.app"] {
            addExact("\(app)/\(desktopCli)", "ChatGPT 桌面版运行时")
        }
        for app in ["/Applications/Codex.app", "\(home)/Applications/Codex.app"] {
            addExact("\(app)/\(desktopCli)", "Codex 桌面版运行时")
            addExact("\(app)/Contents/Resources/bin/codex", "Codex 桌面版运行时")
        }

        addDirectory("/opt/homebrew/bin", "Homebrew")
        addDirectory("/usr/local/bin", "独立 CLI")
        addDirectory("\(home)/.local/bin", "独立 CLI")
        addDirectory("\(home)/.npm-global/bin", "npm 安装的 Codex")
        addDirectory("\(home)/.volta/bin", "独立 CLI")
        addDirectory("\(home)/.bun/bin", "独立 CLI")
        addDirectory("\(home)/bin", "独立 CLI")

        // nvm-installed node versions
        let nvmDir = "\(home)/.nvm/versions/node"
        if let versions = try? fm.contentsOfDirectory(atPath: nvmDir) {
            for v in versions.sorted().reversed() {
                addDirectory("\(nvmDir)/\(v)/bin", "npm 安装的 Codex")
            }
        }

        // npm package layouts for @openai/codex
        var npmRoots = ["/opt/homebrew/lib/node_modules", "/usr/local/lib/node_modules",
                        "\(home)/.npm-global/lib/node_modules"]
        if let versions = try? fm.contentsOfDirectory(atPath: nvmDir) {
            for v in versions { npmRoots.append("\(nvmDir)/\(v)/lib/node_modules") }
        }
        for root in npmRoots where fm.fileExists(atPath: root) {
            let scope = root + "/@openai"
            for (arch, plat) in [("arm64", "aarch64"), ("x64", "x86_64")] {
                let tail = "vendor/\(plat)-apple-darwin/codex/codex"
                addExact("\(scope)/codex/node_modules/@openai/codex-darwin-\(arch)/\(tail)", "npm 安装的 Codex")
                addExact("\(scope)/codex-darwin-\(arch)/\(tail)", "npm 安装的 Codex")
                addExact("\(scope)/codex/\(tail)", "npm 安装的 Codex")
            }
        }

        if let path = env["PATH"] {
            for entry in path.split(separator: ":") {
                addDirectory(String(entry), "PATH 中的 Codex")
            }
        }

        var seen = Set<String>()
        var out: [CodexSource] = []
        for s in sources where !seen.contains(s.path) {
            seen.insert(s.path)
            out.append(s)
        }
        return out
    }
}

// MARK: - JSON-RPC over stdio (codex app-server)

final class CodexRpc {
    private let process = Process()
    private let stdinPipe = Pipe()
    private let stdoutPipe = Pipe()
    private let stderrPipe = Pipe()
    private var nextId = 0
    private let lock = NSLock()
    private var responses: [Int: [String: Any]] = [:]
    private var waiters: [Int: DispatchSemaphore] = [:]
    private var buffer = Data()
    private var dead = false
    private var _accountChanged = false

    var accountChanged: Bool {
        lock.lock()
        defer { lock.unlock() }
        return _accountChanged
    }

    func beginIdentityCheck() {
        lock.lock()
        _accountChanged = false
        lock.unlock()
    }

    init(path: String) throws {
        process.executableURL = URL(fileURLWithPath: path)
        process.arguments = ["app-server"]
        process.currentDirectoryURL = FileManager.default.homeDirectoryForCurrentUser
        var env = ProcessInfo.processInfo.environment
        if (env["CODEX_HOME"] ?? "").trimmingCharacters(in: .whitespaces).isEmpty {
            env["CODEX_HOME"] = FileManager.default.homeDirectoryForCurrentUser
                .appendingPathComponent(".codex").path
        }
        process.environment = env
        process.standardInput = stdinPipe
        process.standardOutput = stdoutPipe
        process.standardError = stderrPipe

        stdoutPipe.fileHandleForReading.readabilityHandler = { [weak self] handle in
            let data = handle.availableData
            if data.isEmpty {
                self?.markDead()
                return
            }
            self?.ingest(data)
        }
        stderrPipe.fileHandleForReading.readabilityHandler = { handle in
            _ = handle.availableData
        }
        process.terminationHandler = { [weak self] _ in
            self?.markDead()
        }
        do {
            try process.run()
        } catch {
            stdoutPipe.fileHandleForReading.readabilityHandler = nil
            stderrPipe.fileHandleForReading.readabilityHandler = nil
            throw WidgetError("无法启动 Codex（\(error.localizedDescription)）", .start)
        }
    }

    private func ingest(_ data: Data) {
        var lines: [Data] = []
        lock.lock()
        buffer.append(data)
        while let idx = buffer.firstIndex(of: 0x0A) {
            var line = buffer.subdata(in: buffer.startIndex..<idx)
            if line.last == 0x0D { line.removeLast() }
            lines.append(line)
            buffer.removeSubrange(buffer.startIndex...idx)
        }
        lock.unlock()

        for line in lines where !line.isEmpty {
            guard let obj = (try? JSONSerialization.jsonObject(with: line)) as? [String: Any] else { continue }
            if let idNum = obj["id"] as? NSNumber, !isBoolNumber(idNum) {
                let id = idNum.intValue
                lock.lock()
                responses[id] = obj
                let sem = waiters[id]
                lock.unlock()
                sem?.signal()
            } else if let method = obj["method"] as? String {
                if method == "account/updated" {
                    let params = obj["params"] as? [String: Any]
                    let reason = params?["reason"] as? String ?? ""
                    if reason != "workspaceRoutingReady" {
                        lock.lock()
                        _accountChanged = true
                        lock.unlock()
                    }
                }
            }
        }
    }

    private func markDead() {
        lock.lock()
        if !dead { dead = true }
        let all = Array(waiters.values)
        lock.unlock()
        for sem in all { sem.signal() }
    }

    func send(_ object: [String: Any]) throws {
        guard JSONSerialization.isValidJSONObject(object),
              var line = try? JSONSerialization.data(withJSONObject: object, options: []) else {
            throw WidgetError("Codex 返回了无法识别的数据", .proto)
        }
        line.append(0x0A)
        do {
            try stdinPipe.fileHandleForWriting.write(contentsOf: line)
        } catch {
            throw WidgetError("Codex 连接中断", .proto)
        }
    }

    func call(_ method: String, _ params: [String: Any]?, timeoutMs: Int) throws -> [String: Any] {
        lock.lock()
        nextId += 1
        let id = nextId
        let sem = DispatchSemaphore(value: 0)
        waiters[id] = sem
        lock.unlock()

        var request: [String: Any] = ["id": id, "method": method]
        if let p = params { request["params"] = p }
        try send(request)

        let isInitialize = method == "initialize"
        let isLimits = method == "account/rateLimits/read"
        let transportMessage = isInitialize ? "Codex 初始化超时"
            : (isLimits ? "额度读取超时，请检查网络" : "Codex 账号读取超时")
        let transportKind: ConnectionFailure = isInitialize ? .proto : .service
        let eofMessage = isInitialize ? "Codex 在初始化前退出" : "Codex 连接中断"

        let waitResult = sem.wait(timeout: .now() + .milliseconds(timeoutMs))
        lock.lock()
        waiters[id] = nil
        let reply = responses.removeValue(forKey: id)
        let wasDead = dead
        lock.unlock()

        if waitResult == .timedOut {
            _ = wasDead
            throw WidgetError(transportMessage, transportKind)
        }
        guard let replyObj = reply else {
            if wasDead {
                throw WidgetError(eofMessage, .proto)
            }
            throw WidgetError(eofMessage, .proto)
        }
        if let errorObj = replyObj["error"] as? [String: Any] {
            let code = number(errorObj["code"])
            if code == -32601 || (isInitialize && code == -32600) {
                throw WidgetError("此 Codex 版本不支持额度接口，请更新", .unsupported)
            }
            let suffix: String
            if let c = code { suffix = "（\(Int(c))）" } else { suffix = "" }
            let base = isInitialize ? "Codex 初始化失败"
                : (isLimits ? "额度接口返回错误，请检查网络或登录" : "Codex 账号读取失败")
            throw WidgetError(base + suffix, isInitialize ? .proto : .service)
        }
        guard let result = replyObj["result"] as? [String: Any] else {
            throw WidgetError("Codex 返回了无法识别的数据", .proto)
        }
        return result
    }

    func dispose() {
        stdoutPipe.fileHandleForReading.readabilityHandler = nil
        stderrPipe.fileHandleForReading.readabilityHandler = nil
        if process.isRunning {
            process.terminate()
            // Give it a moment, then make sure it is gone.
            DispatchQueue.global().asyncAfter(deadline: .now() + 0.5) { [process] in
                if process.isRunning { kill(process.processIdentifier, SIGKILL) }
            }
        }
        try? stdinPipe.fileHandleForWriting.close()
    }
}

func isBoolNumber(_ n: NSNumber) -> Bool {
    CFGetTypeID(n) == CFBooleanGetTypeID()
}

func number(_ value: Any?) -> Double? {
    guard let value = value, !(value is NSNull) else { return nil }
    if let n = value as? NSNumber {
        if isBoolNumber(n) { return nil }
        let d = n.doubleValue
        if d.isNaN || d.isInfinite { return nil }
        return d
    }
    if let s = value as? String, let d = Double(s), !d.isNaN, !d.isInfinite { return d }
    return nil
}

func stringValue(_ map: [String: Any]?, _ key: String, _ fallback: String) -> String {
    if let v = map?[key] as? String { return v }
    return fallback
}

// MARK: - Codex quota reading

enum Codex {
    static let setupLink = "https://developers.openai.com/codex/cli/"
    static let usageSettingsLink = "https://chatgpt.com/codex/settings/usage"
    static let usageLink = "https://help.openai.com/en/articles/20001625-understanding-chatgpt-and-codex-shared-usage-limits"

    static func read(preferred: String, previous: CodexSource?,
                     onIdentity: (Identity?) throws -> Void,
                     isCancelled: () -> Bool) throws -> QuotaData {
        var checks: [String] = []
        var best: CodexConnectionError?
        var requiredIdentity: Identity?
        var bestPriority = 0

        for source in CodexInstallations.find(preferred: preferred, previous: previous) {
            if isCancelled() { throw WidgetError("已取消", .service) }
            var authenticated: Identity?
            do {
                let data = try readSource(path: source.path, onIdentity: { identity in
                    if let id = identity, let required = requiredIdentity, !id.matches(required) {
                        throw WidgetError("此安装登录了其他账号或工作区", .otherLogin)
                    }
                    authenticated = identity
                    try onIdentity(identity)
                }, isCancelled: isCancelled)
                var result = data
                result.source = source
                return result
            } catch let transition as AccountTransitionError {
                _ = transition
                throw transition
            } catch let error as WidgetError {
                checks.append(source.label + " · " + error.message)
                if error.kind == .unsupported, let auth = authenticated {
                    requiredIdentity = auth
                    best = CodexConnectionError(reason: error, source: source, checks: checks)
                    bestPriority = 2
                    continue
                }
                if authenticated != nil || error.kind == .service {
                    throw CodexConnectionError(reason: error, source: source, checks: checks)
                }
                let priority = failurePriority(error.kind)
                if best == nil || (requiredIdentity == nil && priority > bestPriority) {
                    best = CodexConnectionError(reason: error, source: source, checks: checks)
                    bestPriority = priority
                }
            }
        }

        if let b = best {
            if b.kind == .signedOut || b.kind == .otherLogin { try? onIdentity(nil) }
            throw CodexConnectionError(reason: b.reason, source: b.source, checks: checks)
        }
        let message = preferred.trimmingCharacters(in: .whitespaces).isEmpty
            ? "未找到可启动的 Codex，请安装官方 CLI"
            : "手动选择的 Codex 已移动或删除"
        throw CodexConnectionError(reason: WidgetError(message, .missing), source: nil, checks: checks)
    }

    private static func failurePriority(_ kind: ConnectionFailure) -> Int {
        if kind == .signedOut || kind == .otherLogin { return 3 }
        if kind == .unsupported { return 2 }
        return 1
    }

    private static func readSource(path: String, onIdentity: (Identity?) throws -> Void,
                                   isCancelled: () -> Bool) throws -> QuotaData {
        let rpc = try CodexRpc(path: path)
        defer { rpc.dispose() }
        _ = try rpc.call("initialize", [
            "clientInfo": ["name": "chatgpt_quota_widget", "title": "ChatGPT Quota Widget", "version": "1.8.0"]
        ], timeoutMs: 8000)
        try rpc.send(["method": "initialized"])
        var identity = try readIdentity(rpc)
        for _ in 0..<2 {
            if isCancelled() { throw WidgetError("已取消", .service) }
            rpc.beginIdentityCheck()
            if !identity.isChatGpt {
                if identity.type == "none" {
                    throw WidgetError("Codex 尚未登录 ChatGPT", .signedOut)
                }
                throw WidgetError("Codex 当前使用的登录方式无法读取会员额度", .otherLogin)
            }
            try onIdentity(identity)
            let started = Date()
            let result = try rpc.call("account/rateLimits/read", nil, timeoutMs: 20000)
            let latency = Int64(Date().timeIntervalSince(started) * 1000)
            let final = try readIdentity(rpc)
            if !rpc.accountChanged && identity.matches(final) {
                var data = try parseLimits(result, identity: final)
                data.latencyMs = latency
                return data
            }
            try onIdentity(nil)
            identity = final
        }
        throw AccountTransitionError()
    }

    private static func readIdentity(_ rpc: CodexRpc) throws -> Identity {
        let response = try rpc.call("account/read", ["refreshToken": false], timeoutMs: 20000)
        let account = response["account"] as? [String: Any]
        let workspace = (account?["workspaceId"] as? String) ?? (account?["accountId"] as? String) ?? ""
        return Identity(
            type: stringValue(account, "type", "none"),
            email: stringValue(account, "email", ""),
            plan: stringValue(account, "planType", ""),
            workspace: workspace,
            workspaceName: stringValue(account, "workspaceName", "")
        )
    }

    static func parseLimits(_ result: [String: Any], identity: Identity) throws -> QuotaData {
        var buckets: [String: QuotaBucket] = [:]
        var order: [String] = []

        func put(_ id: String, _ bucket: QuotaBucket?) {
            guard let bucket = bucket else { return }
            if buckets[id] == nil { order.append(id) }
            buckets[id] = bucket
        }

        if let byId = result["rateLimitsByLimitId"] as? [String: Any] {
            for (key, value) in byId {
                if let row = value as? [String: Any] {
                    put(key, parseBucket(row, id: key))
                }
            }
        }
        let legacyRow = result["rateLimits"] as? [String: Any]
        let legacyId = stringValue(legacyRow, "limitId", "codex")
        let legacy = parseBucket(legacyRow, id: legacyId)
        if let legacy = legacy, buckets[legacyId] == nil {
            put(legacyId, legacy)
        }

        func lookup(_ id: String) -> QuotaBucket? {
            if let b = buckets[id] { return b }
            if let k = buckets.keys.first(where: { $0.caseInsensitiveCompare(id) == .orderedSame }) {
                return buckets[k]
            }
            return nil
        }

        var primary = lookup("codex")
        if primary == nil, let legacy = legacy { primary = lookup(legacy.id) ?? legacy }
        if primary == nil {
            let sorted = buckets.keys.sorted()
            if let first = sorted.first { primary = buckets[first] }
        }
        guard let chosen = primary else { throw WidgetError("当前没有可显示的额度周期", .service) }

        var extras: [QuotaBucket] = []
        for id in order {
            if let b = buckets[id], b !== chosen { extras.append(b) }
        }
        // Include buckets that might have been overwritten but are not the chosen one.
        for (_, b) in buckets where b !== chosen && !extras.contains(where: { $0 === b }) {
            extras.append(b)
        }

        return QuotaData(
            account: identity,
            accountId: stringValue(result, "accountId", ""),
            primary: chosen,
            extras: extras,
            fetched: Date(),
            latencyMs: 0
        )
    }

    private static func parseBucket(_ row: [String: Any]?, id: String) -> QuotaBucket? {
        guard let row = row else { return nil }
        let bucket = QuotaBucket(id: id, name: stringValue(row, "limitName", ""))
        for key in ["primary", "secondary"] {
            guard let item = row[key] as? [String: Any] else { continue }
            let duration = number(item["windowDurationMins"])
            let used = number(item["usedPercent"])
            let stamp = number(item["resetsAt"])
            var minutes = 0
            if let d = duration, d > 0, d <= Double(Int32.max) { minutes = Int(d) }
            var clampedUsed: Double?
            if let u = used { clampedUsed = max(0, min(100, u)) }
            var reset: Date?
            if let s = stamp, s > 0, s <= 253402300799 { reset = Date(timeIntervalSince1970: s) }
            bucket.windows.append(WindowLimit(minutes: minutes, used: clampedUsed, reset: reset))
        }
        if bucket.windows.isEmpty { return nil }
        return bucket
    }
}
