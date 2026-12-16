using System.Text.Json;
using System.Text.Json.Serialization;
using Windlet.Contracts;

namespace Windlet.Services.Storage;

public sealed record UploadRecord(string Account, string Key, long Bytes, string? MultipartId, long PartBytes, string Kind, string? Order, DateTime CreatedAt, DateTime? CompletedAt = null, string? FilesJson = null, bool FilesTruncated = false, int Seconds = 0, int? KeepDays = null, string? Store = null, string? Sha256 = null)
{
    public const string Prefix = "_uploads/open/";
    /// <summary>An order's landings in the account's own store begun and not completed, apart from the open uploads; the sweep reads only these (Windlet.Ui#288).</summary>
    public const string LandingsOpenPrefix = "_landed/open/";
    /// <summary>An order's landings in the account's own store completed, kept while the account lasts and never read by a sweep.</summary>
    public const string LandingsDonePrefix = "_landed/done/";
    public const string StagePrefix = "_uploads/stage/";
    public const string ObjectKind = "object";
    public const string OutputKind = "output";
    /// <summary>A file of /land its node writes to the account's own store (Windlet.Ui#288). Kept while the account lasts, so the same name is refused and the order's count held.</summary>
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
    public static string OpenLandingsOf(string account, string order) => $"{LandingsOpenPrefix}{account}/{order}/";
    public static string DoneLandingsOf(string account, string order) => $"{LandingsDonePrefix}{account}/{order}/";
    /// <summary>A landing begun and not yet completed; completing moves it to <see cref="KeyOfLanded"/>, so only what landed counts.</summary>
    public static string KeyOfLanding(string account, string order, string upload) => OpenLandingsOf(account, order) + upload;
    public static string KeyOfLanded(string account, string order, string upload) => DoneLandingsOf(account, order) + upload;

    /// <summary>The upload of a file of /land in the account's own store, one per name, so a node asking again for a file reopens the same one.</summary>
    public static string LandingId(string order, string name) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{order}/{name}")))[..32].ToLowerInvariant();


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
