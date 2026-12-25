using Wiremote.Net;
using Wiremote.Platform;
using Wiremote.Protocol;

namespace Wiremote.Features;

public sealed class DisplayFeature(IDisplays displays, Hub hub) : Feature
{
    public override void Connected(Connection connection) => Background("Displays", () => connection.Send(State()));

    private object State()
    {
        var all = displays.Get();
        return new { type = "displays", displays = all, mode = ModeOf(all) };
    }

    /// <summary>Clone when most active monitors show the same place on the desktop.</summary>
    internal static string ModeOf(IEnumerable<DisplayInfo> all)
    {
        var groups = all.Where(d => d.IsActive).GroupBy(d => (d.X, d.Y)).Select(g => g.Count()).ToList();
        return groups.Where(n => n > 1).Sum() > groups.Count(n => n == 1) ? "clone" : "extend";
    }

    /// <summary>Only ids the PC itself reported are ever passed on to a system tool.</summary>
    private DisplayInfo Known(Message m)
    {
        string id = m.Text("id", 512);
        return displays.Get().FirstOrDefault(d => d.Id == id) ?? throw RequestException.NotFound("this monitor is gone");
    }

    public override void Register(Router router)
    {
        router.On("get_displays", (c, _) => c.Send(State()));
        router.On("displays_off", (_, _) => displays.TurnOff());
        router.On("display_switch", (_, m) =>
        {
            displays.SetMode(m.OneOf("mode", ["extend", "clone"]));
            hub.Broadcast(State());
        });
        router.On("set_primary_display", (_, m) =>
        {
            var d = Known(m);
            if (!d.IsActive) throw RequestException.Bad("this monitor is off");
            displays.SetPrimary(d.Id);
            hub.Broadcast(State());
        });
        router.On("set_display", (_, m) =>
        {
            bool active = m.Bool("active");
            var d = Known(m);
            if (!active && d.IsActive && displays.Get().Count(x => x.IsActive) <= 1)
                throw RequestException.NotAllowed("the last active monitor cannot be turned off");
            displays.SetActive(d.Id, active);
            hub.Broadcast(State());
        });
    }
}
