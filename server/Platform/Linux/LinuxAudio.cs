using System.Diagnostics;
using System.Text.RegularExpressions;

namespace Wiremote.Platform;

/// <summary>PipeWire or PulseAudio through pactl.</summary>
internal sealed partial class LinuxAudio : IAudio
{
    private const string Default = "@DEFAULT_SINK@";
    private readonly CancellationTokenSource _stop = new();

    public event Action? Changed;

    [GeneratedRegex(@"/\s*(\d+)%")] private static partial Regex Percent();
    [GeneratedRegex(@"^\s*Name:\s*(\S+)", RegexOptions.Multiline)] private static partial Regex SinkName();
    [GeneratedRegex(@"^\s*Description:\s*(.+)$", RegexOptions.Multiline)] private static partial Regex Description();

    private static string Pactl(params string[] args) => Tool.Run("pactl", args) ?? "";

    private static int ReadPercent(string text, int fallback) =>
        Percent().Match(text) is { Success: true } m && int.TryParse(m.Groups[1].Value, out int v) ? Math.Clamp(v, 0, 100) : fallback;

    private static bool IsMuted(string text) => text.Contains("Mute: yes", StringComparison.OrdinalIgnoreCase);

    public VolumeState GetVolume() => new(ReadPercent(Pactl("get-sink-volume", Default), 50), IsMuted(Pactl("get-sink-mute", Default)));

    public void SetVolume(int percent)
    {
        Pactl("set-sink-volume", Default, $"{percent}%");
        Pactl("set-sink-mute", Default, percent == 0 ? "1" : "0");
    }

    public void ToggleMute() => Pactl("set-sink-mute", Default, "toggle");

    public IReadOnlyList<AudioSession> GetSessions() => ParseSessions(Pactl("list", "sink-inputs"));

    internal static List<AudioSession> ParseSessions(string raw)
    {
        var list = new List<AudioSession>();
        foreach (var block in raw.Split("Sink Input #", StringSplitOptions.RemoveEmptyEntries))
        {
            if (!uint.TryParse(block.Split('\n')[0].Trim(), out uint id)) continue;
            string? name = Property(block, "application.name") ?? Property(block, "media.name") ?? Property(block, "application.process.binary");
            list.Add(new AudioSession(id, name ?? $"Stream {id}", ReadPercent(block, 100), IsMuted(block)));
        }
        return list;
    }

    internal static string? Property(string block, string key)
    {
        var m = Regex.Match(block, $@"^\s*{Regex.Escape(key)}\s*=\s*""(.+)""\s*$", RegexOptions.Multiline);
        return m.Success ? m.Groups[1].Value : null;
    }

    public void SetSessionVolume(long id, int percent) => Pactl("set-sink-input-volume", id.ToString(), $"{percent}%");
    public void ToggleSessionMute(long id) => Pactl("set-sink-input-mute", id.ToString(), "toggle");

    public IReadOnlyList<AudioDevice> GetDevices()
    {
        string current = Pactl("get-default-sink").Trim();
        var list = new List<AudioDevice>();
        foreach (var block in Pactl("list", "sinks").Split("Sink #", StringSplitOptions.RemoveEmptyEntries))
        {
            if (SinkName().Match(block) is not { Success: true } name) continue;
            string id = name.Groups[1].Value;
            var description = Description().Match(block);
            list.Add(new AudioDevice(id, description.Success ? description.Groups[1].Value.Trim() : id, id == current));
        }
        return list;
    }

    public void SetDevice(string id)
    {
        Pactl("set-default-sink", id);
        // Programs that are already playing stay on the old device unless they are moved.
        foreach (var line in Pactl("list", "short", "sink-inputs").Split('\n', StringSplitOptions.RemoveEmptyEntries))
            if (uint.TryParse(line.Split('\t', ' ')[0], out uint stream)) Pactl("move-sink-input", stream.ToString(), id);
    }

    public void Start() => _ = Task.Run(async () =>
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                LinuxSession.Refresh();
                var info = new ProcessStartInfo("pactl", ["subscribe"]) { RedirectStandardOutput = true, RedirectStandardError = true };
                info.Environment["LC_ALL"] = "C.UTF-8";
                using var p = Process.Start(info)!;
                using var kill = _stop.Token.Register(() => { try { p.Kill(); } catch (InvalidOperationException) { } });
                _ = p.StandardError.ReadToEndAsync();
                Changed?.Invoke();
                while (await p.StandardOutput.ReadLineAsync(_stop.Token) is { } line)
                {
                    // Our own pactl calls create "client" events; reacting to them would never end.
                    if (line.Contains("sink") || line.Contains("server")) Changed?.Invoke();
                }
            }
            catch (System.ComponentModel.Win32Exception)
            {
                Log.Warn("AUDIO", "pactl is not installed, so volume control does not work");
                return;
            }
            catch (OperationCanceledException) { return; }
            // The sound server restarted, or is not up yet at boot.
            try { await Task.Delay(3000, _stop.Token); } catch (OperationCanceledException) { return; }
        }
    });

    public void Dispose() => _stop.Cancel();
}
