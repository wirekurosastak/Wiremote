using System.Net;
using Microsoft.AspNetCore.Http;

namespace Wiremote.Net;

/// <summary>Rejects requests that a hostile web page could cause: foreign origins and DNS rebinding.</summary>
public sealed class RequestGuard(ServerConfig config)
{
    private readonly HashSet<string> _hosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "localhost", Dns.GetHostName(), Dns.GetHostName().Split('.')[0], Dns.GetHostName().Split('.')[0] + ".local",
    };

    /// <summary>
    /// The address must be an IP or this PC's own name. A page on evil.example whose DNS entry points at this PC
    /// would send "evil.example" here.
    /// </summary>
    public bool IsHostAllowed(HostString host) =>
        host.HasValue && (IPAddress.TryParse(host.Host.Trim('[', ']'), out _) || _hosts.Contains(host.Host)
            || config.AllowedHosts.Contains(host.Host, StringComparer.OrdinalIgnoreCase));

    /// <summary>Browsers always send Origin on WebSockets and uploads. Apps send none.</summary>
    public static bool IsOriginAllowed(HttpRequest request)
    {
        var origin = request.Headers.Origin;
        if (origin.Count == 0) return true;
        return origin.Count == 1 && string.Equals(origin[0], $"https://{request.Host.Value}", StringComparison.OrdinalIgnoreCase);
    }
}
