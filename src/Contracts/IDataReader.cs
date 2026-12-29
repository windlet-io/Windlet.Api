using Windlet.Contracts.Model.Platform;

namespace Windlet.Contracts;

/// <summary>
/// The read side the doors and the queries need: accounts (the key's hash, the nodes), registrations. Every method answers
/// <c>(Success, value)</c>: Success=false means the STORE could not answer, never that the value is absent. Read from the
/// Synchroniser's index (PlatformReader over IAccountStore and IMarketStore): a 503 when it cannot answer.
/// </summary>
public interface IDataReader
{
    Task<(bool Success, Account? Account)> TryGetAccountAsync(string tenantId);

    /// <summary>Whether the key opens the account as its agent (its current key, the account open).</summary>
    Task<bool> TryValidateApiKeyAsync(string tenantId, string apiKeyHash);

    /// <summary>The agent key of the account the hash is, while the account holds it and is open; null when none. A store that cannot answer throws.</summary>
    Task<AgentKey?> TryGetAgentKeyAsync(string tenantId, string apiKeyHash);

    /// <summary>The node of the account the key opens, or null.</summary>
    Task<(bool Success, NodeRecord? Node)> TryFindNodeByKeyHashAsync(string tenantId, string apiKeyHash);

    /// <summary>The account a key opens, found by the key's hash (the tenants root, BEST 0.9.16). Null when none has it.</summary>
    Task<(bool Success, string? TenantId)> TryFindTenantByApiKeyHashAsync(string apiKeyHash);

    Task<(bool Success, Registration? Registration)> TryGetRegistrationAsync(string registrationId);
    Task<(bool Success, Registration? Registration)> TryGetPendingRegistrationByUserCodeAsync(string normalizedUserCode);

    Task<(bool Success, AdminRegistration? Registration)> TryGetAdminRegistrationAsync(string registrationId);
    Task<(bool Success, AdminRegistration? Registration)> TryGetPendingAdminRegistrationByUserCodeAsync(string normalizedUserCode);

    /// <summary>The administrator the key opens the admin lane for: their current key. Null when none.</summary>
    Task<(bool Success, Administrator? Administrator)> TryFindAdministratorByKeyHashAsync(string keyHash);

    /// <summary>The administrators who hold a key.</summary>
    Task<(bool Success, IReadOnlyList<Administrator> Administrators)> TryGetAdministratorsAsync();

    /// <summary>Every platform setting an administrator has set (Windlet.Ui#47); one never set holds its catalogue default.</summary>
    Task<(bool Success, IReadOnlyList<PlatformSetting> Settings)> TryGetPlatformSettingsAsync();

    /// <summary>Every one of the account's own settings it has set (Windlet.Ui#47 decision 9), in a platform setting's shape; one never set holds its catalogue default.</summary>
    Task<(bool Success, IReadOnlyList<PlatformSetting> Settings)> TryGetTenantSettingsAsync(string tenantId);

    /// <summary>The account's own keys for model providers, encrypted: one per provider it holds a key for.</summary>
    Task<(bool Success, IReadOnlyList<ModelProviderKey> Keys)> TryGetModelProviderKeysAsync(string tenantId);

    /// <summary>The account's own training templates (windlet-io/Windlet.Ui#24), each as the JSON object the edge wrote; one removed is not among them.</summary>
    Task<(bool Success, IReadOnlyList<SavedTemplate> Templates)> TryGetTemplatesAsync(string tenantId);

    // ── workspaces (Windlet.Ui#93): the people of one, in its partition and each person's, and the invitations, in the platform's ──

    /// <summary>The person's Member document in the workspace: what every gate reads, by id, so it is current at once.</summary>
    Task<(bool Success, WorkspaceMember? Member)> TryGetMemberAsync(string workspaceId, string personId);

    /// <summary>Everyone in the workspace.</summary>
    Task<(bool Success, IReadOnlyList<WorkspaceMember> Members)> TryGetMembersAsync(string workspaceId);

    /// <summary>The workspaces the person is in.</summary>
    Task<(bool Success, IReadOnlyList<WorkspaceMember> Memberships)> TryGetMembershipsAsync(string personId);

    Task<(bool Success, Invitation? Invitation)> TryGetInvitationAsync(string invitationId);
    /// <summary>The workspace a company's directory opens (Windlet.Ui#41), or null.</summary>
    Task<(bool Success, string? WorkspaceId)> TryGetDirectoryWorkspaceAsync(string provider, string directory);
    /// <summary>The providers at least one workspace has connected a directory of, which are the ones a sign-in form shows.</summary>
    Task<(bool Success, IReadOnlyList<string> Providers)> TryGetConnectedProvidersAsync();
    /// <summary>The account an identity of a directory signs in to, or null.</summary>
    Task<(bool Success, string? AccountId)> TryGetIdentityAccountAsync(string provider, string directory, string subject);
    /// <summary>Whether the owner removed this person and nobody let them back in, with the email they had there and when; null for nobody removed.</summary>
    Task<(bool Success, RemovedMember? Removed)> TryGetRemovedMemberAsync(string workspaceId, string personId);

    /// <summary>The workspace's invitations not yet answered; one past its expiry among them, for the caller to tell.</summary>
    Task<(bool Success, IReadOnlyList<Invitation> Invitations)> TryGetPendingInvitationsOfWorkspaceAsync(string workspaceId);

    /// <summary>The invitations not yet answered that were sent to this address, lower case.</summary>
    Task<(bool Success, IReadOnlyList<Invitation> Invitations)> TryGetInvitationsForEmailAsync(string email);

    /// <summary>How many invitations the person sent in the workspace since then, whatever became of them.</summary>
    Task<(bool Success, int Count)> TryCountInvitationsByAsync(string workspaceId, string personId, DateTime since);

    // ── the support thread (Windlet.Ui#120): one document per message and one saying where it stands, in the account's partition ──

    /// <summary>One message of the account's thread by its id, read at once, whoever wrote it; null when it holds none.</summary>
    Task<(bool Success, SupportMessage? Message)> TryGetSupportMessageAsync(string tenantId, string messageId);

    /// <summary>Where the account's thread stands, read at once; null for an account that never wrote.</summary>
    Task<(bool Success, SupportThread? Thread)> TryGetSupportThreadAsync(string tenantId);

    /// <summary>The newest messages of the account's thread, up to the limit, oldest first.</summary>
    Task<(bool Success, IReadOnlyList<SupportMessage> Messages)> TryGetSupportMessagesAsync(string tenantId, int limit);

    /// <summary>The open accounts someone waits on, the longest wait first, up to the limit, with how many wait in all.</summary>
    Task<(bool Success, IReadOnlyList<SupportThread> Threads, long Waiting)> TryGetOpenSupportThreadsAsync(int limit);

    /// <summary>What people wrote, newest first, of one account or of them all.</summary>
    Task<(bool Success, IReadOnlyList<SupportMessage> Messages)> TryGetFeedbacksAsync(string? account, int limit);

    /// <summary>The answers posted since then whose email was neither sent nor refused, oldest first.</summary>
    Task<(bool Success, IReadOnlyList<SupportMessage> Replies)> TryGetUnsentSupportRepliesAsync(DateTime since, int limit);

    /// <summary>The invitations still waiting whose email was neither sent nor refused, oldest first.</summary>
    Task<(bool Success, IReadOnlyList<Invitation> Invitations)> TryGetUnsentInvitationsAsync(DateTime now, int limit);

    /// <summary>What the account holds; null for one that never held any (Windlet.Ui#96).</summary>
    Task<(bool Success, AccountCash? Cash)> TryGetCashAsync(string tenantId);

    /// <summary>The account's cash facts, newest first: from and to included, older than after (the page before's key).</summary>
    Task<(bool Success, IReadOnlyList<CashFact> Facts)> TryGetCashHistoryAsync(string tenantId, DateTime? from, DateTime? to, string? after, int limit);
}
