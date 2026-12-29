import Foundation

enum UsageReport {
    static func write(data: QuotaData, samples: [UsageSample], demo: Bool, stale: Bool,
                      destination: URL? = nil) -> URL? {
        var periodSet = Set(data.primary.windows.map { $0.minutes })
        for s in samples {
            for r in (s.Readings ?? []) { periodSet.insert(r.Minutes) }
        }
        let periods = periodSet.filter { $0 > 0 }.sorted()

        let current: [[Any]] = data.primary.windows.map { w in
            let usedValue: Any = w.awaitingReset ? NSNull() : (w.used.map { $0 as Any } ?? NSNull())
            let resetValue: Any = w.reset.map { Int64($0.timeIntervalSince1970) as Any } ?? NSNull()
            return [w.minutes, usedValue, resetValue]
        }
        let sampleList: [[String: Any]] = samples.map { s in
            let readings: [[Any]] = (s.Readings ?? []).map { r in
                let resetValue: Any = r.Reset.map { $0 as Any } ?? NSNull()
                return [r.Minutes, r.Used, resetValue]
            }
            return ["t": s.Time, "r": readings]
        }
        let model: [String: Any] = [
            "demo": demo,
            "stale": stale,
            "generated": Int64(Date().timeIntervalSince1970),
            "fetched": Int64(data.fetched.timeIntervalSince1970),
            "source": data.primary.display,
            "retention": UsageHistory.retentionDays,
            "periods": periods,
            "current": current,
            "samples": sampleList
        ]
        guard JSONSerialization.isValidJSONObject(model),
              let jsonData = try? JSONSerialization.data(withJSONObject: model, options: []),
              let template = loadTemplate() else { return nil }
        let payload = jsonData.base64EncodedString()
        let html = template.replacingOccurrences(of: "__REPORT_DATA__", with: payload)
        var dest = destination
        if dest == nil {
            let dir = AppPaths.reportDir
            try? FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
            dest = dir.appendingPathComponent(demo ? "usage-demo.html" : "usage.html")
        }
        guard let target = dest else { return nil }
        do {
            try Data(html.utf8).write(to: target, options: .atomic)
            return target
        } catch {
            return nil
        }
    }

    private static func loadTemplate() -> String? {
        if let url = Bundle.main.url(forResource: "Report", withExtension: "html"),
           let text = try? String(contentsOf: url, encoding: .utf8) {
            return text
        }
        // Fallback when running the raw binary outside a bundle.
        let exe = URL(fileURLWithPath: CommandLine.arguments[0]).resolvingSymlinksInPath()
        let candidate = exe.deletingLastPathComponent()
            .appendingPathComponent("Resources/Report.html")
        if let text = try? String(contentsOf: candidate, encoding: .utf8) { return text }
        return nil
    }
}
