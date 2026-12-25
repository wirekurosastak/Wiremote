using System.Collections.Concurrent;
using System.Net;
using Microsoft.AspNetCore.Connections;

namespace Wiremote.Net;

/// <summary>Stops one address from using up all connections, before any TLS work is done for it.</summary>
internal sealed class ConnectionLimit(int perAddress)
{
    private readonly ConcurrentDictionary<IPAddress, int> _open = new();

    public ConnectionDelegate Wrap(ConnectionDelegate next) => async context =>
    {
        var address = (context.RemoteEndPoint as IPEndPoint)?.Address ?? IPAddress.None;
        int count = _open.AddOrUpdate(address, 1, (_, n) => n + 1);
        try
        {
            if (count > perAddress) context.Abort();
            else await next(context);
        }
        finally
        {
            if (_open.AddOrUpdate(address, 0, (_, n) => n - 1) <= 0) _open.TryRemove(new(address, 0));
        }
    };
}
