using System.Runtime.InteropServices;
using System.Text;

namespace Wiremote.Platform;

/// <summary>Text clipboard. A hidden window on its own thread gets a message for every change.</summary>
internal sealed class WindowsClipboard : IClipboard
{
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate IntPtr WindowProcedure(IntPtr window, uint message, IntPtr w, IntPtr l);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WindowClass
    {
        public uint Style;
        public IntPtr Procedure;
        public int ClassExtra, WindowExtra;
        public IntPtr Instance, Icon, Cursor, Background;
        [MarshalAs(UnmanagedType.LPWStr)] public string? MenuName;
        [MarshalAs(UnmanagedType.LPWStr)] public string ClassName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Msg { public IntPtr Window; public uint Message; public IntPtr W, L; public uint Time; public int X, Y; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern ushort RegisterClassW(in WindowClass c);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(uint exStyle, string className, string? name, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
    [DllImport("user32.dll")] private static extern IntPtr DefWindowProcW(IntPtr window, uint message, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] private static extern int GetMessageW(out Msg m, IntPtr window, uint min, uint max);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessageW(in Msg m);
    [DllImport("user32.dll")] private static extern bool PostMessageW(IntPtr window, uint message, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] private static extern void PostQuitMessage(int code);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool AddClipboardFormatListener(IntPtr window);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool OpenClipboard(IntPtr window);
    [DllImport("user32.dll")] private static extern bool CloseClipboard();
    [DllImport("user32.dll")] private static extern bool EmptyClipboard();
    [DllImport("user32.dll")] private static extern bool IsClipboardFormatAvailable(uint format);
    [DllImport("user32.dll")] private static extern int CountClipboardFormats();
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr GetClipboardData(uint format);
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetClipboardData(uint format, IntPtr data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterClipboardFormatW(string name);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr GlobalAlloc(uint flags, nuint bytes);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalFree(IntPtr h);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalLock(IntPtr h);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(IntPtr h);
    [DllImport("kernel32.dll")] private static extern nuint GlobalSize(IntPtr h);

    private const uint UnicodeText = 13, Moveable = 2, Close = 0x0010, Destroy = 0x0002, ClipboardUpdate = 0x031D;
    private static readonly IntPtr MessageOnly = -3;

    /// <summary>Password managers add these. The last two mean "keep" when their value is not 0.</summary>
    private static readonly uint Exclude = RegisterClipboardFormatW("ExcludeClipboardContentFromMonitorProcessing");
    private static readonly uint[] MayKeep = [RegisterClipboardFormatW("CanIncludeInClipboardHistory"), RegisterClipboardFormatW("CanUploadToCloudClipboard")];

    private readonly WindowProcedure _procedure;
    private IntPtr _window;
    private volatile string? _problem = "The clipboard is not ready yet.";

    public event Action? Changed;
    public event Action? ProblemChanged;
    public string? Problem => null;
    public string? WatchProblem => _problem;

    public WindowsClipboard() => _procedure = OnMessage;

    public void Start()
    {
        var ready = new TaskCompletionSource();
        new Thread(() =>
        {
            string name = $"WiremoteClipboard{Guid.NewGuid():N}";
            RegisterClassW(new WindowClass { Procedure = Marshal.GetFunctionPointerForDelegate(_procedure), ClassName = name });
            _window = CreateWindowExW(0, name, null, 0, 0, 0, 0, 0, MessageOnly, 0, 0, 0);
            _problem = _window != 0 && AddClipboardFormatListener(_window) ? null : "Windows does not report clipboard changes.";
            ProblemChanged?.Invoke();
            ready.SetResult();
            while (_window != 0 && GetMessageW(out var m, 0, 0, 0) > 0) DispatchMessageW(m);
        }) { IsBackground = true, Name = "clipboard" }.Start();
        ready.Task.Wait();
    }

    private IntPtr OnMessage(IntPtr window, uint message, IntPtr w, IntPtr l)
    {
        if (message == ClipboardUpdate) Changed?.Invoke();
        else if (message == Destroy) PostQuitMessage(0);
        return DefWindowProcW(window, message, w, l);
    }

    /// <summary>Another program may hold the clipboard for a moment.</summary>
    private T WithClipboard<T>(Func<T> action)
    {
        for (int i = 0; !OpenClipboard(_window); i++)
        {
            if (i == 20) throw new IOException("the clipboard is in use by another program");
            Thread.Sleep(25);
        }
        try { return action(); }
        finally { CloseClipboard(); }
    }

    /// <summary>The clipboard belongs to the thread that opened it, so nothing here may switch threads.</summary>
    private static byte[]? ReadBytes(uint format, int max)
    {
        IntPtr h = GetClipboardData(format);
        IntPtr p = h == 0 ? 0 : GlobalLock(h);
        if (p == 0) return null;
        try
        {
            var bytes = new byte[(int)Math.Min(GlobalSize(h), (nuint)max)];
            Marshal.Copy(p, bytes, 0, bytes.Length);
            return bytes;
        }
        finally { GlobalUnlock(h); }
    }

    private static bool IsSensitive() => IsClipboardFormatAvailable(Exclude)
        || MayKeep.Any(f => IsClipboardFormatAvailable(f) && ReadBytes(f, 4) is { Length: 4 } b && BitConverter.ToInt32(b) == 0);

    public Task<ClipboardContent> ReadTextAsync(int maxBytes, CancellationToken ct) => Task.Run(() => WithClipboard(() =>
    {
        if (CountClipboardFormats() == 0) return new ClipboardContent(ClipboardKind.Empty);
        if (IsSensitive()) return new ClipboardContent(ClipboardKind.Sensitive);
        if (!IsClipboardFormatAvailable(UnicodeText)) return new ClipboardContent(ClipboardKind.Unsupported);
        // UTF-16 needs at most two bytes for each byte of UTF-8.
        var bytes = ReadBytes(UnicodeText, maxBytes * 2 + 4);
        if (bytes == null) return new ClipboardContent(ClipboardKind.Unsupported);
        string text = Encoding.Unicode.GetString(bytes);
        int end = text.IndexOf('\0');
        if (end >= 0) text = text[..end];
        if (Encoding.UTF8.GetByteCount(text) > maxBytes) return new ClipboardContent(ClipboardKind.TooLarge);
        return text.Length == 0 ? new ClipboardContent(ClipboardKind.Empty) : new ClipboardContent(ClipboardKind.Text, text);
    }), ct);

    public Task WriteTextAsync(string text, CancellationToken ct) => Task.Run(() => WithClipboard(() =>
    {
        // Older programs show bare line feeds as one long line.
        byte[] bytes = Encoding.Unicode.GetBytes(text.Replace("\r\n", "\n").Replace("\n", "\r\n") + "\0");
        IntPtr h = GlobalAlloc(Moveable, (nuint)bytes.Length);
        IntPtr p = h == 0 ? 0 : GlobalLock(h);
        if (p == 0) throw new IOException("out of memory");
        Marshal.Copy(bytes, 0, p, bytes.Length);
        GlobalUnlock(h);
        EmptyClipboard();
        if (SetClipboardData(UnicodeText, h) == 0)
        {
            GlobalFree(h);
            throw new IOException("Windows refused the clipboard text");
        }
        return true;
    }), ct);

    public void Dispose()
    {
        if (_window != 0) PostMessageW(_window, Close, 0, 0);
    }
}
