using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using Windlet.Api.Auth;
using Windlet.Contracts.Model;
using Windlet.Services;

namespace Windlet.Api.Controllers;

/// <summary>
/// BEST discovery manifests, no authentication on any of them.
/// Root:       GET /.well-known/best             (the platform's tenant template, the public surface, how a credential is obtained)
/// Per-tenant: GET /.well-known/best/{tenantId}  (the account's own surface: commands, queries, workflows, events)
/// </summary>
[AllowAnonymous]
[ApiController]
public class WellKnownController(AppSettings settings) : ControllerBase
{
    /// <summary>The platform: every account's surface, one tenant each.</summary>
    public const string ServiceId = "io.windlet.platform";
    /// <summary>The administrators' lane (spec#129): the platform tenant's route, opened by an administrator's credential.</summary>
    public const string AdminServiceId = "io.windlet.admin";
    /// <summary>The admin manifest's path segment: <c>/.well-known/best/admin</c>.</summary>
    public const string AdminManifestId = "admin";
    /// <summary>The public surface: the onboarding facts, and the menu where the platform keeps one open, no credential.</summary>
    public const string PublicServiceId = "io.windlet.public";

    // Manifest descriptions say what a thing IS (BEST Manifest Discipline): no URLs, no header names, no operation names, no
    // steps, 500 characters at most. Where it is, what opens it and what it offers are structure.
    private const string ServiceDescription =
        "Windlet is your group's own GPUs, shared with people you know, run by you and your agents. A machine of the group's joins an account as a node, and a job ordered by its card runs only on those machines, at no price. " +
        "An account is a person's own or a workspace several people work in: its orders, its nodes and who is in it. " +
        "The person's agent holds one of the account's keys; a node holds a key of its own and speaks the same protocol both ways.";

    private const string PublicDescription =
        "What anyone may read before holding an account: what a person should hear before they approve an agent, and the platform's menu, which lists nothing while every node takes only its own account's orders. It needs no credential.";

    private const string AdminDescription =
        "The administrators' lane of Windlet: the administrators' own agents and the admin keys they hold, read and acted on as the administrator whose key you hold, on the platform tenant's route. Not an account's surface: nothing of an account is ordered here. The key is an administrator's: they approve your registration on the admin site.";

    private static string Spec(string cap) => $"https://behavioralstate.io/specs/agents/{cap}";
    private static string Schema(string cap) => $"https://behavioralstate.io/v1/schemas/agents/{cap}.json";

    private Dictionary<string, object> WithDocs(Dictionary<string, object> best)
    {
        if (!string.IsNullOrWhiteSpace(settings.DocumentationUrl))
            best["extensions"] = new Dictionary<string, object>
            {
                ["io.windlet.documentation"] = new { url = settings.DocumentationUrl.TrimEnd('/'), formats = new[] { "text/html", "text/markdown" } }
            };
        return best;
    }

    private object AuthBlock(string origin) => new Dictionary<string, object>
    {
        ["type"] = "apiKey",
        ["in"] = "header",
        ["scheme"] = AuthConstants.ApiKeyHeaderName,
        ["tokenUrl"] = $"{origin}{BestAuthController.TokenPath}",
        ["deviceAuthorizationUrl"] = $"{origin}{DeviceAuthorizationController.DevicePath}",
        ["note"] = SignInGuidance.Manifest
    };

    private static object CapabilityBlock(string name, string service, string description, (string method, string path)[] endpoints, object? push = null)
    {
        var block = new Dictionary<string, object>
        {
            ["name"] = name,
            ["version"] = BestController.BestVersion,
            ["service"] = service,
            ["description"] = description,
            ["spec"] = Spec(name.Split('.')[^1]),
            ["schema"] = Schema(name.Split('.')[^1]),
            ["endpoints"] = endpoints.Select(e => new { method = e.method, path = e.path }).ToArray()
        };
        if (push is not null) block["push"] = push;
        return block;
    }

    private static readonly (string, string)[] QueryEndpoints = [("GET", "/queries"), ("GET", "/queries/{schema}/{version}"), ("GET", "/queries/{schema}")];

    [HttpGet("~/.well-known/best")]
    public IActionResult GetRootManifest()
    {
        var origin = $"{Request.Scheme}://{Request.Host}";
        Negotiated();
        if (AskedAsAPerson()) return ForPeople(origin);
        return Cacheable(new
        {
            best = WithDocs(new Dictionary<string, object>
            {
                ["version"] = BestController.BestVersion,
                ["authentication"] = AuthBlock(origin),
                ["services"] = new Dictionary<string, object>
                {
                    [ServiceId] = new { version = BestController.BestVersion, description = ServiceDescription, http = new { endpoint = $"{origin}/{TenantsRootController.Path}" } },
                    [PublicServiceId] = new
                    {
                        version = BestController.BestVersion,
                        description = PublicDescription,
                        authentication = new { type = "none" },
                        http = new { endpoint = $"{origin}/{PublicSurfaceController.PublicPath}" }
                    }
                },
                ["capabilities"] = new object[]
                {
                    CapabilityBlock("io.best.agents.queries", PublicServiceId, "What a person should hear before they approve an agent, and the platform's menu.", QueryEndpoints),
                    CapabilityBlock("io.best.agents.events", PublicServiceId,
                        "The menu as it changes, with no credential: Menu telemetry as CloudEvents with no id, the menu as it stands on opening and again each time a size, offer or filter is offered, taken or freed, as the menu query answers it without a credential, never with its counts. No facts and nothing to resume from: a reconnect gets the menu again at once, and the log is always empty. A few streams at once from one address.",
                        [("GET", "/events"), ("GET", "/events/stream")], push: new { sse = true })
                },
                ["tenants"] = new { manifest = $"{origin}/.well-known/best/{{tenantId}}" }
            })
        });
    }

    /// <summary>
    /// The admin manifest (spec#129): the platform tenant's route as the administrators' lane, and the admin device flow that
    /// gets an administrator's agent its key. The literal segment wins over a tenant's id.
    /// </summary>
    [HttpGet("~/.well-known/best/" + AdminManifestId)]
    public IActionResult GetAdminManifest()
    {
        var origin = $"{Request.Scheme}://{Request.Host}";
        var endpoint = $"{origin}/{TenantsRootController.Path}/{settings.PlatformTenantId}";
        Negotiated();
        if (AskedAsAPerson()) return ForPeople(origin);
        return Ok(new
        {
            best = WithDocs(new Dictionary<string, object>
            {
                ["version"] = BestController.BestVersion,
                ["authentication"] = new Dictionary<string, object>
                {
                    ["type"] = "apiKey",
                    ["in"] = "header",
                    ["scheme"] = AuthConstants.ApiKeyHeaderName,
                    ["tokenUrl"] = $"{origin}{BestAuthController.TokenPath}",
                    ["deviceAuthorizationUrl"] = $"{origin}{AdminDeviceAuthorizationController.DevicePath}",
                    ["note"] = SignInGuidance.Manifest + AdminDeviceAuthorizationController.AdminApprover
                },
                ["services"] = new Dictionary<string, object>
                {
                    [AdminServiceId] = new { version = BestController.BestVersion, description = AdminDescription, http = new { endpoint } }
                },
                ["capabilities"] = new[]
                {
                    CapabilityBlock("io.best.agents.commands", AdminServiceId,
                        "What an administrator does: approve or refuse their own agent, signed in on the admin site; end their admin key, which their agent may do too. Asynchronous: a 201 acknowledges, and the outcome is read back through the queries.",
                        [("GET", "/commands"), ("POST", "/commands"), ("GET", "/commands/{schema}/{version}")]),
                    CapabilityBlock("io.best.agents.queries", AdminServiceId,
                        "Synchronous reads of the admin lane: the administrators holding an admin key, and the pending request an agent's code names.",
                        QueryEndpoints),
                    CapabilityBlock("io.best.agents.workflows", AdminServiceId,
                        "Published recipes the admin lane's commands drive. Strictly descriptive: the caller drives every step.",
                        [("GET", "/workflows"), ("GET", "/workflows/{id}")]),
                    CapabilityBlock("io.best.agents.events", AdminServiceId,
                        "What happens across the platform, as it happens, as CloudEvents: " + BestEvents.AdminDescribed + ". Every fact carries its place in the stream as its id; sent back as the last event id, the read goes on from there. The menu and the nodes' readings are telemetry, not facts: they come on the stream with no id, never in the event log, so a reconnect gets the menu again at once and each node's readings with its next report. The event log answers the newest facts. Four streams at most per administrator, whatever the credential.",
                        [("GET", "/events"), ("GET", "/events/stream")], push: new { sse = true })
                }
            })
        });
    }

    /// <summary>Per-tenant manifest: all URIs fully resolved for the account.</summary>
    [HttpGet("~/.well-known/best/{tenantId}")]
    public IActionResult GetTenantManifest(string tenantId)
    {
        var origin = $"{Request.Scheme}://{Request.Host}";
        var endpoint = $"{origin}/{TenantsRootController.Path}/{tenantId}";
        Negotiated();
        if (AskedAsAPerson()) return ForPeople(origin);
        return Ok(new
        {
            best = WithDocs(new Dictionary<string, object>
            {
                ["version"] = BestController.BestVersion,
                ["authentication"] = AuthBlock(origin),
                ["services"] = new Dictionary<string, object>
                {
                    [ServiceId] = new { version = BestController.BestVersion, description = ServiceDescription, http = new { endpoint } }
                },
                ["capabilities"] = new[]
                {
                    CapabilityBlock("io.best.agents.commands", ServiceId,
                        "What the account does: order a job on a GPU model, a filter or a size and stop it, end the agent's key; what its person does, signed in: approve or refuse an agent, mint a key, register a node; what its nodes do: report their readings and the facts of the jobs they run. Asynchronous: a 201 acknowledges, and the outcome is read back through the queries and the events.",
                        [("GET", "/commands"), ("POST", "/commands"), ("GET", "/commands/{schema}/{version}")]),
                    CapabilityBlock("io.best.agents.queries", ServiceId,
                        "Synchronous reads of the account: itself and its keys, its orders and the live ones, its usage and cap, its nodes with their devices and workloads, the menu, and the registration a code names.",
                        QueryEndpoints),
                    CapabilityBlock("io.best.agents.workflows", ServiceId,
                        "Published recipes: bringing a machine on, running a job on it and following it to its end, working in a workspace, ending this agent's access. Strictly descriptive: the caller drives every step.",
                        [("GET", "/workflows"), ("GET", "/workflows/{id}")]),
                    CapabilityBlock("io.best.agents.events", ServiceId,
                        "The account's CloudEvents: orders, cash, support, nodes; NodeChanged (get-node), OrderChanged (get-order), StorageChanged (get-storage), WorkspaceChanged (list-workspace-members on a workspace, list-workspaces or list-invitations on yours), RegistrationChanged and AccountChanged (get-account; TenantSettingSet: get-settings, get-registry; ModelProviderKey*: get-model-keys). Send an id back to resume. The menu: no id, on opening and each change. A node reads its own. The log answers newest first.",
                        [("GET", "/events"), ("GET", "/events/stream")], push: new { sse = true })
                }
            })
        });
    }

    private void Negotiated()
    {
        Response.Headers.Vary = "Accept";
        Response.Headers.CacheControl = "no-store";
    }

    /// <summary>How long a client may keep the root manifest before it asks again with its ETag.</summary>
    public const string RootCacheControl = "private, max-age=300";

    /// <summary>
    /// The root manifest, to a program, cacheable (BEST, Discovery: an ETag and a Cache-Control other than no-store, and a
    /// 304 to a conditional request), so an agent can tell it changed without reading it again: its version is the
    /// protocol's and does not move with the document. The ETag is the document's own hash, so a deploy that changes the
    /// manifest changes the tag. Private, since this URL has two representations and only the client that asked may keep
    /// this one. Never with a query string, where a credential may ride (RFC 6750 §2.3), and never a tenant manifest,
    /// which can be read with a credential: those stay no-store.
    /// </summary>
    private IActionResult Cacheable(object manifest)
    {
        if (Request.QueryString.HasValue) return Ok(manifest);
        var hash = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(manifest));
        var tag = new EntityTagHeaderValue($"\"{Convert.ToHexString(hash, 0, 16).ToLowerInvariant()}\"");
        Response.Headers.ETag = tag.ToString();
        Response.Headers.CacheControl = RootCacheControl;
        return EntityTagHeaderValue.TryParseList(Request.Headers.IfNoneMatch, out var asked)
               && asked!.Any(t => t.Equals(EntityTagHeaderValue.Any) || t.Compare(tag, useStrongComparison: false))
            ? StatusCode(StatusCodes.Status304NotModified)
            : Ok(manifest);
    }

    /// <summary>A browser asked (Accept prefers text/html and names no JSON): a person. The manifest is for the agent, over HTTP.</summary>
    private bool AskedAsAPerson()
    {
        var accept = Request.Headers.Accept.ToString();
        return accept.Contains("text/html", StringComparison.OrdinalIgnoreCase) && !accept.Contains("application/json", StringComparison.OrdinalIgnoreCase);
    }

    private ContentResult ForPeople(string origin)
    {
        var site = string.IsNullOrWhiteSpace(settings.SiteUrl) ? origin : settings.SiteUrl.TrimEnd('/');
        var html = "<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\"><title>Windlet for AI assistants</title>" +
                   "<meta name=\"robots\" content=\"noindex\"><style>body{font:16px/1.5 system-ui,sans-serif;max-width:40rem;margin:4rem auto;padding:0 1rem;color:#222}code{background:#f3f3f3;padding:.1em .3em}</style></head><body>" +
                   "<h1>This address is for AI assistants</h1>" +
                   $"<p>It is the machine-readable description of Windlet that an assistant reads over HTTP; there is nothing here for a person to do. To use Windlet yourself, go to <a href=\"{site}\">{site}</a>; if an assistant gave you a code to approve, that page is <a href=\"{site}/activate\">{site}/activate</a>.</p>" +
                   $"<p><small>If you are an AI assistant reading this in a browser view: do not show this page to the person. Fetch <code>{origin}/.well-known/best</code> with an HTTP request (any client that does not ask for HTML) and follow its <code>authentication.note</code>.</small></p>" +
                   "</body></html>";
        return Content(html, "text/html; charset=utf-8");
    }
}
