using System.Runtime.Versioning;

namespace Wiremote;

/// <summary>Where Wiremote keeps its files. Everything is readable only by the current user.</summary>
public sealed class AppPaths
{
    public string Config { get; }
    public string Data { get; }
    public string State { get; }

    public AppPaths(string config, string data, string state)
    {
        Config = Path.GetFullPath(config);
        Data = Path.GetFullPath(data);
        State = Path.GetFullPath(state);
    }

    public string ConfigFile => Path.Combine(Config, "config.json");
    public string CommandsFile => Path.Combine(Config, "commands.json");
    public string CertificateFile => Path.Combine(Data, "certificate.pfx");
    public string DevicesFile => Path.Combine(Data, "devices.json");
    public string LockFile => Path.Combine(Data, "server.lock");
    public string SpoolDir => Path.Combine(Data, "spool");
    public string AuditFile => Path.Combine(State, "commands.log");

    /// <summary>Per-user standard folders. A given folder replaces the standard one (used by tests).</summary>
    public static AppPaths Resolve(string? configDir = null, string? dataDir = null)
    {
        if (OperatingSystem.IsWindows())
        {
            string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return new AppPaths(
                configDir ?? Path.Combine(roaming, "Wiremote"),
                dataDir ?? Path.Combine(local, "Wiremote"),
                dataDir ?? Path.Combine(local, "Wiremote"));
        }

        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string Xdg(string variable, string fallback)
        {
            // The XDG spec says relative paths must be ignored.
            string? v = Environment.GetEnvironmentVariable(variable);
            return Path.Combine(Path.IsPathRooted(v) ? v : Path.Combine(home, fallback), "wiremote");
        }
        return new AppPaths(
            configDir ?? Xdg("XDG_CONFIG_HOME", ".config"),
            dataDir ?? Xdg("XDG_DATA_HOME", ".local/share"),
            dataDir ?? Xdg("XDG_STATE_HOME", ".local/state"));
    }

    public void Create()
    {
        foreach (var dir in new[] { Config, Data, State, SpoolDir }) CreatePrivateDir(dir);
    }

    public static void CreatePrivateDir(string dir)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(dir);
            return;
        }
        Directory.CreateDirectory(dir, PrivateDir);
        File.SetUnixFileMode(dir, PrivateDir);
    }

    [UnsupportedOSPlatform("windows")]
    private const UnixFileMode PrivateDir = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    /// <summary>Opens a new file that only the current user can read, from the first byte on.</summary>
    public static FileStream CreatePrivateFile(string path, FileMode mode = FileMode.CreateNew, bool async = false)
    {
        var options = new FileStreamOptions
        {
            Mode = mode,
            Access = FileAccess.Write,
            Share = FileShare.Read,
            Options = async ? FileOptions.Asynchronous : FileOptions.None,
        };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return new FileStream(path, options);
    }

    /// <summary>Replaces a file in one step, so a crash never leaves half of it behind.</summary>
    public static void WritePrivate(string path, byte[] content)
    {
        string temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var f = CreatePrivateFile(temp))
            {
                f.Write(content);
                f.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(temp); } catch { }
            throw;
        }
    }
}
