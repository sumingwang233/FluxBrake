import Foundation
import Darwin

final class HttpApiServer {
    private var listenFd: Int32 = -1
    private var isRunning = false
    private let port: Int
    private let token: String
    private let handleRequest: (_ method: String, _ path: String, _ query: [String: String], _ headers: [String: String], _ body: Data, _ clientFd: Int32) -> Void

    init(port: Int, token: String, handleRequest: @escaping (String, String, [String: String], [String: String], Data, Int32) -> Void) {
        self.port = port
        self.token = token.trimmingCharacters(in: .whitespacesAndNewlines)
        self.handleRequest = handleRequest
    }

    func start() -> Bool {
        stop()
        let fd = socket(AF_INET, SOCK_STREAM, 0)
        guard fd >= 0 else { return false }
        var yes: Int32 = 1
        setsockopt(fd, SOL_SOCKET, SO_REUSEADDR, &yes, socklen_t(MemoryLayout<Int32>.size))

        var addr = sockaddr_in()
        addr.sin_len = UInt8(MemoryLayout<sockaddr_in>.size)
        addr.sin_family = sa_family_t(AF_INET)
        addr.sin_port = in_port_t(port).bigEndian
        addr.sin_addr = in_addr(s_addr: INADDR_ANY)

        let bound = withUnsafePointer(to: &addr) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                bind(fd, $0, socklen_t(MemoryLayout<sockaddr_in>.size))
            }
        }
        guard bound == 0, listen(fd, 32) == 0 else {
            close(fd)
            return false
        }
        listenFd = fd
        isRunning = true

        DispatchQueue.global(qos: .utility).async { [weak self] in
            guard let self else { return }
            while self.isRunning {
                var cAddr = sockaddr()
                var cLen = socklen_t(MemoryLayout<sockaddr>.size)
                let cFd = accept(fd, &cAddr, &cLen)
                if cFd < 0 { break }
                DispatchQueue.global(qos: .utility).async {
                    self.processClient(cFd)
                }
            }
        }
        return true
    }

    func stop() {
        isRunning = false
        if listenFd >= 0 {
            close(listenFd)
            listenFd = -1
        }
    }

    func isAuthorized(headers: [String: String], query: [String: String]) -> Bool {
        if token.isEmpty { return true }
        if let auth = headers["authorization"], auth.lowercased().hasPrefix("bearer "),
           String(auth.dropFirst(7)).trimmingCharacters(in: .whitespaces) == token {
            return true
        }
        if let xTok = headers["x-fluxbrake-token"], xTok.trimmingCharacters(in: .whitespaces) == token {
            return true
        }
        if query["token"] == token { return true }
        return false
    }

    private func processClient(_ clientFd: Int32) {
        defer { close(clientFd) }
        var data = Data()
        var buf = [UInt8](repeating: 0, count: 8192)
        var headerEnd: Range<Data.Index>?
        let sep = Data("\r\n\r\n".utf8)

        while headerEnd == nil && data.count < 65536 {
            let n = read(clientFd, &buf, buf.count)
            if n <= 0 { return }
            data.append(buf, count: n)
            headerEnd = data.range(of: sep)
        }
        guard let hRange = headerEnd else { return }
        let headerStr = String(data: data[..<hRange.lowerBound], encoding: .utf8) ?? ""
        let lines = headerStr.components(separatedBy: "\r\n")
        guard let reqLine = lines.first else { return }
        let parts = reqLine.split(separator: " ")
        guard parts.count >= 2 else { return }
        let method = String(parts[0]).uppercased()
        let rawTarget = String(parts[1])

        var headers: [String: String] = [:]
        for line in lines.dropFirst() {
            if let idx = line.firstIndex(of: ":") {
                let k = line[..<idx].trimmingCharacters(in: .whitespaces).lowercased()
                let v = line[line.index(after: idx)...].trimmingCharacters(in: .whitespaces)
                headers[k] = v
            }
        }

        let contentLength = Int(headers["content-length"] ?? "0") ?? 0
        var body = Data(data[hRange.upperBound...])
        while body.count < contentLength && body.count < 512 * 1024 * 1024 {
            let remain = min(buf.count, contentLength - body.count)
            let n = read(clientFd, &buf, remain)
            if n <= 0 { break }
            body.append(buf, count: n)
        }

        var path = rawTarget
        var query: [String: String] = [:]
        if let qIdx = rawTarget.firstIndex(of: "?") {
            path = String(rawTarget[..<qIdx])
            let qStr = String(rawTarget[rawTarget.index(after: qIdx)...])
            for pair in qStr.split(separator: "&") {
                let kv = pair.split(separator: "=", maxSplits: 1)
                if kv.count == 2 {
                    query[String(kv[0]).lowercased()] = String(kv[1]).removingPercentEncoding ?? String(kv[1])
                }
            }
        }

        if method == "OPTIONS" {
            Self.sendResponse(clientFd, status: 204, contentType: "text/plain", body: Data())
            return
        }
        handleRequest(method, path, query, headers, body, clientFd)
    }

    static func sendJson(_ fd: Int32, status: Int = 200, object: Any) {
        let data = (try? JSONSerialization.data(withJSONObject: object, options: [])) ?? Data("{}".utf8)
        sendResponse(fd, status: status, contentType: "application/json; charset=utf-8", body: data)
    }

    static func sendResponse(_ fd: Int32, status: Int, contentType: String, body: Data) {
        let reason: String
        switch status {
        case 200: reason = "OK"
        case 204: reason = "No Content"
        case 400: reason = "Bad Request"
        case 401: reason = "Unauthorized"
        case 404: reason = "Not Found"
        default: reason = "OK"
        }
        let header = "HTTP/1.1 \(status) \(reason)\r\n" +
            "Content-Type: \(contentType)\r\n" +
            "Content-Length: \(body.count)\r\n" +
            "Access-Control-Allow-Origin: *\r\n" +
            "Access-Control-Allow-Headers: Authorization, Content-Type, X-FluxBrake-Token\r\n" +
            "Access-Control-Allow-Methods: GET, POST, DELETE, OPTIONS\r\n" +
            "Connection: close\r\n\r\n"
        let hData = Data(header.utf8)
        writeAll(fd, data: hData)
        if !body.isEmpty {
            writeAll(fd, data: body)
        }
    }

    static func writeAll(_ fd: Int32, data: Data) {
        data.withUnsafeBytes { ptr in
            guard let base = ptr.baseAddress else { return }
            var sent = 0
            while sent < data.count {
                let n = write(fd, base.advanced(by: sent), data.count - sent)
                if n <= 0 { break }
                sent += n
            }
        }
    }
}
