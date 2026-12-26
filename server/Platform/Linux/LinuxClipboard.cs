using System.Diagnostics;
using System.Text;

namespace Wiremote.Platform;

/// <summary>
/// Text and pictures on the clipboard. On Wayland through wl-clipboard, which needs the compositor's data-control
/// protocol (KDE, wlroots desktops and others). Otherwise through X11.
/// </summary>
internal sealed class LinuxClipboard : IClipboard
{
    /// <summary>Set by KeePassXC, KWallet and others on passwords.</summary>
    internal const string PasswordHint = "x-kde-passwordManagerHint";
    internal const string Png = "image/png";
    private static readonly string[] TextTypes = ["text/plain;charset=utf-8", "UTF8_STRING", "text/plain", "STRING", "TEXT"];

    private readonly CancellationTokenSource _stop = new();
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile string? _reason = "The desktop session has not started yet.";
    private volatile X11Clipboard? _x11;

    public event Action? Changed;
    public event Action? ProblemChanged;

    private string? CurrentProblem
    {
        get => _reason;
        set
        {
            if (_reason == value) return;
            _reason = value;
            ProblemChanged?.Invoke();
        }
    }

    public string? Problem => CurrentProblem;
    public string? WatchProblem => CurrentProblem;

    public void Start()
    {
        _ = Task.Run(RunAsync);
        // The first phone that connects should get the right answer about what works.
        _ready.Task.Wait(TimeSpan.FromSeconds(4));
    }

    private async Task RunAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                if (LinuxSession.WaylandSocket != null && Tool.Exists("wl-paste") && await WatchWaylandAsync()) continue;
                if (LinuxSession.IsAvailable && X11Clipboard.TryStart(() => Changed?.Invoke()) is { } x)
                {
                    _x11 = x;
                    CurrentProblem = null;
                    _ready.TrySetResult();
                    await x.Ended.WaitAsync(_stop.Token);
                    _x11 = null;
                }
                else if (LinuxSession.WaylandSocket != null)
                    CurrentProblem = Tool.Exists("wl-paste") ? "This desktop does not allow clipboard access." : "Install the package wl-clipboard on the PC.";
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) { Log.Warn("CLIPBOARD", $"{ex.GetType().Name}: {ex.Message}"); }
            _ready.TrySetResult();
            try { await Task.Delay(5000, _stop.Token); } catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>Runs until the session ends. False when this compositor has no data-control protocol.</summary>
    private async Task<bool> WatchWaylandAsync()
    {
        // Prints one line per change. The content is read separately, so it never passes through a shell.
        var info = new ProcessStartInfo("wl-paste", ["--watch", "sh", "-c", "cat >/dev/null; echo x"]) { RedirectStandardOutput = true, RedirectStandardError = true };
        using var p = Process.Start(info)!;
        using var kill = _stop.Token.Register(() => { try { p.Kill(true); } catch (InvalidOperationException) { } });
        var errors = p.StandardError.ReadToEndAsync();
        // Without the protocol it gives up at once; otherwise it reports the current content at once.
        var first = p.StandardOutput.ReadLineAsync();
        await Task.WhenAny(first, Task.Delay(1500, _stop.Token));
        if (p.HasExited || (first.IsCompleted && await first == null))
        {
            _stop.Token.ThrowIfCancellationRequested();
            Log.Info("CLIPBOARD", $"wl-paste cannot watch here: {(await errors).Trim()}");
            return false;
        }
        CurrentProblem = null;
        _ready.TrySetResult();
        Log.Info("CLIPBOARD", "Watching the Wayland clipboard");
        string? line = await first;
        while (line != null)
        {
            Changed?.Invoke();
            line = await p.StandardOutput.ReadLineAsync();
        }
        _stop.Token.ThrowIfCancellationRequested();
        CurrentProblem = "The desktop session has ended.";
        await Task.Delay(1000, _stop.Token);
        return true;
    }

    public async Task<ClipboardContent> ReadTextAsync(int maxBytes, CancellationToken ct)
    {
        if (_x11 is { } x) return await x.ReadAsync(maxBytes, ct);
        var (kind, type) = WaylandType();
        if (kind != ClipboardKind.Text) return new ClipboardContent(kind);
        var (read, data) = await PasteAsync(type!, maxBytes, ct);
        return read == ClipboardKind.Text ? Decode(data) : new ClipboardContent(read);
    }

    public async Task<ClipboardImage> ReadImageAsync(int maxBytes, CancellationToken ct)
    {
        if (_x11 is { } x) return await x.ReadImageAsync(maxBytes, ct);
        var (kind, type) = WaylandType();
        if (kind != ClipboardKind.Image) return new ClipboardImage(kind == ClipboardKind.Text ? ClipboardKind.Unsupported : kind);
        var (read, data) = await PasteAsync(type!, maxBytes, ct);
        return read == ClipboardKind.Text ? ClipboardImage.From(data) : new ClipboardImage(read);
    }

    /// <summary>What the clipboard holds, and the name under which to ask for it.</summary>
    private (ClipboardKind Kind, string? Type) WaylandType()
    {
        if (CurrentProblem != null) return (ClipboardKind.Unsupported, null);
        var types = (Tool.Run("wl-paste", "--list-types") ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (types.Length == 0) return (ClipboardKind.Empty, null);
        if (types.Contains(PasswordHint)) return (ClipboardKind.Sensitive, null);
        if (TextTypes.FirstOrDefault(types.Contains) is { } text) return (ClipboardKind.Text, text);
        return types.Contains(Png) ? (ClipboardKind.Image, Png) : (ClipboardKind.Unsupported, null);
    }

    /// <summary>The content, with kind Text when all went well, whatever the type.</summary>
    private static async Task<(ClipboardKind Kind, byte[] Data)> PasteAsync(string type, int maxBytes, CancellationToken ct)
    {
        using var p = Process.Start(new ProcessStartInfo("wl-paste", ["--no-newline", "--type", type]) { RedirectStandardOutput = true, RedirectStandardError = true })!;
        _ = p.StandardError.ReadToEndAsync(CancellationToken.None);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // The program that owns the content may hang.
        timeout.CancelAfter(3000);
        try
        {
            using var data = new MemoryStream();
            var buffer = new byte[64 * 1024];
            int n;
            while ((n = await p.StandardOutput.BaseStream.ReadAsync(buffer, timeout.Token)) > 0)
            {
                if (data.Length + n > maxBytes) return (ClipboardKind.TooLarge, []);
                data.Write(buffer, 0, n);
                timeout.CancelAfter(3000);
            }
            return (ClipboardKind.Text, data.ToArray());
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return (ClipboardKind.Empty, []); }
        finally
        {
            try { if (!p.WaitForExit(100)) p.Kill(); } catch (InvalidOperationException) { }
        }
    }

    internal static ClipboardContent Decode(ReadOnlySpan<byte> utf8)
    {
        string text = Encoding.UTF8.GetString(utf8).TrimEnd('\0');
        return text.Length == 0 ? new ClipboardContent(ClipboardKind.Empty) : new ClipboardContent(ClipboardKind.Text, text);
    }

    public async Task WriteTextAsync(string text, CancellationToken ct)
    {
        if (_x11 is { } x)
        {
            x.Write(text);
            return;
        }
        await CopyAsync("text/plain;charset=utf-8", Encoding.UTF8.GetBytes(text), ct);
    }

    public async Task WriteImageAsync(byte[] png, CancellationToken ct)
    {
        if (_x11 is { } x) x.WriteImage(png);
        else await CopyAsync(Png, png, ct);
    }

    private static async Task CopyAsync(string type, byte[] data, CancellationToken ct)
    {
        // wl-copy stays in the background to serve the content, so its output must not be redirected.
        using var p = Process.Start(new ProcessStartInfo("wl-copy", ["--type", type]) { RedirectStandardInput = true })!;
        await p.StandardInput.BaseStream.WriteAsync(data, ct);
        p.StandardInput.Close();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(3000);
        await p.WaitForExitAsync(timeout.Token);
        if (p.ExitCode != 0) throw new IOException("wl-copy failed");
    }

    public void Dispose()
    {
        _stop.Cancel();
        _x11?.Dispose();
    }
}
