using Contracts;
using Contracts.Model;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Services;

public class FileLocator : IResourceLocator
{
    public bool Exists(string path) => File.Exists(path);
    public string ReadAllText(string path) => File.ReadAllText(path);
    public IEnumerable<string> ListFiles(string dirPath, string pattern) =>
        Directory.GetFiles(dirPath, pattern, SearchOption.AllDirectories);
}

public class ResourceElements : IResourceElements
{
    /// <summary>"name/version", "…/commands/name/version" and "…/name/version/schema.json" all resolve.</summary>
    public Tuple<string, string> GetResourceElements(string uri)
    {
        if (string.IsNullOrEmpty(uri))
            throw new NullReferenceException("Schema Url cannot be empty");
        if (uri.EndsWith(".json"))
            uri = Regex.Replace(uri, "\\/[A-Za-z0-9]*\\.json", "");
        var elements = uri.TrimEnd('/').Split('/');
        if (elements.Length < 2)
            throw new Exception("The schema must be in the form <name>/<version>. Example: start-project/1.0");
        return new Tuple<string, string>(elements[^2], elements[^1]);
    }
}

public class IdGenerator : IIdGenerator
{
    public string GenerateId(string prefix) => $"{prefix}{Guid.NewGuid()}";

    /// <summary>Deterministic GUID from a foreign id (SHA-1 folded into a v4-shaped GUID).</summary>
    public string GenerateIdForForeignId(string foreignId)
    {
        var hash = System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes(foreignId));
        var guidBytes = new byte[16];
        Array.Copy(hash, guidBytes, 16);
        guidBytes[8] = (byte)((guidBytes[8] & 0xBF) | 0x80);
        guidBytes[7] = (byte)((guidBytes[7] & 0x4F) | 0x40);
        return new Guid(guidBytes).ToString();
    }
}

/// <summary>
/// Serves the command-schema catalogue from <c>{PathRoot}/{name}/{version}/{File}</c> and reads the
/// `x-*` facts off each file: `x-source` (the owning component → queue), `x-scope` (tenant-sendable
/// or platform-only) and the BEST 0.9.6 `impact` annotation. Fails CLOSED on an unreadable file —
/// the command vanishes from the catalogue rather than being served unclassified.
/// </summary>
public class SchemaProvider(AppSettings appSettings, IResourceLocator fileLocator) : ISchemaProvider
{
    public string GetSchema(string schema, string version)
    {
        var filePath = $"{appSettings.Schema.PathRoot}/{schema}/{version}/{appSettings.Schema.File}";
        if (fileLocator.Exists(filePath))
            return fileLocator.ReadAllText(filePath);
        throw new FileNotFoundException("specified schema not found");
    }

    public string GetReferencedSchema(string path)
    {
        if (fileLocator.Exists(path))
            return fileLocator.ReadAllText(path);
        throw new FileNotFoundException($"Reference schema {path} not found");
    }

    public IEnumerable<string> GetReferences()
    {
        var references = $"{appSettings.Schema.PathRoot}/{appSettings.Schema.References}";
        try
        {
            return fileLocator.ListFiles(references, "*.json").ToList();
        }
        catch (DirectoryNotFoundException)
        {
            return [];
        }
    }

    public IEnumerable<SchemaInfo> GetAvailableSchemas()
    {
        var pathRoot = appSettings.Schema.PathRoot;
        try
        {
            return fileLocator.ListFiles(pathRoot, appSettings.Schema.File)
                .Select(f =>
                {
                    var parts = Path.GetRelativePath(pathRoot, f)
                        .Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]);
                    return (schema: parts[0], version: parts[1], filePath: f);
                })
                .Where(x => !string.Equals(x.schema, appSettings.Schema.References, StringComparison.OrdinalIgnoreCase))
                .GroupBy(x => x.schema)
                .Select(g =>
                {
                    var versions = g.Select(x => x.version).Order().ToList();
                    var latestFile = g.OrderByDescending(x => x.version).First().filePath;
                    var (description, title, source, scope, impact, workspace) = ReadMetadata(latestFile);
                    return new SchemaInfo(g.Key, versions, description, title, source, scope, impact, workspace);
                })
                .OrderBy(s => s.Name)
                .ToList();
        }
        catch (DirectoryNotFoundException)
        {
            throw new Exception($"The directory specified in Schema.PathRoot does not exist: {pathRoot}");
        }
    }

    private (string? description, string? title, string? source, string? scope, JsonElement? impact, string? workspace) ReadMetadata(string filePath)
    {
        try
        {
            using var doc = JsonDocument.Parse(fileLocator.ReadAllText(filePath));
            var root = doc.RootElement;
            var description = root.TryGetProperty("description", out var d) ? d.GetString() : null;
            var title = root.TryGetProperty("title", out var t) ? t.GetString() : null;
            var source = root.TryGetProperty("x-source", out var s) ? s.GetString() : null;
            var scope = root.TryGetProperty("x-scope", out var sc) ? sc.GetString() : null;
            // Cloned because the JsonDocument is disposed when this method returns.
            JsonElement? impact = root.TryGetProperty("impact", out var imp) && imp.ValueKind == JsonValueKind.Object
                ? imp.Clone()
                : null;
            var workspace = root.TryGetProperty("x-workspace", out var w) && w.ValueKind == JsonValueKind.String ? w.GetString() : null;
            return (description, title, source, scope, impact, workspace);
        }
        catch
        {
            // Unreadable schema ⇒ no scope ⇒ platform-only. Fail closed.
            return (null, null, null, null, null, null);
        }
    }
}
