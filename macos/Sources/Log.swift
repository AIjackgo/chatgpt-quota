import Foundation

enum AppLog {
    private static let queue = DispatchQueue(label: "chatgptquota.log")

    private static func line(_ message: String) -> Data? {
        let formatter = ISO8601DateFormatter()
        formatter.formatOptions = [.withInternetDateTime]
        return "[\(formatter.string(from: Date()))] \(message)\n".data(using: .utf8)
    }

    static func writeSync(_ message: String) {
        let file = AppPaths.support.appendingPathComponent("app.log")
        guard let data = line(message) else { return }
        let fm = FileManager.default
        if let attrs = try? fm.attributesOfItem(atPath: file.path),
           let size = attrs[.size] as? NSNumber, size.intValue > 200_000 {
            try? data.write(to: file, options: .atomic)
            return
        }
        if let handle = try? FileHandle(forWritingTo: file) {
            defer { try? handle.close() }
            _ = try? handle.seekToEnd()
            try? handle.write(contentsOf: data)
        } else {
            try? fm.createDirectory(at: AppPaths.support, withIntermediateDirectories: true)
            try? data.write(to: file, options: .atomic)
        }
    }

    static func write(_ message: String) {
        queue.async { writeSync(message) }
    }
}
