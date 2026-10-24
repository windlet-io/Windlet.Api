using Windlet.Contracts;
using Windlet.Contracts.Model.Platform;

namespace Windlet.Services.Platform;

/// <summary>
/// The read seam the doors and the queries use (<see cref="IDataReader"/>), over the two places the platform keeps its state:
/// the account, its agent key and the registrations in Windlet.Accounting's store, the account's nodes in the in-memory market.
/// A node opens nothing on an account Accounting closed.
/// </summary>
public sealed class PlatformReader(IAccountStore store, InMemoryPlatform market) : IDataReader
{
    public async Task<(bool Success, Account? Account)> TryGetAccountAsync(string tenantId)
    {
        var (read, account) = await store.TryGetAccountAsync(tenantId);
        if (!read || account is null) return (read, null);
        account.Nodes.AddRange(market.NodesOf(tenantId));
        return (true, account);
    }

    /// <summary>Whether the account opens with the key; a store that cannot answer throws, so a door answers 503, never "invalid key".</summary>
    public async Task<bool> TryValidateApiKeyAsync(string tenantId, string apiKeyHash)
    {
        var (read, account) = await store.TryGetAccountAsync(tenantId);
        if (!read) throw new PlatformUnavailableException("The account store could not be read, so the key could not be checked: retry in a few seconds.");
        return account is not null && account.OpensWith(apiKeyHash);
    }

    public async Task<(bool Success, NodeRecord? Node)> TryFindNodeByKeyHashAsync(string tenantId, string apiKeyHash)
    {
        var (read, account) = await store.TryGetAccountAsync(tenantId);
        if (!read) return (false, null);
        if (account?.ClosedAt is not null) return (true, null);
        return (true, market.UseNodeKey(tenantId, apiKeyHash));
    }

    public async Task<(bool Success, string? TenantId)> TryFindTenantByApiKeyHashAsync(string apiKeyHash)
    {
        var (read, tenant) = await store.TryFindTenantByApiKeyHashAsync(apiKeyHash);
        if (!read) return (false, null);
        if (tenant is not null) return (true, tenant);
        if (market.AccountOfNodeKey(apiKeyHash) is not { } nodeAccount) return (true, null);
        var (accountRead, account) = await store.TryGetAccountAsync(nodeAccount);
        if (!accountRead) return (false, null);
        return (true, account?.ClosedAt is null ? nodeAccount : null);
    }

    public Task<(bool Success, Registration? Registration)> TryGetRegistrationAsync(string registrationId) => store.TryGetRegistrationAsync(registrationId);

    public Task<(bool Success, Registration? Registration)> TryGetPendingRegistrationByUserCodeAsync(string normalizedUserCode) =>
        store.TryGetPendingRegistrationByUserCodeAsync(normalizedUserCode);
}
