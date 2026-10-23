using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;


namespace Windlet.Api.Auth;

/// <summary>
/// The device codes of registrations opened at the device authorization endpoint (RFC 8628 §3.1–3.2). A device code is a
/// SECRET this service generates, 32 random bytes, neither derived from nor usable as the registration's id: only its hash is
/// kept, beside the id it redeems. Single-replica, in-process state: a restart inside a registration's fifteen minutes loses
/// it, and the agent registers again.
/// </summary>
public class DeviceAuthorizations
{
    private readonly ConcurrentDictionary<string, (string RegistrationId, DateTime ExpiresAt)> _byCodeHash = new();

    /// <summary>Opens the device code for a registration this service has just made. The plaintext exists only in the answer.</summary>
    public string Begin(string registrationId, DateTime expiresAt)
    {
        Sweep();
        var deviceCode = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        _byCodeHash[Hash(deviceCode)] = (registrationId, expiresAt);
        return deviceCode;
    }

    /// <summary>The registration a device code redeems, for as long as it could still be claimed, so that an expired one reads as expired rather than unknown.</summary>
    public string? Resolve(string? deviceCode) =>
        !string.IsNullOrEmpty(deviceCode) && _byCodeHash.TryGetValue(Hash(deviceCode), out var entry) ? entry.RegistrationId : null;

    private static string Hash(string deviceCode) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(deviceCode)));

    private void Sweep()
    {
        var now = DateTime.UtcNow;
        foreach (var (k, v) in _byCodeHash) if (v.ExpiresAt.AddDays(1) <= now) _byCodeHash.TryRemove(k, out _);
    }
}

/// <summary>In-process device-code bookkeeping: poll pacing (RFC 8628 slow_down) and single-use claims.</summary>
public sealed class DeviceCodeTracker
{
    private readonly ConcurrentDictionary<string, DateTime> _lastPoll = new();
    private readonly ConcurrentDictionary<string, byte> _claimed = new();

    public bool MayPoll(string registrationId, TimeSpan interval)
    {
        var now = DateTime.UtcNow;
        var allowed = true;
        _lastPoll.AddOrUpdate(registrationId, now, (_, last) =>
        {
            if (now - last < interval) { allowed = false; return last; }
            return now;
        });
        return allowed;
    }

    public bool IsClaimed(string registrationId) => _claimed.ContainsKey(registrationId);
    public bool TryClaim(string registrationId) => _claimed.TryAdd(registrationId, 0);
    public void MarkClaimed(string registrationId) => _claimed.TryAdd(registrationId, 0);
    public void Release(string registrationId) => _claimed.TryRemove(registrationId, out _);
}
