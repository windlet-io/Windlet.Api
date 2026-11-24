using System.Text.Json.Nodes;
using CloudEventData;
using Microsoft.Extensions.Logging;
using Windlet.Contracts;
using Windlet.Contracts.Model;
using Windlet.Contracts.Model.Platform;

namespace Windlet.Services.Platform;

/// <summary>
/// Where a validated account command goes: to Windlet.Accounting's queue, as the component's own command. The envelope is the
/// component's (source <c>accounting</c>, the schema's dataschema, the platform's clock as its <c>time</c>) and the payload only
/// the fields the component's schema declares, which refuses any other, and the sender this host wrote, which the component
/// lifts into its events' metadata before its schema reads the rest (spec#149).
/// Accounting answers nothing and refuses silently (a malformed message it dead-letters), so the edge has refused in words already; a key is minted here and only
/// its hash leaves. A command a person waits on (a key, a decision) answers once its effect shows in the store.
/// </summary>
public sealed class AccountingCommands(ICommandBus bus, IAccountStore store, NodeUpgradeModes upgrades, CommandAnswers answers, AppSettings settings, Menu menu, ILogger<AccountingCommands> logger) : IMessageSender
{
    /// <summary>The commands Accounting takes, each with the fields its schema declares.</summary>
    public static readonly IReadOnlyDictionary<string, string[]> Fields = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
    {
        ["request-registration"] = ["CorrelationId", "AgentLabel", "Email", "Connection", "CredentialLifetime"],
        ["approve-registration"] = ["CorrelationId", "TenantId", "UserCode"],
        ["deny-registration"] = ["CorrelationId", "TenantId", "UserCode", "Reason"],
        ["claim-registration"] = ["CorrelationId", "TenantId", "KeyHash", "KeyLabel"],
        ["onboard-individual"] = ["UserId", "Email"],
        ["generate-api-key"] = ["TenantId", "Hash", "Label"],
        ["revoke-api-key"] = ["TenantId", "KeyId"],
        // The admin lane (spec#129): an administrator's agent, its key on the administrator's own stream.
        ["request-admin-registration"] = ["CorrelationId", "AgentLabel"],
        ["approve-admin-registration"] = ["CorrelationId", "AdminId", "AdminEmail", "UserCode"],
        ["deny-admin-registration"] = ["CorrelationId", "AdminId", "UserCode", "Reason"],
        ["claim-admin-registration"] = ["CorrelationId", "AdminId", "AdminEmail", "KeyHash", "KeyLabel"],
        ["revoke-admin-key"] = ["CorrelationId", "AdminId"],
        ["forget-apikey"] = ["User"],
        // The platform's settings (spec#148): on the platform's own stream, the administrator who set one its sender (spec#149).
        ["set-platform-setting"] = ["CorrelationId", "Name", "Value"],
        // The menu's offers and filters (spec#257): the edge's own command, checked whole and recorded as two platform settings.
        ["set-offers"] = ["Offers", "Filters"],
        // An administrator's override of a global price for one account (spec#201): on that account's stream, the administrator its sender.
        ["set-account-price"] = ["TenantId", "Name", "Value"],
        // An account's own value of a platform setting an administrator gave it (spec#148 decision 8): the same, on the account's stream.
        ["set-account-setting"] = ["TenantId", "Name", "Value"],
        // The account's own settings (spec#148 decision 9): on its own stream, its person or agent the sender.
        ["set-setting"] = ["TenantId", "Name", "Value"],
        ["set-model-provider-key"] = ["TenantId", "Provider", "ProviderKey"],
        ["clear-model-provider-key"] = ["TenantId", "Provider"],
        // What an account is invoiced as (spec#203), on its own stream: its owner or their agent.
        ["set-billing-identity"] = ["TenantId", "LegalName", "RegistrationNumber", "AddressLines", "Country", "PostalCode", "State", "BillingEmail"],
        // An administrator gives an account cash (spec#203): on its Funding stream, the administrator its sender.
        ["grant-cash"] = ["TenantId", "GrantId", "Amount", "Reason"],
        // What the payment provider confirms, relayed from its verified webhook, on the same stream; and an administrator's refund, which the provider's webhook then records.
        ["record-cash-bought"] = ["TenantId", "PaymentRef", "Amount", "Currency", "Kind", "CustomerRef", "InvoiceRef", "BoughtBy", "At"],
        ["record-cash-taken-back"] = ["TenantId", "Ref", "PaymentRef", "Amount", "Reason", "At"],
        ["record-cash-restored"] = ["TenantId", "Ref", "Amount", "Reason", "At"],
        ["refund-cash"] = ["TenantId", "RefundId", "PaymentRef", "Amount", "Reason"],
        ["record-object-stored"] = ["TenantId", "Key", "Bytes", "Upload"],
        ["record-object-deleted"] = ["TenantId", "Key", "Upload"],
        ["record-output-failure"] = ["TenantId", "Order", "Reason"],
        // A workspace's people (spec#200): on its own Collaborating stream, the people's ids written by the edge from the credential.
        ["create-workspace"] = ["CorrelationId", "TenantId", "Name", "OwnerEmail"],
        ["invite-member"] = ["CorrelationId", "TenantId", "InvitationId", "Email", "InvitedBy", "InvitedByEmail"],
        ["accept-invitation"] = ["CorrelationId", "TenantId", "InvitationId", "MemberId", "MemberEmail"],
        ["decline-invitation"] = ["CorrelationId", "TenantId", "InvitationId", "MemberEmail"],
        ["cancel-invitation"] = ["CorrelationId", "TenantId", "InvitationId", "CancelledBy"],
        ["remove-member"] = ["CorrelationId", "TenantId", "MemberId", "RemovedBy"],
        ["leave-workspace"] = ["CorrelationId", "TenantId", "MemberId"],
        ["hand-over-workspace"] = ["CorrelationId", "TenantId", "NewOwnerId", "HandedBy"],
        ["set-member-role"] = ["CorrelationId", "TenantId", "MemberId", "RoleId", "SetBy"],
        ["close-workspace"] = ["CorrelationId", "TenantId", "ClosedBy", "Reason"],
        // A person closes their own account (spec#176): routed as it is, the aggregate decides.
        ["close-account"] = ["TenantId", "Reason"],
        ["send-invitation-email"] = ["CorrelationId", "TenantId", "InvitationId"],
        // The support thread (spec#230), on the person's own stream: their words, an administrator's answer, its email; who wrote is the sender.
        ["submit-feedback"] = ["TenantId", "FeedbackId", "Message", "Page", "Context", "Trail"],
        ["submit-support-reply"] = ["TenantId", "ReplyId", "Message"],
        ["send-support-reply-email"] = ["TenantId", "ReplyId"],
        // The market's process manager's, once for each idle stretch the market told (spec#333): routed as it is, and the aggregate that
        // knows the account's people decides who is emailed.
        ["send-idle-node-email"] = ["TenantId", "Node", "Since"],
        ["draw-cash"] = ["TenantId", "Ref", "Kind", "Amount", "Currency", "At"]
    };

    public const string Source = "accounting";
    private const int MostModelKeyChars = 512;

    /// <summary>The label a key minted on the account page carries when the person gave none.</summary>
    public const string PageKeyLabel = "account page";

    public static bool Takes(string? schema) => schema is not null && Fields.ContainsKey(schema);

    private TimeSpan Within => TimeSpan.FromSeconds(Math.Max(1, settings.SettleSeconds));

    public async Task SendAsync(CloudEventRequest request)
    {
        var (schema, _) = BestEnvelopeNormalizer.ParseDataSchema(request.DataSchema?.ToString());
        if (!Takes(schema)) throw new InvalidPayloadException($"Windlet.Accounting takes no '{schema}'.");
        var data = request.Data as JsonObject ?? throw new InvalidPayloadException("The command carries no data.");
        var payload = new JsonObject();
        foreach (var field in Fields[schema!])
            if (data[field] is { } value) payload[field] = value.DeepClone();

        switch (schema!.ToLowerInvariant())
        {
            case "generate-api-key": await GenerateApiKeyAsync(request, payload); break;
            case "revoke-api-key": await RevokeApiKeyAsync(request, payload); break;
            case "approve-registration":
            case "deny-registration": await DecideAsync(request, schema, payload); break;
            case "approve-admin-registration":
            case "deny-admin-registration": await DecideAdminAsync(request, schema, payload); break;
            case "revoke-admin-key": await RevokeAdminKeyAsync(request, payload); break;
            case "forget-apikey": await ForgetApiKeyAsync(request, payload); break;
            case "set-platform-setting": await SetPlatformSettingAsync(request, payload); break;
            case "set-offers": await SetOffersAsync(request, payload); break;
            case "set-account-price": await SetAccountPriceAsync(request, payload); break;
            case "set-account-setting": await SetAccountSettingAsync(request, payload); break;
            case "set-setting": await SetSettingAsync(request, payload); break;
            case "set-model-provider-key": await SetModelProviderKeyAsync(request, payload); break;
            case "clear-model-provider-key": await ClearModelProviderKeyAsync(request, payload); break;
            case "set-billing-identity": await SetBillingIdentityAsync(request, payload); break;
            case "grant-cash": await GrantCashAsync(request, payload); break;
            case "submit-feedback": await SubmitFeedbackAsync(request, payload); break;
            case "submit-support-reply": await SubmitSupportReplyAsync(request, payload); break;
            case "refund-cash": await RefundCashAsync(request, payload); break;
            case "create-workspace":
            case "invite-member":
            case "accept-invitation":
            case "decline-invitation":
            case "cancel-invitation":
            case "remove-member":
            case "leave-workspace":
            case "hand-over-workspace":
            case "set-member-role":
            case "close-workspace": await WorkspaceCommandAsync(request, schema, payload); break;
            default: await ForwardAsync(request, schema, payload); break;
        }
    }

    /// <summary>An agent key beside those the account holds: minted here, its hash to Accounting, the key and its id in the 201 once the account holds it.</summary>
    private async Task GenerateApiKeyAsync(CloudEventRequest request, JsonObject payload)
    {
        var tenant = Text(payload, "TenantId")!;
        var (read, account) = await store.TryGetAccountAsync(tenant);
        if (!read) throw new PlatformUnavailableException("The account could not be read; try again in a moment.");
        if (account is null) throw new InvalidPayloadException("This account is not open yet: sign in on the website once, then try again.");
        if (account.ClosedAt is not null) throw new InvalidPayloadException("This account is closed, so it takes no new key.");
        if (account.HoldsMostKeys) throw new InvalidPayloadException(Account.KeysFull);

        var key = Keys.Mint();
        var hash = Keys.Sha256Hex(key);
        var label = Text(payload, "Label") ?? PageKeyLabel;
        payload["Hash"] = hash;
        payload["Label"] = label;
        await ForwardAsync(request, "generate-api-key", payload);
        // The account opens with the key once the GET reads it, and the tenants root finds it once the search does.
        AgentKey? issued = null;
        if (!await Settle.UntilAsync(async () =>
                (await store.TryGetAccountAsync(tenant)) is (true, { } a) && (issued = a.AgentKeyOf(hash)) is not null
                && (await store.TryFindTenantByApiKeyHashAsync(hash)) is (true, var found) && found == tenant, Within))
            throw new PlatformUnavailableException("The new key is not confirmed yet: read get-account in a moment, and generate it again if it does not show.");
        answers.Put(request.Id, new JsonObject
        {
            ["access_token"] = key,
            ["token_type"] = "apikey",
            ["tenant_id"] = tenant,
            ["key_id"] = issued!.Id,
            ["label"] = label,
            ["note"] = SignInGuidance.Token + SignInGuidance.KeyModel
        });
    }

    /// <summary>One of the account's keys, by its id: the edge wrote the caller's own when an agent ends itself.</summary>
    private async Task RevokeApiKeyAsync(CloudEventRequest request, JsonObject payload)
    {
        var tenant = Text(payload, "TenantId")!;
        var (read, account) = await store.TryGetAccountAsync(tenant);
        if (!read) throw new PlatformUnavailableException("The account could not be read; try again in a moment.");
        if (Text(payload, "KeyId") is not { } keyId) throw new InvalidPayloadException("KeyId must say which key to revoke: get-account's keys gives each one's id.");
        if (account?.AgentKeys.FirstOrDefault(k => k.Id == keyId) is not { } revoked)
            throw new InvalidPayloadException("KeyId names no key this account holds: it may be revoked already, and get-account's keys lists those it holds.");
        await ForwardAsync(request, "revoke-api-key", payload);
        if (!await Settle.UntilAsync(async () => (await store.TryGetAccountAsync(tenant)) is (true, var a) && a?.OpensWith(revoked.Hash) != true, Within))
            throw new PlatformUnavailableException("The revocation is not confirmed yet: read get-account in a moment.");
    }

    /// <summary>
    /// A platform setting set: the name one the catalogue holds, the value a whole number within its bounds, recorded as its
    /// digits on the platform's stream, and answered once get-platform-settings reads it.
    /// </summary>
    private async Task SetPlatformSettingAsync(CloudEventRequest request, JsonObject payload)
    {
        var definition = PlatformSettings.Find(Text(payload, "Name"))
            ?? throw new InvalidPayloadException($"Name must be a setting get-platform-settings lists: {string.Join(", ", PlatformSettings.All.Select(d => d.Name))}.");
        var (value, refusal) = definition.Canonical(payload["Value"]);
        if (refusal is not null) throw new InvalidPayloadException(refusal);
        if (definition.Name is PlatformSettings.FundingMinTopUp or PlatformSettings.FundingMaxTopUp)
        {
            var (read, set) = await store.TryGetPlatformSettingsAsync();
            if (!read) throw new PlatformUnavailableException("The platform's settings could not be read; try again in a moment.");
            var asked = long.Parse(value!);
            if (asked % PaymentCommands.MillionthsPerCent != 0)
                throw new InvalidPayloadException($"Value: a top-up's bound is a whole cent, as a top-up is: send a multiple of {PaymentCommands.MillionthsPerCent}.");
            var (least, most) = definition.Name == PlatformSettings.FundingMinTopUp
                ? (asked, PlatformSettings.Value(set, PlatformSettings.FundingMaxTopUp))
                : (PlatformSettings.Value(set, PlatformSettings.FundingMinTopUp), asked);
            if (least > most)
                throw new InvalidPayloadException($"Value: this would make the smallest top-up {least} and the largest {most}, so no top-up could open: set the other first.");
        }
        payload["CorrelationId"] = settings.PlatformTenantId;
        payload["Value"] = value;
        await ForwardAsync(request, "set-platform-setting", payload);
        if (!await Settle.UntilAsync(async () => (await store.TryGetPlatformSettingsAsync()) is (true, var all) && all.Any(s => s.Name == definition.Name && s.Value == value), Within))
            throw new PlatformUnavailableException($"The new value of {definition.Name} is not confirmed yet: read get-platform-settings in a moment, and set it again if it does not show.");
    }

    /// <summary>
    /// The menu's offers, its filters or both, each the whole list (behavioralstate/spec#257): read into the menu's own shape, checked
    /// together with what the other list holds now (<see cref="Menu.Problems"/>: an id twice or of the wrong shape, an offer with no
    /// device, a device name on two offers, a filter that accepts no offer), and recorded as the platform settings
    /// <see cref="PlatformSettings.MenuOffers"/> and <see cref="PlatformSettings.MenuFilters"/>, each its canonical JSON, on the
    /// platform's stream with the administrator its sender. Answered once get-offers reads both, naming each offer still on the menu
    /// that a filter it was in no longer accepts (<see cref="Menu.Dropped"/>), so a change of an offer's floors never quietly takes it out of a filter.
    /// </summary>
    private async Task SetOffersAsync(CloudEventRequest request, JsonObject payload)
    {
        var (read, set) = await store.TryGetPlatformSettingsAsync();
        if (!read) throw new PlatformUnavailableException("The platform's settings could not be read; try again in a moment.");
        var now = menu.SetBy(set);
        var offers = payload["Offers"] is JsonArray o ? o.OfType<JsonObject>().Select(ToOffer).ToList() : now.Offers;
        var filters = payload["Filters"] is JsonArray f ? f.OfType<JsonObject>().Select(ToFilter).ToList() : now.Filters;
        var next = new Menu { Currency = now.Currency, Sizes = now.Sizes, Offers = offers, Filters = filters };
        var problems = next.Problems();
        if (problems.Count > 0)
        {
            var fields = ProblemFields(payload, problems, offers, filters);
            throw new InvalidPayloadException($"{string.Join(" and ", fields)}: the menu would not hold: {string.Join("; ", problems)}. Read get-offers and send the lists again.",
                new { field = fields[0], fields, problems });
        }
        var values = new List<(string Name, string Value)>();
        if (payload["Offers"] is not null) values.Add((PlatformSettings.MenuOffers, Menu.Canonical(offers)));
        if (payload["Filters"] is not null) values.Add((PlatformSettings.MenuFilters, Menu.Canonical(filters)));
        foreach (var (name, value) in values)
        {
            if (value.Length > SettingValueLongest)
                throw new InvalidPayloadException($"{(name == PlatformSettings.MenuOffers ? "Offers" : "Filters")}: the list takes {value.Length} characters as the platform records it, and a setting holds at most {SettingValueLongest}. Shorten the descriptions or the device names.");
            await ForwardAsync(request, "set-platform-setting", new JsonObject { ["CorrelationId"] = settings.PlatformTenantId, ["Name"] = name, ["Value"] = value });
        }
        var dropped = Menu.Dropped(now, next);
        if (!await Settle.UntilAsync(async () => (await store.TryGetPlatformSettingsAsync()) is (true, var all) && values.All(v => all.Any(s => s.Name == v.Name && s.Value == v.Value)), Within))
            throw new PlatformUnavailableException("The new menu is not confirmed yet: read get-offers in a moment, and send it again if it does not show."
                + (dropped.Count == 0 ? "" : $" Once it shows, these are no longer in a filter they were in, which sending it again will not say: {string.Join("; ", dropped.Select(d => $"{d.Offer} from {d.Filter}"))}."));
        answers.PutPlain(request.Id, new JsonObject
        {
            ["dropped"] = new JsonArray([.. dropped.Select(d => (JsonNode)new JsonObject { ["offer"] = d.Offer, ["filter"] = d.Filter })]),
            ["note"] = dropped.Count == 0
                ? "No offer left a filter it was in."
                : $"No longer in a filter it was in: {string.Join("; ", dropped.Select(d => $"{d.Offer} from {d.Filter}"))}. An order of that filter no longer takes that offer's cards; tell the administrator, and lower the filter's floors or raise the offer's if that was not meant."
        });
    }

    /// <summary>
    /// The lists a refusal of set-offers names (its field the first of them): the one sent when only one was; with both, each list a
    /// problem is in. An offer's or a device name's problem is the offers', a filter's the filters', and an id's problem (its shape, or
    /// named twice) the list or lists that hold that id.
    /// </summary>
    private static List<string> ProblemFields(JsonObject payload, IReadOnlyList<string> problems, IReadOnlyList<Offer> offers, IReadOnlyList<Filter> filters)
    {
        if (payload["Offers"] is null) return ["Filters"];
        if (payload["Filters"] is null) return ["Offers"];
        bool inOffers = false, inFilters = false;
        foreach (var problem in problems)
        {
            if (problem.StartsWith("offer ", StringComparison.Ordinal) || problem.StartsWith("device ", StringComparison.Ordinal)) inOffers = true;
            else if (problem.StartsWith("filter ", StringComparison.Ordinal)) inFilters = true;
            else if (problem.Split('\'') is [_, var id, ..])
            {
                inOffers |= offers.Any(o => o.Id == id);
                inFilters |= filters.Any(f => f.Id == id);
            }
        }
        return inOffers && !inFilters ? ["Offers"] : inFilters && !inOffers ? ["Filters"] : ["Offers", "Filters"];
    }

    /// <summary>The most a setting's value holds: Windlet.Accounting's set-platform-setting bound.</summary>
    public const int SettingValueLongest = 65536;

    private static Offer ToOffer(JsonObject o) => new(
        Text(o, "Id")!, Text(o, "Model")!.Trim(), Text(o, "Description")?.Trim(), [.. (o["DeviceNames"] as JsonArray ?? []).Select(n => n!.GetValue<string>().Trim())],
        Long(o, "MemoryBytes")!.Value, new Compute(Text(o, "ComputeApi")!, Text(o, "ComputeVersion")), Long(o, "HostMemoryBytes"), Long(o, "DiskBytes"),
        o["PricePerSecond"]!.GetValue<double>());

    private static Filter ToFilter(JsonObject f) => new(
        Text(f, "Id")!, Text(f, "Description")?.Trim(), Long(f, "MemoryBytes")!.Value, new Compute(Text(f, "ComputeApi")!, Text(f, "ComputeVersion")),
        Long(f, "HostMemoryBytes"), Long(f, "DiskBytes"));

    private static long? Long(JsonObject o, string name) => o[name] is JsonValue v && v.TryGetValue<double>(out var n) ? (long)n : null;

    /// <summary>
    /// A global price overridden for one account (spec#201), or the override ended with Value "default". Recorded as the account's
    /// setting by a name set-setting does not take, so only an administrator sets it and the account never reads it, and answered
    /// once get-account-prices reads it. The fleet holds no account: its amounts are the platform's settings themselves.
    /// </summary>
    private Task SetAccountPriceAsync(CloudEventRequest request, JsonObject payload)
    {
        var definition = PlatformSettings.FindAccountPrice(Text(payload, "Name"))
            ?? throw new InvalidPayloadException($"Name must be an amount get-account-prices lists: {string.Join(", ", PlatformSettings.AccountPrices.Select(d => d.Name))}.");
        if (string.Equals(Text(payload, "TenantId")!.Trim(), settings.FleetTenantId.Trim(), StringComparison.OrdinalIgnoreCase))
            throw new InvalidPayloadException("TenantId: the fleet's amounts are the platform's own: change them with set-platform-setting.");
        return HoldForAccountAsync(request, payload, definition, "get-account-prices", "end the override", "The account's prices", "get-fleet lists the accounts that host a node");
    }

    /// <summary>
    /// An account's own value of a platform setting (spec#148 decision 8), or the platform's again with Value "default". Recorded as
    /// set-account-price records a price, by a name set-setting does not take, so only an administrator gives it; the account reads
    /// it where the setting applies (get-registry). Answered once get-account-settings reads it.
    /// </summary>
    private Task SetAccountSettingAsync(CloudEventRequest request, JsonObject payload)
    {
        var definition = PlatformSettings.FindAccountOwn(Text(payload, "Name"))
            ?? throw new InvalidPayloadException($"Name must be a setting get-account-settings lists: {string.Join(", ", PlatformSettings.AccountOwn.Select(d => d.Name))}.");
        if (string.Equals(Text(payload, "TenantId")!.Trim(), settings.FleetTenantId.Trim(), StringComparison.OrdinalIgnoreCase))
            throw new InvalidPayloadException("TenantId: the fleet's account rents nothing and holds the platform's values: change them with set-platform-setting.");
        return HoldForAccountAsync(request, payload, definition, "get-account-settings", "give the account the platform's value again", "The account's settings", "the admin feed's facts and get-fleet name accounts");
    }

    /// <summary>
    /// An administrator's value of a setting for one open account, or its end with Value "default", recorded on the account's own
    /// stream and answered once the read named reads it. Ending what was never set is no change, so no fact: the aggregate would
    /// record the first value of a name it does not hold.
    /// </summary>
    private async Task HoldForAccountAsync(CloudEventRequest request, JsonObject payload, PlatformSettingDefinition definition, string readBack, string ends, string what, string whereAccounts)
    {
        var tenant = Text(payload, "TenantId")!;
        var ending = Text(payload, "Value") == PlatformSettings.NoOverride;
        var (value, refusal) = ending ? (PlatformSettings.NoOverride, null) : definition.Canonical(payload["Value"]);
        if (refusal is not null) throw new InvalidPayloadException($"{refusal} Or {PlatformSettings.NoOverride}, to {ends}.");
        var (read, account) = await store.TryGetAccountAsync(tenant);
        if (!read) throw new PlatformUnavailableException("The account could not be read; try again in a moment.");
        if (account is null || account.ClosedAt is not null) throw new InvalidPayloadException($"TenantId: no open account has this id; {whereAccounts}.");
        if (ending)
        {
            var (heldRead, held) = await store.TryGetTenantSettingsAsync(tenant);
            if (!heldRead) throw new PlatformUnavailableException($"{what} could not be read; try again in a moment.");
            if (!held.Any(s => s.Name == definition.Name)) return;
        }
        payload["Value"] = value;
        await ForwardAsync(request, "set-setting", payload);
        if (!await Settle.UntilAsync(async () => (await store.TryGetTenantSettingsAsync(tenant)) is (true, var all) && all.Any(s => s.Name == definition.Name && s.Value == value), Within))
            throw new PlatformUnavailableException($"The new value of {definition.Name} is not confirmed yet: read {readBack} in a moment, and set it again if it does not show.");
    }

    /// <summary>
    /// A person's own model key: refused in words here, encrypted by Windlet.Accounting, and answered once get-model-keys shows it. Nothing
    /// on this path says the key back, in a refusal or a log.
    /// </summary>
    private async Task SetModelProviderKeyAsync(CloudEventRequest request, JsonObject payload)
    {
        if (string.IsNullOrWhiteSpace(settings.Console.EncryptionKey))
            throw new PlatformUnavailableException("This platform holds no encryption key yet, so it cannot keep a key of yours.");
        var key = Text(payload, "ProviderKey")?.Trim();
        if (key is not { Length: > 0 and <= MostModelKeyChars } || InputText.Sanitise(key, MostModelKeyChars) != key || key.Any(char.IsWhiteSpace))
            throw new InvalidPayloadException($"ProviderKey must be one line with no spaces, of at most {MostModelKeyChars} characters: the key as the provider gave it.");
        payload["ProviderKey"] = key;
        var (tenant, provider) = (Text(payload, "TenantId")!, Text(payload, "Provider")!);
        var (_, before) = await store.TryGetModelProviderKeysAsync(tenant);
        var was = before.FirstOrDefault(k => k.Provider == provider)?.SetAt;
        await ForwardAsync(request, "set-model-provider-key", payload);
        var hint = key[^Math.Min(4, key.Length)..];
        if (!await Settle.UntilAsync(async () => (await store.TryGetModelProviderKeysAsync(tenant)) is (true, var keys) && keys.Any(k => k.Provider == provider && k.Hint == hint && k.SetAt != was), Within))
            throw new PlatformUnavailableException("The key is not confirmed yet: read get-model-keys in a moment, and set it again if it does not show.");
    }

    private async Task ClearModelProviderKeyAsync(CloudEventRequest request, JsonObject payload)
    {
        var (tenant, provider) = (Text(payload, "TenantId")!, Text(payload, "Provider")!);
        await ForwardAsync(request, "clear-model-provider-key", payload);
        if (!await Settle.UntilAsync(async () => (await store.TryGetModelProviderKeysAsync(tenant)) is (true, var keys) && keys.All(k => k.Provider != provider), Within))
            throw new PlatformUnavailableException("The key is not confirmed gone yet: read get-model-keys in a moment, and clear it again if it still shows.");
    }

    /// <summary>
    /// One of the account's own settings set: the name one the catalogue holds, the value one it takes, recorded on the account's
    /// stream, and answered once get-settings reads it.
    /// </summary>
    private async Task SetSettingAsync(CloudEventRequest request, JsonObject payload)
    {
        var definition = TenantSettings.Find(Text(payload, "Name"))
            ?? throw new InvalidPayloadException($"Name must be a setting get-settings lists: {string.Join(", ", TenantSettings.All.Select(d => d.Name))}.");
        var (value, refusal) = definition.Canonical(payload["Value"]);
        if (refusal is not null) throw new InvalidPayloadException(refusal);
        var tenant = Text(payload, "TenantId")!;
        payload["Value"] = value;
        await ForwardAsync(request, "set-setting", payload);
        if (!await Settle.UntilAsync(async () => (await store.TryGetTenantSettingsAsync(tenant)) is (true, var all) && all.Any(s => s.Name == definition.Name && s.Value == value), Within))
            throw new PlatformUnavailableException($"The new value of {definition.Name} is not confirmed yet: read get-settings in a moment, and set it again if it does not show.");
        upgrades.Forget(tenant);
    }

    /// <summary>
    /// The legal entity the account is invoiced as, whole: read as the component normalises it, so what it would drop silently is
    /// refused here naming the field, the same identity again sends nothing, and a new one is answered once get-account reads it.
    /// </summary>
    private async Task SetBillingIdentityAsync(CloudEventRequest request, JsonObject payload)
    {
        var tenant = Text(payload, "TenantId")!;
        var identity = BillingOf(payload);
        var (read, account) = await store.TryGetAccountAsync(tenant);
        if (!read) throw new PlatformUnavailableException("The account could not be read; try again in a moment.");
        if (account is null) throw new InvalidPayloadException("This account is not open yet: sign in on the website once, then try again.");
        if (account.ClosedAt is not null) throw new InvalidPayloadException("This account is closed, so it takes no billing identity.");
        if (identity.Same(account.Billing)) return;
        await ForwardAsync(request, "set-billing-identity", payload);
        if (!await Settle.UntilAsync(async () => (await store.TryGetAccountAsync(tenant)) is (true, { } a) && identity.Same(a.Billing), Within))
            throw new PlatformUnavailableException("The billing identity is not confirmed yet: read billing_identity on get-account in a moment, and set it again if it does not show.");
    }

    private static Contracts.Model.Platform.BillingIdentity BillingOf(JsonObject payload)
    {
        const string written = "must hold readable text within its length";
        var legalName = InputText.Sanitise(Text(payload, "LegalName"), 200) ?? throw new InvalidPayloadException($"LegalName {written}.");
        string? Optional(string field, int maxLength) => Text(payload, field) is { } given && !string.IsNullOrWhiteSpace(given)
            ? InputText.Sanitise(given, maxLength) ?? throw new InvalidPayloadException($"{field} {written}, or be left out.")
            : null;
        var number = Optional("RegistrationNumber", 64);
        var postalCode = Optional("PostalCode", 16);
        var state = Optional("State", 64);
        var lines = (payload["AddressLines"] as JsonArray ?? []).Select(l => InputText.Sanitise(l?.GetValue<string>(), 120) ?? throw new InvalidPayloadException($"AddressLines: each line {written}.")).ToList();
        var email = Emails.Normalise(InputText.Sanitise(Text(payload, "BillingEmail"), 256)) ?? throw new InvalidPayloadException("BillingEmail must be an email address.");
        return new(legalName, number, lines, Text(payload, "Country")!.ToUpperInvariant(), email, null, postalCode, state);
    }

    /// <summary>
    /// An administrator gives an account cash (spec#203). The fact is taken once by its id, whatever the amount the second says, so
    /// the same id for another amount is refused naming it, never answered as if it counted; the same id and amount again sends
    /// nothing. Answered once get-cash and get-cash-history read it.
    /// </summary>
    private async Task GrantCashAsync(CloudEventRequest request, JsonObject payload)
    {
        var tenant = Text(payload, "TenantId")!;
        if (string.Equals(tenant.Trim(), settings.FleetTenantId.Trim(), StringComparison.OrdinalIgnoreCase))
            throw new InvalidPayloadException("TenantId: the fleet's account takes no cash: it orders nothing.");
        if (payload["Amount"] is not JsonValue given || !given.TryGetValue<long>(out var amount))
            throw new InvalidPayloadException("Amount must be a whole number of millionths of the menu's currency, written without a fraction or an exponent.");
        if (InputText.Sanitise(Text(payload, "Reason"), 256) is null) throw new InvalidPayloadException("Reason must hold readable text within its length.");
        var (read, account) = await store.TryGetAccountAsync(tenant);
        if (!read) throw new PlatformUnavailableException("The account could not be read; try again in a moment.");
        if (account is null || account.ClosedAt is not null) throw new InvalidPayloadException("TenantId: no open account has this id.");

        var grant = Text(payload, "GrantId")!;
        async Task<Contracts.Model.Platform.CashFact?> Held()
        {
            var (factRead, fact) = await store.TryGetCashFactAsync(tenant, Contracts.Model.Platform.CashFactTypes.Granted, grant);
            if (!factRead) throw new PlatformUnavailableException("The account's cash could not be read; try again in a moment.");
            if (fact is not null && fact.Amount != amount)
                throw new InvalidPayloadException($"GrantId: {grant} already gave this account {fact.Amount}, not {amount}: a grant counts once, so use a new GrantId for another.");
            return fact;
        }
        if (await Held() is not null) return;
        await ForwardAsync(request, "grant-cash", payload);
        if (!await Settle.UntilAsync(async () =>
                await Held() is { } fact
                && (await store.TryGetCashAsync(tenant)) is (true, { ChangedAt: { } changed }) && changed >= fact.At
                && (await store.TryGetCashHistoryAsync(tenant, fact.At, fact.At, null, 1000)) is (true, var told) && told.Any(f => f.Ref == grant), Within))
            throw new PlatformUnavailableException($"The grant {grant} is not confirmed yet: send it again with the same GrantId in a moment, which counts it once.");
    }

    /// <summary>A person writes to the people who run Windlet: refused in words where Windlet.Accounting would record nothing in silence.</summary>
    private async Task SubmitFeedbackAsync(CloudEventRequest request, JsonObject payload)
    {
        var tenant = Text(payload, "TenantId")!;
        var (read, account) = await store.TryGetAccountAsync(tenant);
        if (!read) throw new PlatformUnavailableException("The account could not be read; try again in a moment.");
        if (account is null) throw new InvalidPayloadException("This account is not open yet: sign in on the website once, then try again.");
        if (account.ClosedAt is not null) throw new InvalidPayloadException("This account is closed, so it takes no more messages.");
        if (account.IsWorkspace) throw new InvalidPayloadException("TenantId: a workspace has no support thread: write from your own account's route.");
        await PutSupportMessageAsync(request, "submit-feedback", "FeedbackId", SupportAuthors.User, payload, tenant, async () =>
        {
            var (threadRead, thread) = await store.TryGetSupportThreadAsync(tenant);
            if (!threadRead) throw new PlatformUnavailableException("The conversation could not be read; try again in a moment.");
            if (thread?.Unanswered >= SupportThread.MaxUnanswered)
                throw new InvalidPayloadException($"This account has {SupportThread.MaxUnanswered} messages unanswered, so it takes no more until an answer comes: get-support-thread shows them.");
        });
    }

    /// <summary>An administrator answers a person: on an open person's account only, since a thread is a person's, with an address to answer to.</summary>
    private async Task SubmitSupportReplyAsync(CloudEventRequest request, JsonObject payload)
    {
        var tenant = Text(payload, "TenantId")!;
        var (read, account) = await store.TryGetAccountAsync(tenant);
        if (!read) throw new PlatformUnavailableException("The account could not be read; try again in a moment.");
        if (account is null || account.ClosedAt is not null) throw new InvalidPayloadException("TenantId: no open account has this id.");
        if (account.IsWorkspace) throw new InvalidPayloadException("TenantId: a workspace has no support thread: its people write from their own accounts.");
        await PutSupportMessageAsync(request, "submit-support-reply", "ReplyId", SupportAuthors.Support, payload, tenant, () => Task.CompletedTask);
    }

    /// <summary>
    /// One message on the thread, once by its id: the same id and words again answers as the first did, the same id with other words is refused naming it.
    /// Answered once the thread's own read, a search, shows it.
    /// </summary>
    private async Task PutSupportMessageAsync(CloudEventRequest request, string schema, string idField, string author, JsonObject payload, string tenant, Func<Task> mayWrite)
    {
        var id = Text(payload, idField)!.ToLowerInvariant();
        payload[idField] = id;
        if (InputText.Sanitise(Text(payload, "Message"), SupportThread.MaxWords, multiline: true) is not { } words)
            throw new InvalidPayloadException("Message must hold readable text within its length.");

        async Task<SupportMessage?> Held()
        {
            var (read, message) = await store.TryGetSupportMessageAsync(tenant, id);
            if (!read) throw new PlatformUnavailableException("The conversation could not be read; try again in a moment.");
            if (message is not null && (message.Author != author || message.Message != words))
                throw new InvalidPayloadException($"{idField}: {id} is already a message with other words on this thread: a message counts once, so use a new {idField} for another.");
            return message;
        }
        if (await Held() is not null) return;
        await mayWrite();
        await ForwardAsync(request, schema, payload);
        if (!await Settle.UntilAsync(async () =>
                await Held() is not null
                && (await store.TryGetSupportMessagesAsync(tenant, 50)) is (true, var newest) && newest.Any(m => m.Id == id), Within))
            throw new PlatformUnavailableException($"The message {id} is not confirmed yet: send it again with the same {idField} in a moment, which counts it once.");
    }

    /// <summary>
    /// An administrator asks the provider to give back what a payment bought, on an account open or closed: refused in words when the account did not buy it or
    /// less is left of it. Answered as sent: the provider may still say no, and its webhook alone brings the fact.
    /// </summary>
    private async Task RefundCashAsync(CloudEventRequest request, JsonObject payload)
    {
        var tenant = Text(payload, "TenantId")!;
        var paymentRef = Text(payload, "PaymentRef")!;
        if (InputText.Sanitise(Text(payload, "Reason"), 256) is null) throw new InvalidPayloadException("Reason must hold readable text within its length.");
        long? amount = null;
        if (payload["Amount"] is { } given)
        {
            if (given is not JsonValue number || !number.TryGetValue<long>(out var asked))
                throw new InvalidPayloadException("Amount must be a whole number of millionths of the menu's currency, written without a fraction or an exponent, or left out for all that is left.");
            if (asked % PaymentCommands.MillionthsPerCent != 0)
                throw new InvalidPayloadException($"Amount: {asked} is not a whole cent: send a multiple of {PaymentCommands.MillionthsPerCent} (50000000 is 50.00).");
            amount = asked;
        }
        var (read, bought) = await store.TryGetCashFactAsync(tenant, Contracts.Model.Platform.CashFactTypes.Bought, paymentRef);
        var (takenRead, taken) = await store.TryGetCashTakenBackAsync(tenant, paymentRef);
        if (!read || !takenRead) throw new PlatformUnavailableException("The account's cash could not be read; try again in a moment.");
        if (bought is null) throw new InvalidPayloadException("PaymentRef: this account bought nothing with this reference. CashBought on the admin feed names each payment_ref, with its account.");
        var left = bought.Amount;
        foreach (var fact in taken)
        {
            var (restoredRead, restored) = await store.TryGetCashFactAsync(tenant, Contracts.Model.Platform.CashFactTypes.Restored, fact.Ref);
            if (!restoredRead) throw new PlatformUnavailableException("The account's cash could not be read; try again in a moment.");
            left -= Math.Abs(fact.Amount) - (restored is null ? 0 : Math.Abs(restored.Amount));
        }
        if (left <= 0) throw new InvalidPayloadException($"PaymentRef: nothing is left of this payment to refund: all {bought.Amount} of it has been taken back.");
        if (amount > left) throw new InvalidPayloadException($"Amount: only {left} of this payment is left to refund, of the {bought.Amount} it bought.");
        await ForwardAsync(request, "refund-cash", payload);
    }

    /// <summary>
    /// A workspace's people changed: answered once what the command changed reads so, so the caller's next read and the next call of
    /// whoever came or went already tell it. An aggregate that dropped it silently is the edge's bug: this says not confirmed.
    /// </summary>
    private async Task WorkspaceCommandAsync(CloudEventRequest request, string schema, JsonObject payload)
    {
        await ForwardAsync(request, schema, payload);
        var workspace = Text(payload, "CorrelationId");
        var person = Text(payload, "TenantId");
        var invitation = Text(payload, "InvitationId");
        var member = Text(payload, "MemberId");
        if (workspace is null) return;

        async Task<bool> Answered() => (await store.TryGetInvitationAsync(invitation!)) is (true, { } i) && i.Status != Contracts.Model.Platform.Invitation.Pending;
        async Task<bool> Gone(string who) => (await store.TryGetMemberAsync(workspace, who)) is (true, null);
        Func<Task<bool>>? settled = schema.ToLowerInvariant() switch
        {
            "create-workspace" => async () => (await store.TryGetAccountAsync(workspace)) is (true, { IsWorkspace: true })
                                              && (await store.TryGetMembershipsAsync(person!)) is (true, var mine) && mine.Any(m => m.WorkspaceId == workspace)
                                              && (await store.TryGetMemberAsync(workspace, person!)) is (true, not null),
            "invite-member" => async () => (await store.TryGetPendingInvitationsOfWorkspaceAsync(workspace)) is (true, var waiting) && waiting.Any(i => i.Id == invitation),
            "accept-invitation" => async () => (await store.TryGetMemberAsync(workspace, member!)) is (true, not null)
                                               && (await store.TryGetMembershipsAsync(member!)) is (true, var theirs) && theirs.Any(m => m.WorkspaceId == workspace),
            "decline-invitation" or "cancel-invitation" => Answered,
            "remove-member" or "leave-workspace" => () => Gone(member!),
            "hand-over-workspace" => async () => (await store.TryGetMemberAsync(workspace, Text(payload, "NewOwnerId")!)) is (true, { Role: Contracts.Model.Platform.WorkspaceRoles.Owner }),
            "set-member-role" => async () => (await store.TryGetMemberAsync(workspace, Text(payload, "MemberId")!)) is (true, { } set) && set.Role == Text(payload, "RoleId"),
            "close-workspace" => async () => (await store.TryGetAccountAsync(workspace)) is (true, { ClosedAt: not null }),
            _ => null
        };
        if (settled is not null && !await Settle.UntilAsync(settled, Within))
            throw new PlatformUnavailableException($"{schema} is not confirmed yet and may still land: read list-workspaces on your own account's route in a moment (list-invitations there for an invitation you answered, list-workspace-members while the workspace opens to you), and send it again only if what it asked for still does not show.");
    }

    /// <summary>A person's decision on a registration: answered once the registration has left pending, so the agent's next poll reads it.</summary>
    private async Task DecideAsync(CloudEventRequest request, string schema, JsonObject payload)
    {
        // Approving asks for a key: said to the person here, before the agent waits on one it could not collect.
        if (schema == "approve-registration")
        {
            var (read, account) = await store.TryGetAccountAsync(Text(payload, "TenantId")!);
            if (!read) throw new PlatformUnavailableException("The account could not be read; try again in a moment.");
            if (account?.HoldsMostKeys == true) throw new InvalidPayloadException(Account.KeysFull);
        }
        await ForwardAsync(request, schema, payload);
        var id = Text(payload, "CorrelationId")!;
        if (!await Settle.UntilAsync(async () => (await store.TryGetRegistrationAsync(id)) is (true, { } r) && r.Status != Contracts.Model.Platform.RegistrationStatus.Pending, Within))
            throw new PlatformUnavailableException("The decision is not confirmed yet: the agent's next poll will read it once it is.");
    }

    /// <summary>An administrator's decision on their agent: answered once the request has left pending, so the agent's next poll reads it.</summary>
    private async Task DecideAdminAsync(CloudEventRequest request, string schema, JsonObject payload)
    {
        await ForwardAsync(request, schema, payload);
        var id = Text(payload, "CorrelationId")!;
        if (!await Settle.UntilAsync(async () => (await store.TryGetAdminRegistrationAsync(id)) is (true, { } r) && r.Status != Contracts.Model.Platform.RegistrationStatus.Pending, Within))
            throw new PlatformUnavailableException("The decision is not confirmed yet: the agent's next poll will read it once it is.");
    }

    /// <summary>An administrator's agent key ended: answered once the administrator no longer holds it, so the key's next call is refused.</summary>
    private async Task RevokeAdminKeyAsync(CloudEventRequest request, JsonObject payload)
    {
        var admin = Text(payload, "CorrelationId")!;
        var (read, before) = await store.TryGetAdministratorsAsync();
        if (!read) throw new PlatformUnavailableException("The administrators could not be read; try again in a moment.");
        await ForwardAsync(request, "revoke-admin-key", payload);
        if (before.FirstOrDefault(a => a.Id == admin)?.KeyHash is not { } revoked) return;
        if (!await Settle.UntilAsync(async () => (await store.TryGetAdministratorsAsync()) is (true, var all) && all.FirstOrDefault(a => a.Id == admin)?.KeyHash != revoked, Within))
            throw new PlatformUnavailableException("The revocation is not confirmed yet: the key stops working within moments.");
    }

    /// <summary>
    /// Any administrator's agent key ended, named by their user id or the email they approved it with: resolved among the
    /// administrators holding a key, then revoked as revoke-admin-key revokes it. For someone taken out of the administrators' project.
    /// </summary>
    private async Task ForgetApiKeyAsync(CloudEventRequest request, JsonObject payload)
    {
        var user = Text(payload, "User")!.Trim();
        var (read, administrators) = await store.TryGetAdministratorsAsync();
        if (!read) throw new PlatformUnavailableException("The administrators could not be read; try again in a moment.");
        var holders = administrators.Where(a => a.KeyHash is { Length: > 0 }).ToList();
        var byEmail = holders.Where(a => string.Equals(a.Email, user, StringComparison.OrdinalIgnoreCase)).ToList();
        var holder = holders.FirstOrDefault(a => string.Equals(a.Id, user, StringComparison.Ordinal))
            ?? (byEmail.Count > 1
                ? throw new InvalidPayloadException("User is the email of more than one administrator holding an admin key: name the one whose key ends by their Hanko user id, as get-administrators lists it.")
                : byEmail.SingleOrDefault())
            ?? throw new InvalidPayloadException("User holds no admin key: name the administrator by their Hanko user id or the email they approved their agent with, as get-administrators lists them.");
        await RevokeAdminKeyAsync(new CloudEventRequest { Id = request.Id, Type = "RevokeAdminKey", Data = request.Data }, new JsonObject { ["CorrelationId"] = holder.Id, ["AdminId"] = holder.Id });
    }

    private async Task ForwardAsync(CloudEventRequest request, string schema, JsonObject payload)
    {
        var command = new CloudEventRequest
        {
            Id = request.Id,
            Time = DateTime.UtcNow,
            Type = request.Type,
            Source = new Uri(Source, UriKind.Relative),
            DataContentType = "application/json",
            DataSchema = new Uri($"{schema}/1.0", UriKind.Relative),
            Data = payload
        };
        CommandSender.Carry(request.Data, payload);
        try
        {
            await bus.SendAsync(command, settings.AccountingQueue);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "{Schema} could not be sent to Windlet.Accounting", schema);
            throw new PlatformUnavailableException("The platform could not take the command; try again in a moment.");
        }
    }

    private static string? Text(JsonObject o, string name) => o[name] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;
}

/// <summary>
/// Sends each command to the component that takes it: the account's to Windlet.Accounting, the market's (orders, nodes) to
/// Windlet.Market, and those only for an account Accounting holds open; the market's process manager's decisions whatever the
/// account's state, so an order of an account closed since still ends.
/// </summary>
public sealed class PlatformRouter(AccountingCommands accounting, MarketCommands market, Windlet.Services.Storage.StorageCommands storage, PaymentCommands payments, OrderTokenCommands orderTokens, IAccountStore store) : IMessageSenderFactory
{
    public IMessageSender Build(CloudEventRequest request)
    {
        var schema = BestEnvelopeNormalizer.ParseDataSchema(request.DataSchema?.ToString()).Item1;
        if (Windlet.Services.Storage.StorageCommands.Takes(schema)) return storage;
        if (PaymentCommands.Takes(schema)) return payments;
        if (OrderTokenCommands.Takes(schema)) return orderTokens;
        if (AccountingCommands.Takes(schema)) return accounting;
        // The market's process manager's decisions and the administrator's on a node go whatever the node's account's state.
        return schema is not null && (MarketCommands.PlatformDecisions.Contains(schema) || MarketCommands.AdminNodeCommands.Contains(schema) || schema == "claim-onboarding")
            ? market
            : new OpenAccountsOnly(market, store);
    }

    private sealed class OpenAccountsOnly(MarketCommands market, IAccountStore store) : IMessageSender
    {
        public async Task SendAsync(CloudEventRequest request)
        {
            if (request.Data is JsonObject data && data["TenantId"] is JsonValue v && v.TryGetValue<string>(out var tenant) && tenant.Length > 0)
            {
                var (read, account) = await store.TryGetAccountAsync(tenant);
                if (!read) throw new PlatformUnavailableException("The account could not be read; try again in a moment.");
                if (account?.ClosedAt is not null) throw new InvalidPayloadException("This account is closed: it takes no order and registers no node.");
            }
            await market.SendAsync(request);
        }
    }
}
