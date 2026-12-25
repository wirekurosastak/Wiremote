using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Wiremote.Platform;

/// <summary>Monitors through kscreen-doctor on KDE and xrandr elsewhere.</summary>
internal sealed partial class LinuxDisplays : IDisplays
{
    private readonly Lock _gate = new();
    private IReadOnlyList<DisplayInfo> _cached = [];
    private long _fetchedAt = long.MinValue / 2;
    private bool _kscreen;

    [GeneratedRegex(@"^(\S+) (connected|disconnected) (primary )?(?:(\d+)x(\d+)\+(\d+)\+(\d+))?", RegexOptions.Multiline)]
    private static partial Regex XrandrLine();

    public IReadOnlyList<DisplayInfo> Get()
    {
        lock (_gate)
        {
            // Handlers ask several times in a row.
            if (Environment.TickCount64 - _fetchedAt < 500 || !LinuxSession.IsAvailable) return _cached;
            var list = LinuxSession.WaylandReady ? ParseKscreen(Tool.Run("kscreen-doctor", "-j")) : [];
            _kscreen = list.Count > 0;
            if (!_kscreen) list = ParseXrandr(Tool.Run("xrandr", "--query"));
            if (list.Count > 0)
            {
                _cached = list;
                _fetchedAt = Environment.TickCount64;
            }
            return _cached;
        }
    }

    internal static List<DisplayInfo> ParseKscreen(string? json)
    {
        var list = new List<DisplayInfo>();
        if (string.IsNullOrEmpty(json)) return list;
        try
        {
            using var doc = JsonDocument.Parse(json);
            foreach (var o in doc.RootElement.GetProperty("outputs").EnumerateArray())
            {
                string id = o.GetProperty("name").GetString() ?? "";
                if (id.Length == 0 || !o.GetProperty("connected").GetBoolean()) continue;
                int Part(string group, string name) => o.TryGetProperty(group, out var g) && g.TryGetProperty(name, out var v) ? (int)v.GetDouble() : 0;
                double scale = o.TryGetProperty("scale", out var s) && s.GetDouble() > 0 ? s.GetDouble() : 1;
                int w = Part("size", "width"), h = Part("size", "height");
                list.Add(new DisplayInfo
                {
                    Id = id, Name = w > 0 ? $"{id} ({w}x{h})" : id,
                    IsActive = o.GetProperty("enabled").GetBoolean(),
                    IsPrimary = o.TryGetProperty("priority", out var p) && p.GetInt32() == 1,
                    X = Part("pos", "x"), Y = Part("pos", "y"), Width = (int)Math.Ceiling(w / scale), Height = (int)Math.Ceiling(h / scale),
                });
            }
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            Log.Warn("DISPLAY", "kscreen-doctor gave an unexpected answer");
        }
        return list;
    }

    internal static List<DisplayInfo> ParseXrandr(string? text)
    {
        var list = new List<DisplayInfo>();
        foreach (Match m in XrandrLine().Matches(text ?? ""))
        {
            if (m.Groups[2].Value != "connected") continue;
            bool on = m.Groups[4].Success;
            int N(int g) => on ? int.Parse(m.Groups[g].Value, CultureInfo.InvariantCulture) : 0;
            string id = m.Groups[1].Value;
            list.Add(new DisplayInfo
            {
                Id = id, Name = on ? $"{id} ({N(4)}x{N(5)})" : id, IsActive = on, IsPrimary = m.Groups[3].Success,
                Width = N(4), Height = N(5), X = N(6), Y = N(7),
            });
        }
        return list;
    }

    private void Apply(IEnumerable<string> kscreen, IEnumerable<string> xrandr)
    {
        bool ok = _kscreen ? Tool.Run("kscreen-doctor", kscreen, 5000) != null : Tool.Run("xrandr", xrandr, 5000) != null;
        lock (_gate) _fetchedAt = long.MinValue / 2;
        if (!ok) throw new InvalidOperationException("the display tool failed");
    }

    public void SetActive(string id, bool active) =>
        Apply([$"output.{id}.{(active ? "enable" : "disable")}"], ["--output", id, active ? "--auto" : "--off"]);

    public void SetPrimary(string id) => Apply([$"output.{id}.priority.1"], ["--output", id, "--primary"]);

    public void SetMode(string mode)
    {
        var active = Get().Where(d => d.IsActive).OrderByDescending(d => d.IsPrimary).ToList();
        if (active.Count < 2) return;
        var places = Arrange(active, mode);
        Apply(places.Select(p => $"output.{p.Id}.position.{p.X},0"),
            places.SelectMany((p, i) => i == 0 ? ["--output", p.Id, "--pos", "0x0"]
                : mode == "clone" ? new[] { "--output", p.Id, "--same-as", places[0].Id } : ["--output", p.Id, "--right-of", places[i - 1].Id]));
    }

    /// <summary>Clone puts every monitor at 0,0. Extend places them side by side, using their real widths.</summary>
    internal static List<(string Id, int X)> Arrange(IEnumerable<DisplayInfo> active, string mode)
    {
        var result = new List<(string, int)>();
        int x = 0;
        foreach (var d in active)
        {
            result.Add((d.Id, x));
            if (mode != "clone") x += d.Width > 0 ? d.Width : 1920;
        }
        return result;
    }

    public void TurnOff()
    {
        Get();
        if ((_kscreen ? Tool.Run("kscreen-doctor", "--dpms", "off") : Tool.Run("xset", "dpms", "force", "off")) == null)
            throw new InvalidOperationException("the display tool failed");
    }
}
