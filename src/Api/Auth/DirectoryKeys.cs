using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Windlet.Services;

namespace Windlet.Api.Auth;

/// <summary>
/// Someone a directory signed in: the provider's own ids of their directory and of them, never an email. <paramref name="Email"/> is for
/// showing; <paramref name="ProvenEmail"/> is the one the provider vouches for, the only one an account may be opened with, since an
/// account's email answers invitations and a directory's administrator can write any address on a person.
/// </summary>
public sealed record DirectoryIdentity(string Provider, string Directory, string Subject, string? Email, string? ProvenEmail)
{
    /// <summary>The account this identity opens when it is linked to none: the same one every time, so two first sign-ins at once open one account.</summary>
    public string OwnAccountId
    {
        get
        {
            var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"windlet-account|{Provider}|{Directory}|{Subject}"))[..16];
            bytes[6] = (byte)(bytes[6] & 0x0f | 0x80);
            bytes[8] = (byte)(bytes[8] & 0x3f | 0x80);
            return new Guid(bytes, bigEndian: true).ToString();
        }
    }
}

/// <summary>
/// One sign-in between its start and its return, kept by the browser it started in and sealed, so this host holds nothing: the state the
/// provider must bring back, the PKCE verifier, the nonce the token must carry, and what it is for.
/// </summary>
public sealed record DirectoryAttempt(
    string Provider, string Intent, string State, string Verifier, string Nonce, long ExpiresAt, string? Workspace = null, string? Account = null, string? Directory = null)
{
    public const string SignIn = "sign-in";
    /// <summary>A signed-in person signs in by their company's directory as the account they already have.</summary>
    public const string Link = "link";
    /// <summary>A workspace's owner connects it to their directory.</summary>
    public const string Connect = "connect";
}

/// <summary>The keys of Windlet's own sessions and sealed attempts, each derived from the token signing secret under a name of its own. No secret: no directory sign-in.</summary>
public sealed class DirectoryKeys(string secret)
{
    private readonly byte[] _session = Derive(secret, "windlet directory session");
    private readonly byte[] _attempt = Derive(secret, "windlet directory attempt");

    public bool Enabled { get; } = !string.IsNullOrWhiteSpace(secret);
    public IEnumerable<SecurityKey> SessionKeys => Enabled ? [new SymmetricSecurityKey(_session)] : [];

    public string Issue(string account, DirectoryIdentity identity, TimeSpan life, DateTime now)
    {
        var claims = new Dictionary<string, object>
        {
            ["sub"] = account, [DirectorySession.ProviderClaim] = identity.Provider, [DirectorySession.DirectoryClaim] = identity.Directory
        };
        if (identity.Email is { Length: > 0 } email) claims["email"] = email;
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = DirectorySession.Issuer,
            Audience = DirectorySession.Audience,
            Claims = claims,
            NotBefore = now,
            IssuedAt = now,
            Expires = now + life,
            SigningCredentials = new SigningCredentials(new SymmetricSecurityKey(_session), SecurityAlgorithms.HmacSha256)
        });
    }

    public string Seal(DirectoryAttempt attempt)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(attempt);
        return $"{Base64UrlEncoder.Encode(payload)}.{Base64UrlEncoder.Encode(HMACSHA256.HashData(_attempt, payload))}";
    }

    /// <summary>The attempt this browser started, or null: forged, changed, older than its time, or not the one the provider answered.</summary>
    public DirectoryAttempt? Open(string? sealedAttempt, string? state, DateTimeOffset now)
    {
        if (!Enabled || sealedAttempt?.Split('.') is not [var body, var mac] || string.IsNullOrEmpty(state)) return null;
        try
        {
            var payload = Base64UrlEncoder.DecodeBytes(body);
            if (!CryptographicOperations.FixedTimeEquals(Base64UrlEncoder.DecodeBytes(mac), HMACSHA256.HashData(_attempt, payload))) return null;
            var attempt = JsonSerializer.Deserialize<DirectoryAttempt>(payload);
            return attempt is not null && now.ToUnixTimeSeconds() < attempt.ExpiresAt
                && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(attempt.State), Encoding.UTF8.GetBytes(state)) ? attempt : null;
        }
        catch (Exception e) when (e is FormatException or JsonException)
        {
            return null;
        }
    }

    private static byte[] Derive(string secret, string name) =>
        HKDF.DeriveKey(HashAlgorithmName.SHA256, Encoding.UTF8.GetBytes(secret), 32, info: Encoding.UTF8.GetBytes(name));
}
