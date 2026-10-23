using Api.Auth;
using Contracts;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Services;

namespace Api.Hubs;

/// <summary>
/// What is live but never stored (Sudio.Docs#144): a running job's reading at each check (still waiting for a GPU, a studio setting up,
/// still drawing, still shooting). DotQuant's TradeHub pattern, one group per account:
/// <list type="bullet">
/// <item>a page connects with the person's session and the account it shows (<c>?tenantId=</c>): their own, or a workspace they are a
/// member of, by the same rule as every call; it hears <c>ProgressRead</c>.</item>
/// <item>a studio component connects as the <c>server</c> client type with the internal credential: the Generator reports readings
/// (<see cref="ReportProgress"/>), and the BaaS follows an account (<see cref="FollowAccount"/>) to hand its readings to the account's
/// agents on the BEST events stream.</item>
/// </list>
/// One replica, as the Api runs: no backplane. Stored changes stay the Synchroniser's hub's.
/// </summary>
[Authorize]
public sealed class LiveHub(IDataReader reader, ILogger<LiveHub> logger) : Hub
{
    public const string Path = "/api/synion/livehub";
    public const string ServerClient = "server";
    public const string ProgressRead = "ProgressRead";

    /// <summary>The readings a check may report, by the names the page and the agents read (the events they replaced).</summary>
    public static readonly IReadOnlySet<string> Readings = new HashSet<string>(StringComparer.Ordinal)
    {
        "StoryboardStillWaitingForGpuV1", "StoryboardStudioStillSettingUpV1", "StoryboardStillDrawingV1",
        "FilmStillWaitingForGpuV1", "FilmStudioStillSettingUpV1", "FilmStillShootingV1"
    };

    private bool IsServer => Context.Items.TryGetValue("clientType", out var type) && Equals(type, ServerClient);

    public override async Task OnConnectedAsync()
    {
        var query = Context.GetHttpContext()?.Request.Query;
        if (string.Equals(query?["clientType"].ToString(), ServerClient, StringComparison.Ordinal))
        {
            if (Context.User?.HasClaim("AuthType", InternalSecretAuthenticationHandler.Claim) != true)
            {
                logger.LogWarning("Live hub: a server client without the internal credential was refused");
                Context.Abort();
                return;
            }
            Context.Items["clientType"] = ServerClient;
            return;
        }
        var person = WorkspaceAccess.PersonOf(Context.User);
        var tenant = AccountOf(query?["tenantId"].ToString());
        if (person is null || tenant is null || !await MayListenAsync(person, tenant))
        {
            Context.Abort();
            return;
        }
        await Groups.AddToGroupAsync(Context.ConnectionId, tenant);
    }

    /// <summary>A running job's reading, from a studio component: told to the account's pages and the bridges following it.</summary>
    public async Task ReportProgress(ProgressReport report)
    {
        if (!IsServer || AccountOf(report.TenantId) is not { } tenant || !Readings.Contains(report.Reading) || AssetOf(report.AssetId) is not { } asset) return;
        await Clients.Group(tenant).SendAsync(ProgressRead, new { tenantId = tenant, assetId = asset, reading = report.Reading, at = report.At });
    }

    /// <summary>A studio component follows an account's readings (the BaaS, for that account's events stream).</summary>
    public async Task<bool> FollowAccount(string tenantId)
    {
        if (!IsServer || AccountOf(tenantId) is not { } tenant) return false;
        await Groups.AddToGroupAsync(Context.ConnectionId, tenant);
        return true;
    }

    public async Task UnfollowAccount(string tenantId)
    {
        if (IsServer && AccountOf(tenantId) is { } tenant) await Groups.RemoveFromGroupAsync(Context.ConnectionId, tenant);
    }

    private async Task<bool> MayListenAsync(string person, string tenant)
    {
        if (string.Equals(person, tenant, StringComparison.OrdinalIgnoreCase)) return true;
        var (ok, role) = await WorkspaceAccess.RoleAsync(reader, person, tenant);
        return ok && role is not null;
    }

    /// <summary>An account's id as the studio mints it, lowercased: letters, digits and '-', at most 64 characters.</summary>
    internal static string? AccountOf(string? raw)
    {
        var id = raw?.Trim().ToLowerInvariant();
        return string.IsNullOrEmpty(id) || id.Length > 64 || !id.All(c => char.IsAsciiLetterOrDigit(c) || c == '-') ? null : id;
    }

    /// <summary>An asset id as the studio mints it: asset://{kind}/{uuid}, lowercased.</summary>
    internal static string? AssetOf(string? raw)
    {
        var id = raw?.Trim().ToLowerInvariant();
        if (id is null || !id.StartsWith("asset://", StringComparison.Ordinal)) return null;
        var parts = id["asset://".Length..].Split('/');
        return parts.Length == 2 && parts[0].Length is > 0 and <= 32 && parts[0].All(char.IsAsciiLetterLower) && Guid.TryParse(parts[1], out _) ? id : null;
    }
}

/// <summary>A running job's reading, as a studio component reports it.</summary>
public sealed record ProgressReport(string TenantId, string AssetId, string Reading, DateTime At);
