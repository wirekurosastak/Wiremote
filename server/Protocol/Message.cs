using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Wiremote.Protocol;

public static class Wire
{
    /// <summary>Raise this on every incompatible change. Server and app must match.</summary>
    public const int Version = 2;

    public const int MaxBytesBeforeLogin = 4 * 1024;

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static byte[] Encode(object message) => JsonSerializer.SerializeToUtf8Bytes(message, message.GetType(), Options);
}

/// <summary>A request that cannot be carried out. The text is sent to the device, so keep secrets out of it.</summary>
public sealed class RequestException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;

    public static RequestException Bad(string message) => new("bad_request", message);
    public static RequestException NotFound(string message) => new("not_found", message);
    public static RequestException NotAllowed(string message) => new("not_allowed", message);
}

/// <summary>One message from a device. Every getter checks type and range.</summary>
public sealed class Message
{
    private readonly JsonElement _root;
    public string Type { get; }
    public long? Id { get; }

    private Message(JsonElement root)
    {
        _root = root;
        Id = root.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number && id.TryGetInt64(out long n) ? n : null;
        Type = "";
        Type = Text("type", 64);
    }

    public static Message Parse(ReadOnlyMemory<byte> utf8)
    {
        try
        {
            using var doc = JsonDocument.Parse(utf8, new JsonDocumentOptions { MaxDepth = 8 });
            if (doc.RootElement.ValueKind != JsonValueKind.Object) throw RequestException.Bad("message must be an object");
            return new Message(doc.RootElement.Clone());
        }
        catch (JsonException)
        {
            throw RequestException.Bad("message is not valid JSON");
        }
    }

    public bool Has(string name) => _root.TryGetProperty(name, out var p) && p.ValueKind != JsonValueKind.Null;

    private JsonElement Get(string name) =>
        _root.TryGetProperty(name, out var p) ? p : throw RequestException.Bad($"{name} is missing");

    public long Long(string name, long min, long max)
    {
        var p = Get(name);
        if (p.ValueKind != JsonValueKind.Number || !p.TryGetInt64(out long v)) throw RequestException.Bad($"{name} must be a whole number");
        return v >= min && v <= max ? v : throw RequestException.Bad($"{name} must be {min} to {max}");
    }

    public int Int(string name, int min, int max) => (int)Long(name, min, max);

    public double Number(string name, double min, double max)
    {
        var p = Get(name);
        if (p.ValueKind != JsonValueKind.Number || !p.TryGetDouble(out double v) || !double.IsFinite(v)) throw RequestException.Bad($"{name} must be a number");
        return v >= min && v <= max ? v : throw RequestException.Bad($"{name} must be {min} to {max}");
    }

    public bool Bool(string name) => Get(name).ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => throw RequestException.Bad($"{name} must be true or false"),
    };

    /// <summary>Text of 1 to <paramref name="maxLength"/> characters.</summary>
    public string Text(string name, int maxLength)
    {
        var p = Get(name);
        if (p.ValueKind != JsonValueKind.String) throw RequestException.Bad($"{name} must be text");
        string s;
        try { s = p.GetString()!; }
        catch (InvalidOperationException) { throw RequestException.Bad($"{name} is not valid text"); }
        if (s.Length == 0) throw RequestException.Bad($"{name} is empty");
        if (s.Length > maxLength) throw new RequestException("too_large", $"{name} is too long");
        return s;
    }

    public string OneOf(string name, IEnumerable<string> allowed)
    {
        string s = Text(name, 64);
        return allowed.Contains(s) ? s : throw RequestException.Bad($"{name} is not a known value");
    }

    public IReadOnlyList<string> TextList(string name, int maxItems, int maxLength)
    {
        if (!Has(name)) return [];
        var p = Get(name);
        if (p.ValueKind != JsonValueKind.Array || p.GetArrayLength() > maxItems) throw RequestException.Bad($"{name} must be a short list");
        var result = new List<string>();
        foreach (var e in p.EnumerateArray())
        {
            string? s = e.ValueKind == JsonValueKind.String ? e.GetString() : null;
            if (string.IsNullOrEmpty(s) || s.Length > maxLength) throw RequestException.Bad($"{name} has a bad item");
            result.Add(s);
        }
        return result;
    }
}
