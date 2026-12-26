using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Wiremote.Net;
using Wiremote.Platform;
using Wiremote.Protocol;
using Wiremote.Security;

namespace Wiremote.Features;

/// <summary>
/// Clipboard in both directions. Text is sent to a device only when it asked for it, and never back to the device it
/// came from. Pictures go over HTTPS requests of their own, and only when somebody taps a button.
/// </summary>
public sealed class ClipboardFeature : Feature
{
    private readonly IClipboard _clipboard;
    private readonly ServerConfig _config;
    private readonly Hub _hub;
    private readonly Debounce _onChange;
    private readonly SemaphoreSlim _gate = new(1, 1);
    /// <summary>Pictures are held in memory, so only one arrives at a time.</summary>
    private readonly SemaphoreSlim _imageUpload = new(1, 1);
    private static readonly TimeSpan ImageUploadLimit = TimeSpan.FromSeconds(60);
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
        [new("clipboard", new { problem = _clipboard.Problem, watchProblem = _clipboard.WatchProblem, maxBytes = _config.ClipboardMaxBytes, imageMaxBytes = _config.ClipboardImageMaxBytes })];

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
        CheckAvailable();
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
        CheckAvailable();
        bool images = m.Has("images") && m.Bool("images");
        await _gate.WaitAsync(_stopping);
        try
        {
            var content = await _clipboard.ReadTextAsync(_config.ClipboardMaxBytes, _stopping);
            if (content.Kind == ClipboardKind.Text) c.Send(new { type = "clipboard", id = m.Id, text = content.Text, auto = false });
            // The device fetches it with a request of its own.
            else if (content.Kind == ClipboardKind.Image && images) c.Send(new { type = "clipboard", id = m.Id, image = true, auto = false });
            else throw Refusal(content.Kind);
        }
        finally { _gate.Release(); }
    }

    private void CheckAvailable()
    {
        if (_clipboard.Problem is { } problem) throw new RequestException("unsupported", problem);
    }

    private static RequestException Refusal(ClipboardKind kind) => kind switch
    {
        ClipboardKind.Empty => RequestException.NotFound("the PC's clipboard is empty"),
        ClipboardKind.Sensitive => RequestException.NotAllowed("the PC's clipboard holds a password, so it is not sent"),
        ClipboardKind.TooLarge => new RequestException("too_large", "the PC's clipboard is too large"),
        _ => new RequestException("unsupported", "the PC's clipboard holds something that cannot be sent"),
    };

    public async Task SendImageAsync(HttpContext context)
    {
        CheckAvailable();
        ClipboardImage image;
        await _gate.WaitAsync(context.RequestAborted);
        try { image = await _clipboard.ReadImageAsync(_config.ClipboardImageMaxBytes, context.RequestAborted); }
        finally { _gate.Release(); }
        if (image.Kind != ClipboardKind.Image) throw Refusal(image.Kind);
        context.Response.ContentType = "image/png";
        context.Response.ContentLength = image.Png!.Length;
        context.Response.Headers.CacheControl = "no-store";
        await context.Response.Body.WriteAsync(image.Png, context.RequestAborted);
    }

    public async Task ReceiveImageAsync(HttpContext context, Device device)
    {
        CheckAvailable();
        if (context.Request.ContentLength is not > 0) throw RequestException.Bad("the length is missing");
        int length = (int)Math.Min(context.Request.ContentLength.Value, int.MaxValue);
        if (length > _config.ClipboardImageMaxBytes) throw new RequestException("too_large", "the picture is too large for the clipboard; send it as a file");
        if (!_imageUpload.Wait(0, CancellationToken.None)) throw new RequestException("busy", "another picture is on its way");
        try
        {
            context.Features.Get<IHttpMaxRequestBodySizeFeature>()!.MaxRequestBodySize = length;
            // What was stuck in a Wi-Fi gap must not land on the clipboard much later.
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, _stopping);
            stop.CancelAfter(ImageUploadLimit);
            using var body = new MemoryStream();
            await context.Request.Body.CopyToAsync(body, stop.Token);
            byte[] png = body.ToArray();
            if (!ClipboardImage.IsPng(png)) throw RequestException.Bad("this is not a PNG picture");
            await _gate.WaitAsync(stop.Token);
            try
            {
                // It may have been revoked while the picture was on its way.
                if (!_hub.IsOnline(device.Id)) throw RequestException.NotAllowed("this device is not connected");
                _currentHash = null;
                await _clipboard.WriteImageAsync(png, stop.Token);
            }
            finally { _gate.Release(); }
        }
        finally { _imageUpload.Release(); }
        await WiremoteServer.WriteJsonAsync(context, new { type = "done" });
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
