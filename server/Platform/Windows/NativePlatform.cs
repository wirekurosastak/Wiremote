using System.Runtime.InteropServices;
using System.Security.Principal;

namespace Wiremote.Platform;

public static class NativePlatform
{
    internal const string ShimArgument = "__run-in-job";
    internal static int RunShim(string[] args) => WindowsLauncher.RunShim(args);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    private static extern void SHGetKnownFolderPath(in Guid id, uint flags, IntPtr token, out IntPtr path);

    internal static IProcessLauncher CreateLauncher() => new WindowsLauncher();

    public static PlatformServices Create() => new(new WindowsAudio(), new WindowsBrightness(), new WindowsMedia(), new WindowsDisplays(),
        new WindowsPower(), new WindowsInput(), new WindowsClipboard(), new WindowsLauncher(), new WindowsSystemInfo());

    public static string DownloadsDir()
    {
        try
        {
            SHGetKnownFolderPath(new Guid("374DE290-123F-4565-9164-39C4925E467B"), 0, IntPtr.Zero, out IntPtr p);
            string dir = Marshal.PtrToStringUni(p)!;
            Marshal.FreeCoTaskMem(p);
            return dir;
        }
        catch (Exception ex) when (ex is COMException or IOException)
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        }
    }
}

internal sealed class WindowsSystemInfo : ISystemInfo
{
    public bool IsElevated
    {
        get
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
    }
}
