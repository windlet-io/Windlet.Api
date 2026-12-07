using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Windlet.Contracts.Model;

namespace Windlet.Api.Auth;

/// <summary>
/// The device codes of registrations opened at the device authorization endpoint (RFC 8628 §3.1–3.2). A device code is the
/// registration's id with this service's signature over it: <c>{id, 32 hex}.{HMAC-SHA256, base64url}</c>, the key derived from
/// <c>BestAuth:TokenSigningSecret</c>. Nothing is kept: any replica, and a restart, resolves the code it issued, and nobody
/// who reads the store (where the id is the registration's) can make one. Without the secret no code is issued.
/// </summary>
public class DeviceAuthorizations(AppSettings settings)
{
    /// <summary>What the signing key is derived for: each kind of device code its own, so one kind never resolves as another.</summary>
    protected virtual string Domain => "windlet-device-code:";

    private const char Separator = '.';

    public bool CanIssue => !string.IsNullOrEmpty(settings.BestAuth.TokenSigningSecret);

    /// <summary>The device code for a registration this service has just opened (its id a GUID).</summary>
    public string Begin(string registrationId)
    {
        if (!CanIssue) throw new InvalidOperationException("BestAuth:TokenSigningSecret is not set: no device code can be issued.");
        var id = Guid.Parse(registrationId).ToString("N");
        return $"{id}{Separator}{Signature(id)}";
    }

    /// <summary>The registration a device code redeems, or null when this service did not issue it.</summary>
    public string? Resolve(string? deviceCode)
    {
        if (!CanIssue || string.IsNullOrEmpty(deviceCode) || deviceCode.Length > 128) return null;
        var at = deviceCode.IndexOf(Separator);
        if (at <= 0) return null;
        var id = deviceCode[..at];
        if (!Guid.TryParseExact(id, "N", out var registration) || !string.Equals(id, registration.ToString("N"), StringComparison.Ordinal)) return null;
        var presented = Encoding.ASCII.GetBytes(deviceCode[(at + 1)..]);
        var expected = Encoding.ASCII.GetBytes(Signature(id));
        return CryptographicOperations.FixedTimeEquals(presented, expected) ? registration.ToString() : null;
    }

    private string Signature(string id)
    {
        // Its own key, derived from the token secret, so a device code's signature is never a token's.
        var key = SHA256.HashData(Encoding.UTF8.GetBytes(Domain + settings.BestAuth.TokenSigningSecret));
        return Convert.ToBase64String(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(id))).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }
}

/// <summary>
/// The device codes of administrators' agents (the admin device flow, Windlet.Ui#29): the same shape, signed under a key of their
/// own, so an account's device code never redeems an admin registration nor the other way round.
/// </summary>
public sealed class AdminDeviceAuthorizations(AppSettings settings) : DeviceAuthorizations(settings)
{
    protected override string Domain => "windlet-admin-device-code:";
}

/// <summary>
/// In-process device-code bookkeeping: poll pacing (RFC 8628 slow_down), the ONE key minted for a registration while its claim is
/// on its way to the store (a later poll collects that key, so no second key is ever minted and sent), and the codes already
/// redeemed.
/// </summary>
public sealed class DeviceCodeTracker
{
    private readonly ConcurrentDictionary<string, DateTime> _lastPoll = new();
    private readonly ConcurrentDictionary<string, byte> _claimed = new();
    private readonly ConcurrentDictionary<string, string> _issuing = new();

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

    /// <summary>The key minted for the registration whose claim has not shown in the store yet, if any.</summary>
    public string? Issuing(string registrationId) => _issuing.TryGetValue(registrationId, out var key) ? key : null;

    /// <summary>First writer wins: holds <paramref name="key"/> as the registration's one key; false when one is already held or it was redeemed.</summary>
    public bool TryBegin(string registrationId, string key) => !_claimed.ContainsKey(registrationId) && _issuing.TryAdd(registrationId, key);

    /// <summary>The claim never left (the bus refused it): the key goes, and the next poll mints afresh.</summary>
    public void Abandon(string registrationId, string key) => _issuing.TryRemove(KeyValuePair.Create(registrationId, key));

    /// <summary>The key is handed over, once: true for the one caller that takes it.</summary>
    public bool TryHandOver(string registrationId, string key)
    {
        if (!_issuing.TryGetValue(registrationId, out var held) || held != key) return false;
        // Redeemed before the key is let go, so no poll in between can begin a second one.
        _claimed.TryAdd(registrationId, 0);
        return _issuing.TryRemove(KeyValuePair.Create(registrationId, key));
    }

    /// <summary>The store says claimed and this process holds no key for it: redeemed elsewhere, or before a restart.</summary>
    public void MarkClaimed(string registrationId) => _claimed.TryAdd(registrationId, 0);
}
