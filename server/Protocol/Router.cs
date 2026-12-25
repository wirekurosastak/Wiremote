using Wiremote.Net;

namespace Wiremote.Protocol;

/// <summary>Input has its own lane, so a slow volume or display command never delays the touchpad.</summary>
public enum Lane { Input, General }

public sealed class Router
{
    private readonly Dictionary<string, (Lane Lane, Func<Connection, Message, Task> Handler)> _routes = [];

    public void On(string type, Func<Connection, Message, Task> handler, Lane lane = Lane.General) =>
        _routes.Add(type, (lane, handler));

    public void On(string type, Action<Connection, Message> handler, Lane lane = Lane.General) =>
        On(type, (c, m) => { handler(c, m); return Task.CompletedTask; }, lane);

    public bool TryGet(string type, out (Lane Lane, Func<Connection, Message, Task> Handler) route) =>
        _routes.TryGetValue(type, out route);

    internal IReadOnlyCollection<string> Types => _routes.Keys;
}
