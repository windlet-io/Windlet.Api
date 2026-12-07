using System.Globalization;
using Windlet.Contracts;
using Windlet.Contracts.Model.Platform;
using Windlet.Services.Platform;

namespace Windlet.Services.Storage;

/// <summary>
/// When something an account stores expires (Windlet.Ui#248): its own value (days from its store, 0 until it is deleted, or a moment) wins
/// over the account's own storage.keep_days, and that over the platform's; 0 at the level that decides keeps it until it is deleted.
/// The projector holds an item's own value only, so the edge works the rest out where it answers.
/// </summary>
public static class StorageExpiry
{
    public const string Own = "own";
    public const string Account = "account";
    public const string Platform = "platform";

    /// <summary>The account's value of storage.keep_days, else the platform's, and whose it is.</summary>
    public sealed record Defaults(long Days, string By);

    public static Defaults DefaultsOf(IReadOnlyList<PlatformSetting> platform, IReadOnlyList<PlatformSetting> own)
    {
        var definition = PlatformSettings.Find(PlatformSettings.StorageKeepDays)!;
        return PlatformSettings.OwnValue(definition, own) is { } days ? new(days, Account) : new(definition.ValueOf(platform.FirstOrDefault(s => s.Name == definition.Name)), Platform);
    }

    /// <summary>The account's and the platform's values as read now, or null when either could not be read.</summary>
    public static async Task<Defaults?> ReadAsync(Func<Task<(bool Success, IReadOnlyList<PlatformSetting> Settings)>> platformSettings, Func<Task<(bool Success, IReadOnlyList<PlatformSetting> Settings)>> ownSettings)
    {
        var (platformRead, platform) = await platformSettings();
        var (ownRead, own) = await ownSettings();
        return platformRead && ownRead ? DefaultsOf(platform, own) : null;
    }

    /// <summary>When an item stored at that moment expires, null for kept until it is deleted, and whose value says so.</summary>
    public static (DateTime? At, string By) Of(DateTime storedAt, int? keepDays, DateTime? keepUntil, Defaults defaults)
    {
        if (keepUntil is { } until) return (DateTime.SpecifyKind(until, DateTimeKind.Utc), Own);
        if (keepDays is { } days) return (days == 0 ? null : storedAt.AddDays(days), Own);
        return (defaults.Days == 0 ? null : storedAt.AddDays(defaults.Days), defaults.By);
    }

    public static (DateTime? At, string By) Of(StoredObject o, Defaults defaults) => Of(o.StoredAt, o.KeepDays, o.KeepUntil, defaults);

    public static (DateTime? At, string By) Of(StoredOutput o, Defaults defaults) => o.StoredAt is { } at ? Of(at, o.KeepDays, o.KeepUntil, defaults) : (null, defaults.By);

    /// <summary>When an order's stored output expires; null for an output not stored, or kept until it is deleted.</summary>
    public static (DateTime? At, string By) OfOutput(Order o, Defaults defaults) =>
        o.Output == OutputStates.Stored && (o.OutputAt ?? o.EndedAt) is { } at ? Of(at, o.KeepDays, o.KeepUntil, defaults) : (null, defaults.By);

    /// <summary>Why an item expired, as the account reads it on the output.</summary>
    public static string Reason(DateTime storedAt, int? keepDays, DateTime? keepUntil, Defaults defaults)
    {
        if (keepUntil is { } until) return $"it expired at {until.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} UTC, as set-expiry set it";
        var days = keepDays ?? defaults.Days;
        var whose = keepDays is not null ? "as its order asked (KeepDays)"
            : defaults.By == Account ? "as the account keeps what it stores (storage.keep_days)" : "as the platform keeps what is stored (storage.keep_days)";
        return $"it expired {days} days after it was stored, {whose}";
    }
}
