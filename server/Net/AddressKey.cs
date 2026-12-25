using System.Net;
using System.Net.Sockets;

namespace Wiremote.Net;

/// <summary>What counts as one machine. With IPv6, a single machine can use a whole /64 network.</summary>
internal static class AddressKey
{
    public static IPAddress Of(IPAddress? address)
    {
        if (address == null) return IPAddress.None;
        if (address.IsIPv4MappedToIPv6) return address.MapToIPv4();
        if (address.AddressFamily != AddressFamily.InterNetworkV6 || IPAddress.IsLoopback(address)) return address;
        byte[] bytes = address.GetAddressBytes();
        bytes.AsSpan(8).Clear();
        return new IPAddress(bytes);
    }
}
