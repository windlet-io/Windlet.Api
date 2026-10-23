namespace Contracts.Model;

/// <summary>S3-compatible object storage (MinIO locally, UpCloud in prod). Keys arrive via env (ObjectStorage__AccessKey / __SecretKey).</summary>
public class ObjectStorageSettings
{
    public string Endpoint { get; set; } = "http://127.0.0.1:9000";
    public string Bucket { get; set; } = "synion-dev";
    public string Region { get; set; } = "us-east-1";
    public string AccessKey { get; set; } = string.Empty;
    public string SecretKey { get; set; } = string.Empty;
    /// <summary>How long a download URL handed to an agent or a provider stays valid.</summary>
    public int DownloadUrlTtlMinutes { get; set; } = 15;
    public bool IsConfigured => !string.IsNullOrWhiteSpace(AccessKey) && !string.IsNullOrWhiteSpace(SecretKey) && !string.IsNullOrWhiteSpace(Endpoint);
}
