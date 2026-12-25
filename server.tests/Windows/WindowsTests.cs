using System.Diagnostics;
using Wiremote.Platform;

namespace Wiremote.Tests;

/// <summary>Real Windows calls that change nothing important. They run in CI.</summary>
public sealed class WindowsTests
{
    [Fact]
    public async Task The_clipboard_reads_writes_and_reports_changes()
    {
        using var c = new WindowsClipboard();
        int changes = 0;
        c.Changed += () => Interlocked.Increment(ref changes);
        c.Start();
        Assert.Null(c.WatchProblem);
        const string text = "árvíztűrő 😀\r\n\ttwo \"lines\"";
        await c.WriteTextAsync(text, default);
        await TestServer.Until(() => Volatile.Read(ref changes) > 0);
        Assert.Equal(new ClipboardContent(ClipboardKind.Text, text), await c.ReadTextAsync(1000, default));
        Assert.Equal(ClipboardKind.TooLarge, (await c.ReadTextAsync(5, default)).Kind);
        string large = string.Concat(Enumerable.Repeat("0123456789", 90_000));
        await c.WriteTextAsync(large, default);
        Assert.Equal(large, (await c.ReadTextAsync(1_000_000, default)).Text);
    }

    [Theory]
    [InlineData("enter", 0x0D, false)]
    [InlineData("left", 0x25, true)]
    [InlineData("f1", 0x70, false)]
    [InlineData("f12", 0x7B, false)]
    [InlineData("a", 0x41, false)]
    [InlineData("9", 0x39, false)]
    public void Keys_have_the_right_codes(string key, int vk, bool extended) => Assert.Equal(((ushort)vk, extended), WindowsInput.Lookup(key));

    [Fact]
    public void Every_allowed_key_has_a_code()
    {
        foreach (var key in Keys.All) Assert.NotEqual(0, WindowsInput.Lookup(key).Vk);
    }

    [Fact]
    public void Starting_and_reading_the_system_does_not_fail()
    {
        // CI machines have no sound card and no real monitor, so only the calls themselves are checked.
        using var s = NativePlatform.Create();
        s.Audio.Start();
        s.Audio.GetVolume();
        s.Audio.GetDevices();
        s.Audio.GetSessions();
        s.Brightness.Start();
        s.Brightness.Get();
        s.Displays.Get();
        Assert.True(Path.IsPathRooted(NativePlatform.DownloadsDir()));
    }

    [Fact]
    public void The_program_runs_inside_a_job_and_keeps_its_arguments_and_exit_code()
    {
        string[] args = ["a b", "", "\"quoted\"", "back\\slash\\", "%PATH%", "& echo x"];
        var info = NativePlatform.CreateLauncher().Tracked("x", Path.Combine(AppContext.BaseDirectory, "Wiremote.TestHost.exe"), ["show-args", .. args], null);
        info.RedirectStandardOutput = true;
        using var p = Process.Start(info)!;
        Assert.Equal(args.Select(a => $"[{a}]"), p.StandardOutput.ReadToEnd().Split("\r\n", StringSplitOptions.RemoveEmptyEntries));
        p.WaitForExit();
        Assert.Equal(7, p.ExitCode);
    }
}
