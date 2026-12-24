using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;

namespace ClubdeckMediaPlayer.Services;

public sealed class CloudflareTunnelService : IDisposable
{
    private readonly string _appDir;
    private readonly string _dataDir;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(30) };
    private Process? _process;
    private CancellationTokenSource? _cts;

    public bool IsRunning => _process is { HasExited: false };

    /// <summary>
    /// The public URL produced by a quick tunnel (`*.trycloudflare.com`), or null when a named
    /// tunnel is in use. A quick tunnel gets a new hostname every start, so callers must persist it.
    /// </summary>
    public string? QuickTunnelUrl { get; private set; }
    public event Action? UnexpectedExit;


    public CloudflareTunnelService()
    {
        _appDir = AppContext.BaseDirectory;
        _dataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ClubdeckMediaPlayer", "cloudflared");
        Directory.CreateDirectory(_dataDir);
    }

    public string CloudflaredPath
    {
        get
        {
            if (!OperatingSystem.IsLinux()) return Path.Combine(_appDir, "cloudflared.exe");
            var local = Path.Combine(_appDir, "cloudflared");
            if (File.Exists(local)) return local;
            var userBin = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin", "cloudflared");
            return File.Exists(userBin) ? userBin : local;
        }
    }

    public async Task<bool> EnsureCloudflaredAsync(Action<string>? log = null)
    {
        if (File.Exists(CloudflaredPath)) return true;

        var binaryName = OperatingSystem.IsLinux() ? "cloudflared" : "cloudflared.exe";
        log?.Invoke($"Downloading {binaryName}...");

        var url = OperatingSystem.IsLinux()
            ? "https://github.com/cloudflare/cloudflared/releases/latest/download/cloudflared-linux-amd64"
            : "https://github.com/cloudflare/cloudflared/releases/latest/download/cloudflared-windows-amd64.exe";
        try
        {
            using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync();
            await using (var file = File.Create(CloudflaredPath))
            {
                await stream.CopyToAsync(file);
            }
            if (OperatingSystem.IsLinux())
            {
                File.SetUnixFileMode(CloudflaredPath,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                    UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                    UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            }
            log?.Invoke($"{binaryName} downloaded.");
            return true;
        }
        catch (Exception ex)
        {
            log?.Invoke("Failed to download cloudflared: " + ex.Message);
            return false;
        }
    }

    public async Task<bool> StartAsync(string tunnelName, string hostname, int localPort, Action<string>? log = null)
    {
        if (IsRunning) return true;

        var ok = await EnsureCloudflaredAsync(log);
        if (!ok) return false;

        // A *.trycloudflare.com hostname can only be served by a quick tunnel. A named tunnel
        // needs credentials plus DNS and can never own a quick-tunnel hostname, so choosing the
        // wrong mode here is why the public endpoint used to stay permanently dead.
        if (hostname.EndsWith(".trycloudflare.com", StringComparison.OrdinalIgnoreCase))
        {
            return await StartQuickTunnelAsync(localPort, log);
        }

        var configPath = Path.Combine(_dataDir, "config.yml");
        var credsPath = Path.Combine(_dataDir, $"{tunnelName}.json");

        if (!File.Exists(configPath))
        {
            var config = $$"""
tunnel: {{tunnelName}}
credentials-file: {{credsPath}}

ingress:
  - hostname: {{hostname}}
    service: http://127.0.0.1:{{localPort}}
  - service: http_status:404
""";
            await File.WriteAllTextAsync(configPath, config);
        }

        if (!File.Exists(credsPath))
        {
            log?.Invoke($"Tunnel credentials not found at {credsPath}. Run 'cloudflared tunnel create {tunnelName}' and 'cloudflared tunnel route dns {tunnelName} {hostname}' first.");
            return false;
        }

        _cts = new CancellationTokenSource();
        _process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = CloudflaredPath,
                Arguments = $"tunnel --config \"{configPath}\" run {tunnelName}",
                WorkingDirectory = _dataDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            },
            EnableRaisingEvents = true
        };

        _process.OutputDataReceived += (_, e) => { if (!string.IsNullOrEmpty(e.Data)) log?.Invoke("[cloudflared] " + e.Data); };
        _process.ErrorDataReceived += (_, e) => { if (!string.IsNullOrEmpty(e.Data)) log?.Invoke("[cloudflared ERR] " + e.Data); };
        _process.Exited += (_, _) => { if (!_cts.IsCancellationRequested) log?.Invoke("cloudflared process exited."); };

        try
        {
            _process.Start();
            _process.BeginOutputReadLine();
            _process.BeginErrorReadLine();
            log?.Invoke($"cloudflared started (PID {_process.Id}) for {hostname} -> http://127.0.0.1:{localPort}");
            return true;
        }
        catch (Exception ex)
        {
            log?.Invoke("Failed to start cloudflared: " + ex.Message);
            return false;
        }
    }

    private async Task<bool> StartQuickTunnelAsync(int localPort, Action<string>? log)
    {
        log?.Invoke("Starting Cloudflare quick tunnel (no credentials required)...");

        _cts = new CancellationTokenSource();
        var urlSource = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var urlPattern = new System.Text.RegularExpressions.Regex(@"https://[a-z0-9-]+\.trycloudflare\.com");

        _process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = CloudflaredPath,
                Arguments = $"tunnel --url http://127.0.0.1:{localPort} --no-autoupdate",
                WorkingDirectory = _dataDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            },
            EnableRaisingEvents = true
        };

        void HandleLine(string line)
        {
            if (string.IsNullOrWhiteSpace(line)) return;
            log?.Invoke("[cloudflared] " + line.Trim());
            if (urlSource.Task.IsCompleted) return;
            var match = urlPattern.Match(line);
            if (match.Success) urlSource.TrySetResult(match.Value);
        }

        _process.OutputDataReceived += (_, e) => HandleLine(e.Data ?? "");
        _process.ErrorDataReceived += (_, e) => HandleLine(e.Data ?? "");
        _process.Exited += (_, _) =>
        {
            urlSource.TrySetException(new InvalidOperationException("cloudflared exited before publishing a URL."));
            if (!_cts.IsCancellationRequested)
            {
                log?.Invoke("cloudflared process exited.");
                UnexpectedExit?.Invoke();
            }
        };

        try
        {
            _process.Start();
            _process.BeginOutputReadLine();
            _process.BeginErrorReadLine();
        }
        catch (Exception ex)
        {
            log?.Invoke("Failed to start cloudflared: " + ex.Message);
            return false;
        }

        var completed = await Task.WhenAny(urlSource.Task, Task.Delay(TimeSpan.FromSeconds(45)));
        if (completed != urlSource.Task || !urlSource.Task.IsCompletedSuccessfully)
        {
            log?.Invoke("Quick tunnel did not publish a URL within 45 seconds.");
            Stop();
            return false;
        }

        QuickTunnelUrl = urlSource.Task.Result;
        log?.Invoke($"Quick tunnel published: {QuickTunnelUrl} -> http://127.0.0.1:{localPort}");
        return true;
    }

    public void Stop()
    {
        if (_process is { HasExited: false })
        {
            _cts?.Cancel();
            try { _process.Kill(true); } catch { }
            _process.WaitForExit(5000);
        }
        _process?.Dispose();
        _process = null;
        _cts?.Dispose();
        _cts = null;
        QuickTunnelUrl = null;
    }

    public void Dispose() => Stop();
}