using System.Net;

namespace GamesDatabase.Api.Common;

/// <summary>Whether an unattended call really comes from this machine or its private network.</summary>
public static class LocalAutomationRequest
{
    private static readonly string[] Hosts = ["localhost", "127.0.0.1", "192.168.0.32"];
    private static readonly string[] OriginHeaders = ["X-Forwarded-For", "X-Real-IP", "CF-Connecting-IP"];

    public static bool IsLocal(HttpContext context)
    {
        // The Host header is chosen by the caller, so the address of the connection decides.
        if (!Hosts.Contains(context.Request.Host.Host, StringComparer.OrdinalIgnoreCase)) return false;
        if (context.Connection.RemoteIpAddress is not { } remote || !IsNear(remote)) return false;
        // A proxy on the private network may be passing on somebody from outside.
        return OriginHeaders.SelectMany(name => context.Request.Headers[name])
            .SelectMany(value => (value ?? string.Empty).Split(','))
            .All(value => IPAddress.TryParse(value.Trim(), out var origin) && IsNear(origin));
    }

    private static bool IsNear(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        return IPAddress.IsLoopback(address) || ExportMediaDestinationPolicy.IsPrivateNetwork(address);
    }
}
