import Foundation
import CryptoKit

final class UsageHistory {
    static let retentionDays = 30
    private static let retentionSeconds: Int64 = 30 * 24 * 3600
    private static let maxSamples = 45000
    private static let maxFileBytes = 16_000_000

    private(set) var samples: [UsageSample] = []
    private var file: URL?

    static func scopeKey(_ data: QuotaData) -> String? {
        if data.accountId.isEmpty && data.account.email.isEmpty { return nil }
        let identity = [data.accountId, data.account.email.lowercased(), data.account.workspace,
                        data.account.workspaceName, data.account.plan, data.primary.id].joined(separator: "\n")
        let digest = SHA256.hash(data: Data(identity.utf8))
        return digest.map { String(format: "%02X", $0) }.joined()
    }

    private static func sampleFile(_ data: QuotaData) -> URL? {
        guard let digest = scopeKey(data) else { return nil }
        return AppPaths.historyDir.appendingPathComponent(digest + ".json")
    }

    func clearView() {
        file = nil
        samples = []
    }

    func setSamples(_ list: [UsageSample]) {
        samples = list
    }

    func record(_ data: QuotaData) {
        let target = UsageHistory.sampleFile(data)
        let now = Int64(data.fetched.timeIntervalSince1970)
        if file != target {
            clearView()
            file = target
            if let f = file {
                if let attrs = try? FileManager.default.attributesOfItem(atPath: f.path),
                   let size = attrs[.size] as? NSNumber, size.intValue < UsageHistory.maxFileBytes,
                   let raw = try? Data(contentsOf: f),
                   let loaded = try? JSONDecoder().decode([UsageSample].self, from: raw) {
                    samples = loaded
                }
            }
        }
        samples = samples.filter { s in
            guard s.Time >= now - UsageHistory.retentionSeconds, s.Time <= now,
                  let readings = s.Readings, !readings.isEmpty else { return false }
            return readings.allSatisfy { $0.Used >= 0 && $0.Used <= 100 }
        }.sorted { $0.Time < $1.Time }

        var seen = Set<Int>()
        var readings: [UsageReading] = []
        for w in data.primary.windows where w.minutes > 0 {
            guard let used = w.used, !w.awaitingReset else { continue }
            if seen.insert(w.minutes).inserted {
                readings.append(UsageReading(Minutes: w.minutes, Used: used,
                                             Reset: w.reset.map { Int64($0.timeIntervalSince1970) }))
            }
        }
        if readings.isEmpty { return }
        let sample = UsageSample(Time: now, Readings: readings)
        if let last = samples.last, last.Time / 60 == now / 60,
           (last.Readings ?? []).map({ $0.Reset }) == readings.map({ $0.Reset }) {
            samples[samples.count - 1] = sample
        } else {
            samples.append(sample)
        }
        if samples.count > UsageHistory.maxSamples {
            samples.removeFirst(samples.count - UsageHistory.maxSamples)
        }
        save()
    }

    private func save() {
        guard let f = file else { return }
        let dir = f.deletingLastPathComponent()
        let fm = FileManager.default
        try? fm.createDirectory(at: dir, withIntermediateDirectories: true)
        // Prune inactive profiles instead of retaining their snapshots forever.
        if let items = try? fm.contentsOfDirectory(at: dir, includingPropertiesForKeys: [.contentModificationDateKey]) {
            let cutoff = Date().addingTimeInterval(-Double(UsageHistory.retentionDays) * 86400)
            for item in items where item.pathExtension == "json" {
                let name = item.deletingPathExtension().lastPathComponent
                if name.count == 64, name.allSatisfy({ $0.isHexDigit }) {
                    let mtime = (try? item.resourceValues(forKeys: [.contentModificationDateKey]).contentModificationDate) ?? Date()
                    if mtime < cutoff { try? fm.removeItem(at: item) }
                }
            }
        }
        guard let data = try? JSONEncoder().encode(samples) else { return }
        try? data.write(to: f, options: .atomic)
    }
}
