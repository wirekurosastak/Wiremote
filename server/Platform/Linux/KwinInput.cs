using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text;

namespace Wiremote.Platform;

/// <summary>
/// KDE's own input protocol (org_kde_kwin_fake_input). Unlike XTest it needs neither Xwayland nor a permission for
/// native Wayland windows. This is a tiny Wayland client: only the few messages needed here.
/// </summary>
internal sealed class KwinInput : IDisposable
{
    private const uint Display = 1, Registry = 2, Callback = 3, FakeInput = 4, SyncDone = 5;
    private readonly Socket _socket;
    private readonly Lock _gate = new();
    private volatile bool _dead;

    private KwinInput(Socket socket) => _socket = socket;

    public bool IsAlive => !_dead;

    /// <summary>Null when this is not KDE, or KDE is too old.</summary>
    public static KwinInput? TryConnect(string socketPath)
    {
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified) { ReceiveTimeout = 2000, SendTimeout = 2000 };
        try
        {
            socket.Connect(new UnixDomainSocketEndPoint(socketPath));
            var k = new KwinInput(socket);
            k.Send(Display, 1, Registry);
            k.Send(Display, 0, Callback);
            uint name = 0;
            k.ReadUntilCallback(Callback, (obj, opcode, body) =>
            {
                if (obj != Registry || opcode != 0) return;
                int length = (int)BinaryPrimitives.ReadUInt32LittleEndian(body[4..]);
                string iface = Encoding.ASCII.GetString(body.Slice(8, length - 1));
                uint version = BinaryPrimitives.ReadUInt32LittleEndian(body[(8 + (length + 3 & ~3))..]);
                if (iface == "org_kde_kwin_fake_input" && version >= 4) name = BinaryPrimitives.ReadUInt32LittleEndian(body);
            });
            if (name == 0)
            {
                socket.Dispose();
                return null;
            }
            k.Send(Registry, 0, name, "org_kde_kwin_fake_input", 4u, FakeInput);
            k.Send(FakeInput, 0, "Wiremote", "Control this PC from a phone");
            // A refused bind arrives as an error before this answer.
            k.Send(Display, 0, SyncDone);
            k.ReadUntilCallback(SyncDone, (_, _, _) => { });
            socket.ReceiveTimeout = 0;
            new Thread(k.Drain) { IsBackground = true, Name = "wayland" }.Start();
            return k;
        }
        catch (Exception ex) when (ex is SocketException or IOException)
        {
            socket.Dispose();
            return null;
        }
    }

    private delegate void EventHandler(uint obj, ushort opcode, ReadOnlySpan<byte> body);

    private void ReadUntilCallback(uint callback, EventHandler onEvent)
    {
        var header = new byte[8];
        while (true)
        {
            ReadExactly(header);
            uint obj = BinaryPrimitives.ReadUInt32LittleEndian(header);
            ushort opcode = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(4));
            int size = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(6));
            if (size < 8) throw new IOException("bad Wayland message");
            var body = new byte[size - 8];
            ReadExactly(body);
            if (obj == Display && opcode == 0) throw new IOException("the compositor refused");
            if (obj == callback) return;
            onEvent(obj, opcode, body);
        }
    }

    private void ReadExactly(Span<byte> buffer)
    {
        while (buffer.Length > 0)
        {
            int n = _socket.Receive(buffer);
            if (n == 0) throw new IOException("the compositor closed the connection");
            buffer = buffer[n..];
        }
    }

    private void Drain()
    {
        var buffer = new byte[4096];
        try { while (_socket.Receive(buffer) > 0) { } }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { }
        _dead = true;
    }

    private void Send(uint obj, ushort opcode, params ReadOnlySpan<object> args)
    {
        byte[] data = WaylandMessage.Build(obj, opcode, args);
        lock (_gate)
        {
            try { _socket.Send(data); }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
                _dead = true;
                throw new IOException("the display session ended", ex);
            }
        }
    }

    public void Move(double dx, double dy) => Send(FakeInput, 1, dx, dy);
    public void Button(uint evdevButton, bool down) => Send(FakeInput, 2, evdevButton, down ? 1u : 0u);
    /// <summary>Positive scrolls down. 15 is one wheel notch.</summary>
    public void Scroll(double value) => Send(FakeInput, 3, 0u, value);
    public void Key(uint evdevKey, bool down) => Send(FakeInput, 10, evdevKey, down ? 1u : 0u);

    public void Dispose()
    {
        _dead = true;
        _socket.Dispose();
    }
}

/// <summary>Encodes a Wayland request. Numbers must be uint or, for fixed-point values, double.</summary>
internal static class WaylandMessage
{
    public static byte[] Build(uint obj, ushort opcode, params ReadOnlySpan<object> args)
    {
        using var m = new MemoryStream();
        Span<byte> four = stackalloc byte[4];
        void U32(uint v, Span<byte> tmp)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(tmp, v);
            m.Write(tmp);
        }
        U32(obj, four);
        U32(0, four);
        foreach (var a in args)
        {
            switch (a)
            {
                case uint u: U32(u, four); break;
                case double d: U32((uint)(int)Math.Round(d * 256), four); break; // 24.8 fixed point
                case string s:
                    var bytes = Encoding.UTF8.GetBytes(s + "\0");
                    U32((uint)bytes.Length, four);
                    m.Write(bytes);
                    while (m.Length % 4 != 0) m.WriteByte(0);
                    break;
            }
        }
        var data = m.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4), (uint)data.Length << 16 | opcode);
        return data;
    }
}
