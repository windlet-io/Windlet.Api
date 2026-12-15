using System.Text.RegularExpressions;
using Windlet.Services.Platform;

namespace Windlet.Services.Storage;

/// <summary>
/// A team's own object store (Windlet.Ui#288): an S3-compatible bucket the account names in its <c>storage.own_store</c> setting, its
/// orders' outputs written there by the team's own nodes with a key that only those machines hold. The platform keeps where it is, never
/// a key to it, and cannot read it.
/// </summary>
public sealed partial record OwnStore(string Endpoint, string Bucket, string Prefix, string Region)
{
    public const string Windlet = "windlet";
    public const string DefaultRegion = "us-east-1";
    public const int MostLength = 256;

    /// <summary>The setting's value, written one way only: the endpoint, the bucket, the prefix and the region.</summary>
    public string Url => $"{Endpoint}/{Bucket}{(Prefix.Length == 0 ? "" : "/" + Prefix)}?region={Region}";

    /// <summary>Where an order's output archive is written in the store.</summary>
    public string OutputKey(string order, string archive) => $"{(Prefix.Length == 0 ? "" : Prefix + "/")}orders/{order}/{archive}";

    /// <summary>The store a setting's value names, or the refusal naming Value; <c>windlet</c> is no store of the team's (null, null).</summary>
    public static (OwnStore? Store, string? Refusal) Parse(string? text)
    {
        var value = text?.Trim() ?? "";
        if (value == Windlet) return (null, null);
        const string Shape = "Value must be windlet (the platform's storage) or the team's own S3-compatible store as https://<endpoint>/<bucket>[/<prefix>]?region=<region> (Windlet.Ui#288)";
        if (value.Length is 0 or > MostLength) return (null, $"{Shape}, at most {MostLength} characters.");
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            return (null, $"{Shape}: it is not an https URL.");
        if (uri.UserInfo.Length > 0 || uri.Fragment.Length > 0)
            return (null, $"{Shape}: no user, password or fragment; the key to the store goes on the team's machines only, never here.");
        if (ImageRegistry.IsLocal(uri.Host))
            return (null, $"{Shape}: {uri.Host} is localhost or a loopback, private or link-local address; name the store by a public host.");
        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || !BucketName().IsMatch(segments[0]))
            return (null, $"{Shape}: the path's first part is the bucket, 3 to 63 of a-z 0-9 . - starting and ending with a letter or digit.");
        if (segments.Skip(1).Any(s => s is "." or ".." || !PrefixPart().IsMatch(s)))
            return (null, $"{Shape}: each part of the prefix after the bucket is 1 to 63 of A-Z a-z 0-9 . _ -, never . or ..");
        var region = DefaultRegion;
        foreach (var pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var (name, given) = pair.IndexOf('=') is var eq and >= 0 ? (pair[..eq], pair[(eq + 1)..]) : (pair, "");
            if (name != "region" || !RegionName().IsMatch(given)) return (null, $"{Shape}: the one query it takes is region, 1 to 32 of a-z 0-9 -.");
            region = given;
        }
        var endpoint = $"https://{uri.Host.ToLowerInvariant()}{(uri.IsDefaultPort ? "" : ":" + uri.Port)}";
        var store = new OwnStore(endpoint, segments[0], string.Join('/', segments.Skip(1)), region);
        return store.Url.Length > MostLength ? (null, $"{Shape}, at most {MostLength} characters written with its region.") : (store, null);
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9.-]{1,61}[a-z0-9]$")]
    private static partial Regex BucketName();

    [GeneratedRegex("^[A-Za-z0-9._-]{1,63}$")]
    private static partial Regex PrefixPart();

    [GeneratedRegex("^[a-z0-9-]{1,32}$")]
    private static partial Regex RegionName();
}
