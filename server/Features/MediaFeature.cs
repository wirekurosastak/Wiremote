using Wiremote.Net;
using Wiremote.Platform;
using Wiremote.Protocol;

namespace Wiremote.Features;

public sealed class MediaFeature : Feature
{
    private readonly IMedia _media;
    private readonly InputFeature _input;
    private readonly Debounce _refresh;
    private long _lastSeek;

    public MediaFeature(IMedia media, InputFeature input, Hub hub)
    {
        _media = media;
        _input = input;
        var state = new StateBroadcaster(hub);
        _refresh = new Debounce(TimeSpan.FromMilliseconds(100), async () =>
        {
            if (hub.All.Count > 0) state.Send("nowplaying", await StateAsync());
        });
        _media.Changed += _refresh.Trigger;
        hub.AnyoneConnectedChanged += _media.SetWatching;
    }

    public override void Start(CancellationToken stopping) => Background("Media", _media.Start);
    public override void Connected(Connection connection) => Background("Media", async () => connection.Send(await StateAsync()));

    private async Task<object> StateAsync()
    {
        var np = await _media.GetAsync();
        return np == null
            ? new { type = "nowplaying", playing = false }
            : new
            {
                type = "nowplaying",
                playing = true,
                title = np.Title,
                artist = np.Artist,
                status = np.IsPlaying ? "playing" : "paused",
                thumb = np.ArtVersion is { } v ? $"/api/thumbnail?v={v}" : null,
            };
    }

    private async Task ActAsync(MediaAction action)
    {
        if (!await _media.TryActAsync(action))
        {
            await _input.TapAsync(action switch
            {
                MediaAction.Next => "media_next",
                MediaAction.Previous => "media_previous",
                _ => "media_play_pause",
            });
        }
        await Task.Delay(200);
        _refresh.Trigger();
    }

    private async Task SeekAsync(int seconds)
    {
        // Holding the button repeats faster than players can follow.
        long now = Environment.TickCount64;
        if (now - Interlocked.Read(ref _lastSeek) < 300) return;
        Interlocked.Exchange(ref _lastSeek, now);
        if (await _media.TrySeekAsync(seconds)) return;
        for (int i = 0; i < 3; i++) await _input.TapAsync(seconds < 0 ? "left" : "right");
    }

    public override void Register(Router router)
    {
        router.On("media_play_pause", (_, _) => ActAsync(MediaAction.PlayPause));
        router.On("media_previous", (_, _) => ActAsync(MediaAction.Previous));
        router.On("media_next", (_, _) => ActAsync(MediaAction.Next));
        router.On("web_left", (_, _) => SeekAsync(-15));
        router.On("web_right", (_, _) => SeekAsync(15));
    }
}
