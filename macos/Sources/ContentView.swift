import SwiftUI
import AppKit

final class AppViewModel: ObservableObject {
    @Published var config = MacAppConfig.load()
    @Published var queue: [QueueItem] = []
    @Published var isEncoding = false
    @Published var isPaused = false
    @Published var overallPercent: Double = 0
    @Published var statusText: String = "就绪：拖入视频或文件夹即可开始"
    @Published var totalSizeLabel: String = ""
    @Published var totalSizeDelta: String = ""
    @Published var totalSizeSmaller: Bool = true
    @Published var logs: [String] = []
    @Published var showLogs = false
    @Published var showSettings = false
    @Published var diskFreeText: String = ""

    private var nextOrder: Int64 = 0
    private var isCanceled = false
    private var activeProcs: [pid_t: Process] = [:]
    private let procLock = NSLock()
    private var apiServer: HttpApiServer?
    private var workerJobs: [String: [String: Any]] = [:]
    private let jobLock = NSLock()

    init() {
        refreshDiskText()
        restartApiServer()
    }

    var presetSummary: String {
        let enc = config.videoEncoder == "vt_h264" ? "H.264" : (config.videoEncoder == "vt_h265_10bit" ? "H.265 10b" : "H.265")
        let res = config.limitResolution ? "≤\(config.maxHeight)p" : "原分辨率"
        return "\(enc) · Q\(config.quality) · \(res) · ×\(config.concurrency)"
    }

    func refreshDiskText() {
        let probe = config.outputDir.isEmpty ? NSHomeDirectory() : config.outputDir
        if let (freeGb, _) = DiskSpaceGuard.freeSpaceGB(at: probe) {
            diskFreeText = String(format: "可用 %.1f GB", freeGb)
        }
    }

    func appendLog(_ line: String) {
        DispatchQueue.main.async {
            self.logs.append(line)
            if self.logs.count > 200 {
                self.logs.removeFirst(self.logs.count - 200)
            }
        }
    }

    func addURLs(_ urls: [URL]) {
        let found = MacTranscodeEngine.scanInputs(urls)
        let existing = Set(queue.map(\.sourcePath))
        var added = 0
        for (path, bytes) in found where !existing.contains(path) {
            nextOrder += 1
            queue.append(QueueItem(sourcePath: path, queueOrder: nextOrder, inputBytes: bytes))
            added += 1
        }
        queue = QueueSorter.sort(queue)
        if added > 0 {
            statusText = "已添加 \(added) 个视频，共 \(queue.count) 项"
        }
    }

    func pickFilesOrFolders(folders: Bool) {
        let panel = NSOpenPanel()
        panel.canChooseFiles = !folders
        panel.canChooseDirectories = folders
        panel.allowsMultipleSelection = true
        if panel.runModal() == .OK {
            addURLs(panel.urls)
        }
    }

    func startEncoding() {
        guard !isEncoding else { return }
        let targets = queue.filter { $0.isSelected && ($0.state == .waiting || $0.state == .failed || $0.state == .canceled) }
        guard !targets.isEmpty else {
            statusText = "没有待处理的选中视频"
            return
        }
        let probe = config.outputDir.isEmpty ? (targets.first.map { URL(fileURLWithPath: $0.sourcePath).deletingLastPathComponent().path } ?? NSHomeDirectory()) : config.outputDir
        let sp = DiskSpaceGuard.check(path: probe, minGb: config.minFreeDiskGb, enabled: config.enableDiskGuard)
        if !sp.ok {
            statusText = String(format: "磁盘仅剩 %.1f GB，低于安全阈值 %.1f GB，已阻止启动", sp.freeGb, config.minFreeDiskGb)
            return
        }

        isCanceled = false
        isPaused = false
        isEncoding = true
        overallPercent = 0
        totalSizeLabel = ""
        totalSizeDelta = ""
        let cfgSnap = config
        let total = targets.count
        var finished = 0
        var okCount = 0
        var failCount = 0
        let idxLock = NSLock()
        var cursor = 0
        let workers = max(1, min(cfgSnap.concurrency, total))

        let group = DispatchGroup()
        for _ in 0..<workers {
            group.enter()
            DispatchQueue.global(qos: .userInitiated).async {
                while true {
                    if self.isCanceled { break }
                    while self.isPaused && !self.isCanceled {
                        Thread.sleep(forTimeInterval: 0.2)
                    }
                    if self.isCanceled { break }

                    let spNow = DiskSpaceGuard.check(path: probe, minGb: cfgSnap.minFreeDiskGb, enabled: cfgSnap.enableDiskGuard)
                    if !spNow.ok {
                        self.isCanceled = true
                        DispatchQueue.main.async {
                            self.statusText = String(format: "磁盘仅剩 %.1f GB，低于安全阈值 %.1f GB，已停止", spNow.freeGb, cfgSnap.minFreeDiskGb)
                        }
                        break
                    }

                    idxLock.lock()
                    guard cursor < targets.count else { idxLock.unlock(); break }
                    let item = targets[cursor]
                    cursor += 1
                    idxLock.unlock()

                    let srcURL = URL(fileURLWithPath: item.sourcePath)
                    let outDir = cfgSnap.outputDir.isEmpty
                        ? srcURL.deletingLastPathComponent().appendingPathComponent("FluxBrake_Out")
                        : URL(fileURLWithPath: cfgSnap.outputDir)
                    try? FileManager.default.createDirectory(at: outDir, withIntermediateDirectories: true)
                    let finalURL = outDir.appendingPathComponent(srcURL.deletingPathExtension().lastPathComponent + cfgSnap.outputExtension)
                    let tmpURL = outDir.appendingPathComponent(srcURL.deletingPathExtension().lastPathComponent + ".fluxtmp.\(item.id)" + cfgSnap.outputExtension)

                    DispatchQueue.main.async {
                        item.state = .encodingHw
                        item.progress = 0
                        item.errorMessage = ""
                        item.outputPath = finalURL.path
                        self.queue = QueueSorter.sort(self.queue)
                        self.statusText = "正在编码：\(item.fileName)"
                    }

                    let res = MacTranscodeEngine.runEncode(
                        src: item.sourcePath,
                        out: tmpURL.path,
                        cfg: cfgSnap,
                        onProgress: { pct, spd in
                            DispatchQueue.main.async {
                                if let p = pct { item.progress = p }
                                if let s = spd { item.speedInfo = s }
                            }
                        },
                        onLog: { self.appendLog($0) },
                        onProcess: { proc in
                            self.procLock.lock()
                            if let p = proc {
                                self.activeProcs[p.processIdentifier] = p
                            }
                            self.procLock.unlock()
                        },
                        isCanceled: { self.isCanceled }
                    )

                    if res.ok {
                        try? FileManager.default.removeItem(at: finalURL)
                        try? FileManager.default.moveItem(at: tmpURL, to: finalURL)
                        let outSz = (try? FileManager.default.attributesOfItem(atPath: finalURL.path)[.size] as? NSNumber)?.int64Value ?? 0
                        if cfgSnap.deleteSourceAfterSuccess && outSz > 0 && srcURL.standardizedFileURL != finalURL.standardizedFileURL {
                            try? FileManager.default.removeItem(at: srcURL)
                        }
                        DispatchQueue.main.async {
                            item.outputBytes = outSz
                            item.progress = 100
                            item.state = .completed
                            self.queue = QueueSorter.sort(self.queue)
                        }
                        idxLock.lock(); okCount += 1; idxLock.unlock()
                    } else {
                        try? FileManager.default.removeItem(at: tmpURL)
                        DispatchQueue.main.async {
                            item.state = self.isCanceled ? .canceled : .failed
                            item.errorMessage = res.error
                            item.speedInfo = ""
                            self.queue = QueueSorter.sort(self.queue)
                        }
                        if !self.isCanceled { idxLock.lock(); failCount += 1; idxLock.unlock() }
                    }

                    idxLock.lock()
                    finished += 1
                    let doneNow = finished
                    idxLock.unlock()
                    DispatchQueue.main.async {
                        self.overallPercent = Double(doneNow) / Double(total) * 100.0
                    }
                }
                group.leave()
            }
        }

        group.notify(queue: .main) {
            self.isEncoding = false
            self.isPaused = false
            self.procLock.lock(); self.activeProcs.removeAll(); self.procLock.unlock()
            if !self.statusText.contains("磁盘") {
                self.statusText = self.isCanceled
                    ? "已停止：成功 \(okCount)，失败 \(failCount)"
                    : "全部完成：成功 \(okCount)，失败 \(failCount)"
            }
            self.updateSizeSummary()
            self.refreshDiskText()
        }
    }

    func togglePause() {
        guard isEncoding else { return }
        isPaused.toggle()
        let sig: Int32 = isPaused ? SIGSTOP : SIGCONT
        procLock.lock()
        let procs = Array(activeProcs.values)
        procLock.unlock()
        for p in procs where p.isRunning {
            MacTranscodeEngine.signalProcessGroup(p.processIdentifier, sig: sig)
        }
        for item in queue {
            if isPaused && (item.state == .encodingHw || item.state == .encodingSw) {
                item.state = .paused
            } else if !isPaused && item.state == .paused {
                item.state = .encodingHw
            }
        }
        statusText = isPaused ? "已暂停" : "已恢复编码"
    }

    func stopEncoding() {
        isCanceled = true
        isPaused = false
        procLock.lock()
        let procs = Array(activeProcs.values)
        procLock.unlock()
        for p in procs where p.isRunning {
            MacTranscodeEngine.signalProcessGroup(p.processIdentifier, sig: SIGCONT)
            MacTranscodeEngine.signalProcessGroup(p.processIdentifier, sig: SIGTERM)
        }
        statusText = "正在停止..."
    }

    func retryFailed() {
        for item in queue where item.state == .failed || item.state == .canceled {
            item.state = .waiting
            item.progress = 0
            item.errorMessage = ""
            item.speedInfo = ""
        }
        queue = QueueSorter.sort(queue)
    }

    func clearDone() {
        queue.removeAll { $0.state == .completed || $0.state == .skipped }
        updateSizeSummary()
    }

    func updateSizeSummary() {
        let s = SizeSummaryCalculator.compute(queue)
        guard s.hasData else {
            totalSizeLabel = ""
            totalSizeDelta = ""
            return
        }
        totalSizeLabel = "总体积 \(formatBytes(s.totalInputBytes)) → \(formatBytes(s.totalOutputBytes))"
        let pct = String(format: "%.1f%%", abs(s.deltaPercent))
        totalSizeDelta = s.isSmaller ? "-\(pct) · 省 \(formatBytes(abs(s.savedBytes)))" : "+\(pct) · 增 \(formatBytes(abs(s.savedBytes)))"
        totalSizeSmaller = s.isSmaller
    }

    func restartApiServer() {
        apiServer?.stop()
        apiServer = nil
        guard config.enableApiServer else { return }
        let srv = HttpApiServer(port: config.apiPort, token: config.apiToken) { [weak self] method, path, query, headers, _, fd in
            guard let self else { return }
            self.handleApiRequest(method: method, path: path, query: query, headers: headers, fd: fd)
        }
        if srv.start() {
            apiServer = srv
            appendLog("Monitor API listening on :\(config.apiPort)")
        }
    }

    private func handleApiRequest(method: String, path: String, query: [String: String], headers: [String: String], fd: Int32) {
        if path == "/api/v1/health" && method == "GET" {
            HttpApiServer.sendJson(fd, object: [
                "ok": true,
                "app": "FluxBrake",
                "platform": "macos",
                "version": "1.0.6",
                "hostName": Host.current().localizedName ?? "Mac",
                "gpuBanner": "Apple VideoToolbox",
                "authRequired": !config.apiToken.isEmpty
            ])
            return
        }
        if !(apiServer?.isAuthorized(headers: headers, query: query) ?? true) {
            HttpApiServer.sendJson(fd, status: 401, object: ["ok": false, "error": "Unauthorized"])
            return
        }
        if path == "/api/v1/worker/info" && method == "GET" {
            let (freeGb, _) = DiskSpaceGuard.freeSpaceGB(at: NSHomeDirectory()) ?? (0, "/")
            HttpApiServer.sendJson(fd, object: [
                "ok": true,
                "platform": "macos",
                "version": "1.0.6",
                "hostName": Host.current().localizedName ?? "Mac",
                "encoder": config.videoEncoder,
                "diskFreeGb": round(freeGb * 10) / 10
            ])
            return
        }
        if path == "/api/v1/status" && method == "GET" {
            let s = SizeSummaryCalculator.compute(queue)
            let (freeGb, root) = DiskSpaceGuard.freeSpaceGB(at: config.outputDir.isEmpty ? NSHomeDirectory() : config.outputDir) ?? (0, "/")
            let ok = queue.filter { $0.state == .completed }.count
            let sk = queue.filter { $0.state == .skipped }.count
            let fl = queue.filter { $0.state == .failed }.count
            HttpApiServer.sendJson(fd, object: [
                "isEncoding": isEncoding,
                "isPaused": isPaused,
                "executionMode": "macos_local",
                "overallPercent": overallPercent,
                "finished": ok + sk + fl,
                "total": queue.count,
                "ok": ok,
                "skipped": sk,
                "failed": fl,
                "statusText": statusText,
                "totalInputBytes": s.totalInputBytes,
                "totalOutputBytes": s.totalOutputBytes,
                "savedBytes": s.savedBytes,
                "sizeDeltaPercent": s.deltaPercent,
                "sizeIsSmaller": s.isSmaller,
                "diskFreeGb": freeGb,
                "diskRoot": root,
                "diskThresholdGb": config.minFreeDiskGb,
                "diskGuardEnabled": config.enableDiskGuard,
                "gpuBanner": "Apple VideoToolbox",
                "activeNodes": [Host.current().localizedName ?? "Mac"],
                "nodes": []
            ])
            return
        }
        if path == "/api/v1/queue" && method == "GET" {
            let list: [[String: Any]] = queue.map { item in
                [
                    "id": item.id,
                    "fileName": item.fileName,
                    "state": item.state.rawValue,
                    "status": item.state.displayLabel,
                    "progress": item.progress,
                    "speedInfo": item.speedInfo,
                    "inputBytes": item.inputBytes,
                    "outputBytes": item.outputBytes,
                    "sizeDeltaBadge": item.sizeDeltaBadge,
                    "assignedNode": "Mac",
                    "isSelected": item.isSelected,
                    "errorMessage": item.errorMessage
                ]
            }
            HttpApiServer.sendJson(fd, object: list)
            return
        }
        if path == "/api/v1/logs" && method == "GET" {
            HttpApiServer.sendJson(fd, object: ["lines": Array(logs.suffix(100))])
            return
        }
        if method == "POST" && path.hasPrefix("/api/v1/control/") {
            let act = String(path.dropFirst("/api/v1/control/".count))
            DispatchQueue.main.async {
                switch act {
                case "start": self.startEncoding()
                case "pause": if self.isEncoding && !self.isPaused { self.togglePause() }
                case "resume": if self.isEncoding && self.isPaused { self.togglePause() }
                case "stop": if self.isEncoding { self.stopEncoding() }
                case "retry-failed": self.retryFailed()
                case "clear-done": self.clearDone()
                default: break
                }
            }
            HttpApiServer.sendJson(fd, object: ["ok": true, "action": act])
            return
        }
        HttpApiServer.sendJson(fd, status: 404, object: ["ok": false, "error": "Not Found"])
    }
}

struct ContentView: View {
    @StateObject private var vm = AppViewModel()
    @State private var isDropTarget = false

    var body: some View {
        VStack(spacing: 0) {
            // Top bar
            HStack(spacing: 10) {
                Text(vm.presetSummary)
                    .font(.system(size: 12, weight: .semibold))
                    .padding(.horizontal, 12)
                    .padding(.vertical, 5)
                    .background(Color.accentColor.opacity(0.14))
                    .cornerRadius(999)
                Spacer()
                Button("+ 添加文件夹") { vm.pickFilesOrFolders(folders: true) }
                Button("添加文件") { vm.pickFilesOrFolders(folders: false) }
                if vm.isEncoding {
                    Button(vm.isPaused ? "继续" : "暂停") { vm.togglePause() }
                    Button("停止") { vm.stopEncoding() }.tint(.red)
                } else {
                    Button("开始编码") { vm.startEncoding() }
                        .buttonStyle(.borderedProminent)
                        .tint(.green)
                }
                Button { vm.showSettings = true } label: { Image(systemName: "gearshape") }
            }
            .padding(.horizontal, 16)
            .padding(.vertical, 10)
            .background(.ultraThinMaterial)

            Divider()

            // Queue list
            ZStack {
                if vm.queue.isEmpty {
                    VStack(spacing: 12) {
                        Image(systemName: "film.stack")
                            .font(.system(size: 42))
                            .foregroundColor(.accentColor)
                        Text("拖放视频文件或文件夹到此处")
                            .font(.headline)
                        Text("原生调用 Apple Silicon VideoToolbox 硬件编解码，支持多路并发与局域网实时监控")
                            .font(.caption)
                            .foregroundColor(.secondary)
                    }
                    .frame(maxWidth: .infinity, maxHeight: .infinity)
                } else {
                    List {
                        ForEach(vm.queue) { item in
                            QueueRowView(item: item)
                        }
                    }
                    .listStyle(.inset)
                }
            }
            .overlay(
                RoundedRectangle(cornerRadius: 12)
                    .stroke(isDropTarget ? Color.accentColor : Color.clear, lineWidth: 2)
                    .padding(6)
            )
            .onDrop(of: [.fileURL], isTargeted: $isDropTarget) { providers in
                var urls: [URL] = []
                let grp = DispatchGroup()
                for p in providers {
                    grp.enter()
                    p.loadItem(forTypeIdentifier: "public.file-url", options: nil) { data, _ in
                        if let d = data as? Data, let u = URL(dataRepresentation: d, relativeTo: nil) {
                            urls.append(u)
                        }
                        grp.leave()
                    }
                }
                grp.notify(queue: .main) {
                    vm.addURLs(urls)
                }
                return true
            }

            Divider()

            // Bottom progress & live console
            VStack(alignment: .leading, spacing: 8) {
                HStack(spacing: 10) {
                    Text(vm.statusText)
                        .lineLimit(1)
                    Spacer()
                    if !vm.totalSizeLabel.isEmpty {
                        HStack(spacing: 6) {
                            Text(vm.totalSizeLabel).font(.caption)
                            Text(vm.totalSizeDelta)
                                .font(.caption.bold())
                                .padding(.horizontal, 6)
                                .padding(.vertical, 2)
                                .background((vm.totalSizeSmaller ? Color.green : Color.orange).opacity(0.2))
                                .foregroundColor(vm.totalSizeSmaller ? .green : .orange)
                                .cornerRadius(6)
                        }
                    }
                    Text("\(vm.queue.filter { $0.state == .completed || $0.state == .skipped || $0.state == .failed }.count) / \(vm.queue.count)")
                        .font(.caption)
                        .foregroundColor(.secondary)
                }
                ProgressView(value: vm.overallPercent, total: 100)
                DisclosureGroup("实时编码", isExpanded: $vm.showLogs) {
                    ScrollView {
                        LazyVStack(alignment: .leading, spacing: 2) {
                            ForEach(Array(vm.logs.suffix(80).enumerated()), id: \.offset) { _, line in
                                Text(line).font(.system(size: 11, design: .monospaced)).foregroundColor(.secondary)
                            }
                        }
                        .frame(maxWidth: .infinity, alignment: .leading)
                    }
                    .frame(height: 110)
                    .background(Color.black.opacity(0.18))
                    .cornerRadius(8)
                }
                HStack {
                    Button("重试失败") { vm.retryFailed() }.controlSize(.small)
                    Button("清理已完成") { vm.clearDone() }.controlSize(.small)
                    Spacer()
                    Text("Apple VideoToolbox · \(vm.diskFreeText)").font(.caption2).foregroundColor(.secondary)
                }
            }
            .padding(14)
            .background(.ultraThinMaterial)
        }
        .frame(minWidth: 860, minHeight: 560)
        .sheet(isPresented: $vm.showSettings) {
            SettingsSheet(vm: vm)
        }
    }
}

struct QueueRowView: View {
    @ObservedObject var item: QueueItem

    var body: some View {
        HStack(spacing: 12) {
            Toggle("", isOn: $item.isSelected).labelsHidden()
            Text(item.fileName)
                .foregroundColor(item.state == .failed ? .red : .primary)
                .fontWeight(item.state == .failed ? .semibold : .regular)
                .lineLimit(1)
                .help(item.errorMessage)
            Spacer(minLength: 10)
            Text(item.state.displayLabel)
                .font(.caption)
                .foregroundColor(.secondary)
                .frame(width: 110, alignment: .leading)
            ProgressView(value: item.progress, total: 100)
                .frame(width: 90)
            Text(item.speedInfo)
                .font(.caption)
                .foregroundColor(.accentColor)
                .frame(width: 110, alignment: .leading)
            if item.hasSizeVisual {
                Text(item.sizeDeltaBadge)
                    .font(.caption.bold())
                    .padding(.horizontal, 6)
                    .padding(.vertical, 2)
                    .background((item.sizeIsSmaller ? Color.green : Color.orange).opacity(0.2))
                    .foregroundColor(item.sizeIsSmaller ? .green : .orange)
                    .cornerRadius(5)
                    .frame(width: 60)
            } else {
                Spacer().frame(width: 60)
            }
        }
        .padding(.vertical, 2)
    }
}

struct SettingsSheet: View {
    @ObservedObject var vm: AppViewModel
    @Environment(\.dismiss) private var dismiss

    var body: some View {
        VStack(alignment: .leading, spacing: 14) {
            Text("FluxBrake 设置").font(.title3.bold())
            Form {
                Picker("转码工具", selection: $vm.config.tool) {
                    Text("HandBrakeCLI").tag("HandBrakeCLI")
                    Text("ffmpeg").tag("ffmpeg")
                }
                Picker("编码器", selection: $vm.config.videoEncoder) {
                    Text("H.265 10-bit").tag("vt_h265_10bit")
                    Text("H.265 8-bit").tag("vt_h265")
                    Text("H.264").tag("vt_h264")
                }
                Picker("编码预设", selection: $vm.config.preset) {
                    Text("质量优先").tag("quality")
                    Text("速度优先").tag("speed")
                }
                Slider(value: Binding(get: { Double(vm.config.quality) }, set: { vm.config.quality = Int($0) }), in: 35...85, step: 1) {
                    Text("VideoToolbox 质量：\(vm.config.quality)")
                }
                Stepper("并发路数：\(vm.config.concurrency)", value: $vm.config.concurrency, in: 1...3)
                Toggle("限制最大分辨率", isOn: $vm.config.limitResolution)
                HStack {
                    Text("最大宽高")
                    TextField("宽", value: $vm.config.maxWidth, format: .number).frame(width: 70)
                    Text("×")
                    TextField("高", value: $vm.config.maxHeight, format: .number).frame(width: 70)
                }
                TextField("输出目录（留空则输出到源目录旁）", text: $vm.config.outputDir)
                Toggle("完成后自动删除源文件", isOn: $vm.config.deleteSourceAfterSuccess)
                Toggle("启用磁盘空间安全阈值", isOn: $vm.config.enableDiskGuard)
                HStack {
                    Text("最低剩余空间 GB")
                    TextField("2.0", value: $vm.config.minFreeDiskGb, format: .number).frame(width: 70)
                }
                Toggle("启用局域网监控 API", isOn: $vm.config.enableApiServer)
                HStack {
                    Text("API 端口")
                    TextField("19820", value: $vm.config.apiPort, format: .number).frame(width: 80)
                    Text("口令")
                    TextField("可选", text: $vm.config.apiToken)
                }
            }
            HStack {
                Spacer()
                Button("保存并关闭") {
                    vm.config.save()
                    vm.restartApiServer()
                    vm.refreshDiskText()
                    dismiss()
                }
                .buttonStyle(.borderedProminent)
            }
        }
        .padding(20)
        .frame(width: 500, height: 500)
    }
}
