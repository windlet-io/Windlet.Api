namespace Services;

/// <summary>
/// A small text document the studio stored, read back by the edge (2026-10-16, Sudio.Docs#30): a transcript's timed words, which the
/// writer needs and cannot read itself. Read through the same signed GET every other reader gets, never with storage keys of its own.
/// </summary>
public interface IStoredDocuments
{
    /// <summary>The document's text, or null when it cannot be read (no storage on this host, gone, too big, unreachable).</summary>
    Task<string?> ReadTextAsync(string storageKey, int maxBytes, CancellationToken cancellationToken);
}

/// <summary>Reads through a signed GET minted for a moment: the only way bytes leave the studio, for the edge as for anyone.</summary>
public sealed class SignedStoredDocuments(IAssetUrlMinter minter, HttpClient http) : IStoredDocuments
{
    public async Task<string?> ReadTextAsync(string storageKey, int maxBytes, CancellationToken cancellationToken)
    {
        if (minter.MintGet(storageKey, DateTime.UtcNow, lifetime: TimeSpan.FromMinutes(2)) is not { } signed) return null;
        try
        {
            using var response = await http.GetAsync(signed.Url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > maxBytes) return null;
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            var buffer = new MemoryStream();
            var chunk = new byte[81920];
            int read;
            while ((read = await stream.ReadAsync(chunk, cancellationToken)) > 0)
            {
                if (buffer.Length + read > maxBytes) return null;
                buffer.Write(chunk, 0, read);
            }
            return System.Text.Encoding.UTF8.GetString(buffer.ToArray());
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException) { return null; }
    }
}
