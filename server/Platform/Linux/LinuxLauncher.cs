using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Wiremote.Platform;

/// <summary>
/// Runs each command in its own systemd scope, so that cancelling also reaches children that detached themselves.
/// Without a systemd user session, a process group is used instead.
/// </summary>
internal sealed class LinuxLauncher(bool? useSystemd = null) : IProcessLauncher
{
    private const int SigTerm = 15, SigKill = 9;

    [DllImport("libc", EntryPoint = "kill")]
    private static extern int Kill(int pid, int signal);

    private readonly Lazy<bool> _systemd = new(() => useSystemd ?? (Tool.Exists("systemd-run")
        && Tool.Run("systemctl", "--user", "show", "--property=Version") is { Length: > 0 }));

    /// <summary>Without a description of its own, systemd writes the whole command line into the journal.</summary>
    private static readonly string[] BasicOptions = ["--user", "--scope", "--quiet", "--collect", "--description=Wiremote command"];

    /// <summary>Since version 254 systemd-run replaces $NAME in arguments unless told not to; older versions never do.</summary>
    private static readonly Lazy<string[]> ScopeOptions = new(() => Tool.Run("systemd-run", "--help")?.Contains("--expand-environment") == true
        ? [.. BasicOptions, "--expand-environment=no"] : BasicOptions);

    private static string Unit(string runId) => $"wiremote-run-{runId}.scope";

    private static ProcessStartInfo Info(IEnumerable<string> command, string? cwd)
    {
        LinuxSession.Refresh();
        var all = command.ToList();
        return new ProcessStartInfo(all[0], all.Skip(1))
        {
            WorkingDirectory = cwd ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            UseShellExecute = false,
        };
    }

    public ProcessStartInfo Tracked(string runId, string program, IEnumerable<string> args, string? cwd)
    {
        program = Resolve(program, cwd);
        // systemd-run turns into the program itself, so the exit code and the pipes are the program's own.
        return Info(_systemd.Value
            ? ["systemd-run", .. ScopeOptions.Value, $"--unit={Unit(runId)}", "--", program, .. args]
            : ["setsid", "--", program, .. args], cwd);
    }

    /// <summary>Checks the program first: otherwise the helper starts fine and only the command fails.</summary>
    private static string Resolve(string program, string? cwd)
    {
        if (program.StartsWith("~/")) program = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), program[2..]);
        bool found = program.Contains('/') ? File.Exists(Path.Combine(cwd ?? "/", program)) : Tool.Exists(program);
        return found ? program : throw new FileNotFoundException("the program does not exist");
    }

    public ProcessStartInfo Shell(string runId, string commandLine) =>
        Tracked(runId, Tool.Exists("bash") ? "bash" : "sh", ["-c", commandLine], null);

    public void KillTree(string runId, Process process)
    {
        if (_systemd.Value)
        {
            // Fails harmlessly when everything has already ended.
            Tool.Run("systemctl", "--user", "kill", "--signal=SIGTERM", Unit(runId));
            for (int i = 0; i < 20 && IsActive(runId); i++) Thread.Sleep(100);
            if (IsActive(runId)) Tool.Run("systemctl", "--user", "kill", "--signal=SIGKILL", Unit(runId));
            return;
        }
        int group = -process.Id;
        if (Kill(group, SigTerm) != 0) return;
        for (int i = 0; i < 20 && Kill(group, 0) == 0; i++) Thread.Sleep(100);
        Kill(group, SigKill);
    }

    private static bool IsActive(string runId) => Tool.Run("systemctl", "--user", "is-active", Unit(runId))?.Trim() == "active";

    public void StartDetached(string program, IEnumerable<string> args, string? cwd)
    {
        program = Resolve(program, cwd);
        // A scope of its own also keeps the program alive when the Wiremote service restarts.
        var info = Info(_systemd.Value
            ? ["systemd-run", .. ScopeOptions.Value, "--", program, .. args]
            : ["setsid", "--fork", "--", program, .. args], cwd);
        info.RedirectStandardInput = info.RedirectStandardOutput = info.RedirectStandardError = true;
        var p = Process.Start(info)!;
        p.StandardInput.Close();
        // Drain the output so the program never blocks on it, and never log it.
        _ = p.StandardOutput.BaseStream.CopyToAsync(Stream.Null);
        _ = p.StandardError.BaseStream.CopyToAsync(Stream.Null);
        _ = p.WaitForExitAsync().ContinueWith(_ => p.Dispose(), TaskScheduler.Default);
    }

    public void OpenUrl(Uri url) => StartDetached("xdg-open", [url.AbsoluteUri], null);
}
