using System.Text.RegularExpressions;
using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Contracts.Model;

namespace Services;

/// <summary>Mints the short-lived signed GET for a stored asset: the ONLY way bytes leave the studio (to an agent, a human, a provider).</summary>
public interface IAssetUrlMinter
{
    /// <summary>
    /// Null when storage is not configured on this host: the asset is served without a URL, never with a broken one.
    /// With <paramref name="downloadFileName"/> the URL also carries a Content-Disposition: attachment override, so a
    /// browser following the link SAVES the file under that name instead of playing it (2026-09-08, owner's ask); media
    /// elements (video/audio/img) ignore the header and keep playing inline. <paramref name="lifetime"/> overrides the host's
    /// short default (a video link's file lives longer: a page plays it for as long as someone watches, 2026-10-01).
    /// </summary>
    (string Url, DateTime ExpiresAt)? MintGet(string storageKey, DateTime nowUtc, string? downloadFileName = null, TimeSpan? lifetime = null);
}

/// <summary>The file name a download is saved under: `{kind}-{first 8 of the asset uuid}.{ext}` — the same the UI shows.</summary>
public static class AssetFileName
{
    public static string For(string? kind, string? assetId, string? contentType)
    {
        var id = (assetId ?? string.Empty).Split('/').LastOrDefault() ?? string.Empty;
        var stem = $"{Safe(string.IsNullOrWhiteSpace(kind) ? "asset" : kind)}-{Safe(id.Length > 8 ? id[..8] : id)}".Trim('-');
        return $"{stem}.{Extension(contentType)}";
    }

    /// <summary>
    /// The subtitle track's own name, so a browser saves "render-1a2b3c4d.srt" beside the video it belongs to, or
    /// "transcript-1a2b3c4d.srt" for a transcript's words (2026-10-07, Synion.Docs#29): the kind is the asset's own.
    /// </summary>
    public static string Captions(string? assetId)
    {
        var parts = (assetId ?? string.Empty).Split('/');
        var id = parts.LastOrDefault() ?? string.Empty;
        var kind = parts.Length >= 4 && parts[0] == "asset:" && parts[2] is "transcript" ? "transcript" : "render";
        return $"{kind}-{Safe(id.Length > 8 ? id[..8] : id)}.srt".Replace("--", "-");
    }

    /// <summary>The name a file of the library is saved under: the one the person declared (cleaned), else the studio's own.</summary>
    public static string Declared(string? declared, string? kind, string? assetId, string? contentType)
    {
        var safe = string.IsNullOrWhiteSpace(declared) ? null : Safe(declared).Trim('-', '.', ' ');
        return string.IsNullOrEmpty(safe) ? For(kind, assetId, contentType) : safe;
    }

    public static string Extension(string? contentType) => (contentType ?? string.Empty).Split(';')[0].Trim().ToLowerInvariant() switch
    {
        "video/mp4" => "mp4", "video/webm" => "webm", "video/quicktime" => "mov", "video/x-matroska" => "mkv",
        "audio/wav" or "audio/x-wav" or "audio/wave" => "wav", "audio/mpeg" => "mp3", "audio/mp4" or "audio/x-m4a" or "audio/aac" => "m4a", "audio/ogg" => "ogg",
        "image/png" => "png", "image/jpeg" => "jpg", "image/webp" => "webp", "image/gif" => "gif",
        "application/json" => "json", "application/x-subrip" => "srt",
        "text/csv" => "csv", "text/plain" => "txt", "text/markdown" => "md", "application/pdf" => "pdf",
        "application/vnd.ms-excel" => "xls", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet" => "xlsx",
        "application/vnd.openxmlformats-officedocument.wordprocessingml.document" => "docx",
        "application/vnd.openxmlformats-officedocument.presentationml.presentation" => "pptx",
        _ => "bin"
    };

    private static string Safe(string s) => Regex.Replace(s, "[^a-zA-Z0-9._-]+", "-");
}

public sealed class S3AssetUrlMinter : IAssetUrlMinter
{
    private readonly ObjectStorageSettings _settings;
    private readonly IAmazonS3? _s3;

    public S3AssetUrlMinter(ObjectStorageSettings settings)
    {
        _settings = settings;
        if (!settings.IsConfigured) return;
        _s3 = new AmazonS3Client(settings.AccessKey, settings.SecretKey, new AmazonS3Config
        {
            ServiceURL = settings.Endpoint,
            ForcePathStyle = true,
            AuthenticationRegion = settings.Region,
            UseHttp = settings.Endpoint.StartsWith("http://", StringComparison.OrdinalIgnoreCase),
            RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
            ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED
        });
    }

    public (string Url, DateTime ExpiresAt)? MintGet(string storageKey, DateTime nowUtc, string? downloadFileName = null, TimeSpan? lifetime = null)
    {
        if (_s3 is null || string.IsNullOrWhiteSpace(storageKey)) return null;
        var expires = lifetime is { } l && l > TimeSpan.Zero ? nowUtc.Add(l) : nowUtc.AddMinutes(Math.Max(1, _settings.DownloadUrlTtlMinutes));
        var url = _s3.GetPreSignedURL(new GetPreSignedUrlRequest
        {
            BucketName = _settings.Bucket,
            Key = storageKey,
            Verb = HttpVerb.GET,
            Expires = expires,
            // Presigning ignores the client's scheme: say it explicitly (plain-http MinIO locally, https in prod).
            Protocol = _settings.Endpoint.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ? Protocol.HTTP : Protocol.HTTPS,
            // Signed into the URL (response-content-disposition): the store answers with the header, no proxy needed.
            ResponseHeaderOverrides = string.IsNullOrWhiteSpace(downloadFileName) ? null : new ResponseHeaderOverrides { ContentDisposition = $"attachment; filename=\"{downloadFileName}\"" }
        });
        return (url, expires);
    }
}

/// <summary>For hosts and tests without storage: every asset is served without a URL.</summary>
public sealed class NoAssetUrlMinter : IAssetUrlMinter
{
    public (string Url, DateTime ExpiresAt)? MintGet(string storageKey, DateTime nowUtc, string? downloadFileName = null, TimeSpan? lifetime = null) => null;
}
