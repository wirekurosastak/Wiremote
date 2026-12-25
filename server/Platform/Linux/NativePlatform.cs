namespace Wiremote.Platform;

public static class NativePlatform
{
    /// <summary>Only used on Windows.</summary>
    internal const string ShimArgument = "__run-in-job";
    internal static int RunShim(string[] args) => throw new PlatformNotSupportedException();

    internal static IProcessLauncher CreateLauncher() => new LinuxLauncher();

    public static PlatformServices Create()
    {
        LinuxSession.Refresh();
        return new PlatformServices(new LinuxAudio(), new LinuxBrightness(), new LinuxMedia(), new LinuxDisplays(), new LinuxPower(),
            new LinuxInput(), new LinuxClipboard(), new LinuxLauncher(), new LinuxSystemInfo());
    }

    public static string DownloadsDir()
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        // The folder has a translated name on many systems, e.g. ~/Letöltések.
        string? dir = Tool.Run("xdg-user-dir", "DOWNLOAD")?.Trim();
        return Path.IsPathRooted(dir) && Path.TrimEndingDirectorySeparator(dir) != home ? dir : Path.Combine(home, "Downloads");
    }
}

internal sealed class LinuxSystemInfo : ISystemInfo
{
    public bool IsElevated => LinuxSession.IsRoot;
}
