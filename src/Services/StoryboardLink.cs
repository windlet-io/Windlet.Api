using System.Security.Cryptography;
using System.Text;

namespace Services;

/// <summary>
/// A production's storyboard link (2026-10-04): <c>{SiteUrl}/b/{LinkId}{Signature}</c>, 16 characters — the video link's scheme
/// (<see cref="VideoLink"/>) under its own prefix, so a key of one kind can never open the other.
/// <para><c>LinkId</c> = the first 10 characters of base64url(SHA-256("sb1:" + productionId + "|" + shareId)) — a hash of the
/// production and the share. The edge writes it on share-storyboard, the event carries it, the read model stores it: it is
/// the lookup half, and it opens nothing alone.</para>
/// <para><c>Signature</c> = the first 6 characters of base64url(HMAC-SHA256(secret, "sb1." + LinkId)), under the same
/// <c>Sharing:TokenSigningSecret</c> as every share link. Minted at read time for the owner and checked on every public read;
/// never stored, never on an event, never logged.</para>
/// </summary>
public static class StoryboardLink
{
    public const int LinkIdLength = 10;
    public const int SignatureLength = 6;
    public const int KeyLength = LinkIdLength + SignatureLength;
    private const string Domain = "sb1";

    public static string LinkIdFor(string productionId, string shareId) =>
        Base64Url(SHA256.HashData(Encoding.UTF8.GetBytes($"{Domain}:{productionId.Trim().ToLowerInvariant()}|{shareId.Trim().ToLowerInvariant()}")))[..LinkIdLength];

    public static string Sign(string linkId, string secret) =>
        Base64Url(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes($"{Domain}.{linkId}")))[..SignatureLength];

    /// <summary>The key that follows /b/ in the link: the lookup half and its signature.</summary>
    public static string KeyFor(string linkId, string secret) => linkId + Sign(linkId, secret);

    /// <summary>The shape a URL segment must have before anything is looked up: 16 characters of [A-Za-z0-9_-].</summary>
    public static bool LooksLikeKey(string? key) => key is { Length: KeyLength } && key.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    /// <summary>True only for a well-formed key whose signature was minted here, for a storyboard; <paramref name="linkId"/> is then what to look up.</summary>
    public static bool TryParse(string? key, string secret, out string linkId)
    {
        linkId = string.Empty;
        if (string.IsNullOrWhiteSpace(secret) || !LooksLikeKey(key)) return false;
        var id = key![..LinkIdLength];
        if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(key[LinkIdLength..]), Encoding.ASCII.GetBytes(Sign(id, secret)))) return false;
        linkId = id;
        return true;
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
