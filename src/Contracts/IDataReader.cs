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

    /// <summary>Every platform setting an administrator has set (spec#148); one never set holds its catalogue default.</summary>
    Task<(bool Success, IReadOnlyList<PlatformSetting> Settings)> TryGetPlatformSettingsAsync();

    /// <summary>Every one of the account's own settings it has set (spec#148 decision 9), in a platform setting's shape; one never set holds its catalogue default.</summary>
    Task<(bool Success, IReadOnlyList<PlatformSetting> Settings)> TryGetTenantSettingsAsync(string tenantId);
}
