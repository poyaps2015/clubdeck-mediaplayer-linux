using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ClubdeckMediaPlayer.Models;

namespace ClubdeckMediaPlayer.Services;

public static class TelegramWebAppAuth
{
    private const long MaxAuthAgeSeconds = 24 * 60 * 60;
    private const long AllowedClockSkewSeconds = 60;

    public static TelegramWebAppIdentity? Validate(string? initData, string? botToken)
    {
        if (string.IsNullOrWhiteSpace(initData) || initData.Length > 8192 || string.IsNullOrWhiteSpace(botToken))
            return null;

        try
        {
            var fields = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var pair in initData.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var separator = pair.IndexOf('=');
                if (separator <= 0) return null;

                var key = Decode(pair[..separator]);
                var value = Decode(pair[(separator + 1)..]);
                if (string.IsNullOrWhiteSpace(key) || !fields.TryAdd(key, value))
                    return null;
            }

            if (!fields.TryGetValue("hash", out var receivedHash) || receivedHash.Length != 64 ||
                !fields.TryGetValue("auth_date", out var authDateText) ||
                !long.TryParse(authDateText, NumberStyles.None, CultureInfo.InvariantCulture, out var authDate))
                return null;

            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var age = now - authDate;
            if (age > MaxAuthAgeSeconds || age < -AllowedClockSkewSeconds)
                return null;

            var checkString = string.Join("\n", fields
                .Where(pair => !string.Equals(pair.Key, "hash", StringComparison.Ordinal))
                .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => pair.Key + "=" + pair.Value));

            var secretKey = HMACSHA256.HashData(
                Encoding.UTF8.GetBytes("WebAppData"),
                Encoding.UTF8.GetBytes(botToken));
            var expectedHash = HMACSHA256.HashData(secretKey, Encoding.UTF8.GetBytes(checkString));
            var actualHash = Convert.FromHexString(receivedHash);

            if (!CryptographicOperations.FixedTimeEquals(expectedHash, actualHash))
                return null;

            if (!fields.TryGetValue("user", out var userJson))
                return null;

            using var userDocument = JsonDocument.Parse(userJson);
            var user = userDocument.RootElement;
            if (!user.TryGetProperty("id", out var idNode) || !idNode.TryGetInt64(out var userId) || userId <= 0)
                return null;

            var firstName = user.TryGetProperty("first_name", out var firstNameNode)
                ? firstNameNode.GetString() ?? ""
                : "";
            var username = user.TryGetProperty("username", out var usernameNode)
                ? usernameNode.GetString()
                : null;

            return new TelegramWebAppIdentity(userId, firstName, username);
        }
        catch
        {
            return null;
        }
    }

    private static string Decode(string value)
    {
        return Uri.UnescapeDataString(value.Replace("+", " ", StringComparison.Ordinal));
    }
}
