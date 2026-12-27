import Foundation

enum QueueItemState: String, Codable, CaseIterable {
    case waiting = "Waiting"
    case probing = "Probing"
    case encodingHw = "EncodingHw"
    case encodingSw = "EncodingSw"
    case paused = "Paused"
    case completed = "Completed"
    case skipped = "Skipped"
    case failed = "Failed"
    case canceled = "Canceled"

    var displayLabel: String {
        switch self {
        case .waiting: return "等待中"
        case .probing: return "探测中"
        case .encodingHw: return "VideoToolbox 硬编"
        case .encodingSw: return "软解硬编"
        case .paused: return "已暂停"
        case .completed: return "已完成"
        case .skipped: return "已跳过"
        case .failed: return "失败"
        case .canceled: return "已取消"
        }
    }

    var sortBucket: Int {
        switch self {
        case .failed: return 0
        case .encodingHw, .encodingSw, .probing, .paused: return 1
        default: return 2
        }
    }
}

struct MacAppConfig: Codable {
    var tool: String = "HandBrakeCLI"          // HandBrakeCLI | ffmpeg
    var videoEncoder: String = "vt_h265_10bit" // vt_h265_10bit | vt_h265 | vt_h264
    var quality: Int = 60                      // 35..85 (higher = sharper on VideoToolbox)
    var preset: String = "quality"             // quality | speed
    var limitResolution: Bool = true
    var maxWidth: Int = 1280
    var maxHeight: Int = 720
    var concurrency: Int = 2                   // 1..3
    var outputDir: String = ""
    var outputExtension: String = ".mp4"
    var deleteSourceAfterSuccess: Bool = false
    var enableDiskGuard: Bool = true
    var minFreeDiskGb: Double = 2.0
    var enableApiServer: Bool = true
    var apiPort: Int = 19820
    var apiToken: String = ""

    static var configURL: URL {
        let dir = FileManager.default.homeDirectoryForCurrentUser
            .appendingPathComponent("Library/Application Support/FluxBrake", isDirectory: true)
        try? FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        return dir.appendingPathComponent("config.json")
    }

    static func load() -> MacAppConfig {
        guard let data = try? Data(contentsOf: configURL),
              var decoded = try? JSONDecoder().decode(MacAppConfig.self, from: data) else {
            return MacAppConfig()
        }
        decoded.normalize()
        return decoded
    }

    mutating func normalize() {
        quality = max(35, min(85, quality))
        concurrency = max(1, min(3, concurrency))
        if minFreeDiskGb.isNaN || minFreeDiskGb.isInfinite { minFreeDiskGb = 2.0 }
        minFreeDiskGb = max(0.1, min(500.0, minFreeDiskGb))
        if apiPort < 1024 || apiPort > 65535 { apiPort = 19820 }
        if outputExtension != ".mp4" && outputExtension != ".mkv" { outputExtension = ".mp4" }
    }

    func save() {
        var copy = self
        copy.normalize()
        let enc = JSONEncoder()
        enc.outputFormatting = [.prettyPrinted, .sortedKeys]
        if let data = try? enc.encode(copy) {
            try? data.write(to: Self.configURL, options: .atomic)
        }
    }
}

final class QueueItem: ObservableObject, Identifiable {
    let id: String
    let sourcePath: String
    let queueOrder: Int64
    @Published var isSelected: Bool = true
    @Published var state: QueueItemState = .waiting
    @Published var progress: Double = 0
    @Published var speedInfo: String = ""
    @Published var inputBytes: Int64 = 0
    @Published var outputBytes: Int64 = 0
    @Published var outputPath: String = ""
    @Published var errorMessage: String = ""

    init(id: String = String(UUID().uuidString.replacingOccurrences(of: "-", with: "").prefix(10)),
         sourcePath: String,
         queueOrder: Int64,
         inputBytes: Int64 = 0) {
        self.id = id
        self.sourcePath = sourcePath
        self.queueOrder = queueOrder
        self.inputBytes = inputBytes
    }

    var fileName: String {
        URL(fileURLWithPath: sourcePath).lastPathComponent
    }

    var hasSizeVisual: Bool { inputBytes > 0 && outputBytes > 0 }
    var sizeIsSmaller: Bool { !hasSizeVisual || outputBytes <= inputBytes }
    var sizeDeltaBadge: String {
        guard hasSizeVisual else { return "" }
        let pct = (1.0 - Double(outputBytes) / Double(inputBytes)) * 100.0
        return pct >= 0 ? String(format: "-%.0f%%", pct) : String(format: "+%.0f%%", abs(pct))
    }
    var sizeBarFraction: Double {
        guard hasSizeVisual else { return 0 }
        return max(0.04, min(1.0, Double(outputBytes) / Double(inputBytes)))
    }
}

struct SizeSummary {
    let hasData: Bool
    let count: Int
    let totalInputBytes: Int64
    let totalOutputBytes: Int64
    let savedBytes: Int64
    let deltaPercent: Double
    let isSmaller: Bool
}

enum SizeSummaryCalculator {
    static func compute(_ items: [QueueItem]) -> SizeSummary {
        var count = 0
        var totalIn: Int64 = 0
        var totalOut: Int64 = 0
        for item in items where item.state == .completed && item.inputBytes > 0 && item.outputBytes > 0 {
            count += 1
            totalIn += item.inputBytes
            totalOut += item.outputBytes
        }
        guard count > 0, totalIn > 0 else {
            return SizeSummary(hasData: false, count: 0, totalInputBytes: 0, totalOutputBytes: 0, savedBytes: 0, deltaPercent: 0, isSmaller: true)
        }
        let saved = totalIn - totalOut
        let delta = ((Double(totalOut) / Double(totalIn)) - 1.0) * 100.0
        return SizeSummary(hasData: true, count: count, totalInputBytes: totalIn, totalOutputBytes: totalOut, savedBytes: saved, deltaPercent: delta, isSmaller: totalOut <= totalIn)
    }
}

enum QueueSorter {
    static func sort(_ items: [QueueItem]) -> [QueueItem] {
        items.sorted { a, b in
            if a.state.sortBucket != b.state.sortBucket {
                return a.state.sortBucket < b.state.sortBucket
            }
            return a.queueOrder < b.queueOrder
        }
    }
}

enum DiskSpaceGuard {
    static func freeSpaceGB(at path: String) -> (Double, String)? {
        var probe = URL(fileURLWithPath: path.isEmpty ? NSHomeDirectory() : path)
        let fm = FileManager.default
        while !fm.fileExists(atPath: probe.path) {
            let parent = probe.deletingLastPathComponent()
            if parent.path == probe.path { break }
            probe = parent
        }
        guard let attrs = try? fm.attributesOfFileSystem(forPath: probe.path),
              let free = attrs[.systemFreeSize] as? NSNumber else {
            return nil
        }
        return (free.doubleValue / (1024.0 * 1024.0 * 1024.0), probe.path)
    }

    static func check(path: String, minGb: Double, enabled: Bool) -> (ok: Bool, freeGb: Double, root: String) {
        guard enabled, minGb > 0, let (free, root) = freeSpaceGB(at: path) else {
            return (true, 0, "")
        }
        return (free >= minGb, free, root)
    }
}

func formatBytes(_ bytes: Int64) -> String {
    guard bytes > 0 else { return "0 B" }
    let units = ["B", "KB", "MB", "GB", "TB"]
    var v = Double(bytes)
    var i = 0
    while v >= 1024 && i < units.count - 1 {
        v /= 1024
        i += 1
    }
    return i == 0 ? "\(Int(v)) B" : String(format: "%.1f %@", v, units[i])
}
