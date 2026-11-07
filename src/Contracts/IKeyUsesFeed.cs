using System.Threading.Channels;

namespace Windlet.Contracts;

/// <summary>One agent key's use, as <see cref="IKeyUseBus"/> told it: the account, the key's use id (a hash of its hash) and when.</summary>
public sealed record KeyUse(string TenantId, string KeyId, DateTime UsedAt);

/// <summary>An open read of the key uses exchange. Completes when it is interrupted: the reader opens it again, and reads from now on.</summary>
public interface IKeyUsesSubscription : IAsyncDisposable
{
    ChannelReader<KeyUse> Uses { get; }
}

/// <summary>
/// The key uses exchange read back live by this host (behavioralstate/spec#284): every agent key's use as a host told it, whichever
/// host took the request, so an account page open on this host follows a key used through another. Telemetry: read from now on,
/// never replayed; a use missed here is still kept by Windlet.Telemetry, and get-account reads it.
/// </summary>
public interface IKeyUsesFeed
{
    bool IsOn { get; }

    /// <summary>Reading when it returns: every key's use told from now on.</summary>
    Task<IKeyUsesSubscription> OpenAsync(CancellationToken ct);
}
