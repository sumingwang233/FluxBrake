using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace FluxBrake.Services;

public sealed class MonitorApiSnapshot
{
    public bool IsEncoding { get; init; }
    public bool IsPaused { get; init; }
    public string ExecutionMode { get; init; } = "local_nvenc";
    public double OverallPercent { get; init; }
    public int Finished { get; init; }
    public int Total { get; init; }
    public int Ok { get; init; }
    public int Skipped { get; init; }
    public int Failed { get; init; }
    public string StatusText { get; init; } = string.Empty;
    public long TotalInputBytes { get; init; }
    public long TotalOutputBytes { get; init; }
    public long SavedBytes { get; init; }
    public double SizeDeltaPercent { get; init; }
    public bool SizeIsSmaller { get; init; } = true;
    public double DiskFreeGb { get; init; }
    public string DiskRoot { get; init; } = string.Empty;
    public double DiskThresholdGb { get; init; }
    public bool DiskGuardEnabled { get; init; }
    public string GpuBanner { get; init; } = string.Empty;
    public List<string> ActiveNodes { get; init; } = [];
    public List<MonitorNodeDto> Nodes { get; init; } = [];
}

public sealed class MonitorNodeDto
{
    public string Id { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public bool Enabled { get; init; }
    public string NodeType { get; init; } = string.Empty;
    public string Host { get; init; } = string.Empty;
    public int Port { get; init; }
    public int Concurrency { get; init; }
}

public sealed class MonitorQueueDto
{
    public string Id { get; init; } = string.Empty;
    public string FileName { get; init; } = string.Empty;
    public string State { get; init; } = string.Empty;
    public string Status { get; init; } = string.Empty;
    public double Progress { get; init; }
    public string SpeedInfo { get; init; } = string.Empty;
    public long InputBytes { get; init; }
    public long OutputBytes { get; init; }
    public string SizeDeltaBadge { get; init; } = string.Empty;
    public string AssignedNode { get; init; } = string.Empty;
    public bool IsSelected { get; init; }
    public string ErrorMessage { get; init; } = string.Empty;
}

public sealed class MonitorApiServer : IDisposable
{
    private readonly Func<MonitorApiSnapshot> _getSnapshot;
    private readonly Func<List<MonitorQueueDto>> _getQueue;
    private readonly Func<int, List<string>> _getLogs;
    private readonly Func<string, string?, bool> _handleControl;
    private readonly string _token;
    private readonly bool _loopbackOnly;
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private bool _disposed;

    public int Port { get; private set; }
    public bool IsRunning => _listener is not null;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public MonitorApiServer(
        Func<MonitorApiSnapshot> getSnapshot,
        Func<List<MonitorQueueDto>> getQueue,
        Func<int, List<string>> getLogs,
        Func<string, string?, bool> handleControl,
        string token = "",
        bool loopbackOnly = false)
    {
        _getSnapshot = getSnapshot;
        _getQueue = getQueue;
        _getLogs = getLogs;
        _handleControl = handleControl;
        _token = (token ?? string.Empty).Trim();
        _loopbackOnly = loopbackOnly;
    }

    public bool Start(int port, out string error)
    {
        error = string.Empty;
        Stop();
        try
        {
            var bindIp = _loopbackOnly ? IPAddress.Loopback : IPAddress.Any;
            _listener = new TcpListener(bindIp, port);
            _listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _cts = new CancellationTokenSource();
            _ = Task.Run(() => AcceptLoopAsync(_listener, _cts.Token));
            return true;
        }
        catch (Exception ex)
        {
            _listener = null;
            error = ex.Message;
            return false;
        }
    }

    public void Stop()
    {
        try { _cts?.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }
        _listener = null;
        _cts?.Dispose();
        _cts = null;
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct);
            }
            catch
            {
                break;
            }
            _ = Task.Run(() => HandleClientAsync(client, ct), CancellationToken.None);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            try
            {
                client.ReceiveTimeout = 5000;
                client.SendTimeout = 5000;
                using var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);

                var requestLine = await reader.ReadLineAsync(ct);
                if (string.IsNullOrWhiteSpace(requestLine))
                    return;

                var parts = requestLine.Split(' ');
                if (parts.Length < 2)
                    return;
                var method = parts[0].ToUpperInvariant();
                var rawTarget = parts[1];

                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                while (true)
                {
                    var line = await reader.ReadLineAsync(ct);
                    if (string.IsNullOrEmpty(line)) break;
                    var colon = line.IndexOf(':');
                    if (colon > 0)
                        headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
                }

                if (method == "OPTIONS")
                {
                    await WriteResponseAsync(stream, 204, "text/plain", []);
                    return;
                }

                var body = string.Empty;
                if (headers.TryGetValue("Content-Length", out var clStr) && int.TryParse(clStr, out var cl) && cl > 0 && cl <= 65536)
                {
                    var buf = new char[cl];
                    var read = 0;
                    while (read < cl)
                    {
                        var n = await reader.ReadAsync(buf.AsMemory(read, cl - read), ct);
                        if (n <= 0) break;
                        read += n;
                    }
                    body = new string(buf, 0, read);
                }

                var qIdx = rawTarget.IndexOf('?');
                var path = qIdx >= 0 ? rawTarget[..qIdx] : rawTarget;
                var query = qIdx >= 0 ? rawTarget[(qIdx + 1)..] : string.Empty;

                if (path == "/api/v1/health" && method == "GET")
                {
                    var snap = _getSnapshot();
                    await WriteJsonAsync(stream, 200, new
                    {
                        ok = true,
                        app = "FluxBrake",
                        platform = "windows",
                        version = "1.0.6",
                        hostName = Environment.MachineName,
                        gpuBanner = snap.GpuBanner,
                        authRequired = !string.IsNullOrEmpty(_token)
                    });
                    return;
                }

                if (path is "/" or "/index.html" && method == "GET")
                {
                    await WriteResponseAsync(stream, 200, "text/html; charset=utf-8", Encoding.UTF8.GetBytes(DashboardHtml));
                    return;
                }

                if (!IsAuthorized(headers, query))
                {
                    await WriteJsonAsync(stream, 401, new { ok = false, error = "Unauthorized" });
                    return;
                }

                if (path == "/api/v1/status" && method == "GET")
                {
                    await WriteJsonAsync(stream, 200, _getSnapshot());
                    return;
                }

                if (path == "/api/v1/queue" && method == "GET")
                {
                    await WriteJsonAsync(stream, 200, _getQueue());
                    return;
                }

                if (path == "/api/v1/nodes" && method == "GET")
                {
                    var snap = _getSnapshot();
                    await WriteJsonAsync(stream, 200, snap.Nodes);
                    return;
                }

                if (path == "/api/v1/logs" && method == "GET")
                {
                    var tail = 80;
                    foreach (var kv in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
                    {
                        if (kv.StartsWith("tail=", StringComparison.OrdinalIgnoreCase) && int.TryParse(kv[5..], out var t))
                            tail = Math.Clamp(t, 1, 500);
                    }
                    await WriteJsonAsync(stream, 200, new { lines = _getLogs(tail) });
                    return;
                }

                if (method == "POST" && path.StartsWith("/api/v1/control/", StringComparison.Ordinal))
                {
                    var action = path["/api/v1/control/".Length..];
                    var handled = _handleControl(action, null);
                    await WriteJsonAsync(stream, handled ? 200 : 400, new { ok = handled, action });
                    return;
                }

                if (method == "POST" && path is "/api/v1/queue/toggle" or "/api/v1/queue/remove")
                {
                    string? itemId = null;
                    try
                    {
                        using var doc = JsonDocument.Parse(body);
                        if (doc.RootElement.TryGetProperty("id", out var idEl))
                            itemId = idEl.GetString();
                    }
                    catch { }
                    var action = path == "/api/v1/queue/toggle" ? "toggle-item" : "remove-item";
                    var handled = !string.IsNullOrWhiteSpace(itemId) && _handleControl(action, itemId);
                    await WriteJsonAsync(stream, handled ? 200 : 400, new { ok = handled, id = itemId });
                    return;
                }

                await WriteJsonAsync(stream, 404, new { ok = false, error = "Not Found" });
            }
            catch { }
        }
    }

    private bool IsAuthorized(Dictionary<string, string> headers, string query)
    {
        if (string.IsNullOrEmpty(_token))
            return true;

        if (headers.TryGetValue("Authorization", out var auth) &&
            auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(auth[7..].Trim(), _token, StringComparison.Ordinal))
            return true;

        if (headers.TryGetValue("X-FluxBrake-Token", out var xTok) &&
            string.Equals(xTok.Trim(), _token, StringComparison.Ordinal))
            return true;

        foreach (var kv in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            if (kv.StartsWith("token=", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(Uri.UnescapeDataString(kv[6..]), _token, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static async Task WriteJsonAsync(NetworkStream stream, int code, object payload)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOpts);
        await WriteResponseAsync(stream, code, "application/json; charset=utf-8", bytes);
    }

    private static async Task WriteResponseAsync(NetworkStream stream, int code, string contentType, byte[] body)
    {
        var reason = code switch
        {
            200 => "OK",
            204 => "No Content",
            400 => "Bad Request",
            401 => "Unauthorized",
            404 => "Not Found",
            _ => "OK"
        };
        var header =
            $"HTTP/1.1 {code} {reason}\r\n" +
            $"Content-Type: {contentType}\r\n" +
            $"Content-Length: {body.Length}\r\n" +
            "Access-Control-Allow-Origin: *\r\n" +
            "Access-Control-Allow-Headers: Authorization, Content-Type, X-FluxBrake-Token\r\n" +
            "Access-Control-Allow-Methods: GET, POST, OPTIONS\r\n" +
            "Connection: close\r\n\r\n";
        var hBytes = Encoding.ASCII.GetBytes(header);
        await stream.WriteAsync(hBytes);
        if (body.Length > 0)
            await stream.WriteAsync(body);
        await stream.FlushAsync();
    }

    public static List<string> GetLanAddresses(int port)
    {
        var urls = new List<string>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up ||
                    ni.NetworkInterfaceType is NetworkInterfaceType.Loopback)
                    continue;
                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ua.Address))
                        urls.Add($"http://{ua.Address}:{port}");
                }
            }
        }
        catch { }
        if (urls.Count == 0)
            urls.Add($"http://127.0.0.1:{port}");
        return urls.Distinct().ToList();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }

    private const string DashboardHtml = """
<!doctype html><html lang="zh-CN"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<title>FluxBrake Monitor</title>
<style>
body{margin:0;font-family:system-ui,-apple-system,sans-serif;background:#0f172a;color:#e2e8f0;padding:16px}
.card{background:#1e293b;border:1px solid #334155;border-radius:12px;padding:14px;margin-bottom:12px}
.row{display:flex;gap:8px;flex-wrap:wrap;align-items:center}
.btn{background:#0284c7;color:#fff;border:0;border-radius:8px;padding:8px 14px;font-weight:600;cursor:pointer}
.btn.warn{background:#d97706}.btn.err{background:#dc2626}.btn.ok{background:#059669}
.bar{height:8px;background:#334155;border-radius:4px;overflow:hidden;margin-top:8px}.bar>i{display:block;height:100%;background:#10b981}
.pill{background:#0f172a;padding:3px 9px;border-radius:999px;font-size:12px;color:#38bdf8}
.errtxt{color:#f87171;font-weight:600}
table{width:100%;border-collapse:collapse;font-size:13px}td,th{padding:6px 4px;border-bottom:1px solid #334155;text-align:left}
</style></head><body>
<div class="card"><div class="row" style="justify-content:space-between"><strong>FluxBrake 实时监控</strong><span id="disk" class="pill">-</span></div>
<div id="status" style="margin-top:8px;font-size:13px">连接中...</div>
<div id="size" style="margin-top:4px;font-size:12px;color:#34d399"></div>
<div class="bar"><i id="pbar" style="width:0%"></i></div>
<div class="row" style="margin-top:10px">
<button class="btn ok" onclick="ctl('start')">开始</button>
<button class="btn warn" onclick="ctl('pause')">暂停</button>
<button class="btn ok" onclick="ctl('resume')">继续</button>
<button class="btn err" onclick="ctl('stop')">停止</button>
<button class="btn" onclick="ctl('retry-failed')">重试失败</button>
<button class="btn" onclick="ctl('clear-done')">清理已完成</button>
</div></div>
<div class="card"><strong>任务队列</strong><table><thead><tr><th>视频</th><th>状态</th><th>进度</th><th>节点</th></tr></thead><tbody id="q"></tbody></table></div>
<script>
const tok=new URLSearchParams(location.search).get('token')||'';
const hdr=tok?{'Authorization':'Bearer '+tok}:{};
const fmt=b=>{if(!b||b<=0)return'0 B';const u=['B','KB','MB','GB','TB'];let i=0,v=b;while(v>=1024&&i<4){v/=1024;i++}return(i?v.toFixed(1):v)+' '+u[i]};
async function ctl(a){await fetch('/api/v1/control/'+a,{method:'POST',headers:hdr});tick()}
async function tick(){try{
const [sr,qr]=await Promise.all([fetch('/api/v1/status',{headers:hdr}),fetch('/api/v1/queue',{headers:hdr})]);
const s=await sr.json(),q=await qr.json();
document.getElementById('status').textContent=`${s.statusText} | ${s.finished}/${s.total} | ${s.overallPercent.toFixed(1)}%`;
document.getElementById('disk').textContent=`磁盘 ${s.diskRoot||''} 余 ${s.diskFreeGb.toFixed(1)} GB`;
document.getElementById('pbar').style.width=s.overallPercent+'%';
document.getElementById('size').textContent=s.totalInputBytes>0?`总体积 ${fmt(s.totalInputBytes)} → ${fmt(s.totalOutputBytes)} (${s.sizeDeltaPercent.toFixed(1)}%)`:'';
document.getElementById('q').innerHTML=q.slice(0,80).map(i=>`<tr><td class="${i.state==='Failed'?'errtxt':''}">${i.fileName}</td><td>${i.status}</td><td>${i.progress.toFixed(0)}% ${i.speedInfo||''}</td><td>${i.assignedNode||''}</td></tr>`).join('');
}catch(e){document.getElementById('status').textContent='连接断开'}}
tick();setInterval(tick,1500);
</script></body></html>
""";
}
