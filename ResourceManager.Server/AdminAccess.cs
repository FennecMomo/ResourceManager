using System.Net;
using ResourceManager.Core;

namespace ResourceManager.Server;

internal static class AdminAccess
{
    // Keep installations explicitly bound to loopback (e.g. behind Caddy) local by default.
    internal static bool DefaultFor(IPAddress apiAddress) =>
        apiAddress.Equals(IPAddress.Any) || apiAddress.Equals(IPAddress.IPv6Any) || IsLan(Normalize(apiAddress));

    private static IPAddress Normalize(IPAddress ip) => ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;
    private static bool IsLan(IPAddress ip) => WorkspaceProtocol.IsPrivateIPv4(ip) || ip.IsIPv6UniqueLocal;

    internal static bool Allows(HttpContext context, ServerRuntimeOptions options)
    {
        var connection = context.Connection;
        if (connection.LocalPort != options.AdminPort || connection.RemoteIpAddress is not { } remote ||
            connection.LocalIpAddress is not { } local) return false;

        // Use the socket endpoints, never a client-supplied forwarding header.
        remote = Normalize(remote);
        local = Normalize(local);
        var loopback = IPAddress.IsLoopback(local) && IPAddress.IsLoopback(remote);
        if (!loopback && !(options.AdminLan && IsLan(local) && IsLan(remote))) return false;

        var request = context.Request;
        var host = request.Host.Host.Trim('[', ']');
        if (!(IPAddress.TryParse(host, out var ip) && Normalize(ip).Equals(local) ||
              loopback && host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
              host.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase))) return false;
        return !request.Headers.TryGetValue("Origin", out var origin) ||
               origin == $"{request.Scheme}://{request.Host}";
    }
}
