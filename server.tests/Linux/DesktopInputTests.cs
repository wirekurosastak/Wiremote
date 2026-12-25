using System.Diagnostics;
using Wiremote.Platform;

namespace Wiremote.Tests;

/// <summary>
/// Real mouse, keyboard and clipboard access. Runs only inside tools/test-session.sh, a hidden KDE session that is cut
/// off from the desktop, and is skipped everywhere else.
/// </summary>
[Collection("desktop")]
public sealed class DesktopInputTests
{
    internal const string OnlyInside = "Runs only inside tools/test-session.sh";
    internal static bool Inside => Environment.GetEnvironmentVariable("WIREMOTE_TEST_SESSION") == "inner";

    /// <summary>A small GTK window that writes down everything it receives.</summary>
    internal sealed class Window : IDisposable
    {
        private readonly Process _p;
        public readonly List<string> Events = [];

        public Window(string backend)
        {
            var info = new ProcessStartInfo("python3", [Path.Combine(AppContext.BaseDirectory, "input_window.py")])
            {
                RedirectStandardOutput = true, RedirectStandardError = true,
            };
            info.Environment["GDK_BACKEND"] = backend;
            _p = Process.Start(info)!;
            _p.OutputDataReceived += (_, e) => { if (e.Data != null) lock (Events) Events.Add(e.Data); };
            _p.BeginOutputReadLine();
            _ = _p.StandardError.ReadToEndAsync();
        }

        public string All { get { lock (Events) return string.Join("\n", Events); } }
        public Task WaitForAsync(string text) => TestServer.Until(() => All.Contains(text), () => $"\"{text}\" did not arrive. Got:\n{All}", 4);

        public async Task RepeatUntilAsync(string text, Action action)
        {
            for (int i = 0; i < 10 && !All.Contains(text); i++)
            {
                action();
                await Task.Delay(100);
            }
            await WaitForAsync(text);
        }

        public void Dispose()
        {
            _p.Kill();
            _p.WaitForExit();
            _p.Dispose();
        }
    }

    [Theory]
    [InlineData("wayland", true)]
    [InlineData("x11", true)]
    [InlineData("wayland", false)]
    [InlineData("x11", false)]
    public async Task Mouse_and_keyboard_reach_the_window(string windowType, bool kwin)
    {
        Assert.SkipUnless(Inside, OnlyInside);
        using var input = new LinuxInput(kwin);
        Assert.Equal(kwin ? "kwin" : "xtest", input.Backend);
        using var w = new Window(windowType);
        await w.WaitForAsync("focus");

        // The very first movement may only wake up the input channel of Xwayland.
        await w.RepeatUntilAsync("motion", () => input.MoveMouse(7, 0));
        input.SetButton(MouseButton.Left, true);
        input.SetButton(MouseButton.Left, false);
        await w.WaitForAsync("button 1");
        input.SetButton(MouseButton.Right, true);
        input.SetButton(MouseButton.Right, false);
        await w.WaitForAsync("button 3");
        // X11 programs use the first event only to learn where the wheel stands.
        await w.RepeatUntilAsync("scroll down", () => input.Scroll(-120));
        await w.RepeatUntilAsync("scroll up", () => input.Scroll(120));

        foreach (var (key, name) in new[] { ("escape", "Escape"), ("tab", "Tab"), ("f5", "F5"), ("page_down", "Page_Down"), ("delete", "Delete"), ("up", "Up"), ("home", "Home") })
        {
            input.SetKey(key, true);
            input.SetKey(key, false);
            await w.WaitForAsync($"key {name} ");
        }
        input.SetKey("ctrl", true);
        input.SetKey("shift", true);
        input.SetKey("z", true);
        input.SetKey("z", false);
        input.SetKey("shift", false);
        input.SetKey("ctrl", false);
        await TestServer.Until(() => w.All.Contains("key Z ctrl") || w.All.Contains("key z ctrl"), () => w.All);
    }

    /// <summary>The session has a Hungarian layout, with characters on the Shift and the AltGr level.</summary>
    [Theory]
    [InlineData("wayland", true)]
    [InlineData("x11", true)]
    [InlineData("wayland", false)]
    [InlineData("x11", false)]
    public async Task Text_is_typed_without_the_clipboard(string windowType, bool kwin)
    {
        Assert.SkipUnless(Inside, OnlyInside);
        var before = Tool.Run("wl-paste", "--no-newline");
        using var input = new LinuxInput(kwin);
        using var w = new Window(windowType);
        await w.WaitForAsync("focus");
        const string text = "Hello, World! @#{}[]\\|~ árvíztűrő TÜKÖRFÚRÓGÉP €";
        // The last two are on no layout: they are reported, and nothing wrong is typed instead.
        Assert.Equal(2, input.TypeText(text + "日😀"));
        await w.WaitForAsync("text " + text);
        await Task.Delay(300);
        Assert.EndsWith("text " + text, w.All);
        Assert.Equal(before, Tool.Run("wl-paste", "--no-newline"));
    }
}
