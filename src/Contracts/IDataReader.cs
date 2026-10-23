using Contracts.Model.Accounting;

namespace Contracts;

/// <summary>
/// The read side of every Synion API host: the account read model (profile, API-key hash) and the
/// studio's read models (what each component projected). Tenant partition = the index prefix; a
/// reader never resolves an id outside the tenant it was given.
/// Every method returns <c>(Success, value)</c>: Success=false means the STORE could not answer,
/// never that the value is absent.
/// </summary>
public interface IDataReader
{
    Task<(bool Success, UserProfile? Profile)> TryGetUserProfileAsync(string tenantId);
    Task<bool> TryValidateApiKeyAsync(string tenantId, string apiKeyHash);

    /// <summary>
    /// The account a key opens, found by the key's hash: the tenants root answers it to an agent that kept only its key
    /// (BEST 0.9.16, Multi-Tenancy rule 6). Null when no account, or more than one, has that hash.
    /// </summary>
    Task<(bool Success, string? TenantId)> TryFindTenantByApiKeyHashAsync(string apiKeyHash);

    // ── shared workspaces (2026-10-14, Synion.Docs#94): the people of a workspace, a person's workspaces, the invitations ──
    /// <summary>One person's Member document in a workspace's partition — what every gate reads; (true, null) when they are not in it.</summary>
    Task<(bool Success, MemberDto? Member)> TryGetMemberAsync(string workspaceId, string personId);
    /// <summary>Everyone in a workspace, the owner first, then by when they joined.</summary>
    Task<(bool Success, MemberDto[] Members)> TryGetMembersAsync(string workspaceId);
    /// <summary>The workspaces a person belongs to (their Membership documents), by when they joined.</summary>
    Task<(bool Success, MembershipDto[] Memberships)> TryGetMembershipsAsync(string personId);
    /// <summary>One invitation by id, from the platform's partition.</summary>
    Task<(bool Success, InvitationDto? Invitation)> TryGetInvitationAsync(string invitationId);
    /// <summary>The invitations made to an email (lowercased), newest first, whatever their status.</summary>
    Task<(bool Success, InvitationDto[] Invitations)> TryGetInvitationsForEmailAsync(string email);
    /// <summary>The invitations a workspace made, newest first, whatever their status.</summary>
    /// <summary>
    /// A workspace's invitations not yet answered (status pending), newest first, at most 200: every WAITING one is among them
    /// (at most 50 wait at once, and a waiting one is newer than any expired one: they all live 14 days).
    /// </summary>
    Task<(bool Success, InvitationDto[] Invitations)> TryGetPendingInvitationsOfWorkspaceAsync(string workspaceId);
    /// <summary>How many invitations one person sent in one workspace since a moment, whatever became of them (Synion.Docs#96).</summary>
    Task<(bool Success, long Count)> TryCountInvitationsByAsync(string workspaceId, string invitedBy, DateTime since);
    /// <summary>The account's history (Synion.Docs#98), newest first: a production's, a project's, or all of it.</summary>
    Task<(bool Success, ChangeDto[] Changes)> TryGetChangesAsync(string tenantId, string? projectId, string? productionId, int size);
    /// <summary>The invitations still waiting whose email was neither sent nor refused (Synion.Docs#96), oldest first: the invitation process manager's work.</summary>
    Task<(bool Success, InvitationDto[] Invitations)> TryGetUnsentInvitationsAsync(DateTime now, int size);

    // ── the studio's projects and assets (Synion.Composer's projection) ──
    Task<(bool Success, Model.Composing.ProjectDto[] Projects)> TryGetProjectsAsync(string tenantId, string status, int size);
    Task<(bool Success, Model.Composing.ProjectDto? Project)> TryGetProjectAsync(string tenantId, string projectId);
    /// <summary>
    /// The productions (videos) of the tenant, newest first; projectId narrows to one project. The status narrows in the
    /// STORE rather than after the page is cut — "open" (not archived) is what list-productions asks for by default, and a
    /// project whose newest <c>size</c> videos are all archived would otherwise come back empty.
    /// </summary>
    Task<(bool Success, Model.Composing.ProductionDto[] Productions)> TryGetProductionsAsync(string tenantId, string? projectId, int size, string? status = null, string? language = null, string? audience = null, string? client = null);
    /// <summary>The account's activity so far, aggregated over its index at read time (see <see cref="Model.Accounting.ActivityDto"/>).</summary>
    Task<(bool Success, Model.Accounting.ActivityDto Activity)> TryGetActivityAsync(string tenantId);
    Task<(bool Success, Model.Composing.ProductionDto? Production)> TryGetProductionAsync(string tenantId, string productionId);

    /// <summary>One script by id from the tenant's scripts partition; (true, null) when absent.</summary>
    Task<(bool Success, Model.Writing.ScriptDto? Script)> TryGetScriptAsync(string tenantId, string scriptId);
    /// <summary>The tenant's scripts, newest first; projectId null = every project.</summary>
    Task<(bool Success, Model.Writing.ScriptDto[] Scripts)> TryGetScriptsAsync(string tenantId, string? projectId, int size);
    /// <summary>projectId null = the tenant library (assets with no project).</summary>
    /// <summary>One page of the library, newest first, with the cursor for the next and the total behind it. key / tag (describe-asset, 2026-09-18) narrow it to the asset holding that module key / the assets carrying that tag.</summary>
    Task<Model.Composing.AssetPage> TryGetAssetsAsync(string tenantId, string? projectId, string? productionId, string? kind, string? status, int size, string? cursor, string? key, string? tag, string? source = null);
    Task<(bool Success, Model.Composing.AssetDto? Asset)> TryGetAssetAsync(string tenantId, string assetId);
    /// <summary>
    /// The READY narration assets of THIS TENANT whose audio identity is one of <paramref name="audioHashes"/>
    /// (across projects since 2026-09-22): the speech already made that a new take can copy instead of buying again. The index is the
    /// tenant's, so nothing here can cross one.
    /// </summary>
    Task<(bool Success, Model.Composing.AssetDto[] Assets)> TryGetNarrationsByHashAsync(string tenantId, IReadOnlyCollection<string> audioHashes);
    /// <summary>
    /// The tenant's transcript assets (kind transcript, 2026-09-16), newest first: of ONE source asset when <paramref name="sourceAssetId"/>
    /// is given (the derived set a purge takes with it; the "already transcribed" refusal), created after a moment when
    /// <paramref name="createdAfter"/> is given (the per-day cap). The edge's frugality reads here.
    /// </summary>
    Task<(bool Success, Model.Composing.AssetDto[] Transcripts)> TryGetTranscriptsAsync(string tenantId, string? sourceAssetId, DateTime? createdAfter, int size);
    /// <summary>
    /// When the oldest <paramref name="take"/> items a daily limit counts were made, oldest first (Sudio.Docs#131: when the next one frees
    /// up). The same items the day's count counts: a storyboard version that drew nothing is not one. Only the times are read.
    /// </summary>
    Task<(bool Success, DateTime[] Times)> TryGetOldestStartedAsync(string tenantId, string kind, DateTime createdAfter, int take);
    /// <summary>The video the studio cut since a moment (Sudio.Docs#131): ready renders the renderer made, by when they became ready, and their seconds.</summary>
    Task<(bool Success, long Renders, long Seconds)> TryGetFinishedVideoAsync(string tenantId, DateTime readyAfter);

    /// <summary>
    /// Every asset made FROM one asset (its sourceAssetId), whatever its kind — the transcripts of a recording, the subtitle
    /// track attached to a brought-in render (2026-09-18): the set a purge takes with the parent, and what says a render
    /// already has a track. Newest first.
    /// </summary>
    Task<(bool Success, Model.Composing.AssetDto[] Assets)> TryGetDerivedAsync(string tenantId, string sourceAssetId, int size);

    // ── the looks a platform had written for itself (Synion.Designer's Styling, 2026-09-12) ──
    /// <summary>One look by id; (true, null) when absent. The studio's four are not documents — they are the static catalogue.</summary>
    Task<(bool Success, Model.Composing.LookDto? Look)> TryGetLookAsync(string tenantId, string lookId);
    /// <summary>The looks of one project (or of the whole tenant when projectId is null), newest first.</summary>
    Task<(bool Success, Model.Composing.LookDto[] Looks)> TryGetLooksAsync(string tenantId, string? projectId, int size);

    /// <summary>
    /// The janitor's work list, ACROSS tenants (the one read that spans partitions, served on the platform tenant's catalogue
    /// only): every asset whose <c>expiresAt</c> is at or before <paramref name="asOf"/> and that carries no <c>purgedAt</c>,
    /// oldest expiry first, at most <paramref name="size"/>. Only assets with a storage key: the janitor can name no other.
    /// </summary>
    Task<(bool Success, Model.Composing.AssetDto[] Assets)> TryGetExpiredAssetsAsync(DateTime asOf, int size);

    /// <summary>
    /// The janitor's OTHER work list: assets nothing points at any more, older than the cut-off, that carry no expiry
    /// of their own. Cross-tenant, like the expired list. Each entry says WHY it is unused, for the record and the log.
    /// </summary>
    Task<(bool Success, Model.Composing.UnusedAsset[] Assets)> TryGetUnusedAssetsAsync(DateTime olderThan, int size);

    /// <summary>
    /// The janitor's THIRD work list (2026-09-17): finished renders that nobody transcribed. Cross-tenant, oldest first.
    /// The recipes tell an agent to transcribe every final render, but a recipe is instruction, not enforcement — this is
    /// what makes the words a property of a finished video rather than a habit of well-behaved agents. A render carrying
    /// an expiry is skipped: it has been superseded or archived, and its words would go with it.
    /// </summary>
    Task<(bool Success, Model.Composing.AssetDto[] Renders)> TryGetRendersWithoutWordsAsync(DateTime olderThan, int size);

    /// <summary>
    /// One account's support thread — their messages and our replies, oldest first: the drawer on synion.io and
    /// the admin's expanded row read the same shape.
    /// </summary>
    Task<(bool Success, Model.Accounting.SupportMessageDto[] Messages)> TryGetSupportThreadAsync(string tenantId, int size);

    /// <summary>
    /// The admin's inbox: every account's FEEDBACK (never our own replies), newest first, ACROSS tenants —
    /// the janitor's cross-partition shape, served on the platform catalogue only.
    /// </summary>
    Task<(bool Success, Model.Accounting.SupportMessageDto[] Feedbacks)> TryGetFeedbacksAsync(int size);

    /// <summary>
    /// Every support message of every account — the feedback AND our replies — ACROSS tenants (the admin's lane,
    /// Synion.Docs#93): one read that says, per account, who spoke last. The <paramref name="size"/> NEWEST, so that a cap
    /// cuts the oldest conversations short, never the last word of a live one.
    /// </summary>
    Task<(bool Success, Model.Accounting.SupportMessageDto[] Messages)> TryGetSupportMessagesAsync(int size);

    /// <summary>
    /// Every account on the platform, newest first, ACROSS tenants (the platform catalogue only: the admin's user list).
    /// The key hash and the YouTube token ciphertext are on the document and must never leave the query that shapes it.
    /// </summary>
    Task<(bool Success, UserProfile[] Accounts)> TryGetAccountsAsync(int size);

    /// <summary>
    /// The whole studio's activity, aggregated over every tenant's partition at read time — the tenant-scoped
    /// <see cref="TryGetActivityAsync"/> with the platform's index pattern (the admin dashboard's "at a glance").
    /// </summary>
    Task<(bool Success, Model.Accounting.ActivityDto Activity)> TryGetPlatformActivityAsync();

    /// <summary>
    /// The studio's work in flight ACROSS tenants, by asset kind (Sudio.Docs#132, the public status): the jobs still waiting that
    /// began since <paramref name="pendingSince"/>, the oldest of them, and the jobs that became ready since <paramref name="readySince"/>.
    /// </summary>
    Task<(bool Success, Model.Composing.WorkInFlight[] Work)> TryGetWorkInFlightAsync(DateTime pendingSince, DateTime readySince);

    /// <summary>The publications (renders put on a video host; Synion.Publisher's projection), newest first; projectId / productionId narrow.</summary>
    Task<(bool Success, Model.Publishing.PublicationDto[] Publications)> TryGetPublicationsAsync(string tenantId, string? projectId, string? productionId, int size);
    Task<(bool Success, Model.Publishing.PublicationDto? Publication)> TryGetPublicationAsync(string tenantId, string publicationId);

    /// <summary>One held session (Synion.Capturer's projection); (true, null) when absent.</summary>
    Task<(bool Success, Model.Capturing.SessionDto? Session)> TryGetSessionAsync(string tenantId, string sessionId);
    Task<(bool Success, Model.Capturing.SessionDto[] Sessions)> TryGetSessionsAsync(string tenantId, int size);

    // ── shares: a project handed to a guest by link (Synion.Accounting's Sharing projection, 2026-09-15) ──
    /// <summary>One share by id from the tenant's partition — a real-time GET, the one the guest token handler makes on every request; (true, null) when absent.</summary>
    Task<(bool Success, ShareDto? Share)> TryGetShareAsync(string tenantId, string shareId);
    /// <summary>The tenant's shares, newest first; projectId narrows to one project, productionId to one production's video links, kind (project | production) to one kind — in the store, before the size.</summary>
    Task<(bool Success, ShareDto[] Shares)> TryGetSharesAsync(string tenantId, string? projectId, int size, string? productionId = null, string? kind = null);
    /// <summary>Where a video link's key leads (2026-10-01): a real-time GET in the PLATFORM's partition; (true, null) when absent.</summary>
    Task<(bool Success, ShareLinkDto? Link)> TryGetShareLinkAsync(string linkId);
    /// <summary>The production's newest READY render whose file is still there, by readyAt (2026-10-01): what a video link plays; (true, null) when none.</summary>
    Task<(bool Success, Model.Composing.AssetDto? Render)> TryGetNewestRenderAsync(string tenantId, string productionId);
    /// <summary>
    /// The janitor's FOURTH work list (2026-10-01): ready renders with no poster, older than the cut-off, cross-tenant, oldest
    /// first. A render carrying an expiry (superseded or archived) is skipped, and so is a closed account's: nobody will share it.
    /// </summary>
    Task<(bool Success, Model.Composing.AssetDto[] Renders)> TryGetRendersWithoutPosterAsync(DateTime olderThan, int size);

    // ── storyboards (Synion.Generator's Storyboarding projection, 2026-10-04) ──
    /// <summary>The production's newest READY storyboard that was not purged, by readyAt, of the boards designed themselves (a film's keyframes, made from one, never stand in for it): what a storyboard link shows; (true, null) when none.</summary>
    Task<(bool Success, Model.Composing.AssetDto? Storyboard)> TryGetNewestStoryboardAsync(string tenantId, string productionId);
    /// <summary>How many films the tenant started since a moment, whatever became of them: shoot-film's filmsPerDay (2026-10-08).</summary>
    Task<(bool Success, long Count)> TryCountFilmsAsync(string tenantId, DateTime createdAfter);
    /// <summary>storyboard-pm's film work list, ACROSS tenants (2026-10-08): every film still being shot whose job it checks, oldest first.</summary>
    Task<(bool Success, Model.Composing.AssetDto[] Films)> TryGetFilmsInShootingAsync(int size);
    /// <summary>
    /// How many storyboards the tenant started since a moment, whatever became of them, but for versions that drew nothing: design-storyboard's
    /// boardsPerDay. <paramref name="besides"/> (their asset ids) are left out of the count: the boards the edge holds, which it adds itself (Sudio.Docs#47).
    /// </summary>
    Task<(bool Success, long Count)> TryCountStoryboardsAsync(string tenantId, DateTime createdAfter, IReadOnlyCollection<string>? besides = null);
    /// <summary>
    /// The storyboard process manager's (storyboard-pm) work list, ACROSS tenants (the platform catalogue only): every storyboard
    /// still pending whose panels it checks with the provider (supervised), not purged, oldest first, at most <paramref name="size"/>.
    /// </summary>
    Task<(bool Success, Model.Composing.AssetDto[] Storyboards)> TryGetStoryboardsInDesignAsync(int size);
    /// <summary>
    /// Every tenant's READY boards in the film lane (Sudio.Docs#92): asked for in the realistic preset or with their film wanted, ready or
    /// wanted after <paramref name="after"/>, newest first. Where each stands is read from its production.
    /// </summary>
    Task<(bool Success, Model.Composing.AssetDto[] Boards)> TryGetBoardsInFilmFlowAsync(int size, DateTime after);
    /// <summary>
    /// Every tenant's assets of <paramref name="kind"/> asked for a production (ForProductionId) that were READY after <paramref name="readyAfter"/>,
    /// newest first: the origins of the flow lanes (Sudio.Docs#140 recordings, #51 rehearsals).
    /// </summary>
    Task<(bool Success, Model.Composing.AssetDto[] Assets)> TryGetAssetsForProductionsAsync(string kind, int size, DateTime readyAfter);

    /// <summary>One registration by id (the device code). Success with null = unknown id.</summary>
    Task<(bool Success, RegistrationDto? Registration)> TryGetRegistrationAsync(string registrationId);

    /// <summary>The PENDING registration carrying this user code, if any — what the activation page
    /// resolves before the human approves. Codes are unique among live pending registrations.</summary>
    Task<(bool Success, RegistrationDto? Registration)> TryGetPendingRegistrationByUserCodeAsync(string userCode);
    /// <summary>The registrations an account approved, denied or claimed, newest first (Sudio.Docs#24: the support lookup on the admin lane). A pending one names no account yet and is never here.</summary>
    Task<(bool Success, RegistrationDto[] Registrations)> TryGetRegistrationsOfAccountAsync(string tenantId, int size);

    // ── an administrator's agent (Synion.Docs#93, slice 3): the platform partition's AdminRegistration and Administrator documents ──
    /// <summary>One admin registration by id; (true, null) when absent.</summary>
    Task<(bool Success, AdminRegistrationDto? Registration)> TryGetAdminRegistrationAsync(string registrationId);
    /// <summary>The pending, unexpired admin registrations, oldest first: what the admin site lists for a decision.</summary>
    Task<(bool Success, AdminRegistrationDto[] Registrations)> TryGetPendingAdminRegistrationsAsync(int size);
    /// <summary>One administrator by id; (true, null) when they never held a key.</summary>
    Task<(bool Success, AdministratorDto? Administrator)> TryGetAdministratorAsync(string adminId);
    /// <summary>Every administrator who ever held a key, newest key first.</summary>
    Task<(bool Success, AdministratorDto[] Administrators)> TryGetAdministratorsAsync(int size);
    /// <summary>The administrator whose CURRENT key has this hash; (true, null) when no such key opens anything.</summary>
    Task<(bool Success, AdministratorDto? Administrator)> TryFindAdministratorByKeyHashAsync(string apiKeyHash);
}
