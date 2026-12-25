using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Wiremote.Security;

/// <summary>A paired phone or browser. Immutable; the store replaces it on change.</summary>
public sealed record Device
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    /// <summary>SHA-256 of the token, base64. The token itself is never stored.</summary>
    public required string TokenHash { get; init; }
    /// <summary>Random id of the app installation, so pairing again replaces the old entry.</summary>
    public string? Install { get; init; }
    public DateTimeOffset PairedAt { get; init; }
    public DateTimeOffset? LastSeen { get; init; }
    /// <summary>May run free-form commands. Only the CLI on the PC can change it.</summary>
    public bool AllowShell { get; init; }
}

public sealed class DeviceStore
{
    private readonly string _path;
    private readonly Lock _gate = new();
    private List<Device> _devices;

    /// <summary>Raised after a device was removed.</summary>
    public event Action<string>? Removed;
    /// <summary>Raised after a device was added or removed.</summary>
    public event Action? ListChanged;
    /// <summary>Raised after a device's permissions changed.</summary>
    public event Action<Device>? Changed;

    public DeviceStore(string path)
    {
        _path = path;
        try
        {
            _devices = File.Exists(path)
                ? JsonSerializer.Deserialize<List<Device>>(File.ReadAllBytes(path), ServerConfig.Json) ?? []
                : [];
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"{path} is damaged: {ex.Message}");
        }
    }

    public IReadOnlyList<Device> All
    {
        get { lock (_gate) return [.. _devices]; }
    }

    public Device? Find(string id)
    {
        lock (_gate) return _devices.Find(d => d.Id == id);
    }

    public (Device Device, string Token) Add(string name, string? install)
    {
        string token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var device = new Device
        {
            Id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4)),
            Name = name,
            Install = install,
            TokenHash = Convert.ToBase64String(Hash(token)),
            PairedAt = DateTimeOffset.UtcNow,
        };
        List<Device> replaced;
        lock (_gate)
        {
            replaced = install == null ? [] : _devices.FindAll(d => d.Install == install);
            Save([.. _devices.Except(replaced), device]);
        }
        foreach (var old in replaced) Removed?.Invoke(old.Id);
        ListChanged?.Invoke();
        return (device, token);
    }

    /// <summary>Null when the token belongs to no paired device.</summary>
    public Device? Authenticate(string? token)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 200) return null;
        byte[] hash = Hash(token);
        Device? match = null;
        lock (_gate)
        {
            foreach (var d in _devices)
                if (CryptographicOperations.FixedTimeEquals(hash, Convert.FromBase64String(d.TokenHash))) match = d;
        }
        return match;
    }

    public bool Remove(string id)
    {
        lock (_gate)
        {
            if (!_devices.Exists(d => d.Id == id)) return false;
            Save([.. _devices.Where(d => d.Id != id)]);
        }
        Removed?.Invoke(id);
        ListChanged?.Invoke();
        return true;
    }

    public Device? SetAllowShell(string id, bool allow)
    {
        var updated = Update(id, d => d with { AllowShell = allow });
        if (updated != null) Changed?.Invoke(updated);
        return updated;
    }

    public void Touch(string id) => Update(id, d => d with { LastSeen = DateTimeOffset.UtcNow });

    private Device? Update(string id, Func<Device, Device> change)
    {
        lock (_gate)
        {
            int i = _devices.FindIndex(d => d.Id == id);
            if (i < 0) return null;
            var copy = new List<Device>(_devices);
            copy[i] = change(copy[i]);
            Save(copy);
            return copy[i];
        }
    }

    /// <summary>Writes first, so memory never claims something the disk does not have.</summary>
    private void Save(List<Device> devices)
    {
        AppPaths.WritePrivate(_path, JsonSerializer.SerializeToUtf8Bytes(devices, ServerConfig.Json));
        _devices = devices;
    }

    private static byte[] Hash(string token) => SHA256.HashData(Encoding.UTF8.GetBytes(token));
}
