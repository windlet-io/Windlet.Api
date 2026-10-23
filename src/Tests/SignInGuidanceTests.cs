using System.Security.Cryptography;
using System.Text;
namespace Tests;

/// <summary>
/// The sign-in guidance is the spec's text, not ours: every BEST service carries it verbatim, and best-validate fails a
/// manifest whose note differs. The manifest and device hashes are of the texts in BEST 0.9.15 (discovery.json $defs/signInGuidance/$defs/0.9.15); the token hash is of Synion's own text, ahead of the spec (SignInGuidance.Token). A
/// failure here means someone reworded a constant - put the spec's words back; they change only with a spec release,
/// and then these hashes change with them.
/// </summary>
[TestFixture]
public class SignInGuidanceTests
{
    private static string Sha256(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    [TestCase("manifest", "f4fae4863b6e6dad8e860ee9c9ddf2539f51a85e78e5532fc192f6079c14feef")]
    [TestCase("device", "6a02f240afa06de9eb34ee37dbdc2be1d176d551ada6c1ad4c398a62a5295cb5")]
    [TestCase("token", "f7b193128f659fb4649bb9434e97464e2d048cf61ac0cf23fc2582b19e9abf43")]
    public void The_texts_match_the_hashes_this_surface_pins(string part, string specSha256)
    {
        var text = part switch
        {
            "manifest" => global::Services.Queries.SignInGuidance.Manifest,
            "device" => global::Services.Queries.SignInGuidance.Device,
            _ => global::Services.Queries.SignInGuidance.Token,
        };
        Assert.That(Sha256(text), Is.EqualTo(specSha256), $"SignInGuidance.{part} is not the text this surface pins");
    }

    // 2026-09-24: "reading it back is not a leak" let an agent print the saved answer - the key in its own output, the session's
    // log and the model's context. The key is read by a program that never prints it; the loop guard stays word for word.
    [Test]
    public void The_token_text_has_the_key_read_without_printing_and_keeps_the_loop_guard()
    {
        var token = global::Services.Queries.SignInGuidance.Token;
        Assert.That(token, Does.Not.Contain("reading it back"), "reading the key back into the agent's own output is not harmless");
        Assert.That(token, Does.Contain("let a program read it from there and use it without printing it"));
        Assert.That(token, Does.Contain("printed in your own output"), "a key in the agent's own output is said, not explained away");
        Assert.That(token, Does.Contain("never write it into a file of the project"));
        Assert.That(token, Does.Contain("Never start another sign-in on your own for a credential you already hold"), "the guard against the re-registration loop");
    }

    // 2026-09-24: an account holds ONE key (the owner's call: the office's sign-in replaces the home machine's key, and the home
    // machine is told to sign in again). The text said "another name is another sign-in, kept apart" - never true here.
    [Test]
    public void The_token_text_says_the_account_holds_one_key()
    {
        var token = global::Services.Queries.SignInGuidance.Token;
        Assert.That(token, Does.Not.Contain("kept apart"));
        Assert.That(token, Does.Contain("This account holds one key at a time: a new sign-in, anywhere and under any name, replaces it"));
        Assert.That(token, Does.Contain("answered 401 and signs in again"));
    }

    // 2026-09-24: the list used to send VS Code to .vscode/mcp.json and Claude Code to .mcp.json - the files each client shares
    // with the project and has committed - so a live key went into version control.
    [Test]
    public void The_client_configurations_are_the_persons_own_files_never_the_projects()
    {
        var where = global::Services.Queries.OnboardingText.ClientConfigurations;
        var never = where.IndexOf("Never ", StringComparison.Ordinal);
        Assert.That(never, Is.GreaterThan(0), "the project files are named only to be refused");
        var offered = where[..never];
        foreach (var file in new[] { "~/.copilot/mcp-config.json", "%APPDATA%\\Code\\User\\mcp.json", "~/.config/Code/User/mcp.json", "~/Library/Application Support/Code/User/mcp.json", "~/.cursor/mcp.json", "~/.claude.json",
                     "%APPDATA%\\Claude\\claude_desktop_config.json", "~/Library/Application Support/Claude/claude_desktop_config.json" })
            Assert.That(offered, Does.Contain(file));
        // A bare file name is resolved against the working directory - the project (Copilot review, 2026-09-24).
        Assert.That(offered, Does.Not.Contain("Claude Desktop claude_desktop_config.json"), "every file is anchored at the person's home or profile");
        Assert.That(offered, Does.Not.Contain(".vscode").And.Not.Contain(".mcp.json"), "no file of the project is ever the place");
        Assert.That(where[never..], Does.Contain(".vscode/mcp.json").And.Contain(".mcp.json").And.Contain("committed"));
    }
}
