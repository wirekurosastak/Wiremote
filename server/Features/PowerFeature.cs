using Wiremote.Net;
using Wiremote.Platform;
using Wiremote.Protocol;

namespace Wiremote.Features;

public sealed class PowerFeature(IPower power, Hub hub, TimeProvider time) : Feature
{
    private static readonly string[] Actions = ["shutdown", "restart", "restart_bios", "sleep", "hibernate"];
    private const int MaxDelaySeconds = 30 * 24 * 3600;

    private readonly Lock _gate = new();
    private string? _action;
    private DateTimeOffset _due;
    private ITimer? _timer;
    private int _schedule;

    public override void Register(Router router) => router.On("power", (c, m) =>
    {
        string action = m.OneOf("action", [.. Actions, "cancel"]);
        int seconds = action == "cancel" || !m.Has("seconds") ? 0 : m.Int("seconds", 0, MaxDelaySeconds);
        Log.Info("POWER", $"\"{c.DeviceName}\": {action}{(seconds > 0 ? $" in {seconds} s" : "")}");
        Handle(action, seconds);
        c.Send(new { type = "done", id = m.Id });
    });

    private void Handle(string action, int seconds)
    {
        lock (_gate)
        {
            _timer?.Dispose();
            _timer = null;
            _action = null;
            int schedule = ++_schedule;
            if (action != "cancel" && seconds > 0)
            {
                _action = action;
                _due = time.GetUtcNow().AddSeconds(seconds);
                _timer = time.CreateTimer(_ => Fire(action, schedule), null, TimeSpan.FromSeconds(seconds), Timeout.InfiniteTimeSpan);
            }
            hub.Broadcast(State());
        }
        if (action == "cancel") power.CancelScheduled();
        else if (seconds == 0) power.Execute(action);
    }

    private void Fire(string action, int schedule)
    {
        lock (_gate)
        {
            // Cancelled or replaced while the timer was firing. The time is no proof: timers and the clock drift apart.
            if (schedule != _schedule || _action == null) return;
            bool overslept = time.GetUtcNow() - _due > TimeSpan.FromMinutes(1);
            _action = null;
            hub.Broadcast(State());
            if (overslept)
            {
                // The PC was suspended in between. Nobody expects "in one hour" to happen the next morning.
                Log.Warn("POWER", $"{action} is not carried out, because the PC was asleep when it was due");
                return;
            }
        }
        try { power.Execute(action); }
        catch (Exception ex) { Log.Error("POWER", $"{action} failed: {ex.Message}"); }
    }

    private object State()
    {
        int remaining = _action == null ? -1 : Math.Max(0, (int)(_due - time.GetUtcNow()).TotalSeconds);
        return new { type = "timer", remaining, action = _action ?? "cancelled" };
    }

    public override void Connected(Connection connection)
    {
        // Always sent: the app may still show a timer that ended while it was away.
        lock (_gate) connection.Send(State());
    }

    public override void Dispose()
    {
        lock (_gate) _timer?.Dispose();
        base.Dispose();
    }
}
