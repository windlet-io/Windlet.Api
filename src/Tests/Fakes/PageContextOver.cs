using System.Text.Json;
using System.Text.Json.Nodes;
using Api.Baas.Services;
using Services.Assistant;
using Services.Queries;

namespace Tests.Fakes;

/// <summary>
/// The BaaS's get-page-context over a test's own BEST answers (2026-10-21): the director asks the page in one read, and the BaaS builds it
/// from the reads a test already answers (get-production, get-project, list-presence...). Every other call goes to the test's surface as it
/// is, so what the director and the page read is what the test seeded.
/// </summary>
public sealed class PageContextOver(IBestSurface inner) : IBestSurface
{
    private const string Prefix = "queries/" + PageContextQueries.Schema;
    private static readonly RealSchemaProvider Schemas = new();

    public async Task<BestAnswer> GetAsync(string tenantId, string path, AssistantCredential credential, CancellationToken ct)
    {
        if (!path.StartsWith(Prefix, StringComparison.Ordinal)) return await inner.GetAsync(tenantId, path, credential, ct);
        var args = (path.Split('?', 2) is [_, var query] ? query : "").Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(pair => pair.Split('=', 2))
            .ToDictionary(kv => Uri.UnescapeDataString(kv[0]), kv => kv.Length > 1 ? Uri.UnescapeDataString(kv[1]) : null, StringComparer.OrdinalIgnoreCase);
        if (PageContextQueries.ViewOf(args) is not { } view) return new BestAnswer(400, """{"error":{"code":"INVALID_PARAMETER"}}""");
        async Task<JsonObject?> Read(string q)
        {
            var answer = await inner.GetAsync(tenantId, $"queries/{q}", credential, ct);
            if (!answer.Ok) return null;
            try { return JsonNode.Parse(answer.Body) as JsonObject; } catch (JsonException) { return null; }
        }
        var context = await PageContextQueries.BuildAsync(Read, tenantId, credential.Person, view, BestWorkflowCatalogue.Names(WorkflowSurface.Tenant), _ => true,
            command => Schemas.GetAvailableSchemas().FirstOrDefault(s => string.Equals(s.Name, command, StringComparison.OrdinalIgnoreCase))?.Workspace);
        return new BestAnswer(200, context.ToJsonString());
    }

    public Task<BestAnswer> PostCommandAsync(string tenantId, JsonObject cloudEvent, AssistantCredential credential, CancellationToken ct) =>
        inner.PostCommandAsync(tenantId, cloudEvent, credential, ct);
}
