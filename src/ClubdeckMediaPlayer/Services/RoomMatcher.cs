using System.Text;
using System.Text.RegularExpressions;

namespace ClubdeckMediaPlayer.Services;

/// <summary>A Clubhouse room as shown by Clubdeck (read from its live Hallway state).</summary>
public sealed record DiscoveredRoom(string Id, string Title, string Club, string Url, bool IsPrivate, bool IsSocial,
    int Listeners, int Speakers, IReadOnlyList<string> Participants, bool Joined = false, bool OnScreen = false)
{
    /// <summary>True when Clubdeck's state gave the room id. Cards read only from the screen have none until resolved.</summary>
    public bool HasId => Id.Length > 0;
    public string JoinUrl => HasId ? "https://www.clubhouse.com/room/" + Id : "";
}

public sealed record RoomDiscoveryResult(List<DiscoveredRoom> Rooms, string Source, int VisibleCards, int Fibers,
    bool ReactRootFound, string? DiagnosticsPath);

public sealed record RoomMatch(DiscoveredRoom Room, int Score, string Reason);

public static class RoomMatcher
{
    public static string Normalize(string? text) =>
        Regex.Replace((text ?? "").Replace('ي', 'ی').Replace('ك', 'ک'), @"\s+", " ")
            .Trim().Normalize(NormalizationForm.FormC).ToLowerInvariant();

    /// <summary>Extracts the room id from a clubhouse.com / clubhub.site room link.</summary>
    public static bool TryParseRoomLink(string? input, out string roomId)
    {
        roomId = "";
        if (string.IsNullOrWhiteSpace(input) || input.Length > 2048) return false;
        if (!Uri.TryCreate(input.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) return false;
        var host = uri.IdnHost.ToLowerInvariant();
        if (host is not ("clubhouse.com" or "www.clubhouse.com" or "clubhub.site" or "www.clubhub.site")) return false;
        var m = Regex.Match(uri.AbsolutePath, @"^/room/([A-Za-z0-9]{6,20})/?$");
        if (!m.Success) return false;
        roomId = m.Groups[1].Value;
        return true;
    }

    public static List<RoomMatch> Rank(IEnumerable<DiscoveredRoom> rooms, string query)
    {
        var q = Normalize(query);
        var result = new List<RoomMatch>();
        if (q.Length == 0) return result;
        var tokens = q.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        foreach (var room in rooms)
        {
            var title = Normalize(room.Title);
            var club = Normalize(room.Club);
            var people = Normalize(string.Join(" | ", room.Participants));
            var score = 0;
            var reason = "";
            void Offer(int s, string r) { if (s > score) { score = s; reason = r; } }

            if (room.HasId && string.Equals(room.Id, query.Trim(), StringComparison.OrdinalIgnoreCase)) Offer(100, "room id");
            if (title.Length > 0)
            {
                if (title == q) Offer(92, "title");
                else if (ContainsWord(title, q)) Offer(78, "title");
                else if (title.Contains(q, StringComparison.Ordinal)) Offer(62, "title (part)");
            }
            if (club.Length > 0)
            {
                if (club == q) Offer(88, "club");
                else if (ContainsWord(club, q)) Offer(72, "club");
                else if (club.Contains(q, StringComparison.Ordinal)) Offer(58, "club (part)");
            }
            if (people.Length > 0 && ContainsWord(people, q)) Offer(60, "participant");
            if (tokens.Length > 1)
            {
                var all = title + " | " + club + " | " + people;
                if (tokens.All(t => ContainsWord(all, t))) Offer(70, "all words");
            }
            if (score > 0) result.Add(new RoomMatch(room, score, reason));
        }
        return result.OrderByDescending(r => r.Score).ThenByDescending(r => r.Room.Listeners).ToList();
    }

    /// <summary>The single confident match, or null when nothing is good enough or several rooms are close.</summary>
    public static RoomMatch? PickUnique(IReadOnlyList<RoomMatch> ranked)
    {
        if (ranked.Count == 0 || ranked[0].Score < 60) return null;
        if (ranked.Count > 1 && ranked[1].Score > ranked[0].Score - 15) return null;
        return ranked[0];
    }

    public static bool ContainsWord(string text, string needle)
    {
        if (needle.Length == 0 || text.Length < needle.Length) return false;
        var i = 0;
        while ((i = text.IndexOf(needle, i, StringComparison.Ordinal)) >= 0)
        {
            var end = i + needle.Length;
            var before = i == 0 || !char.IsLetterOrDigit(text[i - 1]);
            var after = end >= text.Length || !char.IsLetterOrDigit(text[end]);
            if (before && after) return true;
            i++;
        }
        return false;
    }
}
