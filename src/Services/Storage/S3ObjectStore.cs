using System.Net;
using System.Text;
using System.Xml.Linq;
using Windlet.Contracts;
using Windlet.Contracts.Model;

namespace Windlet.Services.Storage;

public sealed class S3ObjectStore(StorageSettings settings, HttpClient http, TimeProvider clock) : IObjectStore
{
    private static readonly XNamespace S3 = "http://s3.amazonaws.com/doc/2006-03-01/";

    private Uri Base => new(settings.Endpoint.TrimEnd('/') + "/", UriKind.Absolute);

    private string Host => Base.IsDefaultPort ? Base.Host : $"{Base.Host}:{Base.Port}";

    private string PathOf(string key)
    {
        var basePath = Base.AbsolutePath.TrimEnd('/');
        return settings.PathStyle ? $"{basePath}/{settings.Bucket}/{key}" : $"{basePath}/{key}";
    }

    private string HostOf => settings.PathStyle ? Host : $"{settings.Bucket}.{Host}";

    private string Url(string path, IReadOnlyDictionary<string, string> query)
    {
        var encoded = SigV4.CanonicalPath(path);
        var queryText = query.Count == 0 ? string.Empty : "?" + SigV4.CanonicalQuery(query);
        return $"{Base.Scheme}://{HostOf}{encoded}{queryText}";
    }

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    private string Presigned(string method, string key, Dictionary<string, string> query, TimeSpan expires, long? contentLength = null)
    {
        var path = PathOf(key);
        var signed = SigV4.Presign(method, HostOf, path, query, settings.AccessKey, settings.SecretKey, settings.Region, Now, (int)Math.Max(1, expires.TotalSeconds), contentLength);
        return $"{Base.Scheme}://{HostOf}{SigV4.CanonicalPath(path)}?{signed}";
    }

    public string PresignPut(string key, TimeSpan expires, long? contentLength = null) => Presigned("PUT", key, [], expires, contentLength);

    public string PresignPart(string key, string uploadId, int partNumber, TimeSpan expires, long? contentLength = null) =>
        Presigned("PUT", key, new Dictionary<string, string> { ["partNumber"] = partNumber.ToString(), ["uploadId"] = uploadId }, expires, contentLength);

    public string PresignGet(string key, TimeSpan expires) => Presigned("GET", key, [], expires);

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, Dictionary<string, string> query, byte[]? body, CancellationToken ct, Dictionary<string, string>? extra = null)
    {
        var payload = body ?? [];
        var headers = SigV4.SignHeaders(method.Method, HostOf, path, query, SigV4.Hash(payload), settings.AccessKey, settings.SecretKey, settings.Region, Now, extra);
        using var request = new HttpRequestMessage(method, Url(path, query));
        foreach (var (name, value) in headers) request.Headers.TryAddWithoutValidation(name, value);
        if (body is not null) request.Content = new ByteArrayContent(payload);
        try
        {
            return await http.SendAsync(request, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            throw new ObjectStoreException("The object store did not answer.", ex);
        }
    }

    private static async Task Ensure(HttpResponseMessage response, string what, params HttpStatusCode[] allowed)
    {
        if (response.IsSuccessStatusCode || allowed.Contains(response.StatusCode)) return;
        throw new ObjectStoreException($"The object store refused {what}: HTTP {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
    }

    public async Task<string> CreateMultipartAsync(string key, CancellationToken ct = default)
    {
        using var response = await SendAsync(HttpMethod.Post, PathOf(key), new Dictionary<string, string> { ["uploads"] = "" }, [], ct);
        await Ensure(response, "a multipart upload");
        var xml = XDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        return xml.Descendants().FirstOrDefault(e => e.Name.LocalName == "UploadId")?.Value
            ?? throw new ObjectStoreException("The object store named no upload.");
    }

    public async Task<bool> CompleteMultipartAsync(string key, string uploadId, IReadOnlyList<UploadedPart> parts, CancellationToken ct = default)
    {
        var xml = new XElement(S3 + "CompleteMultipartUpload", parts.OrderBy(p => p.Number).Select(p =>
            new XElement(S3 + "Part", new XElement(S3 + "PartNumber", p.Number), new XElement(S3 + "ETag", p.ETag))));
        using var response = await SendAsync(HttpMethod.Post, PathOf(key), new Dictionary<string, string> { ["uploadId"] = uploadId }, Encoding.UTF8.GetBytes(xml.ToString(SaveOptions.DisableFormatting)), ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return false;
        await Ensure(response, "the completion of an upload");
        var text = await response.Content.ReadAsStringAsync(ct);
        if (text.Contains("<Error", StringComparison.Ordinal))
        {
            if (text.Contains("NoSuchUpload", StringComparison.Ordinal)) return false;
            throw new ObjectStoreException("The object store refused the completion of an upload.");
        }
        return true;
    }

    public async Task AbortMultipartAsync(string key, string uploadId, CancellationToken ct = default)
    {
        using var response = await SendAsync(HttpMethod.Delete, PathOf(key), new Dictionary<string, string> { ["uploadId"] = uploadId }, null, ct);
        await Ensure(response, "the abort of an upload", HttpStatusCode.NotFound);
    }

    public async Task EnsureBucketAsync(CancellationToken ct = default)
    {
        var path = settings.PathStyle ? $"{Base.AbsolutePath.TrimEnd('/')}/{settings.Bucket}" : "/";
        using var response = await SendAsync(HttpMethod.Put, path, [], [], ct);
        await Ensure(response, "the bucket", HttpStatusCode.Conflict);
    }

    public const long CopyLimit = 5L * 1024 * 1024 * 1024;

    public async Task CopyAsync(string from, string to, long bytes, CancellationToken ct = default)
    {
        var source = new Dictionary<string, string> { ["x-amz-copy-source"] = SigV4.CanonicalPath($"/{settings.Bucket}/{from}") };
        if (bytes <= CopyLimit)
        {
            using var response = await SendAsync(HttpMethod.Put, PathOf(to), [], [], ct, source);
            await Ensure(response, "a copy");
            if ((await response.Content.ReadAsStringAsync(ct)).Contains("<Error", StringComparison.Ordinal)) throw new ObjectStoreException("The object store refused a copy.");
            return;
        }
        var upload = await CreateMultipartAsync(to, ct);
        try
        {
            var partBytes = Math.Min(CopyLimit, Math.Max(64L * 1024 * 1024, (bytes + 9999) / 10000));
            var parts = new List<UploadedPart>();
            for (long start = 0, n = 1; start < bytes; start += partBytes, n++)
            {
                var range = new Dictionary<string, string>(source) { ["x-amz-copy-source-range"] = $"bytes={start}-{Math.Min(bytes, start + partBytes) - 1}" };
                using var response = await SendAsync(HttpMethod.Put, PathOf(to), new Dictionary<string, string> { ["partNumber"] = n.ToString(), ["uploadId"] = upload }, [], ct, range);
                await Ensure(response, "a part copy");
                var etag = XDocument.Parse(await response.Content.ReadAsStringAsync(ct)).Descendants().FirstOrDefault(e => e.Name.LocalName == "ETag")?.Value
                    ?? throw new ObjectStoreException("The object store named no part.");
                parts.Add(new UploadedPart((int)n, etag));
            }
            if (!await CompleteMultipartAsync(to, upload, parts, ct)) throw new ObjectStoreException("The object store lost the copy.");
        }
        catch
        {
            await AbortMultipartAsync(to, upload, CancellationToken.None);
            throw;
        }
    }

    public async Task<long?> SizeAsync(string key, CancellationToken ct = default)
    {
        using var response = await SendAsync(HttpMethod.Head, PathOf(key), [], null, ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        await Ensure(response, "an object's size");
        return response.Content.Headers.ContentLength;
    }

    public async Task DeleteAsync(string key, CancellationToken ct = default)
    {
        using var response = await SendAsync(HttpMethod.Delete, PathOf(key), [], null, ct);
        await Ensure(response, "a delete", HttpStatusCode.NotFound);
    }

    public async Task<int> DeletePrefixAsync(string prefix, CancellationToken ct = default)
    {
        var deleted = 0;
        foreach (var item in await ListAsync(prefix, ct))
        {
            await DeleteAsync(item.Key, ct);
            deleted++;
        }
        return deleted;
    }

    public async Task PutAsync(string key, string text, CancellationToken ct = default)
    {
        using var response = await SendAsync(HttpMethod.Put, PathOf(key), [], Encoding.UTF8.GetBytes(text), ct);
        await Ensure(response, "a write");
    }

    public async Task<string?> GetAsync(string key, CancellationToken ct = default)
    {
        using var response = await SendAsync(HttpMethod.Get, PathOf(key), [], null, ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        await Ensure(response, "a read");
        return await response.Content.ReadAsStringAsync(ct);
    }

    public async Task<byte[]?> GetRangeAsync(string key, long first, long last, CancellationToken ct = default)
    {
        using var response = await SendAsync(HttpMethod.Get, PathOf(key), [], null, ct, new Dictionary<string, string> { ["range"] = $"bytes={first}-{last}" });
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        await Ensure(response, "a ranged read");
        return await response.Content.ReadAsByteArrayAsync(ct);
    }

    public async Task<IReadOnlyList<ObjectInfo>> ListAsync(string prefix, CancellationToken ct = default)
    {
        var found = new List<ObjectInfo>();
        string? token = null;
        do
        {
            var query = new Dictionary<string, string> { ["list-type"] = "2", ["prefix"] = prefix };
            if (token is not null) query["continuation-token"] = token;
            var path = settings.PathStyle ? $"{Base.AbsolutePath.TrimEnd('/')}/{settings.Bucket}" : Base.AbsolutePath.TrimEnd('/');
            using var response = await SendAsync(HttpMethod.Get, path.Length == 0 ? "/" : path + "/", query, null, ct);
            await Ensure(response, "a listing");
            var xml = XDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            foreach (var item in xml.Descendants().Where(e => e.Name.LocalName == "Contents"))
                found.Add(new ObjectInfo(
                    item.Elements().First(e => e.Name.LocalName == "Key").Value,
                    long.Parse(item.Elements().First(e => e.Name.LocalName == "Size").Value),
                    DateTime.Parse(item.Elements().First(e => e.Name.LocalName == "LastModified").Value, null, System.Globalization.DateTimeStyles.AdjustToUniversal)));
            token = xml.Descendants().FirstOrDefault(e => e.Name.LocalName == "NextContinuationToken")?.Value;
        } while (token is not null);
        return found;
    }
}
