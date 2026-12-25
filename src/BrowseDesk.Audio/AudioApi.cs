using System.Net;

namespace BrowseDesk.Audio;

/// <summary>
/// The audio engine's HTTP API. The control API listens on 127.0.0.1 only and requires a header with this run's key (a web
/// page doesn't know it, and can't send it cross-origin without a CORS preflight, which is never allowed). The stream port serves only the
/// streams, at URLs with a random token, so speakers on the LAN can play them.
/// </summary>
public static class AudioApi
{
    public const string Header = "X-BrowseDesk";

    public static WebApplication Build(AudioEngineOptions options, IAudioSystem audio, ISpeakers speakers, Action<WebApplicationBuilder>? configure = null)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.Listen(IPAddress.Loopback, options.ControlPort);
            kestrel.Listen(IPAddress.Parse(options.StreamHost), options.StreamPort);
        });
        builder.Services.AddSingleton(audio);
        builder.Services.AddSingleton(speakers);
        builder.Services.AddSingleton<StreamHub>();
        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton<SpeakerPlayback>();
        builder.Services.AddSingleton<DirectStreamStore>();
        builder.Services.ConfigureHttpJsonOptions(json => json.SerializerOptions.PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase);
        configure?.Invoke(builder);

        var app = builder.Build();
        app.Lifetime.ApplicationStopping.Register(() => app.Services.GetRequiredService<StreamHub>().StopAll());

        app.UseWebSockets();
        app.Use(async (context, next) =>
        {
            var isStream = context.Request.Path.StartsWithSegments("/listen");
            var onStreamPort = context.Connection.LocalPort == options.StreamPort;
            var isLocal = context.Connection.RemoteIpAddress is null || IPAddress.IsLoopback(context.Connection.RemoteIpAddress);
            var isControlCaller = context.Request.Headers[Header] == options.Key && isLocal;

            // The tab ingest is a WebSocket from the browser, which can't set headers; its URL token proves access.
            var isIngest = context.WebSockets.IsWebSocketRequest && context.Request.Path.StartsWithSegments("/ingest") && isLocal;

            var allowed = isStream || (!onStreamPort && (isControlCaller || isIngest));
            if (!allowed)
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                await context.Response.WriteAsJsonAsync(new { message = "Only BrowseDesk may call its audio engine." });

                return;
            }

            try
            {
                await next();
            }
            catch (SpeakerException exception)
            {
                context.Response.StatusCode = StatusCodes.Status502BadGateway;
                await context.Response.WriteAsJsonAsync(new { message = exception.Message });
            }
            catch (Exception exception) when (exception is InvalidOperationException or System.Runtime.InteropServices.COMException or ArgumentException)
            {
                context.Response.StatusCode = StatusCodes.Status422UnprocessableEntity;
                await context.Response.WriteAsJsonAsync(new { message = exception.Message });
            }
            finally
            {
                if (isControlCaller && !HttpMethods.IsGet(context.Request.Method))
                {
                    app.Services.GetRequiredService<DirectStreamStore>().Save();
                }
            }
        });

        app.MapGet("/status", (StreamHub hub) => new
        {
            version = typeof(AudioApi).Assembly.GetName().Version?.ToString(3),
            streamBase = options.StreamBaseUrl(),
            streams = hub.Streams.Select(stream => Describe(stream, options)),
        });

        app.MapGet("/apps", (IAudioSystem system) => system.Apps());

        app.MapGet("/outputs", (IAudioSystem system) => system.Outputs());

        app.MapPost("/apps/{processId:int}/route", (int processId, RouteRequest request, IAudioSystem system) =>
        {
            system.RouteApp(processId, request.OutputId);

            return Results.Ok(system.Apps());
        });

        app.MapPost("/outputs/connect", (ConnectRequest request, IAudioSystem system) =>
        {
            system.ConnectBluetooth(request.OutputId);

            return Results.Ok(system.Outputs());
        });

        app.MapPost("/streams", (StartRequest request, StreamHub hub, IAudioSystem system) =>
        {
            var target = system.Apps().FirstOrDefault(candidate => candidate.ProcessId == request.ProcessId);
            if (target is null)
            {
                return Results.UnprocessableEntity(new { message = "That app is not playing sound on this PC (any more)." });
            }

            return Results.Ok(Describe(hub.Start(target.ProcessId, target.Name), options));
        });

        app.MapPost("/ingest", (IngestRequest request, StreamHub hub) =>
        {
            if (request.SampleRate is < 8000 or > 96000 || request.Channels is < 1 or > 2)
            {
                return Results.UnprocessableEntity(new { message = "Unsupported audio format." });
            }

            var name = string.IsNullOrWhiteSpace(request.Name) ? "Browser tab" : request.Name.Trim();
            var (stream, _) = hub.StartIngest(name, new NAudio.Wave.WaveFormat(request.SampleRate, 16, request.Channels));
            stream.Title = name;
            stream.Artist = string.IsNullOrWhiteSpace(request.Artist) ? null : request.Artist.Trim();

            return Results.Ok(Describe(stream, options));
        });

        // A tab stream also plays on a Windows output (a Bluetooth speaker or headphones): the tab's PCM goes there as it
        // comes in. A Bluetooth speaker that is paired but not connected is connected first.
        app.MapPost("/streams/{id}/local", (string id, LocalRequest request, StreamHub hub, IAudioSystem system) =>
        {
            var stream = hub.Find(id);
            if (stream?.Ingest is null)
            {
                return Results.NotFound(new { message = "Only a running tab stream can play on an output of this PC." });
            }

            var output = system.Outputs().FirstOrDefault(candidate => candidate.Id == request.OutputId);
            if (output is null)
            {
                return Results.UnprocessableEntity(new { message = "That output is not on this PC (any more)." });
            }

            if (output.IsBluetooth && !output.Connected)
            {
                system.ConnectBluetooth(output.Id);
            }

            if (!stream.LocalOutputs.ContainsKey(output.Id))
            {
                var player = system.Play(output.Id, stream.Ingest.Format);
                if (!stream.LocalOutputs.TryAdd(output.Id, player))
                {
                    player.Dispose();
                }
            }

            return Results.Ok(Describe(stream, options));
        });

        app.MapDelete("/streams/{id}/local/{outputId}", (string id, string outputId, StreamHub hub) =>
        {
            var stream = hub.Find(id);
            if (stream is null)
            {
                return Results.NotFound();
            }

            stream.StopLocal(outputId);

            return Results.Ok(Describe(stream, options));
        });

        // A direct stream: a page plays a station from a server that doesn't allow capturing it, so the speakers play
        // the station's URL themselves. Cast and stop it like any other stream.
        app.MapPost("/streams/url", (DirectRequest request, StreamHub hub) =>
        {
            if (!DirectStream.IsPlayable(request.Url))
            {
                return Results.UnprocessableEntity(new { message = "Only http and https streams can play on a speaker." });
            }

            var name = string.IsNullOrWhiteSpace(request.Name) ? "Browser tab" : request.Name.Trim();
            var stream = hub.StartDirect(name, request.Url!);
            stream.Title = name;
            stream.Artist = string.IsNullOrWhiteSpace(request.Artist) ? null : request.Artist.Trim();

            return Results.Ok(Describe(stream, options));
        });

        // The browser tab sends 16-bit PCM over this WebSocket as binary messages, and what plays now as text messages
        // ({"title","artist"}). Closing the socket (the tab is closed or the user stops) ends the stream; stopping the
        // stream closes the socket.
        app.MapGet("/ingest/{token}", async (string token, HttpContext context, StreamHub hub) =>
        {
            var stream = hub.FindByIngestToken(token);
            if (stream?.Ingest is null || !context.WebSockets.IsWebSocketRequest)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;

                return;
            }

            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            using var stopped = CancellationTokenSource.CreateLinkedTokenSource(stream.Stopped, context.RequestAborted);
            var buffer = new byte[64 * 1024];

            try
            {
                while (socket.State == System.Net.WebSockets.WebSocketState.Open)
                {
                    var received = await socket.ReceiveAsync(buffer, stopped.Token);
                    if (received.MessageType == System.Net.WebSockets.WebSocketMessageType.Close)
                    {
                        break;
                    }

                    if (received.MessageType == System.Net.WebSockets.WebSocketMessageType.Binary)
                    {
                        stream.WritePcm(buffer.AsSpan(0, received.Count));
                    }
                    else if (received.MessageType == System.Net.WebSockets.WebSocketMessageType.Text && received.EndOfMessage)
                    {
                        UpdateNowPlaying(stream, buffer.AsSpan(0, received.Count));
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (System.Net.WebSockets.WebSocketException)
            {
            }
            finally
            {
                hub.Stop(stream.Id);
                if (socket.State is System.Net.WebSockets.WebSocketState.Open or System.Net.WebSockets.WebSocketState.CloseReceived)
                {
                    await socket.CloseOutputAsync(System.Net.WebSockets.WebSocketCloseStatus.NormalClosure, "Stream stopped", CancellationToken.None);
                }
            }
        });

        app.MapDelete("/streams/{id}", async (string id, StreamHub hub, SpeakerPlayback playback, CancellationToken cancellationToken) =>
        {
            var stream = hub.Find(id);
            if (stream is null || !hub.Stop(id))
            {
                return Results.NotFound();
            }

            await playback.StopAllAsync(stream, cancellationToken);

            return Results.NoContent();
        });

        app.MapSpeakers(options);

        app.MapMethods("/listen/{token}.mp3", [HttpMethods.Get, HttpMethods.Head], async (string token, HttpContext context, StreamHub hub) =>
        {
            var stream = hub.FindByToken(token);
            if (stream is null)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;

                return;
            }

            context.Response.ContentType = "audio/mpeg";
            context.Response.Headers.CacheControl = "no-cache, no-store";
            if (HttpMethods.IsHead(context.Request.Method))
            {
                return;
            }

            var (reader, leave) = stream.Listen();

            try
            {
                await context.Response.StartAsync(context.RequestAborted);
                await context.Response.Body.FlushAsync(context.RequestAborted);
                await foreach (var chunk in reader.ReadAllAsync(context.RequestAborted))
                {
                    await context.Response.Body.WriteAsync(chunk, context.RequestAborted);
                    await context.Response.Body.FlushAsync(context.RequestAborted);
                }
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                leave();
            }
        });

        app.MapMethods("/listen/{token}.wav", [HttpMethods.Get, HttpMethods.Head], async (string token, HttpContext context, StreamHub hub, SpeakerPlayback playback) =>
        {
            var stream = hub.FindByToken(token);
            if (stream is not { HasWav: true, Ingest: { } sound })
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;

                return;
            }

            context.Response.ContentType = WavStream.ContentType;
            context.Response.Headers.CacheControl = "no-cache, no-store";
            if (HttpMethods.IsHead(context.Request.Method))
            {
                return;
            }

            var (reader, leave) = stream.ListenToPcm();

            try
            {
                if (await WavStream.SendAsync(context, reader, sound.Format, options.WavLength))
                {
                    _ = playback.PlayAgainAsync(stream);
                }
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                leave();
            }
        });

        return app;
    }

    /// <summary>Reads a {"title","artist"} message from the tab; anything else is ignored.</summary>
    private static void UpdateNowPlaying(AudioStream stream, ReadOnlySpan<byte> json)
    {
        try
        {
            if (System.Text.Json.Nodes.JsonNode.Parse(json) is System.Text.Json.Nodes.JsonObject data)
            {
                stream.Title = Clean(data["title"]) ?? stream.Title;
                stream.Artist = Clean(data["artist"]);
            }
        }
        catch (System.Text.Json.JsonException)
        {
        }

        static string? Clean(System.Text.Json.Nodes.JsonNode? value) =>
            value?.GetValueKind() == System.Text.Json.JsonValueKind.String && value.GetValue<string>().Trim() is { Length: > 0 and <= 300 } text ? text : null;
    }

    internal static object Describe(AudioStream stream, AudioEngineOptions options) => new
    {
        id = stream.Id,
        processId = stream.ProcessId,
        name = stream.Name,
        title = stream.Title ?? stream.Name,
        artist = stream.Artist,
        url = stream.UrlFor(options),
        direct = stream.ExternalUrl is not null,
        ingestUrl = stream.IngestToken is null ? null : $"ws://127.0.0.1:{options.ControlPort}/ingest/{stream.IngestToken}",
        listeners = stream.Listeners,
        speakers = stream.Speakers.Keys.Order(),
        localOutputs = stream.LocalOutputs.Keys.Order(),
        startedAt = stream.StartedAt,
    };

    public sealed record RouteRequest(string? OutputId);

    public sealed record ConnectRequest(string OutputId);

    public sealed record StartRequest(int ProcessId);

    public sealed record DirectRequest(string? Url, string? Name, string? Artist = null);

    public sealed record LocalRequest(string OutputId);

    public sealed record IngestRequest(string? Name, int SampleRate, int Channels, string? Artist = null);
}
