namespace Wiremote.Platform;

public sealed record VolumeState(int Value, bool Muted);
public sealed record AudioDevice(string Id, string Name, bool IsDefault);
public sealed record AudioSession(long Id, string Name, int Volume, bool Muted);
public sealed record BrightnessState(bool Supported, int Value);
public sealed record NowPlaying(string Title, string Artist, bool IsPlaying, long? ArtVersion);
public sealed record Artwork(byte[] Bytes, string Mime, long Version);

public sealed class DisplayInfo
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public bool IsActive { get; set; }
    public bool IsPrimary { get; set; }
    public int X { get; set; }
    public int Y { get; set; }
    /// <summary>Size on the desktop, after scaling. 0 when unknown.</summary>
    public int Width { get; set; }
    public int Height { get; set; }
}

public interface IAudio : IDisposable
{
    /// <summary>Raised when volume, devices or sessions may have changed. Can fire often.</summary>
    event Action? Changed;
    void Start();
    VolumeState GetVolume();
    void SetVolume(int percent);
    void ToggleMute();
    IReadOnlyList<AudioDevice> GetDevices();
    void SetDevice(string id);
    IReadOnlyList<AudioSession> GetSessions();
    void SetSessionVolume(long id, int percent);
    void ToggleSessionMute(long id);
}

public interface IBrightness : IDisposable
{
    event Action? Changed;
    void Start();
    /// <summary>False while nobody is connected, so the PC does no pointless polling.</summary>
    void SetWatching(bool watching);
    BrightnessState Get();
    void Set(int percent);
}

public enum MediaAction { PlayPause, Next, Previous }

public interface IMedia : IDisposable
{
    event Action? Changed;
    void Start();
    /// <summary>False while nobody is connected, so the PC does no pointless polling.</summary>
    void SetWatching(bool watching);
    Task<NowPlaying?> GetAsync();
    Artwork? GetArtwork();
    /// <summary>False when no player took the command; the caller then falls back to keys.</summary>
    Task<bool> TryActAsync(MediaAction action);
    Task<bool> TrySeekAsync(int seconds);
}

public interface IDisplays
{
    IReadOnlyList<DisplayInfo> Get();
    void SetActive(string id, bool active);
    void SetPrimary(string id);
    void SetMode(string mode);
    void TurnOff();
}

public interface IPower
{
    /// <summary>Runs shutdown, restart, restart_bios, sleep or hibernate now.</summary>
    void Execute(string action);
    /// <summary>Cancels a shutdown that was scheduled outside Wiremote.</summary>
    void CancelScheduled();
}

public enum MouseButton { Left, Right, Middle }

public interface IInput : IDisposable
{
    void MoveMouse(int dx, int dy);
    /// <summary>Positive is up. 120 is one wheel notch.</summary>
    void Scroll(int delta);
    void SetButton(MouseButton button, bool down);
    /// <summary>Presses or releases a key from <see cref="Keys"/>.</summary>
    void SetKey(string key, bool down);
    /// <summary>Types text without touching the clipboard. Returns how many characters could not be typed.</summary>
    int TypeText(string text);
}

/// <summary>Text wins when there is both text and a picture, as with cells copied from a spreadsheet.</summary>
public enum ClipboardKind { Text, Image, Empty, Sensitive, Unsupported, TooLarge }
public sealed record ClipboardContent(ClipboardKind Kind, string? Text = null);
public sealed record ClipboardImage(ClipboardKind Kind, byte[]? Png = null)
{
    private static ReadOnlySpan<byte> Start => [0x89, (byte)'P', (byte)'N', (byte)'G', 13, 10, 26, 10, 0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R'];

    /// <summary>Signature, header and a size. Whoever pastes the picture decodes the rest.</summary>
    public static bool IsPng(ReadOnlySpan<byte> data) => data.Length > 33 && data.StartsWith(Start)
        && System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(data[16..]) > 0
        && System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(data[20..]) > 0;

    internal static ClipboardImage From(byte[] data) => IsPng(data) ? new(ClipboardKind.Image, data) : new(ClipboardKind.Unsupported);
}

public interface IClipboard : IDisposable
{
    /// <summary>Raised when the clipboard content changed.</summary>
    event Action? Changed;
    void Start();
    /// <summary>Null when changes can be watched, otherwise the reason why not.</summary>
    string? WatchProblem { get; }
    /// <summary>Raised when one of the two answers below changed, e.g. because somebody logged in.</summary>
    event Action? ProblemChanged;
    /// <summary>Null when the clipboard can be read and written, otherwise the reason why not.</summary>
    string? Problem { get; }
    Task<ClipboardContent> ReadTextAsync(int maxBytes, CancellationToken ct);
    Task WriteTextAsync(string text, CancellationToken ct);
    /// <summary>The picture as PNG, or the reason why there is none.</summary>
    Task<ClipboardImage> ReadImageAsync(int maxBytes, CancellationToken ct);
    Task WriteImageAsync(byte[] png, CancellationToken ct);
}

/// <summary>What is needed to start a program so that it and all its children can be stopped again.</summary>
public interface IProcessLauncher
{
    /// <summary>Builds the start info for a program whose whole process tree can be killed with <see cref="KillTree"/>.</summary>
    System.Diagnostics.ProcessStartInfo Tracked(string runId, string program, IEnumerable<string> args, string? cwd);
    System.Diagnostics.ProcessStartInfo Shell(string runId, string commandLine);
    void KillTree(string runId, System.Diagnostics.Process process);
    /// <summary>Starts a program that outlives the server and is not tracked.</summary>
    void StartDetached(string program, IEnumerable<string> args, string? cwd);
    /// <summary>Opens an http(s) link in the default browser. The caller has validated it.</summary>
    void OpenUrl(Uri url);
}

public interface ISystemInfo
{
    /// <summary>True when running as root or Administrator.</summary>
    bool IsElevated { get; }
}

public sealed record PlatformServices(
    IAudio Audio, IBrightness Brightness, IMedia Media, IDisplays Displays, IPower Power, IInput Input,
    IClipboard Clipboard, IProcessLauncher Launcher, ISystemInfo System) : IDisposable
{
    public void Dispose()
    {
        foreach (var d in new IDisposable[] { Audio, Brightness, Media, Input, Clipboard })
        {
            try { d.Dispose(); } catch (Exception ex) { Log.Warn("STOP", ex.Message); }
        }
    }
}
