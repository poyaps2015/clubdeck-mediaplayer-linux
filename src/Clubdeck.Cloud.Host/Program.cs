using System.Text;
using Clubdeck.Cloud.Host;
using Clubdeck.Cloud.Host.Configuration;
using Clubdeck.Linux.Core.Bootstrap;

// Clubhouse Android phone-login CLI commands (--android-login-*). These never start the web host.
if (args.Length > 0 && args[0].StartsWith("--android-", StringComparison.OrdinalIgnoreCase))
{
    return await AndroidAuthCli.RunAsync(args);
}

// Utility CLI subcommand to create an encrypted one-time bootstrap archive locally (never run inside Docker build):
//   Clubdeck.Cloud.Host --create-bootstrap <source-profile.json> <output-archive.enc>
// Passphrase is read from CDMP_BOOTSTRAP_PASSPHRASE env var so it never appears in process argv.
if (args.Length >= 3 && string.Equals(args[0], "--create-bootstrap", StringComparison.OrdinalIgnoreCase))
{
    var srcProfile = args[1];
    var outArchive = args[2];
    var srcPrefs = args.Length >= 4 ? args[3] : null;
    var passphrase = Environment.GetEnvironmentVariable("CDMP_BOOTSTRAP_PASSPHRASE");

    if (string.IsNullOrWhiteSpace(passphrase))
    {
        Console.Error.WriteLine("ERROR: Set CDMP_BOOTSTRAP_PASSPHRASE (min 12 chars) in the environment.");
        return 2;
    }
    if (!File.Exists(srcProfile))
    {
        Console.Error.WriteLine($"ERROR: Source profile not found: {srcProfile}");
        return 2;
    }

    var profileJson = await File.ReadAllTextAsync(srcProfile, Encoding.UTF8);
    var prefsJson = (!string.IsNullOrWhiteSpace(srcPrefs) && File.Exists(srcPrefs))
        ? await File.ReadAllTextAsync(srcPrefs, Encoding.UTF8)
        : null;

    var encrypted = EncryptedSessionBootstrap.CreateArchiveBytes(profileJson, passphrase, prefsJson);
    var outDir = Path.GetDirectoryName(Path.GetFullPath(outArchive))!;
    EncryptedSessionBootstrap.EnsureDirectoryMode700(outDir);
    await File.WriteAllBytesAsync(outArchive, encrypted);
    EncryptedSessionBootstrap.EnforceFileMode600(outArchive);

    var shaPrefix = EncryptedSessionBootstrap.ComputeSha256Hex(profileJson)[..12];
    Console.WriteLine($"Created encrypted bootstrap archive ({encrypted.Length} bytes, profile SHA-256 prefix={shaPrefix}).");
    return 0;
}

var options = CloudHostOptions.FromEnvironment();

// Point .NET XDG paths at the persistent volume before loading any settings stores
if (!string.IsNullOrWhiteSpace(options.DataRoot))
{
    Directory.CreateDirectory(options.ConfigDir);
    Directory.CreateDirectory(options.ShareDir);
    Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", options.ConfigDir);
    Environment.SetEnvironmentVariable("XDG_DATA_HOME", options.ShareDir);
}

var app = CloudHostApp.Build(options);
await app.RunAsync();
return 0;
