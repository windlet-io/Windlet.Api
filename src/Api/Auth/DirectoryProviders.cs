using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Windlet.Contracts;
using Windlet.Contracts.Model;
using Windlet.Services;
using Windlet.Services.Platform;

namespace Windlet.Api.Auth;

/// <summary>
/// The two directories' sign-in (OpenID Connect, the authorization code with PKCE): where the person is sent, and what their provider says
/// of them once they are back, read off an ID token whose signature, issuer, audience, time and nonce are checked here. An account of no
/// company (a personal Microsoft account, a Gmail address) has no directory and is refused.
/// </summary>
public sealed class DirectoryProviders(AppSettings settings, IHttpClientFactory http, ILogger<DirectoryProviders> logger)
{
    public const string ClientName = "directory";
    /// <summary>The directory every personal Microsoft account is in.</summary>
    private const string PersonalMicrosoft = "9188040d-6c67-4c5b-b112-36a304b66dad";
    private const string MicrosoftLogin = "https://login.microsoftonline.com";

    private readonly Dictionary<string, (IList<SecurityKey> Keys, DateTime ReadAt)> _keys = [];
    private readonly SemaphoreSlim _reading = new(1, 1);

    public string CallbackUrl => $"{settings.SiteUrl.TrimEnd('/')}/signin/callback";

    /// <summary>The providers this host can sign in with, in the order the form offers them.</summary>
    public IReadOnlyList<string> Offered => string.IsNullOrWhiteSpace(settings.BestAuth.TokenSigningSecret)
        ? []
        : new[] { DirectoryNames.Microsoft, DirectoryNames.Google }.Where(p => Client(p) is { ClientId.Length: > 0, ClientSecret.Length: > 0 }).ToArray();

    private DirectoryClientSettings Client(string provider) => provider == DirectoryNames.Google ? settings.DirectorySignIn.Google : settings.DirectorySignIn.Microsoft;

    /// <summary>The provider's page. A directory already known is named, so a guest of it signs in as its guest and not in their own.</summary>
    public string AuthorizeUrl(DirectoryAttempt attempt)
    {
        var google = attempt.Provider == DirectoryNames.Google;
        var query = new Dictionary<string, string?>
        {
            ["client_id"] = Client(attempt.Provider).ClientId,
            ["response_type"] = "code",
            ["redirect_uri"] = CallbackUrl,
            ["scope"] = "openid email profile",
            ["state"] = attempt.State,
            ["nonce"] = attempt.Nonce,
            ["code_challenge_method"] = "S256",
            ["code_challenge"] = Base64UrlEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(attempt.Verifier))),
            ["prompt"] = "select_account",
            [google ? "hd" : "response_mode"] = google ? attempt.Directory ?? "*" : "query"
        };
        return QueryHelpers.AddQueryString(google ? "https://accounts.google.com/o/oauth2/v2/auth" : $"{Microsoft(attempt)}/oauth2/v2.0/authorize", query);
    }

    private static string Microsoft(DirectoryAttempt attempt) => $"{MicrosoftLogin}/{attempt.Directory ?? "organizations"}";

    /// <summary>Who signed in, or why nobody did, in words for them.</summary>
    public async Task<(DirectoryIdentity? Identity, string? Refusal)> RedeemAsync(DirectoryAttempt attempt, string code, CancellationToken ct)
    {
        var google = attempt.Provider == DirectoryNames.Google;
        var said = DirectoryNames.Said(attempt.Provider);
        var unconfirmed = $"{said} did not confirm the sign-in. Try again.";
        var client = Client(attempt.Provider);
        if (await IdTokenAsync(attempt, client, google, said, code, ct) is not { } idToken) return (null, unconfirmed);

        JsonWebToken token;
        try { token = new JsonWebToken(idToken); }
        catch (ArgumentException) { return (null, unconfirmed); }
        var tenant = Claim(token, "tid")?.ToLowerInvariant();
        var keys = await KeysAsync(google ? "https://www.googleapis.com/oauth2/v3/certs" : $"{MicrosoftLogin}/organizations/discovery/v2.0/keys", token.Kid, ct);
        var result = await new JsonWebTokenHandler().ValidateTokenAsync(idToken, new TokenValidationParameters
        {
            ValidIssuers = google ? ["https://accounts.google.com", "accounts.google.com"] : [$"{MicrosoftLogin}/{tenant}/v2.0"],
            ValidAudience = client.ClientId,
            ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
            IssuerSigningKeys = keys,
            RequireSignedTokens = true,
            RequireExpirationTime = true,
            ClockSkew = TimeSpan.FromMinutes(2)
        });
        if (!result.IsValid || !Same(Claim(token, "nonce"), attempt.Nonce))
        {
            logger.LogWarning("A {Provider} ID token was refused: {Reason}", said, result.IsValid ? "its nonce" : result.Exception?.GetType().Name);
            return (null, unconfirmed);
        }

        var directory = google ? Claim(token, "hd")?.ToLowerInvariant() : Guid.TryParseExact(tenant, "D", out _) && tenant != PersonalMicrosoft ? tenant : null;
        var subject = Claim(token, google ? "sub" : "oid");
        if (directory is null || subject is null)
            return (null, google
                ? "That Google account is not in a company's Google Workspace. Use your work account, or sign in with your email."
                : "That Microsoft account is not in a company's directory. Use your work account, or sign in with your email.");
        if (attempt.Directory is { } asked && asked != directory)
            return (null, $"That {said} account is in another directory than this workspace's. Choose the account of the company the workspace belongs to.");
        // A guest is in the directory only where the directory was asked for by name: one who names it themselves would speak for a company not theirs.
        if (attempt.Directory is null && !google && Claim(token, "idp") is { } home && !home.Contains(directory, StringComparison.OrdinalIgnoreCase))
            return (null, "You are a guest in that company's directory. Use the account of the company you work for, or sign in with your email.");
        var email = Emails.Normalise(Claim(token, "email"));
        var proven = email is not null && (google
            ? IsTrue(token, "email_verified") && email.EndsWith("@" + directory, StringComparison.Ordinal)
            : IsTrue(token, "xms_edov"));
        return (new DirectoryIdentity(attempt.Provider, directory, subject, email ?? Emails.Normalise(Claim(token, "preferred_username")), proven ? email : null), null);
    }

    private async Task<string?> IdTokenAsync(DirectoryAttempt attempt, DirectoryClientSettings client, bool google, string said, string code, CancellationToken ct)
    {
        try
        {
            using var form = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = client.ClientId,
                ["client_secret"] = client.ClientSecret,
                ["grant_type"] = "authorization_code",
                ["code"] = code,
                ["redirect_uri"] = CallbackUrl,
                ["code_verifier"] = attempt.Verifier
            });
            using var response = await http.CreateClient(ClientName).PostAsync(google ? "https://oauth2.googleapis.com/token" : $"{Microsoft(attempt)}/oauth2/v2.0/token", form, ct);
            using var answer = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            if (response.IsSuccessStatusCode) return Text(answer.RootElement, "id_token");
            // The provider's error code alone: its description repeats ids of the person's sign-in.
            logger.LogWarning("{Provider} refused a sign-in's code: {Status} {Error}", said, (int)response.StatusCode, Text(answer.RootElement, "error"));
            return null;
        }
        catch (Exception e) when (e is HttpRequestException or JsonException || e is TaskCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning("{Provider} could not be reached for a sign-in: {Error}", said, e.GetBaseException().Message);
            throw new PlatformUnavailableException($"{said} could not be reached; try again in a moment.");
        }
    }

    /// <summary>The provider's signing keys, kept for six hours; a key id not among them reads them again, at most once a minute.</summary>
    private async Task<IList<SecurityKey>> KeysAsync(string url, string? kid, CancellationToken ct)
    {
        await _reading.WaitAsync(ct);
        try
        {
            var held = _keys.GetValueOrDefault(url);
            var age = DateTime.UtcNow - held.ReadAt;
            if (held.Keys is { Count: > 0 } && (age < TimeSpan.FromMinutes(1) || age < TimeSpan.FromHours(6) && held.Keys.Any(k => k.KeyId == kid))) return held.Keys;
            var keys = new JsonWebKeySet(await http.CreateClient(ClientName).GetStringAsync(url, ct)).GetSigningKeys();
            _keys[url] = (keys, DateTime.UtcNow);
            return keys;
        }
        catch (Exception e) when (e is HttpRequestException or ArgumentException || e is TaskCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning("A directory's signing keys could not be read from {Url}: {Error}", url, e.GetBaseException().Message);
            throw new PlatformUnavailableException("The sign-in could not be checked; try again in a moment.");
        }
        finally
        {
            _reading.Release();
        }
    }

    private static bool Same(string? said, string expected) =>
        said is not null && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(said), Encoding.UTF8.GetBytes(expected));
    private static string? Claim(JsonWebToken token, string name) => token.TryGetClaim(name, out var claim) && claim.Value is { Length: > 0 } value ? value : null;
    private static bool IsTrue(JsonWebToken token, string name) => Claim(token, name) is { } value && (value == "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase));
    private static string? Text(JsonElement answer, string name) =>
        answer.ValueKind == JsonValueKind.Object && answer.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
