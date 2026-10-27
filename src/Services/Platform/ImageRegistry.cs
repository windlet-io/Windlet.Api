using System.Net;
using System.Net.Sockets;

namespace Windlet.Services.Platform;

/// <summary>
/// An image's registry, read as Windlet.Node's src/image.rs reads it (and Docker before it): the first path component names a
/// registry only when it has a dot or a colon, is localhost, or has an uppercase letter; otherwise the registry is docker.io.
/// One named by localhost or by an address that is not public is local, and run-job refuses it: Docker pulls as root on the
/// host's network, so a local registry would reach the host's loopback or its LAN. The edge looks nothing up; the node resolves
/// a registry's name from its own network and refuses one that lands on a local address.
/// </summary>
public static class ImageRegistry
{
    public static string Of(string reference)
    {
        var name = reference.Split('@')[0];
        var slash = name.IndexOf('/');
        return slash >= 0 && Names(name[..slash]) ? Canonical(name[..slash]) : "docker.io";
    }

    private static bool Names(string first) =>
        first.IndexOfAny(['.', ':']) >= 0 || first == "localhost" || first.Any(char.IsAsciiLetterUpper);

    private static string Canonical(string registry) => registry.ToLowerInvariant() switch
    {
        "index.docker.io" or "registry-1.docker.io" => "docker.io",
        var lower => lower
    };

    public static string Host(string registry)
    {
        if (registry.StartsWith('['))
        {
            var close = registry.IndexOf(']');
            return close < 0 ? registry[1..] : registry[1..close];
        }
        var colon = registry.LastIndexOf(':');
        return colon < 0 ? registry : registry[..colon];
    }

    public static bool IsLocal(string registry)
    {
        var host = Host(registry).ToLowerInvariant();
        return host == "localhost" || host.EndsWith(".localhost", StringComparison.Ordinal)
            || (IPAddress.TryParse(host, out var address) && !IsPublic(address));
    }

    public static bool IsPublic(IPAddress address) =>
        address.AddressFamily == AddressFamily.InterNetwork ? PublicV4(address.GetAddressBytes()) : PublicV6(address);

    private static bool PublicV4(byte[] b) =>
        !(b[0] == 0
          || b[0] == 127
          || b[0] == 10
          || (b[0] == 172 && b[1] >= 16 && b[1] < 32)
          || (b[0] == 192 && b[1] == 168)
          || (b[0] == 169 && b[1] == 254)
          || (b[0] == 100 && b[1] >= 64 && b[1] < 128)
          || (b[0] == 192 && b[1] == 0 && b[2] == 0)
          || b[0] >= 224);

    private static bool PublicV6(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) return PublicV4(address.MapToIPv4().GetAddressBytes());
        var b = address.GetAddressBytes();
        var embedded = b[12..];
        var nat64 = b[0] == 0 && b[1] == 0x64 && b[2] == 0xff && b[3] == 0x9b && b[4..12].All(x => x == 0);
        var compatible = b[..12].All(x => x == 0) && !IPAddress.IPv6Loopback.Equals(address) && !IPAddress.IPv6Any.Equals(address);
        if (nat64 || compatible) return PublicV4(embedded);
        return !(IPAddress.IPv6Any.Equals(address)
                 || IPAddress.IPv6Loopback.Equals(address)
                 || b[0] == 0xff
                 || (b[0] & 0xfe) == 0xfc
                 || (b[0] == 0xfe && (b[1] & 0xc0) == 0x80)
                 || (b[0] == 0xfe && (b[1] & 0xc0) == 0xc0));
    }
}
