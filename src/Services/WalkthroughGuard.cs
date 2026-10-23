using CloudEventData;

namespace Services;

/// <summary>
/// Edge policy on a recording request — the part a static JSON schema cannot express. Returns null
/// when the request is acceptable, else the reason as a synchronous 400. Deliberately NOT mirrored in
/// the Capturer aggregate: validity is the aggregate's bar, quality-of-brief is edge policy (it may
/// change like configuration and leaves no event history).
/// </summary>
public static class WalkthroughGuard
{
    public static string? Check(string? schemaName, CloudEventRequest ce)
    {
        // A rehearsal (2026-10-04) walks the steps the recording will: held to the same gate, or a walk that rehearsed would be refused when recorded.
        // The one thing a rehearsal may be that a recording may not is SHORT (its schema takes 2 steps, the recording's 3): a navigate
        // and a pause is how an agent looks at a page before writing the rest. The count is each schema's; the still moment is here, for both.
        if (string.Equals(schemaName, "record-walkthrough", StringComparison.OrdinalIgnoreCase) || string.Equals(schemaName, "rehearse-walkthrough", StringComparison.OrdinalIgnoreCase))
            return CheckWalkthrough(ce, rehearsal: string.Equals(schemaName, "rehearse-walkthrough", StringComparison.OrdinalIgnoreCase));
        return null;
    }

    /// <summary>
    /// The brief gate for a recording and its rehearsal (the schemas already demand 3+ and 2+ steps): a walkthrough must hold still at least
    /// once, or there is nothing for a narration to land on — and the recording would still be spent.
    /// </summary>
    public static string? CheckWalkthrough(CloudEventRequest ce, bool rehearsal = false)
    {
        var data = ce.Data switch
        {
            System.Text.Json.Nodes.JsonObject o => o,
            string s => System.Text.Json.Nodes.JsonNode.Parse(s) as System.Text.Json.Nodes.JsonObject,
            null => null,
            _ => System.Text.Json.Nodes.JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(ce.Data)) as System.Text.Json.Nodes.JsonObject
        };
        if (data?["Steps"] is not System.Text.Json.Nodes.JsonArray steps) return null; // the schema says no to a missing array
        var kinds = steps.Select(s => s?["Kind"]?.GetValue<string>()?.Trim().ToLowerInvariant()).ToList();
        // A step with no Kind is not a step the schema knows (2026-10-04: a model sent { Action, Target } and was told, three times,
        // to add the pause it had already written): say nothing here and let the schema name the field that is wrong.
        if (kinds.Any(string.IsNullOrEmpty)) return null;
        if (kinds.Any(k => k is "pause" or "wait")) return null;
        const string still = "The walkthrough never holds still: add a pause (1–2 s) after each moment you will narrate, or a wait for the text the viewer must see.";
        // A rehearsal is free and the agent's own to mend (2026-10-05): sending it back to the person made the director ask what it could fix itself.
        return rehearsal
            ? $"{still} The recording will need those still moments, so the rehearsal holds them too: add the pause yourself and send it again, it is free."
            : $"{still} A recording without still moments gives the writer and the voice nothing to land on — agree the flow with the person you work for first.";
    }
}
