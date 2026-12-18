using System.Security.Claims;
using System.Threading.RateLimiting;
using Windlet.Api.Auth;
using Windlet.Contracts.Model;
using Windlet.Services;

namespace Windlet.Api.Middleware;

/// <summary>
/// The host's global limiter, per CALLER: the platform credential its own bucket; a node by its own key, and all of its account's
/// nodes together again; else the account when the request proves one, its person's pages apart from its agents' keys, so an agent
/// reading too often never blanks its person's pages (Windlet.Ui#13); else the address. A node talks every few seconds (readings
/// every 5, logs every 2 while a job writes, its facts), so it counts apart from its siblings and from its account's people and
/// agents, and more nodes never mean an unbounded account. A node's buckets are token buckets refilled one permit each window/limit,
/// so a refused node is told when its next permit comes (a sliding window frees a burst only a whole window later). Neither of a node's buckets spends on what the other refuses: under one lock, its own is looked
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
        // A permit comes back each window/limit, so a limit is at least 1 and at most one a millisecond.
        var most = rl.GlobalWindowSeconds * 1000L;
        if (rl.NodePermitLimit < 1 || rl.NodePermitLimit > most)
            throw new ArgumentException($"RateLimit:NodePermitLimit is {rl.NodePermitLimit}: set it from 1 to {most}, the requests one node may send a window (RateLimit:GlobalWindowSeconds).");
        if (rl.AccountNodesPermitLimit < 1 || rl.AccountNodesPermitLimit > most)
            throw new ArgumentException($"RateLimit:AccountNodesPermitLimit is {rl.AccountNodesPermitLimit}: set it from 1 to {most}, the requests an account's nodes may send together a window (RateLimit:GlobalWindowSeconds).");
        var window = TimeSpan.FromSeconds(rl.GlobalWindowSeconds);
        TokenBucketRateLimiterOptions Bucket(int limit) =>
            new() { TokenLimit = limit, TokensPerPeriod = 1, ReplenishmentPeriod = window / limit, AutoReplenishment = true };

        _perCaller = PartitionedRateLimiter.Create<HttpContext, string>(ctx =>
        {
            if (ctx.User.HasClaim("AuthType", AuthTypes.PlatformApiKey))
                return RateLimitPartition.GetSlidingWindowLimiter("platform",
                    _ => new SlidingWindowRateLimiterOptions { PermitLimit = rl.PlatformGlobalPermitLimit, Window = window, SegmentsPerWindow = Segments });
            if (NodeOf(ctx.User) is { } node)
                return RateLimitPartition.GetTokenBucketLimiter($"node:{node.Id}", _ => Bucket(rl.NodePermitLimit));
            var account = ctx.User.FindFirst("TenantId")?.Value;
            var admin = AdminLane.IsAdmin(ctx.User) ? AdminLane.AdminIdOf(ctx.User) : null;
            return RateLimitPartition.GetSlidingWindowLimiter(account is { Length: > 0 } ? $"tenant:{account}/{CallerOf(ctx.User)}" : admin is not null ? $"admin:{admin}" : ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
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

    /// <summary>Whose budget an account's request spends: its person's pages (a session) or its agents' keys together.</summary>
    public static string CallerOf(ClaimsPrincipal user) =>
        user.HasClaim("AuthType", AuthTypes.Session) || user.HasClaim("AuthType", AuthTypes.AdminSession) ? "pages" : "agents";

    /// <summary>Whose budget a refused request spent, in the words its 429 says.</summary>
    public static string BudgetOf(ClaimsPrincipal user) =>
        AdminLane.IsAdmin(user) ? "this administrator's credential"
        : user.HasClaim("AuthType", AuthTypes.Session) ? "this person's pages"
        : user.HasClaim("AuthType", AuthTypes.NodeKey) ? "this node's key"
        : user.HasClaim("AuthType", AuthTypes.PlatformApiKey) ? "the platform's credential"
        : user.HasClaim("AuthType", AuthTypes.ApiKey) || user.HasClaim("AuthType", AuthTypes.BestToken) || user.HasClaim("AuthType", AuthTypes.AdminKey) ? "this account's agent keys"
        : "this address";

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
