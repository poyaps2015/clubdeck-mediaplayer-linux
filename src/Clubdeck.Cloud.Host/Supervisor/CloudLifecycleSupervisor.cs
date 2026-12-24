using System.Diagnostics;
using Clubdeck.Cloud.Host.Configuration;
using Clubdeck.Cloud.Host.Logging;
using Clubdeck.Cloud.Host.Player;
using Clubdeck.Cloud.Host.WebSockets;
using Clubdeck.Linux.Core.Bootstrap;
using Clubdeck.Linux.Core.Cdp;
using Clubdeck.Linux.Core.Cdp.Models;
using Clubdeck.Linux.Core.Rooms;
using Clubdeck.Linux.Core.Rooms.Models;
using Microsoft.Extensions.Hosting;

namespace Clubdeck.Cloud.Host.Supervisor;

public sealed record CloudHealthSnapshot(
    string Status,
    string BootstrapStatus,
    bool PulseAudioManaged,
    bool PulseAudioAlive,
    bool XvfbManaged,
    bool XvfbAlive,
    bool ClubdeckManaged,
    bool ClubdeckProcessAlive,
    bool CdpReachable,
    string AuthState,
    string RoomPresence,
    int HallwayRoomCount,
    string PlayerEngine,
    string? SelectedAudioSink,
    bool TelegramBotRunning,
    string TelegramBotStatus,
    int WebSocketClients,
    long UptimeSeconds,
    int TotalProcessRestarts,
    string RecoveryState,
    int PulseAudioRestartCount,
    string PulseAudioRecoveryState,
    int XvfbRestartCount,
    string XvfbRecoveryState,
    int ClubdeckRestartCount,
    string ClubdeckRecoveryState);

/// <summary>
/// Central lifecycle manager for the unified cloud deployment.
/// Coordinates encrypted session bootstrap, isolated PulseAudio, Xvfb, Clubdeck Electron,
/// HeadlessPlayerController, PollingRoomStateTracker, and TelegramBotService.
/// </summary>
public sealed class CloudLifecycleSupervisor : IHostedService, IAsyncDisposable
{
    private const string StateDisabled = "disabled";
    private const string StateStarting = "starting";
    private const string StateSteady = "steady";
    private const string StateRecovered = "recovered";
    private const string StateRecovering = "recovering";
    private const string StateBackoff = "backoff";
    private const string StateRestarting = "restarting";
    private const string StateWaitingDependency = "waiting_dependency";
    private const string StateRestartLimitReached = "restart_limit_reached";
    private const string StateCleanupFailed = "cleanup_failed";
    private const string StateStopped = "stopped";
    private const string StateStopFailed = "stop_failed";

    private readonly CloudHostOptions _options;
    private readonly ClubdeckCdpAdapter _cdp;
    private readonly IRoomManager _roomManager;
    private readonly HeadlessPlayerController _player;
    private readonly UnifiedWebSocketHub _wsHub;
    private readonly IRoomStateTracker _roomTracker;
    private readonly IManagedProcessFactory _processFactory;
    private readonly Func<ManagedProcessKind, IManagedProcessHandle, CancellationToken, Task<bool>>? _readinessProbe;
    private readonly Func<TimeSpan, CancellationToken, Task> _restartDelayAsync;
    private readonly Stopwatch _uptime = Stopwatch.StartNew();
    private readonly object _runtimeSync = new();
    private readonly Dictionary<ManagedProcessKind, ManagedProcessRuntime> _runtimes;

    private FileStream? _instanceLockStream;
    private string? _pulseSocketPath;
    private BootstrapResult _bootstrapResult = new(BootstrapStatus.NoBootstrapProvided, "Not run yet");
    private CancellationTokenSource? _supervisionCts;
    private int _stopping;
    private bool _ready;
    private bool _disposed;

    public BootstrapResult BootstrapResult => _bootstrapResult;
    public bool IsReady => Volatile.Read(ref _ready);
    public IRoomStateTracker RoomTracker => _roomTracker;
    private bool IsStopping => Volatile.Read(ref _stopping) != 0;

    public CloudLifecycleSupervisor(
        CloudHostOptions options,
        ClubdeckCdpAdapter cdp,
        IRoomManager roomManager,
        HeadlessPlayerController player,
        UnifiedWebSocketHub wsHub,
        IManagedProcessFactory? processFactory = null,
        Func<ManagedProcessKind, IManagedProcessHandle, CancellationToken, Task<bool>>? readinessProbe = null,
        Func<TimeSpan, CancellationToken, Task>? restartDelayAsync = null)
    {
        _options = options;
        _cdp = cdp;
        _roomManager = roomManager;
        _player = player;
        _wsHub = wsHub;
        _roomTracker = _roomManager.CreateStateTracker();
        _processFactory = processFactory ?? new SystemManagedProcessFactory();
        _readinessProbe = readinessProbe;
        _restartDelayAsync = restartDelayAsync ?? ((delay, ct) =>
            delay <= TimeSpan.Zero ? Task.CompletedTask : Task.Delay(delay, ct));
        _runtimes = new Dictionary<ManagedProcessKind, ManagedProcessRuntime>
        {
            [ManagedProcessKind.PulseAudio] = new(ManagedProcessKind.PulseAudio, "PulseAudio", options.ManagePulseAudio),
            [ManagedProcessKind.Xvfb] = new(ManagedProcessKind.Xvfb, "Xvfb", options.ManageXvfb),
            [ManagedProcessKind.Clubdeck] = new(ManagedProcessKind.Clubdeck, "Clubdeck", options.ManageClubdeck)
        };

        _roomTracker.StateChanged += (_, e) =>
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await _player.RefreshCoreClubhouseSnapshotAsync(force: true).ConfigureAwait(false);
                }
                catch { }

                await _wsHub.BroadcastTopicAsync("room", "room.status", new
                {
                    presence = e.Current.Presence.ToString(),
                    inRoom = e.Current.IsInRoom,
                    roomTitle = e.Current.RoomTitle,
                    clubName = e.Current.ClubName,
                    onStage = e.Current.IsOnStage,
                    connectionHealth = e.Current.Connection.Health.ToString(),
                    change = e.ChangeSummary
                }).ConfigureAwait(false);

                await _wsHub.BroadcastTopicAsync("state", "state", _player.BuildWebSocketStateSnapshot()).ConfigureAwait(false);
            });
        };

        _player.StateChanged += () =>
        {
            _ = _wsHub.BroadcastTopicAsync("state", "state", _player.BuildWebSocketStateSnapshot());
        };
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        Log("Initializing persistent data directories and permissions...");
        Volatile.Write(ref _stopping, 0);
        _supervisionCts?.Dispose();
        _supervisionCts = new CancellationTokenSource();
        var supervisionToken = _supervisionCts.Token;

        EncryptedSessionBootstrap.EnsureDirectoryMode700(_options.DataRoot);
        EncryptedSessionBootstrap.EnsureDirectoryMode700(_options.ConfigDir);
        EncryptedSessionBootstrap.EnsureDirectoryMode700(_options.ClubdeckProfileDir);
        EncryptedSessionBootstrap.EnsureDirectoryMode700(_options.ShareDir);
        EncryptedSessionBootstrap.EnsureDirectoryMode700(_options.PlayerDataDir);
        Directory.CreateDirectory(_options.LogsDir);
        EncryptedSessionBootstrap.EnsureDirectoryMode700(_options.RuntimeDir);

        AcquireSingleInstanceLock();

        _bootstrapResult = EncryptedSessionBootstrap.TryInitializeVolume(
            clubdeckConfigDir: _options.ClubdeckProfileDir,
            archiveFilePath: _options.BootstrapArchivePath,
            archiveBase64: _options.BootstrapArchiveBase64,
            passphrase: _options.BootstrapPassphrase,
            deleteArchiveFileOnSuccess: true);

        Log($"Session bootstrap: {_bootstrapResult.Status} - {_bootstrapResult.Message}");

        if (_options.ManagePulseAudio)
        {
            await StartManagedProcessAsync(ManagedProcessKind.PulseAudio, cancellationToken).ConfigureAwait(false);
            StartSupervisionMonitor(ManagedProcessKind.PulseAudio, supervisionToken);
        }

        if (_options.ManageXvfb)
        {
            await StartManagedProcessAsync(ManagedProcessKind.Xvfb, cancellationToken).ConfigureAwait(false);
            StartSupervisionMonitor(ManagedProcessKind.Xvfb, supervisionToken);
        }

        if (_options.ManageClubdeck)
        {
            await StartManagedProcessAsync(ManagedProcessKind.Clubdeck, cancellationToken).ConfigureAwait(false);
            StartSupervisionMonitor(ManagedProcessKind.Clubdeck, supervisionToken);
        }

        try
        {
            var sink = _player.SelectPreferredOutputDevice();
            if (sink is not null) Log($"Selected audio output sink: {sink}");
        }
        catch (Exception ex)
        {
            Log($"Audio device selection warning: {ex.Message}");
        }

        _roomTracker.StartTracking(_options.RoomPollInterval);
        _ = _player.RefreshCoreClubhouseSnapshotAsync(force: true, cancellationToken);
        if (_options.AutoStartTelegramBot)
        {
            _ = _player.StartTelegramBotIfConfiguredAsync(Log, cancellationToken);
        }

        Volatile.Write(ref _ready, true);
        Log("CloudLifecycleSupervisor startup sequence complete.");
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        Volatile.Write(ref _stopping, 1);
        Volatile.Write(ref _ready, false);
        Log("Graceful shutdown initiated...");

        var supervisionCts = Interlocked.Exchange(ref _supervisionCts, null);
        try { supervisionCts?.Cancel(); } catch { }

        Task[] monitorTasks;
        lock (_runtimeSync)
        {
            foreach (var runtime in _runtimes.Values)
            {
                try { runtime.AttemptCts?.Cancel(); } catch { }
            }
            monitorTasks = _runtimes.Values
                .Where(r => r.MonitorTask is not null)
                .Select(r => r.MonitorTask!)
                .ToArray();
        }

        bool monitorsTimedOut = false;
        if (monitorTasks.Length > 0)
        {
            try
            {
                // Monitors own recovery/child cleanup. Wait for them to observe cancellation and
                // terminate pending children before explicitly stopping active handles.
                await Task.WhenAll(monitorTasks)
                    .WaitAsync(TimeSpan.FromSeconds(10), cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                monitorsTimedOut = true;
                Log("Warning: timed out waiting for supervision monitors during shutdown; explicitly terminating any tracked handles.");
            }
            catch (OperationCanceledException)
            {
                monitorsTimedOut = true;
                Log("Warning: shutdown wait for supervision monitors was cancelled; explicitly terminating any tracked handles.");
            }
            catch (Exception ex)
            {
                Log($"Warning: supervision monitor shutdown error: {ex.Message}");
            }
        }

        await _player.StopTelegramBotAsync().ConfigureAwait(false);
        await _roomTracker.StopTrackingAsync().ConfigureAwait(false);
        try { _player.Engine.Stop(); } catch { }

        bool allStopped = true;
        allStopped &= await StopRuntimeAsync(ManagedProcessKind.Clubdeck, TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        allStopped &= await StopRuntimeAsync(ManagedProcessKind.Xvfb, TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        allStopped &= await StopRuntimeAsync(ManagedProcessKind.PulseAudio, TimeSpan.FromSeconds(2)).ConfigureAwait(false);

        // Also stop any pending replacement handle that was started during recovery and not
        // transferred to runtime.Handle (e.g. if a monitor timed out or a handle was still pending).
        IManagedProcessHandle?[] pendingHandles;
        ManagedProcessKind[] pendingKinds;
        lock (_runtimeSync)
        {
            var pendingRuntimes = _runtimes.Values.Where(r => r.PendingHandle is not null).ToArray();
            pendingHandles = pendingRuntimes.Select(r => r.PendingHandle!).ToArray();
            pendingKinds = pendingRuntimes.Select(r => r.Kind).ToArray();
            foreach (var runtime in pendingRuntimes) runtime.PendingHandle = null;
        }
        for (var i = 0; i < pendingHandles.Length; i++)
        {
            var runtime = _runtimes[pendingKinds[i]];
            var handle = pendingHandles[i];
            var ok = await StopHandleAsync(handle, runtime.Label, TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            lock (_runtimeSync)
            {
                if (IsStopping && runtime.Enabled)
                    runtime.RecoveryState = ok ? StateStopped : StateStopFailed;
                if (!ok)
                {
                    allStopped = false;
                    // Retain the handle so a later shutdown/diagnostics cannot silently
                    // report success while the replacement or its descendants may be alive.
                    if (runtime.Handle is null) runtime.Handle = handle;
                }
            }
        }

        if (monitorsTimedOut)
        {
            Log("Warning: not all supervision monitors completed before shutdown cleanup; tracked handles were terminated explicitly.");
        }

        lock (_runtimeSync)
        {
            foreach (var runtime in _runtimes.Values)
            {
                runtime.MonitorTask = null;
            }
        }
        supervisionCts?.Dispose();

        if (allStopped)
        {
            ReleaseSingleInstanceLock();
            Log("Graceful shutdown complete.");
        }
        else
        {
            Log("Graceful shutdown finished with errors: at least one managed process could not be confirmed stopped.");
        }
    }

    private void AcquireSingleInstanceLock()
    {
        if (_instanceLockStream is not null) return;
        var lockPath = Path.Combine(_options.PlayerDataDir, "cloud-host.lock");
        try
        {
            _instanceLockStream = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            _instanceLockStream.SetLength(0);
            var pidBytes = System.Text.Encoding.UTF8.GetBytes($"{Environment.ProcessId}\n");
            _instanceLockStream.Write(pidBytes, 0, pidBytes.Length);
            _instanceLockStream.Flush();
        }
        catch (IOException ex)
        {
            throw new InvalidOperationException(
                $"Another Clubdeck.Cloud.Host player instance already holds an exclusive lock on '{lockPath}'.", ex);
        }
    }

    private void ReleaseSingleInstanceLock()
    {
        var stream = Interlocked.Exchange(ref _instanceLockStream, null);
        if (stream is null) return;
        try { stream.Dispose(); } catch { }
    }

    public async Task<CloudHealthSnapshot> GetHealthSnapshotAsync(CancellationToken ct = default)
    {
        var pa = GetRuntimeSnapshot(ManagedProcessKind.PulseAudio);
        var xvfb = GetRuntimeSnapshot(ManagedProcessKind.Xvfb);
        var club = GetRuntimeSnapshot(ManagedProcessKind.Clubdeck);

        var paAlive = pa.Alive;
        var xvfbAlive = xvfb.Alive;
        var cdAlive = club.Alive;

        var cdpReachable = false;
        var authState = ClubdeckAuthState.Unknown;
        var hallCount = 0;

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(2));
            var appStatus = await _cdp.GetApplicationStatusAsync(timeoutCts.Token).ConfigureAwait(false);
            cdpReachable = appStatus.IsReachable;
            authState = appStatus.AuthState;
            hallCount = appStatus.HallwayRoomCount;
        }
        catch { }

        var tracked = _roomTracker.CurrentState;
        var presence = tracked?.Presence ?? RoomPresenceState.Unknown;

        var healthy = IsReady &&
                      cdpReachable &&
                      (!_options.ManagePulseAudio || paAlive) &&
                      (!_options.ManageXvfb || xvfbAlive) &&
                      (!_options.ManageClubdeck || cdAlive);

        var recoveryState = ComputeAggregateRecoveryState(pa.State, xvfb.State, club.State);
        var status = healthy
            ? "ok"
            : recoveryState is StateStopped
                ? "stopped"
                : (IsReady || recoveryState is StateStopFailed or StateCleanupFailed or StateRestartLimitReached)
                    ? "degraded"
                    : "starting";

        return new CloudHealthSnapshot(
            Status: status,
            BootstrapStatus: _bootstrapResult.Status.ToString(),
            PulseAudioManaged: _options.ManagePulseAudio,
            PulseAudioAlive: paAlive,
            XvfbManaged: _options.ManageXvfb,
            XvfbAlive: xvfbAlive,
            ClubdeckManaged: _options.ManageClubdeck,
            ClubdeckProcessAlive: cdAlive,
            CdpReachable: cdpReachable,
            AuthState: authState.ToString(),
            RoomPresence: presence.ToString(),
            HallwayRoomCount: hallCount,
            PlayerEngine: _player.Engine.EngineName,
            SelectedAudioSink: _player.Engine.SelectedOutputDeviceId,
            TelegramBotRunning: _player.IsBotRunning,
            TelegramBotStatus: _player.BotStatus,
            WebSocketClients: _wsHub.ConnectedClients,
            UptimeSeconds: (long)_uptime.Elapsed.TotalSeconds,
            TotalProcessRestarts: pa.Restarts + xvfb.Restarts + club.Restarts,
            RecoveryState: recoveryState,
            PulseAudioRestartCount: pa.Restarts,
            PulseAudioRecoveryState: pa.State,
            XvfbRestartCount: xvfb.Restarts,
            XvfbRecoveryState: xvfb.State,
            ClubdeckRestartCount: club.Restarts,
            ClubdeckRecoveryState: club.State);
    }

    private async Task<IManagedProcessHandle> StartPulseAudioProcessAsync(CancellationToken ct)
    {
        var pulseRuntime = Path.Combine(_options.RuntimeDir, "pulse");
        EncryptedSessionBootstrap.EnsureDirectoryMode700(pulseRuntime);
        _pulseSocketPath = Path.Combine(pulseRuntime, "native");

        // Clean up stale socket and pid files left behind if the container filesystem persisted
        // across docker stop/start or an earlier PulseAudio crash.
        var stalePidFile = Path.Combine(pulseRuntime, "pid");
        try { if (File.Exists(_pulseSocketPath)) File.Delete(_pulseSocketPath); } catch { }
        try { if (File.Exists(stalePidFile)) File.Delete(stalePidFile); } catch { }

        var daemonConfPath = Path.Combine(_options.RuntimeDir, "daemon.conf");
        await File.WriteAllTextAsync(daemonConfPath, """
daemonize = no
fail = yes
high-priority = no
realtime-scheduling = no
enable-shm = no
exit-idle-time = -1
flat-volumes = no
""", ct).ConfigureAwait(false);

        var scriptPaPath = Path.Combine(_options.RuntimeDir, "default.pa");
        await File.WriteAllTextAsync(scriptPaPath, $"""
load-module module-native-protocol-unix auth-anonymous=1 socket={_pulseSocketPath}
load-module module-null-sink sink_name=clubdeck_room_out sink_properties=device.description=ClubdeckRoomOut
load-module module-null-sink sink_name={_options.PreferredAudioSinkName} sink_properties=device.description=ClubdeckPlayer
load-module module-remap-source master={_options.PreferredAudioSinkName}.monitor source_name=clubdeck_player_mic source_properties=device.description=ClubdeckPlayerMic
set-default-sink clubdeck_room_out
set-default-source clubdeck_player_mic
load-module module-always-sink
""", ct).ConfigureAwait(false);

        Environment.SetEnvironmentVariable("PULSE_SERVER", $"unix:{_pulseSocketPath}");

        var psi = new ProcessStartInfo("pulseaudio")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("--daemonize=no");
        psi.ArgumentList.Add("--disallow-exit=yes");
        psi.ArgumentList.Add("--exit-idle-time=-1");
        psi.ArgumentList.Add("-n");
        psi.ArgumentList.Add("-F");
        psi.ArgumentList.Add(scriptPaPath);
        psi.Environment["XDG_RUNTIME_DIR"] = _options.RuntimeDir;
        psi.Environment["PULSE_RUNTIME_PATH"] = pulseRuntime;
        psi.Environment["PULSE_STATE_PATH"] = pulseRuntime;
        psi.Environment["PULSE_CONFIG_PATH"] = _options.RuntimeDir;

        // PulseAudio reads daemon.conf from PULSE_CONFIG_PATH/daemon.conf automatically
        return _processFactory.Start(psi, "PulseAudio", Log);
    }

    private Task<IManagedProcessHandle> StartXvfbProcessAsync(CancellationToken ct)
    {
        var disp = _options.XvfbDisplay;
        var dispNum = disp.TrimStart(':').Split('.')[0];
        var xSocket = $"/tmp/.X11-unix/X{dispNum}";
        var xLock = $"/tmp/.X{dispNum}-lock";

        // Refuse to delete lock/socket if another live Xvfb process already owns this display
        if (File.Exists(xLock))
        {
            try
            {
                if (int.TryParse(File.ReadAllText(xLock).Trim(), out var existingPid) && existingPid > 0)
                {
                    using var existing = Process.GetProcessById(existingPid);
                    if (!existing.HasExited)
                    {
                        throw new InvalidOperationException(
                            $"Xvfb display {disp} is already owned by live PID {existingPid}.");
                    }
                }
            }
            catch (ArgumentException)
            {
                // Process no longer exists -> stale lock file, safe to remove below
            }
        }

        try { if (File.Exists(xSocket)) File.Delete(xSocket); } catch { }
        try { if (File.Exists(xLock)) File.Delete(xLock); } catch { }

        var psi = new ProcessStartInfo("Xvfb")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add(disp);
        psi.ArgumentList.Add("-screen");
        psi.ArgumentList.Add("0");
        psi.ArgumentList.Add(_options.XvfbScreenSpec);
        psi.ArgumentList.Add("-nolisten");
        psi.ArgumentList.Add("tcp");
        psi.ArgumentList.Add("-ac");

        var handle = _processFactory.Start(psi, "Xvfb", Log);
        Environment.SetEnvironmentVariable("DISPLAY", disp);
        return Task.FromResult(handle);
    }

    private static bool IsXvfbDisplayReady(string xSocketPath, string xLockPath, int xvfbPid)
    {
        if (File.Exists(xSocketPath)) return true;

        try
        {
            if (File.Exists(xLockPath))
            {
                var lockText = File.ReadAllText(xLockPath).Trim();
                if (int.TryParse(lockText, out var lockPid) && lockPid == xvfbPid)
                    return true;
            }
        }
        catch { }

        try
        {
            if (File.Exists("/proc/net/unix"))
            {
                var abstractName = "@" + xSocketPath;
                foreach (var line in File.ReadLines("/proc/net/unix"))
                {
                    if (line.Contains(abstractName, StringComparison.Ordinal) ||
                        line.EndsWith(xSocketPath, StringComparison.Ordinal))
                        return true;
                }
            }
        }
        catch { }

        return false;
    }

    private Task<IManagedProcessHandle> StartClubdeckProcessAsync(CancellationToken ct)
    {
        if (!File.Exists(_options.ClubdeckExecutablePath))
            throw new FileNotFoundException("Clubdeck executable not found.", _options.ClubdeckExecutablePath);

        var psi = new ProcessStartInfo(_options.ClubdeckExecutablePath)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(_options.ClubdeckExecutablePath)!
        };

        psi.ArgumentList.Add("--no-sandbox");
        psi.ArgumentList.Add($"--user-data-dir={_options.ClubdeckProfileDir}");
        // CDP must always remain bound to loopback, including after crash recovery.
        psi.ArgumentList.Add("--remote-debugging-address=127.0.0.1");
        psi.ArgumentList.Add($"--remote-debugging-port={_options.CdpPort}");
        psi.ArgumentList.Add("--no-first-run");
        psi.ArgumentList.Add("--no-default-browser-check");

        foreach (var flag in (_options.ClubdeckExtraFlags ?? "")
                     .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            psi.ArgumentList.Add(flag);
        }

        psi.Environment["DISPLAY"] = _options.XvfbDisplay;
        psi.Environment["WAYLAND_DISPLAY"] = "";
        psi.Environment["XDG_SESSION_TYPE"] = "x11";
        psi.Environment["XDG_CONFIG_HOME"] = _options.ConfigDir;
        psi.Environment["XDG_RUNTIME_DIR"] = _options.RuntimeDir;
        // Only clear PULSE_SERVER when supervising our own isolated PulseAudio daemon;
        // otherwise preserve existing PULSE_SERVER (e.g. local Linux / WSLg PulseAudio).
        if (!string.IsNullOrWhiteSpace(_pulseSocketPath))
        {
            psi.Environment["PULSE_SERVER"] = $"unix:{_pulseSocketPath}";
        }

        return Task.FromResult(_processFactory.Start(psi, "Clubdeck", Log));
    }

    private Task<IManagedProcessHandle> StartProcessForKindAsync(ManagedProcessKind kind, CancellationToken ct) => kind switch
    {
        ManagedProcessKind.PulseAudio => StartPulseAudioProcessAsync(ct),
        ManagedProcessKind.Xvfb => StartXvfbProcessAsync(ct),
        ManagedProcessKind.Clubdeck => StartClubdeckProcessAsync(ct),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    private async Task StartManagedProcessAsync(ManagedProcessKind kind, CancellationToken ct)
    {
        var runtime = _runtimes[kind];
        IManagedProcessHandle? handle = null;
        try
        {
            handle = await StartProcessForKindAsync(kind, ct).ConfigureAwait(false);
            lock (_runtimeSync)
            {
                runtime.PendingHandle = handle;
            }

            var timeout = GetReadyTimeout(kind);
            var ready = await WaitForProcessReadyAsync(kind, handle, timeout, ct).ConfigureAwait(false);
            if (!ready)
            {
                if (_readinessProbe is null && kind == ManagedProcessKind.Clubdeck)
                {
                    // Preserve existing startup tolerance: if Clubdeck is alive but CDP is slow,
                    // keep the process running and report via health instead of failing startup.
                    Log($"Warning: Clubdeck process is running (PID {handle.Id}), but CDP did not respond within {timeout.TotalSeconds:0.###}s.");
                }
                else
                {
                    throw new TimeoutException($"Managed {runtime.Label} did not become ready within its startup timeout.");
                }
            }
            else
            {
                LogReady(kind, handle);
            }

            lock (_runtimeSync)
            {
                runtime.Handle = handle;
                runtime.PendingHandle = null;
                runtime.RecoveryState = StateSteady;
            }
        }
        catch
        {
            if (handle is not null)
            {
                var stopped = await StopHandleAsync(handle, runtime.Label, TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                if (!stopped)
                {
                    Log($"ERROR: Failed to terminate {runtime.Label} (PID {handle.Id}) after startup failure.");
                }
                lock (_runtimeSync)
                {
                    if (ReferenceEquals(runtime.PendingHandle, handle)) runtime.PendingHandle = null;
                }
            }
            throw;
        }
    }

    private void StartSupervisionMonitor(ManagedProcessKind kind, CancellationToken supervisionToken)
    {
        var runtime = _runtimes[kind];
        var monitorTask = Task.Run(() => SuperviseRuntimeAsync(runtime, supervisionToken), CancellationToken.None);
        lock (_runtimeSync)
        {
            runtime.MonitorTask = monitorTask;
        }
    }

    private async Task SuperviseRuntimeAsync(ManagedProcessRuntime runtime, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && !IsStopping)
        {
            IManagedProcessHandle? handle;
            lock (_runtimeSync) handle = runtime.Handle;
            if (handle is null)
            {
                try { await Task.Delay(25, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
                continue;
            }

            try
            {
                await handle.WaitForExitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                if (ct.IsCancellationRequested || IsStopping) return;
                Log($"Managed {runtime.Label} wait error: {ex.Message}");
            }

            if (ct.IsCancellationRequested || IsStopping) return;

            bool dependencyTriggered;
            lock (_runtimeSync)
            {
                if (ReferenceEquals(runtime.Handle, handle)) runtime.Handle = null;
                dependencyTriggered = runtime.DependencyRestartPending;
                runtime.DependencyRestartPending = false;
                runtime.RecoveryState = StateRecovering;
            }

            var exitCode = SafeExitCode(handle);
            Log($"Managed {runtime.Label} (PID {handle.Id}) exited unexpectedly with code {exitCode}. Starting recovery...");

            // Even after the parent has exited, descendants may remain in its process group.
            // Always run tree/group cleanup before considering whether to start a replacement.
            var cleanupOk = await CleanupExitedHandleAsync(runtime, handle).ConfigureAwait(false);
            if (!cleanupOk)
            {
                lock (_runtimeSync)
                {
                    // Keep the track handle so a later shutdown retries termination and cannot
                    // report success while descendants may still be alive.
                    if (runtime.Handle is null) runtime.Handle = handle;
                    runtime.RecoveryState = StateCleanupFailed;
                }
                Log($"ERROR: Managed {runtime.Label} descendant cleanup could not be confirmed; automatic restart aborted for safety.");
                return;
            }

            if (runtime.Kind == ManagedProcessKind.Xvfb)
            {
                await InvalidateDependentsAsync(ManagedProcessKind.Xvfb, ct).ConfigureAwait(false);
            }

            var recovered = await RecoverRuntimeAsync(runtime, chargeBudget: !dependencyTriggered, ct).ConfigureAwait(false);
            if (!recovered)
            {
                return;
            }
        }
    }

    private async Task<bool> CleanupExitedHandleAsync(ManagedProcessRuntime runtime, IManagedProcessHandle handle)
    {
        bool confirmed;
        try
        {
            confirmed = await handle.TerminateTreeAsync(TimeSpan.FromMilliseconds(250), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log($"ERROR: cleanup after unexpected {runtime.Label} (PID {handle.Id}) exit failed: {ex.Message}");
            confirmed = false;
        }

        if (!confirmed)
        {
            Log($"ERROR: leftover descendants of {runtime.Label} (PID {handle.Id}) could not be confirmed terminated.");
            return false;
        }

        try { handle.Dispose(); } catch { }
        return true;
    }

    private async Task InvalidateDependentsAsync(ManagedProcessKind failedKind, CancellationToken ct)
    {
        if (failedKind != ManagedProcessKind.Xvfb) return;
        var dep = _runtimes[ManagedProcessKind.Clubdeck];
        if (!dep.Enabled) return;

        IManagedProcessHandle? active = null;
        CancellationTokenSource? attemptCts = null;
        lock (_runtimeSync)
        {
            if (IsStopping) return;
            dep.DependencyRestartPending = true;
            active = dep.Handle;
            if (active is not null && SafeHasExited(active)) active = null;
            attemptCts = dep.AttemptCts;
            if (active is not null || attemptCts is not null || dep.PendingHandle is not null)
            {
                dep.RecoveryState = StateWaitingDependency;
                Log($"Dependency Xvfb failure: stopping Clubdeck ({(active is not null ? $"PID {active.Id}" : "pending recovery")}) until Xvfb is ready again.");
            }
        }

        try { attemptCts?.Cancel(); } catch { }

        if (active is not null)
        {
            bool terminated;
            try
            {
                terminated = await active.TerminateTreeAsync(TimeSpan.FromSeconds(3), CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log($"ERROR: failed to terminate dependent Clubdeck (PID {active.Id}) after Xvfb failure: {ex.Message}");
                terminated = false;
            }
            if (!terminated)
            {
                Log($"ERROR: dependent Clubdeck (PID {active.Id}) termination after Xvfb failure could not be confirmed.");
            }
            // The Clubdeck monitor observes the exit and performs final cleanup/disposal.
        }
    }

    private bool AreDependenciesReady(ManagedProcessKind kind)
    {
        if (kind != ManagedProcessKind.Clubdeck) return true;
        var xvfb = _runtimes[ManagedProcessKind.Xvfb];
        if (!xvfb.Enabled) return true;
        lock (_runtimeSync)
        {
            return xvfb.Handle is not null &&
                   !SafeHasExited(xvfb.Handle) &&
                   xvfb.RecoveryState is StateSteady or StateRecovered;
        }
    }

    private async Task<bool> RecoverRuntimeAsync(ManagedProcessRuntime runtime, bool chargeBudget, CancellationToken ct)
    {
        var maxRestarts = Math.Max(0, _options.ManagedProcessMaxRestarts);
        var freeRestart = !chargeBudget;
        var waitingLogged = false;

        while (!ct.IsCancellationRequested && !IsStopping)
        {
            lock (_runtimeSync)
            {
                if (runtime.DependencyRestartPending)
                {
                    runtime.DependencyRestartPending = false;
                    freeRestart = true;
                }
            }

            if (!AreDependenciesReady(runtime.Kind))
            {
                if (!waitingLogged)
                {
                    Log($"Managed {runtime.Label} recovery waiting for dependency readiness...");
                    waitingLogged = true;
                }
                lock (_runtimeSync) runtime.RecoveryState = StateWaitingDependency;
                try { await Task.Delay(25, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return false; }
                continue;
            }
            waitingLogged = false;

            int delayAttempt;
            lock (_runtimeSync)
            {
                if (!freeRestart && runtime.RestartCount >= maxRestarts)
                {
                    runtime.RecoveryState = StateRestartLimitReached;
                    Log($"Managed {runtime.Label} restart limit reached ({maxRestarts}); automatic recovery stopped.");
                    return false;
                }
                delayAttempt = runtime.RestartCount + 1;
                runtime.RecoveryState = StateBackoff;
            }

            var delay = ComputeRestartDelay(delayAttempt);
            Log($"Managed {runtime.Label} restarting in {delay.TotalMilliseconds:0} ms ({(freeRestart ? "dependency-coordinated restart" : $"attempt {delayAttempt}/{maxRestarts}")})...");

            using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            lock (_runtimeSync) runtime.AttemptCts = attemptCts;

            IManagedProcessHandle? newHandle = null;
            int chargedAttempt = 0;
            try
            {
                await _restartDelayAsync(delay, attemptCts.Token).ConfigureAwait(false);
                if (ct.IsCancellationRequested || IsStopping) return false;

                if (!AreDependenciesReady(runtime.Kind))
                {
                    lock (_runtimeSync) runtime.RecoveryState = StateWaitingDependency;
                    waitingLogged = false;
                    continue;
                }

                lock (_runtimeSync)
                {
                    if (runtime.DependencyRestartPending)
                    {
                        runtime.DependencyRestartPending = false;
                        freeRestart = true;
                    }

                    if (!freeRestart)
                    {
                        if (runtime.RestartCount >= maxRestarts)
                        {
                            runtime.RecoveryState = StateRestartLimitReached;
                            Log($"Managed {runtime.Label} restart limit reached ({maxRestarts}); automatic recovery stopped.");
                            return false;
                        }
                        runtime.RestartCount++;
                        chargedAttempt = runtime.RestartCount;
                    }
                    runtime.RecoveryState = StateRestarting;
                }

                Log(chargedAttempt > 0
                    ? $"Managed {runtime.Label} starting replacement (restart attempt {chargedAttempt}/{maxRestarts})..."
                    : $"Managed {runtime.Label} starting dependency-coordinated replacement (restart budget not consumed)...");

                newHandle = await StartProcessForKindAsync(runtime.Kind, attemptCts.Token).ConfigureAwait(false);
                lock (_runtimeSync) runtime.PendingHandle = newHandle;

                if (ct.IsCancellationRequested || IsStopping)
                    throw new OperationCanceledException(attemptCts.Token);

                if (!AreDependenciesReady(runtime.Kind))
                {
                    var stopped = await StopHandleAsync(newHandle, runtime.Label, TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                    if (!stopped)
                    {
                        lock (_runtimeSync) runtime.RecoveryState = StateCleanupFailed;
                        return false;
                    }
                    lock (_runtimeSync)
                    {
                        runtime.PendingHandle = null;
                        if (chargedAttempt > 0 && runtime.RestartCount == chargedAttempt)
                            runtime.RestartCount = Math.Max(0, runtime.RestartCount - 1);
                        runtime.RecoveryState = StateWaitingDependency;
                    }
                    newHandle = null;
                    freeRestart = true;
                    waitingLogged = false;
                    continue;
                }

                var timeout = GetReadyTimeout(runtime.Kind);
                var ready = await WaitForProcessReadyAsync(runtime.Kind, newHandle, timeout, attemptCts.Token).ConfigureAwait(false);
                if (!ready)
                    throw new TimeoutException($"Managed {runtime.Label} did not become ready within {timeout.TotalSeconds:0.###}s after restart attempt.");

                if (ct.IsCancellationRequested || IsStopping)
                    throw new OperationCanceledException(attemptCts.Token);

                if (!AreDependenciesReady(runtime.Kind))
                {
                    var stopped = await StopHandleAsync(newHandle, runtime.Label, TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                    if (!stopped)
                    {
                        lock (_runtimeSync) runtime.RecoveryState = StateCleanupFailed;
                        return false;
                    }
                    lock (_runtimeSync)
                    {
                        runtime.PendingHandle = null;
                        if (chargedAttempt > 0 && runtime.RestartCount == chargedAttempt)
                            runtime.RestartCount = Math.Max(0, runtime.RestartCount - 1);
                        runtime.RecoveryState = StateWaitingDependency;
                    }
                    newHandle = null;
                    freeRestart = true;
                    waitingLogged = false;
                    continue;
                }

                var readyHandle = newHandle;
                lock (_runtimeSync)
                {
                    runtime.Handle = readyHandle;
                    runtime.PendingHandle = null;
                    runtime.RecoveryState = StateRecovered;
                }
                newHandle = null;

                LogReady(runtime.Kind, readyHandle);
                if (runtime.Kind == ManagedProcessKind.PulseAudio)
                {
                    try
                    {
                        var sink = _player.ReinitializeAudioAfterPulseAudioRecovery();
                        Log(sink is null
                            ? "PulseAudio recovered, but preferred audio sink was not available for engine reconnection."
                            : $"PulseAudio recovered; playback engine reconnected to sink '{sink}'.");
                    }
                    catch (Exception ex)
                    {
                        Log($"Warning: playback engine re-initialization after PulseAudio recovery failed: {ex.Message}");
                    }
                }

                Log($"Managed {runtime.Label} recovered (PID {readyHandle.Id}){(chargedAttempt > 0 ? $" after restart attempt {chargedAttempt}/{maxRestarts}" : " via dependency-coordinated restart")}.");
                ScheduleRecoveredToSteady(runtime, readyHandle, ct);
                return true;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && !IsStopping)
            {
                // Cancelled by a dependency failure rather than shutdown. Stop any pending
                // replacement, refund a charged budget slot, and wait for dependencies.
                if (newHandle is not null)
                {
                    var stopped = await StopHandleAsync(newHandle, runtime.Label, TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                    if (!stopped)
                    {
                        lock (_runtimeSync) runtime.RecoveryState = StateCleanupFailed;
                        return false;
                    }
                    lock (_runtimeSync) runtime.PendingHandle = null;
                }
                lock (_runtimeSync)
                {
                    if (chargedAttempt > 0 && runtime.RestartCount == chargedAttempt)
                        runtime.RestartCount = Math.Max(0, runtime.RestartCount - 1);
                    if (runtime.DependencyRestartPending)
                    {
                        runtime.DependencyRestartPending = false;
                        freeRestart = true;
                    }
                    runtime.RecoveryState = StateWaitingDependency;
                }
                waitingLogged = false;
                continue;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested || IsStopping)
            {
                if (newHandle is not null)
                {
                    var stopped = await StopHandleAsync(newHandle, runtime.Label, TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                    if (stopped)
                    {
                        lock (_runtimeSync)
                        {
                            if (ReferenceEquals(runtime.PendingHandle, newHandle)) runtime.PendingHandle = null;
                        }
                    }
                    else
                    {
                        // Leave PendingHandle tracked so StopAsync retries termination and
                        // cannot report a clean shutdown while the child may still be alive.
                        Log($"ERROR: Failed to terminate pending {runtime.Label} (PID {newHandle.Id}) during shutdown.");
                    }
                }
                return false;
            }
            catch (Exception ex)
            {
                Log($"Recovery attempt for {runtime.Label} failed: {ex.Message}");
                if (newHandle is not null)
                {
                    var stopped = await StopHandleAsync(newHandle, runtime.Label, TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                    if (stopped)
                    {
                        lock (_runtimeSync)
                        {
                            if (ReferenceEquals(runtime.PendingHandle, newHandle)) runtime.PendingHandle = null;
                        }
                    }
                    else
                    {
                        // Leave PendingHandle tracked so shutdown can retry cleanup and cannot
                        // claim success while the unready child may still be alive.
                        lock (_runtimeSync) runtime.RecoveryState = StateCleanupFailed;
                        Log($"ERROR: Failed to terminate unready {runtime.Label} (PID {newHandle.Id}); automatic recovery stopped.");
                        return false;
                    }
                }

                if (!AreDependenciesReady(runtime.Kind))
                {
                    lock (_runtimeSync)
                    {
                        if (chargedAttempt > 0 && runtime.RestartCount == chargedAttempt)
                            runtime.RestartCount = Math.Max(0, runtime.RestartCount - 1);
                        runtime.RecoveryState = StateWaitingDependency;
                    }
                    freeRestart = true;
                    waitingLogged = false;
                    continue;
                }

                if (chargedAttempt == 0) freeRestart = false;
                // Loop continues with bounded remaining budget/backoff.
            }
            finally
            {
                lock (_runtimeSync)
                {
                    if (ReferenceEquals(runtime.AttemptCts, attemptCts)) runtime.AttemptCts = null;
                }
            }
        }

        return false;
    }

    private void ScheduleRecoveredToSteady(ManagedProcessRuntime runtime, IManagedProcessHandle handle, CancellationToken ct)
    {
        var duration = _options.ManagedProcessRecoveredStateDuration;
        if (duration <= TimeSpan.Zero)
        {
            lock (_runtimeSync)
            {
                if (ReferenceEquals(runtime.Handle, handle) && runtime.RecoveryState == StateRecovered)
                    runtime.RecoveryState = StateSteady;
            }
            return;
        }

        _ = Task.Run(async () =>
        {
            try { await Task.Delay(duration, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            catch { return; }

            lock (_runtimeSync)
            {
                if (ReferenceEquals(runtime.Handle, handle) && runtime.RecoveryState == StateRecovered)
                    runtime.RecoveryState = StateSteady;
            }
        }, CancellationToken.None);
    }

    private TimeSpan GetReadyTimeout(ManagedProcessKind kind) => kind switch
    {
        ManagedProcessKind.PulseAudio => _options.ManagedProcessPulseAudioReadyTimeout,
        ManagedProcessKind.Xvfb => _options.ManagedProcessXvfbReadyTimeout,
        ManagedProcessKind.Clubdeck => _options.ManagedProcessClubdeckReadyTimeout,
        _ => TimeSpan.FromSeconds(10)
    };

    private async Task<bool> WaitForProcessReadyAsync(ManagedProcessKind kind, IManagedProcessHandle handle, TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            if (SafeHasExited(handle))
            {
                var label = _runtimes[kind].Label;
                throw new InvalidOperationException($"Managed {label} exited prematurely with code {SafeExitCode(handle)}.");
            }

            if (await EvaluateProcessReadyAsync(kind, handle, ct).ConfigureAwait(false))
                return true;

            await Task.Delay(50, ct).ConfigureAwait(false);
        }

        return false;
    }

    private async Task<bool> EvaluateProcessReadyAsync(ManagedProcessKind kind, IManagedProcessHandle handle, CancellationToken ct)
    {
        if (_readinessProbe is not null)
            return await _readinessProbe(kind, handle, ct).ConfigureAwait(false);

        switch (kind)
        {
            case ManagedProcessKind.PulseAudio:
                return _pulseSocketPath is not null && File.Exists(_pulseSocketPath);
            case ManagedProcessKind.Xvfb:
            {
                var dispNum = _options.XvfbDisplay.TrimStart(':').Split('.')[0];
                return IsXvfbDisplayReady($"/tmp/.X11-unix/X{dispNum}", $"/tmp/.X{dispNum}-lock", handle.Id);
            }
            case ManagedProcessKind.Clubdeck:
                return await IsCdpReachableAsync(ct).ConfigureAwait(false);
            default:
                return false;
        }
    }

    private async Task<bool> IsCdpReachableAsync(CancellationToken ct)
    {
        try
        {
            var status = await _cdp.GetApplicationStatusAsync(ct).ConfigureAwait(false);
            return status.IsReachable;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    private void LogReady(ManagedProcessKind kind, IManagedProcessHandle handle)
    {
        switch (kind)
        {
            case ManagedProcessKind.PulseAudio:
                Log($"Managed PulseAudio ready at unix:{_pulseSocketPath}");
                break;
            case ManagedProcessKind.Xvfb:
                Log($"Managed Xvfb ready on DISPLAY={_options.XvfbDisplay} ({_options.XvfbScreenSpec})");
                break;
            case ManagedProcessKind.Clubdeck:
                Log($"Managed Clubdeck CDP online at 127.0.0.1:{_options.CdpPort} (PID {handle.Id})");
                break;
        }
    }

    private TimeSpan ComputeRestartDelay(int attempt)
    {
        var baseMs = Math.Max(0, _options.ManagedProcessRestartBaseDelay.TotalMilliseconds);
        var maxMs = Math.Max(0, _options.ManagedProcessRestartMaxDelay.TotalMilliseconds);
        var multiplier = _options.ManagedProcessRestartBackoffMultiplier;
        if (double.IsNaN(multiplier) || double.IsInfinity(multiplier) || multiplier < 1.0)
            multiplier = 2.0;

        var exponent = Math.Max(0, attempt - 1);
        double delayMs;
        try
        {
            delayMs = baseMs * Math.Pow(multiplier, exponent);
        }
        catch
        {
            delayMs = maxMs;
        }
        if (double.IsNaN(delayMs) || double.IsInfinity(delayMs) || delayMs > maxMs)
            delayMs = maxMs;

        return TimeSpan.FromMilliseconds(Math.Max(0, delayMs));
    }

    private async Task<bool> StopRuntimeAsync(ManagedProcessKind kind, TimeSpan timeout)
    {
        var runtime = _runtimes[kind];
        IManagedProcessHandle? handle;
        lock (_runtimeSync)
        {
            handle = runtime.Handle;
            runtime.Handle = null;
            if (runtime.Enabled && runtime.RecoveryState is not (StateStopFailed or StateCleanupFailed))
                runtime.RecoveryState = StateStopped;
        }

        if (handle is null)
        {
            lock (_runtimeSync)
            {
                if (runtime.Enabled && runtime.RecoveryState is StateStopFailed or StateCleanupFailed)
                    return false;
            }
            return true;
        }

        var confirmed = await StopHandleAsync(handle, runtime.Label, timeout).ConfigureAwait(false);
        lock (_runtimeSync)
        {
            if (!confirmed)
            {
                runtime.Handle = handle;
                if (runtime.Enabled) runtime.RecoveryState = StateStopFailed;
            }
            else if (runtime.Enabled)
            {
                runtime.RecoveryState = StateStopped;
            }
        }
        return confirmed;
    }

    private async Task<bool> StopHandleAsync(IManagedProcessHandle? handle, string label, TimeSpan timeout)
    {
        if (handle is null) return true;
        bool confirmed;
        try
        {
            confirmed = await handle.TerminateTreeAsync(timeout, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log($"ERROR: Failed to terminate {label} (PID {handle.Id}): {ex.Message}");
            confirmed = false;
        }

        if (!confirmed)
        {
            Log($"ERROR: {label} (PID {handle.Id}) termination could not be confirmed; process or descendants may still be alive.");
            return false;
        }

        try { handle.Dispose(); } catch { }
        return true;
    }

    private RuntimeSnapshot GetRuntimeSnapshot(ManagedProcessKind kind)
    {
        lock (_runtimeSync)
        {
            var runtime = _runtimes[kind];
            var alive = runtime.Handle is not null && !SafeHasExited(runtime.Handle);
            return new RuntimeSnapshot(alive, runtime.RestartCount, runtime.RecoveryState);
        }
    }

    private string ComputeAggregateRecoveryState(string pulse, string xvfb, string clubdeck)
    {
        var pairs = new[]
        {
            (_runtimes[ManagedProcessKind.PulseAudio], pulse),
            (_runtimes[ManagedProcessKind.Xvfb], xvfb),
            (_runtimes[ManagedProcessKind.Clubdeck], clubdeck)
        };
        var enabledStates = pairs.Where(p => p.Item1.Enabled).Select(p => p.Item2).ToArray();

        if (enabledStates.Length == 0)
            return IsStopping ? StateStopped : StateDisabled;

        if (IsStopping)
        {
            if (enabledStates.Any(s => s == StateStopFailed)) return StateStopFailed;
            if (enabledStates.Any(s => s == StateCleanupFailed)) return StateCleanupFailed;
            return StateStopped;
        }

        if (enabledStates.Any(s => s == StateCleanupFailed)) return StateCleanupFailed;
        if (enabledStates.Any(s => s == StateRestartLimitReached)) return StateRestartLimitReached;
        if (enabledStates.Any(s => s is StateRecovering or StateBackoff or StateRestarting)) return StateRecovering;
        if (enabledStates.Any(s => s == StateWaitingDependency)) return StateWaitingDependency;
        if (enabledStates.Any(s => s == StateRecovered)) return StateRecovered;
        if (enabledStates.All(s => s == StateSteady)) return StateSteady;
        return StateSteady;
    }

    private static bool SafeHasExited(IManagedProcessHandle handle)
    {
        try { return handle.HasExited; }
        catch { return true; }
    }

    private static int SafeExitCode(IManagedProcessHandle handle)
    {
        try { return handle.ExitCode; }
        catch { return -1; }
    }

    private readonly record struct RuntimeSnapshot(bool Alive, int Restarts, string State);

    private sealed class ManagedProcessRuntime
    {
        public ManagedProcessRuntime(ManagedProcessKind kind, string label, bool enabled)
        {
            Kind = kind;
            Label = label;
            Enabled = enabled;
            RecoveryState = enabled ? StateStarting : StateDisabled;
        }

        public ManagedProcessKind Kind { get; }
        public string Label { get; }
        public bool Enabled { get; }
        public IManagedProcessHandle? Handle;
        public IManagedProcessHandle? PendingHandle;
        public int RestartCount;
        public string RecoveryState;
        public Task? MonitorTask;
        public CancellationTokenSource? AttemptCts;
        public bool DependencyRestartPending;
    }

    private void Log(string message)
    {
        var safe = SecretRedactor.Sanitize(message);
        var line = $"{DateTimeOffset.UtcNow:O} [Supervisor] {safe}";
        Console.WriteLine(line);
        try
        {
            if (Directory.Exists(_options.LogsDir))
            {
                File.AppendAllText(Path.Combine(_options.LogsDir, "cloud-host.log"), line + Environment.NewLine);
            }
        }
        catch { }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await StopAsync(CancellationToken.None).ConfigureAwait(false);
        await _roomTracker.DisposeAsync().ConfigureAwait(false);
    }
}
