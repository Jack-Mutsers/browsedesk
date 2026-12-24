using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace BrowseDesk.Core.MiniStream;

/// <summary>
/// Carries a tab's sound to the audio engine: 16-bit PCM as binary WebSocket messages, and what plays as text
/// messages ({"title","artist"}). The audio engine ends the stream when this connection closes.
/// </summary>
public sealed class IngestConnection : IAsyncDisposable
{
    private readonly ClientWebSocket socket = new();
    private readonly SemaphoreSlim sending = new(1, 1);
    private string lastPlaying = string.Empty;

    public bool IsOpen => socket.State == WebSocketState.Open;

    public static async Task<IngestConnection> ConnectAsync(string ingestUrl, CancellationToken cancellationToken = default)
    {
        var connection = new IngestConnection();
        await connection.socket.ConnectAsync(new Uri(ingestUrl), cancellationToken);

        return connection;
    }

    public Task SendPcmAsync(ReadOnlyMemory<byte> pcm, CancellationToken cancellationToken = default) =>
        SendAsync(pcm, WebSocketMessageType.Binary, cancellationToken);

    /// <summary>Tells the audio engine what plays; does nothing when it hasn't changed.</summary>
    public Task SendNowPlayingAsync(string title, string? artist, CancellationToken cancellationToken = default)
    {
        var message = JsonSerializer.Serialize(new { title, artist });
        if (message == lastPlaying)
        {
            return Task.CompletedTask;
        }

        lastPlaying = message;

        return SendAsync(Encoding.UTF8.GetBytes(message), WebSocketMessageType.Text, cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (socket.State == WebSocketState.Open)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Stopped", timeout.Token);
            }
        }
        catch (Exception exception) when (exception is WebSocketException or OperationCanceledException)
        {
        }

        socket.Dispose();
        sending.Dispose();
    }

    private async Task SendAsync(ReadOnlyMemory<byte> data, WebSocketMessageType type, CancellationToken cancellationToken)
    {
        await sending.WaitAsync(cancellationToken);
        try
        {
            if (socket.State == WebSocketState.Open)
            {
                await socket.SendAsync(data, type, true, cancellationToken);
            }
        }
        finally
        {
            sending.Release();
        }
    }
}
