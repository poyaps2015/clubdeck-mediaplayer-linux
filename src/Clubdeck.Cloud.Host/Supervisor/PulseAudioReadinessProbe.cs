using System.Diagnostics;
using Clubdeck.Cloud.Host.Logging;

namespace Clubdeck.Cloud.Host.Supervisor;

/// <summary>Result of a bounded external command invocation (e.g. <c>pactl</c>).</summary>
public sealed record PulseAudioCommandResult(
    int ExitCode,
    string StandardOutput,
    string StandardError,
    bool TimedOut)
{
    public bool Succeeded => !TimedOut && ExitCode == 0;
}

/// <summary>Result of probing an isolated PulseAudio daemon for readiness and the preferred sink.</summary>
public sealed record PulseAudioProbeResult(
    bool Ready,
    string? Error,
    IReadOnlyList<string> Sinks,
    string? ServerName);

/// <summary>Injectable command runner used to make PulseAudio probing deterministic in tests.</summary>
public delegate Task<PulseAudioCommandResult> PulseAudioCommandRunner(
    string fileName,
    IReadOnlyList<string> arguments,
    TimeSpan timeout,
    CancellationToken cancellationToken);

/// <summary>
/// Real PulseAudio readiness probe for a specific isolated daemon socket.
/// It never talks to the user's default PulseAudio server: every invocation passes
/// <c>--server=unix:&lt;socket&gt;</c> explicitly and is bounded by a timeout with process-tree kill.
/// </summary>
public sealed class PulseAudioReadinessProbe
{
    private static readonly TimeSpan DefaultCommandTimeout = TimeSpan.FromSeconds(2);
    private readonly PulseAudioCommandRunner _runner;
    private readonly TimeSpan _commandTimeout;

    public PulseAudioReadinessProbe(PulseAudioCommandRunner? commandRunner = null, TimeSpan? commandTimeout = null)
    {
        _runner = commandRunner ?? RunCommandAsync;
        _commandTimeout = commandTimeout is { } timeout && timeout > TimeSpan.Zero
            ? timeout
            : DefaultCommandTimeout;
    }

    public TimeSpan CommandTimeout => _commandTimeout;

    /// <summary>
    /// Verifies that the PulseAudio daemon at <paramref name="socketPath"/> is reachable and that the
    /// preferred sink (if configured) is present in <c>pactl list short sinks</c>.
    /// </summary>
    public async Task<PulseAudioProbeResult> CheckAsync(
        string? socketPath,
        string preferredSinkName,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(socketPath))
            return new PulseAudioProbeResult(false, "PulseAudio socket path is not configured.", Array.Empty<string>(), null);

        var server = socketPath.StartsWith("unix:", StringComparison.OrdinalIgnoreCase)
            ? socketPath
            : "unix:" + socketPath;

        var info = await InvokeAsync("pactl", new[] { $"--server={server}", "info" }, ct).ConfigureAwait(false);
        if (info.TimedOut)
            return new PulseAudioProbeResult(false,
                $"PulseAudio info probe timed out after {_commandTimeout.TotalMilliseconds:0} ms.",
                Array.Empty<string>(), null);
        if (info.ExitCode != 0)
            return new PulseAudioProbeResult(false,
                "PulseAudio info probe failed: " + SummarizeFailure(info),
                Array.Empty<string>(), null);

        var serverName = ParseServerName(info.StandardOutput);

        var sinksResult = await InvokeAsync("pactl", new[] { $"--server={server}", "list", "short", "sinks" }, ct).ConfigureAwait(false);
        if (sinksResult.TimedOut)
            return new PulseAudioProbeResult(false,
                $"PulseAudio sink probe timed out after {_commandTimeout.TotalMilliseconds:0} ms.",
                Array.Empty<string>(), serverName);
        if (sinksResult.ExitCode != 0)
            return new PulseAudioProbeResult(false,
                "PulseAudio sink probe failed: " + SummarizeFailure(sinksResult),
                Array.Empty<string>(), serverName);

        var sinks = ParseSinkNames(sinksResult.StandardOutput);
        if (sinks.Count == 0)
            return new PulseAudioProbeResult(false,
                "PulseAudio is reachable but reported no available sinks.",
                sinks, serverName);

        if (!string.IsNullOrWhiteSpace(preferredSinkName) &&
            !sinks.Any(s => string.Equals(s, preferredSinkName.Trim(), StringComparison.OrdinalIgnoreCase)))
        {
            return new PulseAudioProbeResult(false,
                $"Preferred PulseAudio sink '{preferredSinkName.Trim()}' is not available (found: {string.Join(", ", sinks.Take(8))}).",
                sinks, serverName);
        }

        return new PulseAudioProbeResult(true, null, sinks, serverName);
    }

    private async Task<PulseAudioCommandResult> InvokeAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        CancellationToken ct)
    {
        try
        {
            return await _runner(fileName, arguments, _commandTimeout, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new PulseAudioCommandResult(-1, "", SecretRedactor.Sanitize(ex.Message), false);
        }
    }

    /// <summary>Parses the <c>Server Name:</c> header from <c>pactl info</c> output.</summary>
    public static string? ParseServerName(string? output)
    {
        if (string.IsNullOrWhiteSpace(output)) return null;
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("Server Name:", StringComparison.OrdinalIgnoreCase))
            {
                var value = line["Server Name:".Length..].Trim();
                return value.Length == 0 ? null : value;
            }
        }
        return null;
    }

    /// <summary>
    /// Parses sink names from <c>pactl list short sinks</c> output.
    /// Each non-empty line is whitespace/tab separated; column 1 (0-based) is the sink name.
    /// </summary>
    public static IReadOnlyList<string> ParseSinkNames(string? output)
    {
        var names = new List<string>();
        if (string.IsNullOrWhiteSpace(output)) return names;

        foreach (var raw in output.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            var parts = line.Split(new[] { '\t', ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) continue;
            var name = parts[1].Trim();
            if (name.Length == 0) continue;
            if (!names.Contains(name, StringComparer.OrdinalIgnoreCase))
                names.Add(name);
        }
        return names;
    }

    /// <summary>Runs <c>pactl</c> with <c>--server=...</c> prepended and a bounded timeout.</summary>
    public static Task<PulseAudioCommandResult> RunPactlAsync(
        string server,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var fullArgs = new List<string>(1 + (arguments?.Count ?? 0)) { $"--server={server}" };
        if (arguments is not null) fullArgs.AddRange(arguments);
        return RunCommandAsync("pactl", fullArgs, timeout, cancellationToken);
    }

    /// <summary>
    /// Runs an external command with redirected output, a linked timeout CTS, and process-tree kill
    /// on timeout or caller cancellation. Caller cancellation is rethrown; timeouts return TimedOut=true.
    /// </summary>
    public static async Task<PulseAudioCommandResult> RunCommandAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (timeout <= TimeSpan.Zero) timeout = DefaultCommandTimeout;

        var psi = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        if (arguments is not null)
        {
            foreach (var arg in arguments) psi.ArgumentList.Add(arg);
        }

        Process? process = null;
        try
        {
            process = new Process { StartInfo = psi };
            if (!process.Start())
                return new PulseAudioCommandResult(-1, "", $"Failed to start {fileName}.", false);

            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();

            var timedOut = false;
            using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                timeoutCts.CancelAfter(timeout);
                try
                {
                    await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        TryKill(process);
                        await WaitForExitBoundedAsync(process).ConfigureAwait(false);
                        throw;
                    }

                    timedOut = true;
                    TryKill(process);
                    await WaitForExitBoundedAsync(process).ConfigureAwait(false);
                }
            }

            var stdout = await ReadBoundedAsync(stdoutTask).ConfigureAwait(false);
            var stderr = await ReadBoundedAsync(stderrTask).ConfigureAwait(false);
            var exitCode = timedOut ? -1 : SafeExitCode(process);
            return new PulseAudioCommandResult(exitCode, stdout, stderr, timedOut);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (process is not null) TryKill(process);
            return new PulseAudioCommandResult(-1, "", SecretRedactor.Sanitize(ex.Message), false);
        }
        finally
        {
            try { process?.Dispose(); } catch { }
        }
    }

    private static string SummarizeFailure(PulseAudioCommandResult result)
    {
        var line = FirstNonEmptyLine(result.StandardError) ?? FirstNonEmptyLine(result.StandardOutput);
        if (string.IsNullOrWhiteSpace(line))
            return result.TimedOut ? "timed out" : $"exit code {result.ExitCode}";

        var safe = SecretRedactor.Sanitize(line.Trim());
        return safe.Length > 240 ? safe[..240] + "…" : safe;
    }

    private static string? FirstNonEmptyLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length > 0) return line;
        }
        return null;
    }

    private static async Task<string> ReadBoundedAsync(Task<string> readTask)
    {
        try
        {
            return await readTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch
        {
            return "";
        }
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch
        {
        }
    }

    private static async Task WaitForExitBoundedAsync(Process process)
    {
        try
        {
            await process.WaitForExitAsync(CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(1))
                .ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private static int SafeExitCode(Process process)
    {
        try { return process.ExitCode; }
        catch { return -1; }
    }
}
