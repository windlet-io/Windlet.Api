using Windlet.Contracts;

namespace Windlet.Tests;

public sealed class FakeObjectStore : IObjectStore
{
    private readonly object _gate = new();
    private readonly Dictionary<string, (byte[]? Bytes, long Size)> _objects = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<int, long>> _multiparts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _multipartKey = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTime> _modified = new(StringComparer.Ordinal);
    private int _next;

    public const string Host = "https://store.test";

    public bool Down { get; set; }
    public DateTime Now { get; set; } = DateTime.UtcNow;
    public List<string> Aborted { get; } = [];

    public List<string> AbortedKeys { get; } = [];

    private void Check() { if (Down) throw new ObjectStoreException("down"); }

    public string PresignPut(string key, TimeSpan expires, long? contentLength = null) => $"{Host}/{key}?X-Amz-Expires={(int)expires.TotalSeconds}" + (contentLength is { } n ? $"&content-length={n}" : "");

    public string PresignPart(string key, string uploadId, int partNumber, TimeSpan expires, long? contentLength = null) => $"{Host}/{key}?partNumber={partNumber}&uploadId={uploadId}&X-Amz-Expires={(int)expires.TotalSeconds}" + (contentLength is { } n ? $"&content-length={n}" : "");

    public string PresignGet(string key, TimeSpan expires) => $"{Host}/{key}?X-Amz-Signature=get&X-Amz-Expires={(int)expires.TotalSeconds}";

    public Task<string> CreateMultipartAsync(string key, CancellationToken ct = default)
    {
        Check();
        lock (_gate)
        {
            var id = $"mp{++_next}";
            _multiparts[id] = [];
            _multipartKey[id] = key;
            return Task.FromResult(id);
        }
    }

    public void PutBytes(string key, byte[] bytes) { lock (_gate) { _objects[key] = (bytes, bytes.Length); _modified[key] = Now; } }

    public void PutSize(string key, long size) { lock (_gate) { _objects[key] = (null, size); _modified[key] = Now; } }

    public void PutPart(string uploadId, int number, long size) { lock (_gate) _multiparts[uploadId][number] = size; }

    public Task<bool> CompleteMultipartAsync(string key, string uploadId, IReadOnlyList<UploadedPart> parts, CancellationToken ct = default)
    {
        Check();
        lock (_gate)
        {
            if (!_multiparts.TryGetValue(uploadId, out var held)) return Task.FromResult(false);
            _objects[key] = (null, parts.Sum(p => held[p.Number]));
            _modified[key] = Now;
            _multiparts.Remove(uploadId);
            return Task.FromResult(true);
        }
    }

    public Task AbortMultipartAsync(string key, string uploadId, CancellationToken ct = default)
    {
        Check();
        lock (_gate) { _multiparts.Remove(uploadId); Aborted.Add(uploadId); AbortedKeys.Add(key); }
        return Task.CompletedTask;
    }

    public bool IsOpen(string uploadId) { lock (_gate) return _multiparts.ContainsKey(uploadId); }

    /// <summary>When set, runs before the next size is read, once: what else happens between a read and the next.</summary>
    public Func<Task>? BeforeSize { get; set; }

    public async Task<long?> SizeAsync(string key, CancellationToken ct = default)
    {
        Check();
        if (BeforeSize is { } before)
        {
            BeforeSize = null;
            await before();
        }
        lock (_gate) return _objects.TryGetValue(key, out var held) ? held.Size : null;
    }

    /// <summary>When set, a copy waits for it, as a large object's does.</summary>
    public TaskCompletionSource? SlowCopy { get; set; }

    public int Copies { get; private set; }

    public async Task CopyAsync(string from, string to, long bytes, CancellationToken ct = default)
    {
        Check();
        lock (_gate) Copies++;
        if (SlowCopy is { } slow) await slow.Task;
        lock (_gate) { _objects[to] = _objects[from]; _modified[to] = Now; }
    }

    public bool EnsuredBucket { get; private set; }

    public Task EnsureBucketAsync(CancellationToken ct = default) { EnsuredBucket = true; return Task.CompletedTask; }

    public bool Has(string key) { lock (_gate) return _objects.ContainsKey(key); }

    public Task DeleteAsync(string key, CancellationToken ct = default)
    {
        Check();
        lock (_gate) { _objects.Remove(key); _modified.Remove(key); }
        return Task.CompletedTask;
    }

    public Task<int> DeletePrefixAsync(string prefix, CancellationToken ct = default)
    {
        Check();
        lock (_gate)
        {
            var keys = _objects.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList();
            foreach (var k in keys) { _objects.Remove(k); _modified.Remove(k); }
            return Task.FromResult(keys.Count);
        }
    }

    public Task PutAsync(string key, string text, CancellationToken ct = default)
    {
        Check();
        PutBytes(key, System.Text.Encoding.UTF8.GetBytes(text));
        return Task.CompletedTask;
    }

    public Task<string?> GetAsync(string key, CancellationToken ct = default)
    {
        Check();
        lock (_gate) return Task.FromResult(_objects.TryGetValue(key, out var held) && held.Bytes is { } bytes ? System.Text.Encoding.UTF8.GetString(bytes) : null);
    }

    public Task<byte[]?> GetRangeAsync(string key, long first, long last, CancellationToken ct = default)
    {
        Check();
        lock (_gate) return Task.FromResult(_objects.TryGetValue(key, out var held) && held.Bytes is { } bytes ? bytes[(int)first..(int)Math.Min(last + 1, bytes.Length)] : null);
    }

    public Task<IReadOnlyList<ObjectInfo>> ListAsync(string prefix, CancellationToken ct = default)
    {
        Check();
        lock (_gate) return Task.FromResult<IReadOnlyList<ObjectInfo>>(_objects.Where(o => o.Key.StartsWith(prefix, StringComparison.Ordinal)).Select(o => new ObjectInfo(o.Key, o.Value.Size, _modified[o.Key])).ToList());
    }

    public IReadOnlyList<string> Keys { get { lock (_gate) return _objects.Keys.OrderBy(k => k, StringComparer.Ordinal).ToList(); } }
}
