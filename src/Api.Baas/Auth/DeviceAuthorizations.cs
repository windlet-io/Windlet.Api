using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace Api.Baas.Auth;

/// <summary>
/// The device codes of registrations opened at the device authorization endpoint (BEST 0.9.11, RFC 8628 §3.1–3.2).
///
/// A device code is a SECRET this service generates — 32 random bytes — and it is neither derived from nor usable as
/// the registration's id: an id is logged, projected and indexed, and the caller is often a model, which cannot mint
/// randomness. Only its hash is kept, beside the id it redeems.
///
/// Single-replica, in-process state, like <see cref="ConnectorAuthorizations"/>: a restart inside a registration's
/// fifteen minutes loses it, and the agent registers again.
/// </summary>
public class DeviceAuthorizations
{
    private readonly ConcurrentDictionary<string, (string RegistrationId, DateTime ExpiresAt)> _byCodeHash = new();
    private readonly ConcurrentDictionary<string, DateTime> _registrations = new();   // registration ids born here

    /// <summary>Opens the device code for a registration this service has just made. The plaintext exists only in the answer.</summary>
    public string Begin(string registrationId, DateTime expiresAt)
    {
        Sweep();
        var deviceCode = Base64Url.Encode(RandomNumberGenerator.GetBytes(32));
        _byCodeHash[Hash(deviceCode)] = (registrationId, expiresAt);
        _registrations[registrationId] = expiresAt;
        return deviceCode;
    }

    /// <summary>The registration a device code redeems — for as long as it could still be claimed, so that an expired one reads as expired rather than unknown.</summary>
    public string? Resolve(string? deviceCode) =>
        !string.IsNullOrEmpty(deviceCode) && _byCodeHash.TryGetValue(Hash(deviceCode), out var entry) ? entry.RegistrationId : null;

    /// <summary>
    /// A registration opened here is redeemed with its device code and no other way: its id is an identifier, so the
    /// older grant — which takes a bare id the caller minted — must not accept it.
    /// </summary>
    public bool Owns(string registrationId) => _registrations.ContainsKey(registrationId);

    private static string Hash(string deviceCode) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(deviceCode)));

    private void Sweep()
    {
        var now = DateTime.UtcNow;
        // A day, not the registration's 15 minutes: the id must stay refused by the older grant for as long as it could be claimed.
        foreach (var (k, v) in _byCodeHash) if (v.ExpiresAt.AddDays(1) <= now) _byCodeHash.TryRemove(k, out _);
        foreach (var (k, v) in _registrations) if (v.AddDays(1) <= now) _registrations.TryRemove(k, out _);
    }
}

/// <summary>
/// The device codes the ADMIN device endpoint generated (Synion.Docs#93, slice 3): a set of its own, so the token endpoint
/// knows an admin registration from an account's by the code alone and never reads the wrong document for it.
/// </summary>
public sealed class AdminDeviceAuthorizations : DeviceAuthorizations { }
