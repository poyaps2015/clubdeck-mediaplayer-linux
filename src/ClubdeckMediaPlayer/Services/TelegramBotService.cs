using System.IO;
using System.Net.Http;
using System.Text.Json;
using ClubdeckMediaPlayer.Models;

namespace ClubdeckMediaPlayer.Services;

public sealed class TelegramBotService : IDisposable
{
    private readonly HttpClient _http = DirectHttp.Create(TimeSpan.FromSeconds(40));

    // Downloads can legitimately take far longer than a normal Bot API call, so they use a
    // separate client. The per-read cancellation token still allows the caller to abort.
    private readonly HttpClient _downloadHttp = DirectHttp.Create(Timeout.InfiniteTimeSpan);
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly SemaphoreSlim _updateGate = new(1, 1);
    private CancellationTokenSource? _cts;
    private Task? _pollingTask;
    private string? _token;
    private int _generation;
    private WebhookRuntime? _webhookRuntime;
    private string? _webhookSecret;

    public bool IsRunning => _webhookRuntime is not null || _pollingTask is { IsCompleted: false };
    public bool IsWebhookMode => _webhookRuntime is not null;
    public string? MiniAppUrl { get; set; }

    private sealed record WebhookRuntime(
        int Generation,
        Func<long, long, string, Task> OnMessage,
        Func<long, long, string, Task>? OnCallback,
        Action<string>? OnStatus,
        Func<long, long, TelegramMediaInfo, Task>? OnMedia);

    /// <summary>
    /// Base URL for the Telegram Bot API. Defaults to the official cloud API; a custom URL is
    /// restricted to loopback so a locally hosted Bot API server is never exposed publicly.
    /// </summary>
    public string ApiBaseUrl { get; set; } = TelegramApiSettings.DefaultApiBaseUrl;

    public TelegramWebAppIdentity? ValidateMiniAppInitData(string initData)
    {
        return TelegramWebAppAuth.Validate(initData, _token);
    }

    public async Task StartAsync(string token, Func<long, long, string, Task> onMessage, Func<long, long, string, Task>? onCallback = null, Action<string>? onStatus = null, Func<long, long, TelegramMediaInfo, Task>? onMedia = null)
    {
        if (string.IsNullOrWhiteSpace(token)) throw new ArgumentException("Enter the Telegram bot token.", nameof(token));

        await _lifecycle.WaitAsync();
        try
        {
            await StopCoreAsync();

            _token = token.Trim();
            using (var response = await _http.GetAsync(ApiUrl("getMe")))
            {
                var json = await response.Content.ReadAsStringAsync();
                using var doc = JsonDocument.Parse(json);
                if (!response.IsSuccessStatusCode || !doc.RootElement.GetProperty("ok").GetBoolean())
                    throw new InvalidOperationException(ReadTelegramError(doc.RootElement, "Telegram rejected this bot token."));
            }

            // Long polling and webhooks cannot be active at the same time.
            await CallSimpleAsync("deleteWebhook?drop_pending_updates=false", CancellationToken.None);

            // Every loop carries the generation it was started with. StopAsync invalidates the
            // generation before cancelling, so a delayed loop can never keep polling in parallel.
            var generation = Interlocked.Increment(ref _generation);
            _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            _pollingTask = Task.Run(() => PollLoopAsync(onMessage, onCallback, onStatus, onMedia, generation, ct));
            onStatus?.Invoke("Telegram bot connected. Waiting for commands.");
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    public async Task StartWebhookAsync(
        string token,
        string webhookUrl,
        string? secretToken,
        Func<long, long, string, Task> onMessage,
        Func<long, long, string, Task>? onCallback = null,
        Action<string>? onStatus = null,
        Func<long, long, TelegramMediaInfo, Task>? onMedia = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(token)) throw new ArgumentException("Enter the Telegram bot token.", nameof(token));
        if (string.IsNullOrWhiteSpace(webhookUrl) ||
            !Uri.TryCreate(webhookUrl, UriKind.Absolute, out var webhookUri) ||
            (webhookUri.Scheme != Uri.UriSchemeHttp && webhookUri.Scheme != Uri.UriSchemeHttps))
            throw new InvalidOperationException("The Telegram webhook URL must be an absolute http or https URL.");

        await _lifecycle.WaitAsync(cancellationToken);
        try
        {
            await StopCoreAsync();

            _token = token.Trim();
            using (var response = await _http.GetAsync(ApiUrl("getMe"), cancellationToken))
            {
                var json = await response.Content.ReadAsStringAsync(cancellationToken);
                using var doc = JsonDocument.Parse(json);
                if (!response.IsSuccessStatusCode || !doc.RootElement.GetProperty("ok").GetBoolean())
                    throw new InvalidOperationException(ReadTelegramError(doc.RootElement, "Telegram rejected this bot token."));
            }

            var payload = new Dictionary<string, object?>
            {
                ["url"] = webhookUrl.Trim(),
                ["allowed_updates"] = new[] { "message", "callback_query" },
                ["drop_pending_updates"] = false
            };
            if (!string.IsNullOrWhiteSpace(secretToken))
                payload["secret_token"] = secretToken.Trim();

            using (var content = new StringContent(JsonSerializer.Serialize(payload), System.Text.Encoding.UTF8, "application/json"))
            using (var response = await _http.PostAsync(ApiUrl("setWebhook"), content, cancellationToken))
            {
                var body = await response.Content.ReadAsStringAsync(cancellationToken);
                using var doc = JsonDocument.Parse(body);
                if (!response.IsSuccessStatusCode || !doc.RootElement.GetProperty("ok").GetBoolean())
                    throw new InvalidOperationException(ReadTelegramError(doc.RootElement, "Telegram rejected the webhook registration."));
            }

            var generation = Interlocked.Increment(ref _generation);
            _cts = new CancellationTokenSource();
            _webhookSecret = string.IsNullOrWhiteSpace(secretToken) ? null : secretToken.Trim();
            _webhookRuntime = new WebhookRuntime(generation, onMessage, onCallback, onStatus, onMedia);
            onStatus?.Invoke("Telegram bot connected (webhook mode). Waiting for commands.");
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    public bool ValidateWebhookSecret(string? candidate)
    {
        var expected = _webhookSecret;
        if (string.IsNullOrEmpty(expected) || string.IsNullOrEmpty(candidate)) return false;
        var a = System.Text.Encoding.UTF8.GetBytes(expected);
        var b = System.Text.Encoding.UTF8.GetBytes(candidate);
        return System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(a, b);
    }

    public static bool ValidateWebhookUpdateShape(JsonElement update)
    {
        return update.ValueKind == JsonValueKind.Object &&
               update.TryGetProperty("update_id", out var id) &&
               id.ValueKind == JsonValueKind.Number &&
               id.TryGetInt64(out _);
    }

    /// <summary>
    /// Processes one webhook update through the same message/callback/media pipeline as polling.
    /// Returns false when the bot is not currently running in webhook mode.
    /// </summary>
    public async Task<bool> ProcessWebhookUpdateAsync(JsonElement update, CancellationToken cancellationToken = default)
    {
        var runtime = _webhookRuntime;
        if (runtime is null) return false;
        if (!ValidateWebhookUpdateShape(update))
            throw new ArgumentException("Invalid Telegram update payload.");

        await _updateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!ReferenceEquals(_webhookRuntime, runtime)) return false;
            await ProcessUpdateAsync(update, runtime.OnMessage, runtime.OnCallback, runtime.OnStatus, runtime.OnMedia, cancellationToken).ConfigureAwait(false);
            return true;
        }
        finally
        {
            _updateGate.Release();
        }
    }

    public async Task StopAsync()
    {
        await _lifecycle.WaitAsync();
        try
        {
            await StopCoreAsync();
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    private async Task StopCoreAsync()
    {
        Interlocked.Increment(ref _generation);
        _webhookRuntime = null;
        _webhookSecret = null;
        var cts = _cts;
        _cts = null;
        if (cts is null)
        {
            _token = null;
            return;
        }

        try { cts.Cancel(); } catch { }
        try
        {
            if (_pollingTask is not null) await _pollingTask;
        }
        catch (OperationCanceledException) { }
        finally
        {
            cts.Dispose();
            _pollingTask = null;
            _token = null;
        }
    }

    public async Task SendMessageAsync(long chatId, string message, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(_token)) return;
        var payload = JsonSerializer.Serialize(new { chat_id = chatId, text = message, disable_web_page_preview = true });
        using var content = new StringContent(payload, System.Text.Encoding.UTF8, "application/json");
        using var response = await _http.PostAsync(ApiUrl("sendMessage"), content, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        using var doc = JsonDocument.Parse(body);
        if (!response.IsSuccessStatusCode || !doc.RootElement.GetProperty("ok").GetBoolean())
            throw new InvalidOperationException(ReadTelegramError(doc.RootElement, "Could not send Telegram reply."));
    }

    private async Task PollLoopAsync(Func<long, long, string, Task> onMessage, Func<long, long, string, Task>? onCallback, Action<string>? onStatus, Func<long, long, TelegramMediaInfo, Task>? onMedia, int generation, CancellationToken cancellationToken)
    {
        long offset = 0;
        var reportedError = false;
        while (!cancellationToken.IsCancellationRequested && generation == Volatile.Read(ref _generation))
        {
            try
            {
                var url = ApiUrl($"getUpdates?offset={offset}&timeout=25&allowed_updates=%5B%22message%22%2C%22callback_query%22%5D");
                using var response = await _http.GetAsync(url, cancellationToken);
                var body = await response.Content.ReadAsStringAsync(cancellationToken);
                using var doc = JsonDocument.Parse(body);
                if (!response.IsSuccessStatusCode || !doc.RootElement.GetProperty("ok").GetBoolean())
                    throw new InvalidOperationException(ReadTelegramError(doc.RootElement, "Telegram polling failed."));

                if (reportedError)
                {
                    reportedError = false;
                    onStatus?.Invoke("Telegram bot connected. Waiting for commands.");
                }

                foreach (var update in doc.RootElement.GetProperty("result").EnumerateArray())
                {
                    offset = update.GetProperty("update_id").GetInt64() + 1;
                    await ProcessUpdateAsync(update, onMessage, onCallback, onStatus, onMedia, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                reportedError = true;
                onStatus?.Invoke("Telegram connection issue: " + ex.Message);
                try { await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken); }
                catch (OperationCanceledException) { break; }
            }
        }
    }


    private static string SanitizeStatusMessage(string? message)
    {
        if (string.IsNullOrEmpty(message)) return string.Empty;
        var s = System.Text.RegularExpressions.Regex.Replace(message, @"(?:(?<=bot)|\b)\d{7,12}:[A-Za-z0-9_-]{25,}\b", "<REDACTED_TG_TOKEN>");
        s = System.Text.RegularExpressions.Regex.Replace(s, @"(?i)\bBearer\s+[A-Za-z0-9._~+/=-]{8,}", "Bearer <REDACTED>");
        return s;
    }

    private async Task ProcessUpdateAsync(
        JsonElement update,
        Func<long, long, string, Task> onMessage,
        Func<long, long, string, Task>? onCallback,
        Action<string>? onStatus,
        Func<long, long, TelegramMediaInfo, Task>? onMedia,
        CancellationToken cancellationToken)
    {
        if (update.TryGetProperty("callback_query", out var callback))
        {
            var callbackId = callback.GetProperty("id").GetString() ?? "";
            var fromId = callback.GetProperty("from").GetProperty("id").GetInt64();
            var callbackMessage = callback.GetProperty("message");
            var callbackChatId = callbackMessage.GetProperty("chat").GetProperty("id").GetInt64();
            var data = callback.TryGetProperty("data", out var dataNode) ? dataNode.GetString() ?? "" : "";
            try { if (onCallback is not null) await onCallback(fromId, callbackChatId, data).ConfigureAwait(false); }
            catch (Exception ex) { onStatus?.Invoke("Telegram button error: " + SanitizeStatusMessage(ex.Message)); }
            try { await AnswerCallbackAsync(callbackId, cancellationToken).ConfigureAwait(false); } catch { }
            return;
        }
        if (!update.TryGetProperty("message", out var message)) return;
        if (!message.TryGetProperty("text", out var textNode))
        {
            // Audio and video files (sent directly or forwarded) arrive as messages
            // without text. They are handled in the same private-chat pipeline.
            if (onMedia is not null &&
                message.TryGetProperty("from", out var mediaFrom) && mediaFrom.TryGetProperty("id", out var mediaUser) &&
                message.TryGetProperty("chat", out var mediaChat) && mediaChat.TryGetProperty("id", out var mediaChatId) &&
                string.Equals(mediaChat.TryGetProperty("type", out var mediaType) ? mediaType.GetString() : "", "private", StringComparison.OrdinalIgnoreCase) &&
                TryReadMedia(message, out var mediaInfo))
            {
                try { await onMedia(mediaUser.GetInt64(), mediaChatId.GetInt64(), mediaInfo).ConfigureAwait(false); }
                catch (Exception ex)
                {
                    var safe = SanitizeStatusMessage(ex.Message);
                    onStatus?.Invoke("Telegram media error: " + safe);
                    try { await SendMessageAsync(mediaChatId.GetInt64(), "Could not add media: " + safe, cancellationToken).ConfigureAwait(false); } catch { }
                }
            }
            return;
        }
        if (!message.TryGetProperty("from", out var fromNode) || !fromNode.TryGetProperty("id", out var userNode)) return;
        if (!message.TryGetProperty("chat", out var chatNode) || !chatNode.TryGetProperty("id", out var chatIdNode)) return;
        var chatType = chatNode.TryGetProperty("type", out var typeNode) ? typeNode.GetString() : "";
        if (!string.Equals(chatType, "private", StringComparison.OrdinalIgnoreCase)) return;
        try { await onMessage(userNode.GetInt64(), chatIdNode.GetInt64(), textNode.GetString() ?? "").ConfigureAwait(false); }
        catch (Exception ex)
        {
            var safe = SanitizeStatusMessage(ex.Message);
            onStatus?.Invoke("Telegram command error: " + safe);
            try { await SendMessageAsync(chatIdNode.GetInt64(), "Command failed: " + safe, cancellationToken).ConfigureAwait(false); } catch { }
        }
    }

    public async Task SendMenuAsync(long chatId, string message, TelegramRole? role, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(_token)) return;
        var rows = new List<object[]>();
        if (Uri.TryCreate(MiniAppUrl, UriKind.Absolute, out var miniAppUri) && miniAppUri.Scheme == Uri.UriSchemeHttps)
            rows.Add(new object[] { new { text = "📱 Open Clubdeck Mini App", web_app = new { url = miniAppUri.ToString() } } });
        if (role is TelegramRole.Admin or TelegramRole.Dj)
        {
            rows.Add(new object[] { Button("🌐 Online Stream", "menu:online"), Button("💾 Local Audio", "menu:local") });
            rows.Add(new object[] { Button("🎬 Videos", "menu:video") });
        }
        rows.Add(new object[] { Button("🎵 Now playing", "view:now"), Button("📃 Queue", "view:queue") });
        rows.Add(new object[] { Button("🔄 Refresh", "view:menu") });
        if (role == TelegramRole.Admin) rows.Add(new object[] { Button("👥 Users", "admin:users"), Button("🧹 Clear queue", "admin:clear") });
        if (role == TelegramRole.Admin) rows.Add(new object[] { Button("✏️ Set club & watch", "input:watch"), Button("▶️ Start watch", "watch:start") });
        if (role == TelegramRole.Admin) rows.Add(new object[] { Button("🛑 Stop watch", "watch:stop"), Button("📡 Status", "watch:status") });
        if (role == TelegramRole.Admin) rows.Add(new object[] { Button("🧭 UI dump", "watch:dump"), Button("🚀 Launch Clubdeck", "watch:launch") });
        var payload = JsonSerializer.Serialize(new { chat_id = chatId, text = message, reply_markup = new { inline_keyboard = rows } });
        using var content = new StringContent(payload, System.Text.Encoding.UTF8, "application/json");
        using var response = await _http.PostAsync(ApiUrl("sendMessage"), content, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        using var doc = JsonDocument.Parse(body);
        if (!response.IsSuccessStatusCode || !doc.RootElement.GetProperty("ok").GetBoolean())
            throw new InvalidOperationException(ReadTelegramError(doc.RootElement, "Could not send Telegram menu."));
    }

    public async Task SetChatMenuButtonAsync(CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(_token) || string.IsNullOrWhiteSpace(MiniAppUrl)) return;
        if (!Uri.TryCreate(MiniAppUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) return;

        var payload = JsonSerializer.Serialize(new
        {
            menu_button = new
            {
                type = "web_app",
                text = "📱 Open Mini App",
                web_app = new { url = MiniAppUrl }
            }
        });
        using var content = new StringContent(payload, System.Text.Encoding.UTF8, "application/json");
        using var response = await _http.PostAsync(ApiUrl("setChatMenuButton"), content, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        using var doc = JsonDocument.Parse(body);
        if (!response.IsSuccessStatusCode || !doc.RootElement.GetProperty("ok").GetBoolean())
        {
            var err = ReadTelegramError(doc.RootElement, "Could not set chat menu button.");
            throw new InvalidOperationException(err);
        }
    }

    public Task SendOnlineMenuAsync(long chatId, string message, CancellationToken cancellationToken = default)
    {
        var rows = new List<object[]>
        {
            new object[] { Button("▶ Play", "ctl:play"), Button("Ⅱ Pause", "ctl:pause"), Button("⏭ Next", "ctl:next") },
            new object[] { Button("⏮ Previous", "ctl:prev"), Button("⏹ Stop", "ctl:stop") },
            new object[] { Button("🔎 Search YouTube", "input:search"), Button("➕ Add link", "input:add") },
            new object[] { Button("🔉 Volume −", "vol:down"), Button("🔊 Volume +", "vol:up") },
            new object[] { Button("🎵 Now playing", "on:now"), Button("📃 Queue", "on:queue") },
            new object[] { Button("⬅ Back", "menu:main") }
        };
        return PostKeyboardAsync(chatId, message, rows, cancellationToken);
    }

    public Task SendLocalMenuAsync(long chatId, string message, TelegramRole? role, CancellationToken cancellationToken = default)
    {
        var rows = new List<object[]>
        {
            new object[] { Button("▶ Play", "loc:play"), Button("Ⅱ Pause", "loc:pause"), Button("⏭ Next", "loc:next") },
            new object[] { Button("⏮ Previous", "loc:prev"), Button("⏹ Stop", "loc:stop") },
            new object[] { Button("🔉 Volume −", "loc:voldown"), Button("🔊 Volume +", "loc:volup") },
            new object[] { Button("🎵 Now playing", "loc:now"), Button("📃 Local playlist", "loc:list") },
            new object[] { Button("⬅ Back", "menu:main") }
        };
        if (role == TelegramRole.Admin) rows.Insert(rows.Count - 1, new object[] { Button("🧹 Clear local list", "loc:clear") });
        return PostKeyboardAsync(chatId, message, rows, cancellationToken);
    }

    public Task SendVideoMenuAsync(long chatId, string message, TelegramRole? role, CancellationToken cancellationToken = default)
    {
        var rows = new List<object[]>
        {
            new object[] { Button("▶ Play", "vid:play"), Button("Ⅱ Pause", "vid:pause"), Button("⏭ Next", "vid:next") },
            new object[] { Button("⏮ Previous", "vid:prev"), Button("⏹ Stop", "vid:stop") },
            new object[] { Button("🎬 Video playlist", "vid:list"), Button("🔉 Volume −", "vid:voldown"), Button("🔊 Volume +", "vid:volup") },
            new object[] { Button("⬅ Back", "menu:main") }
        };
        return PostKeyboardAsync(chatId, message, rows, cancellationToken);
    }

    public Task SendButtonRowAsync(long chatId, string message, params (string Text, string Data)[] buttons)
    {
        var rows = new List<object[]> { buttons.Select(b => Button(b.Text, b.Data)).ToArray() };
        return PostKeyboardAsync(chatId, message, rows, CancellationToken.None);
    }

    private async Task PostKeyboardAsync(long chatId, string message, List<object[]> rows, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_token)) return;
        var payload = JsonSerializer.Serialize(new { chat_id = chatId, text = message, reply_markup = new { inline_keyboard = rows } });
        using var content = new StringContent(payload, System.Text.Encoding.UTF8, "application/json");
        using var response = await _http.PostAsync(ApiUrl("sendMessage"), content, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        using var doc = JsonDocument.Parse(body);
        if (!response.IsSuccessStatusCode || !doc.RootElement.GetProperty("ok").GetBoolean())
            throw new InvalidOperationException(ReadTelegramError(doc.RootElement, "Could not send Telegram menu."));
    }

    public async Task<string> DownloadFileAsync(string fileId, string folder, string baseName, string? preferredExtension, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(_token)) throw new InvalidOperationException("The Telegram bot is not running.");
        using var infoResponse = await _http.GetAsync(ApiUrl("getFile?file_id=" + Uri.EscapeDataString(fileId)), cancellationToken);
        var infoBody = await infoResponse.Content.ReadAsStringAsync(cancellationToken);
        using var infoDoc = JsonDocument.Parse(infoBody);
        if (!infoResponse.IsSuccessStatusCode || !infoDoc.RootElement.GetProperty("ok").GetBoolean())
            throw new InvalidOperationException(ReadTelegramError(infoDoc.RootElement, "Telegram could not provide this file."));
        var remotePath = infoDoc.RootElement.GetProperty("result").TryGetProperty("file_path", out var pathNode) ? pathNode.GetString() : null;
        if (string.IsNullOrWhiteSpace(remotePath))
            throw new InvalidOperationException("Telegram did not return a download path for this file.");

        // Only media containers from the catalog are accepted. This keeps a mislabelled Telegram
        // document from being saved with an executable or otherwise unexpected extension.
        var extension = MediaFormatCatalog.NormalizeMediaExtension(preferredExtension)
                        ?? MediaFormatCatalog.NormalizeMediaExtension(Path.GetExtension(remotePath))
                        ?? throw new InvalidOperationException("This file type is not supported for playback.");

        baseName = SafeFileBaseName(baseName);
        Directory.CreateDirectory(folder);
        var finalPath = Path.Combine(folder, baseName + extension);
        if (File.Exists(finalPath) && new FileInfo(finalPath).Length > 0) return finalPath;

        // A local Bot API server (--local) reports an absolute path on this machine. Use it
        // directly instead of downloading it again over HTTP.
        if (Path.IsPathRooted(remotePath) && File.Exists(remotePath))
            return await CopyLocalFileAsync(remotePath, folder, finalPath, cancellationToken);

        var partPath = finalPath + ".part";
        try
        {
            using var fileResponse = await _downloadHttp.GetAsync(ApiFileUrl(EscapeRemotePath(remotePath)), HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (!fileResponse.IsSuccessStatusCode)
                throw new InvalidOperationException("Telegram file download failed (HTTP " + (int)fileResponse.StatusCode + ").");

            // A known length only lets us fail early when the disk cannot hold the file. There is
            // no size cap: the copy runs until the stream ends or a real I/O error occurs.
            var declaredLength = fileResponse.Content.Headers.ContentLength;
            if (declaredLength is > 0) EnsureFreeSpace(folder, declaredLength.Value);

            long copied = 0;
            await using (var source = await fileResponse.Content.ReadAsStreamAsync(cancellationToken))
            await using (var target = File.Create(partPath))
            {
                var buffer = new byte[81920];
                int read;
                while ((read = await source.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    copied += read;
                    await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                }
            }

            if (copied == 0)
                throw new InvalidOperationException("Telegram returned an empty file.");

            // A declared length is used only to detect a truncated transfer, never as a cap.
            if (declaredLength is > 0 && copied != declaredLength.Value)
                throw new InvalidOperationException("The Telegram download ended before the complete file was received.");

            File.Move(partPath, finalPath, true);
            return finalPath;
        }
        catch
        {
            try { if (File.Exists(partPath)) File.Delete(partPath); } catch { }
            throw;
        }
    }

    /// <summary>
    /// Copies a file that the local Bot API server already wrote to disk into the normal
    /// LocalAudio/LocalVideo folder. A file that is already inside that folder is kept in place.
    /// </summary>
    private static async Task<string> CopyLocalFileAsync(string sourcePath, string folder, string finalPath, CancellationToken cancellationToken)
    {
        var sourceInfo = new FileInfo(sourcePath);
        if (!sourceInfo.Exists)
            throw new InvalidOperationException("The local Telegram server file is no longer available.");

        var sourceFull = sourceInfo.FullName;
        var finalFull = Path.GetFullPath(finalPath);
        if (string.Equals(sourceFull, finalFull, StringComparison.OrdinalIgnoreCase))
            return finalFull;

        // The server's storage folder may already be the destination folder.
        var folderFull = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (sourceFull.StartsWith(folderFull, StringComparison.OrdinalIgnoreCase))
            return sourceFull;

        // Only guard against the disk genuinely not having room for the copy. The copy itself
        // has no size cap and runs until the source is fully read.
        EnsureFreeSpace(folder, sourceInfo.Length);

        var partPath = finalFull + ".part";
        try
        {
            long copied = 0;
            await using (var input = File.OpenRead(sourceFull))
            await using (var target = File.Create(partPath))
            {
                var buffer = new byte[81920];
                int read;
                while ((read = await input.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    copied += read;
                    await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                }
            }

            if (copied == 0)
                throw new InvalidOperationException("Telegram returned an empty file.");

            if (copied != sourceInfo.Length)
                throw new InvalidOperationException("The local Telegram server file changed while it was being copied.");

            File.Move(partPath, finalFull, true);
            return finalFull;
        }
        catch
        {
            try { if (File.Exists(partPath)) File.Delete(partPath); } catch { }
            throw;
        }
    }

    /// <summary>
    /// Fails early when the destination drive cannot hold the incoming file. This is a dynamic
    /// free-space check, not a maximum size, and it is skipped when the size or drive is unknown.
    /// </summary>
    private static void EnsureFreeSpace(string folder, long requiredBytes)
    {
        if (requiredBytes <= 0) return;
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(folder));
            if (string.IsNullOrEmpty(root)) return;
            var drive = new DriveInfo(root);
            if (!drive.IsReady) return;
            var available = drive.AvailableFreeSpace;
            if (available < requiredBytes)
                throw new InvalidOperationException(
                    $"Not enough free disk space for this file: {FormatSize(requiredBytes)} required, {FormatSize(available)} available.");
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch
        {
            // Free-space probing is best effort. The write itself will report a real I/O error.
        }
    }

    private static string SafeFileBaseName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = string.Concat((name ?? "").Select(character => invalid.Contains(character) ? '_' : character)).Trim();
        if (cleaned.Length > 80) cleaned = cleaned[..80];
        return cleaned.Length == 0 ? "media" : cleaned;
    }

    // Reads an audio or video attachment (file message, video note, animation or document) from a
    // Telegram message. Forwarded messages carry the same fields, so direct and forwarded files
    // are handled identically.
    private static bool TryReadMedia(JsonElement message, out TelegramMediaInfo info)
    {
        info = null!;
        var forwarded = message.TryGetProperty("forward_origin", out _) || message.TryGetProperty("forward_date", out _);
        JsonElement node;
        MediaKind kind;
        var isDocument = false;

        if (message.TryGetProperty("video", out node)) kind = MediaKind.Video;
        else if (message.TryGetProperty("video_note", out node)) kind = MediaKind.Video;
        else if (message.TryGetProperty("animation", out node)) kind = MediaKind.Video;
        else if (message.TryGetProperty("audio", out node)) kind = MediaKind.Audio;
        else if (message.TryGetProperty("voice", out node)) kind = MediaKind.Audio;
        else if (message.TryGetProperty("document", out node)) { isDocument = true; kind = MediaKind.Audio; }
        else return false;

        string Text(string name) => node.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

        var fileId = Text("file_id");
        if (fileId.Length == 0) return false;
        var uniqueId = Text("file_unique_id");
        if (uniqueId.Length == 0) uniqueId = fileId[^Math.Min(16, fileId.Length)..];

        var fileName = Text("file_name");
        var mime = Text("mime_type");
        var size = node.TryGetProperty("file_size", out var sizeNode) && sizeNode.ValueKind == JsonValueKind.Number ? sizeNode.GetInt64() : 0;
        var durationSeconds = node.TryGetProperty("duration", out var durationNode) && durationNode.ValueKind == JsonValueKind.Number ? durationNode.GetInt64() : 0;

        var knownExtension = MediaFormatCatalog.NormalizeMediaExtension(Path.GetExtension(fileName))
                             ?? MediaFormatCatalog.NormalizeMediaExtension(MediaFormatCatalog.ExtensionFromMime(mime));

        if (isDocument)
        {
            if (mime.StartsWith("video/", StringComparison.OrdinalIgnoreCase)) kind = MediaKind.Video;
            else if (mime.StartsWith("audio/", StringComparison.OrdinalIgnoreCase)) kind = MediaKind.Audio;
            else if (knownExtension is not null) kind = MediaFormatCatalog.DetectKind(knownExtension);
        }

        var supported = knownExtension is not null
                        || (!isDocument && (kind == MediaKind.Video || mime.StartsWith("audio/", StringComparison.OrdinalIgnoreCase)));
        var extension = knownExtension ?? (kind == MediaKind.Video ? ".mp4" : isDocument ? "" : ".mp3");
        if (fileName.Length == 0)
            fileName = message.TryGetProperty("voice", out _) ? "voice" : kind == MediaKind.Video ? "video" : "audio";

        info = new TelegramMediaInfo(fileId, uniqueId, fileName, Text("performer"), Text("title"), size, forwarded, extension, supported, kind, durationSeconds);
        return true;
    }

    public async Task SendDocumentAsync(long chatId, string filePath, string? caption = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(_token)) return;
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(chatId.ToString()), "chat_id");
        if (!string.IsNullOrWhiteSpace(caption)) form.Add(new StringContent(caption), "caption");
        await using var stream = File.OpenRead(filePath);
        form.Add(new StreamContent(stream), "document", Path.GetFileName(filePath));
        using var response = await _http.PostAsync(ApiUrl("sendDocument"), form, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        using var doc = JsonDocument.Parse(body);
        if (!response.IsSuccessStatusCode || !doc.RootElement.GetProperty("ok").GetBoolean())
            throw new InvalidOperationException(ReadTelegramError(doc.RootElement, "Could not send the file."));
    }

    public async Task AnswerCallbackAsync(string callbackId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(_token) || string.IsNullOrWhiteSpace(callbackId)) return;
        var payload = JsonSerializer.Serialize(new { callback_query_id = callbackId });
        using var content = new StringContent(payload, System.Text.Encoding.UTF8, "application/json");
        using var response = await _http.PostAsync(ApiUrl("answerCallbackQuery"), content, cancellationToken);
    }

    private static object Button(string text, string data) => new { text, callback_data = data };

    private async Task CallSimpleAsync(string method, CancellationToken cancellationToken)
    {
        using var response = await _http.GetAsync(ApiUrl(method), cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        using var doc = JsonDocument.Parse(body);
        if (!response.IsSuccessStatusCode || !doc.RootElement.GetProperty("ok").GetBoolean())
            throw new InvalidOperationException(ReadTelegramError(doc.RootElement, "Telegram API request failed."));
    }

    private string ApiUrl(string method) => $"{NormalizedApiBaseUrl()}/bot{_token}/{method}";

    private string ApiFileUrl(string remotePath) => $"{NormalizedApiBaseUrl()}/file/bot{_token}/{remotePath}";

    private string NormalizedApiBaseUrl()
    {
        var value = string.IsNullOrWhiteSpace(ApiBaseUrl) ? TelegramApiSettings.DefaultApiBaseUrl : ApiBaseUrl.Trim();
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            throw new InvalidOperationException("The Telegram API base URL must be an absolute http or https URL.");
        if (!IsAllowedApiHost(uri))
            throw new InvalidOperationException("A custom Telegram API base URL must point to localhost. The local Bot API server must not be exposed publicly.");
        return value.TrimEnd('/');
    }

    private static bool IsAllowedApiHost(Uri uri)
    {
        if (uri.IsLoopback) return true;
        return uri.Scheme == Uri.UriSchemeHttps
               && uri.Host.Equals("api.telegram.org", StringComparison.OrdinalIgnoreCase);
    }

    private static string EscapeRemotePath(string remotePath)
    {
        var segments = remotePath.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        return string.Join('/', segments.Select(Uri.EscapeDataString));
    }

    internal static string FormatSize(long bytes)
    {
        const double kb = 1024d;
        const double mb = kb * 1024d;
        const double gb = mb * 1024d;
        if (bytes >= gb) return (bytes / gb).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + " GB";
        if (bytes >= mb) return (bytes / mb).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + " MB";
        if (bytes >= kb) return (bytes / kb).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + " KB";
        return bytes + " bytes";
    }

    private static string ReadTelegramError(JsonElement root, string fallback)
    {
        return root.TryGetProperty("description", out var description) && !string.IsNullOrWhiteSpace(description.GetString())
            ? description.GetString()!
            : fallback;
    }

    public void Dispose()
    {
        try { StopAsync().GetAwaiter().GetResult(); } catch { }
        _http.Dispose();
        _downloadHttp.Dispose();
        _lifecycle.Dispose();
    }
}

public sealed record TelegramMediaInfo(
    string FileId, string FileUniqueId, string FileName, string Performer, string Title,
    long Size, bool Forwarded, string Extension, bool Supported, MediaKind Kind, long DurationSeconds)
{
    public string DisplayTitle
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(Title) && !string.IsNullOrWhiteSpace(Performer)) return Performer + " - " + Title;
            if (!string.IsNullOrWhiteSpace(Title)) return Title;
            var name = System.IO.Path.GetFileNameWithoutExtension(FileName);
            if (!string.IsNullOrWhiteSpace(name)) return name;
            return Kind == MediaKind.Video ? "Video" : "Audio";
        }
    }

    public bool IsVideo => Kind == MediaKind.Video;
}
