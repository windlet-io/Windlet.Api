using System.Text;
using System.Text.RegularExpressions;

namespace Windlet.Services.Storage;

public static partial class ObjectKeys
{
    public const int MaxBytes = 256;
    public const int MaxSegments = 32;
    public const string OrdersPrefix = "orders/";
    public const string ArchiveName = "output.tar.gz";
    /// <summary>A plain archive whose files the node says where each begins, so one is read by a byte range (Windlet.Ui#247).</summary>
    public const string PlainArchiveName = "output.tar";
    public const string LandedPrefix = "landed/";
    /// <summary>An order's results: a results.md at the root of its output, or one set beside the output with set-order-results (Windlet.Ui#271).</summary>
    public const string ResultsName = "results.md";
    public const int ResultsMaxBytes = 256 * 1024;
    public const int MaxLandedName = 200;

    [GeneratedRegex(@"^[A-Za-z0-9._\-/]+\z")]
    private static partial Regex Allowed();

    [GeneratedRegex(@"^orders/([0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})/\z")]
    private static partial Regex OrderPrefix();

    [GeneratedRegex(@"^orders/([0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})/(.+/)results\.md\z")]
    private static partial Regex ModelResultsPattern();

    /// <summary>The order and folder of a results.md uploaded into a folder of an order's output that holds a model, the one key under orders/ an account writes (Windlet.Ui#276).</summary>
    public static (string Order, string Folder)? ModelResultsOf(string? key) =>
        key is not null && ModelResultsPattern().Match(key) is { Success: true } m ? (m.Groups[1].Value, m.Groups[2].Value) : null;

    [GeneratedRegex(@"^orders/([0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})/([A-Za-z0-9._/-]+)\z")]
    private static partial Regex OutputFilePattern();

    public static (string Order, string Path)? OutputFileOf(string? key) =>
        ShapeRefusal(key, "key") is null && ModelResultsOf(key) is null && OutputFilePattern().Match(key!) is { Success: true } m
        && m.Groups[2].Value is not (ArchiveName or PlainArchiveName or ResultsName) ? (m.Groups[1].Value.ToLowerInvariant(), m.Groups[2].Value) : null;

    public static string? Refusal(string? key, string field, bool modelResults = false)
    {
        if (ShapeRefusal(key, field) is { } shape) return shape;
        if (key!.StartsWith(OrdersPrefix, StringComparison.Ordinal))
            return modelResults && ModelResultsOf(key) is not null ? null
                : $"{field}: {OrdersPrefix} is the platform's, where an order's output is kept; name your own keys elsewhere." + (modelResults ? $" Only a model's results are yours to put there: {OrdersPrefix}<order>/<the model's folder>/{ResultsName}." : "");
        return null;
    }

    private static string? ShapeRefusal(string? key, string field)
    {
        if (string.IsNullOrEmpty(key)) return $"{field}: name the object's key, such as data/train.csv.";
        if (Encoding.UTF8.GetByteCount(key) > MaxBytes) return $"{field}: a key is at most {MaxBytes} bytes.";
        if (!Allowed().IsMatch(key)) return $"{field}: a key holds only A-Z a-z 0-9 . _ - and /.";
        if (key.StartsWith('/')) return $"{field}: a key does not begin with /; it is relative to the account's own storage.";
        if (key.EndsWith('/')) return $"{field}: a key does not end with /; that names a prefix, never an object.";
        var segments = key.Split('/');
        if (segments.Length > MaxSegments) return $"{field}: a key has at most {MaxSegments} segments.";
        if (segments.Any(s => s.Length == 0)) return $"{field}: a key has no empty segment (//).";
        if (segments.Any(s => s is "." or "..")) return $"{field}: a key has no . or .. segment.";
        return null;
    }

    public static string? PrefixRefusal(string? prefix, string field)
    {
        if (string.IsNullOrEmpty(prefix) || !prefix.EndsWith('/')) return $"{field}: a prefix ends with /, such as data/.";
        return Refusal(prefix + "x", field);
    }

    public static string Stored(string account, string key) => $"{account}/{key}";

    public static string AccountPrefix(string account) => $"{account}/";

    public static string OutputKey(string account, string order, string archive = ArchiveName) => $"{account}/{OrdersPrefix}{order}/{archive}";

    /// <summary>Where an order's stored output is: its archive as the market recorded it, an output.tar.gz when it named none.</summary>
    public static string OutputKey(Windlet.Contracts.Model.Platform.Order order) => OutputKey(order.AccountId, order.Id, order.OutputArchive ?? ArchiveName);

    /// <summary>Where the results set on an order are kept: beside its output, under orders/, where no upload writes (Windlet.Ui#271).</summary>
    public static string ResultsKey(string account, string order) => $"{account}/{OrdersPrefix}{order}/{ResultsName}";

    /// <summary>The account's key of an order's output archive, under orders/.</summary>
    public static string OutputEntry(Windlet.Contracts.Model.Platform.Order order) => $"{OrdersPrefix}{order.Id}/{order.OutputArchive ?? ArchiveName}";

    /// <summary>The account's key of a file an order's job landed: its own object, under the order, so it lists, reads, deletes and counts as any other.</summary>
    public static string Landed(string order, string name) => $"{LandedPrefix}{order}/{name}";

    /// <summary>Why a file's name in /land cannot be a name of its own under the order: one path segment, never a dot name, which a job keeps for itself.</summary>
    public static string? LandedNameRefusal(string? name, string field)
    {
        if (string.IsNullOrEmpty(name)) return $"{field}: name the file in /land.";
        if (name.Length > MaxLandedName) return $"{field}: a file in /land has a name of at most {MaxLandedName} characters.";
        if (name.Contains('/') || name.StartsWith('.')) return $"{field}: a file in /land is one name, with no / and no leading dot.";
        return Refusal(name, field);
    }

    public static string? OrderOfPrefix(string entry) => OrderPrefix().Match(entry) is { Success: true } m ? m.Groups[1].Value : null;

    public static bool IsOrderKey(string key) => key.StartsWith(OrdersPrefix, StringComparison.Ordinal);
}
