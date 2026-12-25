using System.Collections.Concurrent;
using System.Net;

namespace Wiremote.Security;

/// <summary>
/// Counts failed logins and pairings per address. It only ever slows down failures: valid tokens are checked first,
/// so nobody can lock a paired device out.
/// </summary>
public sealed class FailureLimiter(TimeProvider time)
{
    private const int Allowed = 10;
    private static readonly TimeSpan Period = TimeSpan.FromMinutes(1);

    private sealed record Entry(int Count, DateTimeOffset Start);
    private readonly ConcurrentDictionary<IPAddress, Entry> _entries = new();

    /// <summary>Records a failure. True when this address has failed too often and must wait.</summary>
    public bool Fail(IPAddress address)
    {
        address = Net.AddressKey.Of(address);
        var now = time.GetUtcNow();
        if (_entries.Count > 1000)
        {
            foreach (var e in _entries)
                if (now - e.Value.Start > Period) _entries.TryRemove(e);
        }
        var entry = _entries.AddOrUpdate(address, _ => new Entry(1, now),
            (_, e) => now - e.Start > Period ? new Entry(1, now) : e with { Count = e.Count + 1 });
        return entry.Count > Allowed;
    }

    public bool IsBlocked(IPAddress address) =>
        _entries.TryGetValue(Net.AddressKey.Of(address), out var e) && e.Count > Allowed && time.GetUtcNow() - e.Start <= Period;
}
