using System.Net;
using System.Threading.Channels;
using Wiremote.Protocol;
using Wiremote.Security;

namespace Wiremote.Net;

/// <summary>A logged-in device. Created only after its token was accepted.</summary>
public sealed class Connection
{
    private const int MaxQueuedMessages = 1024;
    private const long MaxQueuedBytes = 16 * 1024 * 1024;

    private static readonly TimeSpan CloseLimit = TimeSpan.FromSeconds(2);

    private readonly IClientSocket _socket;
    private readonly Channel<byte[]> _outgoing = Channel.CreateBounded<byte[]>(MaxQueuedMessages);
    private readonly CancellationTokenSource _closed = new();
    private long _queuedBytes;
    private volatile bool _closing;

    public Guid Id { get; } = Guid.NewGuid();
    public string DeviceId { get; }
    public string DeviceName { get; }
    public IPAddress RemoteAddress => _socket.RemoteAddress;
    public CancellationToken Closed { get; }

    /// <summary>The device asked for clipboard changes as they happen.</summary>
    public volatile bool WatchesClipboard;

    public Connection(IClientSocket socket, Device device)
    {
        _socket = socket;
        DeviceId = device.Id;
        DeviceName = device.Name;
        Closed = _closed.Token;
    }

    public void Send(object message) => SendRaw(Wire.Encode(message));

    public void SendRaw(byte[] utf8)
    {
        if (_closing) return;
        // A device that stops reading must not fill up the PC's memory.
        if (Interlocked.Add(ref _queuedBytes, utf8.Length) > MaxQueuedBytes || !_outgoing.Writer.TryWrite(utf8))
        {
            // CloseWith may have closed the queue just now; its last message must still go out.
            if (_closing) return;
            Log.Warn("NET", $"{DeviceName} is too slow; closing the connection");
            Abort();
        }
    }

    public void SendError(long? id, string code, string message) => Send(new { type = "error", id, code, message });

    public void Abort()
    {
        _closing = true;
        try { _closed.Cancel(); } catch (ObjectDisposedException) { }
        _socket.Abort();
    }

    /// <summary>Tells the device why and closes. Nothing more is sent afterwards.</summary>
    public void CloseWith(object lastMessage)
    {
        _closing = true;
        _outgoing.Writer.TryWrite(Wire.Encode(lastMessage));
        _outgoing.Writer.TryComplete();
        // A device that does not read would never let the last message out, and so never be cut off.
        _ = Task.Delay(CloseLimit).ContinueWith(_ => Abort(), TaskScheduler.Default);
    }

    /// <summary>Runs until the connection ends.</summary>
    public async Task RunAsync(Router router, int maxMessageBytes, CancellationToken stopping)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(stopping, _closed.Token);
        var ct = linked.Token;
        var lanes = Enum.GetValues<Lane>().ToDictionary(l => l, _ => Channel.CreateBounded<(Message, Func<Connection, Message, Task>)>(512));
        var send = SendLoopAsync(ct);
        var workers = lanes.Values.Select(l => WorkAsync(l.Reader, ct)).ToArray();
        bool graceful = false;
        try
        {
            var receive = ReceiveLoopAsync(router, lanes, maxMessageBytes, ct);
            await Task.WhenAny(receive, send);
            if (send.IsCompleted && !ct.IsCancellationRequested)
            {
                // Closing at once would reset the connection, and a reset can destroy the last message on its way.
                await _socket.CloseAsync();
                await Task.WhenAny(receive, Task.Delay(2000, ct));
                graceful = receive.IsCompleted;
            }
        }
        finally
        {
            if (graceful) _closed.Cancel();
            else Abort();
            foreach (var lane in lanes.Values) lane.Writer.TryComplete();
            await Task.WhenAll([send, .. workers]);
        }
    }

    private async Task ReceiveLoopAsync(Router router,
        Dictionary<Lane, Channel<(Message, Func<Connection, Message, Task>)>> lanes, int maxBytes, CancellationToken ct)
    {
        try
        {
            while (await _socket.ReceiveAsync(maxBytes, ct) is { } data)
            {
                // Revoked or replaced: from now on nothing is carried out any more.
                if (_closing) continue;
                Message message;
                try { message = Message.Parse(data); }
                catch (RequestException ex)
                {
                    SendError(null, ex.Code, ex.Message);
                    continue;
                }
                if (message.Type == "ping") Send(new { type = "pong" });
                else if (!router.TryGet(message.Type, out var route)) SendError(message.Id, "bad_request", "unknown message type");
                else if (route.Lane == Lane.Input) await lanes[Lane.Input].Writer.WriteAsync((message, route.Handler), ct);
                else if (!lanes[Lane.General].Writer.TryWrite((message, route.Handler))) SendError(message.Id, "busy", "too many requests");
            }
        }
        catch (MessageTooLargeException)
        {
            Log.Warn("NET", $"{DeviceName} sent a message that is too large");
        }
        catch (Exception ex) when (IsDisconnect(ex)) { }
    }

    private async Task WorkAsync(ChannelReader<(Message Message, Func<Connection, Message, Task> Handler)> lane, CancellationToken ct)
    {
        try
        {
            await foreach (var (message, handler) in lane.ReadAllAsync(ct))
            {
                if (_closing) continue;
                try
                {
                    // Off the reader's thread: some handlers wait for system tools.
                    await Task.Run(() => handler(this, message), CancellationToken.None);
                }
                catch (RequestException ex) { SendError(message.Id, ex.Code, ex.Message); }
                catch (Exception ex)
                {
                    Log.Error("SERVER", $"{message.Type} failed: {ex.GetType().Name}: {ex.Message}");
                    SendError(message.Id, "failed", "the PC could not do this");
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task SendLoopAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var data in _outgoing.Reader.ReadAllAsync(ct))
            {
                Interlocked.Add(ref _queuedBytes, -data.Length);
                await _socket.SendAsync(data, ct);
            }
        }
        catch (Exception ex) when (IsDisconnect(ex)) { }
    }

    internal static bool IsDisconnect(Exception ex) =>
        ex is OperationCanceledException or System.Net.WebSockets.WebSocketException or IOException or ObjectDisposedException
            or ChannelClosedException or InvalidOperationException;
}
