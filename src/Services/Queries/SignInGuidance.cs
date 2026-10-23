namespace Services.Queries;

/// <summary>
/// The BEST sign-in guidance: what an agent does at each step of signing a person in. <see cref="Manifest"/> and
/// <see cref="Device"/> are the spec's texts for the version the manifest declares (SPEC.md "Sign-in Guidance",
/// discovery.json <c>$defs/signInGuidance</c>), carried VERBATIM as the authentication block's <c>note</c> and the device
/// answer's <c>note</c>: best-validate fails a manifest whose note differs, so never reword them here. <see cref="Token"/>,
/// first in the token answer's <c>note</c>, is SYNION'S OWN text, ahead of the spec (see the note on it). All three are
/// pinned by hash in <c>SignInGuidanceTests</c>: a change here is deliberate, and the test's hash moves with it.
/// </summary>
public static class SignInGuidance
{
    // <see cref="Token"/> is AHEAD of the spec (2026-09-24): with the spec's token text ("a credential that appears there is
    // leaked and must be replaced"), Copilot read the answer it had saved, saw the key in its own output, judged it leaked
    // and re-registered without end, asking the person to approve again and again. This wording says what a leak is and
    // that the agent never starts another sign-in on its own. Proposed to the spec once proven here; the manifest and
    // device texts are the spec's words for the version the manifest declares.
    // Revised later the same day: it called reading the key back "not a leak", but an agent that prints the saved answer
    // puts the key into its own output - the session's log and the model's context. Now a program reads the key and uses
    // it without printing it; a key that shows anyway is said once and left to the person, and the agent still never
    // starts another sign-in of its own. And it said "another name is another sign-in, kept apart", which is not what this
    // service does: an account holds ONE key (the owner's call, 2026-09-24: signing in at the office replaces the home
    // machine's key, and the home machine being told to sign in again is fine and expected), so the text says exactly that.

    public const string Manifest =
        "For you, the agent, not the person: read this manifest with an HTTP request; never show it to them or open it in a browser. When the person asks you to sign them in, POST a form to deviceAuthorizationUrl with client_id set to your software's name, and give them the link it answers (verification_uri_complete, or verification_uri and user_code) to open in their own browser, where they sign in and approve you. Never open that link yourself or in a browser you control, never sign in for them, and never ask for a password. Then poll tokenUrl, no faster than interval. Its answer carries a secret credential: save it straight to your client's credential store or to a file only the person can read, under the name the person gave this service (its host if they gave none), and never put it in a message, a command or any output: read the rest of the answer without it.";

    public const string Device =
        "Give the person this link, verification_uri_complete (or verification_uri and user_code), to open in their own browser, where they sign in and approve you. Never open it yourself or in a browser you control: approving is theirs. Then poll tokenUrl no faster than interval, with a form of grant_type=urn:ietf:params:oauth:grant-type:device_code, device_code and client_id. Its answer carries a secret credential: save it straight to your client's credential store or to a file only the person can read, under the name the person gave this service (its host if they gave none), and never put it in a message, a command or any output: read the rest of the answer without it.";

    public const string Token =
        "The credential is a secret. Keep it in your client's configuration or credential store, under the name the person gave this service (its host if they gave none). This account holds one key at a time: a new sign-in, anywhere and under any name, replaces it, and a connection still holding the old key is answered 401 and signs in again. Receiving this answer is not a leak: save it as it arrived, and from then on let a program read it from there and use it without printing it - never repeat the credential in a message, a command or any output, and never write it into a file of the project. If it has appeared anyway - shown to the person, printed in your own output, or written anywhere but its store - say so once, and the person decides whether to revoke it on the service and sign in again. Never start another sign-in on your own for a credential you already hold. If your client cannot store it, say so instead of showing it.";
}
