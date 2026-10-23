using CloudEventData;
using Contracts;
using Contracts.Model;
using Contracts.Model.Accounting;

namespace Tests.Fakes;

public class FakeDataReader : IDataReader
{
    public UserProfile? FakeUserProfile { get; set; } = new UserProfile { LicenseName = "Beta" };
    public bool FailProfileRead { get; set; }

    /// <summary>More accounts by id (a workspace's, a second person's): consulted before <see cref="FakeUserProfile"/>, which answers for any other id.</summary>
    public Dictionary<string, UserProfile> Profiles { get; } = new(StringComparer.OrdinalIgnoreCase);

    public Task<(bool Success, UserProfile? Profile)> TryGetUserProfileAsync(string tenantId)
        => Task.FromResult(FailProfileRead || FailProfileReadsOf.Contains(tenantId) ? (false, (UserProfile?)null) : (true, Profiles.TryGetValue(tenantId, out var p) ? p : FakeUserProfile));
    /// <summary>These accounts' profiles fail to read, the others' read: a gate passes, a later read in the same call fails.</summary>
    public HashSet<string> FailProfileReadsOf { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The key lookup fails outright (the store is unreachable).</summary>
    public bool FailKeyLookup { get; set; }

    /// <summary>The fake profile's key opens the fake profile's account; any other hash opens none.</summary>
    /// <summary>How many searches for a key's account were made (each one fans out over every partition in the store).</summary>
    public int KeyLookups { get; private set; }

    public Task<(bool Success, string? TenantId)> TryFindTenantByApiKeyHashAsync(string apiKeyHash)
        => Task.FromResult<(bool Success, string? TenantId)>(++KeyLookups > 0 && FailKeyLookup
            ? (false, null)
            : (true, Profiles.Values.FirstOrDefault(x => x.OpensWith(apiKeyHash))?.Id ?? (FakeUserProfile is { } p && p.OpensWith(apiKeyHash) ? p.Id : null)));

    public Task<bool> TryValidateApiKeyAsync(string tenantId, string apiKeyHash)
        // The real store resolves the key INSIDE the tenant partition: a key is only ever valid for the
        // tenant it was issued to, never for another tenant's route - and, like the store, never for a closed account.
        => Task.FromResult((Profiles.TryGetValue(tenantId, out var other) && string.Equals(other.Id, tenantId, StringComparison.Ordinal) && other.OpensWith(apiKeyHash))
            || (FakeUserProfile is { } p && string.Equals(p.Id, tenantId, StringComparison.Ordinal) && p.OpensWith(apiKeyHash)));

    // ── shared workspaces (Synion.Docs#94): Member documents by (workspace, person), invitations in the platform's partition ──
    public List<MemberDto> Members { get; set; } = [];
    public List<InvitationDto> Invitations { get; set; } = [];
    public bool FailMemberRead { get; set; }
    /// <summary>These people's Member documents fail to read, the others' read.</summary>
    public HashSet<string> FailMemberReadsOf { get; } = new(StringComparer.OrdinalIgnoreCase);

    public Task<(bool Success, MemberDto? Member)> TryGetMemberAsync(string workspaceId, string personId)
        => Task.FromResult(FailMemberRead || FailMemberReadsOf.Contains(personId) ? (false, (MemberDto?)null) : (true, Members.FirstOrDefault(m => string.Equals(m.WorkspaceId, workspaceId, StringComparison.OrdinalIgnoreCase) && string.Equals(m.MemberId, personId, StringComparison.OrdinalIgnoreCase))));
    public Task<(bool Success, MemberDto[] Members)> TryGetMembersAsync(string workspaceId)
        => Task.FromResult((true, Members.Where(m => string.Equals(m.WorkspaceId, workspaceId, StringComparison.OrdinalIgnoreCase)).OrderBy(m => m.Role == "owner" ? 0 : 1).ThenBy(m => m.CreatedAt).ToArray()));
    public Task<(bool Success, MembershipDto[] Memberships)> TryGetMembershipsAsync(string personId)
        => Task.FromResult((true, Members.Where(m => string.Equals(m.MemberId, personId, StringComparison.OrdinalIgnoreCase))
            .Select(m => new MembershipDto { Id = $"membership:{m.WorkspaceId}", DocType = "Membership", WorkspaceId = m.WorkspaceId, Role = m.Role, Name = m.Name, CreatedAt = m.CreatedAt }).ToArray()));
    public Task<(bool Success, InvitationDto? Invitation)> TryGetInvitationAsync(string invitationId)
        => Task.FromResult((true, Invitations.FirstOrDefault(i => string.Equals(i.Id, invitationId, StringComparison.OrdinalIgnoreCase))));
    public Task<(bool Success, InvitationDto[] Invitations)> TryGetInvitationsForEmailAsync(string email)
        => Task.FromResult((true, Invitations.Where(i => string.Equals(i.Email, email, StringComparison.OrdinalIgnoreCase)).OrderByDescending(i => i.CreatedAt).ToArray()));
    public List<ChangeDto> Changes { get; set; } = [];
    public Task<(bool Success, ChangeDto[] Changes)> TryGetChangesAsync(string tenantId, string? projectId, string? productionId, int size)
        => Task.FromResult((true, Changes.Where(c => string.Equals(c.TenantId, tenantId, StringComparison.OrdinalIgnoreCase)
            && (productionId is null || c.ProductionId == productionId) && (projectId is null || c.ProjectId == projectId))
            .OrderByDescending(c => c.CreatedAt).Take(size).ToArray()));
    public Task<(bool Success, InvitationDto[] Invitations)> TryGetUnsentInvitationsAsync(DateTime now, int size)
        => Task.FromResult((true, Invitations.Where(i => i.IsWaiting(now) && i.EmailedAt is null && i.EmailError is null).OrderBy(i => i.CreatedAt).Take(size).ToArray()));
    public Task<(bool Success, InvitationDto[] Invitations)> TryGetPendingInvitationsOfWorkspaceAsync(string workspaceId)
        => Task.FromResult((true, Invitations.Where(i => string.Equals(i.WorkspaceId, workspaceId, StringComparison.OrdinalIgnoreCase) && i.Status == "pending")
            .OrderByDescending(i => i.CreatedAt).Take(200).ToArray()));
    public Task<(bool Success, long Count)> TryCountInvitationsByAsync(string workspaceId, string invitedBy, DateTime since)
        => Task.FromResult((true, (long)Invitations.Count(i => string.Equals(i.WorkspaceId, workspaceId, StringComparison.OrdinalIgnoreCase)
            && string.Equals(i.InvitedBy, invitedBy, StringComparison.OrdinalIgnoreCase) && i.CreatedAt >= since)));

    public List<Contracts.Model.Composing.ProjectDto> Projects { get; set; } = [];
    public List<Contracts.Model.Composing.AssetDto> Assets { get; set; } = [];

    public Task<(bool Success, Contracts.Model.Composing.ProjectDto[] Projects)> TryGetProjectsAsync(string tenantId, string status, int size)
        => Task.FromResult((true, Projects.Where(p => p.TenantId == tenantId && (status == "active" ? p.IsActive : p.Status == status)).OrderByDescending(p => p.StartedAt).Take(size).ToArray()));

    public Task<(bool Success, Contracts.Model.Composing.ProjectDto? Project)> TryGetProjectAsync(string tenantId, string projectId)
        => Task.FromResult((true, Projects.FirstOrDefault(p => p.TenantId == tenantId && p.Id == projectId)));

    public List<Contracts.Model.Composing.ProductionDto> Productions { get; set; } = [];
    /// <summary>A brief as the projector writes it (camelCase inside the flat JSON): what a production needs before the edge lets it render.</summary>
    public const string SomeBriefJson = "{\"request\":\"Make a short tutorial of the API keys page for new developers.\",\"summary\":\"Goal: a new developer creates a key and knows where to paste it. Start /settings/keys; open settings, create, copy. Language en, tone clear, voice neutral, look warm, no music.\",\"recordedAt\":\"2026-09-16T10:00:00Z\",\"decisions\":[{\"at\":\"2026-09-16T10:04:00Z\",\"text\":\"Warm look instead of clean: clean felt cold for onboarding.\"}]}";
    public Contracts.Model.Accounting.ActivityDto Activity { get; set; } = new();
    public Task<(bool Success, Contracts.Model.Accounting.ActivityDto Activity)> TryGetActivityAsync(string tenantId) => Task.FromResult((true, Activity));

    /// <summary>Narrows on status the way the store does — before the page is cut, "open" meaning every state but archived.</summary>
    public Task<(bool Success, Contracts.Model.Composing.ProductionDto[] Productions)> TryGetProductionsAsync(string tenantId, string? projectId, int size, string? status = null, string? language = null, string? audience = null, string? client = null)
        => Task.FromResult((true, Productions
            .Where(x => x.TenantId == tenantId && (projectId is null || x.ProjectId == projectId))
            .Where(x => (language is null || x.Language == language) && (audience is null || x.Audience == audience) && (client is null || x.Client == client))
            .Where(x => status is null
                || (status == "open"
                    ? !string.Equals(x.Status, "archived", StringComparison.OrdinalIgnoreCase)
                    : string.Equals(x.Status, status, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(x => x.StartedAt).Take(size).ToArray()));
    /// <summary>Called before every production read: a test lands a fold between two reads, the way the projector does.</summary>
    public Action? OnProductionRead { get; set; }
    public Task<(bool Success, Contracts.Model.Composing.ProductionDto? Production)> TryGetProductionAsync(string tenantId, string productionId)
    {
        OnProductionRead?.Invoke();
        return Task.FromResult((true, Productions.FirstOrDefault(x => x.TenantId == tenantId && x.Id == productionId)));
    }

    /// <summary>Pages the same way the store does — newest first, the cursor being the last asset of the page — so a test can prove a caller reads past page one.</summary>
    public Task<(bool Success, Contracts.Model.Composing.AssetDto[] Assets)> TryGetNarrationsByHashAsync(string tenantId, IReadOnlyCollection<string> audioHashes) =>
        Task.FromResult((true, Assets.Where(a => a.TenantId == tenantId && a.Kind == "narration" && a.Status == "ready" && a.PurgedAt is null
                && (a.AudioHash ?? a.Narration?.AudioHash) is { } h && audioHashes.Contains(h)).OrderByDescending(a => a.CreatedAt).ToArray()));

    public Task<Contracts.Model.Composing.AssetPage> TryGetAssetsAsync(string tenantId, string? projectId, string? productionId, string? kind, string? status, int size, string? cursor, string? key, string? tag, string? source = null)
    {
        if (FailStoryboardRead && kind == "storyboard") return Task.FromResult(new Contracts.Model.Composing.AssetPage(false, [], null, 0));
        var matching = Assets
            .Where(a => a.TenantId == tenantId && a.ProjectId == projectId
                        && (productionId is null || a.ProductionId == productionId)
                        && (kind is null || a.Kind == kind) && (status is null || a.Status == status)
                        && (key is null || a.ModuleKey == key) && (tag is null || (a.Tags ?? []).Contains(tag))
                        && (source is null || a.Source == source))
            .OrderByDescending(a => a.CreatedAt).ThenByDescending(a => a.Id, StringComparer.Ordinal).ToArray();
        var after = Contracts.Model.Composing.AssetCursor.Read(cursor);
        var rest = after is null
            ? matching
            : matching.SkipWhile(a => !(new DateTimeOffset(DateTime.SpecifyKind(a.CreatedAt, DateTimeKind.Utc)).ToUnixTimeMilliseconds() == after.Value.CreatedAtMs && a.Id == after.Value.Id)).Skip(1).ToArray();
        var page = rest.Take(size).ToArray();
        var next = page.Length == size && rest.Length > size
            ? Contracts.Model.Composing.AssetCursor.Write(page[^1].CreatedAt, page[^1].Id)
            : null;
        return Task.FromResult(new Contracts.Model.Composing.AssetPage(true, page, next, matching.Length));
    }

    /// <summary>Whatever a test says is unused — the rule itself is the store's, and is exercised against a real index.</summary>
    public List<Contracts.Model.Composing.UnusedAsset> Unused { get; set; } = [];
    public Task<(bool Success, Contracts.Model.Composing.UnusedAsset[] Assets)> TryGetUnusedAssetsAsync(DateTime olderThan, int size)
        => Task.FromResult((true, Unused.Where(u => u.Asset.CreatedAt < olderThan).Take(size).ToArray()));

    /// <summary>Ready renders with no transcript naming them, the same anti-joins the store does — and the same frugality:
    /// never a silent render with nothing written beside it, never one of an account that is closed. A captioned render IS
    /// listed (2026-09-18): its words are read off the .srt, free.</summary>
    public Task<(bool Success, Contracts.Model.Composing.AssetDto[] Renders)> TryGetRendersWithoutWordsAsync(DateTime olderThan, int size)
    {
        var withWords = Assets.Where(a => a.Kind == "transcript" && a.PurgedAt is null && a.SourceAssetId is not null)
            .Select(a => a.SourceAssetId!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var gone = Accounts.Where(a => a.ClosedAt is not null).Select(a => a.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var renders = Assets
            .Where(a => a.Kind == "render" && a.Status == "ready" && a.PurgedAt is null && a.ExpiresAt is null
                     && a.CreatedAt < olderThan && !withWords.Contains(a.Id)
                     && (a.CaptionsBytes is > 0 || a.HasAudio != false) && !gone.Contains(a.TenantId))
            .OrderBy(a => a.CreatedAt).Take(size).ToArray();
        return Task.FromResult((true, renders));
    }

    public List<UserProfile> Accounts { get; set; } = [];
    /// <summary>When set, the accounts cannot be read: the reads that need them to apply a rule must fail, not guess.</summary>
    public bool AccountsFail { get; set; }
    public Task<(bool Success, UserProfile[] Accounts)> TryGetAccountsAsync(int size)
        => Task.FromResult(AccountsFail ? (false, Array.Empty<UserProfile>()) : (true, Accounts.OrderByDescending(a => a.BillingStart).Take(size).ToArray()));
    public List<SupportMessageDto> SupportMessages { get; set; } = [];
    public Task<(bool Success, SupportMessageDto[] Messages)> TryGetSupportThreadAsync(string tenantId, int size)
        => Task.FromResult((true, SupportMessages.Where(m => m.TenantId == tenantId).OrderBy(m => m.At).Take(size).ToArray()));
    public Task<(bool Success, SupportMessageDto[] Feedbacks)> TryGetFeedbacksAsync(int size)
        => Task.FromResult((true, SupportMessages.Where(m => m.DocType == "Feedback").OrderByDescending(m => m.At).Take(size).ToArray()));
    public Task<(bool Success, SupportMessageDto[] Messages)> TryGetSupportMessagesAsync(int size)
        => Task.FromResult((true, SupportMessages.OrderByDescending(m => m.At).Take(size).ToArray()));

    public Contracts.Model.Accounting.ActivityDto PlatformActivity { get; set; } = new();
    public Task<(bool Success, Contracts.Model.Accounting.ActivityDto Activity)> TryGetPlatformActivityAsync() => Task.FromResult((true, PlatformActivity));

    public bool FailWorkRead { get; set; }
    public Task<(bool Success, Contracts.Model.Composing.WorkInFlight[] Work)> TryGetWorkInFlightAsync(DateTime pendingSince, DateTime readySince) =>
        Task.FromResult(FailWorkRead ? (false, Array.Empty<Contracts.Model.Composing.WorkInFlight>()) : (true, Assets.Where(a => a.Source is not ("upload" or "import")).GroupBy(a => a.Kind).Select(g => new Contracts.Model.Composing.WorkInFlight(g.Key,
            g.LongCount(a => a.Status == "pending" && a.CreatedAt >= pendingSince),
            g.Where(a => a.Status == "pending" && a.CreatedAt >= pendingSince).Select(a => (DateTime?)a.CreatedAt).Min(),
            g.LongCount(a => a.Status == "ready" && a.ReadyAt >= readySince))).ToArray()));

    /// <summary>The store's rule: expired, unpurged, and with a key the janitor can name (a storyboard has none of its own: never listed).</summary>
    public Task<(bool Success, Contracts.Model.Composing.AssetDto[] Assets)> TryGetExpiredAssetsAsync(DateTime asOf, int size)
        => Task.FromResult((true, Assets.Where(a => a.ExpiresAt is { } x && x <= asOf && a.PurgedAt is null && !string.IsNullOrWhiteSpace(a.StorageKey)).OrderBy(a => a.ExpiresAt).Take(size).ToArray()));

    public List<Contracts.Model.Writing.ScriptDto> Scripts { get; set; } = [];
    public Task<(bool Success, Contracts.Model.Writing.ScriptDto? Script)> TryGetScriptAsync(string tenantId, string scriptId)
        => Task.FromResult((true, Scripts.FirstOrDefault(s => s.TenantId == tenantId && s.Id == scriptId)));
    public List<Contracts.Model.Capturing.SessionDto> Sessions { get; set; } = [];
    public Task<(bool Success, Contracts.Model.Capturing.SessionDto? Session)> TryGetSessionAsync(string tenantId, string sessionId)
        => Task.FromResult((true, Sessions.FirstOrDefault(s => s.TenantId == tenantId && s.Id == sessionId)));
    public Task<(bool Success, Contracts.Model.Capturing.SessionDto[] Sessions)> TryGetSessionsAsync(string tenantId, int size)
        => Task.FromResult((true, Sessions.Where(s => s.TenantId == tenantId).OrderByDescending(s => s.RequestedAt).Take(size).ToArray()));

    public Task<(bool Success, Contracts.Model.Writing.ScriptDto[] Scripts)> TryGetScriptsAsync(string tenantId, string? projectId, int size)
        => Task.FromResult((true, Scripts.Where(s => s.TenantId == tenantId && (projectId is null || s.ProjectId == projectId)).OrderByDescending(s => s.CreatedAt).Take(size).ToArray()));

    /// <summary>The looks a platform had written for itself (design-look): documents, unlike the studio's four.</summary>
    public List<Contracts.Model.Composing.LookDto> Looks { get; set; } = [];

    public Task<(bool Success, Contracts.Model.Composing.LookDto? Look)> TryGetLookAsync(string tenantId, string lookId)
        => Task.FromResult((true, Looks.FirstOrDefault(l => l.TenantId == tenantId && l.Id == lookId)));

    public Task<(bool Success, Contracts.Model.Composing.LookDto[] Looks)> TryGetLooksAsync(string tenantId, string? projectId, int size)
        => Task.FromResult((true, Looks.Where(l => l.TenantId == tenantId && (projectId is null || l.ProjectId == projectId)).OrderByDescending(l => l.CreatedAt).Take(size).ToArray()));

    /// <summary>Every asset id read one at a time, in order: a test can hold an enricher to reading each distinct asset once.</summary>
    public List<string> AssetReads { get; } = [];
    public Task<(bool Success, Contracts.Model.Composing.AssetDto? Asset)> TryGetAssetAsync(string tenantId, string assetId)
    {
        AssetReads.Add(assetId);
        return Task.FromResult((true, Assets.FirstOrDefault(a => a.TenantId == tenantId && a.Id == assetId)));
    }

    public bool FailTranscriptRead { get; set; }
    public Task<(bool Success, Contracts.Model.Composing.AssetDto[] Assets)> TryGetDerivedAsync(string tenantId, string sourceAssetId, int size)
        => Task.FromResult(FailTranscriptRead ? (false, Array.Empty<Contracts.Model.Composing.AssetDto>()) : (true, Assets
            .Where(a => a.TenantId == tenantId && string.Equals(a.SourceAssetId, sourceAssetId, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(a => a.CreatedAt).Take(size).ToArray()));
    public Task<(bool Success, Contracts.Model.Composing.AssetDto[] Transcripts)> TryGetTranscriptsAsync(string tenantId, string? sourceAssetId, DateTime? createdAfter, int size)
        => Task.FromResult(FailTranscriptRead ? (false, Array.Empty<Contracts.Model.Composing.AssetDto>()) : (true, Assets
            .Where(a => a.TenantId == tenantId && a.Kind == "transcript"
                        && (sourceAssetId is null || string.Equals(a.SourceAssetId, sourceAssetId, StringComparison.OrdinalIgnoreCase))
                        && (createdAfter is null || a.CreatedAt >= createdAfter))
            .OrderByDescending(a => a.CreatedAt).Take(size).ToArray()));

    public Task<(bool Success, DateTime[] Times)> TryGetOldestStartedAsync(string tenantId, string kind, DateTime createdAfter, int take)
        => Task.FromResult(FailStoryboardRead && kind == "storyboard" ? (false, Array.Empty<DateTime>()) : (true, Assets
            .Where(a => a.TenantId == tenantId && a.Kind == kind && a.CreatedAt >= createdAfter && !(kind == "storyboard" && a.DrawsNothing == true))
            .Select(a => a.CreatedAt).OrderBy(t => t).Take(take).ToArray()));

    public Task<(bool Success, long Renders, long Seconds)> TryGetFinishedVideoAsync(string tenantId, DateTime readyAfter)
    {
        var cut = Assets.Where(a => a.TenantId == tenantId && a.Kind == "render" && a.Status == "ready" && a.Source == "renderer" && a.ReadyAt >= readyAfter).ToList();
        return Task.FromResult((true, (long)cut.Count, (long)cut.Sum(a => a.DurationSeconds ?? 0)));
    }

    public List<Contracts.Model.Publishing.PublicationDto> Publications { get; set; } = [];
    public Task<(bool Success, Contracts.Model.Publishing.PublicationDto[] Publications)> TryGetPublicationsAsync(string tenantId, string? projectId, string? productionId, int size)
        => Task.FromResult((true, Publications.Where(x => x.TenantId == tenantId && (projectId is null || x.ProjectId == projectId) && (productionId is null || x.ProductionId == productionId)).OrderByDescending(x => x.CreatedAt).Take(size).ToArray()));
    public Task<(bool Success, Contracts.Model.Publishing.PublicationDto? Publication)> TryGetPublicationAsync(string tenantId, string publicationId)
        => Task.FromResult((true, Publications.FirstOrDefault(x => x.TenantId == tenantId && x.Id == publicationId)));

    /// <summary>The share links of projects (Accounting's Sharing projection): read by the guest token handler on every guest request.</summary>
    public List<ShareDto> Shares { get; set; } = [];
    public bool FailShareRead { get; set; }
    public Task<(bool Success, ShareDto? Share)> TryGetShareAsync(string tenantId, string shareId)
        => Task.FromResult(FailShareRead ? (false, (ShareDto?)null) : (true, Shares.FirstOrDefault(s => string.Equals(s.TenantId, tenantId, StringComparison.OrdinalIgnoreCase) && string.Equals(s.Id, shareId, StringComparison.OrdinalIgnoreCase))));
    public Task<(bool Success, ShareDto[] Shares)> TryGetSharesAsync(string tenantId, string? projectId, int size, string? productionId = null, string? kind = null)
        => Task.FromResult(FailShareRead ? (false, Array.Empty<ShareDto>()) : (true, Shares.Where(s => string.Equals(s.TenantId, tenantId, StringComparison.OrdinalIgnoreCase) && (projectId is null || string.Equals(s.ProjectId, projectId, StringComparison.OrdinalIgnoreCase)) && (productionId is null || string.Equals(s.ProductionId, productionId, StringComparison.OrdinalIgnoreCase)) && (kind is null || s.KindOrProject == kind)).OrderByDescending(s => s.CreatedAt).Take(size).ToArray()));

    // ── video and storyboard links (2026-10-01, 2026-10-04) ──
    public List<ShareLinkDto> ShareLinks { get; set; } = [];
    public Task<(bool Success, ShareLinkDto? Link)> TryGetShareLinkAsync(string linkId)
        => Task.FromResult(FailShareRead ? (false, (ShareLinkDto?)null) : (true, ShareLinks.FirstOrDefault(l => string.Equals(l.Id, linkId, StringComparison.Ordinal))));

    /// <summary>The store's rule: the newest READY render of the production whose file is still there, by readyAt then createdAt.</summary>
    public Task<(bool Success, Contracts.Model.Composing.AssetDto? Render)> TryGetNewestRenderAsync(string tenantId, string productionId)
        => Task.FromResult((true, Assets.Where(a => a.TenantId == tenantId && a.Kind == "render" && a.Status == "ready" && a.PurgedAt is null && string.Equals(a.ProductionId, productionId, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(a => a.ReadyAt ?? DateTime.MinValue).ThenByDescending(a => a.CreatedAt).FirstOrDefault()));

    /// <summary>Ready renders with no poster, the store's exclusions: never one carrying an expiry, never a closed account's.</summary>
    public Task<(bool Success, Contracts.Model.Composing.AssetDto[] Renders)> TryGetRendersWithoutPosterAsync(DateTime olderThan, int size)
    {
        var gone = Accounts.Where(a => a.ClosedAt is not null).Select(a => a.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return Task.FromResult((true, Assets
            .Where(a => a.Kind == "render" && a.Status == "ready" && a.PurgedAt is null && a.ExpiresAt is null && string.IsNullOrWhiteSpace(a.PosterStorageKey)
                     && a.CreatedAt < olderThan && !string.IsNullOrWhiteSpace(a.ProjectId) && !string.IsNullOrWhiteSpace(a.StorageKey) && !gone.Contains(a.TenantId))
            .OrderBy(a => a.CreatedAt).Take(size).ToArray()));
    }

    // ── storyboards (2026-10-04) ──
    public bool FailStoryboardRead { get; set; }

    /// <summary>The store's rule: the newest READY storyboard of the production that was not purged, by readyAt then createdAt.</summary>
    public Task<(bool Success, Contracts.Model.Composing.AssetDto? Storyboard)> TryGetNewestStoryboardAsync(string tenantId, string productionId)
        => Task.FromResult(FailStoryboardRead ? (false, (Contracts.Model.Composing.AssetDto?)null) : (true, Assets
            .Where(a => a.TenantId == tenantId && a.Kind == "storyboard" && a.Status == "ready" && a.PurgedAt is null && a.SourceAssetId is null && string.Equals(a.ProductionId, productionId, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(a => a.ReadyAt ?? DateTime.MinValue).ThenByDescending(a => a.CreatedAt).FirstOrDefault()));

    /// <summary>Every storyboard the tenant started since the moment, whatever became of it.</summary>
    public async Task<(bool Success, long Count)> TryCountStoryboardsAsync(string tenantId, DateTime createdAfter, IReadOnlyCollection<string>? besides = null)
    {
        // As a store answers: later, so commands checked together read the same count (Sudio.Docs#47).
        if (CountDelay > TimeSpan.Zero) await Task.Delay(CountDelay);
        return FailStoryboardRead ? (false, 0L) : (true, (long)Assets.Count(a => a.TenantId == tenantId && a.Kind == "storyboard" && a.CreatedAt >= createdAfter && a.DrawsNothing != true
            && !(besides ?? []).Contains(a.Id, StringComparer.OrdinalIgnoreCase)));
    }

    /// <summary>How long the storyboard count takes to answer (0 = at once).</summary>
    public TimeSpan CountDelay { get; set; }

    /// <summary>
    /// Every tenant's storyboards still pending AND supervised, not purged, oldest first — in the store's order of operations:
    /// the pending ones are cut into pages of <paramref name="size"/> FIRST, and the store's own loop keeps the supervised of each.
    /// </summary>
    public Task<(bool Success, long Count)> TryCountFilmsAsync(string tenantId, DateTime createdAfter)
        => Task.FromResult((true, (long)Assets.Count(a => a.TenantId == tenantId && a.Kind == "film" && a.CreatedAt >= createdAfter)));

    public Task<(bool Success, Contracts.Model.Composing.AssetDto[] Films)> TryGetFilmsInShootingAsync(int size)
    {
        var pending = Assets.Where(a => a.Kind == "film" && a.Status == "pending" && a.PurgedAt is null).OrderBy(a => a.CreatedAt).ThenBy(a => a.Id, StringComparer.Ordinal).ToArray();
        var read = 0;
        return DataReader.Elastic.ElasticDataReader.SupervisedAsync(size, () =>
        {
            var page = pending.Skip(read).Take(size).ToArray();
            read += page.Length;
            return Task.FromResult<Contracts.Model.Composing.AssetDto[]?>(page);
        }, a => a.Film is { Supervised: true });
    }

    public Task<(bool Success, Contracts.Model.Composing.AssetDto[] Assets)> TryGetAssetsForProductionsAsync(string kind, int size, DateTime readyAfter) =>
        Task.FromResult((true, Assets.Where(a => a.Kind == kind && a.Status == "ready" && a.PurgedAt is null && a.ReadyAt >= readyAfter && !string.IsNullOrEmpty(a.ForProductionId))
            .OrderByDescending(a => a.ReadyAt).ThenBy(a => a.Id, StringComparer.Ordinal).Take(size).ToArray()));

    public Task<(bool Success, Contracts.Model.Composing.AssetDto[] Boards)> TryGetBoardsInFilmFlowAsync(int size, DateTime after) =>
        Task.FromResult((true, Assets.Where(a => a.Kind == "storyboard" && a.Status == "ready" && a.PurgedAt is null && (a.ReadyAt >= after || a.FilmWantedAt >= after)
                && a.Storyboard is { KeyframesWanted: true } or { FilmWanted: true })
            .OrderByDescending(a => a.ReadyAt).ThenBy(a => a.Id, StringComparer.Ordinal).Take(size).ToArray()));

    public Task<(bool Success, Contracts.Model.Composing.AssetDto[] Storyboards)> TryGetStoryboardsInDesignAsync(int size)
    {
        var pending = Assets.Where(a => a.Kind == "storyboard" && a.Status == "pending" && a.PurgedAt is null)
            .OrderBy(a => a.CreatedAt).ThenBy(a => a.Id, StringComparer.Ordinal).ToArray();
        var read = 0;
        return DataReader.Elastic.ElasticDataReader.SupervisedStoryboardsAsync(size, () =>
        {
            if (FailStoryboardRead) return Task.FromResult<Contracts.Model.Composing.AssetDto[]?>(null);
            var page = pending.Skip(read).Take(size).ToArray();
            read += page.Length;
            return Task.FromResult<Contracts.Model.Composing.AssetDto[]?>(page);
        });
    }

    public List<AdminRegistrationDto> AdminRegistrations { get; set; } = [];
    public List<AdministratorDto> Administrators { get; set; } = [];
    public Task<(bool Success, AdminRegistrationDto? Registration)> TryGetAdminRegistrationAsync(string registrationId)
        => Task.FromResult(FailRegistrationRead ? (false, (AdminRegistrationDto?)null)
            : (true, AdminRegistrations.FirstOrDefault(r => string.Equals(r.Id, registrationId, StringComparison.OrdinalIgnoreCase))));
    public Task<(bool Success, AdminRegistrationDto[] Registrations)> TryGetPendingAdminRegistrationsAsync(int size)
        => Task.FromResult(FailRegistrationRead ? (false, Array.Empty<AdminRegistrationDto>())
            : (true, AdminRegistrations.Where(r => r.Status == RegistrationStatus.Pending && r.ExpiresAt > DateTime.UtcNow).OrderBy(r => r.CreatedAt).Take(size).ToArray()));
    public Task<(bool Success, AdministratorDto? Administrator)> TryGetAdministratorAsync(string adminId)
        => Task.FromResult((true, Administrators.FirstOrDefault(a => string.Equals(a.Id, adminId, StringComparison.OrdinalIgnoreCase))));
    public Task<(bool Success, AdministratorDto[] Administrators)> TryGetAdministratorsAsync(int size)
        => Task.FromResult((true, Administrators.OrderByDescending(a => a.ApiKeyGeneratedAt).Take(size).ToArray()));
    public Task<(bool Success, AdministratorDto? Administrator)> TryFindAdministratorByKeyHashAsync(string apiKeyHash)
        => Task.FromResult(FailKeyLookup ? (false, (AdministratorDto?)null) : (true, Administrators.SingleOrDefault(a => a.OpensWith(apiKeyHash))));

    public List<RegistrationDto> Registrations { get; set; } = [];
    public bool FailRegistrationRead { get; set; }

    public Task<(bool Success, RegistrationDto? Registration)> TryGetRegistrationAsync(string registrationId)
        => Task.FromResult(FailRegistrationRead
            ? (false, (RegistrationDto?)null)
            : (true, Registrations.FirstOrDefault(r => string.Equals(r.Id, registrationId, StringComparison.OrdinalIgnoreCase))));

    public Task<(bool Success, RegistrationDto? Registration)> TryGetPendingRegistrationByUserCodeAsync(string userCode)
        => Task.FromResult(FailRegistrationRead
            ? (false, (RegistrationDto?)null)
            : (true, Registrations.FirstOrDefault(r => r.Status == RegistrationStatus.Pending && r.ExpiresAt > DateTime.UtcNow
                                                     && string.Equals(Services.UserCode.Normalize(r.UserCode), userCode, StringComparison.Ordinal))));

    public Task<(bool Success, RegistrationDto[] Registrations)> TryGetRegistrationsOfAccountAsync(string tenantId, int size)
        => Task.FromResult(FailRegistrationRead
            ? (false, Array.Empty<RegistrationDto>())
            : (true, Registrations.Where(r => string.Equals(r.TenantId, tenantId, StringComparison.Ordinal)).OrderByDescending(r => r.CreatedAt).Take(size).ToArray()));
}

public class FakeCloudEventsHandler : ICloudEventsHandler
{
    public List<CloudEventRequest> ProcessedRequests { get; } = [];
    public Func<CloudEventRequest, Task<string>> ProcessCallback { get; set; } = _ => Task.FromResult(Guid.NewGuid().ToString());

    public async Task<string> Process(CloudEventRequest request, bool validate = true, CommandSender? sender = null)
    {
        ProcessedRequests.Add(request);
        return await ProcessCallback(request);
    }
}

public class FakeMessageSenderFactory(IMessageSender sender) : IMessageSenderFactory
{
    public IMessageSender Build(CloudEventRequest request) => sender;
}

/// <summary>Serves the REAL schema files from src/Api/Schemas, located by walking up from the test bin.</summary>
public class RealSchemaProvider : ISchemaProvider
{
    private readonly Services.SchemaProvider _inner;

    public RealSchemaProvider()
    {
        _inner = new Services.SchemaProvider(new AppSettings { Schema = new Schema { PathRoot = SchemasDir() } }, new Services.FileLocator());
    }

    public static string SchemasDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "Api", "Schemas")))
            dir = dir.Parent;
        if (dir is null) throw new DirectoryNotFoundException("could not locate src/Api/Schemas above the test bin folder");
        return Path.Combine(dir.FullName, "Api", "Schemas");
    }

    public string GetSchema(string schema, string version) => _inner.GetSchema(schema, version);
    public string GetReferencedSchema(string path) => _inner.GetReferencedSchema(path);
    public IEnumerable<string> GetReferences() => _inner.GetReferences();
    public IEnumerable<SchemaInfo> GetAvailableSchemas() => _inner.GetAvailableSchemas();
}
