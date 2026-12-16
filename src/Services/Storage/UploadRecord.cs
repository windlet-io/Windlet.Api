using System.Text.Json;
using System.Text.Json.Serialization;
using Windlet.Contracts;

namespace Windlet.Services.Storage;

public sealed record UploadRecord(string Account, string Key, long Bytes, string? MultipartId, long PartBytes, string Kind, string? Order, DateTime CreatedAt, DateTime? CompletedAt = null, string? FilesJson = null, bool FilesTruncated = false, int Seconds = 0, int? KeepDays = null, string? Store = null, string? Sha256 = null)
{
    public const string Prefix = "_uploads/open/";
    public const string StagePrefix = "_uploads/stage/";
    public const string ObjectKind = "object";
    public const string OutputKind = "output";
    /// <summary>A file of /land its node writes to the account's own store (Windlet.Ui#288). Kept once completed, so the same name is refused while the account lasts.</summary>
    public const string LandedKind = "landed";

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    public static string KeyOf(string account, string upload) => $"{Prefix}{account}/{upload}";

    public static string AccountPrefix(string account) => $"{Prefix}{account}/";

    public static string StageKey(string upload) => StagePrefix + upload;

    /// <summary>An account's upload records of objects, with their ids, whether completed or not.</summary>
    public static async Task<List<(string Id, UploadRecord Record)>> OfAccountAsync(IObjectStore objects, string account)
    {
        var items = await objects.ListAsync(AccountPrefix(account));
        var read = await Task.WhenAll(items.Where(i => !i.Key.Contains("/order-")).Select(async i => (Id: i.Key[(i.Key.LastIndexOf('/') + 1)..], Record: await ReadAsync(objects, i.Key))));
        return read.Where(r => r.Record is { Kind: ObjectKind }).Select(r => (r.Id, r.Record!)).ToList();
    }

    public static string KeyOfOutput(string account, string order) => $"{Prefix}{account}/order-{order}";
    public static string KeyOfLanding(string account, string order, string upload) => $"{Prefix}{account}/order-{order}/landed/{upload}";

    /// <summary>The upload of a file of /land in the account's own store, one per name, so a node asking again for a file reopens the same one.</summary>
    public static string LandingId(string order, string name) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{order}/{name}")))[..32].ToLowerInvariant();

    /// <summary>The order's landings in the account's own store, with their ids, whether completed or not.</summary>
    public static async Task<List<(string Id, UploadRecord Record)>> LandedOfAsync(IObjectStore objects, string account, string order)
    {
        var items = await objects.ListAsync($"{Prefix}{account}/order-{order}/landed/");
        var read = await Task.WhenAll(items.Select(async i => (Id: i.Key[(i.Key.LastIndexOf('/') + 1)..], Record: await ReadAsync(objects, i.Key))));
        return read.Where(r => r.Record is { Kind: LandedKind } && r.Record.Order == order).Select(r => (r.Id, r.Record!)).ToList();
    }

    public static string NewId() => Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

    public string ToJson() => JsonSerializer.Serialize(this, Options);

    public static UploadRecord? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<UploadRecord>(json, Options); }
        catch (JsonException) { return null; }
    }

    public static async Task<UploadRecord?> ReadAsync(IObjectStore store, string recordKey, CancellationToken ct = default) =>
        Parse(await store.GetAsync(recordKey, ct));
}
