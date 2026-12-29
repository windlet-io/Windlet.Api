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
/// lifts into its events' metadata before its schema reads the rest (Windlet.Ui#48).
/// Accounting answers nothing and refuses silently (a malformed message it dead-letters), so the edge has refused in words already; a key is minted here and only
/// its hash leaves. A command a person waits on (a key, a decision) answers once its effect shows in the store.
/// </summary>
public sealed class AccountingCommands(ICommandBus bus, IAccountStore store, NodeUpgradeModes upgrades, CommandAnswers answers, AppSettings settings, StackCatalogue stacks, ILogger<AccountingCommands> logger) : IMessageSender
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
        // The admin lane (Windlet.Ui#29): an administrator's agent, its key on the administrator's own stream.
        ["request-admin-registration"] = ["CorrelationId", "AgentLabel"],
        ["approve-admin-registration"] = ["CorrelationId", "AdminId", "AdminEmail", "UserCode"],
        ["deny-admin-registration"] = ["CorrelationId", "AdminId", "UserCode", "Reason"],
        ["claim-admin-registration"] = ["CorrelationId", "AdminId", "AdminEmail", "KeyHash", "KeyLabel"],
        ["revoke-admin-key"] = ["CorrelationId", "AdminId"],
        ["forget-apikey"] = ["User"],
        // The platform's settings (Windlet.Ui#47): on the platform's own stream, the administrator who set one its sender (Windlet.Ui#48).
        ["set-platform-setting"] = ["CorrelationId", "Name", "Value"],
        // An account's own value of a platform setting an administrator gave it (Windlet.Ui#47 decision 8): on the account's stream, the administrator its sender.
        ["set-account-setting"] = ["TenantId", "Name", "Value"],
        // The account's own settings (Windlet.Ui#47 decision 9): on its own stream, its person or agent the sender.
        ["set-setting"] = ["TenantId", "Name", "Value"],
        ["set-model-provider-key"] = ["TenantId", "Provider", "ProviderKey"],
        ["clear-model-provider-key"] = ["TenantId", "Provider"],
        // An account's own training templates (windlet-io/Windlet.Ui#24): Template is the edge's, the template it checked written as one JSON object.
        ["save-template"] = ["TenantId", "Name", "Template"],
        ["remove-template"] = ["TenantId", "Name"],
        // What an account is invoiced as (Windlet.Ui#96), on its own stream: its owner or their agent.
        ["set-billing-identity"] = ["TenantId", "LegalName", "RegistrationNumber", "AddressLines", "Country", "PostalCode", "State", "BillingEmail"],
        // An administrator gives an account cash (Windlet.Ui#96): on its Funding stream, the administrator its sender.
        ["grant-cash"] = ["TenantId", "GrantId", "Amount", "Reason"],
        // What the payment provider confirms, relayed from its verified webhook, on the same stream; and an administrator's refund, which the provider's webhook then records.
        ["record-cash-bought"] = ["TenantId", "PaymentRef", "Amount", "Currency", "Kind", "CustomerRef", "InvoiceRef", "BoughtBy", "At"],
        ["record-cash-taken-back"] = ["TenantId", "Ref", "PaymentRef", "Amount", "Reason", "At"],
        ["record-cash-restored"] = ["TenantId", "Ref", "Amount", "Reason", "At"],
        ["refund-cash"] = ["TenantId", "RefundId", "PaymentRef", "Amount", "Reason"],
        ["record-object-stored"] = ["TenantId", "Key", "Bytes", "Upload", "KeepDays"],
        ["set-object-keep"] = ["TenantId", "Key", "Upload", "Days", "Until"],
        ["add-model-tag"] = ["TenantId", "Model", "Anchor", "AnchorKey", "Tag"],
        ["remove-model-tag"] = ["TenantId", "Model", "Anchor", "AnchorKey", "Tag"],
        ["set-model-name"] = ["TenantId", "Model", "Anchor", "AnchorKey", "Name"],
        ["record-object-deleted"] = ["TenantId", "Key", "Upload"],
        ["record-output-failure"] = ["TenantId", "Order", "Reason"],
        // A workspace's people (Windlet.Ui#93): on its own Collaborating stream, the people's ids written by the edge from the credential.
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
        // Sent by the directory sign-in alone (Windlet.Ui#41), with what the provider's token says: no schema of the surface names them.
        ["connect-directory"] = ["CorrelationId", "TenantId", "Provider", "Directory", "Subject", "ConnectedBy"],
        ["admit-member"] = ["CorrelationId", "TenantId", "Provider", "Directory", "Subject", "MemberId", "MemberEmail", "InvitedOnly"],
        ["disconnect-directory"] = ["CorrelationId", "TenantId", "DisconnectedBy"],
        ["disconnect-workspace-directory"] = ["WorkspaceId"],
        // A person closes their own account (Windlet.Ui#72): routed as it is, the aggregate decides.
        ["close-account"] = ["TenantId", "Reason"],
        ["send-invitation-email"] = ["CorrelationId", "TenantId", "InvitationId"],
        // The support thread (Windlet.Ui#120), on the person's own stream: their words, an administrator's answer, its email; who wrote is the sender.
        ["submit-feedback"] = ["TenantId", "FeedbackId", "Message", "Page", "Context", "Trail"],
        ["submit-support-reply"] = ["TenantId", "ReplyId", "Message"],
        ["send-support-reply-email"] = ["TenantId", "ReplyId"],
        // The market's process manager's, once for each idle stretch the market told (Windlet.Ui#204): routed as it is, and the aggregate that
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
            case "set-account-setting": await SetAccountSettingAsync(request, payload); break;
            case "set-setting": await SetSettingAsync(request, payload); break;
            case "set-model-provider-key": await SetModelProviderKeyAsync(request, payload); break;
            case "clear-model-provider-key": await ClearModelProviderKeyAsync(request, payload); break;
            case "save-template": await SaveTemplateAsync(request, data, payload); break;
            case "remove-template": await RemoveTemplateAsync(request, payload); break;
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
            case "disconnect-directory":
            case "close-workspace": await WorkspaceCommandAsync(request, schema, payload); break;
            case "disconnect-workspace-directory": await DisconnectForOwnerAsync(request, payload); break;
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
    /// An account's own value of a platform setting (Windlet.Ui#47 decision 8), or the platform's again with Value "default". Recorded as
    /// the account's setting by a name set-setting does not take, so only an administrator gives it; the account reads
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
    /// One of the account's own training templates saved (windlet-io/Windlet.Ui#24): held to the rules a catalogue template is held to,
    /// its image one run-job would take from this account, its name none the catalogue holds and the account within what it keeps;
    /// written as one JSON object, recorded on the account's stream, and answered once get-templates reads it.
    /// </summary>
    private async Task SaveTemplateAsync(CloudEventRequest request, JsonObject data, JsonObject payload)
    {
        var tenant = Text(payload, "TenantId")!;
        var template = SavedTemplates.Read(data);
        if (SavedTemplates.Refusal(template, tenant, stacks, settings) is { } refusal) throw new InvalidPayloadException(refusal);
        var (accountRead, account) = await store.TryGetAccountAsync(tenant);
        var (read, held) = await store.TryGetTemplatesAsync(tenant);
        var (settingsRead, set) = await store.TryGetPlatformSettingsAsync();
        if (!accountRead || !read || !settingsRead) throw new PlatformUnavailableException("The account's templates could not be read; try again in a moment.");
        if (account is null) throw new InvalidPayloadException("This account is not open yet: sign in on the website once, then try again.");
        if (account.ClosedAt is not null) throw new InvalidPayloadException("This account is closed, so it saves no template.");
        // A run is matched to its template by its image, so no two of the account's templates could be taken for one another.
        if (SavedTemplates.Of(held, stacks).FirstOrDefault(h => h.Name != template.Name && SavedTemplates.Clash(h, template, tenant, settings)) is { } other)
            throw new InvalidPayloadException($"Image: the account's template {other.Name} runs this image already, or another build of it in the account's own repository, and a run is matched to its template by its image. Give {other.Name} an argument for what differs and save over it, take it off with remove-template, or push this trainer under a repository of its own.", new { field = "Image" });
        var most = PlatformSettings.Value(set, PlatformSettings.JobsMaxTemplates);
        if (held.Count >= most && held.All(h => h.Name != template.Name))
            throw new InvalidPayloadException($"Name: the account holds {held.Count} templates of its own, the most it keeps (the platform's {PlatformSettings.JobsMaxTemplates}, {most}). Take one off with remove-template, or save over one by its name; get-templates lists them with own true.", new { field = "Name" });
        var json = SavedTemplates.Write(template);
        payload["Template"] = json;
        await ForwardAsync(request, "save-template", payload);
        if (!await Settle.UntilAsync(async () => (await store.TryGetTemplatesAsync(tenant)) is (true, var now) && now.Any(h => h.Name == template.Name && h.Json == json), Within))
            throw new PlatformUnavailableException("The template is not confirmed yet: read get-templates in a moment, and save it again if it does not show.");
    }

    private async Task RemoveTemplateAsync(CloudEventRequest request, JsonObject payload)
    {
        var (tenant, name) = (Text(payload, "TenantId")!, Text(payload, "Name")!);
        await ForwardAsync(request, "remove-template", payload);
        if (!await Settle.UntilAsync(async () => (await store.TryGetTemplatesAsync(tenant)) is (true, var now) && now.All(h => h.Name != name), Within))
            throw new PlatformUnavailableException("The template is not confirmed gone yet: read get-templates in a moment, and remove it again if it still shows.");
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
        if (definition.WorkspaceOnly)
        {
            var (read, account) = await store.TryGetAccountAsync(tenant);
            if (!read) throw new PlatformUnavailableException("The account could not be read; try again in a moment.");
            if (account?.IsWorkspace != true) throw new InvalidPayloadException($"Name: {definition.Name} is a workspace's setting, and this is a person's own account.");
        }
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
    /// An administrator gives an account cash (Windlet.Ui#96). The fact is taken once by its id, whatever the amount the second says, so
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
        // Who is in it as it closes, read before it does: each of them must read out of it once it has answered (Windlet.Ui#243).
        List<string> closing = [];
        if (schema.Equals("close-workspace", StringComparison.OrdinalIgnoreCase) && Text(payload, "CorrelationId") is { } shut)
        {
            var (read, people) = await store.TryGetMembersAsync(shut);
            if (!read) throw new PlatformUnavailableException("The workspace's people could not be read, so nothing was closed; try again in a moment.");
            closing = people.Select(p => p.MemberId).ToList();
        }
        await ForwardAsync(request, schema, payload);
        var workspace = Text(payload, "CorrelationId");
        var person = Text(payload, "TenantId");
        var invitation = Text(payload, "InvitationId");
        var member = Text(payload, "MemberId");
        if (workspace is null) return;

        async Task<bool> Answered() => (await store.TryGetInvitationAsync(invitation!)) is (true, { } i) && i.Status != Contracts.Model.Platform.Invitation.Pending;
        // Out of the workspace's people and out of the person's own workspaces, which list-workspaces reads: two documents, the second by a search.
        async Task<bool> Out(string who) => (await store.TryGetMembershipsAsync(who)) is (true, var theirs) && theirs.All(m => m.WorkspaceId != workspace);
        async Task<bool> Gone(string who) => (await store.TryGetMemberAsync(workspace, who)) is (true, null) && await Out(who);
        // Each is asked until it reads out, then no more: a poll costs a search for those still in.
        async Task<bool> AllOut()
        {
            while (closing.Count > 0 && await Out(closing[^1])) closing.RemoveAt(closing.Count - 1);
            return closing.Count == 0;
        }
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
            "disconnect-directory" => async () => (await store.TryGetAccountAsync(workspace)) is (true, { Directory: null }),
            "close-workspace" => async () => (await store.TryGetAccountAsync(workspace)) is (true, { ClosedAt: not null }) && await AllOut(),
            _ => null
        };
        if (settled is not null && !await Settle.UntilAsync(settled, Within))
            throw new PlatformUnavailableException($"{schema} is not confirmed yet and may still land: read list-workspaces on your own account's route in a moment (list-invitations there for an invitation you answered, list-workspace-members while the workspace opens to you), and send it again only if what it asked for still does not show.");
    }

    /// <summary>An administrator's disconnect-workspace-directory: the way back in for a workspace whose directory no longer works (Windlet.Ui#41).</summary>
    private async Task DisconnectForOwnerAsync(CloudEventRequest request, JsonObject payload)
    {
        var workspace = Text(payload, "WorkspaceId")!.Trim().ToLowerInvariant();
        var (read, account) = await store.TryGetAccountAsync(workspace);
        if (!read) throw new PlatformUnavailableException("The workspace could not be read; try again in a moment.");
        if (account is not { IsWorkspace: true, ClosedAt: null }) throw new InvalidPayloadException("WorkspaceId: no open workspace has this id.");
        if (account.Directory is null) throw new InvalidPayloadException("WorkspaceId: this workspace is connected to no directory.");
        await WorkspaceCommandAsync(request, "disconnect-directory", new JsonObject
        {
            ["CorrelationId"] = workspace,
            ["TenantId"] = workspace,
            ["DisconnectedBy"] = (request.Data as JsonObject)?[CommandSender.IdField]?.DeepClone()
        });
    }

    /// <summary>
    /// The workspace's owner connected their company's directory (Windlet.Ui#41), answered once the workspace reads so. Sent only by the sign-in's
    /// own endpoint with what the provider's token says: no schema of the surface names it, so nobody sends it with a directory of their choosing.
    /// </summary>
    public Task ConnectDirectoryAsync(string workspace, string owner, string provider, string directory, string subject) =>
        OfDirectoryAsync("connect-directory", "ConnectDirectory", owner,
            new JsonObject { ["CorrelationId"] = workspace, ["TenantId"] = workspace, ["Provider"] = provider, ["Directory"] = directory, ["Subject"] = subject, ["ConnectedBy"] = owner },
            async () => (await store.TryGetAccountAsync(workspace)) is (true, { Directory: { } held }) && held.Provider == provider && held.Id == directory
                        && (await store.TryGetDirectoryWorkspaceAsync(provider, directory)) is (true, var opens) && opens == workspace
                        && (await store.TryGetIdentityAccountAsync(provider, directory, subject)) is (true, var whose) && whose == owner);

    /// <summary>Someone of the workspace's directory signed in, answered once they read as a member of it. Sent as <see cref="ConnectDirectoryAsync"/> is.</summary>
    public Task AdmitMemberAsync(string workspace, string person, string provider, string directory, string subject, string? email, bool invitedOnly) =>
        OfDirectoryAsync("admit-member", "AdmitMember", person,
            new JsonObject { ["CorrelationId"] = workspace, ["TenantId"] = workspace, ["Provider"] = provider, ["Directory"] = directory, ["Subject"] = subject, ["MemberId"] = person, ["MemberEmail"] = email, ["InvitedOnly"] = invitedOnly },
            async () => (await store.TryGetMemberAsync(workspace, person)) is (true, not null)
                        && (await store.TryGetIdentityAccountAsync(provider, directory, subject)) is (true, var whose) && whose == person
                        && (await store.TryGetMembershipsAsync(person)) is (true, var theirs) && theirs.Any(m => m.WorkspaceId == workspace));

    private async Task OfDirectoryAsync(string schema, string type, string person, JsonObject payload, Func<Task<bool>> settled)
    {
        var sender = new JsonObject { [CommandSender.IdField] = person, [CommandSender.KindField] = CommandSender.Person };
        await ForwardAsync(new CloudEventRequest { Id = Guid.NewGuid().ToString(), Type = type, Data = sender }, schema, payload);
        if (!await Settle.UntilAsync(settled, Within))
            throw new PlatformUnavailableException("The sign-in is not confirmed yet; try again in a moment.");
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
/// Sends each command to the component that takes it: a workspace's memories to Windlet.Memorising, the account's to Windlet.Accounting, the market's (orders, nodes) to
/// Windlet.Market, and those only for an account Accounting holds open; the market's process manager's decisions whatever the
/// account's state, so an order of an account closed since still ends.
/// </summary>
public sealed class PlatformRouter(AccountingCommands accounting, MarketCommands market, Windlet.Services.Storage.StorageCommands storage, PaymentCommands payments, OrderTokenCommands orderTokens, MemorisingCommands memorising, IAccountStore store) : IMessageSenderFactory
{
    public IMessageSender Build(CloudEventRequest request)
    {
        var schema = BestEnvelopeNormalizer.ParseDataSchema(request.DataSchema?.ToString()).Item1;
        if (Windlet.Services.Storage.StorageCommands.Takes(schema)) return storage;
        if (PaymentCommands.Takes(schema)) return payments;
        if (OrderTokenCommands.Takes(schema)) return orderTokens;
        if (MemorisingCommands.Takes(schema)) return memorising;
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
