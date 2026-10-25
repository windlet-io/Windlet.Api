using System.Security.Claims;
using System.Threading.RateLimiting;
using Windlet.Contracts.Model;
using Windlet.Services;

namespace Windlet.Api.Middleware;

/// <summary>
/// The host's global limiter, per CALLER: the platform credential its own bucket; a node by its own key, and all of its account's
/// nodes together again; else the account when the request proves one, else the address. A node talks every few seconds (readings
/// every 5, logs every 2 while a job writes, its facts), so it counts apart from its siblings and from its account's people and
/// agents, and more nodes never mean an unbounded account. A node's buckets are token buckets refilled in up to six equal parts of
/// the window (the most that divide its limit evenly), so a refused node is told when its next permit comes (a sliding window frees a
/// burst only a whole window later). Neither of a node's buckets spends on what the other refuses: under one lock, its own is looked
/// at first, then the account's is taken, then its own.
/// </summary>
public sealed class NodeAwareRateLimiter : PartitionedRateLimiter<HttpContext>
{
    private const int Segments = 6;
    private readonly PartitionedRateLimiter<HttpContext> _perCaller;
    private readonly PartitionedRateLimiter<HttpContext> _accountNodes;
    private readonly Lock _nodes = new();

    public NodeAwareRateLimiter(RateLimitSettings rl)
    {
        if (rl.NodePermitLimit < 1) throw new ArgumentException($"RateLimit:NodePermitLimit is {rl.NodePermitLimit}: set it to 1 or more, the requests one node may send a window.");
        if (rl.AccountNodesPermitLimit < 1) throw new ArgumentException($"RateLimit:AccountNodesPermitLimit is {rl.AccountNodesPermitLimit}: set it to 1 or more, the requests an account's nodes may send together a window.");
        var window = TimeSpan.FromSeconds(rl.GlobalWindowSeconds);
        TokenBucketRateLimiterOptions Bucket(int limit)
        {
            var parts = Enumerable.Range(1, Segments).Last(p => limit % p == 0);
            return new() { TokenLimit = limit, TokensPerPeriod = limit / parts, ReplenishmentPeriod = window / parts, AutoReplenishment = true };
        }

        _perCaller = PartitionedRateLimiter.Create<HttpContext, string>(ctx =>
        {
            if (ctx.User.HasClaim("AuthType", AuthTypes.PlatformApiKey))
                return RateLimitPartition.GetSlidingWindowLimiter("platform",
                    _ => new SlidingWindowRateLimiterOptions { PermitLimit = rl.PlatformGlobalPermitLimit, Window = window, SegmentsPerWindow = Segments });
            if (NodeOf(ctx.User) is { } node)
                return RateLimitPartition.GetTokenBucketLimiter($"node:{node.Id}", _ => Bucket(rl.NodePermitLimit));
            var account = ctx.User.FindFirst("TenantId")?.Value;
            return RateLimitPartition.GetSlidingWindowLimiter(account is { Length: > 0 } ? $"tenant:{account}" : ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                _ => new SlidingWindowRateLimiterOptions { PermitLimit = rl.GlobalPermitLimit, Window = window, SegmentsPerWindow = Segments });
        });
        _accountNodes = PartitionedRateLimiter.Create<HttpContext, string>(ctx =>
            NodeOf(ctx.User) is { } node
                ? RateLimitPartition.GetTokenBucketLimiter($"nodes:{node.Account}", _ => Bucket(rl.AccountNodesPermitLimit))
                : RateLimitPartition.GetNoLimiter("not-a-node"));
    }

    /// <summary>The node a request proves by its key, with its account; null for every other caller.</summary>
    public static (string Id, string Account)? NodeOf(ClaimsPrincipal user) =>
        user.HasClaim("AuthType", AuthTypes.NodeKey) && user.FindFirst("NodeId")?.Value is { Length: > 0 } id && user.FindFirst("TenantId")?.Value is { Length: > 0 } account
            ? (id, account)
            : null;

    /// <summary>The caller's own bucket.</summary>
    public override RateLimiterStatistics? GetStatistics(HttpContext resource) => _perCaller.GetStatistics(resource);

    protected override RateLimitLease AttemptAcquireCore(HttpContext resource, int permitCount)
    {
        if (NodeOf(resource.User) is null) return _perCaller.AttemptAcquire(resource, permitCount);
        lock (_nodes) return AcquireForNode(resource, permitCount);
    }

    private RateLimitLease AcquireForNode(HttpContext resource, int permitCount)
    {
        if (_perCaller.GetStatistics(resource) is { } own && own.CurrentAvailablePermits < permitCount)
            return _perCaller.AttemptAcquire(resource, permitCount);
        var account = _accountNodes.AttemptAcquire(resource, permitCount);
        if (!account.IsAcquired) return account;
        var caller = _perCaller.AttemptAcquire(resource, permitCount);
        if (caller.IsAcquired) return new Both(caller, account);
        account.Dispose();
        return caller;
    }

    protected override ValueTask<RateLimitLease> AcquireAsyncCore(HttpContext resource, int permitCount, CancellationToken cancellationToken) =>
        ValueTask.FromResult(AttemptAcquireCore(resource, permitCount));

    protected override void Dispose(bool disposing)
    {
        if (!disposing) return;
        _perCaller.Dispose();
        _accountNodes.Dispose();
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        await _perCaller.DisposeAsync();
        await _accountNodes.DisposeAsync();
    }

    private sealed class Both(RateLimitLease caller, RateLimitLease account) : RateLimitLease
    {
        public override bool IsAcquired => true;
        public override IEnumerable<string> MetadataNames => caller.MetadataNames;
        public override bool TryGetMetadata(string metadataName, out object? metadata) => caller.TryGetMetadata(metadataName, out metadata);

        protected override void Dispose(bool disposing)
        {
            if (!disposing) return;
            caller.Dispose();
            account.Dispose();
        }
    }
}
