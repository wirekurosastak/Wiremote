using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace Wiremote.Net;

/// <summary>
/// Answers mDNS questions for _wiremote._tcp.local, so the app finds this PC. It only announces an address: trust
/// always comes from the pinned certificate.
/// </summary>
public sealed class Discovery : IDisposable
{
    public const string Service = "_wiremote._tcp.local";
    private const string Browse = "_services._dns-sd._udp.local";
    private const ushort TypeA = 1, TypePtr = 12, TypeTxt = 16, TypeSrv = 33, TypeAny = 255;
    private static readonly IPEndPoint Group = new(IPAddress.Parse("224.0.0.251"), 5353);

    private readonly Socket _socket;
    private readonly Lock _sendGate = new();
    private readonly string _instance;
    private readonly string _host;
    private readonly int _port;
    private readonly string _id;
    private readonly HashSet<IPAddress> _joined = [];

    private Discovery(Socket socket, string name, int port, string id)
    {
        _socket = socket;
        _port = port;
        _id = id;
        _instance = InstanceLabel(name) + "." + Service;
        _host = $"wiremote-{id[..8].ToLowerInvariant()}.local";
    }

    /// <summary>Null when the port cannot be shared; the app can still be paired by link.</summary>
    public static Discovery? TryStart(string name, int port, string id)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            socket.ExclusiveAddressUse = false;
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            socket.Bind(new IPEndPoint(IPAddress.Any, Group.Port));
            socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 255);
            var d = new Discovery(socket, name, port, id);
            d.Join();
            NetworkChange.NetworkAddressChanged += d.OnNetworkChanged;
            _ = Task.Run(d.ListenAsync);
            return d;
        }
        catch (SocketException ex)
        {
            Log.Warn("NET", $"Local network discovery is off: {ex.Message}");
            socket.Dispose();
            return null;
        }
    }

    private static string InstanceLabel(string name)
    {
        // A label holds at most 63 bytes; a dot inside it would split it.
        name = Log.Clean(name).Replace('.', ' ').Trim();
        while (Encoding.UTF8.GetByteCount(name) > 60) name = name[..^1];
        return name.Length == 0 ? "PC" : name;
    }

    private void OnNetworkChanged(object? sender, EventArgs e)
    {
        try { Join(); } catch (ObjectDisposedException) { }
    }

    private void Join()
    {
        lock (_joined)
        {
            var now = NetworkInfo.LocalAddresses();
            _joined.IntersectWith(now);
            foreach (var a in now)
            {
                if (_joined.Contains(a)) continue;
                try
                {
                    _socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership, new MulticastOption(Group.Address, a));
                    _joined.Add(a);
                }
                catch (SocketException) { }
            }
        }
    }

    private async Task ListenAsync()
    {
        var buffer = new byte[9000];
        while (true)
        {
            try
            {
                var r = await _socket.ReceiveFromAsync(buffer, new IPEndPoint(IPAddress.Any, 0));
                if (!Asks(buffer.AsSpan(0, r.ReceivedBytes), out ushort id)) continue;
                var from = (IPEndPoint)r.RemoteEndPoint;
                // Simple clients ask from another port and expect the answer there, with their id.
                bool legacy = from.Port != Group.Port;
                Answer(legacy ? from : Group, legacy ? id : (ushort)0);
            }
            catch (ObjectDisposedException) { return; }
            catch (SocketException) { await Task.Delay(1000); }
        }
    }

    private void Answer(IPEndPoint to, ushort id)
    {
        foreach (var address in NetworkInfo.LocalAddresses())
        {
            try
            {
                lock (_sendGate)
                {
                    _socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, address.GetAddressBytes());
                    _socket.SendTo(BuildAnswer(address, id), to);
                }
            }
            catch (SocketException) { }
        }
    }

    /// <summary>True when the packet is a question about us.</summary>
    internal bool Asks(ReadOnlySpan<byte> packet, out ushort id)
    {
        id = 0;
        if (packet.Length < 12 || (packet[2] & 0x80) != 0) return false;
        id = BinaryPrimitives.ReadUInt16BigEndian(packet);
        int questions = BinaryPrimitives.ReadUInt16BigEndian(packet[4..]);
        int offset = 12;
        for (int i = 0; i < Math.Min(questions, 32); i++)
        {
            if (!TryReadName(packet, ref offset, out string name) || offset + 4 > packet.Length) return false;
            ushort type = BinaryPrimitives.ReadUInt16BigEndian(packet[offset..]);
            offset += 4;
            bool Is(string n, params ReadOnlySpan<ushort> types) =>
                name.Equals(n, StringComparison.OrdinalIgnoreCase) && (type == TypeAny || types.Contains(type));
            if (Is(Service, TypePtr) || Is(Browse, TypePtr) || Is(_instance, TypeSrv, TypeTxt) || Is(_host, TypeA)) return true;
        }
        return false;
    }

    /// <summary>Reads a possibly compressed name. Pointers may only go backwards, so this always ends.</summary>
    internal static bool TryReadName(ReadOnlySpan<byte> packet, ref int offset, out string name)
    {
        name = "";
        var sb = new StringBuilder();
        int pos = offset, limit = packet.Length;
        bool jumped = false;
        while (true)
        {
            if (pos >= limit) return false;
            int len = packet[pos];
            if (len == 0)
            {
                if (!jumped) offset = pos + 1;
                name = sb.ToString();
                return true;
            }
            if ((len & 0xC0) == 0xC0)
            {
                if (pos + 1 >= packet.Length) return false;
                int target = (len & 0x3F) << 8 | packet[pos + 1];
                if (target >= pos) return false;
                if (!jumped) offset = pos + 2;
                jumped = true;
                limit = pos;
                pos = target;
                continue;
            }
            if ((len & 0xC0) != 0 || pos + 1 + len > limit || sb.Length + len > 255) return false;
            if (sb.Length > 0) sb.Append('.');
            sb.Append(Encoding.UTF8.GetString(packet.Slice(pos + 1, len)));
            pos += 1 + len;
        }
    }

    internal byte[] BuildAnswer(IPAddress address, ushort id, uint ttl = 120)
    {
        using var m = new MemoryStream();
        void U16(int v) { m.WriteByte((byte)(v >> 8)); m.WriteByte((byte)v); }
        void Name(string n)
        {
            // The instance label may contain spaces but no dots, so splitting is safe.
            foreach (var label in n.Split('.'))
            {
                var b = Encoding.UTF8.GetBytes(label);
                m.WriteByte((byte)b.Length);
                m.Write(b);
            }
            m.WriteByte(0);
        }
        void Record(string name, ushort type, bool unique, Action data)
        {
            Name(name);
            U16(type);
            U16(unique ? 0x8001 : 1);
            U16((int)(ttl >> 16));
            U16((int)(ttl & 0xFFFF));
            long lengthAt = m.Position;
            U16(0);
            data();
            long end = m.Position;
            m.Position = lengthAt;
            U16((int)(end - lengthAt - 2));
            m.Position = end;
        }
        U16(id);
        U16(0x8400);
        U16(0);
        U16(5);
        U16(0);
        U16(0);
        Record(Browse, TypePtr, false, () => Name(Service));
        Record(Service, TypePtr, false, () => Name(_instance));
        Record(_instance, TypeSrv, true, () => { U16(0); U16(0); U16(_port); Name(_host); });
        Record(_instance, TypeTxt, true, () =>
        {
            var txt = Encoding.ASCII.GetBytes("id=" + _id);
            m.WriteByte((byte)txt.Length);
            m.Write(txt);
        });
        Record(_host, TypeA, true, () => m.Write(address.GetAddressBytes()));
        return m.ToArray();
    }

    internal static Discovery ForTest(string name, int port, string id) =>
        new(new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp), name, port, id);

    public void Dispose()
    {
        NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
        _socket.Dispose();
    }
}
