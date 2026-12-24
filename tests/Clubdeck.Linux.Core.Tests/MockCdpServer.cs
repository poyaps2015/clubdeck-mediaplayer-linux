using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Clubdeck.Linux.Core.Tests;

/// <summary>
/// In-process loopback HTTP + WebSocket mock CDP server for deterministic integration testing
/// of HttpWebSocketCdpTransport and ClubdeckCdpAdapter without touching any real browser.
/// </summary>
internal sealed class MockCdpServer : IAsyncDisposable
{
    private readonly WebApplication _app;
    public int Port { get; private set; }
    public int WebSocketConnectionsAccepted => _wsConnections;
    private int _wsConnections;

    public Func<int, object> TargetsProvider { get; set; }
    public Func<int, JsonElement, WebSocket, CancellationToken, Task>? CustomWsHandler { get; set; }
    public Func<string, object?> EvaluationResponder { get; set; } = _ => "{}";
    public bool SendNoiseEventBeforeReply { get; set; }

    private MockCdpServer(WebApplication app)
    {
        _app = app;
        TargetsProvider = port => new object[]
        {
            new
            {
                id = "devtools-1",
                type = "page",
                title = "DevTools",
                url = "devtools://devtools/bundled/inspector.html",
                webSocketDebuggerUrl = $"ws://127.0.0.1:{port}/devtools/page/devtools-1"
            },
            new
            {
                id = "sw-1",
                type = "service_worker",
                title = "sw",
                url = "https://example.com/sw.js",
                webSocketDebuggerUrl = $"ws://127.0.0.1:{port}/devtools/page/sw-1"
            },
            new
            {
                id = "clubdeck-main",
                type = "page",
                title = "Clubdeck",
                url = "file:///opt/clubdeck-build/release/linux-unpacked/resources/app.asar/index.html?token=SHOULD_REDACT#hashSecret",
                webSocketDebuggerUrl = $"ws://127.0.0.1:{port}/devtools/page/clubdeck-main"
            }
        };
    }

    public static async Task<MockCdpServer> StartAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(o => o.Listen(IPAddress.Loopback, 0));

        var app = builder.Build();
        var server = new MockCdpServer(app);

        app.UseWebSockets();

        app.MapGet("/json/version", () => Results.Json(new Dictionary<string, string>
        {
            ["Browser"] = "Chrome/89.0.4389.69",
            ["Protocol-Version"] = "1.3"
        }));

        app.MapGet("/json", (HttpContext ctx) =>
        {
            // Ensure exact "Protocol-Version" style isn't needed here; standard camelCase matches CDP /json
            return Results.Json(server.TargetsProvider(server.Port));
        });

        app.Map("/devtools/page/{targetId}", async (HttpContext ctx) =>
        {
            if (!ctx.WebSockets.IsWebSocketRequest)
            {
                ctx.Response.StatusCode = 400;
                return;
            }

            var connIndex = Interlocked.Increment(ref server._wsConnections);
            using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
            var buf = new byte[16 * 1024];

            while (ws.State == WebSocketState.Open && !ctx.RequestAborted.IsCancellationRequested)
            {
                WebSocketReceiveResult recv;
                using var ms = new MemoryStream();
                try
                {
                    do
                    {
                        recv = await ws.ReceiveAsync(new ArraySegment<byte>(buf), ctx.RequestAborted);
                        if (recv.MessageType == WebSocketMessageType.Close)
                        {
                            await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None);
                            return;
                        }
                        ms.Write(buf, 0, recv.Count);
                    }
                    while (!recv.EndOfMessage);
                }
                catch
                {
                    return;
                }

                using var doc = JsonDocument.Parse(ms.ToArray());
                var root = doc.RootElement.Clone();

                if (server.CustomWsHandler is not null)
                {
                    await server.CustomWsHandler(connIndex, root, ws, ctx.RequestAborted);
                    continue;
                }

                var id = root.GetProperty("id").GetInt32();
                var expr = root.GetProperty("params").GetProperty("expression").GetString() ?? "";

                if (server.SendNoiseEventBeforeReply)
                {
                    var noise = Encoding.UTF8.GetBytes("""{"method":"Runtime.consoleAPICalled","params":{"type":"log"}}""");
                    await ws.SendAsync(new ArraySegment<byte>(noise), WebSocketMessageType.Text, true, ctx.RequestAborted);
                }

                var val = server.EvaluationResponder(expr);
                var valJson = val is string s ? s : JsonSerializer.Serialize(val);

                var replyBytes = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    id,
                    result = new
                    {
                        result = new
                        {
                            type = "string",
                            value = valJson
                        }
                    }
                });

                // Send across two frames to exercise multi-frame WebSocket reassembly
                var split = Math.Max(1, replyBytes.Length / 2);
                await ws.SendAsync(new ArraySegment<byte>(replyBytes, 0, split), WebSocketMessageType.Text, false, ctx.RequestAborted);
                await ws.SendAsync(new ArraySegment<byte>(replyBytes, split, replyBytes.Length - split), WebSocketMessageType.Text, true, ctx.RequestAborted);
            }
        });

        await app.StartAsync();
        var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses;
        server.Port = new Uri(addresses.First()).Port;
        return server;
    }

    public async ValueTask DisposeAsync()
    {
        try { await _app.StopAsync(); } catch { }
        await _app.DisposeAsync();
    }
}
