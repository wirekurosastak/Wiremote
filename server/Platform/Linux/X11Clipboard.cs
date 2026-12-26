using System.Runtime.InteropServices;
using System.Text;

namespace Wiremote.Platform;

/// <summary>
/// The X11 clipboard. X has no store: whoever copied hands the content to each program that asks. One thread owns the
/// connection and does all the work; other threads leave requests for it.
/// </summary>
internal sealed class X11Clipboard : IDisposable
{
    private const string X11 = "libX11.so.6", Xfixes = "libXfixes.so.3";

    [DllImport(X11)] private static extern IntPtr XOpenDisplay([MarshalAs(UnmanagedType.LPUTF8Str)] string? name);
    [DllImport(X11)] private static extern int XCloseDisplay(IntPtr d);
    [DllImport(X11)] private static extern nuint XDefaultRootWindow(IntPtr d);
    [DllImport(X11)] private static extern nuint XCreateSimpleWindow(IntPtr d, nuint parent, int x, int y, uint w, uint h, uint border, nuint c1, nuint c2);
    [DllImport(X11)] private static extern int XSelectInput(IntPtr d, nuint window, nint mask);
    [DllImport(X11)] private static extern nuint XInternAtom(IntPtr d, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int onlyIfExists);
    [DllImport(X11)] private static extern int XConvertSelection(IntPtr d, nuint selection, nuint target, nuint property, nuint window, nuint time);
    [DllImport(X11)] private static extern int XSetSelectionOwner(IntPtr d, nuint selection, nuint window, nuint time);
    [DllImport(X11)] private static extern nuint XGetSelectionOwner(IntPtr d, nuint selection);
    [DllImport(X11)] private static extern int XGetWindowProperty(IntPtr d, nuint window, nuint property, nint offset, nint length, int delete,
        nuint type, out nuint actualType, out int format, out nuint items, out nuint left, out IntPtr data);
    [DllImport(X11)] private static extern int XChangeProperty(IntPtr d, nuint window, nuint property, nuint type, int format, int mode, byte[] data, int items);
    [DllImport(X11)] private static extern int XDeleteProperty(IntPtr d, nuint window, nuint property);
    [DllImport(X11)] private static extern int XSendEvent(IntPtr d, nuint window, int propagate, nint mask, ref SelectionEvent ev);
    [DllImport(X11)] private static extern int XPending(IntPtr d);
    [DllImport(X11)] private static extern int XNextEvent(IntPtr d, byte[] ev);
    [DllImport(X11)] private static extern int XFlush(IntPtr d);
    [DllImport(X11)] private static extern int XFree(IntPtr p);
    [DllImport(X11)] private static extern int XConnectionNumber(IntPtr d);
    [DllImport(X11)] private static extern nint XMaxRequestSize(IntPtr d);
    [DllImport(X11)] private static extern IntPtr XSetErrorHandler(ErrorHandler handler);
    [DllImport(X11)] private static extern void XSetIOErrorExitHandler(IntPtr d, ExitHandler handler, IntPtr data);
    [DllImport(Xfixes)] private static extern int XFixesQueryExtension(IntPtr d, out int eventBase, out int errorBase);
    [DllImport(Xfixes)] private static extern int XFixesQueryVersion(IntPtr d, ref int major, ref int minor);
    [DllImport(Xfixes)] private static extern void XFixesSelectSelectionInput(IntPtr d, nuint window, nuint selection, nuint mask);
    [DllImport("libc", EntryPoint = "poll")] private static extern int Poll(ref PollFd fd, nuint count, int timeoutMs);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int ErrorHandler(IntPtr d, IntPtr ev);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void ExitHandler(IntPtr d, IntPtr data);

    [StructLayout(LayoutKind.Sequential)]
    private struct PollFd { public int Fd; public short Events; public short Returned; }

    // XSelectionEvent, padded to the size of the XEvent union.
    [StructLayout(LayoutKind.Sequential, Size = 192)]
    private struct SelectionEvent
    {
        public int Type;
        public nuint Serial;
        public int SendEvent;
        public IntPtr Display;
        public nuint Requestor, Selection, Target, Property, Time;
    }

    private const int PropertyNotify = 28, SelectionClear = 29, SelectionRequest = 30, SelectionNotify = 31;
    private const nint PropertyChangeMask = 1 << 22;
    private static readonly ErrorHandler IgnoreErrors = (_, _) => 0;

    private sealed class Reader
    {
        public required int MaxBytes;
        public bool WantsImage;
        /// <summary>Kind Text or Image comes with the data; every other kind without.</summary>
        public readonly TaskCompletionSource<(ClipboardKind Kind, byte[] Data)> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public long Deadline = Environment.TickCount64 + 3000;
        public bool AskedTypes, Incremental;
        public readonly MemoryStream Data = new();
    }

    /// <summary>A large answer that is handed over piece by piece.</summary>
    private sealed record Outgoing(nuint Window, nuint Property, nuint Target, byte[] Data)
    {
        public int Offset;
    }

    private readonly IntPtr _d;
    private readonly nuint _window, _clipboard, _targets, _utf8, _textUtf8, _incr, _property, _password, _atom, _timestamp, _png;
    private readonly int _fixesEvent;
    private readonly int _chunk;
    private readonly ExitHandler _onLost;
    private readonly Action _changed;
    private readonly Queue<Action> _work = new();
    private readonly List<Outgoing> _outgoing = [];
    private readonly Queue<Reader> _readers = new();
    private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Reader? _reader;
    private byte[]? _owned;
    private bool _ownsImage;
    private volatile bool _stop;

    public Task Ended => _ended.Task;

    private X11Clipboard(IntPtr d, int fixesEvent, Action changed)
    {
        _d = d;
        _fixesEvent = fixesEvent;
        _changed = changed;
        _onLost = (_, _) => _stop = true;
        XSetErrorHandler(IgnoreErrors);
        try { XSetIOErrorExitHandler(d, _onLost, IntPtr.Zero); } catch (EntryPointNotFoundException) { }
        nuint Atom(string name) => XInternAtom(d, name, 0);
        (_clipboard, _targets, _utf8, _textUtf8, _incr) = (Atom("CLIPBOARD"), Atom("TARGETS"), Atom("UTF8_STRING"), Atom("text/plain;charset=utf-8"), Atom("INCR"));
        (_property, _password, _atom, _timestamp) = (Atom("WIREMOTE_CLIPBOARD"), Atom(LinuxClipboard.PasswordHint), Atom("ATOM"), Atom("TIMESTAMP"));
        _png = Atom(LinuxClipboard.Png);
        // The request limit is in units of 4 bytes. Stay well below it.
        _chunk = (int)Math.Min(XMaxRequestSize(d) * 2, 256 * 1024);
        _window = XCreateSimpleWindow(d, XDefaultRootWindow(d), -10, -10, 1, 1, 0, 0, 0);
        XSelectInput(d, _window, PropertyChangeMask);
        XFixesSelectSelectionInput(d, _window, _clipboard, 1);
        XFlush(d);
    }

    public static X11Clipboard? TryStart(Action changed)
    {
        try
        {
            string? name = Environment.GetEnvironmentVariable("DISPLAY");
            if (string.IsNullOrEmpty(name)) return null;
            IntPtr d = XOpenDisplay(name);
            if (d == IntPtr.Zero) return null;
            int major = 5, minor = 0;
            if (XFixesQueryExtension(d, out int eventBase, out _) == 0 || XFixesQueryVersion(d, ref major, ref minor) == 0)
            {
                XCloseDisplay(d);
                return null;
            }
            var c = new X11Clipboard(d, eventBase, changed);
            new Thread(c.Run) { IsBackground = true, Name = "x11-clipboard" }.Start();
            Log.Info("CLIPBOARD", "Watching the X11 clipboard");
            return c;
        }
        catch (DllNotFoundException) { return null; }
    }

    public async Task<ClipboardContent> ReadAsync(int maxBytes, CancellationToken ct)
    {
        var (kind, data) = await RequestAsync(new Reader { MaxBytes = maxBytes }, ct);
        return kind == ClipboardKind.Text ? LinuxClipboard.Decode(data) : new ClipboardContent(kind);
    }

    public async Task<ClipboardImage> ReadImageAsync(int maxBytes, CancellationToken ct)
    {
        var (kind, data) = await RequestAsync(new Reader { MaxBytes = maxBytes, WantsImage = true }, ct);
        return kind == ClipboardKind.Image ? ClipboardImage.From(data) : new ClipboardImage(kind);
    }

    private Task<(ClipboardKind Kind, byte[] Data)> RequestAsync(Reader r, CancellationToken ct)
    {
        Post(() => _readers.Enqueue(r));
        return r.Result.Task.WaitAsync(ct);
    }

    public void Write(string text) => Own(Encoding.UTF8.GetBytes(text), image: false);
    public void WriteImage(byte[] png) => Own(png, image: true);

    private void Own(byte[] data, bool image) => Post(() =>
    {
        _owned = data;
        _ownsImage = image;
        XSetSelectionOwner(_d, _clipboard, _window, 0);
    });

    private void Post(Action action)
    {
        lock (_work) _work.Enqueue(action);
    }

    private void Run()
    {
        var ev = new byte[256];
        var fd = new PollFd { Fd = XConnectionNumber(_d), Events = 1 };
        try
        {
            while (!_stop)
            {
                while (!_stop && XPending(_d) > 0)
                {
                    XNextEvent(_d, ev);
                    Handle(ev);
                }
                while (true)
                {
                    Action? next;
                    lock (_work) if (!_work.TryDequeue(out next)) break;
                    next();
                }
                if (_reader != null && Environment.TickCount64 > _reader.Deadline) Finish(ClipboardKind.Empty);
                if (_reader == null && _readers.TryDequeue(out var r)) Begin(r);
                XFlush(_d);
                // Short, because other threads cannot wake this one up.
                Poll(ref fd, 1, 20);
            }
        }
        catch (Exception ex) { Log.Error("CLIPBOARD", $"{ex.GetType().Name}: {ex.Message}"); }
        while (_reader != null || _readers.TryDequeue(out _reader)) Finish(ClipboardKind.Unsupported);
        _ended.TrySetResult();
    }

    private void Begin(Reader r)
    {
        _reader = r;
        if (XGetSelectionOwner(_d, _clipboard) == 0) Finish(ClipboardKind.Empty);
        else XConvertSelection(_d, _clipboard, _targets, _property, _window, 0);
    }

    private void Finish(ClipboardKind kind, byte[]? data = null)
    {
        _reader!.Result.TrySetResult((kind, data ?? []));
        _reader = null;
    }

    private static nuint Field(byte[] ev, int offset) => (nuint)BitConverter.ToUInt64(ev, offset);

    private void Handle(byte[] ev)
    {
        // Offsets are those of the 64-bit XEvent structures.
        int type = BitConverter.ToInt32(ev);
        if (type == _fixesEvent) _changed();
        else if (type == SelectionClear) _owned = null;
        else if (type == SelectionRequest) Answer(Field(ev, 40), Field(ev, 56), Field(ev, 64), Field(ev, 72));
        else if (type == SelectionNotify) OnConverted(Field(ev, 56));
        else if (type == PropertyNotify)
        {
            nuint window = Field(ev, 32), atom = Field(ev, 40);
            bool deleted = BitConverter.ToInt32(ev, 56) == 1;
            if (!deleted && window == _window && atom == _property && _reader is { Incremental: true }) ReadPiece();
            else if (deleted) SendPiece(window, atom);
        }
    }

    private (nuint Type, int Format, byte[] Data) TakeProperty()
    {
        if (XGetWindowProperty(_d, _window, _property, 0, 16 * 1024 * 1024, 1, 0, out var type, out int format, out var items, out _, out IntPtr data) != 0 || data == IntPtr.Zero)
            return (0, 0, []);
        // Xlib hands out 32-bit items as C longs.
        var bytes = new byte[(int)items * (format == 32 ? 8 : format / 8)];
        Marshal.Copy(data, bytes, 0, bytes.Length);
        XFree(data);
        return (type, format, bytes);
    }

    private void OnConverted(nuint property)
    {
        if (_reader is not { } r) return;
        if (property == 0)
        {
            Finish(r.AskedTypes ? ClipboardKind.Unsupported : ClipboardKind.Empty);
            return;
        }
        var (type, _, data) = TakeProperty();
        if (!r.AskedTypes)
        {
            var offered = MemoryMarshal.Cast<byte, ulong>(data).ToArray();
            bool text = offered.Contains(_utf8), image = !text && offered.Contains(_png);
            if (offered.Contains(_password)) Finish(ClipboardKind.Sensitive);
            else if (image && !r.WantsImage) Finish(ClipboardKind.Image);
            else if (r.WantsImage ? !image : !text) Finish(ClipboardKind.Unsupported);
            else
            {
                r.AskedTypes = true;
                XConvertSelection(_d, _clipboard, image ? _png : _utf8, _property, _window, 0);
            }
        }
        else if (type == _incr) r.Incremental = true;
        else if (data.Length > r.MaxBytes) Finish(ClipboardKind.TooLarge);
        else Finish(r.WantsImage ? ClipboardKind.Image : ClipboardKind.Text, data);
    }

    private void ReadPiece()
    {
        var r = _reader!;
        var (_, _, data) = TakeProperty();
        // A large picture may take longer than the limit for a single answer.
        r.Deadline = Environment.TickCount64 + 3000;
        if (data.Length == 0) Finish(r.WantsImage ? ClipboardKind.Image : ClipboardKind.Text, r.Data.ToArray());
        else if (r.Data.Length + data.Length > r.MaxBytes) Finish(ClipboardKind.TooLarge);
        else r.Data.Write(data);
    }

    private void Answer(nuint requestor, nuint target, nuint property, nuint time)
    {
        if (property == 0) property = target; // very old programs
        nuint answered = property;
        if (_owned == null) answered = 0;
        else if (target == _targets)
        {
            ulong[] offered = _ownsImage ? [_targets, _png] : [_targets, _utf8, _textUtf8];
            XChangeProperty(_d, requestor, property, _atom, 32, 0, MemoryMarshal.AsBytes<ulong>(offered).ToArray(), offered.Length);
        }
        else if (_ownsImage ? target == _png : target == _utf8 || target == _textUtf8)
        {
            if (_owned.Length <= _chunk) XChangeProperty(_d, requestor, property, target, 8, 0, _owned, _owned.Length);
            else
            {
                XSelectInput(_d, requestor, PropertyChangeMask);
                XChangeProperty(_d, requestor, property, _incr, 32, 0, BitConverter.GetBytes((ulong)_owned.Length), 1);
                _outgoing.RemoveAll(o => o.Window == requestor && o.Property == property);
                if (_outgoing.Count > 20) _outgoing.RemoveAt(0);
                _outgoing.Add(new Outgoing(requestor, property, target, _owned));
            }
        }
        else answered = 0;
        var reply = new SelectionEvent { Type = SelectionNotify, Requestor = requestor, Selection = _clipboard, Target = target, Property = answered, Time = time };
        XSendEvent(_d, requestor, 0, 0, ref reply);
    }

    private void SendPiece(nuint window, nuint property)
    {
        if (_outgoing.Find(o => o.Window == window && o.Property == property) is not { } o) return;
        int n = Math.Min(_chunk, o.Data.Length - o.Offset);
        XChangeProperty(_d, window, property, o.Target, 8, 0, o.Data[o.Offset..(o.Offset + n)], n);
        o.Offset += n;
        // An empty piece marks the end.
        if (n == 0) _outgoing.Remove(o);
    }

    public void Dispose() => _stop = true;
}
