using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Clubdeck.Linux.Core.Bootstrap;

public enum BootstrapStatus
{
    NoBootstrapProvided = 0,
    SkippedExistingValidSession = 1,
    InitializedFromArchive = 2,
    Failed = 3
}

public sealed record BootstrapResult(
    BootstrapStatus Status,
    string Message,
    string? ProfileSha256Prefix = null,
    bool TemporaryMaterialRemoved = false);

/// <summary>
/// Secure one-time encrypted bootstrap initializer for the persistent /data volume.
///
/// Security guarantees (Decision 3):
/// - Uses AES-256-GCM authenticated encryption with PBKDF2-SHA256 key derivation (210,000 iterations).
/// - Verifies cryptographic authenticity, JSON structure, and inner SHA-256 digest BEFORE writing to disk.
/// - Never overwrites an existing valid profile.json session.
/// - Enforces Unix mode 700 on directories and mode 600 on profile.json (atomic temp-file + rename).
/// - Securely overwrites and deletes temporary bootstrap archive files after successful initialization.
/// - Never logs or exposes token values, keys, or passphrases.
/// </summary>
public static class EncryptedSessionBootstrap
{
    private static readonly byte[] MagicHeader = Encoding.ASCII.GetBytes("CDMPBOOT1");
    private const int SaltSize = 16;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int KeySize = 32;
    private const int Pbkdf2Iterations = 210_000;

    private sealed record BootstrapPayload(
        string ProfileJson,
        string ProfileSha256,
        string? PreferencesJson,
        string? PreferencesSha256,
        DateTimeOffset CreatedAtUtc);

    /// <summary>
    /// Creates an encrypted bootstrap archive (bytes) from an existing profile.json (and optional preferences.json).
    /// Intended for local operator execution when preparing a one-time cloud volume seed.
    /// </summary>
    public static byte[] CreateArchiveBytes(string profileJsonContent, string passphrase, string? preferencesJsonContent = null)
    {
        if (string.IsNullOrWhiteSpace(profileJsonContent))
            throw new ArgumentException("Profile JSON content cannot be empty.", nameof(profileJsonContent));
        if (string.IsNullOrWhiteSpace(passphrase) || passphrase.Length < 12)
            throw new ArgumentException("Bootstrap passphrase must be at least 12 characters.", nameof(passphrase));

        if (!IsValidClubdeckProfileJson(profileJsonContent))
            throw new InvalidOperationException("Source profile.json is not a valid authenticated Clubdeck profile.");

        var payload = new BootstrapPayload(
            ProfileJson: profileJsonContent,
            ProfileSha256: ComputeSha256Hex(profileJsonContent),
            PreferencesJson: preferencesJsonContent,
            PreferencesSha256: preferencesJsonContent is not null ? ComputeSha256Hex(preferencesJsonContent) : null,
            CreatedAtUtc: DateTimeOffset.UtcNow);

        var plaintext = JsonSerializer.SerializeToUtf8Bytes(payload);
        var salt = RandomNumberGenerator.GetBytes(SaltSize);
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var key = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(passphrase),
            salt,
            Pbkdf2Iterations,
            HashAlgorithmName.SHA256,
            KeySize);

        var ciphertext = new byte[plaintext.Length];
        var tag = new byte[TagSize];

        try
        {
            using var aes = new AesGcm(key, TagSize);
            aes.Encrypt(nonce, plaintext, ciphertext, tag, MagicHeader);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plaintext);
        }

        using var ms = new MemoryStream(MagicHeader.Length + SaltSize + NonceSize + TagSize + ciphertext.Length);
        ms.Write(MagicHeader);
        ms.Write(salt);
        ms.Write(nonce);
        ms.Write(tag);
        ms.Write(ciphertext);
        return ms.ToArray();
    }

    /// <summary>
    /// Initializes <paramref name="clubdeckConfigDir"/> (e.g. /data/config/Clubdeck) from an encrypted
    /// bootstrap archive file or Base64 payload if and only if no valid session exists yet.
    /// </summary>
    public static BootstrapResult TryInitializeVolume(
        string clubdeckConfigDir,
        string? archiveFilePath,
        string? archiveBase64,
        string? passphrase,
        bool deleteArchiveFileOnSuccess = true)
    {
        if (string.IsNullOrWhiteSpace(clubdeckConfigDir))
            throw new ArgumentException("Target config directory is required.", nameof(clubdeckConfigDir));

        EnsureDirectoryMode700(clubdeckConfigDir);
        var profilePath = Path.Combine(clubdeckConfigDir, "profile.json");

        // 1. Never overwrite an existing valid session.
        if (File.Exists(profilePath))
        {
            EnforceFileMode600(profilePath);
            try
            {
                var existing = File.ReadAllText(profilePath, Encoding.UTF8);
                if (IsValidClubdeckProfileJson(existing))
                {
                    var existingHash = ComputeSha256Hex(existing)[..12];
                    return new BootstrapResult(
                        BootstrapStatus.SkippedExistingValidSession,
                        "Existing valid Clubdeck session found; bootstrap skipped without modifying profile.json.",
                        ProfileSha256Prefix: existingHash,
                        TemporaryMaterialRemoved: false);
                }
            }
            catch
            {
                // If unreadable, refuse to clobber blindly if non-empty; protect recovery state.
                if (new FileInfo(profilePath).Length > 0)
                {
                    return new BootstrapResult(
                        BootstrapStatus.Failed,
                        "Existing non-empty profile.json could not be validated; refusing to overwrite automatically.");
                }
            }
        }

        // 2. Check whether bootstrap material was supplied.
        var hasFile = !string.IsNullOrWhiteSpace(archiveFilePath) && File.Exists(archiveFilePath);
        var hasBase64 = !string.IsNullOrWhiteSpace(archiveBase64);
        if (!hasFile && !hasBase64)
        {
            return new BootstrapResult(
                BootstrapStatus.NoBootstrapProvided,
                "No existing session and no bootstrap archive provided.");
        }

        if (string.IsNullOrWhiteSpace(passphrase))
        {
            return new BootstrapResult(
                BootstrapStatus.Failed,
                "Bootstrap archive was provided, but bootstrap passphrase was not set.");
        }

        byte[] archiveBytes;
        try
        {
            archiveBytes = hasFile
                ? File.ReadAllBytes(archiveFilePath!)
                : Convert.FromBase64String(archiveBase64!.Trim());
        }
        catch (Exception ex)
        {
            return new BootstrapResult(BootstrapStatus.Failed, $"Could not read bootstrap archive: {ex.GetType().Name}.");
        }

        // 3. Authenticate, decrypt, and verify SHA-256 + schema BEFORE writing anything to disk.
        BootstrapPayload payload;
        try
        {
            payload = DecryptAndVerifyArchive(archiveBytes, passphrase);
        }
        catch (CryptographicException)
        {
            return new BootstrapResult(
                BootstrapStatus.Failed,
                "Bootstrap archive integrity/authentication check failed (wrong key or corrupted archive).");
        }
        catch (Exception ex)
        {
            return new BootstrapResult(
                BootstrapStatus.Failed,
                $"Bootstrap archive verification failed: {ex.Message}");
        }

        // 4. Write atomically with restricted 600 permissions.
        try
        {
            WriteFileAtomicMode600(profilePath, payload.ProfileJson);

            if (!string.IsNullOrWhiteSpace(payload.PreferencesJson))
            {
                var prefsPath = Path.Combine(clubdeckConfigDir, "preferences.json");
                if (!File.Exists(prefsPath))
                {
                    WriteFileAtomicMode600(prefsPath, payload.PreferencesJson);
                }
            }
        }
        catch (Exception ex)
        {
            return new BootstrapResult(
                BootstrapStatus.Failed,
                $"Failed writing bootstrapped session files: {ex.GetType().Name}.");
        }

        // 5. Securely wipe and remove temporary bootstrap archive file if requested.
        var removed = false;
        if (hasFile && deleteArchiveFileOnSuccess)
        {
            removed = SecureDeleteFile(archiveFilePath!);
        }

        return new BootstrapResult(
            BootstrapStatus.InitializedFromArchive,
            "Verified and initialized Clubdeck session from encrypted bootstrap archive.",
            ProfileSha256Prefix: payload.ProfileSha256[..12],
            TemporaryMaterialRemoved: removed);
    }

    public static bool IsValidClubdeckProfileJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return false;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;

            var hasUserId = root.TryGetProperty("userId", out var uid) &&
                            ((uid.ValueKind == JsonValueKind.Number && uid.TryGetInt64(out var n) && n > 0) ||
                             (uid.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(uid.GetString())));

            var hasDirectToken = root.TryGetProperty("token", out var tok) &&
                                 tok.ValueKind == JsonValueKind.String &&
                                 !string.IsNullOrWhiteSpace(tok.GetString());

            var hasNestedToken = root.TryGetProperty("tokens", out var toks) &&
                                 toks.ValueKind == JsonValueKind.Object &&
                                 toks.TryGetProperty("auth", out var authTok) &&
                                 authTok.ValueKind == JsonValueKind.String &&
                                 !string.IsNullOrWhiteSpace(authTok.GetString());

            return hasUserId && (hasDirectToken || hasNestedToken);
        }
        catch
        {
            return false;
        }
    }

    public static void EnsureDirectoryMode700(string path)
    {
        Directory.CreateDirectory(path);
        if (OperatingSystem.IsLinux())
        {
            try
            {
                File.SetUnixFileMode(path,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            catch { }
        }
    }

    public static void EnforceFileMode600(string path)
    {
        if (!OperatingSystem.IsLinux() || !File.Exists(path)) return;
        try
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch { }
    }

    private static BootstrapPayload DecryptAndVerifyArchive(byte[] archiveBytes, string passphrase)
    {
        var minLen = MagicHeader.Length + SaltSize + NonceSize + TagSize + 2;
        if (archiveBytes.Length < minLen)
            throw new InvalidDataException("Archive is truncated.");

        if (!archiveBytes.AsSpan(0, MagicHeader.Length).SequenceEqual(MagicHeader))
            throw new InvalidDataException("Invalid bootstrap archive magic header.");

        var offset = MagicHeader.Length;
        var salt = archiveBytes.AsSpan(offset, SaltSize); offset += SaltSize;
        var nonce = archiveBytes.AsSpan(offset, NonceSize); offset += NonceSize;
        var tag = archiveBytes.AsSpan(offset, TagSize); offset += TagSize;
        var ciphertext = archiveBytes.AsSpan(offset);

        var key = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(passphrase),
            salt,
            Pbkdf2Iterations,
            HashAlgorithmName.SHA256,
            KeySize);

        var plaintext = new byte[ciphertext.Length];
        try
        {
            using var aes = new AesGcm(key, TagSize);
            aes.Decrypt(nonce, ciphertext, tag, plaintext, MagicHeader);

            var payload = JsonSerializer.Deserialize<BootstrapPayload>(plaintext)
                          ?? throw new InvalidDataException("Decrypted payload was empty.");

            var actualProfileHash = ComputeSha256Hex(payload.ProfileJson);
            if (!string.Equals(actualProfileHash, payload.ProfileSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Profile SHA-256 integrity mismatch.");

            if (!IsValidClubdeckProfileJson(payload.ProfileJson))
                throw new InvalidDataException("Decrypted profile JSON failed schema validation.");

            if (payload.PreferencesJson is not null && payload.PreferencesSha256 is not null)
            {
                var actualPrefsHash = ComputeSha256Hex(payload.PreferencesJson);
                if (!string.Equals(actualPrefsHash, payload.PreferencesSha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Preferences SHA-256 integrity mismatch.");
            }

            return payload;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    private static void WriteFileAtomicMode600(string targetPath, string content)
    {
        var dir = Path.GetDirectoryName(targetPath)!;
        EnsureDirectoryMode700(dir);

        var tmpPath = Path.Combine(dir, $".{Path.GetFileName(targetPath)}.{Guid.NewGuid():N}.tmp");
        var bytes = Encoding.UTF8.GetBytes(content);
        try
        {
            using (var fs = new FileStream(tmpPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                if (OperatingSystem.IsLinux())
                {
                    File.SetUnixFileMode(tmpPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(flushToDisk: true);
            }
            EnforceFileMode600(tmpPath);
            File.Move(tmpPath, targetPath, overwrite: true);
            EnforceFileMode600(targetPath);
        }
        finally
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
        }
    }

    private static bool SecureDeleteFile(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return false;
            var len = info.Length;
            if (len > 0 && len <= 64 * 1024 * 1024)
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None);
                var zeros = new byte[Math.Min(len, 4096)];
                long remaining = len;
                while (remaining > 0)
                {
                    var chunk = (int)Math.Min(remaining, zeros.Length);
                    fs.Write(zeros, 0, chunk);
                    remaining -= chunk;
                }
                fs.Flush(flushToDisk: true);
            }
            File.Delete(path);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static string ComputeSha256Hex(string text)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(text));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}
