using System.Collections.Concurrent;
using Wiremote.Net;
using Wiremote.Platform;
using Wiremote.Protocol;

namespace Wiremote.Features;

public sealed class InputFeature(IInput input) : Feature
{
    private sealed class Session
    {
        public double X, Y, Scroll;
        public readonly HashSet<MouseButton> Held = [];
    }

    private readonly ConcurrentDictionary<Guid, Session> _sessions = new();

    public override void Connected(Connection connection) => _sessions[connection.Id] = new Session();

    /// <summary>A dropped connection must not leave a mouse button pressed.</summary>
    public override void Disconnected(Connection connection)
    {
        if (!_sessions.TryRemove(connection.Id, out var session)) return;
        lock (session)
        {
            foreach (var b in session.Held) input.SetButton(b, false);
            session.Held.Clear();
        }
    }

    private Session Of(Connection c) => _sessions.GetValueOrDefault(c.Id) ?? throw RequestException.Bad("not connected");

    private static MouseButton Button(Message m) => m.OneOf("button", ["left", "right", "middle"]) switch
    {
        "right" => MouseButton.Right,
        "middle" => MouseButton.Middle,
        _ => MouseButton.Left,
    };

    public Task TapAsync(string key) => TapAsync(key, []);

    private async Task TapAsync(string key, IReadOnlyList<string> modifiers)
    {
        var down = new Stack<string>();
        try
        {
            foreach (var k in modifiers.Append(key))
            {
                down.Push(k);
                input.SetKey(k, true);
            }
            await Task.Delay(20);
        }
        finally
        {
            while (down.TryPop(out var k)) input.SetKey(k, false);
        }
    }

    public override void Register(Router router)
    {
        router.On("mouse_move", (c, m) =>
        {
            double dx = m.Number("dx", -20000, 20000), dy = m.Number("dy", -20000, 20000);
            var s = Of(c);
            // Keep the fractions, or slow movements would be lost.
            s.X += dx;
            s.Y += dy;
            int x = (int)Math.Truncate(s.X), y = (int)Math.Truncate(s.Y);
            s.X -= x;
            s.Y -= y;
            if (x != 0 || y != 0) input.MoveMouse(x, y);
        }, Lane.Input);

        router.On("mouse_scroll", (c, m) =>
        {
            var s = Of(c);
            s.Scroll += m.Number("dy", -20000, 20000);
            int delta = (int)Math.Truncate(s.Scroll);
            s.Scroll -= delta;
            if (delta != 0) input.Scroll(delta);
        }, Lane.Input);

        router.On("mouse_down", (c, m) =>
        {
            var b = Button(m);
            var s = Of(c);
            lock (s)
            {
                // The connection may have ended while this waited in the queue.
                if (!_sessions.ContainsKey(c.Id)) return;
                if (s.Held.Add(b)) input.SetButton(b, true);
            }
        }, Lane.Input);

        router.On("mouse_up", (c, m) =>
        {
            var b = Button(m);
            var s = Of(c);
            lock (s)
            {
                if (s.Held.Remove(b)) input.SetButton(b, false);
            }
        }, Lane.Input);

        router.On("mouse_click", async (_, m) =>
        {
            var b = Button(m);
            input.SetButton(b, true);
            try { await Task.Delay(20); }
            finally { input.SetButton(b, false); }
        }, Lane.Input);

        router.On("type_text", (c, m) =>
        {
            int skipped = input.TypeText(m.Text("text", 10_000));
            if (skipped > 0) c.SendError(m.Id, "unsupported", $"{skipped} character(s) cannot be typed on this PC");
        }, Lane.Input);

        router.On("key_press", (_, m) =>
        {
            string key = m.OneOf("key", Keys.All);
            var mods = m.TextList("mods", 4, 10);
            if (mods.Distinct().Count() != mods.Count || mods.Any(x => !Keys.Modifiers.Contains(x) || x == key))
                throw RequestException.Bad("mods must be ctrl, alt, shift or super");
            return TapAsync(key, mods);
        }, Lane.Input);
    }
}
