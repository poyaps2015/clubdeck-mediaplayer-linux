using System.Text;
using System.Text.Json;
using Clubdeck.Linux.Core.Bootstrap;

namespace Clubdeck.Linux.Core.AndroidAuth;

/// <summary>
/// Persists the synthetic Android device identity and an optional pending phone-login request.
/// The separated CLI commands share this state so start/complete use the same CH-DeviceId.
/// Pending SMS logins expire after <see cref="PendingLoginLifetime"/> and are removed on the
/// next load/save. State is plain JSON (phone number, device identifiers); it is protected by
/// Unix mode 600 on the file and mode 700 on its directory.
/// </summary>
public sealed class AndroidAuthStateStore
{
    /// <summary>How long a pending SMS-code login may be completed.</summary>
    public static readonly TimeSpan PendingLoginLifetime = TimeSpan.FromMinutes(10);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly string _path;
    private readonly TimeProvider _timeProvider;

    public AndroidAuthStateStore(string path, TimeProvider? timeProvider = null)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("State file path is required.", nameof(path));
        _path = Path.GetFullPath(path);
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public string StatePath => _path;

    public AndroidAuthState LoadOrCreate()
    {
        if (!File.Exists(_path))
            return new AndroidAuthState();

        // Enforce private permissions even on files created before Phase 5.4.
        EncryptedSessionBootstrap.EnforceFileMode600(_path);

        AndroidAuthState? state;
        try
        {
            state = JsonSerializer.Deserialize<AndroidAuthState>(
                File.ReadAllText(_path, Encoding.UTF8), JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"Android auth state file is not valid JSON: {_path}", ex);
        }

        if (state is null)
            throw new InvalidDataException($"Android auth state file was empty: {_path}");

        state.Device ??= new AndroidDeviceProfile();
        state.Device.EnsureDefaults();

        var now = _timeProvider.GetUtcNow();
        var expired = false;
        if (state.Pending is not null)
        {
            if (IsExpired(state.Pending, now))
            {
                state.Pending = null;
                expired = true;
            }
            else if (string.IsNullOrWhiteSpace(state.Pending.PhoneNumber))
            {
                state.Pending = null;
                expired = true;
            }
            else
            {
                state.Pending.PhoneNumber = AndroidAuthInput.NormalizePhoneNumber(state.Pending.PhoneNumber);
            }
        }

        if (expired)
            Save(state); // rewrite without stale phone/session data

        return state;
    }

    public void Save(AndroidAuthState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        state.Device ??= new AndroidDeviceProfile();
        state.Device.EnsureDefaults();
        if (state.Pending is not null && IsExpired(state.Pending, _timeProvider.GetUtcNow()))
            state.Pending = null;

        AndroidAuthFile.WriteAllTextAtomic600(_path, JsonSerializer.Serialize(state, JsonOptions));
    }

    private static bool IsExpired(PendingAndroidLogin pending, DateTimeOffset now)
        => pending.RequestedAtUtc == default || now - pending.RequestedAtUtc >= PendingLoginLifetime;
}
