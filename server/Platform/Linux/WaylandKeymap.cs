using System.Buffers.Binary;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;

namespace Wiremote.Platform;

/// <summary>
/// Which real key types which character on the current layout. KDE can also be asked for a character directly, but
/// version 6.8 then applies Shift and AltGr one key too late and loses characters that are not on the layout.
/// </summary>
internal sealed class WaylandKeymap
{
    private const string Xkb = "libxkbcommon.so.0";
    [DllImport(Xkb)] private static extern IntPtr xkb_context_new(int flags);
    [DllImport(Xkb)] private static extern void xkb_context_unref(IntPtr c);
    [DllImport(Xkb)] private static extern IntPtr xkb_keymap_new_from_buffer(IntPtr c, byte[] text, nuint length, int format, int flags);
    [DllImport(Xkb)] private static extern void xkb_keymap_unref(IntPtr k);
    [DllImport(Xkb)] private static extern uint xkb_keymap_min_keycode(IntPtr k);
    [DllImport(Xkb)] private static extern uint xkb_keymap_max_keycode(IntPtr k);
    [DllImport(Xkb)] private static extern uint xkb_keymap_num_layouts(IntPtr k);
    [DllImport(Xkb)] private static extern uint xkb_keymap_num_layouts_for_key(IntPtr k, uint key);
    [DllImport(Xkb)] private static extern uint xkb_keymap_num_levels_for_key(IntPtr k, uint key, uint layout);
    [DllImport(Xkb)] private static extern int xkb_keymap_key_get_syms_by_level(IntPtr k, uint key, uint layout, uint level, out IntPtr syms);
    [DllImport(Xkb)] private static extern nuint xkb_keymap_key_get_mods_for_level(IntPtr k, uint key, uint layout, uint level, uint[] masks, nuint size);
    [DllImport(Xkb)] private static extern uint xkb_keymap_mod_get_index(IntPtr k, [MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    [DllImport(Xkb)] private static extern uint xkb_keysym_to_utf32(uint sym);

    [StructLayout(LayoutKind.Sequential)] private struct IoVec { public IntPtr Base; public nuint Length; }
    [StructLayout(LayoutKind.Sequential)]
    private struct MsgHdr { public IntPtr Name; public uint NameLength; public IntPtr Iov; public nuint IovLength; public IntPtr Control; public nuint ControlLength; public int Flags; }
    [DllImport("libc", SetLastError = true)] private static extern nint recvmsg(int socket, ref MsgHdr message, int flags);
    [DllImport("libc")] private static extern int close(int fd);
    [DllImport("libc")] private static extern nint pread(int fd, byte[] buffer, nuint count, nint offset);

    /// <summary>A Linux key code and the modifiers it needs.</summary>
    public readonly record struct Key(uint Evdev, bool Shift, bool AltGr);

    private readonly Dictionary<uint, Key> _keys = [];

    public bool TryGet(uint character, out Key key) => _keys.TryGetValue(character, out key);

    /// <summary>Null when the compositor gives no keymap.</summary>
    public static WaylandKeymap? TryRead(string socketPath)
    {
        try
        {
            return Fetch(socketPath) is { } text ? Parse(text, ActiveLayout()) : null;
        }
        catch (Exception ex) when (ex is SocketException or IOException or DllNotFoundException) { return null; }
    }

    private static uint ActiveLayout() =>
        Tool.Run("busctl", ["--user", "call", "org.kde.keyboard", "/Layouts", "org.kde.KeyboardLayouts", "getLayout"], 500) is { } s
        && s.StartsWith("u ") && uint.TryParse(s[2..].Trim(), out uint i) ? i : 0;

    internal static WaylandKeymap? Parse(byte[] text, uint layout)
    {
        IntPtr context = xkb_context_new(0);
        IntPtr k = context == 0 ? 0 : xkb_keymap_new_from_buffer(context, text, (nuint)text.Length, 1, 0);
        if (k == 0)
        {
            if (context != 0) xkb_context_unref(context);
            return null;
        }
        var result = new WaylandKeymap();
        if (layout >= xkb_keymap_num_layouts(k)) layout = 0;
        uint shift = 1u << (int)xkb_keymap_mod_get_index(k, "Shift"), altGr = 1u << (int)xkb_keymap_mod_get_index(k, "Mod5");
        var masks = new uint[16];
        // X11 programs cannot receive key codes above 255, e.g. the one of a dedicated Euro key.
        for (uint key = xkb_keymap_min_keycode(k); key <= Math.Min(xkb_keymap_max_keycode(k), 255); key++)
        {
            uint layouts = xkb_keymap_num_layouts_for_key(k, key);
            if (layouts == 0) continue;
            uint l = layout < layouts ? layout : 0;
            for (uint level = 0; level < xkb_keymap_num_levels_for_key(k, key, l); level++)
            {
                if (xkb_keymap_key_get_syms_by_level(k, key, l, level, out IntPtr syms) != 1) continue;
                uint sym = (uint)Marshal.ReadInt32(syms), ch = xkb_keysym_to_utf32(sym);
                // Keypad keys would depend on Num Lock.
                if (ch < 0x20 || ch == 0x7F || sym is >= 0xFF00 and <= 0xFFFF) continue;
                int count = (int)xkb_keymap_key_get_mods_for_level(k, key, l, level, masks, 16);
                foreach (uint mask in masks.AsSpan(0, count))
                {
                    if ((mask & ~(shift | altGr)) != 0) continue;
                    var found = new Key(key - 8, (mask & shift) != 0, (mask & altGr) != 0);
                    if (!result._keys.TryGetValue(ch, out var old) || Cost(found) < Cost(old)) result._keys[ch] = found;
                }
            }
        }
        xkb_keymap_unref(k);
        xkb_context_unref(context);
        return result;
    }

    private static int Cost(Key k) => (k.Shift ? 1 : 0) + (k.AltGr ? 2 : 0);

    /// <summary>Asks for a keyboard on a connection of its own. The answer comes with the keymap as an open file.</summary>
    private static unsafe byte[]? Fetch(string socketPath)
    {
        const uint registry = 2, sync = 3, seat = 4, keyboard = 5;
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified) { ReceiveTimeout = 1000 };
        socket.Connect(new UnixDomainSocketEndPoint(socketPath));
        socket.Send(WaylandMessage.Build(1, 1, registry));
        socket.Send(WaylandMessage.Build(1, 0, sync));

        var data = new List<byte>();
        var fds = new Queue<int>();
        var buffer = new byte[16 * 1024];
        var control = new byte[256];
        bool asked = false;
        try
        {
            while (true)
            {
                while (data.Count >= 8)
                {
                    var bytes = CollectionsMarshal.AsSpan(data);
                    uint obj = BinaryPrimitives.ReadUInt32LittleEndian(bytes);
                    int opcode = BinaryPrimitives.ReadUInt16LittleEndian(bytes[4..]), size = BinaryPrimitives.ReadUInt16LittleEndian(bytes[6..]);
                    if (size < 8 || (obj == 1 && opcode == 0)) return null;
                    if (data.Count < size) break;
                    var body = bytes[8..size];
                    if (obj == registry && opcode == 0 && !asked)
                    {
                        int length = (int)BinaryPrimitives.ReadUInt32LittleEndian(body[4..]);
                        if (Encoding.ASCII.GetString(body.Slice(8, length - 1)) == "wl_seat")
                        {
                            asked = true;
                            socket.Send(WaylandMessage.Build(registry, 0, BinaryPrimitives.ReadUInt32LittleEndian(body), "wl_seat", 1u, seat));
                            socket.Send(WaylandMessage.Build(seat, 1, keyboard));
                        }
                    }
                    else if (obj == sync && !asked) return null;
                    else if (obj == keyboard && opcode == 0 && fds.TryDequeue(out int fd))
                    {
                        int length = (int)BinaryPrimitives.ReadUInt32LittleEndian(body[4..]);
                        var text = new byte[Math.Clamp(length, 0, 4 * 1024 * 1024)];
                        nint n = pread(fd, text, (nuint)text.Length, 0);
                        close(fd);
                        // The text ends with a zero byte.
                        if (n <= 1) return null;
                        int end = Array.IndexOf(text, (byte)0, 0, (int)n);
                        return text[..(end >= 0 ? end : (int)n)];
                    }
                    data.RemoveRange(0, size);
                }
                fixed (byte* b = buffer, c = control)
                {
                    var iov = new IoVec { Base = (IntPtr)b, Length = (nuint)buffer.Length };
                    var message = new MsgHdr { Iov = (IntPtr)(&iov), IovLength = 1, Control = (IntPtr)c, ControlLength = (nuint)control.Length };
                    const int closeOnExec = 0x40000000;
                    nint n = recvmsg((int)socket.Handle, ref message, closeOnExec);
                    if (n <= 0) return null;
                    data.AddRange(buffer.AsSpan(0, (int)n));
                    // struct cmsghdr: length (8 bytes), level, type, then the descriptors.
                    int length = message.ControlLength >= 16 ? (int)BitConverter.ToUInt64(control) : 0;
                    if (length > 16 && BitConverter.ToInt32(control, 8) == 1 && BitConverter.ToInt32(control, 12) == 1)
                        for (int i = 16; i + 4 <= length; i += 4) fds.Enqueue(BitConverter.ToInt32(control, i));
                }
            }
        }
        finally
        {
            foreach (int fd in fds) close(fd);
        }
    }
}
