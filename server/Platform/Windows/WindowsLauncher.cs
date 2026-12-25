using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Wiremote.Platform;

/// <summary>
/// Runs each command inside a job object, so that nothing it starts can escape. .NET cannot start a process inside a
/// job, so a second copy of Wiremote puts itself into one and then starts the program. When that copy ends, for
/// whatever reason, Windows ends everything in the job.
/// </summary>
internal sealed class WindowsLauncher : IProcessLauncher
{
    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimits
    {
        public long PerProcessTime, PerJobTime;
        public uint LimitFlags;
        public nuint MinWorkingSet, MaxWorkingSet;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimits
    {
        public BasicLimits Basic;
        public ulong IoRead, IoWrite, IoOther, IoReadBytes, IoWriteBytes, IoOtherBytes;
        public nuint ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
    }

    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr CreateJobObjectW(IntPtr security, IntPtr name);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool SetInformationJobObject(IntPtr job, int infoClass, in ExtendedLimits info, int size);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    private const int ExtendedLimitInformation = 9;
    private const uint KillOnJobClose = 0x2000;

    internal static int RunShim(string[] args)
    {
        // The handle is never closed: closing it is what ends the job.
        IntPtr job = CreateJobObjectW(IntPtr.Zero, IntPtr.Zero);
        var limits = new ExtendedLimits { Basic = new BasicLimits { LimitFlags = KillOnJobClose } };
        if (job == IntPtr.Zero || !SetInformationJobObject(job, ExtendedLimitInformation, limits, Marshal.SizeOf<ExtendedLimits>())
            || !AssignProcessToJobObject(job, Process.GetCurrentProcess().Handle))
        {
            Console.Error.WriteLine($"Wiremote could not create a job object: {new Win32Exception().Message}");
            return 1;
        }
        // The first argument is a raw command line for cmd.exe, or empty. cmd has its own quoting rules.
        var info = args[0].Length > 0 ? new ProcessStartInfo(args[1]) { Arguments = args[0] } : new ProcessStartInfo(args[1], args[2..]);
        info.UseShellExecute = false;
        try
        {
            using var p = Process.Start(info)!;
            p.WaitForExit();
            return p.ExitCode;
        }
        catch (Win32Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    private static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    private static ProcessStartInfo Shim(string rawArguments, string program, IEnumerable<string> args, string? cwd)
    {
        // Under the test runner the running program is not Wiremote, but Wiremote.exe lies next to it.
        string self = Path.GetFileName(Environment.ProcessPath!).Equals("Wiremote.exe", StringComparison.OrdinalIgnoreCase)
            ? Environment.ProcessPath! : Path.Combine(AppContext.BaseDirectory, "Wiremote.exe");
        return new ProcessStartInfo(self, [NativePlatform.ShimArgument, rawArguments, program, .. args]) { WorkingDirectory = cwd ?? Home };
    }

    /// <summary>Finds the program first, so that a missing one is reported as such.</summary>
    private static string Resolve(string program, string? cwd)
    {
        var dirs = program.Contains('\\') || program.Contains('/') || program.Contains(':')
            ? [cwd ?? Home]
            : new[] { Environment.SystemDirectory }.Concat((Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries));
        foreach (var dir in dirs)
            foreach (var ext in new[] { "", ".exe", ".com", ".cmd", ".bat" })
                if (Path.Combine(dir, program + ext) is var path && File.Exists(path) && Path.HasExtension(path)) return Path.GetFullPath(path);
        throw new FileNotFoundException("the program does not exist");
    }

    public ProcessStartInfo Tracked(string runId, string program, IEnumerable<string> args, string? cwd) => Shim("", Resolve(program, cwd), args, cwd);

    public ProcessStartInfo Shell(string runId, string commandLine) =>
        // Code page 65001 is UTF-8. With /s, cmd removes exactly the outer quotes and leaves the rest alone.
        Shim($"/d /s /c \"chcp 65001>nul & {commandLine}\"", Path.Combine(Environment.SystemDirectory, "cmd.exe"), [], null);

    public void KillTree(string runId, Process process)
    {
        try { process.Kill(); }
        catch (InvalidOperationException) { } // already gone, and its job with it
        catch (Win32Exception ex) { Log.Warn("COMMAND", $"Stopping a command failed: {ex.Message}"); }
    }

    public void StartDetached(string program, IEnumerable<string> args, string? cwd)
    {
        using var p = Process.Start(new ProcessStartInfo(Resolve(program, cwd), args) { WorkingDirectory = cwd ?? Home, UseShellExecute = false });
    }

    public void OpenUrl(Uri url)
    {
        // The shell picks the default browser. Only http and https get here.
        using var p = Process.Start(new ProcessStartInfo(url.AbsoluteUri) { UseShellExecute = true });
    }
}
