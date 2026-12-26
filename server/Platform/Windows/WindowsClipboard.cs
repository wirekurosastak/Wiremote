using System.Runtime.InteropServices;
using System.Text;
using Windows.Graphics.Imaging;

namespace Wiremote.Platform;

/// <summary>Text and pictures on the clipboard. A hidden window on its own thread gets a message for every change.</summary>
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

    private const uint Bitmap = 8, UnicodeText = 13, Moveable = 2, Close = 0x0010, Destroy = 0x0002, ClipboardUpdate = 0x031D;
    private static readonly IntPtr MessageOnly = -3;

    /// <summary>Password managers add these. The last two mean "keep" when their value is not 0.</summary>
    private static readonly uint Exclude = RegisterClipboardFormatW("ExcludeClipboardContentFromMonitorProcessing");
    private static readonly uint[] MayKeep = [RegisterClipboardFormatW("CanIncludeInClipboardHistory"), RegisterClipboardFormatW("CanUploadToCloudClipboard")];

    /// <summary>Browsers and newer programs use this next to the old bitmap format; it keeps transparency.</summary>
    private static readonly uint Png = RegisterClipboardFormatW("PNG");
    /// <summary>Larger pictures are offered as PNG only. As a bitmap this many pixels take 200 MB.</summary>
    private const long MaxBitmapPixels = 50_000_000;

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
        if (!IsClipboardFormatAvailable(UnicodeText)) return new ClipboardContent(HasImage() ? ClipboardKind.Image : ClipboardKind.Unsupported);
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
        EmptyClipboard();
        Put(UnicodeText, bytes);
        return true;
    }), ct);

    private static void Put(uint format, byte[] bytes)
    {
        IntPtr h = GlobalAlloc(Moveable, (nuint)bytes.Length);
        IntPtr p = h == 0 ? 0 : GlobalLock(h);
        if (p == 0) throw new IOException("out of memory");
        Marshal.Copy(bytes, 0, p, bytes.Length);
        GlobalUnlock(h);
        if (SetClipboardData(format, h) != 0) return;
        GlobalFree(h);
        throw new IOException("Windows refused the clipboard content");
    }

    private static bool HasImage() => IsClipboardFormatAvailable(Png) || IsClipboardFormatAvailable(Bitmap);

    public async Task<ClipboardImage> ReadImageAsync(int maxBytes, CancellationToken ct)
    {
        var (kind, png, bitmap) = await Task.Run(() => WithClipboard<(ClipboardKind, byte[]?, byte[]?)>(() =>
        {
            if (CountClipboardFormats() == 0) return (ClipboardKind.Empty, null, null);
            if (IsSensitive()) return (ClipboardKind.Sensitive, null, null);
            if (IsClipboardFormatAvailable(UnicodeText) || !HasImage()) return (ClipboardKind.Unsupported, null, null);
            // Windows may hand out a few more bytes than the owner stored.
            if (IsClipboardFormatAvailable(Png)) return (ClipboardKind.Image, ReadBytes(Png, maxBytes + 4096), null);
            return (ClipboardKind.Image, null, ReadBytes(Bitmap, int.MaxValue));
        }), ct);
        if (kind != ClipboardKind.Image) return new ClipboardImage(kind);
        // Converting takes a while, so the clipboard is closed again by now.
        if (bitmap != null) png = await ToPngAsync(bitmap, ct);
        if (png == null) return new ClipboardImage(ClipboardKind.Unsupported);
        png = TrimPng(png);
        return png.Length > maxBytes ? new ClipboardImage(ClipboardKind.TooLarge) : ClipboardImage.From(png);
    }

    public async Task WriteImageAsync(byte[] png, CancellationToken ct)
    {
        byte[]? bitmap;
        try { bitmap = await ToBitmapAsync(png, ct); }
        catch (Exception ex) when (ex is COMException or ArgumentException) { throw new Protocol.RequestException("bad_request", "the picture is damaged"); }
        await Task.Run(() => WithClipboard(() =>
        {
            EmptyClipboard();
            Put(Png, png);
            if (bitmap != null) Put(Bitmap, bitmap);
            return true;
        }), ct);
    }

    /// <summary>Cuts off whatever follows the last chunk.</summary>
    internal static byte[] TrimPng(byte[] data)
    {
        if (!ClipboardImage.IsPng(data)) return data;
        long at = 8;
        while (at + 12 <= data.Length)
        {
            var chunk = data.AsSpan((int)at);
            at += 12L + System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(chunk);
            if (chunk.Slice(4, 4).SequenceEqual("IEND"u8)) return at < data.Length ? data[..(int)at] : data;
        }
        return data;
    }

    /// <summary>The clipboard's bitmap format is a BMP file without the file header.</summary>
    private static async Task<byte[]?> ToPngAsync(byte[] bitmap, CancellationToken ct)
    {
        if (bitmap.Length < 40) return null;
        int header = BitConverter.ToInt32(bitmap), bits = BitConverter.ToInt16(bitmap, 14), compression = BitConverter.ToInt32(bitmap, 16);
        long colors = BitConverter.ToUInt32(bitmap, 32);
        if (colors == 0 && bits <= 8) colors = 1 << bits;
        // Only the oldest header has its colour masks behind it instead of inside.
        long pixels = 14 + header + (header == 40 && compression == 3 ? 12 : 0) + colors * 4;
        if (header < 40 || pixels > bitmap.Length + 14L) return null;
        using var file = new MemoryStream(bitmap.Length + 14);
        file.Write("BM"u8);
        file.Write(BitConverter.GetBytes(bitmap.Length + 14));
        file.Write(new byte[4]);
        file.Write(BitConverter.GetBytes((int)pixels));
        file.Write(bitmap);
        file.Position = 0;
        try
        {
            var decoder = await BitmapDecoder.CreateAsync(BitmapDecoder.BmpDecoderId, file.AsRandomAccessStream()).AsTask(ct);
            // Many programs leave rubbish in the fourth byte, so transparency is not taken from here.
            var data = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, new BitmapTransform(),
                ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage).AsTask(ct);
            using var png = new MemoryStream();
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, png.AsRandomAccessStream()).AsTask(ct);
            encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, decoder.PixelWidth, decoder.PixelHeight, 96, 96, data.DetachPixelData());
            await encoder.FlushAsync().AsTask(ct);
            return png.ToArray();
        }
        catch (Exception ex) when (ex is COMException or ArgumentException) { return null; }
    }

    /// <summary>For programs that know nothing but the old format. Null when the picture is too large for it.</summary>
    private static async Task<byte[]?> ToBitmapAsync(byte[] png, CancellationToken ct)
    {
        using var stream = new MemoryStream(png);
        var decoder = await BitmapDecoder.CreateAsync(BitmapDecoder.PngDecoderId, stream.AsRandomAccessStream()).AsTask(ct);
        int width = (int)decoder.PixelWidth, height = (int)decoder.PixelHeight;
        if ((long)width * height > MaxBitmapPixels) return null;
        var data = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, new BitmapTransform(),
            ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage).AsTask(ct);
        byte[] pixels = data.DetachPixelData();
        const int header = 40;
        var bitmap = new byte[header + pixels.Length];
        BitConverter.TryWriteBytes(bitmap.AsSpan(0), header);
        BitConverter.TryWriteBytes(bitmap.AsSpan(4), width);
        BitConverter.TryWriteBytes(bitmap.AsSpan(8), height);
        bitmap[12] = 1;
        bitmap[14] = 32;
        BitConverter.TryWriteBytes(bitmap.AsSpan(20), pixels.Length);
        int row = width * 4;
        for (int y = 0; y < height; y++)
        {
            var from = pixels.AsSpan(y * row, row);
            // Rows are stored from the bottom up.
            var to = bitmap.AsSpan(header + (height - 1 - y) * row, row);
            for (int x = 0; x < row; x += 4)
            {
                // The format has no transparency; without this, clear areas would turn black.
                int a = from[x + 3];
                for (int i = 0; i < 3; i++) to[x + i] = (byte)((from[x + i] * a + 255 * (255 - a) + 127) / 255);
                to[x + 3] = 255;
            }
        }
        return bitmap;
    }

    internal Task PutForTestAsync(byte[] bitmap) => Task.Run(() => WithClipboard(() =>
    {
        EmptyClipboard();
        Put(Bitmap, bitmap);
        return true;
    }));

    internal Task<byte[]?> ReadBitmapForTestAsync() => Task.Run(() => WithClipboard(() => ReadBytes(Bitmap, int.MaxValue)));

    public void Dispose()
    {
        if (_window != 0) PostMessageW(_window, Close, 0, 0);
    }
}
