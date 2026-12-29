using Windlet.Contracts;
using Windlet.Contracts.Model;
using Windlet.Contracts.Model.Platform;

namespace Windlet.Services.Platform;

/// <summary>
/// The read seam the doors and the queries use (<see cref="IDataReader"/>), over the two components' read models in the one
/// index: the account, its agent key and the registrations (Windlet.Accounting's, <see cref="IAccountStore"/>), the account's
/// nodes (Windlet.Market's, <see cref="IMarketStore"/>). A node opens nothing on an account Accounting closed. The fleet's account
/// (<see cref="AppSettings.FleetTenantId"/>) is held by no person and never closed: Accounting holds none, and its nodes open it.
/// </summary>
public sealed class PlatformReader(IAccountStore store, IMarketStore market, AppSettings settings) : IDataReader
{
    /// <summary>The account as Accounting holds it, or the fleet's, which no person holds and Accounting never opened.</summary>
    private async Task<(bool Success, Account? Account)> HolderAsync(string tenantId) =>
        string.Equals(tenantId, settings.FleetTenantId, StringComparison.Ordinal)
            ? (true, new Account { Id = tenantId })
            : await store.TryGetAccountAsync(tenantId);

    public async Task<(bool Success, Account? Account)> TryGetAccountAsync(string tenantId)
    {
        var (read, account) = await HolderAsync(tenantId);
        if (!read || account is null) return (read, null);
        var (nodesRead, nodes) = await market.TryGetNodesAsync(tenantId);
        if (!nodesRead) return (false, null);
        account.Nodes.AddRange(nodes);
        return (true, account);
    }

    /// <summary>Whether the account opens with the key; a store that cannot answer throws, so a door answers 503, never "invalid key".</summary>
    public async Task<bool> TryValidateApiKeyAsync(string tenantId, string apiKeyHash) => await TryGetAgentKeyAsync(tenantId, apiKeyHash) is not null;

    public async Task<AgentKey?> TryGetAgentKeyAsync(string tenantId, string apiKeyHash)
    {
        var (read, account) = await store.TryGetAccountAsync(tenantId);
        if (!read) throw new PlatformUnavailableException("The account store could not be read, so the key could not be checked: retry in a few seconds.");
        return account?.AgentKeyOf(apiKeyHash);
    }

    public async Task<(bool Success, NodeRecord? Node)> TryFindNodeByKeyHashAsync(string tenantId, string apiKeyHash)
    {
        var (read, account) = await HolderAsync(tenantId);
        if (!read) return (false, null);
        if (account is null || account.ClosedAt is not null) return (true, null);
        var (nodeRead, node) = await market.TryFindNodeByKeyHashAsync(apiKeyHash);
        if (!nodeRead) return (false, null);
        return (true, node is not null && string.Equals(node.AccountId, tenantId, StringComparison.Ordinal) ? node : null);
    }

    public async Task<(bool Success, string? TenantId)> TryFindTenantByApiKeyHashAsync(string apiKeyHash)
    {
        var (read, tenant) = await store.TryFindTenantByApiKeyHashAsync(apiKeyHash);
        if (!read) return (false, null);
        if (tenant is not null) return (true, tenant);
        var (nodeRead, node) = await market.TryFindNodeByKeyHashAsync(apiKeyHash);
        if (!nodeRead) return (false, null);
        if (node is null) return (true, null);
        var (accountRead, account) = await HolderAsync(node.AccountId);
        if (!accountRead) return (false, null);
        return (true, account is not null && account.ClosedAt is null ? node.AccountId : null);
    }

    public Task<(bool Success, WorkspaceMember? Member)> TryGetMemberAsync(string workspaceId, string personId) => store.TryGetMemberAsync(workspaceId, personId);
    public Task<(bool Success, IReadOnlyList<WorkspaceMember> Members)> TryGetMembersAsync(string workspaceId) => store.TryGetMembersAsync(workspaceId);
    public Task<(bool Success, IReadOnlyList<WorkspaceMember> Memberships)> TryGetMembershipsAsync(string personId) => store.TryGetMembershipsAsync(personId);
    public Task<(bool Success, string? WorkspaceId)> TryGetDirectoryWorkspaceAsync(string provider, string directory) => store.TryGetDirectoryWorkspaceAsync(provider, directory);
    public Task<(bool Success, IReadOnlyList<string> Providers)> TryGetConnectedProvidersAsync() => store.TryGetConnectedProvidersAsync();
    public Task<(bool Success, string? AccountId)> TryGetIdentityAccountAsync(string provider, string directory, string subject) => store.TryGetIdentityAccountAsync(provider, directory, subject);
    public Task<(bool Success, RemovedMember? Removed)> TryGetRemovedMemberAsync(string workspaceId, string personId) => store.TryGetRemovedMemberAsync(workspaceId, personId);
    public Task<(bool Success, Invitation? Invitation)> TryGetInvitationAsync(string invitationId) => store.TryGetInvitationAsync(invitationId);
    public Task<(bool Success, AccountCash? Cash)> TryGetCashAsync(string tenantId) => store.TryGetCashAsync(tenantId);
    public Task<(bool Success, IReadOnlyList<CashFact> Facts)> TryGetCashHistoryAsync(string tenantId, DateTime? from, DateTime? to, string? after, int limit) => store.TryGetCashHistoryAsync(tenantId, from, to, after, limit);
    public Task<(bool Success, IReadOnlyList<Invitation> Invitations)> TryGetPendingInvitationsOfWorkspaceAsync(string workspaceId) => store.TryGetPendingInvitationsOfWorkspaceAsync(workspaceId);
    public Task<(bool Success, IReadOnlyList<Invitation> Invitations)> TryGetInvitationsForEmailAsync(string email) => store.TryGetInvitationsForEmailAsync(email);
    public Task<(bool Success, int Count)> TryCountInvitationsByAsync(string workspaceId, string personId, DateTime since) => store.TryCountInvitationsByAsync(workspaceId, personId, since);
    public Task<(bool Success, IReadOnlyList<Invitation> Invitations)> TryGetUnsentInvitationsAsync(DateTime now, int limit) => store.TryGetUnsentInvitationsAsync(now, limit);
    public Task<(bool Success, SupportMessage? Message)> TryGetSupportMessageAsync(string tenantId, string messageId) => store.TryGetSupportMessageAsync(tenantId, messageId);
    public Task<(bool Success, SupportThread? Thread)> TryGetSupportThreadAsync(string tenantId) => store.TryGetSupportThreadAsync(tenantId);
    public Task<(bool Success, IReadOnlyList<SupportMessage> Messages)> TryGetSupportMessagesAsync(string tenantId, int limit) => store.TryGetSupportMessagesAsync(tenantId, limit);
    public Task<(bool Success, IReadOnlyList<SupportThread> Threads, long Waiting)> TryGetOpenSupportThreadsAsync(int limit) => store.TryGetOpenSupportThreadsAsync(limit);
    public Task<(bool Success, IReadOnlyList<SupportMessage> Messages)> TryGetFeedbacksAsync(string? account, int limit) => store.TryGetFeedbacksAsync(account, limit);
    public Task<(bool Success, IReadOnlyList<SupportMessage> Replies)> TryGetUnsentSupportRepliesAsync(DateTime since, int limit) => store.TryGetUnsentSupportRepliesAsync(since, limit);

    public Task<(bool Success, Registration? Registration)> TryGetRegistrationAsync(string registrationId) => store.TryGetRegistrationAsync(registrationId);

    public Task<(bool Success, Registration? Registration)> TryGetPendingRegistrationByUserCodeAsync(string normalizedUserCode) =>
        store.TryGetPendingRegistrationByUserCodeAsync(normalizedUserCode);

    public Task<(bool Success, AdminRegistration? Registration)> TryGetAdminRegistrationAsync(string registrationId) => store.TryGetAdminRegistrationAsync(registrationId);

    public Task<(bool Success, AdminRegistration? Registration)> TryGetPendingAdminRegistrationByUserCodeAsync(string normalizedUserCode) =>
        store.TryGetPendingAdminRegistrationByUserCodeAsync(normalizedUserCode);

        public async Task<(bool Success, Administrator? Administrator)> TryFindAdministratorByKeyHashAsync(string keyHash)
    {
        var (read, administrator) = await store.TryFindAdministratorByKeyHashAsync(keyHash);
        if (!read) return (false, null);
        return (true, administrator);
    }

    public async Task<(bool Success, IReadOnlyList<Administrator> Administrators)> TryGetAdministratorsAsync()
    {
        var (read, administrators) = await store.TryGetAdministratorsAsync();
        if (!read) return (false, []);
        return (true, administrators.Where(a => a.KeyHash is { Length: > 0 }).ToList());
    }

    public Task<(bool Success, IReadOnlyList<PlatformSetting> Settings)> TryGetPlatformSettingsAsync() => store.TryGetPlatformSettingsAsync();

    public Task<(bool Success, IReadOnlyList<PlatformSetting> Settings)> TryGetTenantSettingsAsync(string tenantId) => store.TryGetTenantSettingsAsync(tenantId);

    public Task<(bool Success, IReadOnlyList<ModelProviderKey> Keys)> TryGetModelProviderKeysAsync(string tenantId) => store.TryGetModelProviderKeysAsync(tenantId);

    public Task<(bool Success, IReadOnlyList<SavedTemplate> Templates)> TryGetTemplatesAsync(string tenantId) => store.TryGetTemplatesAsync(tenantId);
}
