using System.Text.RegularExpressions;

namespace Services.Assistant;

/// <summary>
/// A provider's API key typed into the director's chat (2026-10-07, Synion.Docs#1): the words go to a model, so a key never does.
/// The console refuses to send one and points to the account page; this is the host's own guard for every other way words arrive
/// (an older page, a conversation kept from before the console refused them, a direct call).
/// </summary>
public static partial class TypedKeys
{
    public const string Removed = "[a key, removed: keys never go in the chat]";

    /// <summary>OpenAI's and Anthropic's keys (sk-…), ElevenLabs' (sk_…) and Google's (AIza…), as issued.</summary>
    [GeneratedRegex(@"(?<![A-Za-z0-9])(sk-[A-Za-z0-9_-]{20,}|sk_[A-Za-z0-9]{20,}|AIza[0-9A-Za-z_-]{35})")]
    private static partial Regex Shape();

    public static string? Redact(string? text) => string.IsNullOrEmpty(text) ? text : Shape().Replace(text, Removed);
}
