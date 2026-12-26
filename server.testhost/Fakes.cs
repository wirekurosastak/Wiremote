using System.Diagnostics;
using Wiremote.Platform;

namespace Wiremote.TestHost;

/// <summary>Stands in for the operating system. It only records what it was asked to do.</summary>
public sealed class FakePlatform : IAudio, IBrightness, IMedia, IDisplays, IPower, IInput, IClipboard, ISystemInfo
{
    private readonly List<string> _calls = [];
    public event Action<string>? Called;

    public IReadOnlyList<string> Calls { get { lock (_calls) return [.. _calls]; } }
    public void ClearCalls() { lock (_calls) _calls.Clear(); }

    private void Record(string call)
    {
        lock (_calls) _calls.Add(call);
        Called?.Invoke(call);
    }

    /// <summary>All fakes, with a real launcher unless another one is given: it starts harmless programs only.</summary>
    public PlatformServices Services(IProcessLauncher? launcher = null, IInput? input = null, IClipboard? clipboard = null) =>
        new(this, this, this, this, this, input ?? this, clipboard ?? this, launcher ?? new FakeLauncher(Record, NativePlatform.CreateLauncher()), this);

    // Audio
    private event Action? AudioChanged;
    event Action? IAudio.Changed { add => AudioChanged += value; remove => AudioChanged -= value; }
    public VolumeState Volume = new(42, false);
    public List<AudioDevice> AudioDevices = [new("sink1", "Speakers", true), new("sink2", "Headset", false)];
    public List<AudioSession> Sessions = [new(7, "Music", 80, false)];
    void IAudio.Start() { }
    public VolumeState GetVolume() => Volume;
    public void SetVolume(int percent) { Volume = new(percent, percent == 0); Record($"volume {percent}"); }
    public void ToggleMute() { Volume = Volume with { Muted = !Volume.Muted }; Record("mute"); }
    public IReadOnlyList<AudioDevice> GetDevices() => AudioDevices;
    public void SetDevice(string id) { AudioDevices = [.. AudioDevices.Select(d => d with { IsDefault = d.Id == id })]; Record($"device {id}"); }
    public IReadOnlyList<AudioSession> GetSessions() => Sessions;
    public void SetSessionVolume(long id, int percent) => Record($"session {id} {percent}");
    public void ToggleSessionMute(long id) => Record($"session {id} mute");
    public void ChangeVolumeOnPc(int percent) { Volume = new(percent, false); AudioChanged?.Invoke(); }

    // Brightness
    private event Action? BrightnessChanged;
    event Action? IBrightness.Changed { add => BrightnessChanged += value; remove => BrightnessChanged -= value; }
    public int Brightness = 70;
    void IBrightness.Start() { }
    void IBrightness.SetWatching(bool watching) { }
    BrightnessState IBrightness.Get() => new(true, Brightness);
    void IBrightness.Set(int percent) { Brightness = percent; Record($"brightness {percent}"); BrightnessChanged?.Invoke(); }

    // Media
    private event Action? MediaChanged;
    event Action? IMedia.Changed { add => MediaChanged += value; remove => MediaChanged -= value; }
    public bool Watching;
    public bool HasPlayer = true;
    public NowPlaying? Playing = new("Song", "Band", true, 5);
    public Artwork? Art = new(Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg=="), "image/png", 5);
    void IMedia.Start() { }
    public void SetWatching(bool watching) => Watching = watching;
    Task<NowPlaying?> IMedia.GetAsync() => Task.FromResult(Playing);
    public Artwork? GetArtwork() => Art;
    public Task<bool> TryActAsync(MediaAction action) { Record($"media {action}"); return Task.FromResult(HasPlayer); }
    public Task<bool> TrySeekAsync(int seconds) { Record($"seek {seconds}"); return Task.FromResult(HasPlayer); }
    public void ChangeSong(string title) { Playing = new(title, "Band", true, null); MediaChanged?.Invoke(); }

    // Displays
    public List<DisplayInfo> Displays =
    [
        new() { Id = "DP-1", Name = "Main", IsActive = true, IsPrimary = true, Width = 2560, Height = 1440 },
        new() { Id = "HDMI-1", Name = "Side", IsActive = true, X = 2560, Width = 1920, Height = 1080 },
    ];
    IReadOnlyList<DisplayInfo> IDisplays.Get() => Displays;
    public void SetActive(string id, bool active) { Displays.Single(d => d.Id == id).IsActive = active; Record($"display {id} {(active ? "on" : "off")}"); }
    public void SetPrimary(string id) { foreach (var d in Displays) d.IsPrimary = d.Id == id; Record($"primary {id}"); }
    public void SetMode(string mode) => Record($"mode {mode}");
    public void TurnOff() => Record("displays off");

    // Power
    public void Execute(string action) => Record($"power {action}");
    public void CancelScheduled() => Record("power cancel");

    // Input
    public void MoveMouse(int dx, int dy) => Record($"move {dx} {dy}");
    void IInput.Scroll(int delta) => Record($"scroll {delta}");
    public void SetButton(MouseButton button, bool down) => Record($"{button} {(down ? "down" : "up")}");
    public void SetKey(string key, bool down) => Record($"{key} {(down ? "down" : "up")}");
    public int TypeText(string text) { Record($"type {text}"); return text.Count(c => c == '\u0007'); }

    // Clipboard
    private event Action? ClipboardChanged;
    event Action? IClipboard.Changed { add => ClipboardChanged += value; remove => ClipboardChanged -= value; }
    public ClipboardContent Content = new(ClipboardKind.Empty);
    public event Action? ProblemChanged;
    public string? ClipboardProblem;
    public void ChangeClipboardProblem(string? problem) { ClipboardProblem = problem; ProblemChanged?.Invoke(); }
    public string? ClipboardWatchProblem;
    public byte[]? Image;
    void IClipboard.Start() { }
    string? IClipboard.Problem => ClipboardProblem;
    string? IClipboard.WatchProblem => ClipboardWatchProblem ?? ClipboardProblem;
    Task<ClipboardContent> IClipboard.ReadTextAsync(int maxBytes, CancellationToken ct) => Task.FromResult(
        Content.Kind == ClipboardKind.Text && System.Text.Encoding.UTF8.GetByteCount(Content.Text!) > maxBytes ? new ClipboardContent(ClipboardKind.TooLarge) : Content);
    /// <summary>How long a write needs until others can see it, as on Wayland.</summary>
    public TimeSpan ClipboardWriteDelay;
    Task IClipboard.WriteTextAsync(string text, CancellationToken ct)
    {
        Record($"clipboard {text}");
        if (ClipboardWriteDelay == TimeSpan.Zero) Copy(text);
        else _ = Task.Delay(ClipboardWriteDelay, CancellationToken.None).ContinueWith(_ => Copy(text), TaskScheduler.Default);
        return Task.CompletedTask;
    }
    Task<ClipboardImage> IClipboard.ReadImageAsync(int maxBytes, CancellationToken ct) => Task.FromResult(
        Content.Kind != ClipboardKind.Image ? new ClipboardImage(Content.Kind == ClipboardKind.Text ? ClipboardKind.Unsupported : Content.Kind)
        : Image!.Length > maxBytes ? new ClipboardImage(ClipboardKind.TooLarge) : new ClipboardImage(ClipboardKind.Image, Image));
    Task IClipboard.WriteImageAsync(byte[] png, CancellationToken ct)
    {
        Record($"clipboard image {Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(png))}");
        CopyImage(png);
        return Task.CompletedTask;
    }
    public void CopyImage(byte[] png)
    {
        Image = png;
        Copy(new ClipboardContent(ClipboardKind.Image));
    }
    /// <summary>Like a program on the PC copying something.</summary>
    public void Copy(string text) => Copy(new ClipboardContent(ClipboardKind.Text, text));
    public void Copy(ClipboardContent content)
    {
        Content = content;
        if (ClipboardWatchProblem == null) ClipboardChanged?.Invoke();
    }

    // System
    public bool IsElevated { get; set; }

    public void Dispose() { }
}

/// <summary>Runs tracked commands for real, but only records links and detached programs.</summary>
internal sealed class FakeLauncher(Action<string> record, IProcessLauncher real) : IProcessLauncher
{
    public ProcessStartInfo Tracked(string runId, string program, IEnumerable<string> args, string? cwd) => real.Tracked(runId, program, args, cwd);
    public ProcessStartInfo Shell(string runId, string commandLine) => real.Shell(runId, commandLine);
    public void KillTree(string runId, Process process) => real.KillTree(runId, process);
    public void StartDetached(string program, IEnumerable<string> args, string? cwd) => record($"detached {program} {string.Join(' ', args)}");
    public void OpenUrl(Uri url) => record($"open {url.AbsoluteUri}");
}
