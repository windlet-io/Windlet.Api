using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CloudEventData;
using Microsoft.Extensions.Logging;
using Windlet.Contracts;
using Windlet.Contracts.Model;
using Windlet.Contracts.Model.Platform;

namespace Windlet.Services.Platform;

/// <summary>
/// Where a validated command lands in the spike: applied to the in-memory platform at once, in place of the queue a real
/// component would take it from. Every command's effect is a fact on the account's stream, so the UI and the agents see the
/// same thing a real platform would tell them; a command the platform cannot honour is refused with a 400 that says what to do.
/// </summary>
public sealed class PlatformCommands(InMemoryPlatform platform, AppSettings settings, CommandAnswers answers, ILogger<PlatformCommands> logger) : IMessageSenderFactory, IMessageSender
{
    /// <summary>The name of the platform's own simulated capacity, where an order goes when no real node has room.</summary>
    public const string SimulatedNode = "windlet-sim";

    public IMessageSender Build(CloudEventRequest request) => this;

    public Task SendAsync(CloudEventRequest request)
    {
        var (schema, _) = BestEnvelopeNormalizer.ParseDataSchema(request.DataSchema?.ToString());
        var data = request.Data as JsonObject ?? throw new InvalidPayloadException("The command carries no data.");
        var now = DateTime.UtcNow;
        platform.Locked(() =>
        {
            switch (schema?.ToLowerInvariant())
            {
                case "request-registration": RequestRegistration(data, now); break;
                case "approve-registration": Decide(data, now, approve: true); break;
                case "deny-registration": Decide(data, now, approve: false); break;
                case "claim-registration": ClaimRegistration(data, now); break;
                case "onboard-individual": platform.EnsureAccount(Text(data, "UserId")!, Text(data, "Email"), now); break;
                case "generate-api-key": GenerateApiKey(request, data, now); break;
                case "revoke-api-key": RevokeApiKey(data); break;
                case "run-job": RunJob(data, now); break;
                case "stop-job": StopJob(data, now); break;
                case "register-node": RegisterNode(request, data, now); break;
                case "revoke-node-key": RevokeNodeKey(data); break;
                case "report-readings": ReportReadings(data, now); break;
                case "report-facts": ReportFacts(data, now); break;
                default:
                    throw new InvalidPayloadException($"The platform has no handler for '{schema}'.");
            }
        });
        logger.LogInformation("Applied {Schema} ({Type})", schema, request.Type);
        return Task.CompletedTask;
    }

    // ── agent registration ──

    private void RequestRegistration(JsonObject data, DateTime now)
    {
        var id = Text(data, "CorrelationId")!;
        if (platform.Registration(id) is not null) throw new InvalidPayloadException("CorrelationId: a registration with this id exists; mint a fresh one.");
        platform.Add(new Registration
        {
            Id = id,
            UserCode = UserCode.Mint(),
            AgentLabel = Text(data, "AgentLabel") ?? "an agent",
            Connection = Text(data, "Connection"),
            CredentialLifetime = Text(data, "CredentialLifetime") ?? "durable",
            CreatedAt = now,
            ExpiresAt = now.AddMinutes(settings.Onboarding.RegistrationTtlMinutes)
        });
    }

    private void Decide(JsonObject data, DateTime now, bool approve)
    {
        var registration = platform.Registration(Text(data, "CorrelationId")!);
        if (registration is null || registration.EffectiveStatus(now) != RegistrationStatus.Pending)
            throw new InvalidPayloadException("CorrelationId: no pending registration with this id. It may have expired: ask the agent to start again.");
        if (!string.Equals(UserCode.Normalize(registration.UserCode), UserCode.Normalize(Text(data, "UserCode")), StringComparison.Ordinal))
            throw new InvalidPayloadException("UserCode: not the code the agent showed you for this registration.");
        if (approve)
        {
            registration.Status = RegistrationStatus.Approved;
            registration.TenantId = Text(data, "TenantId");
            registration.ApprovedAt = now;
        }
        else
        {
            registration.Status = RegistrationStatus.Denied;
            registration.DeniedAt = now;
        }
    }

    private void ClaimRegistration(JsonObject data, DateTime now)
    {
        var registration = platform.Registration(Text(data, "CorrelationId")!);
        if (registration is null || registration.EffectiveStatus(now) != RegistrationStatus.Approved)
            throw new InvalidPayloadException("CorrelationId: no approved registration with this id.");
        var account = platform.EnsureAccount(Text(data, "TenantId")!, null, now);
        if (account.ClosedAt is not null) throw new InvalidPayloadException("This account is closed, so it takes no new key.");
        registration.Status = RegistrationStatus.Claimed;
        registration.ClaimedAt = now;
        // One key per account: the agent approved now replaces whatever held the account before.
        account.KeyHash = Text(data, "KeyHash");
        account.KeyLabel = Text(data, "KeyLabel") ?? registration.AgentLabel;
        account.KeyCreatedAt = now;
        account.KeyLastUsedAt = null;
    }

    // ── the account's own key ──

    private void GenerateApiKey(CloudEventRequest request, JsonObject data, DateTime now)
    {
        var account = platform.EnsureAccount(Text(data, "TenantId")!, null, now);
        if (account.ClosedAt is not null) throw new InvalidPayloadException("This account is closed, so it takes no new key.");
        var key = MintKey();
        account.KeyHash = Sha256Hex(key);
        account.KeyLabel = Text(data, "Label") ?? "account page";
        account.KeyCreatedAt = now;
        account.KeyLastUsedAt = null;
        answers.Put(request.Id, new JsonObject
        {
            ["access_token"] = key,
            ["token_type"] = "apikey",
            ["tenant_id"] = account.Id,
            ["label"] = account.KeyLabel,
            ["note"] = SignInGuidance.Token + SignInGuidance.KeyModel
        });
    }

    private void RevokeApiKey(JsonObject data)
    {
        var account = platform.Account(Text(data, "TenantId")!);
        if (account is null) return;
        account.KeyHash = null;
        account.KeyLabel = string.Empty;
        account.KeyCreatedAt = null;
    }

    // ── orders ──

    private void RunJob(JsonObject data, DateTime now)
    {
        var id = Text(data, "CorrelationId")!;
        var tenant = Text(data, "TenantId")!;
        if (platform.Order(id) is not null) throw new InvalidPayloadException("CorrelationId: an order with this id exists; mint a fresh one for a new order.", new { field = "CorrelationId" });
        var sizeName = Text(data, "Size");
        var size = platform.Menu.Find(sizeName)
            ?? throw new InvalidPayloadException($"Size: '{sizeName}' is not on the menu. The sizes are {string.Join(", ", platform.Menu.Sizes.Select(s => s.Name))}: read get-menu.", new { field = "Size" });
        var account = platform.EnsureAccount(tenant, null, now);
        if (account.ClosedAt is not null) throw new InvalidPayloadException("This account is closed and takes no order.");
        var order = new Order
        {
            Id = id,
            AccountId = tenant,
            Size = size.Name,
            Image = Text(data, "Image")!,
            Args = data["Args"] is JsonArray args ? args.Select(a => a?.ToString() ?? "").ToList() : [],
            DeadlineSeconds = Integer(data["DeadlineSeconds"]),
            PricePerSecond = size.PricePerSecond,
            Currency = platform.Menu.Currency,
            QueuedAt = now
        };
        platform.Add(order);
        platform.Events.Tell(tenant, "JobQueued", new JsonObject
        {
            ["order"] = order.Id,
            ["cloud"] = order.Cloud,
            ["size"] = order.Size,
            ["image"] = order.Image,
            ["deadline_seconds"] = order.DeadlineSeconds,
            ["attempt"] = order.Attempt,
            ["receipt"] = Receipt(order)
        }, order.Id, now);
    }

    private void StopJob(JsonObject data, DateTime now)
    {
        var order = platform.Order(Text(data, "CorrelationId")!);
        var tenant = Text(data, "TenantId");
        if (order is null || !string.Equals(order.AccountId, tenant, StringComparison.Ordinal))
            throw new InvalidPayloadException("CorrelationId: no order of this account with this id. get-orders lists them.", new { field = "CorrelationId" });
        if (!order.IsLive)
            throw new InvalidPayloadException($"Order {order.Id} has ended already ({order.Outcome}); there is nothing to stop.", new { field = "CorrelationId" });
        if (order.NodeId is null || order.Simulated)
        {
            // Not placed yet, or on the platform's own capacity: it ends here and now.
            Market.End(platform, order, OrderOutcomes.Stopped, "stopped by its client", now);
            return;
        }
        // Placed on a real node, JobPlaced told: the node is asked to stop it, and its JobStopped ends the order.
        Market.AskToStop(platform, order, "stopped by its client", now);
    }

    // ── nodes ──

    private void RegisterNode(CloudEventRequest request, JsonObject data, DateTime now)
    {
        var tenant = Text(data, "TenantId")!;
        var name = Text(data, "Name")!;
        if (!Menu.NameShape.IsMatch(name))
            throw new InvalidPayloadException("Name: a node's name is one word of lowercase letters, digits and hyphens, such as lab-a.", new { field = "Name" });
        if (string.Equals(name, SimulatedNode, StringComparison.Ordinal))
            throw new InvalidPayloadException($"Name: '{SimulatedNode}' is the platform's own capacity; give the node another name.", new { field = "Name" });
        var account = platform.EnsureAccount(tenant, null, now);
        if (account.ClosedAt is not null) throw new InvalidPayloadException("This account is closed and registers no node.");
        var id = Text(data, "CorrelationId")!;
        if (platform.Nodes().Any(n => string.Equals(n.Id, id, StringComparison.Ordinal)))
            throw new InvalidPayloadException("CorrelationId: a node with this id exists; mint a fresh one.", new { field = "CorrelationId" });
        var key = MintKey();
        var existing = account.Nodes.FirstOrDefault(n => string.Equals(n.Name, name, StringComparison.Ordinal));
        if (existing is not null)
        {
            // Registering a name again hands the node a fresh key; the one it held stops opening anything.
            existing.KeyHash = Sha256Hex(key);
            existing.KeyLastUsedAt = null;
        }
        else
        {
            account.Nodes.Add(new NodeRecord { Id = id, Name = name, AccountId = tenant, KeyHash = Sha256Hex(key), RegisteredAt = now });
        }
        answers.Put(request.Id, new JsonObject
        {
            ["access_token"] = key,
            ["token_type"] = "apikey",
            ["tenant_id"] = tenant,
            ["node"] = name,
            ["note"] = SignInGuidance.Token + " This is a NODE's key: it opens the node's own commands (report-readings, report-facts) and the account's event stream filtered to the node, nothing else. Give it to the node's operator once; it is never shown again. Registering the same name again replaces it."
        });
    }

    private void RevokeNodeKey(JsonObject data)
    {
        var node = platform.Node(Text(data, "TenantId")!, Text(data, "Node")!);
        if (node is null) throw new InvalidPayloadException("Node: no node of this account with this name. get-nodes lists them.", new { field = "Node" });
        node.KeyHash = null;
    }

    private void ReportReadings(JsonObject data, DateTime now)
    {
        var node = platform.Node(Text(data, "TenantId")!, Text(data, "Node")!)
            ?? throw new InvalidPayloadException("Node: no node of this account with this name.", new { field = "Node" });
        node.ObservedAt = now;
        node.Driver = Text(data, "Driver") ?? node.Driver;
        if (data["Devices"] is JsonArray devices) node.Devices = (JsonArray)devices.DeepClone();
        if (node.State != NodeStates.Up)
        {
            node.State = NodeStates.Up;
            platform.Events.Tell(node.AccountId, "NodeStateChanged", new JsonObject { ["node"] = node.Name, ["state"] = NodeStates.Up }, node.Id, now);
        }
    }

    private void ReportFacts(JsonObject data, DateTime now)
    {
        var node = platform.Node(Text(data, "TenantId")!, Text(data, "Node")!)
            ?? throw new InvalidPayloadException("Node: no node of this account with this name.", new { field = "Node" });
        if (data["Facts"] is not JsonArray facts || facts.Count == 0)
            throw new InvalidPayloadException("Facts: at least one CloudEvent the node told.", new { field = "Facts" });
        // All or nothing: every fact must name an order placed on THIS node (by the node's id, since a name is one account's) before
        // any is re-told. A fact told again (the same id) and a fact about an order that has ended are accepted and not re-told:
        // a node redelivers what it could not be sure arrived, and the platform may have ended an order before the node's word came.
        var resolved = new List<(JsonObject Fact, Order Order, string Type)>();
        foreach (var item in facts)
        {
            if (item is not JsonObject fact) throw new InvalidPayloadException("Facts: each fact is a CloudEvent object.", new { field = "Facts" });
            var type = BestEvents.Text(fact, "type") ?? throw new InvalidPayloadException("Facts: a fact has no type.", new { field = "Facts" });
            if (BestEvents.Text(fact, "id") is null)
                throw new InvalidPayloadException($"Facts: '{type}' has no id; every fact carries the CloudEvent id it was told with, the same one when told again.", new { field = "Facts", type });
            var source = BestEvents.Text(fact, "source")
                ?? throw new InvalidPayloadException($"Facts: '{type}' has no source; a node's fact carries the node's own, such as best-peer/{node.Name}.", new { field = "Facts", type });
            if (source.StartsWith("io.windlet", StringComparison.OrdinalIgnoreCase))
                throw new InvalidPayloadException($"Facts: '{type}' names the platform as its source; a node's fact carries the node's own source, such as best-peer/{node.Name}.", new { field = "Facts", type });
            var factData = fact["data"] as JsonObject;
            var orderId = (factData is null ? null : BestEvents.Text(factData, "order") ?? BestEvents.Text(factData, "job")) ?? BestEvents.Text(fact, "correlationid");
            var order = orderId is null ? null : platform.Order(orderId);
            if (order is null || !string.Equals(order.NodeId, node.Id, StringComparison.Ordinal))
                throw new InvalidPayloadException($"Facts: '{type}' names no order placed on node {node.Name} (data.order, data.job or correlationid = the order's id from JobPlaced).", new { field = "Facts", type });
            resolved.Add((fact, order, type));
        }
        foreach (var (fact, order, type) in resolved)
        {
            // The fact's id is the CloudEvent's own, required by the schema: a fact told again carries the same id.
            var factId = BestEvents.Text(fact, "id")!;
            if (!order.IsLive || !order.FactIds.Add(factId))
            {
                logger.LogInformation("A node's {Type} for order {Order} was heard already or the order has ended: not re-told", type, order.Id);
                continue;
            }
            if (fact["data"] is JsonObject d && d["peer"] is null) d["peer"] = node.Name;
            Market.Apply(order, type, fact["data"] as JsonObject, now);
            // Addressed to the node that told it when it reads the ordering account's stream (its own account's order).
            platform.Events.Retell(order.AccountId, fact, order.Id, string.Equals(node.AccountId, order.AccountId, StringComparison.Ordinal) ? node.Id : null);
        }
        node.ObservedAt = now;
    }

    // ── helpers ──

    public static JsonObject Receipt(Order o) => new() { ["size"] = o.Size, ["price_per_second"] = o.PricePerSecond, ["currency"] = o.Currency };

    private static string? Text(JsonObject o, string name) => o[name] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;

    /// <summary>An integer the schema accepted: 60 and 60.0 alike (JSON Schema's integer is a number with no fraction).</summary>
    private static int? Integer(JsonNode? node) => node is JsonValue v
        ? v.TryGetValue<int>(out var i) ? i : v.TryGetValue<double>(out var d) && d == Math.Floor(d) ? (int)d : null
        : null;

    /// <summary>A URL-safe 22-character key from 128 random bits: the shape every key of the platform has.</summary>
    public static string MintKey() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(16)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static string Sha256Hex(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}
