using System.Text;
using System.Text.RegularExpressions;

namespace ClubdeckMediaPlayer.Services;

/// <summary>
/// Telegram commands for finding and joining Clubhouse rooms through the existing Clubdeck window, plus the network
/// diagnostics command. Joining reuses the existing room workflow (the same one behind /room).
/// </summary>
public sealed class RoomCommandService
{
    private readonly Func<long, string, Task> _send;
    private readonly Func<long, string, string, Task> _sendFile;
    private readonly Func<CancellationToken, Task<RoomDiscoveryResult>> _discover;
    private readonly Func<string, Action<string>, Task<string>> _startWorkflow;
    private readonly Func<DiscoveredRoom, CancellationToken, Task<string>> _resolveUrl;
    private readonly Func<int?> _localApiPort;
    private readonly NetworkDiagnosticsService _network;
    private readonly Dictionary<long, List<DiscoveredRoom>> _last = new();
    private readonly SemaphoreSlim _gate = new(1, 1);

    public RoomCommandService(Func<long, string, Task> send, Func<long, string, string, Task> sendFile,
        Func<CancellationToken, Task<RoomDiscoveryResult>> discover, Func<string, Action<string>, Task<string>> startWorkflow,
        Func<DiscoveredRoom, CancellationToken, Task<string>> resolveUrl, Func<int?> localApiPort, NetworkDiagnosticsService? network = null)
    {
        _send = send;
        _sendFile = sendFile;
        _discover = discover;
        _startWorkflow = startWorkflow;
        _resolveUrl = resolveUrl;
        _localApiPort = localApiPort;
        _network = network ?? new NetworkDiagnosticsService();
    }

    public static bool IsRoomCommand(string command) => command is "/findroom" or "/joinroom" or "/netdiag";

    public async Task HandleAsync(string command, string argument, long chatId, CancellationToken ct = default)
    {
        // One discovery/diagnostic at a time: each one talks to Clubdeck's single window.
        if (!await _gate.WaitAsync(0, ct))
        {
            await _send(chatId, "Another room search or diagnostic is still running. Try again in a few seconds.");
            return;
        }
        try
        {
            switch (command)
            {
                case "/findroom": await FindAsync(argument.Trim(), chatId, ct); break;
                case "/joinroom": await JoinAsync(argument.Trim(), chatId, ct); break;
                case "/netdiag": await NetDiagAsync(chatId, ct); break;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { await _send(chatId, command + " failed: " + ex.Message); }
        finally { _gate.Release(); }
    }

    private async Task FindAsync(string query, long chatId, CancellationToken ct)
    {
        if (query.Length == 0)
        {
            await _send(chatId, "Usage: /findroom words\nSearches the rooms Clubdeck is showing by title, club name, a speaker's display name, or room ID.");
            return;
        }
        var result = await _discover(ct);
        if (result.Rooms.Count == 0) { await NoRoomsAsync(chatId, result); return; }

        var ranked = RoomMatcher.Rank(result.Rooms, query);
        if (ranked.Count == 0)
        {
            await _send(chatId, $"No room matched \"{query}\" among the {result.Rooms.Count} rooms Clubdeck is showing.\nVisible now:\n" +
                string.Join("\n", result.Rooms.Take(6).Select(r => "• " + Describe(r))));
            return;
        }
        var top = ranked.Take(8).ToList();
        _last[chatId] = top.Select(m => m.Room).ToList();
        var sb = new StringBuilder($"Found {ranked.Count} matching room(s):\n");
        for (var i = 0; i < top.Count; i++)
            sb.AppendLine($"#{i + 1} {Describe(top[i].Room)}  [{top[i].Reason}]");
        sb.Append("\nJoin one with /joinroom #1 (or /joinroom followed by words that identify a single room).");
        await _send(chatId, sb.ToString());
    }

    private async Task JoinAsync(string arg, long chatId, CancellationToken ct)
    {
        if (arg.Length == 0)
        {
            await _send(chatId, "Usage: /joinroom words | #n | id:ROOMID | https://www.clubhouse.com/room/…\nRun /findroom first to get numbers.");
            return;
        }

        DiscoveredRoom? room = null;
        string? url = null;
        if (arg.StartsWith('#'))
        {
            if (!int.TryParse(arg.AsSpan(1), out var n) || !_last.TryGetValue(chatId, out var list) || n < 1 || n > list.Count)
            {
                await _send(chatId, "Run /findroom first, then use /joinroom #n with a number from that list.");
                return;
            }
            room = list[n - 1];
        }
        else if (RoomMatcher.TryParseRoomLink(arg, out var linkId))
        {
            url = "https://www.clubhouse.com/room/" + linkId;
        }
        else if (arg.StartsWith("id:", StringComparison.OrdinalIgnoreCase))
        {
            var id = arg[3..].Trim();
            if (!Regex.IsMatch(id, "^[A-Za-z0-9]{6,20}$"))
            {
                await _send(chatId, "That does not look like a room ID. Use /joinroom id:AbCd1234 or paste the full room link.");
                return;
            }
            url = "https://www.clubhouse.com/room/" + id;
        }
        else
        {
            var result = await _discover(ct);
            if (result.Rooms.Count == 0) { await NoRoomsAsync(chatId, result); return; }
            var ranked = RoomMatcher.Rank(result.Rooms, arg);
            var unique = RoomMatcher.PickUnique(ranked);
            if (unique is null)
            {
                if (ranked.Count == 0)
                {
                    await _send(chatId, $"No room matched \"{arg}\" among the {result.Rooms.Count} rooms Clubdeck is showing. Nothing was joined.");
                    return;
                }
                var top = ranked.Take(5).ToList();
                _last[chatId] = top.Select(m => m.Room).ToList();
                await _send(chatId, "More than one room fits, so nothing was joined:\n" +
                    string.Join("\n", top.Select((m, i) => $"#{i + 1} {Describe(m.Room)}  [{m.Reason}]")) +
                    "\nUse /joinroom #n to pick one, or add more words.");
                return;
            }
            room = unique.Room;
        }

        if (room is { Joined: true })
        {
            await _send(chatId, "You are already in this room: " + Describe(room));
            return;
        }
        // Cards that Clubdeck's state could not identify: read the link from the card itself.
        url ??= room!.HasId ? room.JoinUrl : await _resolveUrl(room, ct);
        var header = room is null ? "" : "Matched " + Describe(room) + (room.IsPrivate ? "\nThis room is private; Clubdeck may not be able to join without an invitation." : "") + "\n";
        var message = await _startWorkflow(url, status => _ = _send(chatId, "Clubhouse: " + status));
        await _send(chatId, header + message);
    }

    private async Task NetDiagAsync(long chatId, CancellationToken ct)
    {
        await _send(chatId, "Running network diagnostics. This takes up to about 30 seconds…");
        var report = await _network.RunAsync(_localApiPort(), null, ct);
        var path = NetworkDiagnosticsService.SaveReport(report);
        await _send(chatId, report.ToSummary());
        await _sendFile(chatId, path, "Full network diagnostics report");
    }

    private async Task NoRoomsAsync(long chatId, RoomDiscoveryResult result)
    {
        await _send(chatId, $"Clubdeck is not showing any rooms I can read (source: {result.Source}, visible cards: {result.VisibleCards}, app state found: {(result.ReactRootFound ? "yes" : "no")}).\n" +
            "Open the Hallway in Clubdeck and try again.");
        if (result.DiagnosticsPath is not null && result.Source != "react-state")
            await _sendFile(chatId, result.DiagnosticsPath, "Room discovery diagnostics");
    }

    private static string Describe(DiscoveredRoom r)
    {
        var title = string.IsNullOrWhiteSpace(r.Title) ? "(no title)" : r.Title.Trim();
        var club = string.IsNullOrWhiteSpace(r.Club) ? "" : " · " + r.Club.Trim();
        var people = r.Participants.Count > 0 ? " · " + string.Join(", ", r.Participants.Take(3)) : "";
        return $"{title}{club}{people} · {r.Listeners} listening" + (r.HasId ? " · " + r.Id : "") +
               (r.IsPrivate ? " · private" : "") + (r.Joined ? " · you are in this room" : "");
    }
}
