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
    /// <summary>When the welcome went out. Devices count the age of their messages from its arrival.</summary>
    private readonly DateTime _welcomed = DateTime.UtcNow;
    private static readonly TimeSpan MaxDelay = TimeSpan.FromSeconds(5);

    /// <summary>These only stop something, so they are welcome even when late.</summary>
    private static readonly HashSet<string> NeverTooLate = ["ping", "mouse_up", "run_cancel", "file_cancel", "clipboard_watch"];

    /// <summary>
    /// After a Wi-Fi gap or a suspend, the network still delivers what was sent before it. A shutdown must not happen
    /// then, so messages carry the time that had passed on the device. Wall clocks, because others stop in suspend.
    /// </summary>
    private bool IsTooLate(Message m) =>
        m.Has("t") && !NeverTooLate.Contains(m.Type) && !(m.Type == "power" && m.Has("action") && m.Text("action", 64) == "cancel")
        && DateTime.UtcNow - _welcomed - TimeSpan.FromMilliseconds(m.Long("t", -1_000_000_000_000, 1_000_000_000_000)) > MaxDelay;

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
    /// <param name="router">Handles the messages.</param>
    /// <param name="maxMessageBytes">Larger messages end the connection.</param>
    /// <param name="ended">Called at once, before handlers that still run are waited for.</param>
    /// <param name="stopping">The server is stopping.</param>
    public async Task RunAsync(Router router, int maxMessageBytes, Action ended, CancellationToken stopping)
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
            ended();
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
                bool late;
                try
                {
                    message = Message.Parse(data);
                    late = IsTooLate(message);
                }
                catch (RequestException ex)
                {
                    SendError(null, ex.Code, ex.Message);
                    continue;
                }
                if (late) SendError(message.Id, "late", "the connection was interrupted, so this was not done");
                else if (message.Type == "ping") Send(new { type = "pong" });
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
                // ReadAllAsync empties the queue before it looks at the token.
                if (_closing || ct.IsCancellationRequested) return;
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
