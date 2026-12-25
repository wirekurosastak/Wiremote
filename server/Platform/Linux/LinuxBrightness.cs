using System.Text.Json;

namespace Wiremote.Platform;

/// <summary>Screen brightness through KDE, GNOME, kscreen-doctor or the kernel, whichever works here.</summary>
internal sealed class LinuxBrightness : IBrightness
{
    private enum Backend { None, Kde, Gnome, Kscreen, Sysfs }

    private static readonly string[] Kde = ["org.kde.Solid.PowerManagement", "/org/kde/Solid/PowerManagement/Actions/BrightnessControl",
        "org.kde.Solid.PowerManagement.Actions.BrightnessControl"];
    private static readonly string[] Gnome = ["org.gnome.SettingsDaemon.Power", "/org/gnome/SettingsDaemon/Power",
        "org.gnome.SettingsDaemon.Power.Screen", "Brightness"];

    private readonly Lock _gate = new();
    private readonly Lock _pollGate = new();
    private Backend _backend;
    private int _kdeMax = 10000;
    private string _output = "";
    private string _sysfs = "";
    private long _lastDetect = long.MinValue / 2;
    private Timer? _poll;
    private int _last = -1;

    public event Action? Changed;

    public void Start() { }

    public void SetWatching(bool watching)
    {
        lock (_pollGate)
        {
            _poll?.Dispose();
            _poll = watching ? new Timer(_ => Poll(), null, 2000, 2000) : null;
        }
    }

    private void Poll()
    {
        try
        {
            var b = Get();
            if (b.Supported && Interlocked.Exchange(ref _last, b.Value) != b.Value) Changed?.Invoke();
        }
        catch (Exception ex) { Log.Warn("BRIGHT", ex.Message); }
    }

    /// <summary>busctl prints an integer as "i 42".</summary>
    private static int? BusInt(params string[] args) =>
        Tool.Run("busctl", ["--user", .. args]) is { } s && s.StartsWith("i ") && int.TryParse(s[2..].Trim(), out int v) ? v : null;

    private void Detect()
    {
        // At boot the desktop is not there yet, so failures are tried again.
        if (_backend != Backend.None || Environment.TickCount64 - _lastDetect < 10_000) return;
        _lastDetect = Environment.TickCount64;
        if (BusInt(["call", .. Kde, "brightnessMax"]) is { } max and > 0)
        {
            _kdeMax = max;
            _backend = Backend.Kde;
        }
        else if (BusInt(["get-property", .. Gnome]) is >= 0) _backend = Backend.Gnome;
        else if (LinuxSession.WaylandReady && ParseKscreen(Tool.Run("kscreen-doctor", "-j"), null) is { } k)
        {
            _output = k.Output;
            _backend = Backend.Kscreen;
        }
        else if (Directory.Exists("/sys/class/backlight") && Directory.EnumerateDirectories("/sys/class/backlight").FirstOrDefault() is { } dir)
        {
            _sysfs = dir;
            _backend = Backend.Sysfs;
        }
        if (_backend != Backend.None) Log.Info("BRIGHT", $"Using {_backend}");
    }

    /// <summary>kscreen-doctor reports brightness as 0 to 1.</summary>
    internal static (string Output, int Percent)? ParseKscreen(string? json, string? output)
    {
        if (string.IsNullOrEmpty(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            foreach (var o in doc.RootElement.GetProperty("outputs").EnumerateArray())
            {
                string name = o.GetProperty("name").GetString() ?? "";
                if (output != null && name != output) continue;
                if (o.TryGetProperty("enabled", out var e) && e.ValueKind == JsonValueKind.False) continue;
                if (o.TryGetProperty("brightness", out var b) && b.ValueKind == JsonValueKind.Number)
                    return (name, Math.Clamp((int)Math.Round(b.GetDouble() * 100), 0, 100));
            }
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException) { }
        return null;
    }

    private static int? ReadInt(string path)
    {
        try { return int.TryParse(File.ReadAllText(path).Trim(), out int v) ? v : null; }
        catch (IOException) { return null; }
    }

    public BrightnessState Get()
    {
        lock (_gate)
        {
            Detect();
            int? percent = _backend switch
            {
                Backend.Kde => BusInt(["call", .. Kde, "brightness"]) is { } v ? (int)Math.Round(100.0 * v / _kdeMax) : null,
                Backend.Gnome => BusInt(["get-property", .. Gnome]),
                Backend.Kscreen => LinuxSession.WaylandReady ? ParseKscreen(Tool.Run("kscreen-doctor", "-j"), _output)?.Percent : null,
                Backend.Sysfs => ReadInt($"{_sysfs}/brightness") is { } cur && ReadInt($"{_sysfs}/max_brightness") is { } max and > 0 ? (int)Math.Round(100.0 * cur / max) : null,
                _ => null,
            };
            return percent is { } p ? new BrightnessState(true, Math.Clamp(p, 0, 100)) : new BrightnessState(false, 0);
        }
    }

    public void Set(int percent)
    {
        lock (_gate)
        {
            Detect();
            switch (_backend)
            {
                case Backend.Kde: Tool.Run("busctl", ["--user", "call", .. Kde, "setBrightness", "i", ((int)Math.Round(percent / 100.0 * _kdeMax)).ToString()]); break;
                case Backend.Gnome: Tool.Run("busctl", ["--user", "set-property", .. Gnome, "i", percent.ToString()]); break;
                case Backend.Kscreen: Tool.Run("kscreen-doctor", $"output.{_output}.brightness.{percent}"); break;
                case Backend.Sysfs: Tool.Run("brightnessctl", "set", $"{percent}%"); break;
            }
        }
    }

    public void Dispose() => SetWatching(false);
}
