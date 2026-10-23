namespace Contracts.Model.Accounting;

/// <summary>A share's lifecycle: live until revoked; <c>expired</c> is DERIVED at read time from <see cref="ShareDto.ExpiresAt"/>, never stored.</summary>
public static class ShareStatus
{
    public const string Live = "live";
    public const string Revoked = "revoked";
    public const string Expired = "expired";
    /// <summary>A production's video or storyboard link whose production or project was archived, or that has nothing ready to show: DERIVED at read time.</summary>
    public const string Ended = "ended";
}

/// <summary>
/// What a share opens: a whole project for a guest (2026-09-15), one production's video (2026-10-01), or one production's
/// storyboard (2026-10-04). Only a PROJECT share opens the guest surface: every check that grants it names the project kind
/// explicitly, so a kind added later can never pass for one.
/// </summary>
public static class ShareKinds
{
    public const string Project = "project";
    public const string Production = "production";
    public const string Storyboard = "storyboard";
}

/// <summary>
/// The share read model (docType Share, 2026-09-15): one document per share link, id = the share id the caller minted, in
/// the TENANT's partition. Projected by Synion.Synchroniser from Synion.Accounting's Sharing aggregate (ProjectSharedV1,
/// ProductionSharedV1, StoryboardSharedV1, ShareRevokedV1). It carries NO secret: the guest token and a video or storyboard
/// link's signature are minted at read time from these facts.
/// </summary>
public class ShareDto
{
    public string Id { get; set; } = string.Empty;
    public string DocType { get; set; } = "Share";
    public string TenantId { get; set; } = string.Empty;
    /// <summary>null on the project shares written before video links (2026-10-01): read <see cref="KindOrProject"/>.</summary>
    public string? Kind { get; set; }
    public string ProjectId { get; set; } = string.Empty;
    /// <summary>A video or storyboard link: the production whose newest ready render, or storyboard, it shows.</summary>
    public string? ProductionId { get; set; }
    /// <summary>A video or storyboard link: the lookup half of its key (a hash of the production and the share); opens nothing alone.</summary>
    public string? LinkId { get; set; }
    /// <summary>The owner's own note ("for Marta at Acme"): DATA, never served to the guest.</summary>
    public string? Label { get; set; }
    /// <summary>live | revoked (stored). Use <see cref="EffectiveStatus"/>.</summary>
    public string Status { get; set; } = ShareStatus.Live;
    public DateTime CreatedAt { get; set; }
    /// <summary>A project share's end; null on a video or storyboard link, which has none.</summary>
    public DateTime? ExpiresAt { get; set; }
    public DateTime? RevokedAt { get; set; }
    /// <summary>Where the link was sent by email and when (Sudio.Docs#8), oldest first, as the one flat JSON field the Synchroniser writes: the owner's own data, served to their reads only.</summary>
    public string? SentToJson { get; set; }
    private List<ShareSendDto>? _sentTo;
    [System.Text.Json.Serialization.JsonIgnore]
    public List<ShareSendDto> SentTo { get => _sentTo ??= Composing.Flat.Parse<List<ShareSendDto>>(SentToJson) ?? []; set => _sentTo = value; }
    /// <summary>The last send the mail provider refused for good (the address and the provider's status); null once a later send is taken.</summary>
    public string? LastSendError { get; set; }

    /// <summary>The kind, "project" for a share written before kinds existed. Never read "not a production's" as "a project's": ask <see cref="IsProject"/>.</summary>
    public string KindOrProject => string.IsNullOrWhiteSpace(Kind) ? ShareKinds.Project : Kind.Trim().ToLowerInvariant();
    /// <summary>The one kind that opens the guest surface (a whole project, read-only).</summary>
    public bool IsProject => string.Equals(KindOrProject, ShareKinds.Project, StringComparison.Ordinal);
    public bool IsProduction => string.Equals(KindOrProject, ShareKinds.Production, StringComparison.Ordinal);
    public bool IsStoryboard => string.Equals(KindOrProject, ShareKinds.Storyboard, StringComparison.Ordinal);

    public bool IsRevoked => string.Equals(Status, ShareStatus.Revoked, StringComparison.OrdinalIgnoreCase);

    /// <summary>A guest may read through this share right now: not revoked and not past its expiry (a video or storyboard link has none).</summary>
    public bool IsLive(DateTime nowUtc) => !IsRevoked && (ExpiresAt is not { } expires || nowUtc < expires);

    public string EffectiveStatus(DateTime nowUtc) =>
        IsRevoked ? ShareStatus.Revoked : IsLive(nowUtc) ? ShareStatus.Live : ShareStatus.Expired;
}

/// <summary>One send of a share's link by email (Sudio.Docs#8): the address and when the mail provider took it.</summary>
public class ShareSendDto
{
    public string Email { get; set; } = string.Empty;
    public DateTime At { get; set; }
    public string SendId { get; set; } = string.Empty;
}

/// <summary>
/// Where a video or storyboard link's key leads (docType ShareLink, 2026-10-01): id = the link id, in the PLATFORM's partition,
/// because the public page knows the key and never the tenant. Written once by the Synchroniser; the Share document decides.
/// </summary>
public class ShareLinkDto
{
    public string Id { get; set; } = string.Empty;
    public string DocType { get; set; } = "ShareLink";
    public string TenantId { get; set; } = string.Empty;
    public string ShareId { get; set; } = string.Empty;
}
