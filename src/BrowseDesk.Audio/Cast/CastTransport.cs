using System.Buffers.Binary;
using System.Net.Security;
using System.Net.Sockets;

namespace BrowseDesk.Audio.Cast;

public interface ICastTransport : IAsyncDisposable
{
    Task SendAsync(CastMessage message, CancellationToken cancellationToken);

    /// <summary>The next message, or null when none arrived before the token was cancelled.</summary>
    Task<CastMessage?> ReceiveAsync(CancellationToken cancellationToken);
}

public interface ICastConnector
{
    Task<ICastTransport> ConnectAsync(string host, int port, CancellationToken cancellationToken);
}

/// <summary>
/// TLS connection to a Cast device on port 8009. Cast devices use self-signed certificates, so the certificate is
/// not verified; the engine only talks to devices on the local network.
/// </summary>
public sealed class TlsCastTransport : ICastTransport
{
    private readonly TcpClient client;
    private readonly SslStream stream;
    private readonly SemaphoreSlim writeLock = new(1, 1);

    private TlsCastTransport(TcpClient client, SslStream stream)
    {
        this.client = client;
        this.stream = stream;
    }

    public static async Task<ICastTransport> ConnectAsync(string host, int port, CancellationToken cancellationToken)
    {
        var client = new TcpClient();
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            await client.ConnectAsync(host, port, timeout.Token);

            var stream = new SslStream(client.GetStream(), false, (_, _, _, _) => true);
            await stream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = host }, timeout.Token);

            return new TlsCastTransport(client, stream);
        }
        catch (Exception exception) when (exception is SocketException or OperationCanceledException or IOException or System.Security.Authentication.AuthenticationException)
        {
            client.Dispose();
            throw new CastException($"Cannot reach {host}:{port}.");
        }
    }

    public async Task SendAsync(CastMessage message, CancellationToken cancellationToken)
    {
        await writeLock.WaitAsync(cancellationToken);
        try
        {
            await stream.WriteAsync(CastMessageCodec.Encode(message), cancellationToken);
            await stream.FlushAsync(cancellationToken);
        }
        catch (IOException)
        {
            throw new CastException("The connection to the speaker was lost.");
        }
        finally
        {
            writeLock.Release();
        }
    }

    public async Task<CastMessage?> ReceiveAsync(CancellationToken cancellationToken)
    {
        try
        {
            var header = new byte[4];
            await stream.ReadExactlyAsync(header, cancellationToken);
            var length = BinaryPrimitives.ReadUInt32BigEndian(header);
            if (length > 1024 * 1024)
            {
                throw new CastException("The speaker sent an oversized message.");
            }

            var body = new byte[length];
            await stream.ReadExactlyAsync(body, cancellationToken);

            return CastMessageCodec.Decode(body);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception exception) when (exception is IOException or EndOfStreamException)
        {
            throw new CastException("The connection to the speaker was lost.");
        }
    }

    public async ValueTask DisposeAsync()
    {
        await stream.DisposeAsync();
        client.Dispose();
        writeLock.Dispose();
    }
}

public sealed class TlsCastConnector : ICastConnector
{
    public Task<ICastTransport> ConnectAsync(string host, int port, CancellationToken cancellationToken) =>
        TlsCastTransport.ConnectAsync(host, port, cancellationToken);
}
