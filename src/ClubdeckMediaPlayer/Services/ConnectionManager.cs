using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using ClubdeckMediaPlayer.Models;

namespace ClubdeckMediaPlayer.Services;

public enum ConnectionState
{
    Disconnected,
    Connecting,
    Connected,
    Reconnecting,
    Failed
}

public sealed class ConnectionManager : IDisposable
{
    private readonly CloudflareTunnelService _cloudflareTunnel;
    private readonly PlayerWebSocketHost _webSocketHost;
    private readonly TelegramMiniAppHost _miniAppHost;
    private readonly TelegramBotService _telegramBot;
    private readonly TelegramMiniAppSettings _miniAppSettings;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(5) };

    private CancellationTokenSource? _cts;
    private Task? _monitorTask;
    private readonly SemaphoreSlim _startLock = new(1, 1);

    public event Action<string, ConnectionState, string?>? StateChanged;

    public ConnectionState WebSocketState { get; private set; } = ConnectionState.Disconnected;
    public ConnectionState MiniAppState { get; private set; } = ConnectionState.Disconnected;
    public ConnectionState TunnelState { get; private set; } = ConnectionState.Disconnected;
    public ConnectionState TelegramBotState { get; private set; } = ConnectionState.Disconnected;
    public ConnectionState PublicEndpointState { get; private set; } = ConnectionState.Disconnected;

    private Func<TelegramWebAppIdentity, Task<MiniAppStateDto>>? _readState;
    private Func<TelegramWebAppIdentity, MiniAppActionRequest, Task<MiniAppStateDto>>? _executeAction;

    public ConnectionManager(
        CloudflareTunnelService cloudflareTunnel,
        PlayerWebSocketHost webSocketHost,
        TelegramMiniAppHost miniAppHost,
        TelegramBotService telegramBot,
        TelegramMiniAppSettings miniAppSettings)
    {
        _cloudflareTunnel = cloudflareTunnel;
        _webSocketHost = webSocketHost;
        _miniAppHost = miniAppHost;
        _telegramBot = telegramBot;
        _miniAppSettings = miniAppSettings;
    }

    public void SetDelegates(
        Func<TelegramWebAppIdentity, Task<MiniAppStateDto>> readState,
        Func<TelegramWebAppIdentity, MiniAppActionRequest, Task<MiniAppStateDto>> executeAction)
    {
        _readState = readState;
        _executeAction = executeAction;
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        await _startLock.WaitAsync(cancellationToken);
        try
        {
            if (_cts is not null) return;

            _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _monitorTask = Task.Run(() => MonitorLoopAsync(_cts.Token), _cts.Token);

            if (!string.IsNullOrWhiteSpace(_miniAppSettings.PublicUrl) &&
                Uri.TryCreate(_miniAppSettings.PublicUrl, UriKind.Absolute, out var uri) &&
                uri.Scheme == Uri.UriSchemeHttps)
            {
                await StartMiniAppStackAsync(_cts.Token);
            }

            await StartWebSocketAsync(_cts.Token);
        }
        finally
        {
            _startLock.Release();
        }
    }

    private async Task StartMiniAppStackAsync(CancellationToken ct)
    {
        var hostname = new Uri(_miniAppSettings.PublicUrl).Host;
        var tunnelName = "clubdeck-miniapp";

        await SetStateAsync("Tunnel", ConnectionState.Connecting, "Starting Cloudflare tunnel...");
        var tunnelOk = await _cloudflareTunnel.StartAsync(tunnelName, hostname, _miniAppSettings.Port, msg =>
            SetStateAsync("Tunnel", ConnectionState.Connecting, msg));

        if (tunnelOk && !string.IsNullOrWhiteSpace(_cloudflareTunnel.QuickTunnelUrl) &&
            !string.Equals(_cloudflareTunnel.QuickTunnelUrl, _miniAppSettings.PublicUrl, StringComparison.OrdinalIgnoreCase))
        {
            // A quick tunnel publishes a new hostname on every start. Persist it so the Telegram
            // launch button and the next launch use the URL that is actually being served.
            _miniAppSettings.PublicUrl = _cloudflareTunnel.QuickTunnelUrl!;
            try { _miniAppSettings.Save(); } catch { }
            _telegramBot.MiniAppUrl = _miniAppSettings.PublicUrl;
            await SetStateAsync("Tunnel", ConnectionState.Connecting,
                "Quick tunnel URL updated: " + _miniAppSettings.PublicUrl);
        }

        SetStateAsync("Tunnel", tunnelOk ? ConnectionState.Connected : ConnectionState.Failed,
            tunnelOk ? "Tunnel connected" : "Tunnel failed to start");

        if (tunnelOk)
        {
            await SetStateAsync("MiniApp", ConnectionState.Connecting, "Starting Mini App server...");
            try
            {
                await _miniAppHost.StartAsync(_miniAppSettings.Port,
                    initData => _telegramBot.ValidateMiniAppInitData(initData),
                    _readState!,
                    _executeAction!);
                SetStateAsync("MiniApp", ConnectionState.Connected, "Mini App server running");
            }
            catch (Exception ex)
            {
                SetStateAsync("MiniApp", ConnectionState.Failed, "Mini App failed: " + ex.Message);
            }
        }

        if (!string.IsNullOrWhiteSpace(_miniAppSettings.PublicUrl) && _telegramBot.IsRunning)
        {
            await SetStateAsync("PublicEndpoint", ConnectionState.Connecting, "Verifying public endpoint...");
            var ok = await VerifyPublicEndpointAsync(ct);
            SetStateAsync("PublicEndpoint", ok ? ConnectionState.Connected : ConnectionState.Failed,
                ok ? "Public endpoint reachable" : "Public endpoint unreachable");

            if (ok)
            {
                try { await _telegramBot.SetChatMenuButtonAsync(); }
                catch { }
            }
        }
    }

    public async Task StartMiniAppStackIfNeededAsync()
    {
        if (string.IsNullOrWhiteSpace(_miniAppSettings.PublicUrl)) return;
        if (!Uri.TryCreate(_miniAppSettings.PublicUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) return;

        if (TunnelState == ConnectionState.Connected && MiniAppState == ConnectionState.Connected)
        {
            if (_telegramBot.IsRunning)
            {
                try { await _telegramBot.SetChatMenuButtonAsync(); } catch { }
            }
            return;
        }

        await StartMiniAppStackAsync(CancellationToken.None);
    }

    private async Task StartWebSocketAsync(CancellationToken ct)
    {
        SetStateAsync("WebSocket", ConnectionState.Connecting, "Starting WebSocket server...");
        try
        {
            await _webSocketHost.StartAsync(ct);
            await _webSocketHost.VerifyAsync();
            SetStateAsync("WebSocket", _webSocketHost.IsVerified ? ConnectionState.Connected : ConnectionState.Failed,
                _webSocketHost.IsVerified ? "WebSocket verified" : "WebSocket started but not verified");
        }
        catch (Exception ex)
        {
            SetStateAsync("WebSocket", ConnectionState.Failed, "WebSocket failed: " + ex.Message);
        }
    }

    private async Task MonitorLoopAsync(CancellationToken ct)
    {
        var backoff = TimeSpan.FromSeconds(5);
        const int maxBackoffSeconds = 300;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(10), ct);
            }
            catch (OperationCanceledException) { break; }

            if (ct.IsCancellationRequested) break;

            if (!string.IsNullOrWhiteSpace(_miniAppSettings.PublicUrl) &&
                Uri.TryCreate(_miniAppSettings.PublicUrl, UriKind.Absolute, out var uri) &&
                uri.Scheme == Uri.UriSchemeHttps)
            {
                await CheckAndReconnectMiniAppStackAsync(ct);
            }

            await CheckAndReconnectWebSocketAsync(ct);

            if (WebSocketState == ConnectionState.Connected &&
                MiniAppState == ConnectionState.Connected &&
                TunnelState == ConnectionState.Connected)
            {
                backoff = TimeSpan.FromSeconds(5);
            }
            else
            {
                await Task.Delay(backoff, ct);
                backoff = TimeSpan.FromSeconds(Math.Min(backoff.TotalSeconds * 1.5, maxBackoffSeconds));
            }
        }
    }

    private async Task CheckAndReconnectMiniAppStackAsync(CancellationToken ct)
    {
        var hostname = new Uri(_miniAppSettings.PublicUrl).Host;
        var tunnelName = "clubdeck-miniapp";

        if (!_cloudflareTunnel.IsRunning)
        {
            SetStateAsync("Tunnel", ConnectionState.Reconnecting, "Tunnel lost, reconnecting...");
            var ok = await _cloudflareTunnel.StartAsync(tunnelName, hostname, _miniAppSettings.Port);
            if (ok && !string.IsNullOrWhiteSpace(_cloudflareTunnel.QuickTunnelUrl) &&
                !string.Equals(_cloudflareTunnel.QuickTunnelUrl, _miniAppSettings.PublicUrl, StringComparison.OrdinalIgnoreCase))
            {
                _miniAppSettings.PublicUrl = _cloudflareTunnel.QuickTunnelUrl!;
                try { _miniAppSettings.Save(); } catch { }
                _telegramBot.MiniAppUrl = _miniAppSettings.PublicUrl;
            }
            SetStateAsync("Tunnel", ok ? ConnectionState.Connected : ConnectionState.Failed,
                ok ? "Tunnel reconnected" : "Tunnel reconnect failed");
        }

        if (!_miniAppHost.IsRunning)
        {
            SetStateAsync("MiniApp", ConnectionState.Reconnecting, "Mini App server lost, restarting...");
            try
            {
                await _miniAppHost.StartAsync(_miniAppSettings.Port,
                    initData => _telegramBot.ValidateMiniAppInitData(initData),
                    _readState!,
                    _executeAction!);
                SetStateAsync("MiniApp", ConnectionState.Connected, "Mini App server restarted");
            }
            catch (Exception ex)
            {
                SetStateAsync("MiniApp", ConnectionState.Failed, "Mini App restart failed: " + ex.Message);
            }
        }

        if (_cloudflareTunnel.IsRunning && _miniAppHost.IsRunning)
        {
            var ok = await VerifyPublicEndpointAsync(ct);
            SetStateAsync("PublicEndpoint", ok ? ConnectionState.Connected : ConnectionState.Failed,
                ok ? "Public endpoint reachable" : "Public endpoint unreachable");
        }
    }

    private async Task CheckAndReconnectWebSocketAsync(CancellationToken ct)
    {
        if (!_webSocketHost.IsReady)
        {
            SetStateAsync("WebSocket", ConnectionState.Reconnecting, "WebSocket lost, reconnecting...");
            try
            {
                await _webSocketHost.StopAsync();
                await _webSocketHost.StartAsync(ct);
                await _webSocketHost.VerifyAsync();
                SetStateAsync("WebSocket", _webSocketHost.IsVerified ? ConnectionState.Connected : ConnectionState.Failed,
                    _webSocketHost.IsVerified ? "WebSocket reconnected" : "WebSocket restarted but not verified");
            }
            catch (Exception ex)
            {
                SetStateAsync("WebSocket", ConnectionState.Failed, "WebSocket reconnect failed: " + ex.Message);
            }
        }
    }

    private async Task<bool> VerifyPublicEndpointAsync(CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_miniAppSettings.PublicUrl)) return false;

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Head, _miniAppSettings.PublicUrl);
            using var response = await _http.SendAsync(request, ct);
            return response.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    private Task SetStateAsync(string component, ConnectionState state, string? message)
    {
        switch (component)
        {
            case "WebSocket": WebSocketState = state; break;
            case "MiniApp": MiniAppState = state; break;
            case "Tunnel": TunnelState = state; break;
            case "TelegramBot": TelegramBotState = state; break;
            case "PublicEndpoint": PublicEndpointState = state; break;
        }
        StateChanged?.Invoke(component, state, message);
        return Task.CompletedTask;
    }

    public async Task StopAsync()
    {
        _cts?.Cancel();
        if (_monitorTask is not null)
        {
            try { await _monitorTask; } catch { }
            _monitorTask = null;
        }
        _cts?.Dispose();
        _cts = null;

        _cloudflareTunnel.Stop();
        await _miniAppHost.DisposeAsync();
        await _webSocketHost.StopAsync();
    }

    public void Dispose()
    {
        try { StopAsync().GetAwaiter().GetResult(); } catch { }
        _http.Dispose();
        _startLock.Dispose();
    }
}