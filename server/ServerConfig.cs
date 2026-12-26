using System.Text.Json;

namespace Wiremote;

/// <summary>Settings from config.json. Every value has a default, so the file is optional.</summary>
public sealed class ServerConfig
{
    public int Port { get; set; } = 8765;
    /// <summary>Name shown on the phone. Defaults to the computer name.</summary>
    public string Name { get; set; } = Environment.MachineName;
    /// <summary>Extra host names the web UI may be opened with, e.g. from a home DNS server.</summary>
    public string[] AllowedHosts { get; set; } = [];
    /// <summary>Announce this PC on the local network, so the app can find it.</summary>
    public bool Discovery { get; set; } = true;
    public int ClipboardMaxBytes { get; set; } = 1024 * 1024;
    public int ClipboardImageMaxBytes { get; set; } = 32 * 1024 * 1024;
    /// <summary>Where received files go. Defaults to Downloads/Wiremote.</summary>
    public string? FilesDir { get; set; }
    public long MaxFileBytes { get; set; } = 10L * 1024 * 1024 * 1024;
    public int CommandTimeoutSeconds { get; set; } = 600;
    public int CommandMaxOutputBytes { get; set; } = 1024 * 1024;
    public int CommandMaxConcurrent { get; set; } = 4;

    /// <summary>Tests listen on the loopback address only.</summary>
    internal bool LoopbackOnly { get; set; }

    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        WriteIndented = true,
    };

    public static ServerConfig Load(string path)
    {
        if (!File.Exists(path)) return new ServerConfig();
        ServerConfig config;
        try
        {
            config = JsonSerializer.Deserialize<ServerConfig>(File.ReadAllText(path), Json) ?? new ServerConfig();
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"{path} is not valid: {ex.Message}");
        }
        config.Validate(path);
        return config;
    }

    private void Validate(string path)
    {
        void Check(bool ok, string message)
        {
            if (!ok) throw new InvalidDataException($"{path}: {message}");
        }
        Check(Port is >= 1 and <= 65535, "port must be 1 to 65535");
        Check(!string.IsNullOrWhiteSpace(Name) && Name.Length <= 100, "name must be 1 to 100 characters");
        Check(ClipboardMaxBytes is >= 1 and <= 2 * 1024 * 1024, "clipboardMaxBytes must be 1 to 2097152");
        Check(ClipboardImageMaxBytes is >= 1 and <= 128 * 1024 * 1024, "clipboardImageMaxBytes must be 1 to 134217728");
        Check(MaxFileBytes >= 1, "maxFileBytes must be positive");
        Check(CommandTimeoutSeconds is >= 1 and <= 86400, "commandTimeoutSeconds must be 1 to 86400");
        Check(CommandMaxOutputBytes is >= 1024 and <= 64 * 1024 * 1024, "commandMaxOutputBytes must be 1024 to 67108864");
        Check(CommandMaxConcurrent is >= 1 and <= 32, "commandMaxConcurrent must be 1 to 32");
        AllowedHosts ??= [];
    }

    public string ResolveFilesDir()
    {
        if (!string.IsNullOrWhiteSpace(FilesDir))
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string dir = FilesDir == "~" ? home : FilesDir.StartsWith("~/") ? Path.Combine(home, FilesDir[2..]) : FilesDir;
            return Path.GetFullPath(dir, home);
        }
        return Path.Combine(Platform.NativePlatform.DownloadsDir(), "Wiremote");
    }
}
