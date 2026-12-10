namespace Windlet.Contracts;

public sealed record ObjectInfo(string Key, long Bytes, DateTime LastModified);

public sealed record UploadedPart(int Number, string ETag);

public sealed class ObjectStoreException(string message, Exception? inner = null) : Exception(message, inner);

public interface IObjectStore
{
    Task<string> CreateMultipartAsync(string key, CancellationToken ct = default);
    string PresignPut(string key, TimeSpan expires, long? contentLength = null);
    string PresignPart(string key, string uploadId, int partNumber, TimeSpan expires, long? contentLength = null);
    string PresignGet(string key, TimeSpan expires);
    Task<bool> CompleteMultipartAsync(string key, string uploadId, IReadOnlyList<UploadedPart> parts, CancellationToken ct = default);
    Task AbortMultipartAsync(string key, string uploadId, CancellationToken ct = default);
    Task CopyAsync(string from, string to, long bytes, CancellationToken ct = default);
    Task EnsureBucketAsync(CancellationToken ct = default);
    Task<long?> SizeAsync(string key, CancellationToken ct = default);
    Task DeleteAsync(string key, CancellationToken ct = default);
    Task<int> DeletePrefixAsync(string prefix, CancellationToken ct = default);
    Task PutAsync(string key, string text, CancellationToken ct = default);
    Task<string?> GetAsync(string key, CancellationToken ct = default);
    Task<byte[]?> GetRangeAsync(string key, long first, long last, CancellationToken ct = default);
    Task<IReadOnlyList<ObjectInfo>> ListAsync(string prefix, CancellationToken ct = default);
}

/// <summary>An object of the account's: its key, bytes, when it was stored, the upload that stored it and its own value of how long it is kept (Windlet.Ui#248), null for none.</summary>
public sealed record StoredObject(string Key, long Bytes, DateTime StoredAt, string Upload = "", int? KeepDays = null, DateTime? KeepUntil = null);

/// <summary>
/// An order's stored output: its bytes, and the files its node listed in it, cut when that list was (Windlet.Ui#220); when it was stored and its own value of how long it is kept (Windlet.Ui#248).
/// What ran (Image, Args, Inputs) and the names people gave its files make each file's name (Windlet.Ui#252).
/// </summary>
public sealed record StoredOutput(string Order, long Bytes, IReadOnlyList<Model.Platform.OutputFile>? Files = null, bool FilesTruncated = false, DateTime? StoredAt = null, int? KeepDays = null, DateTime? KeepUntil = null,
    string? Image = null, IReadOnlyList<string>? Args = null, IReadOnlyList<string>? Inputs = null, IReadOnlyList<Model.Platform.OutputName>? Names = null, DateTime? ResultsSetAt = null);

/// <summary>
/// What an account said of one of its models (Windlet.Ui#276), a folder of its storage by its prefix: its tags and its own name, Named once one was set
/// or given back. They hold for Anchor alone, the order or upload the folder was stored by: a folder stored again is another model.
/// </summary>
public sealed record ModelFact(string Model, string Anchor, IReadOnlyList<string> Tags, string? Name, bool Named);

/// <summary>Something an account stores that may expire (Windlet.Ui#248), whichever account: an object by its Key or an order's output by its Order, with when it was stored and its own value of how long it is kept.</summary>
public sealed record KeptItem(string Account, string? Key, string? Order, string Upload, DateTime StoredAt, int? KeepDays, DateTime? KeepUntil);

public interface IStorageStore
{
    Task<(bool Success, IReadOnlyList<StoredObject> Objects)> TryListObjectsAsync(string tenantId, string? prefix, string? after, int limit);
    Task<(bool Success, StoredObject? Object)> TryGetObjectAsync(string tenantId, string key);
    Task<(bool Success, long ObjectBytes)> TryGetObjectBytesAsync(string tenantId);
    Task<(bool Success, long OrderBytes)> TryGetOrderBytesAsync(string tenantId);
    Task<(bool Success, IReadOnlyList<StoredOutput> Outputs)> TryListOutputsAsync(string tenantId, int limit);
    /// <summary>The facts the account holds of the models of these prefixes (Windlet.Ui#276), at most one each, in no order: however many it ever tagged or named.</summary>
    Task<(bool Success, IReadOnlyList<ModelFact> Facts)> TryListModelFactsAsync(string tenantId, IReadOnlyCollection<string> models);
    /// <summary>
    /// Across every account, what may expire (Windlet.Ui#248), at most <paramref name="most"/> objects and as many outputs, in no order: what holds a
    /// value of its own above 0 days or a moment, and what holds none and belongs to one of <paramref name="keeping"/> or, with
    /// <paramref name="everything"/> (the platform's value above 0), to any account but <paramref name="keepingNothing"/>.
    /// </summary>
    Task<(bool Success, IReadOnlyList<KeptItem> Items)> TryListKeptAsync(bool everything, IReadOnlyCollection<string> keeping, IReadOnlyCollection<string> keepingNothing, int most);
    /// <summary>Every account that holds its own value of a platform setting, with that value as it was set.</summary>
    Task<(bool Success, IReadOnlyDictionary<string, string> Values)> TryGetAccountValuesAsync(string setting);
}
