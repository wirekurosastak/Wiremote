using System.Runtime.InteropServices;

namespace Wiremote.Platform;

/// <summary>Input through the X server. On Wayland desktops other than KDE it may only reach X11 windows.</summary>
internal sealed class XTest : IDisposable
{
    private const string X11 = "libX11.so.6", Xtst = "libXtst.so.6", Xkb = "libxkbcommon.so.0";

    [DllImport(X11)] private static extern int XInitThreads();
    [DllImport(X11)] private static extern IntPtr XOpenDisplay([MarshalAs(UnmanagedType.LPUTF8Str)] string? name);
    [DllImport(X11)] private static extern int XCloseDisplay(IntPtr d);
    [DllImport(X11)] private static extern int XFlush(IntPtr d);
    [DllImport(X11)] private static extern int XSync(IntPtr d, int discard);
    [DllImport(X11)] private static extern int XPending(IntPtr d);
    [DllImport(X11)] private static extern int XNextEvent(IntPtr d, byte[] ev);
    [DllImport(X11)] private static extern int XRefreshKeyboardMapping(byte[] ev);
    [DllImport(X11)] private static extern int XDisplayKeycodes(IntPtr d, out int min, out int max);
    [DllImport(X11)] private static extern byte XKeysymToKeycode(IntPtr d, nuint keysym);
    [DllImport(X11)] private static extern nuint XkbKeycodeToKeysym(IntPtr d, byte keycode, int group, int level);
    [DllImport(X11)] private static extern int XkbGetState(IntPtr d, uint device, byte[] state);
    [DllImport(X11)] private static extern int XChangeKeyboardMapping(IntPtr d, int first, int perCode, nuint[] keysyms, int count);
    [DllImport(X11)] private static extern IntPtr XSetErrorHandler(ErrorHandler handler);
    [DllImport(X11)] private static extern void XSetIOErrorExitHandler(IntPtr d, ExitHandler handler, IntPtr data);
    [DllImport(Xtst)] private static extern int XTestFakeRelativeMotionEvent(IntPtr d, int x, int y, nuint delay);
    [DllImport(Xtst)] private static extern int XTestFakeButtonEvent(IntPtr d, uint button, int press, nuint delay);
    [DllImport(Xtst)] private static extern int XTestFakeKeyEvent(IntPtr d, uint keycode, int press, nuint delay);
    [DllImport(Xkb)] private static extern uint xkb_keysym_to_utf32(uint keysym);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int ErrorHandler(IntPtr display, IntPtr ev);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void ExitHandler(IntPtr display, IntPtr data);

    private const uint UseCoreKbd = 0x100;
    private const int MappingNotify = 34;
    private const uint Shift = 0xFFE1, AltGr = 0xFE03;

    // Without a handler, Xlib ends the whole process on the first error.
    private static readonly ErrorHandler IgnoreErrors = (_, _) => 0;

    private readonly IntPtr _d;
    private readonly ExitHandler _onLost;
    private volatile bool _dead;
    private readonly byte[] _event = new byte[256];

    static XTest()
    {
        XInitThreads();
        XSetErrorHandler(IgnoreErrors);
    }

    private XTest(IntPtr d)
    {
        _d = d;
        _onLost = (_, _) => _dead = true;
        // By default Xlib ends the process when the X server goes away, e.g. at logout.
        try { XSetIOErrorExitHandler(d, _onLost, IntPtr.Zero); }
        catch (EntryPointNotFoundException) { }
    }

    public bool IsAlive => !_dead;

    public static XTest? TryConnect()
    {
        LinuxSession.Refresh();
        string? name = Environment.GetEnvironmentVariable("DISPLAY");
        if (string.IsNullOrEmpty(name)) return null;
        try
        {
            IntPtr d = XOpenDisplay(name);
            return d == IntPtr.Zero ? null : new XTest(d);
        }
        catch (Exception ex) when (ex is DllNotFoundException or TypeInitializationException) { return null; }
    }

    public void Move(int dx, int dy) { XTestFakeRelativeMotionEvent(_d, dx, dy, 0); XFlush(_d); }
    public void Button(uint button, bool down) { XTestFakeButtonEvent(_d, button, down ? 1 : 0, 0); XFlush(_d); }

    public bool Keysym(uint keysym, bool down)
    {
        Refresh();
        byte code = XKeysymToKeycode(_d, keysym);
        if (code == 0) return false;
        Code(code, down);
        XFlush(_d);
        return true;
    }

    private void Code(uint code, bool down) => XTestFakeKeyEvent(_d, code, down ? 1 : 0, 0);

    /// <summary>Notices a changed keyboard layout.</summary>
    private void Refresh()
    {
        while (XPending(_d) > 0)
        {
            XNextEvent(_d, _event);
            if (BitConverter.ToInt32(_event) == MappingNotify) XRefreshKeyboardMapping(_event);
        }
    }

    /// <summary>Which key and level produce each character on the current layout.</summary>
    private Dictionary<uint, (byte Code, int Level)> ReadLayout(out byte spare)
    {
        Refresh();
        var state = new byte[64];
        XkbGetState(_d, UseCoreKbd, state);
        int group = state[0];
        XDisplayKeycodes(_d, out int min, out int max);
        var map = new Dictionary<uint, (byte, int)>();
        spare = 0;
        for (int code = max; code >= min; code--)
        {
            bool empty = true;
            for (int level = 3; level >= 0; level--)
            {
                uint sym = (uint)XkbKeycodeToKeysym(_d, (byte)code, group, level);
                if (sym == 0) continue;
                empty = false;
                uint ch = xkb_keysym_to_utf32(sym);
                // Lower levels win: fewer modifiers. Keypad keys (0xFFxx) would depend on Num Lock.
                if (ch >= 0x20 && ch != 0x7F && sym < 0xFF00 | sym > 0xFFFF && !(map.TryGetValue(ch, out var old) && old.Item2 < level)) map[ch] = ((byte)code, level);
            }
            if (empty && spare == 0) spare = (byte)code;
        }
        return map;
    }

    /// <summary>Types text and returns how many characters were skipped.</summary>
    /// <param name="text">What to type.</param>
    /// <param name="canRemap">True on a plain X11 session, where a spare key can stand in for a missing character.</param>
    public int Type(string text, bool canRemap)
    {
        var layout = ReadLayout(out byte spare);
        byte shift = XKeysymToKeycode(_d, Shift), altGr = XKeysymToKeycode(_d, AltGr);
        int skipped = 0;
        bool remapped = false, shiftDown = false, altGrDown = false;
        void Hold(byte code, bool wanted, ref bool down)
        {
            if (wanted == down) return;
            XSync(_d, 0);
            Thread.Sleep(LinuxInput.ModifierPauseMs);
            Code(code, wanted);
            XSync(_d, 0);
            Thread.Sleep(LinuxInput.ModifierPauseMs);
            down = wanted;
        }
        foreach (var rune in text.EnumerateRunes())
        {
            uint ch = (uint)rune.Value;
            if (layout.TryGetValue(ch, out var key) && ((key.Level & 2) == 0 || altGr != 0))
            {
                Hold(shift, (key.Level & 1) != 0, ref shiftDown);
                Hold(altGr, (key.Level & 2) != 0, ref altGrDown);
                Code(key.Code, true);
                Code(key.Code, false);
            }
            else if (canRemap && spare != 0 && ch >= 0x20)
            {
                Hold(shift, false, ref shiftDown);
                Hold(altGr, false, ref altGrDown);
                nuint sym = ch < 0x100 ? ch : 0x01000000 | ch;
                XChangeKeyboardMapping(_d, spare, 2, [sym, sym], 1);
                XSync(_d, 0);
                // Programs reload the layout when they are told; typing earlier would give the old character.
                Thread.Sleep(30);
                Code(spare, true);
                Code(spare, false);
                XSync(_d, 0);
                Thread.Sleep(30);
                remapped = true;
            }
            else skipped++;
        }
        Hold(shift, false, ref shiftDown);
        Hold(altGr, false, ref altGrDown);
        if (remapped) XChangeKeyboardMapping(_d, spare, 2, [0, 0], 1);
        XFlush(_d);
        return skipped;
    }

    public void Dispose()
    {
        if (!_dead) XCloseDisplay(_d);
    }
}
