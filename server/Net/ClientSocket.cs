using System.Buffers;
using System.Net;
using System.Net.WebSockets;

namespace Wiremote.Net;

/// <summary>A message socket. The rest of the server does not know which web library is behind it.</summary>
public interface IClientSocket
{
    IPAddress RemoteAddress { get; }
    /// <summary>Null when the other side closed the connection.</summary>
    Task<byte[]?> ReceiveAsync(int maxBytes, CancellationToken ct);
    Task SendAsync(ReadOnlyMemory<byte> utf8, CancellationToken ct);
    Task CloseAsync();
    void Abort();
}

public sealed class MessageTooLargeException : Exception;

internal sealed class KestrelSocket(WebSocket socket, IPAddress remote) : IClientSocket
{
    public IPAddress RemoteAddress => remote;

    public async Task<byte[]?> ReceiveAsync(int maxBytes, CancellationToken ct)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(4096);
        try
        {
            int length = 0;
            while (true)
            {
                if (length == buffer.Length)
                {
                    byte[] bigger = ArrayPool<byte>.Shared.Rent(buffer.Length * 2);
                    buffer.AsSpan(0, length).CopyTo(bigger);
                    ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
                    buffer = bigger;
                }
                var result = await socket.ReceiveAsync(buffer.AsMemory(length), ct);
                if (result.MessageType == WebSocketMessageType.Close) return null;
                length += result.Count;
                if (length > maxBytes) throw new MessageTooLargeException();
                if (!result.EndOfMessage) continue;
                if (result.MessageType != WebSocketMessageType.Text) throw new MessageTooLargeException();
                return buffer[..length];
            }
        }
        finally
        {
            // It may have held a token or clipboard text.
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    public async Task SendAsync(ReadOnlyMemory<byte> utf8, CancellationToken ct) =>
        await socket.SendAsync(utf8, WebSocketMessageType.Text, true, ct);

    public async Task CloseAsync()
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, timeout.Token);
        }
        catch { }
    }

    public void Abort() => socket.Abort();
}
