using CloudEventData;
using Windlet.Contracts.Model.Platform;

namespace Windlet.Contracts;

/// <summary>
/// The accounts, their agent keys and the agents' registrations as Windlet.Accounting's facts left them: the read model
/// Windlet.Synchroniser folds them into. Every method answers <c>(Success, value)</c>: Success=false means the STORE could not
/// answer, never that the value is absent. An account comes without its nodes, which are the market's (<see cref="IMarketStore"/>).
/// </summary>
public interface IAccountStore
{
    Task<(bool Success, Account? Account)> TryGetAccountAsync(string tenantId);

    /// <summary>The open account whose agent key has this hash, or null when none has it.</summary>
    Task<(bool Success, string? TenantId)> TryFindTenantByApiKeyHashAsync(string apiKeyHash);

    Task<(bool Success, Registration? Registration)> TryGetRegistrationAsync(string registrationId);
    Task<(bool Success, Registration? Registration)> TryGetPendingRegistrationByUserCodeAsync(string normalizedUserCode);
}

/// <summary>The components' queues (Windlet.Accounting's, Windlet.Market's): a command sent to one is applied by its component, and its facts reach the store a moment later.</summary>
public interface ICommandBus
{
    Task SendAsync(CloudEventRequest request, string queue);
}
