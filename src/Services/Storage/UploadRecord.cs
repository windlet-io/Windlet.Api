using System.Text.Json;
using System.Text.Json.Serialization;
using Windlet.Contracts;

namespace Windlet.Services.Storage;

public sealed record UploadRecord(string Account, string Key, long Bytes, string? MultipartId, long PartBytes, string Kind, string? Order, DateTime CreatedAt, DateTime? CompletedAt = null, string? FilesJson = null, bool FilesTruncated = false, int Seconds = 0)
{
    public const string Prefix = "_uploads/open/";
    public const string StagePrefix = "_uploads/stage/";
    public const string ObjectKind = "object";
    public const string OutputKind = "output";

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    public static string KeyOf(string account, string upload) => $"{Prefix}{account}/{upload}";

    public static string AccountPrefix(string account) => $"{Prefix}{account}/";

    public static string StageKey(string upload) => StagePrefix + upload;

    public static string KeyOfOutput(string account, string order) => $"{Prefix}{account}/order-{order}";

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
