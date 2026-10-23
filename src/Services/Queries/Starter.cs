namespace Services.Queries;

/// <summary>Who started a flow, as the process manager passes it on (Synion.Docs#98): "kind:id", or null when the document names none.</summary>
internal static class Starter
{
    public static string? Of(string? kind, string? id) =>
        string.IsNullOrWhiteSpace(kind) || string.IsNullOrWhiteSpace(id) ? null : $"{kind.Trim()}:{id.Trim()}";
}
