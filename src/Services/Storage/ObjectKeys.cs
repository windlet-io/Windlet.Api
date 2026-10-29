using System.Text;
using System.Text.RegularExpressions;

namespace Windlet.Services.Storage;

public static partial class ObjectKeys
{
    public const int MaxBytes = 512;
    public const int MaxSegments = 32;
    public const string OrdersPrefix = "orders/";
    public const string ArchiveName = "output.tar.gz";

    [GeneratedRegex(@"^[A-Za-z0-9._\-/]+\z")]
    private static partial Regex Allowed();

    [GeneratedRegex(@"^orders/([0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})/\z")]
    private static partial Regex OrderPrefix();

    public static string? Refusal(string? key, string field)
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
        if (key.StartsWith(OrdersPrefix, StringComparison.Ordinal)) return $"{field}: {OrdersPrefix} is the platform's, where an order's output is kept; name your own keys elsewhere.";
        return null;
    }

    public static string? PrefixRefusal(string? prefix, string field)
    {
        if (string.IsNullOrEmpty(prefix) || !prefix.EndsWith('/')) return $"{field}: a prefix ends with /, such as data/.";
        return Refusal(prefix + "x", field);
    }

    public static string Stored(string account, string key) => $"{account}/{key}";

    public static string AccountPrefix(string account) => $"{account}/";

    public static string OutputKey(string account, string order) => $"{account}/{OrdersPrefix}{order}/{ArchiveName}";

    public static string? OrderOfPrefix(string entry) => OrderPrefix().Match(entry) is { Success: true } m ? m.Groups[1].Value.ToLowerInvariant() : null;

    public static bool IsOrderKey(string key) => key.StartsWith(OrdersPrefix, StringComparison.Ordinal);
}
