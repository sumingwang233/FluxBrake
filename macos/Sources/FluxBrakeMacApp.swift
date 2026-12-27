import SwiftUI
import Foundation

func runSelfTest() -> Int32 {
    var cfg = MacAppConfig()
    cfg.quality = 120
    cfg.concurrency = 9
    cfg.minFreeDiskGb = -5
    cfg.normalize()
    guard cfg.quality == 85, cfg.concurrency == 3, cfg.minFreeDiskGb >= 0.1 else {
        print("[FAIL] Config normalize")
        return 1
    }

    let hbArgs = MacTranscodeEngine.buildHandBrakeArgs(src: "/in.mkv", out: "/out.mp4", cfg: MacAppConfig(), hwDecode: true)
    guard hbArgs.contains("--enable-hw-decoding"), hbArgs.contains("videotoolbox"), hbArgs.contains("--optimize") else {
        print("[FAIL] HandBrake args")
        return 1
    }

    var speedCfg = MacAppConfig()
    speedCfg.preset = "speed"
    let ffArgs = MacTranscodeEngine.buildFfmpegArgs(src: "/in.mkv", out: "/out.mp4", cfg: speedCfg, hwDecode: true)
    guard ffArgs.contains("hevc_videotoolbox"), ffArgs.contains("-prio_speed") else {
        print("[FAIL] ffmpeg args")
        return 1
    }

    let i1 = QueueItem(sourcePath: "/a.mp4", queueOrder: 1, inputBytes: 1000)
    i1.state = .completed; i1.outputBytes = 400
    let i2 = QueueItem(sourcePath: "/b.mp4", queueOrder: 2, inputBytes: 1000)
    i2.state = .failed
    let i3 = QueueItem(sourcePath: "/c.mp4", queueOrder: 3, inputBytes: 1000)
    i3.state = .encodingHw
    let sorted = QueueSorter.sort([i1, i3, i2])
    guard sorted[0].id == i2.id, sorted[1].id == i3.id, sorted[2].id == i1.id else {
        print("[FAIL] QueueSorter order")
        return 1
    }

    let summary = SizeSummaryCalculator.compute([i1, i2, i3])
    guard summary.hasData, summary.count == 1, summary.savedBytes == 600, summary.isSmaller else {
        print("[FAIL] SizeSummary")
        return 1
    }

    let guardOk = DiskSpaceGuard.check(path: NSTemporaryDirectory(), minGb: 0.01, enabled: true)
    let guardLow = DiskSpaceGuard.check(path: NSTemporaryDirectory(), minGb: 999999, enabled: true)
    guard guardOk.ok, !guardLow.ok else {
        print("[FAIL] DiskSpaceGuard")
        return 1
    }

    print("[TEST] FluxBrake macOS v1.0.6 self-test ALL OK")
    return 0
}

@main
struct FluxBrakeMacApp: App {
    init() {
        if CommandLine.arguments.contains("--selftest") {
            exit(runSelfTest())
        }
    }

    var body: some Scene {
        WindowGroup("FluxBrake") {
            ContentView()
        }
        .windowStyle(.titleBar)
    }
}
