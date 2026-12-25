using Wiremote.Net;
using Wiremote.Platform;
using Wiremote.Protocol;

namespace Wiremote.Features;

public sealed class BrightnessFeature : Feature
{
    private readonly IBrightness _brightness;

    public BrightnessFeature(IBrightness brightness, Hub hub)
    {
        _brightness = brightness;
        var state = new StateBroadcaster(hub);
        var refresh = new Debounce(TimeSpan.FromMilliseconds(100), () =>
        {
            if (hub.All.Count > 0) state.Send("brightness", State());
            return Task.CompletedTask;
        });
        _brightness.Changed += refresh.Trigger;
        hub.AnyoneConnectedChanged += _brightness.SetWatching;
    }

    private object State()
    {
        var b = _brightness.Get();
        return new { type = "brightness", supported = b.Supported, value = b.Value };
    }

    public override void Start(CancellationToken stopping) => Background("Brightness", _brightness.Start);
    public override void Connected(Connection connection) => Background("Brightness", () => connection.Send(State()));

    public override void Register(Router router)
    {
        router.On("get_brightness", (c, _) => c.Send(State()));
        router.On("set_brightness", (_, m) => _brightness.Set(m.Int("value", 0, 100)));
    }
}
