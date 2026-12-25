using System.Text;
using System.Text.RegularExpressions;

namespace Wiremote.Platform;

/// <summary>Media players through MPRIS, with the sound server's stream list as a fallback for the title.</summary>
internal sealed partial class LinuxMedia : IMedia
{
    private const int MaxArtBytes = 5_000_000;
    private const string PlayerPath = "/org/mpris/MediaPlayer2", PlayerInterface = "org.mpris.MediaPlayer2.Player";

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(3), MaxResponseContentBufferSize = MaxArtBytes };
    private static readonly string[] IgnoredApps = ["Wiremote", "libcanberra", "speech-dispatcher", "gsound"];

    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _reading = new(1, 1);
    private Artwork? _art;
    private string? _artUrl;
    private NowPlaying? _last;
    private Timer? _poll;

    public event Action? Changed;

    [GeneratedRegex(@"""(org\.mpris\.MediaPlayer2\.[A-Za-z0-9_.-]+)""")] private static partial Regex PlayerName();

    public void Start() { }

    public void SetWatching(bool watching)
    {
        lock (_gate)
        {
            if (!watching)
            {
                _poll?.Dispose();
                _poll = null;
                return;
            }
            _poll ??= new Timer(_ => _ = PollAsync(), null, 2000, 2000);
        }
    }

    private async Task PollAsync()
    {
        // Skip a round rather than queue up when the system is slow.
        if (_reading.CurrentCount == 0) return;
        try
        {
            var before = _last;
            if (await GetAsync() != before) Changed?.Invoke();
        }
        catch (Exception ex) { Log.Warn("MEDIA", ex.Message); }
    }

    private static string Bus(params string[] args) => Tool.Run("busctl", ["--user", .. args], 1000)?.Trim() ?? "";

    private static List<(string Name, bool Playing)> Players() =>
        [.. PlayerName().Matches(Bus("call", "org.freedesktop.DBus", "/org/freedesktop/DBus", "org.freedesktop.DBus", "ListNames"))
            .Select(m => m.Groups[1].Value)
            .Select(p => (p, Bus("get-property", p, PlayerPath, PlayerInterface, "PlaybackStatus").Contains("\"Playing\"")))
            .OrderByDescending(p => p.Item2)];

    private static string Metadata(string player) => Bus("get-property", player, PlayerPath, PlayerInterface, "Metadata");

    internal static string MetaText(string metadata, string key)
    {
        var m = Regex.Match(metadata, $@"""{Regex.Escape(key)}""\s+s\s+""((?:\\.|[^""\\])*)""");
        return m.Success ? DecodeBusctlString(m.Groups[1].Value).Trim() : "";
    }

    internal static string MetaList(string metadata, string key)
    {
        var m = Regex.Match(metadata, $@"""{Regex.Escape(key)}""\s+as\s+(\d+)\s+((?:""(?:\\.|[^""\\])*""\s*)+)");
        if (!m.Success) return MetaText(metadata, key);
        int count = int.TryParse(m.Groups[1].Value, out int n) ? n : 0;
        return string.Join(", ", Regex.Matches(m.Groups[2].Value, @"""((?:\\.|[^""\\])*)""").Take(count).Select(x => DecodeBusctlString(x.Groups[1].Value))).Trim();
    }

    public async Task<NowPlaying?> GetAsync()
    {
        await _reading.WaitAsync();
        try
        {
            NowPlaying? result = null;
            foreach (var (player, playing) in Players())
            {
                string meta = Metadata(player);
                string title = MetaText(meta, "xesam:title"), artist = MetaList(meta, "xesam:artist");
                if (title.Length == 0 && artist.Length == 0) continue;
                result = new NowPlaying(title, artist, playing, await LoadArtAsync(MetaText(meta, "mpris:artUrl")));
                break;
            }
            result ??= FromStreams(Tool.Run("pactl", "list", "sink-inputs") ?? "");
            if (result?.ArtVersion == null) SetArt(null, null);
            return _last = result;
        }
        finally { _reading.Release(); }
    }

    /// <summary>For players without MPRIS: what the sound server knows about the stream.</summary>
    internal static NowPlaying? FromStreams(string raw)
    {
        var found = new List<NowPlaying>();
        foreach (var block in raw.Split("Sink Input #", StringSplitOptions.RemoveEmptyEntries))
        {
            string app = LinuxAudio.Property(block, "application.name") ?? "";
            if (IgnoredApps.Contains(app, StringComparer.OrdinalIgnoreCase)) continue;
            string title = LinuxAudio.Property(block, "media.title") ?? LinuxAudio.Property(block, "media.name") ?? "";
            if (title.Contains('/')) title = Path.GetFileNameWithoutExtension(title);
            if (title.Length == 0 || title.StartsWith("Playback Stream", StringComparison.OrdinalIgnoreCase)) title = app;
            if (title.Length == 0) continue;
            bool corked = block.Contains("Corked: yes", StringComparison.OrdinalIgnoreCase) || LinuxAudio.Property(block, "pulse.corked") == "true";
            found.Add(new NowPlaying(title, LinuxAudio.Property(block, "media.artist") ?? app, !corked, null));
        }
        return found.Find(f => f.IsPlaying) ?? found.FirstOrDefault();
    }

    public Artwork? GetArtwork() { lock (_gate) return _art; }

    private long? SetArt(string? url, byte[]? bytes)
    {
        lock (_gate)
        {
            string? mime = bytes == null ? null : ImageType(bytes);
            _artUrl = url;
            if (mime == null) _art = null;
            else if (_art == null || !_art.Bytes.AsSpan().SequenceEqual(bytes)) _art = new Artwork(bytes!, mime, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            return _art?.Version;
        }
    }

    /// <summary>Only real images are ever served, whatever the player points at.</summary>
    internal static string? ImageType(ReadOnlySpan<byte> b) =>
        b.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]) ? "image/jpeg"
        : b.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47]) ? "image/png"
        : b.StartsWith("GIF8"u8) ? "image/gif"
        : b.Length > 12 && b.StartsWith("RIFF"u8) && b[8..].StartsWith("WEBP"u8) ? "image/webp" : null;

    private async Task<long?> LoadArtAsync(string url)
    {
        if (url.Length == 0) return SetArt(null, null);
        // Some players write every cover to the same file, so its date is part of what identifies it.
        string key = Uri.TryCreate(url, UriKind.Absolute, out var local) && local.IsFile ? $"{url} {File.GetLastWriteTimeUtc(local.LocalPath).Ticks}" : url;
        lock (_gate)
        {
            if (key == _artUrl) return _art?.Version;
        }
        try
        {
            byte[]? bytes = null;
            if (url.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                int comma = url.IndexOf(',');
                if (comma > 0 && url.Length < MaxArtBytes * 4 / 3) bytes = Convert.FromBase64String(url[(comma + 1)..]);
            }
            else if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
            {
                if (uri.IsFile)
                {
                    var file = new FileInfo(uri.LocalPath);
                    if (file.Exists && file.Length is > 0 and <= MaxArtBytes) bytes = await File.ReadAllBytesAsync(file.FullName);
                }
                else if (uri.Scheme is "http" or "https") bytes = await Http.GetByteArrayAsync(uri);
            }
            return SetArt(key, bytes);
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or TaskCanceledException or FormatException or UnauthorizedAccessException)
        {
            return SetArt(key, null);
        }
    }

    private static string? ActivePlayer() => Players() is { Count: > 0 } all
        ? all.FirstOrDefault(p => p.Playing || MetaText(Metadata(p.Name), "xesam:title").Length > 0, all[0]).Name : null;

    private static bool Call(params string[] args) => Tool.Run("busctl", ["--user", "call", .. args], 1000) != null;

    private static bool KdeShortcut(string name) =>
        Call("org.kde.kglobalaccel", "/component/mediacontrol", "org.kde.kglobalaccel.Component", "invokeShortcut", "s", name);

    public Task<bool> TryActAsync(MediaAction action) => Task.Run(() =>
        (ActivePlayer() is { } p && Call(p, PlayerPath, PlayerInterface, action.ToString()))
        || KdeShortcut(action switch { MediaAction.Next => "nextmedia", MediaAction.Previous => "previousmedia", _ => "playpausemedia" }));

    public Task<bool> TrySeekAsync(int seconds) => Task.Run(() =>
        // "--" keeps busctl from reading a negative number as an option.
        (ActivePlayer() is { } p && Tool.Run("busctl", ["--user", "call", "--", p, PlayerPath, PlayerInterface, "Seek", "x", (seconds * 1_000_000L).ToString()], 1000) != null)
        || KdeShortcut(seconds < 0 ? "seekbackwardmedia" : "seekforwardmedia"));

    /// <summary>Undoes busctl's escaping: \n, \", \\ and octal bytes such as \303\241.</summary>
    internal static string DecodeBusctlString(string s)
    {
        if (!s.Contains('\\')) return s;
        var input = Encoding.UTF8.GetBytes(s);
        var output = new List<byte>(input.Length);
        for (int i = 0; i < input.Length; i++)
        {
            if (input[i] != '\\' || i + 1 >= input.Length)
            {
                output.Add(input[i]);
                continue;
            }
            static bool Octal(byte b) => b is >= (byte)'0' and <= (byte)'7';
            if (i + 3 < input.Length && Octal(input[i + 1]) && Octal(input[i + 2]) && Octal(input[i + 3]))
            {
                output.Add((byte)((input[i + 1] - '0') << 6 | (input[i + 2] - '0') << 3 | (input[i + 3] - '0')));
                i += 3;
                continue;
            }
            output.Add(input[++i] switch { (byte)'n' => (byte)'\n', (byte)'r' => (byte)'\r', (byte)'t' => (byte)'\t', var other => other });
        }
        return Encoding.UTF8.GetString([.. output]);
    }

    public void Dispose() => SetWatching(false);
}
