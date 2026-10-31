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

    // ── the admin lane: administrators' agents and the keys they hold, in the platform's partition ──

    Task<(bool Success, AdminRegistration? Registration)> TryGetAdminRegistrationAsync(string registrationId);
    Task<(bool Success, AdminRegistration? Registration)> TryGetPendingAdminRegistrationByUserCodeAsync(string normalizedUserCode);

    /// <summary>The administrator whose current key has this hash, or null when none has it.</summary>
    Task<(bool Success, Administrator? Administrator)> TryFindAdministratorByKeyHashAsync(string keyHash);

    /// <summary>Every administrator who has held a key, the current key's hash included (never served).</summary>
    Task<(bool Success, IReadOnlyList<Administrator> Administrators)> TryGetAdministratorsAsync();

    /// <summary>Every platform setting an administrator has set (spec#148); one never set is not among them.</summary>
    Task<(bool Success, IReadOnlyList<PlatformSetting> Settings)> TryGetPlatformSettingsAsync();

    /// <summary>Every one of the account's own settings it has set (spec#148 decision 9), in a platform setting's shape; one never set holds its catalogue default.</summary>
    Task<(bool Success, IReadOnlyList<PlatformSetting> Settings)> TryGetTenantSettingsAsync(string tenantId);
}

/// <summary>The components' queues (Windlet.Accounting's, Windlet.Market's): a command sent to one is applied by its component, and its facts reach the store a moment later.</summary>
public interface ICommandBus
{
    Task SendAsync(CloudEventRequest request, string queue);
}
