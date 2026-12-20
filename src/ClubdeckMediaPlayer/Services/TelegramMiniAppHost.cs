using System.IO;
using System.Text.Json;
using ClubdeckMediaPlayer.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ClubdeckMediaPlayer.Services;

public sealed class TelegramMiniAppHost : IAsyncDisposable
{
    private WebApplication? _application;
    private Func<string, TelegramWebAppIdentity?>? _identityResolver;
    private Func<TelegramWebAppIdentity, Task<MiniAppStateDto>>? _readState;
    private Func<TelegramWebAppIdentity, MiniAppActionRequest, Task<MiniAppStateDto>>? _executeAction;

    public bool IsRunning => _application is not null;

    public async Task StartAsync(
        int port,
        Func<string, TelegramWebAppIdentity?> identityResolver,
        Func<TelegramWebAppIdentity, Task<MiniAppStateDto>> readState,
        Func<TelegramWebAppIdentity, MiniAppActionRequest, Task<MiniAppStateDto>> executeAction)
    {
        if (port is < 1024 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(port), "Choose a port between 1024 and 65535.");

        await StopAsync();

        var webRoot = Path.Combine(AppContext.BaseDirectory, "MiniApp");
        if (!File.Exists(Path.Combine(webRoot, "index.html")))
            throw new DirectoryNotFoundException("Mini App files were not found beside the application.");

        _identityResolver = identityResolver;
        _readState = readState;
        _executeAction = executeAction;

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(TelegramMiniAppHost).Assembly.FullName,
            ContentRootPath = AppContext.BaseDirectory,
            WebRootPath = webRoot
        });

        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls($"http://127.0.0.1:{port}");

        var app = builder.Build();
        app.UseDefaultFiles();
        app.UseStaticFiles();

        app.MapGet("/healthz", () => Results.Ok(new { status = "ok" }));

        app.MapGet("/api/v1/state", async (HttpContext context) =>
        {
            var user = ResolveUser(context);
            if (user is null) return (IResult)Results.Unauthorized();

            try
            {
                var state = await _readState!(user);
                return (IResult)Results.Ok(state);
            }
            catch (UnauthorizedAccessException ex)
            {
                return (IResult)Results.Problem(title: "Access denied", detail: ex.Message, statusCode: StatusCodes.Status403Forbidden);
            }
            catch (Exception)
            {
                return (IResult)Results.Problem(title: "Could not read player state", statusCode: StatusCodes.Status500InternalServerError);
            }
        });

        app.MapPost("/api/v1/action", async (HttpContext context) =>
        {
            var user = ResolveUser(context);
            if (user is null) return (IResult)Results.Unauthorized();

            MiniAppActionRequest? command;
            try
            {
                command = await context.Request.ReadFromJsonAsync<MiniAppActionRequest>();
            }
            catch
            {
                return (IResult)Results.BadRequest(new { error = "Invalid request body." });
            }

            if (command is null || string.IsNullOrWhiteSpace(command.Action))
                return (IResult)Results.BadRequest(new { error = "An action is required." });

            try
            {
                var state = await _executeAction!(user, command);
                return (IResult)Results.Ok(state);
            }
            catch (UnauthorizedAccessException ex)
            {
                return (IResult)Results.Problem(title: "Access denied", detail: ex.Message, statusCode: StatusCodes.Status403Forbidden);
            }
            catch (ArgumentException ex)
            {
                return (IResult)Results.BadRequest(new { error = ex.Message });
            }
            catch (InvalidOperationException ex)
            {
                return (IResult)Results.BadRequest(new { error = ex.Message });
            }
            catch (Exception)
            {
                return (IResult)Results.Problem(title: "The action could not be completed.", statusCode: StatusCodes.Status500InternalServerError);
            }
        });

        app.MapFallbackToFile("index.html");

        try
        {
            await app.StartAsync();
            _application = app;
        }
        catch
        {
            await app.DisposeAsync();
            _identityResolver = null;
            _readState = null;
            _executeAction = null;
            throw;
        }
    }

    private TelegramWebAppIdentity? ResolveUser(HttpContext context)
    {
        var initData = context.Request.Headers["X-Telegram-Init-Data"].ToString();
        if (string.IsNullOrWhiteSpace(initData))
            return null;
        return _identityResolver?.Invoke(initData);
    }

    public async Task StopAsync()
    {
        var app = _application;
        _application = null;
        if (app is not null)
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                await app.StopAsync(timeout.Token);
            }
            catch { }
            await app.DisposeAsync();
        }

        _identityResolver = null;
        _readState = null;
        _executeAction = null;
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
    }
}
