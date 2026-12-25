using System.Collections.Concurrent;
using Wiremote.Protocol;

namespace Wiremote.Net;

/// <summary>The logged-in connections, at most one per device. Sockets that have not logged in never get in here.</summary>
public sealed class Hub
{
    private readonly ConcurrentDictionary<string, Connection> _byDevice = new();

    /// <summary>Raised when the first device connects or the last one leaves.</summary>
    public event Action<bool>? AnyoneConnectedChanged;

    /// <summary>Raised for every device that connects.</summary>
    public event Action? DeviceConnected;

    public IReadOnlyCollection<Connection> All => [.. _byDevice.Values];
    public bool IsOnline(string deviceId) => _byDevice.ContainsKey(deviceId);
    public Connection? Find(string deviceId) => _byDevice.GetValueOrDefault(deviceId);

    public void Add(Connection connection)
    {
        Connection? old = null;
        _byDevice.AddOrUpdate(connection.DeviceId, connection, (_, current) => { old = current; return connection; });
        old?.CloseWith(new { type = "denied", reason = "replaced" });
        DeviceConnected?.Invoke();
        AnyoneConnectedChanged?.Invoke(true);
    }

    public void Remove(Connection connection)
    {
        if (_byDevice.TryRemove(new(connection.DeviceId, connection)) && _byDevice.IsEmpty) AnyoneConnectedChanged?.Invoke(false);
    }

    public void Broadcast(object message)
    {
        if (_byDevice.IsEmpty) return;
        byte[] data = Wire.Encode(message);
        foreach (var c in _byDevice.Values) c.SendRaw(data);
    }

    public void SendTo(string deviceId, object message) => Find(deviceId)?.Send(message);

    public void Kick(string deviceId, string reason)
    {
        if (_byDevice.TryRemove(deviceId, out var c)) c.CloseWith(new { type = "denied", reason });
    }
}
