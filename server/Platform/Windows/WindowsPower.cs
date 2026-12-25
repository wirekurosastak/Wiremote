using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Wiremote.Platform;

internal sealed class WindowsPower : IPower
{
    [DllImport("PowrProf.dll", SetLastError = true)]
    private static extern bool SetSuspendState(bool hibernate, bool forceCritical, bool disableWakeEvent);

    public void Execute(string action)
    {
        switch (action)
        {
            case "shutdown": Shutdown("/s", "/f", "/t", "0"); break;
            case "restart": Shutdown("/r", "/f", "/t", "0"); break;
            case "restart_bios": Shutdown("/r", "/fw", "/f", "/t", "0"); break;
            case "sleep": SetSuspendState(false, false, false); break;
            case "hibernate": Shutdown("/h"); break;
            default: throw new ArgumentException("unknown power action");
        }
    }

    public void CancelScheduled() => Shutdown("/a");

    private static void Shutdown(params string[] args)
    {
        string tool = Path.Combine(Environment.SystemDirectory, "shutdown.exe");
        using var p = Process.Start(new ProcessStartInfo(tool, args) { CreateNoWindow = true, UseShellExecute = false });
    }
}
