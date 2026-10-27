namespace Windlet.Services;

/// <summary>
/// The BEST sign-in guidance: what an agent does at each step of signing a person in, in the spec's words for 0.9.17 (the
/// newest set in discovery.json <c>$defs/signInGuidance</c>; a service carries the texts of the version it declares, or of a
/// later one). Carried VERBATIM as the authentication block's <c>note</c>, the device answer's <c>note</c> and the start of the
/// token answer's <c>note</c>: best-validate fails a manifest whose note differs, so never reword them here.
/// </summary>
public static class SignInGuidance
{
    public const string Manifest =
        "For you, the agent, not the person: read this manifest with an HTTP request; never show it to them or open it in a browser. When the person asks you to sign them in, first name the connection: one word of lowercase letters, digits and hyphens, made from what they called this service (acme payroll dev becomes acme-payroll-dev; its host if they gave no name), and ask them to confirm it before you go on. Then POST a form to deviceAuthorizationUrl with client_id set to your software's name and connection set to that name, and give them the link it answers (verification_uri_complete, or verification_uri and user_code) to open in their own browser, where they sign in and approve you. Never open that link yourself or in a browser you control, never sign in for them, and never ask for a password. Then poll tokenUrl, no faster than interval. Its answer carries a secret credential and, in name, the connection's name: save the credential straight to your client's credential store or to a file only the person can read, under that name, and never put it in a message, a command or any output: read the rest of the answer without it.";

    public const string Device =
        "Give the person this link, verification_uri_complete (or verification_uri and user_code), to open in their own browser, where they sign in and approve you. Never open it yourself or in a browser you control: approving is theirs. Then poll tokenUrl no faster than interval, with a form of grant_type=urn:ietf:params:oauth:grant-type:device_code, device_code and client_id. Its answer carries a secret credential and, in name, the connection's name: save the credential straight to your client's credential store or to a file only the person can read, under that name, and never put it in a message, a command or any output: read the rest of the answer without it.";

    public const string Token =
        "The credential is a secret. Keep it in your client's configuration or credential store, under the name in this answer, the connection the person named: another name is another sign-in, kept apart, with its own credential and its own permissions. Never repeat it in the conversation, in a message, a command or any output: read it from where you stored it. A transcript, commands and their output included, is not a secret store, and a credential that appears there is leaked and must be replaced. If your client cannot store it, say so instead of showing it.";

    /// <summary>What this platform adds after the token text: one key per account, where a person mints one themselves.</summary>
    public const string KeyModel =
        " This account holds one agent key at a time: a new sign-in, anywhere and under any name, replaces it, and a connection still holding the old key is answered 401 and signs in again. The person can mint a key themselves on their account page, where only they see it.";

    public const string McpKey =
        " The key is in access_token alone. In the mcp block the key's place is <access_token>. Build the client config with something that reads access_token from where you saved the answer, such as jq over the saved answer or your client's own credential store, so the key never appears in a command, in a file you write or in any output.";

    /// <summary>The shape of a connection's name (BEST 0.9.17).</summary>
    public static readonly System.Text.RegularExpressions.Regex ConnectionName = new("^[a-z0-9][a-z0-9-]{0,63}$", System.Text.RegularExpressions.RegexOptions.Compiled);
}
