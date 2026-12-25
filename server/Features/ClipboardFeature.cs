using System.Security.Cryptography;
using System.Text;
using Wiremote.Net;
using Wiremote.Platform;
using Wiremote.Protocol;
using Wiremote.Security;

namespace Wiremote.Features;

/// <summary>
/// Text clipboard in both directions. Content is sent to a device only when it asked for it, and never back to the
/// device it came from.
/// </summary>
public sealed class ClipboardFeature : Feature
{
    private readonly IClipboard _clipboard;
    private readonly ServerConfig _config;
    private readonly Hub _hub;
    private readonly Debounce _onChange;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private CancellationToken _stopping;

    /// <summary>Hash of the text last seen on the PC or written to it.</summary>
    private byte[]? _currentHash;

    /// <summary>What each device last sent or received, to catch it up after a reconnect.</summary>
    private readonly Dictionary<string, byte[]> _delivered = [];

    public ClipboardFeature(IClipboard clipboard, ServerConfig config, Hub hub)
    {
        _clipboard = clipboard;
        _config = config;
        _hub = hub;
        // Several quick copies become one update with the last content.
        _onChange = new Debounce(TimeSpan.FromMilliseconds(150), PushAsync);
        _clipboard.Changed += _onChange.Trigger;
    }

    public override void Start(CancellationToken stopping)
    {
        _stopping = stopping;
        Background("Clipboard", _clipboard.Start);
    }

    public override IEnumerable<KeyValuePair<string, object>> Describe(Device device) =>
        [new("clipboard", new { problem = _clipboard.Problem, watchProblem = _clipboard.WatchProblem, maxBytes = _config.ClipboardMaxBytes })];

    /// <summary>Line endings differ between systems, so they do not count as a change.</summary>
    private static byte[] Hash(string text) => SHA256.HashData(Encoding.UTF8.GetBytes(text.Replace("\r\n", "\n")));

    private static bool Same(byte[]? a, byte[] b) => a != null && a.AsSpan().SequenceEqual(b);

    private async Task PushAsync()
    {
        await _gate.WaitAsync(_stopping);
        try
        {
            var watchers = _hub.All.Where(c => c.WatchesClipboard).ToList();
            if (watchers.Count == 0)
            {
                // Nobody wants it, so do not even look at it.
                _currentHash = null;
                return;
            }
            var content = await _clipboard.ReadTextAsync(_config.ClipboardMaxBytes, _stopping);
            if (content.Kind != ClipboardKind.Text)
            {
                _currentHash = null;
                return;
            }
            byte[] hash = Hash(content.Text!);
            if (Same(_currentHash, hash)) return;
            _currentHash = hash;
            // The second check is for a device that set this text itself.
            foreach (var c in watchers.Where(c => !Same(_delivered.GetValueOrDefault(c.DeviceId), hash))) Deliver(c, content.Text!, hash);
        }
        finally { _gate.Release(); }
    }

    private void Deliver(Connection c, string text, byte[] hash)
    {
        _delivered[c.DeviceId] = hash;
        c.Send(new { type = "clipboard", text, auto = true });
    }

    /// <summary>
    /// Turns watching on. A device that watched before gets what changed while it was away; a new one starts from
    /// now, because old clipboard content is none of its business.
    /// </summary>
    private async Task WatchAsync(Connection c)
    {
        await _gate.WaitAsync(_stopping);
        try
        {
            c.WatchesClipboard = true;
            var content = await _clipboard.ReadTextAsync(_config.ClipboardMaxBytes, _stopping);
            if (content.Kind != ClipboardKind.Text) return;
            byte[] hash = Hash(content.Text!);
            bool known = _delivered.TryGetValue(c.DeviceId, out var last);
            if (known && !Same(last, hash)) Deliver(c, content.Text!, hash);
            else _delivered[c.DeviceId] = hash;
        }
        finally { _gate.Release(); }
    }

    private async Task SetAsync(Connection c, Message m)
    {
        if (_clipboard.Problem is { } problem) throw new RequestException("unsupported", problem);
        string text = m.Text("text", _config.ClipboardMaxBytes);
        if (Encoding.UTF8.GetByteCount(text) > _config.ClipboardMaxBytes) throw new RequestException("too_large", "the text is too long");
        await _gate.WaitAsync(_stopping);
        try
        {
            byte[] hash = Hash(text);
            _delivered[c.DeviceId] = hash;
            // Without change events, what we remember may be out of date.
            if (!Same(_currentHash, hash) || _clipboard.WatchProblem != null)
            {
                // Set before writing: the change event can arrive before the write returns.
                _currentHash = hash;
                try
                {
                    await _clipboard.WriteTextAsync(text, _stopping);
                    await WaitUntilVisibleAsync(hash);
                }
                catch
                {
                    _currentHash = null;
                    throw;
                }
                foreach (var other in _hub.All.Where(o => o.WatchesClipboard && o.DeviceId != c.DeviceId)) Deliver(other, text, hash);
            }
        }
        finally { _gate.Release(); }
        c.Send(new { type = "done", id = m.Id });
    }

    /// <summary>
    /// A write can take a moment to become visible. Until then, a waiting change event would read the old text and
    /// send it to the very device that just replaced it.
    /// </summary>
    private async Task WaitUntilVisibleAsync(byte[] hash)
    {
        for (int i = 0; i < 25; i++)
        {
            var content = await _clipboard.ReadTextAsync(_config.ClipboardMaxBytes, _stopping);
            if (content.Kind == ClipboardKind.Text && Same(hash, Hash(content.Text!))) return;
            await Task.Delay(20, _stopping);
        }
    }

    private async Task GetAsync(Connection c, Message m)
    {
        if (_clipboard.Problem is { } problem) throw new RequestException("unsupported", problem);
        await _gate.WaitAsync(_stopping);
        try
        {
            var content = await _clipboard.ReadTextAsync(_config.ClipboardMaxBytes, _stopping);
            switch (content.Kind)
            {
                case ClipboardKind.Text: c.Send(new { type = "clipboard", id = m.Id, text = content.Text, auto = false }); break;
                case ClipboardKind.Empty: throw RequestException.NotFound("the PC's clipboard is empty");
                case ClipboardKind.Sensitive: throw RequestException.NotAllowed("the PC's clipboard holds a password, so it is not sent");
                case ClipboardKind.TooLarge: throw new RequestException("too_large", "the PC's clipboard is too large");
                default: throw new RequestException("unsupported", "the PC's clipboard does not hold text");
            }
        }
        finally { _gate.Release(); }
    }

    public override void Register(Router router)
    {
        router.On("clipboard_set", SetAsync);
        router.On("clipboard_get", GetAsync);
        router.On("clipboard_watch", async (c, m) =>
        {
            if (!m.Bool("on"))
            {
                c.WatchesClipboard = false;
                return;
            }
            if (_clipboard.WatchProblem is { } problem) throw new RequestException("unsupported", problem);
            await WatchAsync(c);
        });
    }
}
