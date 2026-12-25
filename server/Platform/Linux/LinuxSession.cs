using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace Wiremote.Platform;

/// <summary>
/// Finds the graphical session. With systemd linger the server starts at boot, before anyone has logged in, so the
/// display names only appear later and can change with every login.
/// </summary>
internal static class LinuxSession
{
    private static readonly Lock Gate = new();
    private static long _lastRefresh = long.MinValue / 2;

    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint GetEuid();

    [DllImport("libc", EntryPoint = "setenv")]
    private static extern int SetEnv([MarshalAs(UnmanagedType.LPUTF8Str)] string name, [MarshalAs(UnmanagedType.LPUTF8Str)] string value, int overwrite);

    public static bool IsRoot => GetEuid() == 0;
    public static string RuntimeDir => Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") ?? $"/run/user/{GetEuid()}";

    /// <summary>Path of the Wayland socket, or null when there is no Wayland session.</summary>
    public static string? WaylandSocket
    {
        get
        {
            Refresh();
            string? name = Environment.GetEnvironmentVariable("WAYLAND_DISPLAY");
            if (string.IsNullOrEmpty(name)) return null;
            string path = Path.Combine(RuntimeDir, name);
            return File.Exists(path) ? path : null;
        }
    }

    /// <summary>True when the compositor answers. Qt tools such as kscreen-doctor abort when it does not.</summary>
    public static bool WaylandReady => WaylandSocket is { } path && Accepts(path);

    /// <summary>A socket file can exist before anything listens on it, or be left over from an earlier session.</summary>
    internal static bool Accepts(string path)
    {
        try
        {
            using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            socket.Connect(new UnixDomainSocketEndPoint(path));
            return true;
        }
        catch (SocketException) { return false; }
    }

    public static bool IsAvailable => WaylandSocket != null || HasX11;

    private static bool HasX11 => Directory.Exists("/tmp/.X11-unix") && Directory.EnumerateFiles("/tmp/.X11-unix", "X*").Any();

    private static void Set(string name, string value)
    {
        // Native libraries read the C environment, which .NET keeps apart from its own.
        if (Environment.GetEnvironmentVariable(name) != value || name == "XDG_RUNTIME_DIR") SetEnv(name, value, 1);
        Environment.SetEnvironmentVariable(name, value);
    }

    public static void Refresh()
    {
        lock (Gate)
        {
            if (Environment.TickCount64 - _lastRefresh < 1000) return;
            _lastRefresh = Environment.TickCount64;
            try
            {
                string runtime = RuntimeDir;
                Set("XDG_RUNTIME_DIR", runtime);
                if (!Directory.Exists(runtime)) return;

                string? wayland = Environment.GetEnvironmentVariable("WAYLAND_DISPLAY");
                if (string.IsNullOrEmpty(wayland) || !File.Exists(Path.Combine(runtime, wayland)))
                {
                    string? found = Directory.EnumerateFiles(runtime, "wayland-*").Select(Path.GetFileName)
                        .Where(f => !f!.EndsWith(".lock")).Order(StringComparer.Ordinal).FirstOrDefault();
                    if (found != null) Set("WAYLAND_DISPLAY", found);
                }
                if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS")) && File.Exists(Path.Combine(runtime, "bus")))
                    Set("DBUS_SESSION_BUS_ADDRESS", $"unix:path={runtime}/bus");
                if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) && HasX11) Set("DISPLAY", ":0");

                string? auth = Directory.EnumerateFiles(runtime, "xauth_*").OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
                string home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".Xauthority");
                if (auth != null) Set("XAUTHORITY", auth);
                else if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("XAUTHORITY")) && File.Exists(home)) Set("XAUTHORITY", home);
                if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("QT_QPA_PLATFORM"))) Set("QT_QPA_PLATFORM", "wayland;xcb");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}

/// <summary>Runs system tools. Arguments are always passed as a list, never as one string.</summary>
internal static class Tool
{
    public static bool Exists(string name) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "/usr/bin:/bin").Split(':').Any(d => d.Length > 0 && File.Exists(Path.Combine(d, name)));

    /// <summary>The output, or null when the tool is missing, fails or takes too long.</summary>
    public static string? Run(string name, IEnumerable<string> args, int timeoutMs = 1500)
    {
        LinuxSession.Refresh();
        try
        {
            var info = new ProcessStartInfo(name, args) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            info.Environment["LC_ALL"] = "C.UTF-8";
            using var p = Process.Start(info)!;
            var output = p.StandardOutput.ReadToEndAsync();
            _ = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(timeoutMs) || !output.Wait(500))
            {
                try { p.Kill(true); } catch (InvalidOperationException) { }
                return null;
            }
            return p.ExitCode == 0 ? output.Result : null;
        }
        catch (System.ComponentModel.Win32Exception) { return null; }
    }

    public static string? Run(string name, params string[] args) => Run(name, args, 1500);
}
