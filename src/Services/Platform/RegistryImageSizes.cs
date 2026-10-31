using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Windlet.Contracts;
using Windlet.Contracts.Model;
using Windlet.Services.Queries;

namespace Windlet.Services.Platform;

/// <summary>
/// <see cref="IImageSizes"/> on the platform's registry: the API signs itself a pull of the image's repository alone, reads its manifest
/// (an index's linux/amd64 one after it) and sums its layers' sizes, the whole of it, bodies included, within <see cref="Wait"/>. A
/// manifest past <see cref="MostManifestBytes"/> is not read.
/// </summary>
public sealed class RegistryImageSizes(AppSettings settings, RegistryTokens tokens, HttpClient client, ILogger<RegistryImageSizes> logger, TimeSpan? wait = null) : IImageSizes
{
    public const string Subject = "windlet-api";
    public const int MostManifestBytes = 4 * 1024 * 1024;
    public static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

    private static readonly string[] Accepted =
    [
        "application/vnd.oci.image.manifest.v1+json", "application/vnd.docker.distribution.manifest.v2+json",
        "application/vnd.oci.image.index.v1+json", "application/vnd.docker.distribution.manifest.list.v2+json"
    ];

    public async Task<long?> TryGetBytesAsync(string reference, CancellationToken cancellationToken = default)
    {
        if (!tokens.Enabled) return null;
        var repository = ImageRegistry.Repository(reference);
        var (token, _, _) = tokens.Issue(Subject, [new RegistryAccess(repository, ["pull"])], DateTimeOffset.UtcNow);
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        bounded.CancelAfter(wait ?? Wait);
        cancellationToken = bounded.Token;
        try
        {
            var manifest = await ManifestAsync(repository, Reference(reference), token, cancellationToken);
            if (manifest?["manifests"] is JsonArray index)
            {
                var digest = index.OfType<JsonObject>().FirstOrDefault(m => m["platform"] is JsonObject p
                    && BestEvents.Text(p, "os") == "linux" && BestEvents.Text(p, "architecture") == "amd64") is { } entry ? BestEvents.Text(entry, "digest") : null;
                manifest = digest is null ? null : await ManifestAsync(repository, digest, token, cancellationToken);
            }
            if (manifest?["layers"] is not JsonArray layers || layers.Count == 0) return null;
            long total = 0;
            foreach (var layer in layers)
            {
                if (layer?["size"] is not JsonValue size || !size.TryGetValue<long>(out var bytes) || bytes < 0) return null;
                total += bytes;
            }
            return total > 0 ? total : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or JsonException or InvalidOperationException)
        {
            logger.LogWarning("The registry did not tell the size of an image in {Repository}: {Reason}", repository, ex.Message);
            return null;
        }
    }

    /// <summary>What a reference names in its repository: its digest, else its tag, else latest.</summary>
    public static string Reference(string reference)
    {
        var at = reference.IndexOf('@');
        if (at >= 0) return reference[(at + 1)..];
        var colon = reference.LastIndexOf(':');
        return colon > reference.LastIndexOf('/') ? reference[(colon + 1)..] : "latest";
    }

    private async Task<JsonObject?> ManifestAsync(string repository, string reference, string token, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{RegistryQueries.Scheme(settings.Registry.Host)}://{settings.Registry.Host}/v2/{repository}/manifests/{reference}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        foreach (var type in Accepted) request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(type));
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > MostManifestBytes) return null;
        await using var body = await response.Content.ReadAsStreamAsync(cancellationToken);
        var buffer = new byte[(int)Math.Min(response.Content.Headers.ContentLength ?? MostManifestBytes, MostManifestBytes) + 1];
        var read = 0;
        while (read < buffer.Length && await body.ReadAsync(buffer.AsMemory(read), cancellationToken) is var n and > 0) read += n;
        return read == buffer.Length ? null : JsonNode.Parse(buffer.AsSpan(0, read)) as JsonObject;
    }
}
