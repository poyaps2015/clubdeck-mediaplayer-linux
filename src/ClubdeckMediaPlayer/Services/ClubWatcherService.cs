using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
#if !CDMP_LINUX
using System.Windows;
#endif
using ClubdeckMediaPlayer.Models;

namespace ClubdeckMediaPlayer.Services;

/// <summary>
/// Controls Clubdeck through Chromium's remote-debugging port (Clubdeck must be started with
/// --remote-debugging-port=9222; the /launch command does that). Windows UI Automation cannot see
/// inside Clubdeck's web content, so the page itself is read and clicked through the debugger.
/// </summary>
public sealed class ClubWatcherService : IDisposable
{
    public const int DebugPort = 9222;
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(3) };

    /// <summary>CDP debugging port used by this watcher instance (defaults to 9222).</summary>
    public int CdpPort { get; }

    public ClubWatcherService(int cdpPort = DebugPort)
    {
        if (cdpPort is <= 0 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(cdpPort), "CDP port must be between 1 and 65535.");
        CdpPort = cdpPort;
    }

    private CancellationTokenSource? _cts;
    private Task? _loop;
    private CancellationTokenSource? _roomWorkflowCts;
    private Task? _roomWorkflowTask;
    private string _roomWorkflowStatus = "Idle";
    private bool _roomWorkflowRunning;
    private int _roomWorkflowGeneration;
    private bool _roomWorkflowFromPing;
    private readonly object _roomWorkflowSync = new();

    private CancellationTokenSource? _pingMonitorCts;
    private Task? _pingMonitorTask;
    private string _pingMonitorStatus = "Stopped";
    private bool _pingMonitorRunning;
    private int _pingMonitorGeneration;

    private CancellationTokenSource? _processWatchCts;
    private Task? _processWatchTask;

    // Activity ids that were already acted on, persisted across page reloads and Player restarts.
    // Clubdeck keeps old activities labelled "happening now"; without this, a panel refresh or a
    // restart can replay the same Ping into a dead room.
    private readonly object _handledPingSync = new();
    private Dictionary<string, DateTimeOffset> _handledPings = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _announcedReplays = new(StringComparer.OrdinalIgnoreCase);
    private static string HandledPingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ClubdeckMediaPlayer", "handled-pings.json");

    /// <summary>Raised for every new notification row the monitor reads, including ignored ones.</summary>
    public event Action<PingObservation>? PingObserved;

    /// <summary>Raised after the monitor decides what to do with an eligible Ping.</summary>
    public event Action<PingOutcome>? PingOutcomeReported;

    /// <summary>Raised whenever the Ping monitor status text changes.</summary>
    public event Action<string>? MonitorStatusChanged;

    /// <summary>Raised whenever the room workflow status text changes.</summary>
    public event Action<string>? RoomStatusChanged;

    public bool IsRunning => _loop is { IsCompleted: false };
    public bool IsRoomWorkflowRunning => Volatile.Read(ref _roomWorkflowRunning);
    public string RoomWorkflowStatus => Volatile.Read(ref _roomWorkflowStatus);
    public bool IsPingMonitorRunning => Volatile.Read(ref _pingMonitorRunning);
    private int _pingReconnects;
    private string _pingLastDrop = "";
    public string PingMonitorStatus => Volatile.Read(ref _pingMonitorStatus) +
        (Volatile.Read(ref _pingReconnects) > 0
            ? $"\nQuiet reconnects since start: {Volatile.Read(ref _pingReconnects)}. Last: {Volatile.Read(ref _pingLastDrop)}"
            : "");
    public string ClubName { get; private set; } = "";
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(5);
    public TimeSpan RoomLoadDelay { get; set; } = TimeSpan.FromSeconds(5);
    public TimeSpan RoomPause { get; set; } = TimeSpan.FromMinutes(30);

    public void Start(string clubName, Action<string> notify, Action<string, string>? onFile = null)
    {
        Stop();
        ClubName = clubName.Trim();
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        var club = ClubName;
        _loop = Task.Run(() => LoopAsync(club, notify, onFile, token));
    }

    public void Stop()
    {
        _cts?.Cancel();
        _cts = null;
        _loop = null;
    }

    private async Task LoopAsync(string club, Action<string> notify, Action<string, string>? onFile, CancellationToken ct)
    {
        var baseline = new List<string>();
        var firstScan = true;
        var warned = false;
        var pauseUntil = DateTime.MinValue;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (DateTime.UtcNow < pauseUntil)
                {
                    await Task.Delay(PollInterval, ct);
                    continue;
                }
                var wsUrl = await FindPageAsync(ct);
                if (wsUrl is null)
                {
                    if (!warned) notify("Cannot reach Clubdeck on debug port " + CdpPort + ". Close Clubdeck completely and send /launch to start it in debug mode.");
                    warned = true;
                }
                else
                {
                    warned = false;
                    using var cdp = await CdpSession.ConnectAsync(wsUrl, ct);
                    if (firstScan)
                    {
                        firstScan = false;
                        var existing = (await ScanRoomsAsync(cdp, club, baseline, false, ct)).Keys;
                        if (club.Trim().Length < 4) baseline.AddRange(existing);
                        notify(existing.Count == 0
                            ? "Watching. No element matches the club name right now."
                            : $"Watching. {existing.Count} element(s) match right now" +
                              (baseline.Count > 0 ? " (ignored as normal UI, because the name is very short)" : "") + ":\n" +
                              string.Join("\n", existing.Take(5).Select(k => "• " + (k.Length > 80 ? k[..80] : k))));
                    }

                    var scan = await ScanRoomsAsync(cdp, club, baseline, true, ct);
                    if (scan.Next is { } next)
                    {
                        notify($"Room from \"{club}\" detected. Joining...");
                        // DOM click on the marked Join button (no coordinates needed). If the room does not open, a real mouse click is tried later.
                        try { await cdp.EvalAsync(ClickMarkedScript, ct); }
                        catch (Exception ex) when (ex is not OperationCanceledException) { /* the page may drop the connection while joining; carry on */ }
                        pauseUntil = DateTime.UtcNow + RoomPause;
                        await Task.Delay(RoomLoadDelay, ct);

                        // Clubdeck may reload the page or open the room in another window, so every page target is searched.
                        var label = await RaiseHandAnywhereAsync(club, ct);
                        if (label is null)
                        {
                            notify("Clicked Join, but no raise-hand button was found on any Clubdeck page. Sending a dump of all pages...");
                            try { onFile?.Invoke(SaveDump(await DumpAllAsync(ct)), "Clubdeck dump of all pages after joining"); }
                            catch (Exception ex) { notify("Dump failed: " + ex.Message); }
                        }
                        else
                        {
                            notify($"✋ Hand raised (button: {label}). Waiting for the host to bring you up. Watching is paused for {(int)RoomPause.TotalMinutes} minutes; send /watch to re-arm sooner.");
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex) { notify("Club watcher error: " + ex.Message); }

            try { await Task.Delay(PollInterval, ct); }
            catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>
    /// Starts the always-on Clubhouse notification watcher. Only fresh, active Ping notifications
    /// from explicitly allowlisted Clubhouse display names can trigger a room workflow. Existing and
    /// missed notifications are treated as the startup baseline and are never replayed.
    /// </summary>
    public void StartPingMonitor(IEnumerable<string> allowedDisplayNames, Action<string> notify,
        Action<string, string>? onFile = null, TimeSpan? pollInterval = null)
    {
        var allowed = allowedDisplayNames
            .Select(ClubPingSettings.NormalizeDisplayName)
            .Where(ClubPingSettings.IsValidDisplayName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (allowed.Count == 0)
            throw new InvalidOperationException("Add at least one allowed Clubhouse display name before starting the Ping monitor.");
        // Do not synchronously block the WPF UI waiting for the debugger port. The background
        // monitor reports a missing port and retries until Clubdeck is launched in debug mode.

        StopPingMonitor();
        LoadHandledPings();
        _pingMonitorCts = new CancellationTokenSource();
        var token = _pingMonitorCts.Token;
        var generation = Interlocked.Increment(ref _pingMonitorGeneration);
        var interval = pollInterval ?? TimeSpan.FromMilliseconds(800);
        interval = TimeSpan.FromMilliseconds(Math.Clamp(interval.TotalMilliseconds, 500, 5000));
        Volatile.Write(ref _pingMonitorRunning, true);
        Volatile.Write(ref _pingReconnects, 0);
        Volatile.Write(ref _pingLastDrop, "");
        StartProcessWatch();
        SetPingMonitorStatus("Starting notification monitor…", notify);
        _pingMonitorTask = Task.Run(() => PingMonitorLoopAsync(allowed, interval, notify, onFile, generation, token));
    }

    public void StopPingMonitor(Action<string>? notify = null)
    {
        Interlocked.Increment(ref _pingMonitorGeneration);
        var previous = _pingMonitorCts;
        _pingMonitorCts = null;
        try { previous?.Cancel(); } catch { }
        Volatile.Write(ref _pingMonitorRunning, false);
        SetPingMonitorStatus("Stopped", notify);
        lock (_handledPingSync) _announcedReplays.Clear();
        // Stopping the monitor must also stop a room workflow that the monitor itself started.
        CancelRoomWorkflow("Cancelled because the Ping monitor was stopped.", notify, pingOnly: true);
    }

    private void SetPingMonitorStatus(string status, Action<string>? notify)
    {
        Volatile.Write(ref _pingMonitorStatus, status);
        try { MonitorStatusChanged?.Invoke(status); } catch { }
        try { notify?.Invoke(status); } catch { }
    }

    private void LoadHandledPings()
    {
        try
        {
            if (!File.Exists(HandledPingsPath)) return;
            var items = JsonSerializer.Deserialize<List<HandledPing>>(File.ReadAllText(HandledPingsPath));
            if (items is null) return;
            var cutoff = DateTimeOffset.UtcNow.AddDays(-30);
            lock (_handledPingSync)
            {
                foreach (var item in items)
                    if (!string.IsNullOrWhiteSpace(item.Id) && item.At >= cutoff && !_handledPings.ContainsKey(item.Id))
                        _handledPings[item.Id] = item.At;
                PruneHandledPingsLocked();
            }
        }
        catch { }
    }

    private bool IsPingHandled(string activityId)
    {
        if (string.IsNullOrWhiteSpace(activityId)) return false;
        lock (_handledPingSync) return _handledPings.ContainsKey(activityId);
    }

    private bool FirstReplayAnnouncement(string activityId)
    {
        if (string.IsNullOrWhiteSpace(activityId)) return false;
        lock (_handledPingSync) return _announcedReplays.Add(activityId);
    }

    /// <summary>
    /// Persists the activity id before any click. If the Player or Clubdeck restarts mid-workflow,
    /// the same Ping can never be clicked again, even if Clubdeck still labels it "happening now".
    /// </summary>
    private void MarkPingHandled(string activityId)
    {
        if (string.IsNullOrWhiteSpace(activityId)) return;
        lock (_handledPingSync)
        {
            _handledPings[activityId] = DateTimeOffset.UtcNow;
            PruneHandledPingsLocked();
            SaveHandledPingsLocked();
        }
    }

    private void PruneHandledPingsLocked()
    {
        var cutoff = DateTimeOffset.UtcNow.AddDays(-30);
        foreach (var id in _handledPings.Where(pair => pair.Value < cutoff).Select(pair => pair.Key).ToList())
            _handledPings.Remove(id);
        if (_handledPings.Count > 2000)
            foreach (var id in _handledPings.OrderBy(pair => pair.Value)
                         .Take(_handledPings.Count - 2000).Select(pair => pair.Key).ToList())
                _handledPings.Remove(id);
    }

    private void SaveHandledPingsLocked()
    {
        try
        {
            var folder = Path.GetDirectoryName(HandledPingsPath);
            if (string.IsNullOrEmpty(folder)) return;
            Directory.CreateDirectory(folder);
            var list = _handledPings.OrderBy(pair => pair.Value)
                .Select(pair => new HandledPing(pair.Key, pair.Value)).ToList();
            var temp = HandledPingsPath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(list));
            File.Move(temp, HandledPingsPath, true);
        }
        catch { }
    }

    /// <summary>
    /// Records Clubdeck process starts/exits and page-target changes so a future renderer or window
    /// teardown leaves evidence even when Windows itself does not log a crash. This is read-only.
    /// </summary>
    private void StartProcessWatch()
    {
        if (_processWatchTask is { IsCompleted: false }) return;
        _processWatchCts?.Dispose();
        _processWatchCts = new CancellationTokenSource();
        var token = _processWatchCts.Token;
        _processWatchTask = Task.Run(() => ProcessWatchLoopAsync(token));
    }

    private void StopProcessWatch()
    {
        try { _processWatchCts?.Cancel(); } catch { }
        _processWatchCts?.Dispose();
        _processWatchCts = null;
        _processWatchTask = null;
    }

    private async Task ProcessWatchLoopAsync(CancellationToken ct)
    {
        var known = new Dictionary<int, Process>();
        string? lastTargets = null;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var seen = new HashSet<int>();
                    foreach (var process in ClubdeckProcesses())
                    {
                        seen.Add(process.Id);
                        if (known.ContainsKey(process.Id)) { process.Dispose(); continue; }
                        known[process.Id] = process;
                        var name = "?";
                        try { name = process.ProcessName; } catch { }
                        LogProcessEvent($"START pid={process.Id} name={name} start={TryProcessStart(process)} responding={TryProcessResponding(process)} window=\"{TryProcessTitle(process)}\"");
                    }
                    foreach (var id in known.Keys.Where(id => !seen.Contains(id)).ToList())
                    {
                        var process = known[id];
                        var name = "?";
                        var exit = "";
                        try { name = process.ProcessName; } catch { }
                        try { if (process.HasExited) exit = " exitCode=" + process.ExitCode; } catch { }
                        LogProcessEvent($"EXIT pid={id} name={name}{exit}");
                        try { process.Dispose(); } catch { }
                        known.Remove(id);
                    }

                    // A changed page target while the main PID stays alive identifies a renderer/window recreate.
                    var pages = await ListPagesAsync(ct);
                    var signature = string.Join(" | ", pages.Select(page => page.Url + " :: " + page.Ws));
                    if (signature != lastTargets)
                    {
                        lastTargets = signature;
                        LogProcessEvent("CDP targets: " + (pages.Count == 0 ? "(none)" : signature));
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (Exception ex) { LogProcessEvent("WATCH ERROR " + ex.GetType().Name + ": " + ex.Message); }

                try { await Task.Delay(TimeSpan.FromSeconds(3), ct); }
                catch (OperationCanceledException) { break; }
            }
        }
        finally
        {
            foreach (var process in known.Values) { try { process.Dispose(); } catch { } }
        }
    }

    private static string TryProcessStart(Process process)
    {
        try { return process.StartTime.ToString("O"); } catch { return "?"; }
    }

    private static string TryProcessResponding(Process process)
    {
        try { return process.Responding ? "yes" : "no"; } catch { return "?"; }
    }

    private static string TryProcessTitle(Process process)
    {
        try { return (process.MainWindowTitle ?? "").Replace('"', '\''); } catch { return "?"; }
    }

    private static void LogProcessEvent(string message)
    {
        try
        {
            var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "ClubdeckMediaPlayer", "diagnostics");
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, "clubdeck-processes.log");
            try
            {
                var info = new FileInfo(path);
                if (info.Exists && info.Length > 2 * 1024 * 1024)
                {
                    var old = Path.Combine(folder, "clubdeck-processes.1.log");
                    try { File.Delete(old); } catch { }
                    File.Move(path, old);
                }
            }
            catch { }
            File.AppendAllText(path,
                $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz} {message}{Environment.NewLine}");
        }
        catch { }
    }

    private async Task PingMonitorLoopAsync(HashSet<string> allowed, TimeSpan interval,
        Action<string> notify, Action<string, string>? onFile, int generation, CancellationToken ct)
    {
        // One long-lived debugger session to the Clubdeck page. A MutationObserver inside the page records new
        // notification rows as they are rendered; this loop is the backup poll that also drains those records.
        CdpSession? session = null;
        string? lastStatus = null;
        DateTime? outageSince = null;
        var outageAnnounced = false;
        var sessionStartedAt = DateTime.UtcNow;
        var retryNow = false;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                retryNow = false;
                try
                {
                    PingTick? tick = null;
                    if (session is null)
                    {
                        sessionStartedAt = DateTime.UtcNow;
                        // The first reading on a new connection is processed like any other: notifications that arrived
                        // while the connection was down are still queued inside the page and must not be thrown away.
                        var connected = await ConnectNotificationSessionAsync(!IsRoomWorkflowRunning, ct);
                        if (connected is not null)
                        {
                            session = connected.Value.Session;
                            tick = connected.Value.Tick;
                        }
                    }
                    if (session is null)
                    {
                        // Clubdeck not reachable: stay quiet for a few seconds (a restart or reload is normal), then say so once.
                        outageSince ??= DateTime.UtcNow;
                        if (DateTime.UtcNow - outageSince.Value > TimeSpan.FromSeconds(8))
                            PingStatusOnce(ref lastStatus, "Ping monitor is waiting for Clubdeck on debug port 9222. Keep Clubdeck open or send /launch.", notify);
                        await Task.Delay(interval, ct);
                        continue;
                    }

                    // Never touch the notifications panel while a room workflow is using the UI.
                    tick ??= ParsePingTick(await session.EvalAsync(
                        PingMonitorScript.Replace("__ALLOW_TOGGLE__", IsRoomWorkflowRunning ? "false" : "true"), ct));
                    if (tick is null)
                    {
                        session.Dispose();
                        session = null;
                        await Task.Delay(interval, ct);
                        continue;
                    }
                    if (outageSince is not null)
                    {
                        if (outageAnnounced) notify("Monitor reconnected to Clubdeck. Nothing was missed: new notifications are queued inside the page.");
                        outageSince = null;
                        outageAnnounced = false;
                    }
                    PingStatusOnce(ref lastStatus, DescribePingState(tick, allowed.Count, interval), notify);

                    foreach (var ev in tick.Events)
                    {
                        ct.ThrowIfCancellationRequested();
                        // Only a new notification that is marked "happening now" is eligible. Rows marked
                        // "but you missed it", other text, and rows with a clearly old timestamp are ignored.
                        var displayName = ClubPingSettings.NormalizeDisplayName(ev.DisplayName);
                        var nameValid = ClubPingSettings.IsValidDisplayName(displayName);
                        var workflowBusy = IsRoomWorkflowRunning;
                        var handled = IsPingHandled(ev.ActivityId);
                        // Independent age check: the page sends the real notification timestamp, but
                        // do not rely on a single layer to reject a days-old "happening now" row.
                        // The rules live in PingEligibility so they can be regression-tested.
                        var evaluation = PingEligibility.Evaluate(
                            ev.Active, ev.AgeSeconds, ev.Stale, nameValid,
                            allowed.Contains(displayName), handled, workflowBusy);
                        var stale = evaluation.Stale;
                        var eligible = evaluation.Eligible;
                        var reason = evaluation.Reason;
                        RaisePingObserved(new PingObservation(ev.Id, displayName, ev.Club, ev.Text,
                            ev.TimeAgo, ev.Active, stale, eligible, reason, DateTimeOffset.UtcNow));

                        if (!ev.Active || stale)
                        {
                            // Remember an allowed stale activity so it can never be clicked after a
                            // restart, even though Clubdeck keeps calling it "happening now".
                            if (ev.Active && nameValid && allowed.Contains(displayName) && !handled)
                                MarkPingHandled(ev.ActivityId);
                            continue;
                        }

                        if (!nameValid)
                        {
                            notify("A fresh Clubhouse Ping was detected, but its sender display name was not available in the notification text. Ignored safely.");
                            continue;
                        }
                        // Display-name allowlist only. Senders who are not listed are never clicked or opened.
                        if (!allowed.Contains(displayName)) continue;
                        if (handled)
                        {
                            if (FirstReplayAnnouncement(ev.ActivityId))
                                notify($"Ignored a replay of an already-handled Ping from {displayName}. The activity was opened earlier; it was not clicked again.");
                            RaisePingOutcome(new PingOutcome(ev.Id, displayName, false, false,
                                "already handled in an earlier session", DateTimeOffset.UtcNow));
                            continue;
                        }
                        if (IsRoomWorkflowRunning)
                        {
                            // One Ping gets one attempt. Mark it before skipping so a later remount
                            // cannot replay it after the current workflow finishes.
                            MarkPingHandled(ev.ActivityId);
                            notify($"Allowed Ping from {displayName} was seen, but another room workflow is active. This Ping was not opened.");
                            RaisePingOutcome(new PingOutcome(ev.Id, displayName, false, false,
                                "another room workflow is active", DateTimeOffset.UtcNow));
                            continue;
                        }

                        // Persist before the click: a crash or restart between here and the click must
                        // not allow the same Ping to be replayed.
                        MarkPingHandled(ev.ActivityId);
                        var evidencePath = await SavePingEvidenceAsync(session, ev.Id, ct);
                        var click = await ClickPingNotificationAsync(session, ev.Id, displayName, ct);
                        if (!click.Clicked)
                        {
                            notify($"Allowed Ping from {displayName} was detected, but Clubdeck did not confirm the notification click ({click.Reason}). No room workflow was started.");
                            RaisePingOutcome(new PingOutcome(ev.Id, displayName, false, false,
                                "notification click not confirmed: " + click.Reason, DateTimeOffset.UtcNow));
                            if (evidencePath is not null)
                                try { onFile?.Invoke(evidencePath, "Ping notification evidence (click not confirmed)"); } catch { }
                            continue;
                        }

                        // Wait for navigation to room page after clicking notification
                        var navigationOk = await WaitForRoomNavigationAsync(session, ct, notify);
                        if (!navigationOk)
                        {
                            notify($"Ping from {displayName} was clicked, but Clubdeck did not navigate to a room page (renderer may have crashed).");
                            RaisePingOutcome(new PingOutcome(ev.Id, displayName, true, false,
                                "notification clicked but room navigation failed", DateTimeOffset.UtcNow));
                            if (evidencePath is not null)
                                try { onFile?.Invoke(evidencePath, "Ping notification evidence (navigation failed)"); } catch { }
                            continue;
                        }

                        CancellationToken workflowToken;
                        int workflowGeneration;
                        lock (_roomWorkflowSync)
                        {
                            if (_roomWorkflowRunning)
                            {
                                notify($"Allowed Ping from {displayName} was detected while another room workflow started. It was not opened.");
                                RaisePingOutcome(new PingOutcome(ev.Id, displayName, true, false,
                                    "another room workflow started at the same time", DateTimeOffset.UtcNow));
                                continue;
                            }
                            _roomWorkflowCts?.Cancel();
                            _roomWorkflowCts?.Dispose();
                            _roomWorkflowCts = new CancellationTokenSource();
                            workflowToken = _roomWorkflowCts.Token;
                            workflowGeneration = Interlocked.Increment(ref _roomWorkflowGeneration);
                            Volatile.Write(ref _roomWorkflowRunning, true);
                            _roomWorkflowFromPing = true;
                        }

                        SetRoomWorkflowStatus($"Fresh Ping from {displayName} accepted. Opening its room…", notify);
                        RaisePingOutcome(new PingOutcome(ev.Id, displayName, true, true,
                            "room workflow started", DateTimeOffset.UtcNow));
                        var context = new PingContext(displayName, ev.Club, evidencePath);
                        _roomWorkflowTask = Task.Run(() => RunPingRoomWorkflowAsync(context, notify, onFile, workflowToken, workflowGeneration));
                        break;
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (Exception ex)
                {
                    // A dropped debugger connection is routine (page reload, Clubdeck restart). Reconnect at once and
                    // say nothing unless the outage lasts: the in-page observer keeps queuing notifications meanwhile.
                    var age = (int)(DateTime.UtcNow - sessionStartedAt).TotalSeconds;
                    session?.Dispose();
                    session = null;
                    Interlocked.Increment(ref _pingReconnects);
                    Volatile.Write(ref _pingLastDrop, $"{ex.Message} (connection had been open {age} s)");
                    outageSince ??= DateTime.UtcNow;
                    retryNow = outageSince.Value > DateTime.UtcNow.AddSeconds(-2);
                    if (!outageAnnounced && DateTime.UtcNow - outageSince.Value > TimeSpan.FromSeconds(15))
                    {
                        outageAnnounced = true;
                        notify("Monitor lost its connection to Clubdeck and keeps retrying: " + ex.Message);
                    }
                }

                if (retryNow) continue;
                try { await Task.Delay(interval, ct); }
                catch (OperationCanceledException) { break; }
            }
        }
        finally
        {
            session?.Dispose();
            if (Volatile.Read(ref _pingMonitorGeneration) == generation)
            {
                Volatile.Write(ref _pingMonitorRunning, false);
                if (!ct.IsCancellationRequested)
                    SetPingMonitorStatus("Stopped", notify);
            }
        }
    }

    private void PingStatusOnce(ref string? last, string? status, Action<string> notify)
    {
        if (string.IsNullOrEmpty(status) || status == last) return;
        last = status;
        SetPingMonitorStatus(status, notify);
    }

    private static string? DescribePingState(PingTick tick, int allowedCount, TimeSpan interval)
    {
        if (tick.Panel is "unavailable" or "no-toggle")
            return "Clubdeck's Recent activities panel is closed and could not be opened automatically. Open it once with Ctrl+N; the monitor will not toggle it again.";
        if (tick.Panel == "paused") return null;
        if (tick.Panel == "refreshing") return "Refreshing Recent activities…";
        if (!tick.Baseline)
            return "Reading the existing notifications as a baseline. They will never trigger automation…";
        return $"Ready. Monitoring {allowedCount} allowed display name(s); only new “happening now” Pings trigger. Recent activities auto-refreshes every 60 s; polling every {(int)interval.TotalMilliseconds} ms.";
    }

    private async Task<(CdpSession Session, PingTick Tick)?> ConnectNotificationSessionAsync(bool allowToggle, CancellationToken ct)
    {
        foreach (var page in await ListPagesAsync(ct))
        {
            CdpSession? candidate = null;
            try
            {
                candidate = await CdpSession.ConnectAsync(page.Ws, ct);
                var tick = ParsePingTick(await candidate.EvalAsync(PingMonitorScript.Replace("__ALLOW_TOGGLE__", allowToggle ? "true" : "false"), ct));
                if (tick is { IsClubdeck: true }) return (candidate, tick);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { candidate?.Dispose(); throw; }
            catch { }
            candidate?.Dispose();
        }
        return null;
    }

    private static PingTick? ParsePingTick(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (!root.TryGetProperty("ok", out var ok) || ok.ValueKind != JsonValueKind.True) return null;
        static string Str(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        static bool Flag(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
        static int? Int(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n)
                ? n : (int?)null;
        var events = new List<PingEvent>();
        if (root.TryGetProperty("events", out var array) && array.ValueKind == JsonValueKind.Array)
            foreach (var e in array.EnumerateArray())
                events.Add(new PingEvent(e.TryGetProperty("id", out var id) ? id.ToString() : "",
                    Str(e, "activityId"), Str(e, "displayName"), Str(e, "club"), Str(e, "text"), Str(e, "timeAgo"),
                    Int(e, "ageSeconds"), Flag(e, "active"), Flag(e, "stale")));
        return new PingTick(Flag(root, "isClubdeck"), Str(root, "panel"), Flag(root, "baseline"), events);
    }

    private static async Task<PingClickResult> ClickPingNotificationAsync(CdpSession session, string domId,
        string displayName, CancellationToken ct)
    {
        var script = PingNotificationClickScript
            .Replace("__DOM_ID__", JsonSerializer.Serialize(domId))
            .Replace("__DISPLAY_NAME__", JsonSerializer.Serialize(ClubPingSettings.NormalizeDisplayName(displayName)));
        var json = await session.EvalAsync(script, ct);
        if (string.IsNullOrWhiteSpace(json)) return new PingClickResult(false, "no-response");
        using var doc = JsonDocument.Parse(json);
        var clicked = doc.RootElement.TryGetProperty("clicked", out var c) && c.ValueKind == JsonValueKind.True;
        var reason = doc.RootElement.TryGetProperty("reason", out var r) ? r.GetString() ?? "" : "";
        return new PingClickResult(clicked, reason);
    }

    /// <summary>
    /// Saves what the live DOM exposes about the notification row (HTML, ancestor attributes, framework props,
    /// links) so the Ping-to-room mapping can be verified against real Clubdeck data.
    /// </summary>
    private static async Task<string?> SavePingEvidenceAsync(CdpSession session, string domId, CancellationToken ct)
    {
        try
        {
            var json = await session.EvalAsync(PingEvidenceScript.Replace("__DOM_ID__", JsonSerializer.Serialize(domId)), ct);
            if (string.IsNullOrWhiteSpace(json) || json.Contains("\"found\":false")) return null;
            var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "ClubdeckMediaPlayer", "diagnostics");
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, $"ping-evidence-{DateTime.Now:yyyyMMdd-HHmmss}.json");
            File.WriteAllText(path, json);
            foreach (var old in new DirectoryInfo(folder).GetFiles("ping-evidence-*.json")
                         .OrderByDescending(f => f.LastWriteTimeUtc).Skip(20))
                try { old.Delete(); } catch { }
            return path;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return null; }
    }

    private async Task<bool> WaitForRoomNavigationAsync(CdpSession session, CancellationToken ct, Action<string> notify)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        SetRoomWorkflowStatus("Waiting for room page to load…", notify);
        bool seenRoomUrl = false;
        
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            
            try
            {
                // Check if we're on a room page
                var url = await session.EvalAsync("location.href", ct);
                if (!string.IsNullOrEmpty(url) && url.Contains("/room/", StringComparison.OrdinalIgnoreCase))
                {
                    seenRoomUrl = true;
                    SetRoomWorkflowStatus($"Room page loaded: {url}", notify);
                    
                    // Wait for React to render (root element should have content)
                    var renderDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
                    while (DateTime.UtcNow < renderDeadline)
                    {
                        ct.ThrowIfCancellationRequested();
                        var rootHtml = await session.EvalAsync("document.querySelector('#root')?.innerHTML?.length || 0", ct);
                        if (int.TryParse(rootHtml, out var len) && len > 100)
                        {
                            SetRoomWorkflowStatus("Room page rendered successfully.", notify);
                            return true;
                        }
                        await Task.Delay(500, ct);
                    }
                    
                    // Check if renderer crashed (blank page)
                    var title = await session.EvalAsync("document.title", ct);
                    var bodyText = await session.EvalAsync("document.body?.innerText?.slice(0, 200) || ''", ct);
                    if (string.IsNullOrWhiteSpace(bodyText) || bodyText.Contains("Aw, Snap", StringComparison.OrdinalIgnoreCase))
                    {
                        SetRoomWorkflowStatus("Renderer crash detected on room page.", notify);
                        return false;
                    }
                    
                    // Page loaded but React not rendering - may need more time
                    SetRoomWorkflowStatus("Room page loaded but React not fully rendered, continuing…", notify);
                    return true;
                }
                
                // If we never saw a room URL and we're on home page, that's OK -
                // the notification click may not navigate; the workflow will scan home page for Join button.
                if (!seenRoomUrl && !string.IsNullOrEmpty(url) && url.EndsWith("#/home", StringComparison.OrdinalIgnoreCase))
                {
                    // Check for renderer crash on home page
                    var bodyText = await session.EvalAsync("document.body?.innerText?.slice(0, 200) || ''", ct);
                    if (string.IsNullOrWhiteSpace(bodyText) || bodyText.Contains("Aw, Snap", StringComparison.OrdinalIgnoreCase))
                    {
                        SetRoomWorkflowStatus("Renderer crash detected on home page.", notify);
                        return false;
                    }
                    
                    // Still on home page, no room navigation occurred - this is acceptable
                    // The workflow will scan the home page for the Join button.
                    if (DateTime.UtcNow > deadline - TimeSpan.FromSeconds(5))
                    {
                        SetRoomWorkflowStatus("No room navigation detected; will scan home page for Join button.", notify);
                        return true;
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch
            {
                // CDP connection issues - may indicate renderer crash
                SetRoomWorkflowStatus("CDP error during navigation wait — possible renderer crash.", notify);
                return false;
            }
            
            await Task.Delay(500, ct);
        }
        
        SetRoomWorkflowStatus("Timeout waiting for room page navigation.", notify);
        return false;
    }

    private async Task RunPingRoomWorkflowAsync(PingContext ping, Action<string> notify,
        Action<string, string>? onFile, CancellationToken ct, int generation)
    {
        try
        {
            SetRoomWorkflowStatus($"Ping from {ping.DisplayName}: waiting for the room to open…", notify);

            // First, check if we're already in the room, or if there's an Open Stage button,
            // before looking for a Join button. The notification click may have already opened the room.
            var roomState = await ProbeRoomPagesAsync("inspect", ct, ping.DisplayName, ping.Club);
            if (roomState.InRoom)
            {
                SetRoomWorkflowStatus("Already in the Ping room. Detecting Stage access mode…", notify);
            }
            else if (roomState.AccessMode == "openStage" && !roomState.InviteOnlyVisible)
            {
                SetRoomWorkflowStatus("Open Stage detected. Selecting Open Stage…", notify);
                var openStageResult = await ProbeRoomPagesAsync("openStage", ct);
                if (!openStageResult.Clicked)
                    throw new InvalidOperationException("Open Stage control was available but could not be clicked.");
                SetRoomWorkflowStatus("Open Stage selected. Waiting for Clubdeck to confirm Stage access…", notify);
                var confirmed = await WaitForStageConfirmationAsync(TimeSpan.FromSeconds(60), ct);
                if (!confirmed)
                    throw new InvalidOperationException("Open Stage was clicked but Stage membership could not be verified.");
            }
            else
            {
                // Look for a Join button (only for rooms that require explicit Join)
                string? rejection = null;
                var joined = await WaitForRoomJoinAsync(TimeSpan.FromSeconds(45), ct, ping.DisplayName, ping.Club, note => rejection = note);
                if (!joined)
                    throw new InvalidOperationException(rejection is null
                        ? "The Ping notification opened, but Clubdeck did not expose a confirmed in-room view, an Open Stage control, or a Join control for the Ping sender's room."
                        : $"A Join control was visible, but it did not belong to the room from {ping.DisplayName}" +
                          (string.IsNullOrEmpty(ping.Club) ? "" : $" (club \"{ping.Club}\")") + $". Nothing was clicked. {rejection}");
            }

            SetRoomWorkflowStatus("In the Ping room. Detecting the room's Stage access mode…", notify);
            var decision = await DetectAndApplyStageAccessAsync(notify, ct);
            var accessMode = decision.Mode;

            if (accessMode == StageAccessMode.DirectMic)
            {
                // The direct microphone control was clicked exactly once by the detector. From here
                // only independent observation is allowed: no second click, no blind mute toggle.
                SetRoomWorkflowStatus("Direct microphone entry was clicked once. Verifying Stage membership and microphone state independently…", notify);
                var verification = await DirectMicVerifier.VerifyAsync(
                    async token =>
                    {
                        var probe = await ProbeRoomPagesAsync("inspect", token);
                        return new StageSnapshot(probe.OnStage, probe.MicrophoneOpen);
                    },
                    maxAttempts: 45,
                    delay: token => Task.Delay(1000, token),
                    ct);

                if (!verification.StageConfirmed)
                    throw new InvalidOperationException(
                        "Direct microphone entry was clicked once, but Stage membership could not be verified. " +
                        "The microphone control was not clicked again. " + verification.Detail);

                SetRoomWorkflowStatus(verification.MicrophoneConfirmed
                    ? "Completed: direct microphone entry confirmed Stage membership and the microphone is open."
                    : "On Stage via direct microphone entry, but the microphone state could not be verified. It was not toggled again.", notify);
                return;
            }

            if (accessMode == StageAccessMode.AmbiguousOrUnknown)
                throw new InvalidOperationException(
                    "Stage access mode could not be identified safely: " + decision.Reason +
                    ". Nothing was clicked, no Join Request was sent, and the microphone was not activated. The workflow is waiting for instructions.");

            if (accessMode is StageAccessMode.OpenStage or StageAccessMode.AlreadyOnStage)
            {
                SetRoomWorkflowStatus(accessMode == StageAccessMode.AlreadyOnStage
                    ? "Stage membership is already confirmed. Checking microphone state…"
                    : "Open Stage selected. Verifying that Clubdeck moved the account onto Stage…", notify);
                var openStageConfirmed = accessMode == StageAccessMode.AlreadyOnStage
                    || await WaitForStageConfirmationAsync(TimeSpan.FromSeconds(60), ct);
                if (!openStageConfirmed)
                    throw new InvalidOperationException("Clubdeck's Open Stage control was selected, but Stage membership could not be verified. The microphone was not toggled again.");
            }
            else
            {
                if (accessMode == StageAccessMode.RequestToJoin)
                    SetRoomWorkflowStatus("Request to Join sent. Waiting up to 15 minutes for moderator approval…", notify);
                else
                    SetRoomWorkflowStatus("No self-entry control is available (Invite Only or restricted). Waiting for a moderator's Stage invitation; no Raise Hand shortcut will be sent…", notify);

                var invitationAccepted = await WaitForModeratorInvitationAsync(TimeSpan.FromMinutes(15), ct);
                if (!invitationAccepted)
                    throw new InvalidOperationException("No moderator Stage invitation was detected within 15 minutes. The account remains in the audience.");

                SetRoomWorkflowStatus("Moderator invitation detected. Verifying Stage membership…", notify);
                var stageConfirmed = await WaitForStageConfirmationAsync(TimeSpan.FromSeconds(60), ct);
                if (!stageConfirmed)
                    throw new InvalidOperationException("Stage membership could not be confirmed. The microphone was not changed.");
            }

            SetRoomWorkflowStatus("On Stage. Checking microphone state…", notify);
            var microphone = await EnsureMicrophoneOpenAsync(ct);
            SetRoomWorkflowStatus(microphone switch
            {
                MicrophoneResult.Opened => "Completed: on Stage and microphone unmuted.",
                MicrophoneResult.AlreadyOpen => "Completed: on Stage; microphone was already unmuted.",
                _ => "On Stage, but microphone state could not be verified. It was not toggled blindly."
            }, notify);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            SetRoomWorkflowStatus("Ping room workflow cancelled.", notify);
        }
        catch (Exception ex)
        {
            SetRoomWorkflowStatus("Ping workflow stopped: " + ex.Message, notify);
            try
            {
                var dump = SaveDump(await DumpAllAsync(CancellationToken.None));
                onFile?.Invoke(dump, "Clubdeck diagnostic after Ping workflow stopped");
                if (ping.EvidencePath is not null)
                    onFile?.Invoke(ping.EvidencePath, "Ping notification evidence (DOM details of the notification that was opened)");
            }
            catch { }
        }
        finally
        {
            lock (_roomWorkflowSync)
            {
                if (Volatile.Read(ref _roomWorkflowGeneration) == generation)
                {
                    Volatile.Write(ref _roomWorkflowRunning, false);
                    _roomWorkflowFromPing = false;
                }
            }
        }
    }

    private sealed record PingContext(string DisplayName, string Club, string? EvidencePath);
    private sealed record PingEvent(string Id, string ActivityId, string DisplayName, string Club, string Text,
        string TimeAgo, int? AgeSeconds, bool Active, bool Stale);
    private sealed record PingTick(bool IsClubdeck, string Panel, bool Baseline, List<PingEvent> Events);
    private sealed record PingClickResult(bool Clicked, string Reason);
    private sealed record HandledPing(string Id, DateTimeOffset At);

    private static async Task<ScanResult> ScanRoomsAsync(CdpSession cdp, string club, IReadOnlyCollection<string> skip, bool prepareClick, CancellationToken ct)
    {
        var script = RoomScript
            .Replace("__NEEDLE__", JsonSerializer.Serialize(club))
            .Replace("__SKIP__", JsonSerializer.Serialize(skip))
            .Replace("__CLICK__", prepareClick ? "true" : "false");
        var json = await cdp.EvalAsync(script, ct);
        if (string.IsNullOrEmpty(json)) return new ScanResult(new List<string>(), null);
        using var doc = JsonDocument.Parse(json);
        var keys = doc.RootElement.GetProperty("keys").EnumerateArray().Select(k => k.GetString() ?? "").ToList();
        ClickPoint? next = null;
        if (doc.RootElement.TryGetProperty("next", out var n) && n.ValueKind == JsonValueKind.Object)
            next = new ClickPoint(n.GetProperty("key").GetString() ?? "", n.GetProperty("x").GetDouble(), n.GetProperty("y").GetDouble());
        return new ScanResult(keys, next);
    }

    private async Task<string?> RaiseHandAnywhereAsync(string club, CancellationToken ct)
    {
        var mouseTried = false;
        for (var i = 0; i < 30; i++)
        {
            foreach (var page in await ListPagesAsync(ct))
            {
                try
                {
                    using var s = await CdpSession.ConnectAsync(page.Ws, ct);
                    var json = await s.EvalAsync(HandScript, ct);
                    if (!string.IsNullOrEmpty(json))
                    {
                        using var doc = JsonDocument.Parse(json);
                        if (doc.RootElement.GetProperty("found").GetBoolean())
                        {
                            await s.ClickAsync(doc.RootElement.GetProperty("x").GetDouble(), doc.RootElement.GetProperty("y").GetDouble(), ct);
                            return (doc.RootElement.GetProperty("label").GetString() ?? "?") + " @ " + page.Url;
                        }
                    }
                    if (i == 6 && !mouseTried)
                    {
                        // Still no hand button after ~6s: if the Join button is still on this page, press it with a real mouse click.
                        var scan = await ScanRoomsAsync(s, club, new List<string>(), true, ct);
                        if (scan.Next is { } again)
                        {
                            mouseTried = true;
                            await s.ClickAsync(again.X, again.Y, ct);
                        }
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch { }
            }
            await Task.Delay(1000, ct);
        }
        return null;
    }

    private async Task<string> DumpAllAsync(CancellationToken ct)
    {
        var pages = await ListPagesAsync(ct);
        if (pages.Count == 0)
            throw new InvalidOperationException("Clubdeck is not reachable on debug port " + CdpPort + ". Send /launch first.");
        var sb = new StringBuilder();
        foreach (var page in pages)
        {
            sb.AppendLine($"=== PAGE: {page.Title} | {page.Url}");
            try
            {
                using var s = await CdpSession.ConnectAsync(page.Ws, ct);
                sb.AppendLine(await s.EvalAsync(DumpScript, ct));
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { sb.AppendLine("(dump failed: " + ex.Message + ")"); }
        }
        return sb.ToString();
    }


    /// <summary>
    /// Starts the link-driven Clubhouse workflow. It submits the room URL, joins the room,
    /// requests the stage, waits for a moderator invitation, accepts that invitation, and only
    /// unmutes after the page explicitly confirms stage membership and exposes an Unmute control.
    /// It never attempts to bypass authentication, room privacy, or moderator approval.
    /// </summary>
    public async Task<string> StartRoomJoinWorkflowAsync(string url, Action<string>? notify = null)
    {
        ValidateRoomUrl(url);
        if (!await IsConfiguredDebugPortOpenAsync())
            throw new InvalidOperationException(
                "Clubdeck is not available in remote-control mode on port " + CdpPort + ". Close Clubdeck completely, then start it from Telegram with /launch.");

        var pages = await ListPagesAsync(CancellationToken.None);
        if (pages.Count == 0)
            throw new InvalidOperationException("No Clubdeck page was found on debug port 9222. Make sure Clubdeck is open and signed in.");

        CancellationToken token;
        int generation;
        lock (_roomWorkflowSync)
        {
            if (_roomWorkflowRunning)
                throw new InvalidOperationException("A Clubhouse room workflow is already running. Cancel it before starting another room.");
            _roomWorkflowCts?.Cancel();
            _roomWorkflowCts?.Dispose();
            _roomWorkflowCts = new CancellationTokenSource();
            token = _roomWorkflowCts.Token;
            generation = Interlocked.Increment(ref _roomWorkflowGeneration);
            Volatile.Write(ref _roomWorkflowRunning, true);
            _roomWorkflowFromPing = false;
        }

        SetRoomWorkflowStatus("Starting room-link workflow…", notify);
        _roomWorkflowTask = Task.Run(() => RunRoomJoinWorkflowAsync(url.Trim(), notify, token, generation));
        return "Room workflow started. Clubdeck will join the room, request the stage, wait for moderator approval, and unmute only after stage access is verified. Send /roomcancel to stop it.";
    }

    /// <summary>
    /// Lists the rooms Clubdeck is currently showing. The data comes from Clubdeck's own live (React) state in the
    /// signed-in window, so no Clubhouse API is called and no credentials are read or copied.
    /// </summary>
    public async Task<RoomDiscoveryResult> DiscoverRoomsAsync(CancellationToken ct = default)
    {
        if (!await IsConfiguredDebugPortOpenAsync())
            throw new InvalidOperationException(
                "Clubdeck is not available in remote-control mode on port " + CdpPort + ". Close Clubdeck completely, then start it from Telegram with /launch.");
        var pages = await ListPagesAsync(ct);
        if (pages.Count == 0)
            throw new InvalidOperationException("No Clubdeck page was found on debug port 9222. Make sure Clubdeck is open and signed in.");

        RoomDiscoveryResult? best = null;
        string? rawJson = null;
        foreach (var page in pages)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var session = await CdpSession.ConnectAsync(page.Ws, ct);
                var json = await session.EvalAsync(RoomDiscoveryScript, ct);
                if (string.IsNullOrWhiteSpace(json)) continue;
                var parsed = ParseRoomDiscovery(json);
                if (best is null || parsed.Rooms.Count > best.Rooms.Count)
                {
                    best = parsed;
                    rawJson = json;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { }
        }
        if (best is null) throw new InvalidOperationException("Clubdeck did not answer the room query. Try again in a moment.");

        string? path = null;
        try
        {
            var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "ClubdeckMediaPlayer", "diagnostics");
            Directory.CreateDirectory(folder);
            path = Path.Combine(folder, "room-discovery-last.json");
            using var doc = JsonDocument.Parse(rawJson!);
            File.WriteAllText(path, JsonSerializer.Serialize(doc.RootElement, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { path = null; }
        return best with { DiagnosticsPath = path };
    }

    /// <summary>
    /// Returns the join link for a room. When Clubdeck's state did not provide the id, the room's own "Copy this room url"
    /// control on the Hallway card is pressed and the copied link is read back (the clipboard is restored afterwards).
    /// </summary>
    public async Task<string> ResolveRoomUrlAsync(DiscoveredRoom room, CancellationToken ct = default)
    {
        if (room.HasId) return room.JoinUrl;
        var script = RoomCopyUrlScript
            .Replace("__TITLE__", JsonSerializer.Serialize(room.Title))
            .Replace("__CLUB__", JsonSerializer.Serialize(room.Club));
        string? lastError = null;
        foreach (var page in await ListPagesAsync(ct))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var session = await CdpSession.ConnectAsync(page.Ws, ct);
                var json = await session.EvalAsync(script, ct, awaitPromise: true);
                if (string.IsNullOrWhiteSpace(json)) continue;
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True &&
                    doc.RootElement.TryGetProperty("url", out var url) &&
                    RoomMatcher.TryParseRoomLink(url.GetString()?.Trim(), out var id))
                    return "https://www.clubhouse.com/room/" + id;
                lastError = doc.RootElement.TryGetProperty("error", out var err) ? err.GetString()
                    : "Clubdeck copied something that is not a Clubhouse room link.";
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { lastError = ex.Message; }
        }
        throw new InvalidOperationException(lastError ?? "Could not read the room's link from Clubdeck.");
    }

    private static RoomDiscoveryResult ParseRoomDiscovery(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        static string Str(JsonElement e, string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        static int Int(JsonElement e, string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : 0;
        static bool Flag(JsonElement e, string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.True;
        var rooms = new List<DiscoveredRoom>();
        if (root.TryGetProperty("rooms", out var array) && array.ValueKind == JsonValueKind.Array)
            foreach (var r in array.EnumerateArray())
            {
                var people = new List<string>();
                if (r.TryGetProperty("participants", out var p) && p.ValueKind == JsonValueKind.Array)
                    foreach (var name in p.EnumerateArray())
                        if (name.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(name.GetString())) people.Add(name.GetString()!);
                var title = Str(r, "title");
                if (Str(r, "id").Length == 0 && title.Length == 0) continue;
                rooms.Add(new DiscoveredRoom(Str(r, "id"), title, Str(r, "club"), Str(r, "url"),
                    Flag(r, "isPrivate"), Flag(r, "isSocial"), Int(r, "listeners"), Int(r, "speakers"), people,
                    Flag(r, "joined"), Flag(r, "onScreen")));
            }
        var cards = Int(root, "cards");
        return new RoomDiscoveryResult(rooms, Str(root, "source"), cards, Int(root, "fibers"), Flag(root, "reactRoot"), null);
    }

    public bool CancelRoomJoinWorkflow(Action<string>? notify = null)
        => CancelRoomWorkflow("Cancelled by user.", notify);

    private bool CancelRoomWorkflow(string status, Action<string>? notify, bool pingOnly = false)
    {
        CancellationTokenSource? cts;
        lock (_roomWorkflowSync)
        {
            if (!Volatile.Read(ref _roomWorkflowRunning) || _roomWorkflowCts is null)
                return false;
            if (pingOnly && !_roomWorkflowFromPing)
                return false;
            cts = _roomWorkflowCts;
            // Invalidate the running workflow so its finally block cannot clear a newer workflow's flag.
            Interlocked.Increment(ref _roomWorkflowGeneration);
            Volatile.Write(ref _roomWorkflowRunning, false);
            _roomWorkflowFromPing = false;
        }
        try { cts.Cancel(); } catch { }
        SetRoomWorkflowStatus(status, notify);
        return true;
    }

    private void SetRoomWorkflowStatus(string status, Action<string>? notify)
    {
        Volatile.Write(ref _roomWorkflowStatus, status);
        try { RoomStatusChanged?.Invoke(status); } catch { }
        try { notify?.Invoke(status); } catch { }
    }

    private void RaisePingObserved(PingObservation observation)
    {
        try { PingObserved?.Invoke(observation); } catch { }
    }

    private void RaisePingOutcome(PingOutcome outcome)
    {
        try { PingOutcomeReported?.Invoke(outcome); } catch { }
    }

    private async Task RunRoomJoinWorkflowAsync(string url, Action<string>? notify, CancellationToken ct, int generation)
    {
        try
        {
            SetRoomWorkflowStatus("Opening the supplied room link in Clubdeck…", notify);
            await SubmitRoomLinkAsync(url, ct);

            SetRoomWorkflowStatus("Finding the room and joining…", notify);
            var joined = await WaitForRoomJoinAsync(TimeSpan.FromSeconds(45), ct);
            if (!joined)
                throw new InvalidOperationException("Could not confirm entry into the room. The room may be private, unavailable, or Clubdeck may require a manual Join action. No further buttons were pressed.");

            SetRoomWorkflowStatus("In the room. Sending a stage request…", notify);
            var requestSent = await WaitForStageRequestAsync(TimeSpan.FromSeconds(40), ct);
            if (!requestSent)
                throw new InvalidOperationException("The room opened, but no Raise Hand / Request to Join link or button was identified. Clubdeck may not have exposed the Audience controls yet; check that the account is still in Audience and that room permissions allow requests. A diagnostic dump was saved.");

            SetRoomWorkflowStatus("Stage request sent. Waiting for the room moderator to accept…", notify);
            var invitationAccepted = await WaitForModeratorInvitationAsync(TimeSpan.FromMinutes(15), ct);
            if (!invitationAccepted)
                throw new InvalidOperationException("No moderator stage invitation was detected within 15 minutes. You remain in the audience; the app did not bypass moderator approval.");

            SetRoomWorkflowStatus("Moderator invitation accepted. Verifying stage access…", notify);
            var stageConfirmed = await WaitForStageConfirmationAsync(TimeSpan.FromSeconds(60), ct);
            if (!stageConfirmed)
                throw new InvalidOperationException("The stage invitation was accepted, but Clubdeck did not expose a reliable on-stage indicator. The microphone was left untouched for safety.");

            SetRoomWorkflowStatus("You are on stage. Checking microphone state…", notify);
            var microphone = await EnsureMicrophoneOpenAsync(ct);
            if (microphone == MicrophoneResult.Opened)
                SetRoomWorkflowStatus("Completed: on stage and microphone unmuted.", notify);
            else if (microphone == MicrophoneResult.AlreadyOpen)
                SetRoomWorkflowStatus("Completed: on stage; microphone was already unmuted.", notify);
            else
                SetRoomWorkflowStatus("On stage, but the microphone control could not be verified. It was not toggled blindly; check the Clubdeck mic button.", notify);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            SetRoomWorkflowStatus("Cancelled by user.", notify);
        }
        catch (Exception ex)
        {
            SetRoomWorkflowStatus("Stopped: " + ex.Message, notify);
            try { SaveDump(await DumpAllAsync(CancellationToken.None)); } catch { }
        }
        finally
        {
            lock (_roomWorkflowSync)
            {
                if (Volatile.Read(ref _roomWorkflowGeneration) == generation)
                {
                    Volatile.Write(ref _roomWorkflowRunning, false);
                    _roomWorkflowFromPing = false;
                }
            }
        }
    }

    private async Task SubmitRoomLinkAsync(string url, CancellationToken ct)
    {
        string? lastDetails = null;
        foreach (var page in await ListPagesAsync(ct))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var session = await CdpSession.ConnectAsync(page.Ws, ct);
                // Clubdeck 2.6.5 handles room/replay URLs through its native paste path.
                // Setting the input value and dispatching a synthetic InputEvent makes the
                // URL look like an ordinary search term (the /i/room/... case then stays
                // on a "Search for https://..." page). Focus the real field, paste using
                // Chromium's keyboard input, and only then press Enter.
                var result = await session.EvalAsync(RoomLinkSearchScript, ct);
                if (result == "OK")
                {
                    string? previousClipboardText = null;
                    var hasClipboard = true;
                    try { previousClipboardText = await SetClipboardTextStaAsync(url); }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // Headless hosts may not have xclip/xsel installed. In that case insert the
                        // link directly into the focused field through CDP Input.insertText.
                        hasClipboard = false;
                    }

                    if (hasClipboard)
                    {
                        try
                        {
                            await session.PressCtrlAAsync(ct);
                            await session.PressCtrlVAsync(ct);
                            await Task.Delay(250, ct); // allow Clubdeck's paste handler to recognize the URL
                            await session.PressEnterAsync(ct);
                            await Task.Delay(1800, ct);
                        }
                        finally
                        {
                            // Restore a previous text clipboard where possible. If the previous
                            // clipboard contained a non-text payload, keep the supplied room URL
                            // rather than clearing the clipboard and destroying that payload.
                            if (previousClipboardText is not null)
                            {
                                try { await SetClipboardTextStaAsync(previousClipboardText); } catch { }
                            }
                        }
                    }
                    else
                    {
                        await session.PressCtrlAAsync(ct);
                        await session.InsertTextAsync(url, ct);
                        await Task.Delay(250, ct);
                        await session.PressEnterAsync(ct);
                        await Task.Delay(1800, ct);
                    }
                    return;
                }
                lastDetails = result;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { lastDetails = ex.Message; }
        }
        throw new InvalidOperationException("Could not find Clubdeck's room-link search field. " + (lastDetails ?? "Make sure Clubdeck is signed in and showing its main window."));
    }

    private async Task<bool> WaitForRoomJoinAsync(TimeSpan timeout, CancellationToken ct,
        string? sender = null, string? club = null, Action<string>? onRejected = null)
    {
        var until = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < until)
        {
            var probe = await ProbeRoomPagesAsync("join", ct, sender, club);
            if (probe.JoinRejected > 0 && !string.IsNullOrEmpty(probe.JoinNote)) onRejected?.Invoke(probe.JoinNote);
            if (probe.Clicked)
            {
                SetRoomWorkflowStatus("Join selected. Waiting for Clubhouse to finish opening the room…", null);
            }
            if (probe.InRoom) return true;
            if (probe.Ambiguous)
                throw new InvalidOperationException("More than one Join button was visible. To avoid entering the wrong room, choose the correct room manually and then retry.");
            await Task.Delay(1000, ct);
        }
        return false;
    }

    /// <summary>
    /// Detects the Stage permission exposed by the current Clubdeck room UI and applies at most
    /// one action. Open Stage and Hand Raise keep their existing behavior. Direct microphone
    /// entry is used only when it is positively identified, is clicked exactly once, and is
    /// never retried. Anything the room UI cannot prove is returned as AmbiguousOrUnknown so the
    /// caller can stop without clicking anything.
    /// </summary>
    private async Task<StageAccessDecision> DetectAndApplyStageAccessAsync(Action<string> notify, CancellationToken ct)
    {
        var guard = new StageAccessAttemptGuard();
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(25);
        var last = new StageAccessDecision(StageAccessMode.AmbiguousOrUnknown,
            "the room UI did not report any Stage access signal");

        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            var probe = await ProbeRoomPagesAsync("stageAccess", ct);
            var decision = StageAccessClassifier.Classify(new RoomStageSignals(
                InRoom: probe.InRoom,
                OnStage: probe.OnStage,
                RequestPending: probe.RequestPending,
                RaiseHandAvailable: probe.RaiseHandAvailable,
                OpenStageAvailable: probe.OpenStageAvailable,
                InviteOnlyLabelVisible: probe.InviteOnlyVisible,
                UnmuteControlCount: probe.UnmuteCount,
                MuteControlCount: probe.MuteCount,
                MicrophoneEvidence: ToMicrophoneEvidence(probe.MicEvidence)));
            last = decision;

            switch (decision.Mode)
            {
                case StageAccessMode.AlreadyOnStage:
                    return decision;

                case StageAccessMode.OpenStage:
                {
                    var clicked = await ProbeRoomPagesAsync("openStage", ct);
                    if (clicked.Ambiguous)
                        return new(StageAccessMode.AmbiguousOrUnknown,
                            "more than one Open Stage control was visible; nothing was clicked");
                    if (clicked.Clicked)
                    {
                        SetRoomWorkflowStatus("Open Stage selected. Waiting for Clubdeck to confirm Stage access…", notify);
                        return decision;
                    }
                    return new(StageAccessMode.AmbiguousOrUnknown,
                        "an Open Stage control was visible but could not be clicked exactly once");
                }

                case StageAccessMode.DirectMic:
                {
                    if (!guard.TryClaimDirectMicClick())
                        return new(StageAccessMode.AmbiguousOrUnknown,
                            "a direct-microphone click was already attempted in this workflow; it is never retried");
                    var mic = await ProbeRoomPagesAsync("directMic", ct);
                    if (mic.Ambiguous)
                        return new(StageAccessMode.AmbiguousOrUnknown,
                            "more than one positively identified direct-microphone control was visible; nothing was clicked");
                    if (!mic.Clicked)
                        return new(StageAccessMode.AmbiguousOrUnknown,
                            "the direct-microphone control was identified but could not be clicked exactly once");
                    SetRoomWorkflowStatus("Direct microphone control clicked once. Verifying Stage membership and microphone state…", notify);
                    return decision;
                }

                case StageAccessMode.RequestToJoin:
                {
                    if (probe.RequestPending) return decision;
                    var requested = await ProbeRoomPagesAsync("request", ct);
                    if (requested.Ambiguous)
                        return new(StageAccessMode.AmbiguousOrUnknown,
                            "more than one Request to Join / Raise Hand control was visible; no request was sent");
                    if (requested.Clicked || requested.RequestPending || requested.OnStage)
                        return decision;
                    last = new(StageAccessMode.AmbiguousOrUnknown,
                        "a Request to Join / Raise Hand control was visible but the request was not confirmed");
                    break;
                }

                case StageAccessMode.InviteOnlyOrRestricted:
                    return decision;

                default:
                    // Ambiguous: keep observing inside the discovery window in case the room UI
                    // is still rendering, but never act on an unproven mode.
                    break;
            }

            await Task.Delay(1000, ct);
        }

        return last.Mode == StageAccessMode.AmbiguousOrUnknown
            ? last
            : new(StageAccessMode.AmbiguousOrUnknown, last.Reason);
    }

    private static MicrophoneEvidence ToMicrophoneEvidence(string value) => value switch
    {
        "stageEntry" => MicrophoneEvidence.StageEntry,
        "generic" => MicrophoneEvidence.Generic,
        _ => MicrophoneEvidence.None
    };

    private async Task<bool> WaitForStageRequestAsync(TimeSpan timeout, CancellationToken ct)
    {
        var until = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < until)
        {
            var probe = await ProbeRoomPagesAsync("request", ct);
            if (probe.Clicked || probe.RequestPending || probe.OnStage) return true;
            if (probe.Ambiguous)
                throw new InvalidOperationException("Multiple stage-request controls were found. No request was sent automatically.");

            // Never send Ctrl+Shift+R when Clubdeck does not expose a request control:
            // in Invite Only rooms that could be the wrong action or a blind toggle.
            await Task.Delay(1000, ct);
        }
        return false;
    }

    private async Task<bool> WaitForModeratorInvitationAsync(TimeSpan timeout, CancellationToken ct)
    {
        var until = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < until)
        {
            var probe = await ProbeRoomPagesAsync("accept", ct);
            if (probe.OnStage) return true;
            if (probe.Clicked)
            {
                SetRoomWorkflowStatus("The moderator's stage invitation was accepted. Confirming speaker access…", null);
                return true;
            }
            if (probe.Ambiguous)
                throw new InvalidOperationException("An invitation was visible but its Accept control was ambiguous. No button was clicked.");
            await Task.Delay(1200, ct);
        }
        return false;
    }

    private async Task<bool> WaitForStageConfirmationAsync(TimeSpan timeout, CancellationToken ct)
    {
        var until = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < until)
        {
            var probe = await ProbeRoomPagesAsync("inspect", ct);
            if (probe.OnStage) return true;
            await Task.Delay(1000, ct);
        }
        return false;
    }

    private async Task<MicrophoneResult> EnsureMicrophoneOpenAsync(CancellationToken ct)
    {
        var probe = await ProbeRoomPagesAsync("unmute", ct);
        if (probe.OnStage && probe.MicrophoneOpen) return MicrophoneResult.AlreadyOpen;
        if (probe.OnStage && probe.Clicked)
        {
            await Task.Delay(900, ct);
            var verify = await ProbeRoomPagesAsync("inspect", ct);
            if (verify.OnStage && verify.MicrophoneOpen) return MicrophoneResult.Opened;
        }
        return MicrophoneResult.NotVerified;
    }

    private async Task<RoomUiProbe> ProbeRoomPagesAsync(string mode, CancellationToken ct, string? sender = null, string? club = null)
    {
        var aggregate = new RoomUiProbe();
        var pages = await ListPagesAsync(ct);
        PageTarget? uniqueActionPage = null;
        var totalCandidates = 0;
        var shouldClick = mode is "join" or "request" or "accept" or "unmute" or "openStage" or "directMic";
        var inspectMode = shouldClick ? mode + "Check" : mode;

        foreach (var page in pages)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var session = await CdpSession.ConnectAsync(page.Ws, ct);
                var json = await session.EvalAsync(RoomScriptFor(inspectMode, sender, club), ct);
                if (string.IsNullOrWhiteSpace(json)) continue;
                var item = JsonSerializer.Deserialize<RoomUiProbe>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                if (item is null) continue;
                aggregate.InRoom |= item.InRoom;
                aggregate.RequestPending |= item.RequestPending;
                aggregate.OnStage |= item.OnStage;
                aggregate.MicrophoneMuted |= item.MicrophoneMuted;
                aggregate.MicrophoneOpen |= item.MicrophoneOpen;
                aggregate.RaiseHandAvailable |= item.RaiseHandAvailable;
                aggregate.OpenStageAvailable |= item.OpenStageAvailable;
                aggregate.InviteOnlyVisible |= item.InviteOnlyVisible;
                aggregate.UnmuteCount += item.UnmuteCount;
                aggregate.MuteCount += item.MuteCount;
                if (!string.IsNullOrEmpty(item.MicEvidence) && item.MicEvidence != "none")
                    aggregate.MicEvidence = aggregate.MicEvidence is "none" || aggregate.MicEvidence == item.MicEvidence
                        ? item.MicEvidence
                        : "mixed";
                if (item.AccessMode != "unknown") aggregate.AccessMode = item.AccessMode;
                totalCandidates += item.CandidateCount;
                aggregate.JoinRejected += item.JoinRejected;
                if (!string.IsNullOrEmpty(item.JoinNote)) aggregate.JoinNote = item.JoinNote;
                if (item.CandidateCount > 0) uniqueActionPage = page;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { }
        }

        if (!shouldClick || totalCandidates == 0) return aggregate;
        if (totalCandidates > 1)
        {
            aggregate.Ambiguous = true;
            return aggregate;
        }

        // Click only after checking every open Clubdeck page and proving there is exactly one candidate.
        if (uniqueActionPage is null) return aggregate;
        using (var session = await CdpSession.ConnectAsync(uniqueActionPage.Ws, ct))
        {
            var json = await session.EvalAsync(RoomScriptFor(mode, sender, club), ct);
            var clicked = JsonSerializer.Deserialize<RoomUiProbe>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (clicked is not null)
            {
                aggregate.Clicked = clicked.Clicked;
                aggregate.ActionLabel = clicked.ActionLabel;
                aggregate.OnStage |= clicked.OnStage;
                aggregate.InRoom |= clicked.InRoom;
                aggregate.RequestPending |= clicked.RequestPending;
                aggregate.MicrophoneMuted |= clicked.MicrophoneMuted;
                aggregate.MicrophoneOpen |= clicked.MicrophoneOpen;
                aggregate.RaiseHandAvailable |= clicked.RaiseHandAvailable;
                aggregate.OpenStageAvailable |= clicked.OpenStageAvailable;
                aggregate.InviteOnlyVisible |= clicked.InviteOnlyVisible;
                if (clicked.UnmuteCount > 0) aggregate.UnmuteCount = clicked.UnmuteCount;
                if (clicked.MuteCount > 0) aggregate.MuteCount = clicked.MuteCount;
                if (!string.IsNullOrEmpty(clicked.MicEvidence) && clicked.MicEvidence != "none")
                    aggregate.MicEvidence = clicked.MicEvidence;
                if (clicked.AccessMode != "unknown") aggregate.AccessMode = clicked.AccessMode;
            }
        }
        return aggregate;
    }

    private enum MicrophoneResult { Opened, AlreadyOpen, NotVerified }
    private sealed class RoomUiProbe
    {
        public RoomUiProbe() { }
        public bool Clicked { get; set; }
        public bool InRoom { get; set; }
        public bool RequestPending { get; set; }
        public bool OnStage { get; set; }
        public bool MicrophoneMuted { get; set; }
        public bool MicrophoneOpen { get; set; }
        public bool Ambiguous { get; set; }
        public int CandidateCount { get; set; }
        public string ActionLabel { get; set; } = "";
        public string AccessMode { get; set; } = "unknown";
        public int JoinRejected { get; set; }
        public string JoinNote { get; set; } = "";

        // v7 Stage-access evidence. These are read straight from the page; nothing is inferred.
        public bool RaiseHandAvailable { get; set; }
        public bool OpenStageAvailable { get; set; }
        public bool InviteOnlyVisible { get; set; }
        public int UnmuteCount { get; set; }
        public int MuteCount { get; set; }
        public string MicEvidence { get; set; } = "none";
    }

    private static string RoomScriptFor(string mode, string? sender, string? club) => RoomWorkflowScript
        .Replace("__MODE__", JsonSerializer.Serialize(mode))
        .Replace("__SENDER__", JsonSerializer.Serialize(sender ?? ""))
        .Replace("__CLUB__", JsonSerializer.Serialize(club ?? ""));

#if CDMP_LINUX
    private static Task<string?> SetClipboardTextStaAsync(string text) => LinuxPlatform.SetClipboardTextAsync(text);
#else
    private static Task<string?> SetClipboardTextStaAsync(string text)
    {
        var completion = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                string? previous = null;
                try
                {
                    if (Clipboard.ContainsText())
                    {
                        var oldText = Clipboard.GetText(TextDataFormat.UnicodeText);
                        if (!string.IsNullOrEmpty(oldText)) previous = oldText;
                    }
                }
                catch { /* Clipboard may be temporarily locked by another process. */ }

                // Retry briefly because Windows clipboard access can be transiently busy.
                Exception? lastError = null;
                for (var attempt = 0; attempt < 8; attempt++)
                {
                    try
                    {
                        Clipboard.SetText(text, TextDataFormat.UnicodeText);
                        completion.TrySetResult(previous);
                        return;
                    }
                    catch (Exception ex)
                    {
                        lastError = ex;
                        Thread.Sleep(40);
                    }
                }
                throw new InvalidOperationException("Could not place the Clubhouse link on the Windows clipboard.", lastError);
            }
            catch (Exception ex)
            {
                completion.TrySetException(ex);
            }
        })
        {
            IsBackground = true,
            Name = "Clubdeck link paste clipboard"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }
#endif

    public static void ValidateRoomUrl(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 2048 ||
            !Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps ||
            !(uri.IdnHost.Equals("clubhouse.com", StringComparison.OrdinalIgnoreCase) ||
              uri.IdnHost.EndsWith(".clubhouse.com", StringComparison.OrdinalIgnoreCase)))
        {
            throw new ArgumentException("Enter a valid HTTPS Clubhouse link, such as https://www.clubhouse.com/room/…");
        }
    }

    public async Task<string> DumpTreeAsync(CancellationToken ct = default) => SaveDump(await DumpAllAsync(ct));

    private static string SaveDump(string text)
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ClubdeckMediaPlayer", "clubdeck-ui-dump.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    private sealed record PageTarget(string Ws, string Url, string Title);

    private async Task<List<PageTarget>> ListPagesAsync(CancellationToken ct)
    {
        var list = new List<PageTarget>();
        try
        {
            var json = await Http.GetStringAsync($"http://127.0.0.1:{CdpPort}/json", ct);
            using var doc = JsonDocument.Parse(json);
            foreach (var target in doc.RootElement.EnumerateArray())
            {
                var type = target.TryGetProperty("type", out var typeNode) ? typeNode.GetString() : "";
                var url = target.TryGetProperty("url", out var urlNode) ? urlNode.GetString() ?? "" : "";
                var title = target.TryGetProperty("title", out var titleNode) ? titleNode.GetString() ?? "" : "";
                if (type == "page" && !url.StartsWith("devtools:", StringComparison.OrdinalIgnoreCase) &&
                    target.TryGetProperty("webSocketDebuggerUrl", out var ws) && !string.IsNullOrEmpty(ws.GetString()))
                    list.Add(new PageTarget(ws.GetString()!, url, title));
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { }
        return list;
    }

    private async Task<string?> FindPageAsync(CancellationToken ct) => (await ListPagesAsync(ct)).FirstOrDefault()?.Ws;

    /// <summary>Checks the CDP debug port configured for this watcher instance.</summary>
    public Task<bool> IsDebugPortReachableAsync() => IsConfiguredDebugPortOpenAsync();

    private async Task<bool> IsConfiguredDebugPortOpenAsync()
    {
        try
        {
            using var response = await Http.GetAsync($"http://127.0.0.1:{CdpPort}/json/version");
            return response.IsSuccessStatusCode;
        }
        catch { return false; }
    }

    public static async Task<bool> IsDebugPortOpenAsync()
    {
        try
        {
            using var response = await Http.GetAsync($"http://127.0.0.1:{DebugPort}/json/version");
            return response.IsSuccessStatusCode;
        }
        catch { return false; }
    }

    private static IEnumerable<Process> ClubdeckProcesses() =>
        Process.GetProcesses().Where(p =>
            p.ProcessName.Contains("clubdeck", StringComparison.OrdinalIgnoreCase) &&
            !p.ProcessName.Equals("ClubdeckMediaPlayer", StringComparison.OrdinalIgnoreCase)
#if CDMP_LINUX
            // Linux truncates process names to 15 characters ("ClubdeckMediaPl").
            && !p.ProcessName.StartsWith("ClubdeckMediaPl", StringComparison.OrdinalIgnoreCase)
            && p.Id != Environment.ProcessId
#endif
            );

    public static bool IsClubdeckRunning() => ClubdeckProcesses().Any();

#if CDMP_LINUX
    public static string? FindClubdeckPath() => LinuxPlatform.FindClubdeckPath(ClubdeckProcesses());

    public static void Launch(string exePath) => LinuxPlatform.LaunchClubdeck(exePath, DebugPort);

    /// <summary>Launches Clubdeck on this watcher instance's configured CDP port.</summary>
    public void LaunchClubdeck(string exePath) => LinuxPlatform.LaunchClubdeck(exePath, CdpPort);
#else
    public static string? FindClubdeckPath()
    {
        foreach (var p in ClubdeckProcesses())
        {
            try
            {
                var path = p.MainModule?.FileName;
                if (!string.IsNullOrWhiteSpace(path)) return path;
            }
            catch { }
        }
        return null;
    }

    public static void Launch(string exePath)
    {
        Process.Start(new ProcessStartInfo(exePath, $"--remote-debugging-port={DebugPort}")
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(exePath)!
        });
    }
#endif

    public void Dispose()
    {
        Stop();
        StopPingMonitor();
        StopProcessWatch();
        CancelRoomJoinWorkflow();
        _roomWorkflowCts?.Dispose();
        _roomWorkflowCts = null;
    }

    private sealed record ClickPoint(string Key, double X, double Y);
    private sealed record ScanResult(List<string> Keys, ClickPoint? Next);

    private sealed class CdpSession : IDisposable
    {
        private readonly ClientWebSocket _ws = new();
        private readonly SemaphoreSlim _gate = new(1, 1);
        private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(15);
        private int _id;

        public static async Task<CdpSession> ConnectAsync(string url, CancellationToken ct)
        {
            var session = new CdpSession();
            // .NET sends a WebSocket ping every 30 s by default. Chromium's DevTools socket does not answer pings and
            // closes the connection instead ("remote party closed the WebSocket without completing the close handshake").
            session._ws.Options.KeepAliveInterval = TimeSpan.Zero;
            try { await session._ws.ConnectAsync(new Uri(url), ct); }
            catch { session.Dispose(); throw; }
            return session;
        }

        public async Task<string> EvalAsync(string expression, CancellationToken ct, bool awaitPromise = false)
        {
            var result = await CallAsync("Runtime.evaluate", new { expression, returnByValue = true, awaitPromise }, ct);
            if (result.ValueKind != JsonValueKind.Object) return "";
            if (result.TryGetProperty("exceptionDetails", out var details))
                throw new InvalidOperationException("Page script error: " + (details.TryGetProperty("text", out var text) ? text.GetString() : "unknown"));
            if (result.TryGetProperty("result", out var inner) && inner.TryGetProperty("value", out var value) && value.ValueKind == JsonValueKind.String)
                return value.GetString() ?? "";
            return "";
        }

        public async Task ClickAsync(double x, double y, CancellationToken ct)
        {
            await CallAsync("Input.dispatchMouseEvent", new { type = "mouseMoved", x, y }, ct);
            await CallAsync("Input.dispatchMouseEvent", new { type = "mousePressed", x, y, button = "left", clickCount = 1 }, ct);
            await CallAsync("Input.dispatchMouseEvent", new { type = "mouseReleased", x, y, button = "left", clickCount = 1 }, ct);
        }

        public Task InsertTextAsync(string text, CancellationToken ct) =>
            CallAsync("Input.insertText", new { text }, ct);

        public async Task PressEnterAsync(CancellationToken ct)
        {
            await CallAsync("Input.dispatchKeyEvent", new
            {
                type = "keyDown", key = "Enter", code = "Enter",
                windowsVirtualKeyCode = 13, nativeVirtualKeyCode = 13
            }, ct);
            await CallAsync("Input.dispatchKeyEvent", new
            {
                type = "keyUp", key = "Enter", code = "Enter",
                windowsVirtualKeyCode = 13, nativeVirtualKeyCode = 13
            }, ct);
        }

        public async Task PressCtrlAAsync(CancellationToken ct)
        {
            await CallAsync("Input.dispatchKeyEvent", new
            {
                type = "keyDown", key = "a", code = "KeyA",
                windowsVirtualKeyCode = 65, nativeVirtualKeyCode = 65, modifiers = 2
            }, ct);
            await CallAsync("Input.dispatchKeyEvent", new
            {
                type = "keyUp", key = "a", code = "KeyA",
                windowsVirtualKeyCode = 65, nativeVirtualKeyCode = 65, modifiers = 2
            }, ct);
        }

        public async Task PressCtrlVAsync(CancellationToken ct)
        {
            await CallAsync("Input.dispatchKeyEvent", new
            {
                type = "keyDown", key = "v", code = "KeyV",
                windowsVirtualKeyCode = 86, nativeVirtualKeyCode = 86, modifiers = 2
            }, ct);
            await CallAsync("Input.dispatchKeyEvent", new
            {
                type = "keyUp", key = "v", code = "KeyV",
                windowsVirtualKeyCode = 86, nativeVirtualKeyCode = 86, modifiers = 2
            }, ct);
        }

        private async Task<JsonElement> CallAsync(string method, object parameters, CancellationToken ct)
        {
            await _gate.WaitAsync(ct);
            try
            {
                if (_ws.State != WebSocketState.Open)
                    throw new InvalidOperationException("The Clubdeck debugging connection is not open.");

                var id = Interlocked.Increment(ref _id);
                var payload = JsonSerializer.SerializeToUtf8Bytes(new { id, method, @params = parameters });
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(CallTimeout);
                try
                {
                    await _ws.SendAsync(new ArraySegment<byte>(payload), WebSocketMessageType.Text, true, timeout.Token);
                    var buffer = new byte[64 * 1024];
                    while (true)
                    {
                        using var ms = new MemoryStream();
                        WebSocketReceiveResult received;
                        do
                        {
                            received = await _ws.ReceiveAsync(new ArraySegment<byte>(buffer), timeout.Token);
                            if (received.MessageType == WebSocketMessageType.Close)
                                throw new InvalidOperationException("Clubdeck closed the debugging connection.");
                            ms.Write(buffer, 0, received.Count);
                        } while (!received.EndOfMessage);

                        using var doc = JsonDocument.Parse(ms.ToArray());
                        var root = doc.RootElement;
                        if (!root.TryGetProperty("id", out var idNode) || idNode.ValueKind != JsonValueKind.Number || idNode.GetInt32() != id) continue;
                        if (root.TryGetProperty("error", out var error))
                            throw new InvalidOperationException("Debugger error: " + (error.TryGetProperty("message", out var message) ? message.GetString() : "unknown"));
                        return root.TryGetProperty("result", out var resultNode) ? resultNode.Clone() : default;
                    }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new TimeoutException(
                        $"Clubdeck did not answer the debugger request '{method}' within {(int)CallTimeout.TotalSeconds} s.");
                }
            }
            finally
            {
                _gate.Release();
            }
        }

        public void Dispose() => _ws.Dispose();
    }

    private const string PingMonitorScript = """
(() => {
  if (!window.__cdPingMon || window.__cdPingMon.v !== 6) {
    if (window.__cdPingMon && window.__cdPingMon.observer) { try { window.__cdPingMon.observer.disconnect(); } catch (e) { } }
    const CFG = Object.assign({
      STABLE_MS: 1500, EMPTY_BASELINE_MS: 6000, ADOPT_MS: 120000, RETAIN_MS: 600000,
      TOGGLE_GAP_MS: 15000, TOGGLE_MAX: 2, TOGGLE_COOLDOWN_MS: 300000, OBSERVER_THROTTLE_MS: 150, MAX_AGE_S: 180,
      REFRESH_MS: 60000, REFRESH_REOPEN_MS: 1500, REFRESH_AFTER_EVENT_MS: 5000, SKIP_WHEN_HIDDEN: false,
      ACTIVITY_RETAIN_MS: 86400000, ACTIVITY_MAX: 5000
    }, window.__cdPingCfg || {});
    const norm = s => (s || '').replace(/\s+/g, ' ').trim().normalize('NFC');
    const visible = e => { const r = e.getBoundingClientRect(); return r.width > 0 && r.height > 0 && getComputedStyle(e).visibility !== 'hidden'; };
    const now0 = Date.now();
    const M = window.__cdPingMon = {
      v: 6, installedAt: now0, seq: 0, ids: new WeakMap(), rows: new Map(), orphans: new Map(), events: [],
      baseline: false, baselineAt: 0, lastNewAt: now0, lastEventAt: 0, panelReadyAt: 0, toggleAttempts: 0, lastToggleAt: 0,
      refreshPhase: 'idle', lastRefreshAt: now0, refreshCount: 0,
      panel: 'unknown', isClubdeck: false, visibleRows: 0, observer: null, timer: 0, scans: 0,
      activitySeen: new Map(), lastDeepTitleScan: 0, titleEl: null
    };

    M.dbg = { refreshes: 0, failures: 0, lastRefreshAt: now0, lastSkipReason: 'init', cycles: [], eventsPushed: 0, eventsLog: [] };
    M.reportedIds = new Set();

    const timeOf = row => {
      const isTime = e => !!(e && e.classList && e.classList.contains('notification_time_ago_cell'));
      let t = isTime(row.previousElementSibling) ? row.previousElementSibling : (isTime(row.nextElementSibling) ? row.nextElementSibling : null);
      if (!t && row.parentElement && row.parentElement.querySelectorAll('.notification_message_cell').length === 1)
        t = row.parentElement.querySelector('.notification_time_ago_cell');
      return t ? norm(t.textContent) : '';
    };
    const parseAge = label => {
      const t = label.toLowerCase();
      if (!t) return null;
      if (/^(now|just now|a moment ago|a few seconds ago|less than a minute ago)$/.test(t)) return 0;
      let m;
      if ((m = t.match(/(\d+)\s*(?:s|sec|secs|second|seconds)\b/))) return +m[1];
      if ((m = t.match(/(\d+)\s*(?:m|min|mins|minute|minutes)\b/))) return +m[1] * 60;
      if ((m = t.match(/(\d+)\s*(?:h|hr|hrs|hour|hours)\b/))) return +m[1] * 3600;
      if ((m = t.match(/(\d+)\s*(?:d|day|days|w|wk|wks|week|weeks)\b/))) return +m[1] * 86400;
      if (/yesterday/.test(t)) return 86400;
      if (/^an? (minute|hour|day|week) ago$/.test(t)) return t.includes('minute') ? 60 : t.includes('hour') ? 3600 : 86400;
      return null;
    };
    const panelTitle = now => {
      if (M.titleEl && document.contains(M.titleEl) && visible(M.titleEl)) return M.titleEl;
      const quick = Array.from(document.querySelectorAll('.user_list_header_title, h1, h2, h3'))
        .find(e => norm(e.textContent).toLowerCase() === 'recent activities' && visible(e));
      if (quick) { M.titleEl = quick; return quick; }
      // The plain-div fallback walks much of the app; do it at most once every 5 s.
      if (now - M.lastDeepTitleScan < 5000) return null;
      M.lastDeepTitleScan = now;
      const deep = Array.from(document.querySelectorAll('div')).find(e => e.children.length === 0 &&
        norm(e.textContent).toLowerCase() === 'recent activities' && visible(e)) || null;
      if (deep) M.titleEl = deep;
      return deep;
    };
    const findToggle = () => Array.from(document.querySelectorAll('a,button,[role="button"]')).find(e => {
      const label = [e.getAttribute('title'), e.getAttribute('aria-label'), e.textContent].filter(Boolean).join(' ').toLowerCase();
      return label.includes('toggle notifications') && visible(e);
    }) || null;
    // Clubdeck stores the stable activity id and the activity's real timestamp on the
    // notification cell. Prefer them over DOM ids and text so a panel refresh or React
    // remount can never make the same Ping look new or make an old Ping look fresh.
    const activityInfoOf = el => {
      try {
        const holder = el.closest('[data-notification]') || el.querySelector('[data-notification]');
        if (!holder) return { id: '', age: null };
        const raw = holder.getAttribute('data-notification');
        if (!raw) return { id: '', age: null };
        const parsed = JSON.parse(raw);
        const id = typeof parsed.activity_id === 'string' ? parsed.activity_id : '';
        let age = null;
        if (typeof parsed.timestamp === 'string') {
          const at = Date.parse(parsed.timestamp);
          if (!Number.isNaN(at)) age = Math.max(0, Math.round((Date.now() - at) / 1000));
        }
        return { id, age };
      } catch (e) { return { id: '', age: null }; }
    };
    const hasActivity = id => !!id && M.activitySeen.has(id);
    const markActivity = (id, at) => { if (id) M.activitySeen.set(id, at || Date.now()); };

    const stableKey = text => {
      const sm = text.match(/^(.+?)\s+pinged you into\b/i);
      const displayName = sm ? norm(sm[1]) : '';
      if (!displayName) return '';
      const afterPing = text.slice(sm[0].length);
      const roomTitle = afterPing.split(/ from | happening now| but you missed it/)[0];
      const cm = text.match(/\bfrom\s+(.+?)(?:\s*,|\s+happening now|\s+but you missed it|\.?\s*$)/i);
      const club = cm ? norm(cm[1]) : '';
      return displayName.toLowerCase() + '\u241f' + club.toLowerCase() + '\u241f' + norm(roomTitle).toLowerCase();
    };

    const origPush = M.events.push.bind(M.events);
    M.events.push = (...items) => {
      M.dbg.eventsPushed += items.length;
      for (const e of items) M.dbg.eventsLog.push({ at: Date.now(), activityId: e.activityId || '', ageSeconds: e.ageSeconds, text: (e.text || '').slice(0, 90) });
      return origPush(...items);
    };

    M.scan = () => {
      M.scans++;
      const now = Date.now();
      const rowEls = Array.from(document.querySelectorAll('.notification_message_cell')).filter(visible);
      M.visibleRows = rowEls.length;
      if (rowEls.length && !M.panelReadyAt) M.panelReadyAt = now;
      const present = new Set();
      const fresh = [];
      for (const el of rowEls) {
        const text = norm(el.innerText || el.textContent);
        const key = stableKey(text);
        let id = M.ids.get(el);
        if (id === undefined) {
          id = ++M.seq; M.ids.set(el, id); el.setAttribute('data-cdp-ping-id', String(id));
        }
        const info = M.rows.get(id);
        if (!info) {
          fresh.push({ el, id, text, key });
        } else {
          info.key = key; info.lastSeen = now; info.gone = 0;
        }
        present.add(id);
      }
      for (const [id, info] of M.rows) {
        if (present.has(id)) continue;
        if (!info.gone) {
          info.gone = now;
          if (!M.orphans.has(info.key)) M.orphans.set(info.key, []);
          M.orphans.get(info.key).push(now);
        } else if (now - info.gone > CFG.RETAIN_MS) {
          M.rows.delete(id);
          M.reportedIds.delete(id);
        }
      }
      for (const f of fresh) {
        const info = { key: f.key, firstSeen: now, lastSeen: now, gone: 0 };
        M.rows.set(f.id, info);
        if (!M.baseline) continue;
        const act = activityInfoOf(f.el);
        const activityId = act.id;
        // A remount of a notification that was already handled (or a stale row that was
        // already judged) is never a new Ping.
        if (hasActivity(activityId)) { M.reportedIds.add(f.id); continue; }
        const time = timeOf(f.el);
        const age = act.age !== null ? act.age : parseAge(time);
        const active = !!f.text.match(/^(.+?)\s+pinged you into\b/i) && /happening now/i.test(f.text) && !/missed it/i.test(f.text);
        // The payload timestamp is authoritative. Clubdeck sometimes keeps an eight-day-old
        // activity labelled "happening now" with no time cell; clicking it opens a dead room
        // and can blank the page. Only fresh active Pings may leave the page.
        if (!active || age === null || age > CFG.MAX_AGE_S) {
          if (active) markActivity(activityId, now);
          M.reportedIds.add(f.id);
          M.dbg.skipped = (M.dbg.skipped || 0) + 1;
          continue;
        }
        // Orphan adoption is only a fallback for legacy rows with no activity id. When an
        // activity id is present it is authoritative: identical historical rows create
        // hundreds of orphan slots, and adopting a new Ping as one silently swallowed it.
        const slots = activityId ? [] : (M.orphans.get(f.key) || []).filter(t => now - t <= CFG.ADOPT_MS);
        if (slots.length) {
          slots.shift(); M.orphans.set(f.key, slots);
          M.reportedIds.add(f.id); continue;
        }
        const cm = f.text.match(/\bfrom\s+(.+?)(?:\s*,|\s+happening now|\s+but you missed it|\.?\s*$)/i);
        M.events.push({
          id: f.id, activityId: activityId, displayName: f.text.match(/^(.+?)\s+pinged you into\b/i)?.[1] || '',
          club: cm ? norm(cm[1]) : '', text: f.text, timeAgo: time, ageSeconds: age,
          active: true, stale: false, at: now
        });
        markActivity(activityId, now);
        M.reportedIds.add(f.id);
      }
      if (M.baseline) {
        // Safety net for rows that were already in the DOM before the baseline. Anything first
        // seen at or before the baseline is history and must never be emitted.
        for (const el of rowEls) {
          const id = M.ids.get(el);
          if (id === undefined || M.reportedIds.has(id)) continue;
          const info = M.rows.get(id);
          if (!info || info.firstSeen <= M.baselineAt) { M.reportedIds.add(id); continue; }
          const text = norm(el.innerText || el.textContent);
          if (!/happening now/i.test(text) || /missed it/i.test(text) || !/^(.+?)\s+pinged you into\b/i.test(text)) {
            M.reportedIds.add(id); continue;
          }
          const act = activityInfoOf(el);
          if (hasActivity(act.id)) { M.reportedIds.add(id); continue; }
          const time = timeOf(el);
          const age = act.age !== null ? act.age : parseAge(time);
          if (age === null || age > CFG.MAX_AGE_S) {
            if (act.id) markActivity(act.id, now);
            M.reportedIds.add(id); continue;
          }
          const key = stableKey(text);
          const slots = act.id ? [] : (M.orphans.get(key) || []).filter(t => now - t <= CFG.ADOPT_MS);
          if (slots.length) {
            slots.shift(); M.orphans.set(key, slots);
            M.reportedIds.add(id); continue;
          }
          const cm = text.match(/\bfrom\s+(.+?)(?:\s*,|\s+happening now|\s+but you missed it|\.?\s*$)/i);
          M.events.push({
            id: id, activityId: act.id, displayName: text.match(/^(.+?)\s+pinged you into\b/i)?.[1] || '',
            club: cm ? norm(cm[1]) : '', text: text, timeAgo: time, ageSeconds: age,
            active: true, stale: false, at: now
          });
          markActivity(act.id, now);
          M.reportedIds.add(id);
        }
      }
      if (!M.baseline) {
        if (fresh.length) M.lastNewAt = now;
        if (rowEls.length > 0 && now - M.lastNewAt >= CFG.STABLE_MS) {
          M.baseline = true; M.baselineAt = now;
          // Everything visible at the baseline is history, including rows that arrived during
          // the short settling window. Mark it before any later scan can treat it as new.
          for (const el of rowEls) {
            const id = M.ids.get(el);
            if (id !== undefined) M.reportedIds.add(id);
            markActivity(activityInfoOf(el).id, now);
          }
        } else if (rowEls.length === 0 && M.panelReadyAt && now - M.panelReadyAt >= CFG.EMPTY_BASELINE_MS) {
          M.baseline = true; M.baselineAt = now;
        }
      }
      if (M.events.length) M.lastEventAt = now;
      // Bound the bookkeeping so a long-running monitor cannot grow without limit.
      if (M.scans % 75 === 0) {
        for (const [key, times] of M.orphans) {
          const keep = times.filter(t => now - t <= CFG.ADOPT_MS);
          if (keep.length) M.orphans.set(key, keep); else M.orphans.delete(key);
        }
        if (M.activitySeen.size > CFG.ACTIVITY_MAX) {
          const cutoff = now - CFG.ACTIVITY_RETAIN_MS;
          for (const [key, at] of M.activitySeen) if (at < cutoff) M.activitySeen.delete(key);
        }
      }
    };

    M.ensurePanel = allowToggle => {
      const now = Date.now();
      if (M.refreshPhase === 'closing') { M.panel = 'refreshing'; return; }
      if (M.refreshPhase === 'reopened') { M.refreshPhase = 'idle'; return; }
      const ready = Array.from(document.querySelectorAll('.notification_message_cell')).some(visible) || !!panelTitle(now);
      const toggle = ready ? null : findToggle();
      M.isClubdeck = ready || !!toggle;
      if (ready) { M.toggleAttempts = 0; M.panel = 'ready'; if (!M.panelReadyAt) M.panelReadyAt = now; return; }
      M.panelReadyAt = 0;
      if (!toggle) { M.panel = M.isClubdeck ? 'opening' : 'no-toggle'; return; }
      if (!allowToggle) { M.panel = 'paused'; return; }
      if (M.toggleAttempts >= CFG.TOGGLE_MAX) {
        if (now - M.lastToggleAt < CFG.TOGGLE_COOLDOWN_MS) { M.panel = 'unavailable'; return; }
        M.toggleAttempts = 0;
      }
      if (now - M.lastToggleAt < CFG.TOGGLE_GAP_MS) { M.panel = 'opening'; return; }
      toggle.click(); M.toggleAttempts++; M.lastToggleAt = now; M.panel = 'opening';
    };

    M.refresh = allowToggle => {
      const now = Date.now();
      const skip = r => { M.dbg.lastSkipReason = r; };
      if (M.refreshPhase === 'closing') {
        if (now - M.dbg.lastRefreshAt >= CFG.REFRESH_REOPEN_MS) {
          const t = findToggle();
          if (t) { t.click(); M.refreshPhase = 'reopened'; M.dbg.cycles.push({ at: now, phase: 'reopened' }); }
          else if (now - M.dbg.lastRefreshAt >= CFG.REFRESH_REOPEN_MS * 10) { M.refreshPhase = 'idle'; M.dbg.failures++; skip('reopen-toggle-missing'); }
        }
        return;
      }
      if (!allowToggle) return skip('allowToggle-false');
      if (CFG.SKIP_WHEN_HIDDEN && document.hidden) return skip('document-hidden');
      if (!M.baseline) return skip('no-baseline');
      if (M.panel !== 'ready') return skip('panel-' + M.panel);
      if (M.visibleRows === 0) return skip('no-rows');
      if (M.lastEventAt && now - M.lastEventAt < CFG.REFRESH_AFTER_EVENT_MS) return skip('recent-event');
      if (now - M.dbg.lastRefreshAt < CFG.REFRESH_MS) return skip('interval');
      const t = findToggle();
      if (!t) { M.dbg.failures++; return skip('toggle-not-found'); }
      t.click();
      M.refreshPhase = 'closing';
      M.dbg.lastRefreshAt = now;
      M.dbg.refreshes++;
      M.dbg.cycles.push({ at: now, phase: 'closed' });
      skip('fired');
    };

    M.tick = allowToggle => {
      // Read before refreshing: a notification that arrived just before the 60 s panel
      // refresh must be reported before its row is unmounted and re-created.
      M.ensurePanel(allowToggle);
      M.scan();
      M.refresh(allowToggle);
      return JSON.stringify({ ok: true, isClubdeck: M.isClubdeck, panel: M.panel, baseline: M.baseline, rows: M.visibleRows, refreshes: M.dbg.refreshes, skipped: M.dbg.skipped || 0, events: M.events.splice(0) });
    };

    M.observer = new MutationObserver(() => {
      if (M.timer) return;
      M.timer = setTimeout(() => { M.timer = 0; try { M.scan(); } catch (e) { } }, CFG.OBSERVER_THROTTLE_MS);
    });
    M.observer.observe(document.documentElement, { childList: true, subtree: true, characterData: true });
  }
  return window.__cdPingMon.tick(__ALLOW_TOGGLE__);
})()
""";

    private const string PingNotificationClickScript = """
(() => {
  const domId = __DOM_ID__, expectedName = __DISPLAY_NAME__;
  const norm = s => (s || '').replace(/\s+/g, ' ').trim().normalize('NFC');
  const visible = e => { const r = e.getBoundingClientRect(); return r.width > 0 && r.height > 0 && getComputedStyle(e).visibility !== 'hidden'; };
  const analyze = e => {
    const text = norm(e.innerText || e.textContent);
    const m = text.match(/^(.+?)\s+pinged you into\b/i);
    return { text, name: m ? norm(m[1]) : '', active: /happening now/i.test(text) && !/missed it/i.test(text) };
  };
  const same = (a, b) => a.toLocaleLowerCase() === b.toLocaleLowerCase();
  const rows = Array.from(document.querySelectorAll('.notification_message_cell')).filter(visible);
  let row = rows.find(e => e.getAttribute('data-cdp-ping-id') === String(domId));
  let via = 'id';
  if (!row) {   // Clubdeck re-rendered the list between detection and click: re-match the same sender's active Ping.
    row = rows.find(e => { const a = analyze(e); return a.name && same(a.name, norm(expectedName)) && a.active; });
    via = 'rematch';
  }
  if (!row) return JSON.stringify({ clicked: false, reason: 'notification-not-found' });
  const a = analyze(row);
  if (!a.name || !same(a.name, norm(expectedName))) return JSON.stringify({ clicked: false, reason: 'display-name-mismatch' });
  if (!a.active) return JSON.stringify({ clicked: false, reason: 'not-active-ping' });
  row.scrollIntoView({ block: 'center' });
  // The notification cell itself carries the app's click handler; dispatch the click through the DOM.
  row.click();
  return JSON.stringify({ clicked: true, method: 'dom-click', via });
})()
""";

    private const string PingEvidenceScript = """
(() => {
  const id = __DOM_ID__;
  const norm = s => (s || '').replace(/\s+/g, ' ').trim();
  const row = Array.from(document.querySelectorAll('.notification_message_cell')).find(e => e.getAttribute('data-cdp-ping-id') === String(id));
  if (!row) return JSON.stringify({ found: false });
  const SKIP = { children: 1, stateNode: 1, return: 1, alternate: 1, _owner: 1, memoizedState: 1, updateQueue: 1, dependencies: 1, pendingProps: 1, ref: 1, _debugOwner: 1, _debugSource: 1 };
  const SECRET = /token|phone|email|auth|session|secret|password|cookie/i;
  const safe = (v, depth) => {
    if (v === null || v === undefined) return v;
    const t = typeof v;
    if (t === 'string') return v.slice(0, 200);
    if (t === 'number' || t === 'boolean') return v;
    if (t === 'function' || t === 'symbol') return undefined;
    if (v.nodeType) return '[DOM ' + (v.nodeName || '') + ']';
    if (depth >= 3) return '[depth]';
    if (Array.isArray(v)) return v.slice(0, 8).map(x => safe(x, depth + 1));
    const out = {};
    for (const k of Object.keys(v).slice(0, 20)) {
      if (SKIP[k]) continue;
      if (SECRET.test(k)) { out[k] = '[redacted]'; continue; }
      try { const s = safe(v[k], depth + 1); if (s !== undefined) out[k] = s; } catch (e) { }
    }
    return out;
  };
  const attrsOf = e => { const o = {}; for (const a of Array.from(e.attributes)) if (a.name !== 'style') o[a.name] = a.value.slice(0, 200); return o; };
  const chain = [], framework = {};
  let e = row;
  for (let i = 0; e && i < 7; i++, e = e.parentElement) {
    chain.push({ tag: e.tagName.toLowerCase(), attrs: attrsOf(e), cursor: getComputedStyle(e).cursor });
    if (i > 4) continue;
    for (const k of Object.getOwnPropertyNames(e)) {
      if (!/^(__react|__vue|_vnode|__svelte|__k$|__v$)/.test(k)) continue;
      try {
        if (/^__reactFiber/.test(k)) {
          const fibers = []; let f = e[k];
          for (let n = 0; f && n < 5; n++, f = f.return) fibers.push({ type: typeof f.type === 'string' ? f.type : (f.type && (f.type.displayName || f.type.name)) || '', key: f.key, props: safe(f.memoizedProps, 1) });
          framework[i + ':' + k.slice(0, 14)] = fibers;
        } else framework[i + ':' + k.slice(0, 14)] = safe(e[k], 0);
      } catch (err) { }
    }
  }
  const links = Array.from(row.querySelectorAll('[href],[data-room],[data-channel],[data-id],[data-href]')).slice(0, 10).map(x => attrsOf(x));
  const prev = row.previousElementSibling;
  return JSON.stringify({
    found: true, capturedAt: new Date().toISOString(), url: location.href, text: norm(row.textContent),
    timeCell: prev ? { cls: prev.className, html: prev.outerHTML.slice(0, 800) } : null,
    rowHtml: row.outerHTML.slice(0, 4000), chain, framework, links
  }, null, 1);
})()
""";

    private const string RoomDiscoveryScript = """
(() => {
  // Reads the room list Clubdeck is already showing (its own React state) instead of calling any API.
  const MAX_FIBERS = 60000, MAX_DEPTH = 4, MAX_ROOMS = 200;
  const isRoom = o => !!o && typeof o === 'object' && typeof o.channel === 'string' && /^[A-Za-z0-9]{6,20}$/.test(o.channel) &&
    (typeof o.topic === 'string' || Array.isArray(o.users) || (o.club !== undefined && o.club !== null));
  const found = new Map();
  const seen = new WeakSet();
  const scan = (v, depth) => {
    if (!v || typeof v !== 'object' || depth > MAX_DEPTH || v.nodeType || seen.has(v)) return;
    seen.add(v);
    if (Array.isArray(v)) { for (const x of v.slice(0, 400)) scan(x, depth + 1); return; }
    if (isRoom(v)) { if (!found.has(v.channel)) found.set(v.channel, v); return; }
    let n = 0;
    for (const k of Object.keys(v)) { if (++n > 40) break; let c; try { c = v[k]; } catch (e) { continue; } if (c && typeof c === 'object') scan(c, depth + 1); }
  };
  const keyOf = (o, p) => Object.getOwnPropertyNames(o).find(k => k.startsWith(p));
  let root = null;
  const rootEl = document.getElementById('root') || document.body;
  const ck = keyOf(rootEl, '__reactContainer$');
  if (ck) root = rootEl[ck];
  if (!root && rootEl._reactRootContainer) { const rc = rootEl._reactRootContainer; root = (rc._internalRoot && rc._internalRoot.current) || rc.current || null; }
  if (!root) {
    const el = document.querySelector('.channels, .channel') || document.querySelector('#root *');
    const fk = el && keyOf(el, '__reactFiber$');
    let f = fk ? el[fk] : null;
    while (f && f.return) f = f.return;
    root = f;
  }
  let fibers = 0;
  if (root) {
    const stack = [root];
    while (stack.length && fibers < MAX_FIBERS) {
      const f = stack.pop(); fibers++;
      scan(f.memoizedProps, 0);
      const st = f.memoizedState;
      if (st && typeof st === 'object') {
        if ('next' in st && 'queue' in st) { let h = st, i = 0; while (h && i++ < 40) { scan(h.memoizedState, 0); h = h.next; } }
        else scan(st, 0);
      }
      if (f.sibling) stack.push(f.sibling);
      if (f.child) stack.push(f.child);
    }
  }
  const str = v => (typeof v === 'string' ? v : '');
  const rooms = Array.from(found.values()).slice(0, MAX_ROOMS).map(ch => {
    const club = ch.club;
    const clubName = club && typeof club === 'object' ? str(club.name) : str(club);
    const users = Array.isArray(ch.users) ? ch.users : [];
    return {
      id: ch.channel, title: str(ch.topic), club: clubName, url: str(ch.url),
      isPrivate: !!ch.is_private, isSocial: !!ch.is_social_mode,
      listeners: typeof ch.num_all === 'number' ? ch.num_all : users.length,
      speakers: typeof ch.num_speakers === 'number' ? ch.num_speakers : 0,
      participants: users.slice(0, 30).map(u => (u && (str(u.name) || str(u.username))) || '').filter(Boolean)
    };
  });
  // The cards Clubdeck is actually showing. Structure taken from a real Hallway dump: each card has an sr-only
  // <h2>"Room <title>"</h2>, the club name in .conversation_privacy, speaker photos with alt "Profile photo for <name>",
  // counts in .channel_speakers, and a Join (or Leave, when you are inside) button.
  const nrm = t => (t || '').replace(/\u064A/g, '\u06CC').replace(/\u0643/g, '\u06A9').replace(/\s+/g, ' ').trim().normalize('NFC').toLowerCase();
  const isRoomH2 = h => /^room\s/i.test((h.textContent || '').trim());
  const cardRoots = Array.from(document.querySelectorAll('h2')).filter(isRoomH2).map(h => {
    let card = h;
    while (card.parentElement && card.parentElement !== document.body) {
      const up = card.parentElement;
      if (Array.from(up.querySelectorAll('h2')).filter(isRoomH2).length !== 1) break;
      card = up;
    }
    return { h2: h, el: card };
  });
  const txt = (e, sel) => { const x = e.querySelector(sel); return x ? (x.textContent || '').replace(/\s+/g, ' ').trim() : ''; };
  const buttonWith = (e, label) => Array.from(e.querySelectorAll('button')).some(b => (b.textContent || '').trim().toLowerCase() === label);
  const cards = cardRoots.slice(0, 80).map((c, index) => {
    const nums = (txt(c.el, '.channel_speakers').match(/\d+/g) || []).map(Number);
    const names = Array.from(c.el.querySelectorAll('img[alt^="Profile photo for "]')).map(i => (i.getAttribute('alt') || '').replace(/^Profile photo for /, '').trim()).filter(Boolean);
    return {
      index, title: (c.h2.textContent || '').trim().replace(/^room\s+/i, ''), club: txt(c.el, '.conversation_privacy'),
      participants: Array.from(new Set(names)), listeners: nums[0] || 0, speakers: nums[1] || 0,
      joined: buttonWith(c.el, 'leave'), canJoin: buttonWith(c.el, 'join'),
      canCopyUrl: !!c.el.querySelector('a[aria-label="Copy this room url"]')
    };
  });
  // Merge: a card gets the room id from Clubdeck's state when title and club agree; state-only rooms stay joinable by id.
  const byKey = new Map(rooms.map(r => [nrm(r.title) + '\u241f' + nrm(r.club), r]));
  const merged = [];
  const used = new Set();
  for (const c of cards) {
    const r = byKey.get(nrm(c.title) + '\u241f' + nrm(c.club)) || null;
    if (r) used.add(r.id);
    merged.push({
      id: r ? r.id : '', title: c.title, club: c.club, url: r ? r.url : '', isPrivate: r ? r.isPrivate : false, isSocial: r ? r.isSocial : false,
      listeners: c.listeners || (r ? r.listeners : 0), speakers: c.speakers || (r ? r.speakers : 0),
      participants: c.participants.length ? c.participants : (r ? r.participants : []), joined: c.joined, onScreen: true
    });
  }
  for (const r of rooms) if (!used.has(r.id)) merged.push({ ...r, joined: false, onScreen: false });
  return JSON.stringify({
    ok: true, source: rooms.length ? 'react-state' : (cards.length ? 'dom-only' : 'none'),
    reactRoot: !!root, fibers, rooms: merged, cards: cards.length,
    sampleKeys: rooms.length ? Object.keys(Array.from(found.values())[0]).slice(0, 60) : []
  });
})()
""";

    private const string RoomCopyUrlScript = """
(async () => {
  const TITLE = __TITLE__, CLUB = __CLUB__;
  const nrm = t => (t || '').replace(/\u064A/g, '\u06CC').replace(/\u0643/g, '\u06A9').replace(/\s+/g, ' ').trim().normalize('NFC').toLowerCase();
  const fail = error => JSON.stringify({ ok: false, error });
  const isRoomH2 = h => /^room\s/i.test((h.textContent || '').trim());
  const txt = (e, sel) => { const x = e.querySelector(sel); return x ? (x.textContent || '').replace(/\s+/g, ' ').trim() : ''; };
  const cards = Array.from(document.querySelectorAll('h2')).filter(isRoomH2).map(h => {
    let card = h;
    while (card.parentElement && card.parentElement !== document.body) {
      const up = card.parentElement;
      if (Array.from(up.querySelectorAll('h2')).filter(isRoomH2).length !== 1) break;
      card = up;
    }
    return { title: (h.textContent || '').trim().replace(/^room\s+/i, ''), club: txt(card, '.conversation_privacy'), el: card };
  });
  const matches = cards.filter(c => nrm(c.title) === nrm(TITLE) && (!CLUB || nrm(c.club) === nrm(CLUB)));
  if (matches.length === 0) return fail('That room is no longer on screen. Open the Hallway in Clubdeck and run /findroom again.');
  if (matches.length > 1) return fail('More than one room on screen has exactly this title and club, so its link cannot be told apart. Use /joinroom with the room link instead.');
  const link = matches[0].el.querySelector('a[aria-label="Copy this room url"]');
  if (!link) return fail('This room card has no "Copy this room url" control.');
  const req = typeof require === 'function' ? require : (window.nodeRequire || null);
  let clip = null;
  try { clip = req ? req('electron').clipboard : null; } catch (e) { }
  if (!clip) return fail('Clipboard access is not available in this Clubdeck window.');
  const before = clip.readText();
  const marker = '__cdmp_wait_' + Date.now();
  clip.writeText(marker);
  link.click();
  let copied = '';
  for (let i = 0; i < 25; i++) {
    await new Promise(r => setTimeout(r, 100));
    const now = clip.readText();
    if (now !== marker) { copied = now; break; }
  }
  try { clip.writeText(before); } catch (e) { }
  if (!copied) return fail('Clubdeck did not copy a room link.');
  return JSON.stringify({ ok: true, url: copied });
})()
""";

    private const string RoomLinkSearchScript = """
(() => {
  const visible = e => { const r = e.getBoundingClientRect(); return r.width > 0 && r.height > 0 && getComputedStyle(e).visibility !== 'hidden'; };
  const fields = Array.from(document.querySelectorAll('input, textarea, [contenteditable="true"], [role="combobox"]')).filter(visible);
  const label = e => [e.getAttribute('placeholder'), e.getAttribute('aria-label'), e.getAttribute('title'), e.getAttribute('name')].filter(Boolean).join(' ');
  let field = fields.find(e => /paste a link|search query|search.*room/i.test(label(e)));
  if (!field) field = fields.find(e => /search/i.test(label(e)) && (e.tagName === 'INPUT' || e.getAttribute('role') === 'combobox'));
  if (!field) return 'NO_SEARCH_FIELD: ' + fields.map(e => label(e) || e.tagName.toLowerCase()).slice(0, 8).join(', ');
  field.focus();
  return document.activeElement === field ? 'OK' : 'SEARCH_FIELD_NOT_FOCUSED';
})()
""";

    private const string RoomWorkflowScript = """
(() => {
  const mode = __MODE__;
  const SENDER = __SENDER__, CLUB = __CLUB__;
  const norm = s => (s || '').replace(/\s+/g, ' ').trim().toLowerCase();
  const visible = e => { const r = e.getBoundingClientRect(); return r.width > 0 && r.height > 0 && getComputedStyle(e).visibility !== 'hidden'; };
  // Clubdeck renders many Room Controls actions as anchors (not buttons). Include
  // links and menu items in all actionable-control scans so Raise Hand / Accept
  // are not silently missed.
  const controls = Array.from(document.querySelectorAll('button,a,[role="button"],[role="menuitem"]'))
    .filter(e => visible(e) && !e.disabled && e.getAttribute('aria-disabled') !== 'true');
  const label = e => norm(e.getAttribute('aria-label') || e.innerText || e.textContent || e.getAttribute('title')).slice(0, 180);
  const labels = controls.map(label);
  // Ping rooms: a Join control only counts when its room card lists the Ping sender as a participant
  // (a room that is merely NAMED like the sender does not count) and matches the club in the notification.
  const esc = t => t.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
  const wordRe = n => new RegExp('(^|[^\\p{L}\\p{N}])' + esc(norm(n)) + '($|[^\\p{L}\\p{N}])', 'u');
  const isJoinLabel = t => /^(join|join room|join now)(?:\s*\([^)]*\))?$/.test(t) && !/stage|speaker/.test(t);
  const verifyJoinCard = btn => {
    let card = btn;
    for (let i = 0; i < 12 && card.parentElement && card.parentElement !== document.body; i++) {
      const up = card.parentElement;
      const joins = Array.from(up.querySelectorAll('button,a,[role="button"],[role="menuitem"]')).filter(x => visible(x) && isJoinLabel(label(x)));
      if (joins.length !== 1) break;
      card = up;
    }
    const titleEl = card.querySelector('h1,h2,h3'), clubEl = card.querySelector('.conversation_privacy');
    const title = norm(titleEl ? titleEl.textContent : ''), clubLabel = norm(clubEl ? clubEl.textContent : '');
    const clone = card.cloneNode(true);
    clone.querySelectorAll('h1,h2,h3,.conversation_privacy').forEach(x => x.remove());
    clone.querySelectorAll('button,a,[role="button"],[role="menuitem"]').forEach(x => { if (isJoinLabel(norm(x.getAttribute('aria-label') || x.textContent))) x.remove(); });
    // Join the text nodes with spaces: textContent glues neighbouring elements together ("Pouya Sky" + "Anna" -> "Pouya SkyAnna").
    const parts = [];
    const walker = document.createTreeWalker(clone, NodeFilter.SHOW_TEXT);
    while (walker.nextNode()) parts.push(walker.currentNode.textContent);
    const participants = norm(parts.join(' '));
    const re = wordRe(SENDER);
    const sender = re.test(participants) ? 'participant' : (re.test(title) ? 'title-only' : 'absent');
    const clubOk = !CLUB || (!title && !clubLabel) || wordRe(CLUB).test(title + ' | ' + clubLabel);
    return { ok: sender === 'participant' && clubOk, note: { room: title.slice(0, 50), club: clubLabel.slice(0, 50), sender, clubMatch: clubOk } };
  };
  const body = norm(document.body?.innerText || '');
  const has = re => labels.some(x => re.test(x));
  const hasListeningView = Array.from(document.querySelectorAll('h1,h2,h3')).some(e => /^currently listening to$/.test(norm(e.innerText || e.textContent)))
    && Array.from(document.querySelectorAll('button')).some(e => visible(e) && /^close$/i.test(label(e)));
  const inRoom = has(/^leave( quietly| room)?(?:\b|$)/) || /leave quietly|leave room/.test(body) || (hasListeningView && /speakers?/.test(body));
  const handRaisedArrow = controls.filter(e => ['⇣', '↓', '⬇'].includes((e.innerText || e.textContent || '').trim()));
  const requestPending = has(/^(unraise hand(?: \/ raise hand)?|cancel request|withdraw request|request pending)(?:\s*\([^)]*\))?$/)
    || /request to speak sent|request pending|hand raised/.test(body)
    || (body.includes('just listening') && handRaisedArrow.length === 1);
  const roomItems = Array.from(document.querySelectorAll('button,a,[role="button"],[role="menuitem"],li,div[role="listitem"]')).filter(visible);
  const moveToAudience = roomItems.some(e => /^move to audience(?:\s*\([^)]*\))?$/.test(label(e)));
  const speakerHeading = Array.from(document.querySelectorAll('h1,h2,h3')).some(e => /^speakers?\s*(?:\(\d+\))?$/.test(norm(e.innerText || e.textContent)));
  const micControlPresent = has(/^(mute|unmute|mute microphone|unmute microphone|turn on microphone|turn off microphone|turn mic on|turn mic off)$/);
  // Strong stage hints: Clubdeck's speaker view exposes a Move to audience action
  // plus the Speakers section and a microphone control. Do not infer stage access
  // from the mere presence of a room tab or room title.
  const onStage = has(/^leave stage(?:\b|$)/) || /you are (now )?on stage|you joined the stage|speaker controls/.test(body) || (moveToAudience && speakerHeading && micControlPresent);
  const unmute = controls.filter(e => /^(unmute|unmute microphone|turn on microphone|turn mic on)(?:\s*\([^)]*\))?$/.test(label(e)));
  const mute = controls.filter(e => /^(mute|mute microphone|turn off microphone|turn mic off)(?:\s*\([^)]*\))?$/.test(label(e)));
  const microphoneMuted = unmute.length > 0;
  const microphoneOpen = onStage && mute.length > 0;

  const openStageControls = controls.filter(e => /^(open stage|open the stage|join stage directly)(?:\s*\([^)]*\))?$/.test(label(e)));
  const requestControls = controls.filter(e => /^(raise hand(?: \/ unraise hand)?|raise your hand|hand raise|request to speak|request to join|request to join stage|ask to speak|join stage|join the stage|join as speaker)(?:\s*\([^)]*\))?$/.test(label(e)));
  const handRaiseArrows = controls.filter(e => ['⇡', '↑', '⬆'].includes((e.innerText || e.textContent || '').trim()));
  const requestAvailable = requestControls.length > 0 || (body.includes('just listening') && handRaiseArrows.length === 1);
  // An explicit restriction label is authoritative. Only an exact, short label counts, so a
  // room description that merely mentions "invite only" cannot be mistaken for the setting.
  const inviteOnlyVisible = controls.some(e => /^(invite only|stage access: invite only|speakers: invite only)$/.test(label(e)))
    || Array.from(document.querySelectorAll('[aria-label],[title],[data-testid],span,small,strong,em,p'))
      .filter(visible)
      .some(e => /^(invite[- ]only|stage: invite only|stage access: invite only|speakers: invite only|invite only stage)$/
        .test(norm(e.getAttribute('aria-label') || e.getAttribute('title') || e.textContent || '')));
  // Direct Stage entry can only be proven by the control's OWN label. A generic mute/unmute
  // button is never treated as Stage entry, and ancestor text is deliberately not used.
  const stageEntryRe = /(?:join|go|enter|step|come|take)\s+(?:up\s+)?(?:to\s+)?(?:the\s+)?stage\b|stage\s+(?:with\s+)?(?:your\s+)?(?:mic|microphone)\b|(?:mic|microphone)\s+(?:on\s+)?(?:to\s+)?(?:join|enter)\s+(?:the\s+)?stage\b|join\s+(?:the\s+)?stage\s+(?:with\s+)?(?:your\s+)?(?:mic|microphone)|speak\s+on\s+stage/;
  const micEvidenceOf = e => {
    const own = [label(e), e.getAttribute('aria-label'), e.getAttribute('title'),
                 e.getAttribute('data-testid'), e.getAttribute('name')].filter(Boolean).map(norm).join(' ');
    return stageEntryRe.test(own) ? 'stageEntry' : 'generic';
  };
  const micEvidence = unmute.length === 1 ? micEvidenceOf(unmute[0]) : (unmute.length === 0 ? 'none' : 'multiple');
  const openStageAvailable = openStageControls.length > 0;
  const raiseHandAvailable = requestAvailable;
  // Retained for compatibility with the pre-join Open Stage probe. The service classifies
  // Stage access from the explicit flags above, not from this single string.
  let accessMode = openStageAvailable ? 'openStage'
    : raiseHandAvailable ? 'requestToJoin'
    : inviteOnlyVisible ? 'inviteOnly' : 'unknown';

  let candidates = [];
  let joinRejected = 0, joinNotes = [];
  if (mode === 'join' || mode === 'joinCheck') {
    candidates = controls.filter(e => /^(join|join room|join now)(?:\s*\([^)]*\))?$/.test(label(e)) && !/stage|speaker/.test(label(e)));
    if (SENDER) {
      const verified = [];
      for (const btn of candidates) { const v = verifyJoinCard(btn); joinNotes.push(v.note); if (v.ok) verified.push(btn); else joinRejected++; }
      candidates = verified;
    }
  } else if (mode === 'openStage' || mode === 'openStageCheck') {
    candidates = openStageControls;
  } else if (mode === 'request' || mode === 'requestCheck') {
    candidates = requestControls;
    // In the supplied Clubdeck 2.6.5 dump, the Audience hand-raise affordance
    // is rendered as a small anchor containing the glyph "⇡" under Just listening.
    // Only use that glyph when the room is definitely open and there is exactly one.
    const handArrows = controls.filter(e => ['⇡', '↑', '⬆'].includes((e.innerText || e.textContent || '').trim()));
    if (body.includes('just listening') && handArrows.length === 1 && candidates.length === 0)
      candidates = handArrows;
  } else if (mode === 'accept' || mode === 'acceptCheck') {
    candidates = controls.filter(e => {
      const t = label(e);
      if (!/^(accept|accept invite|accept invitation|accept stage invitation|join stage|join the stage|join as speaker|join the stage as speaker)(?:\s*\([^)]*\))?$/.test(t)) return false;
      let p = e;
      let context = '';
      for (let i = 0; i < 4 && p; i++, p = p.parentElement) context += ' ' + norm(p.innerText || '');
      return /stage|speaker|invited you|invitation/.test(context);
    });
  } else if ((mode === 'unmute' || mode === 'unmuteCheck') && onStage) {
    candidates = unmute;
  } else if (mode === 'directMic' || mode === 'directMicCheck') {
    // Direct microphone entry is clicked at most once, and only when the control's own label
    // proves Stage entry. Invite Only, an existing Hand Raise control, and an on-Stage state
    // all disqualify it. A generic unmute button yields no candidate (the service reports it
    // as ambiguous) and is never clicked.
    if (!onStage && !inviteOnlyVisible && !requestAvailable && unmute.length === 1
        && micEvidenceOf(unmute[0]) === 'stageEntry') {
      candidates = unmute;
    }
  }

  const result = { clicked: false, inRoom, requestPending, onStage, microphoneMuted, microphoneOpen, accessMode, ambiguous: candidates.length > 1, candidateCount: candidates.length, actionLabel: '', joinRejected, joinNote: joinRejected ? JSON.stringify(joinNotes).slice(0, 600) : '',
    raiseHandAvailable, openStageAvailable, inviteOnly: inviteOnlyVisible,
    unmuteCount: unmute.length, muteCount: mute.length, micEvidence };
  if (mode === 'inspect' || mode.endsWith('Check')) return JSON.stringify(result);
  if (candidates.length === 1) {
    const control = candidates[0];
    result.actionLabel = label(control);
    control.click();
    result.clicked = true;
  }
  return JSON.stringify(result);
})()
""";

    private const string RoomScript = """
(() => {
  const NEEDLE = __NEEDLE__, SKIP = __SKIP__, PREPARE = __CLICK__;
  const norm = s => (s || '').replace(/ي/g, 'ی').replace(/ك/g, 'ک').replace(/\s+/g, ' ').trim().toLowerCase();
  const esc = s => s.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
  const re = new RegExp('(^|[^\\p{L}\\p{N}])' + esc(norm(NEEDLE)) + '($|[^\\p{L}\\p{N}])', 'u');
  const visible = e => { const r = e.getBoundingClientRect(); return r.width > 0 && r.height > 0; };
  const isJoin = b => b.tagName === 'BUTTON' && /^join\b/i.test((b.getAttribute('aria-label') || b.innerText || '').trim());
  const joins = Array.from(document.querySelectorAll('button')).filter(b => isJoin(b) && visible(b));
  const items = [];
  for (const btn of joins) {
    let card = btn;
    for (let i = 0; i < 10 && card.parentElement && card.parentElement !== document.body; i++) {
      const up = card.parentElement;
      if (Array.from(up.querySelectorAll('button')).filter(isJoin).length !== 1) break;
      card = up;
    }
    const clubEl = card.querySelector('.conversation_privacy');
    let club = clubEl ? clubEl.textContent : '';
    if (!club) { const img = card.querySelector('img[alt^="House profile photo for"]'); club = img ? img.getAttribute('alt').replace('House profile photo for', '') : ''; }
    if (!club || !re.test(norm(club))) continue;
    const h2 = card.querySelector('h2');
    items.push({ btn, key: norm(club) + ' | ' + norm(h2 ? h2.textContent : '').slice(0, 120) });
  }
  const keys = Array.from(new Set(items.map(i => i.key)));
  let next = null;
  if (PREPARE) {
    const item = items.find(i => !SKIP.includes(i.key));
    if (item) {
      document.querySelectorAll('[data-cdp-target]').forEach(x => x.removeAttribute('data-cdp-target'));
      item.btn.setAttribute('data-cdp-target', '1');
      item.btn.scrollIntoView({ block: 'center' });
      const r = item.btn.getBoundingClientRect();
      next = { key: item.key, x: r.left + r.width / 2, y: r.top + r.height / 2 };
    }
  }
  return JSON.stringify({ keys, next });
})()
""";

    private const string ClickMarkedScript = """
(() => {
  const b = document.querySelector('[data-cdp-target="1"]');
  if (!b) return 'none';
  b.removeAttribute('data-cdp-target');
  b.click();
  return 'ok';
})()
""";

    private const string HandScript = """
(() => {
  const re = /raise.?hand|hand.?raise|✋|🖐|\bhand\b/i, no = /lower|cancel/i;
  const visible = e => { const r = e.getBoundingClientRect(); return r.width > 0 && r.height > 0; };
  const skipTags = ['SCRIPT', 'STYLE', 'NOSCRIPT'];
  const hay = e => [e.getAttribute('aria-label'), e.getAttribute('title'), e.getAttribute('alt'), e.getAttribute('data-testid'),
    e.getAttribute('class'), e.id, ((e.innerText || '').length < 30 ? e.innerText : '')].filter(Boolean).join(' ');
  const cands = Array.from(document.body.querySelectorAll('*')).filter(e => !skipTags.includes(e.tagName) && visible(e) && re.test(hay(e)) && !no.test(hay(e)));
  if (!cands.length) return JSON.stringify({ found: false });
  const area = e => { const r = e.getBoundingClientRect(); return r.width * r.height; };
  const btn = cands.find(e => e.tagName === 'BUTTON' || e.getAttribute('role') === 'button');
  const best = btn || cands.filter(e => area(e) >= 64).sort((a, b) => area(a) - area(b))[0] || cands[0];
  best.scrollIntoView({ block: 'center' });
  const r = best.getBoundingClientRect();
  return JSON.stringify({ found: true, label: (hay(best) || best.tagName).slice(0, 80), x: r.left + r.width / 2, y: r.top + r.height / 2 });
})()
""";

    private const string DumpScript = """
(() => {
  const visible = e => { const r = e.getBoundingClientRect(); return r.width > 0 && r.height > 0; };
  const skipTags = ['SCRIPT', 'STYLE', 'NOSCRIPT'];
  const lines = ['TAG\tTEXT\tARIA\tTITLE\tCLASS\tCURSOR'];
  for (const e of document.body.querySelectorAll('*')) {
    if (lines.length > 4000) break;
    if (skipTags.includes(e.tagName) || !visible(e)) continue;
    const own = Array.from(e.childNodes).filter(n => n.nodeType === 3).map(n => n.textContent.trim()).join(' ').trim();
    const aria = e.getAttribute('aria-label') || '', title = e.getAttribute('title') || '';
    const isBtn = e.tagName === 'BUTTON' || e.getAttribute('role') === 'button';
    if (!own && !aria && !title && !isBtn) continue;
    const cls = (e.getAttribute('class') || '').slice(0, 60);
    lines.push([e.tagName.toLowerCase(), own.slice(0, 80), aria, title, cls, getComputedStyle(e).cursor].join('\t').replace(/\n/g, ' '));
  }
  return lines.join('\n');
})()
""";
}
