import Foundation

enum MacTranscodeEngine {
    static let videoExts: Set<String> = [
        "mp4", "mkv", "mov", "avi", "wmv", "flv", "ts", "m2ts", "mts",
        "webm", "m4v", "mpg", "mpeg", "rmvb", "rm", "3gp", "vob", "ogv", "asf"
    ]

    static func findTool(_ name: String) -> String? {
        let candidates = ["/opt/homebrew/bin/\(name)", "/usr/local/bin/\(name)", "/usr/bin/\(name)"]
        for c in candidates where FileManager.default.isExecutableFile(atPath: c) {
            return c
        }
        return nil
    }

    static func scanInputs(_ urls: [URL]) -> [(path: String, bytes: Int64)] {
        let fm = FileManager.default
        var results: [(String, Int64)] = []
        var seen = Set<String>()
        for url in urls {
            var isDir: ObjCBool = false
            guard fm.fileExists(atPath: url.path, isDirectory: &isDir) else { continue }
            if isDir.boolValue {
                if let en = fm.enumerator(at: url, includingPropertiesForKeys: [.isRegularFileKey, .fileSizeKey], options: [.skipsHiddenFiles]) {
                    for case let fUrl as URL in en {
                        guard videoExts.contains(fUrl.pathExtension.lowercased()),
                              seen.insert(fUrl.path).inserted else { continue }
                        let sz = (try? fUrl.resourceValues(forKeys: [.fileSizeKey]).fileSize).map(Int64.init) ?? 0
                        results.append((fUrl.path, sz))
                    }
                }
            } else if videoExts.contains(url.pathExtension.lowercased()), seen.insert(url.path).inserted {
                let sz = (try? fm.attributesOfItem(atPath: url.path)[.size] as? NSNumber)?.int64Value ?? 0
                results.append((url.path, sz))
            }
        }
        return results
    }

    static func buildHandBrakeArgs(src: String, out: String, cfg: MacAppConfig, hwDecode: Bool) -> [String] {
        var args = [
            "-i", src,
            "-o", out,
            "-e", cfg.videoEncoder,
            "-q", "\(cfg.quality)",
            "--encoder-preset", cfg.preset,
            "--optimize",
            "--all-audio",
            "--aencoder", "copy:aac,ca_aac",
            "--audio-fallback", "ca_aac",
            "--ab", "160",
            "--mixdown", "stereo"
        ]
        if hwDecode {
            args += ["--enable-hw-decoding", "videotoolbox"]
        }
        if cfg.limitResolution && cfg.maxWidth > 0 && cfg.maxHeight > 0 {
            args += ["--maxWidth", "\(cfg.maxWidth)", "--maxHeight", "\(cfg.maxHeight)"]
        }
        return args
    }

    static func buildFfmpegArgs(src: String, out: String, cfg: MacAppConfig, hwDecode: Bool) -> [String] {
        let isH264 = cfg.videoEncoder == "vt_h264"
        var args = ["-y", "-hide_banner", "-fflags", "+discardcorrupt+genpts", "-err_detect", "ignore_err"]
        if hwDecode {
            args += ["-hwaccel", "videotoolbox"]
        }
        args += ["-i", src, "-max_error_rate", "1.0", "-map", "0:v:0", "-map", "0:a?"]
        if cfg.limitResolution && cfg.maxWidth > 0 && cfg.maxHeight > 0 {
            args += ["-vf", "scale=w='min(iw,\(cfg.maxWidth))':h='min(ih,\(cfg.maxHeight))':force_original_aspect_ratio=decrease:force_divisible_by=2"]
        }
        args += ["-c:v", isH264 ? "h264_videotoolbox" : "hevc_videotoolbox",
                 "-q:v", "\(cfg.quality)",
                 "-allow_sw", "0",
                 "-power_efficient", "0"]
        if cfg.preset == "speed" {
            args += ["-prio_speed", "1"]
        }
        if !isH264 && out.lowercased().hasSuffix(".mp4") {
            args += ["-tag:v", "hvc1"]
        }
        args += ["-c:a", "aac", "-b:a", "160k", "-ac", "2"]
        if out.lowercased().hasSuffix(".mp4") {
            args += ["-movflags", "+faststart"]
        }
        args.append(out)
        return args
    }

    static func probeDurationSeconds(src: String) -> Double {
        guard let ffprobe = findTool("ffprobe") else { return 0 }
        let p = Process()
        p.executableURL = URL(fileURLWithPath: ffprobe)
        p.arguments = ["-v", "error", "-show_entries", "format=duration", "-of", "default=noprint_wrappers=1:nokey=1", src]
        let pipe = Pipe()
        p.standardOutput = pipe
        p.standardError = FileHandle.nullDevice
        do {
            try p.run()
            p.waitUntilExit()
            let data = pipe.fileHandleForReading.readDataToEndOfFile()
            let s = String(data: data, encoding: .utf8)?.trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
            return Double(s) ?? 0
        } catch {
            return 0
        }
    }

    static func signalProcessGroup(_ pid: pid_t, sig: Int32) {
        guard pid > 0 else { return }
        kill(-pid, sig)
        kill(pid, sig)
    }

    static func runEncode(
        src: String,
        out: String,
        cfg: MacAppConfig,
        onProgress: @escaping (Double?, String?) -> Void,
        onLog: @escaping (String) -> Void,
        onProcess: @escaping (Process?) -> Void,
        isCanceled: @escaping () -> Bool
    ) -> (ok: Bool, error: String) {
        let hb = findTool("HandBrakeCLI")
        let ff = findTool("ffmpeg")
        let preferHB = cfg.tool == "HandBrakeCLI" && hb != nil
        let toolPath: String
        let useHB: Bool
        if preferHB, let hbPath = hb {
            toolPath = hbPath
            useHB = true
        } else if let ffPath = ff {
            toolPath = ffPath
            useHB = false
        } else if let hbPath = hb {
            toolPath = hbPath
            useHB = true
        } else {
            return (false, "未找到 HandBrakeCLI 或 ffmpeg（请先通过 brew install 安装）")
        }

        let duration = useHB ? 0 : probeDurationSeconds(src: src)
        let hbPctRegex = try? NSRegularExpression(pattern: #"(\d+(?:\.\d+)?)\s*%"#)
        let hbFpsRegex = try? NSRegularExpression(pattern: #"(\d+(?:\.\d+)?)\s*fps"#)
        let ffTimeRegex = try? NSRegularExpression(pattern: #"time=(\d{2}):(\d{2}):(\d{2}(?:\.\d+)?)"#)
        let ffSpeedRegex = try? NSRegularExpression(pattern: #"speed=\s*([\d.]+x)"#)

        var lastError = ""
        for hw in [true, false] {
            if isCanceled() { return (false, "已取消") }
            let args = useHB
                ? buildHandBrakeArgs(src: src, out: out, cfg: cfg, hwDecode: hw)
                : buildFfmpegArgs(src: src, out: out, cfg: cfg, hwDecode: hw)
            onLog("[\(useHB ? "HandBrake" : "ffmpeg") \(hw ? "HW" : "SW-Decode")] \(URL(fileURLWithPath: src).lastPathComponent)")

            let proc = Process()
            proc.executableURL = URL(fileURLWithPath: toolPath)
            proc.arguments = args
            let pipe = Pipe()
            proc.standardOutput = pipe
            proc.standardError = pipe

            var buffer = ""
            let bufLock = NSLock()
            pipe.fileHandleForReading.readabilityHandler = { handle in
                let chunk = handle.availableData
                if chunk.isEmpty { return }
                guard let text = String(data: chunk, encoding: .utf8) else { return }
                bufLock.lock()
                buffer += text
                let parts = buffer.components(separatedBy: CharacterSet(charactersIn: "\r\n"))
                buffer = parts.last ?? ""
                let lines = Array(parts.dropLast())
                bufLock.unlock()

                for raw in lines {
                    let line = raw.trimmingCharacters(in: .whitespacesAndNewlines)
                    if line.isEmpty { continue }
                    let ns = line as NSString
                    let full = NSRange(location: 0, length: ns.length)
                    var pct: Double?
                    var spd: String?
                    if useHB {
                        if let m = hbPctRegex?.firstMatch(in: line, range: full) {
                            pct = Double(ns.substring(with: m.range(at: 1)))
                        }
                        if let fm = hbFpsRegex?.firstMatch(in: line, range: full) {
                            spd = "\(ns.substring(with: fm.range(at: 1))) fps"
                        }
                    } else {
                        if duration > 0, let tm = ffTimeRegex?.firstMatch(in: line, range: full) {
                            let h = Double(ns.substring(with: tm.range(at: 1))) ?? 0
                            let m = Double(ns.substring(with: tm.range(at: 2))) ?? 0
                            let s = Double(ns.substring(with: tm.range(at: 3))) ?? 0
                            pct = min(99.5, (h * 3600 + m * 60 + s) / duration * 100.0)
                        }
                        if let sm = ffSpeedRegex?.firstMatch(in: line, range: full) {
                            spd = ns.substring(with: sm.range(at: 1))
                        }
                    }
                    if pct != nil || spd != nil {
                        onProgress(pct, spd)
                    }
                    if line.lowercased().contains("error") || line.lowercased().contains("failed") {
                        lastError = String(line.prefix(180))
                    }
                    onLog(line)
                }
            }

            do {
                try proc.run()
                setpgid(proc.processIdentifier, proc.processIdentifier)
                onProcess(proc)
                proc.waitUntilExit()
                pipe.fileHandleForReading.readabilityHandler = nil
                onProcess(nil)
            } catch {
                pipe.fileHandleForReading.readabilityHandler = nil
                onProcess(nil)
                lastError = error.localizedDescription
                continue
            }

            if isCanceled() {
                try? FileManager.default.removeItem(atPath: out)
                return (false, "已取消")
            }
            if proc.terminationStatus == 0,
               let attrs = try? FileManager.default.attributesOfItem(atPath: out),
               let sz = attrs[.size] as? NSNumber, sz.int64Value > 0 {
                onProgress(100, hw ? "HW 完成" : "SW 解码完成")
                return (true, "")
            }
            try? FileManager.default.removeItem(atPath: out)
            if hw {
                onLog("[Fallback] 硬解失败，回退软解重试...")
            }
        }
        return (false, lastError.isEmpty ? "编码失败" : lastError)
    }
}
