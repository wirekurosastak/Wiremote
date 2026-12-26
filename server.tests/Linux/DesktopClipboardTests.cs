using System.Diagnostics;
using System.Text;
using Wiremote.Platform;
using Wiremote.TestHost;

namespace Wiremote.Tests;

/// <summary>The real clipboard, inside the hidden test session only.</summary>
[Collection("desktop")]
public sealed class DesktopClipboardTests
{
    private static async Task<(LinuxClipboard Clipboard, Func<int> Changes)> StartAsync()
    {
        Assert.SkipUnless(DesktopInputTests.Inside, DesktopInputTests.OnlyInside);
        var c = new LinuxClipboard();
        int changes = 0;
        c.Changed += () => Interlocked.Increment(ref changes);
        c.Start();
        Assert.Null(c.Problem);
        await Task.Delay(300);
        return (c, () => Volatile.Read(ref changes));
    }

    private static void WlCopy(string text, params string[] options)
    {
        using var p = Process.Start(new ProcessStartInfo("wl-copy", options) { RedirectStandardInput = true })!;
        p.StandardInput.BaseStream.Write(Encoding.UTF8.GetBytes(text));
        p.StandardInput.Close();
        p.WaitForExit(5000);
    }

    private static Task<ClipboardContent> ReadAsync(IClipboard c, int max = 1_000_000) => c.ReadTextAsync(max, CancellationToken.None);

    private const string Text = "árvíztűrő 😀\n\ttwo \"lines\"\n";

    [Fact]
    public async Task Wayland_reads_writes_and_reports_changes()
    {
        var (c, changes) = await StartAsync();
        using var _ = c;
        int before = changes();
        WlCopy(Text);
        await TestServer.Until(() => changes() > before);
        Assert.Equal(new ClipboardContent(ClipboardKind.Text, Text), await ReadAsync(c));

        before = changes();
        await c.WriteTextAsync(Text + "2", CancellationToken.None);
        await TestServer.Until(() => changes() > before);
        Assert.Equal(Text + "2", Tool.Run("wl-paste", "--no-newline"));

        string large = string.Concat(Enumerable.Repeat("0123456789", 90_000));
        await c.WriteTextAsync(large, CancellationToken.None);
        Assert.Equal(large, (await ReadAsync(c)).Text);
        Assert.Equal(ClipboardKind.TooLarge, (await ReadAsync(c, 1000)).Kind);
    }

    [Fact]
    public async Task Wayland_recognises_passwords_images_and_nothing()
    {
        var (c, _) = await StartAsync();
        using var __ = c;
        WlCopy("hunter2", "--sensitive");
        Assert.Equal(new ClipboardContent(ClipboardKind.Sensitive), await ReadAsync(c));
        WlCopy("not really a picture", "--type", "image/png");
        Assert.Equal(ClipboardKind.Image, (await ReadAsync(c)).Kind);
        Assert.Equal(ClipboardKind.Unsupported, (await c.ReadImageAsync(1000, CancellationToken.None)).Kind);
        WlCopy("<b>x</b>", "--type", "application/x-something");
        Assert.Equal(ClipboardKind.Unsupported, (await ReadAsync(c)).Kind);
        Process.Start("wl-copy", ["--clear"]).WaitForExit(5000);
        Assert.Equal(ClipboardKind.Empty, (await ReadAsync(c)).Kind);
    }

    /// <summary>A valid start followed by noise: large enough to be handed over in pieces.</summary>
    private static byte[] Picture(int length)
    {
        var png = new byte[length];
        new Random(1).NextBytes(png);
        new FakePlatform().Art!.Bytes.AsSpan(0, 33).CopyTo(png);
        return png;
    }

    [Fact]
    public async Task Wayland_reads_and_writes_pictures()
    {
        var (c, changes) = await StartAsync();
        using var _ = c;
        foreach (int length in new[] { 100, 8_000_000 })
        {
            byte[] png = Picture(length);
            int before = changes();
            await c.WriteImageAsync(png, CancellationToken.None);
            await TestServer.Until(() => changes() > before);
            Assert.Equal("image/png", Tool.Run("wl-paste", "--list-types")!.Trim());
            Assert.Equal(ClipboardKind.Image, (await ReadAsync(c)).Kind);
            Assert.Equal(png, (await c.ReadImageAsync(length, CancellationToken.None)).Png);
            Assert.Equal(ClipboardKind.TooLarge, (await c.ReadImageAsync(length - 1, CancellationToken.None)).Kind);
        }
        await c.WriteTextAsync("text", CancellationToken.None);
        Assert.Equal("text", (await ReadAsync(c)).Text);
        Assert.Equal(ClipboardKind.Unsupported, (await c.ReadImageAsync(1000, CancellationToken.None)).Kind);
    }

    [Fact]
    public async Task X11_reads_and_writes_pictures()
    {
        Assert.SkipUnless(DesktopInputTests.Inside, DesktopInputTests.OnlyInside);
        int changes = 0;
        using var a = X11Clipboard.TryStart(() => { })!;
        using var b = X11Clipboard.TryStart(() => Interlocked.Increment(ref changes))!;
        foreach (int length in new[] { 100, 8_000_000 })
        {
            byte[] png = Picture(length);
            int before = Volatile.Read(ref changes);
            a.WriteImage(png);
            await TestServer.Until(() => Volatile.Read(ref changes) > before);
            Assert.Equal(ClipboardKind.Image, (await b.ReadAsync(1000, CancellationToken.None)).Kind);
            Assert.Equal(png, (await b.ReadImageAsync(length, CancellationToken.None)).Png);
            Assert.Equal(ClipboardKind.TooLarge, (await b.ReadImageAsync(length - 1, CancellationToken.None)).Kind);
        }
        a.Write("text");
        await Task.Delay(100);
        Assert.Equal("text", (await b.ReadAsync(1000, CancellationToken.None)).Text);
        Assert.Equal(ClipboardKind.Unsupported, (await b.ReadImageAsync(1000, CancellationToken.None)).Kind);
    }

    /// <summary>Device to PC and back, through the server and the real clipboard.</summary>
    [Fact]
    public async Task A_round_trip_through_the_server()
    {
        // tools/test-real-clipboard.sh sets this, after saving what is on the clipboard.
        bool real = Environment.GetEnvironmentVariable("WIREMOTE_REAL_CLIPBOARD") == "saved";
        Assert.SkipUnless(DesktopInputTests.Inside || real, DesktopInputTests.OnlyInside);
        var clipboard = new LinuxClipboard();
        await using var s = await TestServer.StartAsync(services: p => p.Services(clipboard: clipboard));
        // Right after the start, the server still finds out what the desktop allows.
        await TestServer.Until(() => clipboard.Problem == null, () => clipboard.Problem!);
        await using var c = await s.PairAndConnectAsync();
        c.Send(new { type = "clipboard_watch", on = true });
        await c.SettleAsync();
        c.Send(new { type = "clipboard_set", id = 1, text = Text });
        await c.WaitForAsync("done");
        Assert.Equal(Text, Tool.Run("wl-paste", "--no-newline"));
        WlCopy("from the desktop é");
        Assert.Equal("from the desktop é", (await c.WaitForAsync("clipboard")).GetProperty("text").GetString());
        c.Send(new { type = "clipboard_set", id = 2, text = "last" });
        await c.WaitForAsync("done");
        await Task.Delay(600);
        // No echo of anything the device sent itself.
        Assert.Single(c.Received, m => m.GetProperty("type").GetString() == "clipboard");
        c.Send(new { type = "clipboard_get", id = 3 });
        Assert.Equal("last", (await c.WaitForAsync("clipboard")).GetProperty("text").GetString());
    }

    [Fact]
    public async Task X11_reads_and_writes_small_and_large_text()
    {
        Assert.SkipUnless(DesktopInputTests.Inside, DesktopInputTests.OnlyInside);
        // Two connections, as if two programs exchanged text.
        int changesA = 0, changesB = 0;
        using var a = X11Clipboard.TryStart(() => Interlocked.Increment(ref changesA))!;
        using var b = X11Clipboard.TryStart(() => Interlocked.Increment(ref changesB))!;
        foreach (var text in new[] { Text, string.Concat(Enumerable.Repeat("árvíz 0123456789", 60_000)), "short again" })
        {
            int before = Volatile.Read(ref changesB);
            a.Write(text);
            await TestServer.Until(() => Volatile.Read(ref changesB) > before);
            Assert.Equal(new ClipboardContent(ClipboardKind.Text, text), await b.ReadAsync(2_000_000, CancellationToken.None));
        }
        a.Write(new string('x', 700_000));
        await Task.Delay(100);
        Assert.Equal(ClipboardKind.TooLarge, (await b.ReadAsync(1000, CancellationToken.None)).Kind);
        // The other side takes over, and the first one notices.
        b.Write("from b");
        await Task.Delay(100);
        Assert.Equal("from b", (await a.ReadAsync(1000, CancellationToken.None)).Text);
    }
}
