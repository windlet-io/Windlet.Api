using System.Globalization;
using System.Text;
using Contracts.Model.Composing;

namespace Services;

/// <summary>
/// The brief as a PROMPT a person hands to their own assistant (2026-09-17).
///
/// The production page has had a "Copy as a prompt" button since the brief shipped, and it built the text in the
/// browser. A guest who reads a shared project through the API — their agent, not their browser — had no way to get
/// the same thing: it could read `brief.request`, `brief.summary` and `brief.decisions` and had to invent the wrapper
/// itself, which is how a shared brief comes back as the agent's paraphrase instead of the words that were written.
///
/// The GUEST wording is the one that lives here, because the guest surface is the one that serves it. It never says
/// BasedOn: the source production is in someone else's account, so the only honest instruction is to start afresh in
/// the reader's own. The owner's page keeps building its own wording in the browser — a different prompt, one
/// implementation each, nothing duplicated between them.
/// </summary>
public static class BriefPrompt
{
    /// <summary>What the guest's "Copy as a prompt" puts on the clipboard, or null when the production has no brief.</summary>
    public static string? ForGuest(BriefDto? brief)
    {
        if (brief is null) return null;

        var sb = new StringBuilder();
        sb.Append("Using Sudio (my MCP connection), make a new tutorial video for MY platform, starting from this brief that ")
          .Append("someone shared with me. Their project is not in my account, so do NOT use BasedOn: start-production in my own ")
          .Append("project, record-brief there with this brief adapted to what I say below, and then produce it ")
          .Append("(produce-a-tutorial). Confirm with me before you spend anything.\n\n");

        sb.Append("What was asked last time:\n").Append(brief.Request).Append("\n\n");
        sb.Append("How it was made:\n").Append(brief.Summary);

        var decisions = brief.Decisions ?? [];
        if (decisions.Count > 0)
        {
            sb.Append("\n\nDecisions along the way:");
            foreach (var d in decisions)
                sb.Append("\n- ").Append(When(d.At)).Append(": ").Append(d.Text);
        }

        sb.Append("\n\nWhat I want different this time:\n(write here)");
        return sb.ToString();
    }

    /// <summary>The page shows the reader's own locale; a wire value has none, so it is written the one way everywhere: UTC.</summary>
    private static string When(DateTime at) =>
        DateTime.SpecifyKind(at, DateTimeKind.Utc).ToString("d MMM HH:mm 'UTC'", CultureInfo.InvariantCulture);
}
