using Contracts;
using Contracts.Model;

namespace Services;

/// <summary>
/// Turning a `gt1…` bearer token into the scope it grants — the check both hosts make (2026-09-17).
///
/// The signature only proves the link was minted here. Whether the share is still LIVE is the Share document's word,
/// and it is asked on EVERY request: revoking a link stops the next call, not the next token expiry. The token's own
/// claims are then held against that document — a token whose project or tenant is not the share's is refused, so a
/// signed token can never be replayed against a different scope.
///
/// Every refusal is the same sentence to the caller. Which of them it was belongs in the log, not in the answer: a
/// reader learns nothing about whether a share exists, has expired, or was revoked.
/// </summary>
public static class GuestGrantResolver
{
    public const string Refusal = "This link is no longer valid.";

    public sealed record Outcome(bool Ok, GuestGrant Grant, string? LogReason, bool StoreUnavailable = false)
    {
        public static Outcome No(string reason, bool storeUnavailable = false) =>
            new(false, new GuestGrant(string.Empty, string.Empty, string.Empty, DateTimeOffset.MinValue), reason, storeUnavailable);
    }

    /// <summary>Null when the header is not a guest token at all — the caller should leave the scheme to others.</summary>
    public static bool LooksLikeGuestToken(string? token) =>
        !string.IsNullOrWhiteSpace(token) && token.StartsWith(GuestAccessToken.Prefix, StringComparison.Ordinal);

    public static async Task<Outcome> ResolveAsync(string? token, AppSettings settings, IDataReader reader, DateTimeOffset now)
    {
        if (!settings.SharingEnabled) return Outcome.No("sharing is off");
        if (!GuestAccessToken.TryValidate(token, settings.SharingSigningSecret, now, out var grant))
            return Outcome.No("invalid or expired guest token");

        var (ok, share) = await reader.TryGetShareAsync(grant.TenantId, grant.ShareId);
        if (!ok) return Outcome.No("the share store could not be read", storeUnavailable: true);

        // Only a PROJECT share opens the guest surface, said by name: a video link (2026-10-01) plays one video and a storyboard
        // link (2026-10-04) shows one board, and any kind added later stays shut until someone decides otherwise here.
        if (share is null || !share.IsProject || !share.IsLive(now.UtcDateTime)
            || !string.Equals(share.ProjectId, grant.ProjectId, StringComparison.OrdinalIgnoreCase)
            || (!string.IsNullOrWhiteSpace(share.TenantId) && !string.Equals(share.TenantId, grant.TenantId, StringComparison.OrdinalIgnoreCase)))
            return Outcome.No($"share {grant.ShareId} is not live for the project the token names");

        return new Outcome(true, grant, null);
    }
}
