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
    Task<IReadOnlyList<ObjectInfo>> ListAsync(string prefix, CancellationToken ct = default);
}

public sealed record StoredObject(string Key, long Bytes, DateTime StoredAt, string Upload = "");

/// <summary>An order's stored output: its bytes, and the files its node listed in it, cut when that list was (spec#357).</summary>
public sealed record StoredOutput(string Order, long Bytes, IReadOnlyList<Model.Platform.OutputFile>? Files = null, bool FilesTruncated = false);

public interface IStorageStore
{
    Task<(bool Success, IReadOnlyList<StoredObject> Objects)> TryListObjectsAsync(string tenantId, string? prefix, string? after, int limit);
    Task<(bool Success, StoredObject? Object)> TryGetObjectAsync(string tenantId, string key);
    Task<(bool Success, long ObjectBytes)> TryGetObjectBytesAsync(string tenantId);
    Task<(bool Success, long OutputBytes)> TryGetOutputBytesAsync(string tenantId);
    Task<(bool Success, IReadOnlyList<StoredOutput> Outputs)> TryListOutputsAsync(string tenantId, int limit);
}
