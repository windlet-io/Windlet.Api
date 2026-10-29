using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Windlet.Services.Storage;

public static class SigV4
{
    public const string Algorithm = "AWS4-HMAC-SHA256";
    public const string UnsignedPayload = "UNSIGNED-PAYLOAD";

    public static string Presign(string method, string host, string path, IReadOnlyDictionary<string, string> query, string accessKey, string secretKey, string region, DateTime now, int expiresSeconds)
    {
        var stamp = now.ToUniversalTime().ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var date = stamp[..8];
        var scope = $"{date}/{region}/s3/aws4_request";
        var parameters = new SortedDictionary<string, string>(query.ToDictionary(p => p.Key, p => p.Value), StringComparer.Ordinal)
        {
            ["X-Amz-Algorithm"] = Algorithm,
            ["X-Amz-Credential"] = $"{accessKey}/{scope}",
            ["X-Amz-Date"] = stamp,
            ["X-Amz-Expires"] = expiresSeconds.ToString(CultureInfo.InvariantCulture),
            ["X-Amz-SignedHeaders"] = "host"
        };
        var canonicalQuery = CanonicalQuery(parameters);
        var canonical = $"{method}\n{CanonicalPath(path)}\n{canonicalQuery}\nhost:{host}\n\nhost\n{UnsignedPayload}";
        var signature = Sign(canonical, stamp, scope, secretKey, date, region);
        return $"{canonicalQuery}&X-Amz-Signature={signature}";
    }

    public static Dictionary<string, string> SignHeaders(string method, string host, string path, IReadOnlyDictionary<string, string> query, string payloadHash, string accessKey, string secretKey, string region, DateTime now)
    {
        var stamp = now.ToUniversalTime().ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var date = stamp[..8];
        var scope = $"{date}/{region}/s3/aws4_request";
        var canonicalQuery = CanonicalQuery(new SortedDictionary<string, string>(query.ToDictionary(p => p.Key, p => p.Value), StringComparer.Ordinal));
        var canonical = $"{method}\n{CanonicalPath(path)}\n{canonicalQuery}\nhost:{host}\nx-amz-content-sha256:{payloadHash}\nx-amz-date:{stamp}\n\nhost;x-amz-content-sha256;x-amz-date\n{payloadHash}";
        var signature = Sign(canonical, stamp, scope, secretKey, date, region);
        return new Dictionary<string, string>
        {
            ["x-amz-date"] = stamp,
            ["x-amz-content-sha256"] = payloadHash,
            ["Authorization"] = $"{Algorithm} Credential={accessKey}/{scope}, SignedHeaders=host;x-amz-content-sha256;x-amz-date, Signature={signature}"
        };
    }

    public static string Hash(byte[] body) => Convert.ToHexString(SHA256.HashData(body)).ToLowerInvariant();

    public static string CanonicalPath(string path) =>
        string.Join('/', path.Split('/').Select(segment => Encode(Uri.UnescapeDataString(segment))));

    public static string CanonicalQuery(IEnumerable<KeyValuePair<string, string>> parameters) =>
        string.Join('&', parameters.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{Encode(p.Key)}={Encode(p.Value)}"));

    public static string Encode(string value)
    {
        var builder = new StringBuilder();
        foreach (var b in Encoding.UTF8.GetBytes(value))
        {
            var c = (char)b;
            if (c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_' or '.' or '~') builder.Append(c);
            else builder.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
        }
        return builder.ToString();
    }

    private static string Sign(string canonicalRequest, string stamp, string scope, string secretKey, string date, string region)
    {
        var toSign = $"{Algorithm}\n{stamp}\n{scope}\n{Hash(Encoding.UTF8.GetBytes(canonicalRequest))}";
        var key = Hmac(Hmac(Hmac(Hmac(Encoding.UTF8.GetBytes("AWS4" + secretKey), date), region), "s3"), "aws4_request");
        return Convert.ToHexString(Hmac(key, toSign)).ToLowerInvariant();
    }

    private static byte[] Hmac(byte[] key, string data) => HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(data));
}
