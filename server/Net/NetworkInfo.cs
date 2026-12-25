using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Wiremote.Net;

public static class NetworkInfo
{
    private static IEnumerable<NetworkInterface> RealInterfaces() => NetworkInterface.GetAllNetworkInterfaces()
        .Where(n => n.OperationalStatus == OperationalStatus.Up
            && n.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
            && !IsVirtual(n.Name))
        // The one with a gateway is the real network.
        .OrderByDescending(n => n.GetIPProperties().GatewayAddresses.Any(g => !g.Address.Equals(IPAddress.Any)));

    private static bool IsVirtual(string name) =>
        new[] { "docker", "podman", "veth", "br-", "virbr", "vmnet", "vEthernet", "tun", "tap", "wg" }
            .Any(p => name.StartsWith(p, StringComparison.OrdinalIgnoreCase));

    /// <summary>IPv4 addresses of this PC, the most likely one first.</summary>
    public static IReadOnlyList<IPAddress> LocalAddresses()
    {
        try
        {
            return [.. RealInterfaces()
                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Select(a => a.Address)
                .Where(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a))];
        }
        catch (NetworkInformationException) { return []; }
    }

    /// <summary>Hardware addresses for Wake-on-LAN.</summary>
    public static IReadOnlyList<string> MacAddresses()
    {
        try
        {
            return [.. RealInterfaces()
                .Select(n => n.GetPhysicalAddress().GetAddressBytes())
                .Where(b => b.Length == 6 && b.Any(x => x != 0))
                .Select(b => string.Join(':', b.Select(x => x.ToString("x2"))))
                .Distinct().Take(8)];
        }
        catch (NetworkInformationException) { return []; }
    }
}
