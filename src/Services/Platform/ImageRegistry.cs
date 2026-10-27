using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Windlet.Services.Platform;

/// <summary>
/// An image reference, read as Windlet.Node's src/image.rs reads it (and Docker before it): whether it reads as one at all (a
/// registry, a path, a tag and a digest in Docker's grammar), and its registry. The first path component names a
/// registry only when it has a dot or a colon, is localhost, or has an uppercase letter; otherwise the registry is docker.io.
/// One named by localhost or by an address that is not public is local, and run-job refuses it: Docker pulls as root on the
/// host's network, so a local registry would reach the host's loopback or its LAN. The edge looks nothing up; the node resolves
/// a registry's name from its own network and refuses one that lands on a local address.
/// </summary>
public static class ImageRegistry
{
    public const int LongestName = 255;
    public const int LongestTag = 128;

    public static bool Readable(string reference)
    {
        var at = reference.IndexOf('@');
        var rest = at < 0 ? reference : reference[..at];
        var digest = at < 0 ? null : reference[(at + 1)..];
        var afterSlash = rest.LastIndexOf('/') + 1;
        var colon = rest[afterSlash..].LastIndexOf(':');
        var name = colon < 0 ? rest : rest[..(afterSlash + colon)];
        var tag = colon < 0 ? null : rest[(afterSlash + colon + 1)..];
        return Named(name) && (tag is null || Tagged(tag)) && (digest is null || Digested(digest));
    }

    private static bool Named(string name)
    {
        if (name.Length == 0 || Encoding.UTF8.GetByteCount(name) > LongestName) return false;
        var slash = name.IndexOf('/');
        var domain = slash >= 0 && Names(name[..slash]) ? name[..slash] : null;
        var path = domain is null ? name : name[(slash + 1)..];
        if (domain is null && path.Length == 64 && path.All(char.IsAsciiHexDigit)) return false;
        return (domain is null || Hosted(domain)) && path.Split('/').All(Component);
    }

    private static bool Hosted(string domain)
    {
        string? host, port;
        if (domain.StartsWith('['))
        {
            var close = domain.IndexOf(']');
            if (close < 0) return false;
            var address = domain[1..close];
            if (address.Length == 0 || !address.All(c => char.IsAsciiHexDigit(c) || c == ':')) return false;
            var after = domain[(close + 1)..];
            if (after.Length > 0 && after[0] != ':') return false;
            host = null;
            port = after.Length == 0 ? null : after[1..];
        }
        else
        {
            var colon = domain.IndexOf(':');
            host = colon < 0 ? domain : domain[..colon];
            port = colon < 0 ? null : domain[(colon + 1)..];
        }
        var portReads = port is null || (port.Length > 0 && port.All(char.IsAsciiDigit));
        var hostReads = host is null || host.Split('.').All(part =>
            part.Length > 0 && char.IsAsciiLetterOrDigit(part[0]) && char.IsAsciiLetterOrDigit(part[^1])
            && part.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'));
        return portReads && hostReads;
    }

    private static bool Component(string part)
    {
        static bool Lower(char c) => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c);
        if (part.Length == 0 || !Lower(part[0])) return false;
        var i = 0;
        while (i < part.Length)
        {
            var c = part[i++];
            if (Lower(c)) continue;
            switch (c)
            {
                case '.':
                    break;
                case '_':
                    if (i < part.Length && part[i] == '_') i++;
                    break;
                case '-':
                    while (i < part.Length && part[i] == '-') i++;
                    break;
                default:
                    return false;
            }
            if (i >= part.Length || !Lower(part[i])) return false;
        }
        return true;
    }

    private static bool Tagged(string tag)
    {
        static bool Word(char c) => char.IsAsciiLetterOrDigit(c) || c == '_';
        return tag.Length <= LongestTag && tag.Length > 0 && Word(tag[0]) && tag.All(c => Word(c) || c == '.' || c == '-');
    }

    private static bool Digested(string digest)
    {
        var colon = digest.IndexOf(':');
        if (colon < 0) return false;
        var algorithm = digest[..colon];
        var hex = digest[(colon + 1)..];
        var algorithmReads = algorithm.Split('+', '.', '-', '_').All(part =>
            part.Length > 0 && char.IsAsciiLetter(part[0]) && part.All(char.IsAsciiLetterOrDigit));
        return algorithmReads && hex.Length >= 32 && hex.All(char.IsAsciiHexDigit);
    }

    public static string Of(string reference)
    {
        var name = reference.Split('@')[0];
        var slash = name.IndexOf('/');
        return slash >= 0 && Names(name[..slash]) ? Canonical(name[..slash]) : "docker.io";
    }

    /// <summary>The repository a reference names on its registry: its path, without the registry, the tag or the digest.</summary>
    public static string Repository(string reference)
    {
        var name = reference.Split('@')[0];
        var slash = name.IndexOf('/');
        if (slash >= 0 && Names(name[..slash])) name = name[(slash + 1)..];
        var colon = name.LastIndexOf(':');
        return colon > name.LastIndexOf('/') ? name[..colon] : name;
    }

    private static bool Names(string first) =>
        first.IndexOfAny(['.', ':']) >= 0 || first == "localhost" || first.Any(char.IsAsciiLetterUpper);

    /// <summary>Whether a reference is on <paramref name="host"/>, the platform's own registry.</summary>
    public static bool IsOn(string reference, string host) => string.Equals(Of(reference), Canonical(host), StringComparison.Ordinal);

    /// <summary>Whether a reference's repository is under <paramref name="account"/>'s namespace, <c>&lt;account&gt;/&lt;repository&gt;</c>.</summary>
    public static bool IsInNamespace(string reference, string account)
    {
        var repository = Repository(reference);
        return repository.Length > account.Length + 1 && repository.StartsWith(account + "/", StringComparison.Ordinal);
    }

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
