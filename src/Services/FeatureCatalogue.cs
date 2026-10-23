using System.Text.Json;
using Contracts.Model;

namespace Services;

/// <summary>
/// The studio's features (features.json, 2026-10-06): the document the host bound into <see cref="AppSettings.Features"/>, or,
/// for a host or a test that bound none, the copy shipped next to the binary, read once. Never a list of its own: what an agent
/// reads, what the account page shows and what the edge checks all come from the one document.
/// </summary>
public static class FeatureCatalogue
{
    public const string FileName = "features.json";

    private static readonly Lazy<IReadOnlyList<FeatureEntry>> Shipped = new(() => Read(Path.Combine(AppContext.BaseDirectory, FileName)));
    private static readonly Lazy<IReadOnlyList<ModelProviderEntry>> ShippedProviders = new(() => ReadProviders(Path.Combine(AppContext.BaseDirectory, FileName)));

    /// <summary>The features of a features.json document: its Features list, or none when the file is missing.</summary>
    public static IReadOnlyList<FeatureEntry> Read(string path) => ReadList<FeatureEntry>(path, "Features");

    /// <summary>The model providers of a features.json document: its ModelProviders list, or none when the file is missing.</summary>
    public static IReadOnlyList<ModelProviderEntry> ReadProviders(string path) => ReadList<ModelProviderEntry>(path, "ModelProviders");

    private static IReadOnlyList<T> ReadList<T>(string path, string name)
    {
        if (!File.Exists(path)) return [];
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        return doc.RootElement.TryGetProperty(name, out var list) ? JsonSerializer.Deserialize<List<T>>(list.GetRawText()) ?? [] : [];
    }

    /// <summary>The features in force: the host's own document, else the shipped one.</summary>
    public static IReadOnlyList<FeatureEntry> Of(AppSettings? settings) => settings?.Features is { Count: > 0 } bound ? bound : Shipped.Value;

    /// <summary>The model providers in force: the host's own document, else the shipped one.</summary>
    public static IReadOnlyList<ModelProviderEntry> ProvidersOf(AppSettings? settings) => settings?.ModelProviders is { Count: > 0 } bound ? bound : ShippedProviders.Value;

    public static FeatureEntry? Find(AppSettings? settings, string? id) =>
        Of(settings).FirstOrDefault(f => string.Equals(f.Id, id?.Trim(), StringComparison.OrdinalIgnoreCase));
}
