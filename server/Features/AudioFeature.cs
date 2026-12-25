using Wiremote.Net;
using Wiremote.Platform;
using Wiremote.Protocol;

namespace Wiremote.Features;

public sealed class AudioFeature : Feature
{
    private readonly IAudio _audio;
    private readonly StateBroadcaster _state;
    private readonly Debounce _refresh;

    public AudioFeature(IAudio audio, Hub hub)
    {
        _audio = audio;
        _state = new StateBroadcaster(hub);
        _refresh = new Debounce(TimeSpan.FromMilliseconds(40), () =>
        {
            if (hub.All.Count > 0) SendAll(_state.Send);
            return Task.CompletedTask;
        });
        _audio.Changed += _refresh.Trigger;
    }

    public override void Start(CancellationToken stopping) => Background("Audio", _audio.Start);

    public override void Connected(Connection connection) =>
        Background("Audio", () => SendAll((_, message) => connection.Send(message)));

    private void SendAll(Action<string, object> send)
    {
        send("volume", Volume());
        send("sessions", Sessions());
        send("devices", Devices());
    }

    private object Volume()
    {
        var v = _audio.GetVolume();
        return new { type = "volume", value = v.Value, muted = v.Muted };
    }

    private object Sessions() => new { type = "sessions", sessions = _audio.GetSessions() };
    private object Devices() => new { type = "devices", devices = _audio.GetDevices() };

    private void Change(int delta)
    {
        _audio.SetVolume(Math.Clamp(_audio.GetVolume().Value + delta, 0, 100));
        _refresh.Trigger();
    }

    private long KnownSession(Message m)
    {
        long id = m.Long("id", 0, uint.MaxValue);
        return _audio.GetSessions().Any(s => s.Id == id) ? id : throw RequestException.NotFound("this app is no longer playing");
    }

    public override void Register(Router router)
    {
        router.On("volume_up", (_, _) => Change(5));
        router.On("volume_down", (_, _) => Change(-5));
        router.On("set_volume", (_, m) => { _audio.SetVolume(m.Int("value", 0, 100)); _refresh.Trigger(); });
        router.On("mute", (_, _) => { _audio.ToggleMute(); _refresh.Trigger(); });
        router.On("get_sessions", (c, _) => c.Send(Sessions()));
        router.On("get_devices", (c, _) => c.Send(Devices()));
        router.On("set_session_volume", (_, m) =>
        {
            int value = m.Int("value", 0, 100);
            _audio.SetSessionVolume(KnownSession(m), value);
            _refresh.Trigger();
        });
        router.On("session_mute", (_, m) => { _audio.ToggleSessionMute(KnownSession(m)); _refresh.Trigger(); });
        router.On("set_device", (_, m) =>
        {
            string id = m.Text("id", 512);
            if (!_audio.GetDevices().Any(d => d.Id == id)) throw RequestException.NotFound("this audio device is gone");
            _audio.SetDevice(id);
            _refresh.Trigger();
        });
    }
}
