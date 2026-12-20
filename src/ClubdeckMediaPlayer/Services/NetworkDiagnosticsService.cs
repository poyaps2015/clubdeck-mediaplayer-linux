using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace ClubdeckMediaPlayer.Services;

public sealed record DiagTarget(string Name, string Host, int Port, string? HttpUrl, bool UseTls = true);

public sealed record DiagCheck(string Group, string Name, string Status, string Detail, long? Ms = null);

public sealed class NetworkDiagnosticsReport
{
    public DateTime StartedAt { get; } = DateTime.Now;
    public List<DiagCheck> Checks { get; } = new();
    public List<string> Findings { get; } = new();

    public string ToText()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Clubdeck Media Player network diagnostics - {StartedAt:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine(new string('=', 64));
        foreach (var group in Checks.GroupBy(c => c.Group))
        {
            sb.AppendLine().AppendLine("[" + group.Key + "]");
            foreach (var c in group)
                sb.AppendLine($"  {c.Status,-4}  {c.Name,-16} {(c.Ms is long ms ? ms + " ms" : "").PadRight(9)} {c.Detail}");
        }
        sb.AppendLine().AppendLine("[Findings]");
        foreach (var f in Findings) sb.AppendLine("  - " + f);
        return sb.ToString();
    }

    public string ToSummary(int maxChars = 3500)
    {
        var sb = new StringBuilder();
        foreach (var c in Checks.Where(c => c.Status is "FAIL" or "WARN"))
            sb.AppendLine($"{c.Status} {c.Group} / {c.Name}: {c.Detail}");
        if (sb.Length == 0) sb.AppendLine("All checks passed.");
        sb.AppendLine().AppendLine("Findings:");
        foreach (var f in Findings) sb.AppendLine("- " + f);
        var text = sb.ToString().TrimEnd();
        return text.Length <= maxChars ? text : text[..maxChars] + "…";
    }
}

/// <summary>
/// Checks every hop the Clubdeck integration depends on: DNS, TCP, TLS, HTTP, ICMP, the local Chromium debugging
/// WebSocket, and the local Mini App API. Nothing here sends credentials; HTTP probes are plain unauthenticated GETs.
/// </summary>
public sealed class NetworkDiagnosticsService
{
    // Hosts taken from Clubdeck 2.6.5 itself: Clubhouse API, PubNub (realtime), Clubdeck update feed, plus Telegram.
    public static readonly IReadOnlyList<DiagTarget> DefaultTargets = new[]
    {
        new DiagTarget("Clubhouse API", "www.clubhouseapi.com", 443, "https://www.clubhouseapi.com/api"),
        new DiagTarget("PubNub realtime", "clubhouse.pubnub.com", 443, "https://clubhouse.pubnub.com/time/0"),
        new DiagTarget("Clubdeck updates", "www.clubdeck.app", 443, "https://www.clubdeck.app/release/version.json"),
        new DiagTarget("Telegram Bot API", "api.telegram.org", 443, "https://api.telegram.org/")
    };

    public IReadOnlyList<DiagTarget> Targets { get; set; } = DefaultTargets;
    public int DebugPort { get; set; } = ClubWatcherService.DebugPort;
    public TimeSpan StepTimeout { get; set; } = TimeSpan.FromSeconds(6);

    public async Task<NetworkDiagnosticsReport> RunAsync(int? localApiPort, Action<string>? progress = null, CancellationToken ct = default)
    {
        var report = new NetworkDiagnosticsReport();
        report.Checks.Add(new DiagCheck("System", "Network", NetworkInterface.GetIsNetworkAvailable() ? "PASS" : "FAIL",
            NetworkInterface.GetIsNetworkAvailable() ? "A network interface is up." : "Windows reports no active network interface."));
        var proxyEnv = new[] { "HTTPS_PROXY", "HTTP_PROXY", "ALL_PROXY" }
            .Select(n => (n, v: Environment.GetEnvironmentVariable(n))).Where(x => !string.IsNullOrEmpty(x.v)).ToList();
        if (proxyEnv.Count > 0)
            report.Checks.Add(new DiagCheck("System", "Proxy", "INFO", "Proxy variables set: " + string.Join(", ", proxyEnv.Select(x => x.n))));

        foreach (var target in Targets)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Invoke("Checking " + target.Name + "…");
            await CheckTargetAsync(target, report, ct);
        }

        progress?.Invoke("Checking Clubdeck's local control channel…");
        await CheckClubdeckLocalAsync(report, ct);
        if (localApiPort is int port) await CheckLocalApiAsync(port, report, ct);

        Analyze(report);
        return report;
    }

    public static string SaveReport(NetworkDiagnosticsReport report)
    {
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ClubdeckMediaPlayer", "diagnostics");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, $"network-{report.StartedAt:yyyyMMdd-HHmmss}.txt");
        File.WriteAllText(path, report.ToText());
        foreach (var old in new DirectoryInfo(folder).GetFiles("network-*.txt").OrderByDescending(f => f.LastWriteTimeUtc).Skip(10))
            try { old.Delete(); } catch { }
        return path;
    }

    private static string Grade(long ms, long pass, long warn) => ms <= pass ? "PASS" : ms <= warn ? "WARN" : "FAIL";

    private async Task CheckTargetAsync(DiagTarget t, NetworkDiagnosticsReport report, CancellationToken ct)
    {
        var group = t.Name;
        // 1. DNS
        IPAddress[] addresses;
        var sw = Stopwatch.StartNew();
        try
        {
            addresses = IPAddress.TryParse(t.Host, out var literal)
                ? new[] { literal }
                : await Dns.GetHostAddressesAsync(t.Host, ct).WaitAsync(StepTimeout, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            report.Checks.Add(new DiagCheck(group, "DNS", "FAIL", "could not resolve " + t.Host + ": " + Short(ex)));
            return;
        }
        sw.Stop();
        var v4 = addresses.Where(a => a.AddressFamily == AddressFamily.InterNetwork).ToList();
        report.Checks.Add(new DiagCheck(group, "DNS", Grade(sw.ElapsedMilliseconds, 300, 1500),
            string.Join(", ", addresses.Take(4)) + (addresses.Length > 4 ? " …" : ""), sw.ElapsedMilliseconds));
        var ip = v4.FirstOrDefault() ?? addresses[0];

        // 2. TCP connect (3 samples)
        var samples = new List<long>();
        string? tcpError = null;
        for (var i = 0; i < 3; i++)
        {
            try
            {
                using var client = new TcpClient(ip.AddressFamily);
                sw.Restart();
                await client.ConnectAsync(ip, t.Port, ct).AsTask().WaitAsync(StepTimeout, ct);
                samples.Add(sw.ElapsedMilliseconds);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { tcpError = Short(ex); }
        }
        if (samples.Count == 0)
        {
            report.Checks.Add(new DiagCheck(group, "TCP " + t.Port, "FAIL", $"{ip}:{t.Port} unreachable: {tcpError}"));
            return;
        }
        var avg = (long)samples.Average();
        var tcpStatus = samples.Count < 3 ? "WARN" : Grade(avg, 350, 1000);
        report.Checks.Add(new DiagCheck(group, "TCP " + t.Port, tcpStatus,
            $"{ip}  min {samples.Min()} / avg {avg} / max {samples.Max()} ms" + (samples.Count < 3 ? $"  ({3 - samples.Count} of 3 attempts failed: {tcpError})" : ""), avg));

        // 3. TLS handshake
        if (t.UseTls)
        {
            try
            {
                using var client = new TcpClient(ip.AddressFamily);
                await client.ConnectAsync(ip, t.Port, ct).AsTask().WaitAsync(StepTimeout, ct);
                using var ssl = new SslStream(client.GetStream(), false);
                sw.Restart();
                await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = t.Host }, ct).WaitAsync(StepTimeout, ct);
                sw.Stop();
                var expiry = ssl.RemoteCertificate is null ? "" : "  certificate valid until " + new System.Security.Cryptography.X509Certificates.X509Certificate2(ssl.RemoteCertificate).NotAfter.ToString("yyyy-MM-dd");
                report.Checks.Add(new DiagCheck(group, "TLS", Grade(sw.ElapsedMilliseconds, 700, 2000), ssl.SslProtocol + expiry, sw.ElapsedMilliseconds));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                report.Checks.Add(new DiagCheck(group, "TLS", "FAIL", "handshake failed: " + Short(ex)));
                return;
            }
        }

        // 4. HTTP (time to first response header)
        if (t.HttpUrl is not null)
        {
            try
            {
                using var http = DirectHttp.Create(TimeSpan.FromSeconds(10));
                http.DefaultRequestHeaders.UserAgent.ParseAdd("ClubdeckMediaPlayer-diagnostics/1.0");
                sw.Restart();
                using var response = await http.GetAsync(t.HttpUrl, HttpCompletionOption.ResponseHeadersRead, ct);
                sw.Stop();
                var code = (int)response.StatusCode;
                var status = code >= 500 ? "WARN" : Grade(sw.ElapsedMilliseconds, 1500, 4000);
                var skew = response.Headers.Date is DateTimeOffset date ? (DateTimeOffset.UtcNow - date).TotalSeconds : (double?)null;
                report.Checks.Add(new DiagCheck(group, "HTTP", status,
                    $"GET {t.HttpUrl} -> {code} {response.ReasonPhrase}" + (skew is double sk ? $"  (clock offset {sk:+0;-0;0} s)" : ""), sw.ElapsedMilliseconds));
                if (skew is double s2 && Math.Abs(s2) > 60)
                    report.Checks.Add(new DiagCheck("System", "Clock", "FAIL", $"Windows clock differs from {t.Host} by about {Math.Round(s2)} s. TLS and tokens fail when the clock is off."));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                report.Checks.Add(new DiagCheck(group, "HTTP", "FAIL", "request failed: " + Short(ex)));
            }
        }

        // 5. ICMP (informational: many networks block it)
        try
        {
            using var ping = new Ping();
            var times = new List<long>();
            for (var i = 0; i < 3; i++)
            {
                var reply = await ping.SendPingAsync(ip, 2000);
                if (reply.Status == IPStatus.Success) times.Add(reply.RoundtripTime);
            }
            report.Checks.Add(times.Count == 0
                ? new DiagCheck(group, "ICMP ping", "INFO", "no replies (ICMP is often blocked; this alone is not a failure)")
                : new DiagCheck(group, "ICMP ping", times.Count < 3 || times.Average() > 250 ? "WARN" : "PASS",
                    $"{times.Count}/3 replies, avg {(long)times.Average()} ms, max {times.Max()} ms", (long)times.Average()));
        }
        catch (Exception ex)
        {
            report.Checks.Add(new DiagCheck(group, "ICMP ping", "INFO", "not available: " + Short(ex)));
        }
    }

    private async Task CheckClubdeckLocalAsync(NetworkDiagnosticsReport report, CancellationToken ct)
    {
        const string group = "Clubdeck control";
        var running = ClubWatcherService.IsClubdeckRunning();
        report.Checks.Add(new DiagCheck(group, "Process", running ? "PASS" : "WARN", running ? "Clubdeck is running." : "Clubdeck is not running."));

        var sw = Stopwatch.StartNew();
        string? wsUrl = null;
        int pageCount = 0;
        try
        {
            using var http = DirectHttp.Create(TimeSpan.FromSeconds(3));
            var version = await http.GetStringAsync($"http://127.0.0.1:{DebugPort}/json/version", ct);
            var list = await http.GetStringAsync($"http://127.0.0.1:{DebugPort}/json", ct);
            sw.Stop();
            using var doc = JsonDocument.Parse(list);
            foreach (var target in doc.RootElement.EnumerateArray())
            {
                if (target.TryGetProperty("type", out var type) && type.GetString() == "page" &&
                    target.TryGetProperty("webSocketDebuggerUrl", out var ws))
                {
                    pageCount++;
                    wsUrl ??= ws.GetString();
                }
            }
            report.Checks.Add(new DiagCheck(group, $"Debug port {DebugPort}", pageCount > 0 ? Grade(sw.ElapsedMilliseconds, 150, 1000) : "WARN",
                $"HTTP reachable, {pageCount} page target(s)", sw.ElapsedMilliseconds));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            report.Checks.Add(new DiagCheck(group, $"Debug port {DebugPort}", "FAIL",
                "not reachable: " + Short(ex) + (running ? " (Clubdeck is running but was not started with --remote-debugging-port; close it completely and use /launch)" : "")));
            return;
        }
        if (wsUrl is null) return;

        try
        {
            using var ws = new ClientWebSocket();
            sw.Restart();
            await ws.ConnectAsync(new Uri(wsUrl), ct).WaitAsync(StepTimeout, ct);
            var connectMs = sw.ElapsedMilliseconds;
            sw.Restart();
            var payload = Encoding.UTF8.GetBytes("{\"id\":1,\"method\":\"Runtime.evaluate\",\"params\":{\"expression\":\"1+1\",\"returnByValue\":true}}");
            await ws.SendAsync(new ArraySegment<byte>(payload), WebSocketMessageType.Text, true, ct);
            var buffer = new byte[16 * 1024];
            var ok = false;
            while (!ok)
            {
                var result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct).WaitAsync(StepTimeout, ct);
                ok = Encoding.UTF8.GetString(buffer, 0, result.Count).Contains("\"id\":1");
            }
            sw.Stop();
            report.Checks.Add(new DiagCheck(group, "WebSocket", Grade(sw.ElapsedMilliseconds, 250, 1500),
                $"connect {connectMs} ms, command round trip {sw.ElapsedMilliseconds} ms", sw.ElapsedMilliseconds));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            report.Checks.Add(new DiagCheck(group, "WebSocket", "FAIL", "debugger connection failed: " + Short(ex)));
        }
    }

    private async Task CheckLocalApiAsync(int port, NetworkDiagnosticsReport report, CancellationToken ct)
    {
        const string group = "Mini App API";
        var sw = Stopwatch.StartNew();
        try
        {
            using var http = DirectHttp.Create(TimeSpan.FromSeconds(3));
            using var response = await http.GetAsync($"http://127.0.0.1:{port}/api/v1/state", ct);
            sw.Stop();
            report.Checks.Add(new DiagCheck(group, $"127.0.0.1:{port}", Grade(sw.ElapsedMilliseconds, 200, 1500),
                $"answered HTTP {(int)response.StatusCode} (401 is expected without a Telegram session)", sw.ElapsedMilliseconds));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            report.Checks.Add(new DiagCheck(group, $"127.0.0.1:{port}", "INFO", "not listening (the Mini App server is off): " + Short(ex)));
        }
    }

    private static void Analyze(NetworkDiagnosticsReport r)
    {
        bool Failed(string name) => r.Checks.Any(c => c.Name == name && c.Status == "FAIL");
        var remote = r.Checks.Where(c => c.Group != "System" && c.Group != "Clubdeck control" && c.Group != "Mini App API").ToList();
        string Who(string check) => string.Join(", ", remote.Where(c => c.Name == check && c.Status == "FAIL").Select(c => c.Group).Distinct());

        if (Failed("DNS")) r.Findings.Add($"DNS resolution failed for: {Who("DNS")}. Set the adapter's DNS to 1.1.1.1 / 8.8.8.8, run `ipconfig /flushdns`, and check that a VPN or filter is not blocking these names.");
        var tcp = remote.Where(c => c.Name.StartsWith("TCP", StringComparison.Ordinal) && c.Status == "FAIL").Select(c => c.Group).Distinct().ToList();
        if (tcp.Count > 0) r.Findings.Add($"The TCP connection could not be opened for: {string.Join(", ", tcp)}. Typical causes are a firewall, a provider block, or a VPN/proxy that is required but not configured.");
        if (Failed("TLS")) r.Findings.Add($"TLS handshake failed for: {Who("TLS")}. Check the Windows date/time and time zone, antivirus HTTPS scanning, and any transparent proxy.");
        if (r.Checks.Any(c => c.Name == "Clock" && c.Status == "FAIL")) r.Findings.Add("The system clock is off by more than a minute. Enable automatic time sync (w32tm /resync).");
        var http = remote.Where(c => c.Name == "HTTP" && c.Status == "FAIL").Select(c => c.Group).Distinct().ToList();
        if (http.Count > 0 && !Failed("TLS")) r.Findings.Add($"HTTP requests failed for: {string.Join(", ", http)} although the connection opens. Look for a proxy or deep-packet filtering.");
        var slow = remote.Where(c => (c.Name.StartsWith("TCP", StringComparison.Ordinal) || c.Name == "HTTP") && c.Status == "WARN" && c.Ms > 400).Select(c => c.Group).Distinct().ToList();
        if (slow.Count > 0) r.Findings.Add($"High latency to: {string.Join(", ", slow)}. Clubhouse audio runs over UDP and is more sensitive than these tests; expect dropouts on a congested or distant route.");
        if (r.Checks.Any(c => c.Group == "Clubdeck control" && c.Name.StartsWith("Debug port", StringComparison.Ordinal) && c.Status == "FAIL"))
            r.Findings.Add(remote.All(c => c.Status != "FAIL")
                ? "The internet path is healthy, but Clubdeck's control port is closed. Pings and room joins cannot work until Clubdeck is started with --remote-debugging-port=9222 (use /launch)."
                : "Clubdeck's control port (9222) is closed as well; fix the internet path first, then use /launch.");
        if (r.Checks.Any(c => c.Name == "WebSocket" && c.Status == "FAIL")) r.Findings.Add("The page is listed but its debugging WebSocket failed. Close Clubdeck completely and start it again with /launch.");
        r.Findings.Add("Clubdeck 2.6.5 contains no WebSocket client for Clubhouse. Realtime data uses PubNub over HTTPS and audio uses Agora (UDP), so only the local debugging WebSocket can be tested here. Agora media paths cannot be verified from outside Clubdeck.");
        if (!r.Checks.Any(c => c.Status is "FAIL" or "WARN"))
            r.Findings.Insert(0, "No network or control-channel fault found. If Pings or joins still fail, look at the UI automation layer, not the network.");
    }

    private static string Short(Exception ex)
    {
        var inner = ex;
        while (inner.InnerException is not null) inner = inner.InnerException;
        var text = inner.Message.Replace("\r", " ").Replace("\n", " ");
        return text.Length > 140 ? text[..140] + "…" : text;
    }
}
