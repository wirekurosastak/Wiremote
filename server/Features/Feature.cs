using Wiremote.Net;
using Wiremote.Protocol;
using Wiremote.Security;

namespace Wiremote.Features;

/// <summary>One group of commands, e.g. audio. The code here is shared; only the calls to the OS differ.</summary>
public abstract class Feature : IDisposable
{
    public abstract void Register(Router router);
    public virtual void Start(CancellationToken stopping) { }
    /// <summary>Facts for the welcome message, so the app can hide or explain what does not work here.</summary>
    public virtual IEnumerable<KeyValuePair<string, object>> Describe(Device device) => [];
    public virtual void Connected(Connection connection) { }
    public virtual void Disconnected(Connection connection) { }
    public virtual void Dispose() => GC.SuppressFinalize(this);

    /// <summary>Runs work that must not hold up a new connection, and logs what goes wrong.</summary>
    protected static void Background(string what, Action action) => Background(what, () => { action(); return Task.CompletedTask; });

    protected static void Background(string what, Func<Task> action) => _ = Task.Run(async () =>
    {
        try { await action(); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Log.Warn("SERVER", $"{what} failed: {ex.GetType().Name}: {ex.Message}"); }
    });
}

/// <summary>Collapses a burst of events into one call shortly after the first, plus one more if events keep coming.</summary>
public sealed class Debounce(TimeSpan delay, Func<Task> action)
{
    private int _state; // 0 idle, 1 scheduled, 2 running, 3 running and wanted again

    public void Trigger()
    {
        while (true)
        {
            int s = Volatile.Read(ref _state);
            if (s is 1 or 3) return;
            if (Interlocked.CompareExchange(ref _state, s == 0 ? 1 : 3, s) != s) continue;
            if (s == 0) _ = RunAsync();
            return;
        }
    }

    private async Task RunAsync()
    {
        while (true)
        {
            await Task.Delay(delay).ConfigureAwait(false);
            Volatile.Write(ref _state, 2);
            try { await action().ConfigureAwait(false); }
            catch (OperationCanceledException) { } // the server is stopping
            catch (Exception ex) { Log.Warn("SERVER", $"Update failed: {ex.GetType().Name}: {ex.Message}"); }
            if (Interlocked.CompareExchange(ref _state, 0, 2) == 2) return;
            Volatile.Write(ref _state, 1);
        }
    }
}

/// <summary>Broadcasts a state message only when it differs from the last one.</summary>
public sealed class StateBroadcaster
{
    private readonly Dictionary<string, byte[]> _last = [];
    private readonly Hub _hub;

    public StateBroadcaster(Hub hub)
    {
        _hub = hub;
        // A new device got its state directly, so what was last broadcast is no longer what everybody shows.
        hub.DeviceConnected += () => { lock (_last) _last.Clear(); };
    }

    public void Send(string key, object message)
    {
        byte[] data = Wire.Encode(message);
        lock (_last)
        {
            if (_last.TryGetValue(key, out var old) && old.AsSpan().SequenceEqual(data)) return;
            _last[key] = data;
        }
        foreach (var c in _hub.All) c.SendRaw(data);
    }
}
