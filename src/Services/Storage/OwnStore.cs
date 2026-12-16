using System.Text.RegularExpressions;
using Windlet.Services.Platform;

namespace Windlet.Services.Storage;

/// <summary>
/// A team's own object store (Windlet.Ui#288), named in the account's <c>storage.own_store</c> setting by its kind and where it is: an
/// S3-compatible bucket (<c>s3</c>) or an Azure Blob container (<c>azure-blob</c>). Its orders' outputs are written there by the team's
/// own nodes with a key that only those machines hold. The platform keeps where it is, never a key to it, and cannot read it; both kinds
/// are the same to it, and only the node writes each its own way.
/// </summary>
public sealed partial record OwnStore(string Kind, string Endpoint, string Bucket, string Prefix, string Region)
{
    public const string Windlet = "windlet";
    public const string S3 = "s3";
    public const string AzureBlob = "azure-blob";
    public const string DefaultRegion = "us-east-1";
    public const int MostLength = 256;

    /// <summary>The setting's value, written one way only: the kind, the endpoint, the bucket or container, the prefix and, for S3, the region.</summary>
    public string Url => $"{Kind}:{Endpoint}/{Bucket}{(Prefix.Length == 0 ? "" : "/" + Prefix)}{(Kind == S3 ? $"?region={Region}" : "")}";

    /// <summary>Where an input read at /input/&lt;key&gt; is in the store: under its prefix, an earlier order's output at its own key.</summary>
    public string InputKey(string key) => $"{(Prefix.Length == 0 ? "" : Prefix + "/")}{key}";

    /// <summary>Where an order's output archive is written in the store.</summary>
    public string OutputKey(string order, string archive) => $"{(Prefix.Length == 0 ? "" : Prefix + "/")}orders/{order}/{archive}";

    /// <summary>Where the files an order's job moved into /land are written in the store, each under its name.</summary>
    public string LandedPrefix(string order) => $"{(Prefix.Length == 0 ? "" : Prefix + "/")}landed/{order}/";

    public string LandedKey(string order, string name) => LandedPrefix(order) + name;

    /// <summary>The most a landed file may be, since the node writes it in one request: one PUT on S3, one Put Blob on Azure.</summary>
    public long SingleMaxBytes => Kind == AzureBlob ? 5000L * 1024 * 1024 : 5L * 1024 * 1024 * 1024;

    /// <summary>The store a setting's value names, or the refusal naming Value; <c>windlet</c> is no store of the team's (null, null).</summary>
    public static (OwnStore? Store, string? Refusal) Parse(string? text)
    {
        var value = text?.Trim() ?? "";
        if (value == Windlet) return (null, null);
        const string Shape = "Value must be windlet (the platform's storage) or the team's own store, its kind first: s3:https://<endpoint>/<bucket>[/<prefix>]?region=<region> "
            + "or azure-blob:https://<account>.blob.core.windows.net/<container>[/<prefix>] (Windlet.Ui#288)";
        if (value.Length is 0 or > MostLength) return (null, $"{Shape}, at most {MostLength} characters.");
        var colon = value.IndexOf(':');
        var kind = colon > 0 ? value[..colon] : "";
        if (kind is not (S3 or AzureBlob)) return (null, $"{Shape}: it does not start with s3: or azure-blob:.");
        if (!Uri.TryCreate(value[(colon + 1)..], UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            return (null, $"{Shape}: it is not an https URL after its kind.");
        if (uri.UserInfo.Length > 0 || uri.Fragment.Length > 0)
            return (null, $"{Shape}: no user, password or fragment; the key to the store goes on the team's machines only, never here.");
        if (ImageRegistry.IsLocal(uri.Host))
            return (null, $"{Shape}: {uri.Host} is localhost or a loopback, private or link-local address; name the store by a public host.");
        var host = uri.Host.ToLowerInvariant();
        if (!HostName().IsMatch(host))
            return (null, $"{Shape}: the host is a name of a-z 0-9 - between dots, never an address in brackets or another letter.");
        if (kind == AzureBlob && !AccountName().IsMatch(host.Split('.')[0]))
            return (null, $"{Shape}: an azure-blob store's host starts with its storage account's name, 3 to 24 of a-z 0-9.");
        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (kind == S3 && (segments.Length == 0 || !BucketName().IsMatch(segments[0])))
            return (null, $"{Shape}: the path's first part is the bucket, 3 to 63 of a-z 0-9 . - starting and ending with a letter or digit.");
        if (kind == AzureBlob && (segments.Length == 0 || !ContainerName().IsMatch(segments[0]) || segments[0].Contains("--")))
            return (null, $"{Shape}: the path's first part is the container, 3 to 63 of a-z 0-9 - starting and ending with a letter or digit, no -- in it.");
        if (segments.Skip(1).Any(s => s is "." or ".." || !PrefixPart().IsMatch(s)))
            return (null, $"{Shape}: each part of the prefix after the bucket or container is 1 to 63 of A-Z a-z 0-9 . _ -, never . or ..");
        var region = "";
        if (kind == S3)
        {
            region = DefaultRegion;
            foreach (var pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var (name, given) = pair.IndexOf('=') is var eq and >= 0 ? (pair[..eq], pair[(eq + 1)..]) : (pair, "");
                if (name != "region" || !RegionName().IsMatch(given)) return (null, $"{Shape}: the one query an s3 store takes is region, 1 to 32 of a-z 0-9 -.");
                region = given;
            }
        }
        else if (uri.Query.Length > 0) return (null, $"{Shape}: an azure-blob store takes no query.");
        var endpoint = $"https://{host}{(uri.IsDefaultPort ? "" : ":" + uri.Port)}";
        var store = new OwnStore(kind, endpoint, segments[0], string.Join('/', segments.Skip(1)), region);
        return store.Url.Length > MostLength ? (null, $"{Shape}, at most {MostLength} characters written in full.") : (store, null);
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9.-]{1,61}[a-z0-9]$")]
    private static partial Regex BucketName();

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{1,61}[a-z0-9]$")]
    private static partial Regex ContainerName();

    [GeneratedRegex("^[a-z0-9]{3,24}$")]
    private static partial Regex AccountName();

    [GeneratedRegex("^[A-Za-z0-9._-]{1,63}$")]
    private static partial Regex PrefixPart();

    [GeneratedRegex("^[a-z0-9-]{1,32}$")]
    private static partial Regex RegionName();

    [GeneratedRegex(@"^[a-z0-9-]+(\.[a-z0-9-]+)*$")]
    private static partial Regex HostName();
}
