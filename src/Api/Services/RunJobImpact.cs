using System.Text.Json;
using Windlet.Contracts;
using Windlet.Services.Platform;

namespace Windlet.Api.Services;

/// <summary>
/// run-job's impact as the catalogue serves it (spec#318). The schema file says financial, since an order off the account's own machines
/// is billed; while market.own_nodes_only holds nothing is charged (get-menu's charged is false), so the impact is the job's alone and
/// says so, rather than have a client ask about money no order costs. Unread settings leave the file's, as get-menu says charged then.
/// </summary>
public static class RunJobImpact
{
    public const string Schema = "run-job";

    public const string UnchargedWarning = "Nothing is charged while get-menu's charged is false (market.own_nodes_only), so this asks the person about the job, not money: it runs their image on a machine of this account, or of the workspace on its route, until it ends, DeadlineSeconds passes or stop-job stops it. Send it once the person has agreed to run it; with best-cli and no terminal, pass --yes.";

    private static readonly JsonElement Uncharged = JsonSerializer.SerializeToElement(new
    {
        categories = new[] { "operations" },
        confirmation = "recommended",
        warning = UnchargedWarning
    });

    /// <summary>Whether an order is charged, as get-menu's charged says it.</summary>
    public static async Task<bool> ChargedAsync(IAccountStore accounts)
    {
        var (read, set) = await accounts.TryGetPlatformSettingsAsync();
        return !(read && PlatformSettings.OwnNodesOnly(set));
    }

    /// <summary>The served schema with the impact it has while nothing is charged.</summary>
    public static string Uncharge(string served) =>
        System.Text.Json.Nodes.JsonNode.Parse(served) is System.Text.Json.Nodes.JsonObject doc && doc["impact"] is not null
            ? WithImpact(doc)
            : served;

    private static string WithImpact(System.Text.Json.Nodes.JsonObject doc)
    {
        doc["impact"] = System.Text.Json.Nodes.JsonNode.Parse(Uncharged.GetRawText());
        return doc.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    /// <summary>The impact to serve for a command: run-job's own while nothing is charged, otherwise the schema file's.</summary>
    public static JsonElement? For(string schema, JsonElement? impact, bool charged) =>
        !charged && impact is not null && string.Equals(schema, Schema, StringComparison.OrdinalIgnoreCase) ? Uncharged : impact;
}
