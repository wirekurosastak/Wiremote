using System.Diagnostics;

namespace Wiremote.Platform;

internal sealed class LinuxPower : IPower
{
    public void Execute(string action) => Start("systemctl", action switch
    {
        "shutdown" => ["poweroff"],
        "restart" => ["reboot"],
        "restart_bios" => ["reboot", "--firmware-setup"],
        "sleep" => ["suspend"],
        "hibernate" => ["hibernate"],
        _ => throw new ArgumentException("unknown power action"),
    });

    public void CancelScheduled() => Start("shutdown", ["-c"]);

    private static void Start(string tool, string[] args)
    {
        using var p = Process.Start(new ProcessStartInfo(tool, args) { UseShellExecute = false });
    }
}
