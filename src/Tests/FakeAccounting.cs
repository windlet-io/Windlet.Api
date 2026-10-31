using System.Text.Json.Nodes;
using CloudEventData;
using Windlet.Contracts;
using Windlet.Contracts.Model.Platform;
using Windlet.Services;
using Windlet.Services.Platform;

namespace Windlet.Tests;

/// <summary>
/// Windlet.Accounting and the store Windlet.Synchroniser folds its facts into, as one fake behind the two seams the API sends and
/// reads through (its queue on <see cref="ICommandBus"/>, by <see cref="FakeQueues"/>; <see cref="IAccountStore"/>). A command is applied as the component applies it,
/// silently refused where it refuses, and shows in the store at once, unless <see cref="Applies"/> is off, when what is sent
/// waits in the queue until <see cref="Deliver"/>; a store that cannot answer is <see cref="Readable"/> off. Every envelope is checked as the component's own: source accounting, the schema's dataschema, a time, and only
/// the fields the component's schema declares.
/// </summary>
public sealed class FakeAccounting : IAccountStore
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Account> _accounts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Registration> _registrations = new(StringComparer.Ordinal);
    private readonly Dictionary<string, AdminRegistration> _adminRegistrations = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Administrator> _administrators = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PlatformSetting> _settings = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Tenant, string Name), PlatformSetting> _tenantSettings = [];
    private readonly List<CloudEventRequest> _sent = [];
    private readonly List<CloudEventRequest> _held = [];
    private readonly Dictionary<(string Account, string Key), StoredObject> _objects = new();
    private readonly HashSet<string> _uploads = new(StringComparer.Ordinal);
    private readonly List<(string Account, string Order, string Reason)> _outputFailures = [];

    public IReadOnlyList<StoredObject> ObjectsOf(string account) { lock (_gate) return _objects.Where(o => o.Key.Account == account).Select(o => o.Value).OrderBy(o => o.Key, StringComparer.Ordinal).ToList(); }

    public IReadOnlyList<(string Account, string Order, string Reason)> OutputFailures { get { lock (_gate) return _outputFailures.ToList(); } }

    public void Seed(string account, string key, long bytes) { lock (_gate) _objects[(account, key)] = new StoredObject(key, bytes, DateTime.UtcNow, "seed"); }

    /// <summary>Off: the command waits in the queue and nothing of it shows in the store (a component down, a fold stuck).</summary>
    public bool Applies { get; set; } = true;

    /// <summary>Off: every read of the store fails (Elasticsearch down), which is never the same as a document that is absent.</summary>
    public bool Readable { get; set; } = true;

    /// <summary>Off: every read of an account's own settings fails, while keys and accounts still read.</summary>
    public bool SettingsReadable { get; set; } = true;

    /// <summary>How many times an account's own settings were read.</summary>
    public int SettingsReads;

    /// <summary>Awaited by a read of an account's own settings after it has read them and before it answers: a read held in flight.</summary>
    public Func<Task>? SettingsAnswered { get; set; }

    /// <summary>On: a claim folds onto its registration at once and onto the account only at <see cref="Deliver"/> (two documents, two folds).</summary>
    public bool AccountFoldLags { get; set; }

    private readonly List<Action> _lagging = [];

    /// <summary>The component is back: what waited in the queue is applied, in order, and what comes next is applied at once.</summary>
    public void Deliver()
    {
        lock (_gate)
        {
            Applies = true;
            foreach (var request in _held) Apply(request);
            _held.Clear();
            AccountFoldLags = false;
            foreach (var fold in _lagging) fold();
            _lagging.Clear();
        }
    }

    public IReadOnlyList<CloudEventRequest> Sent { get { lock (_gate) return _sent.ToList(); } }

    public Account? Account(string id) { lock (_gate) return _accounts.TryGetValue(id, out var a) ? Copy(a) : null; }

    public Registration? Registration(string id) { lock (_gate) return _registrations.TryGetValue(id, out var r) ? Copy(r) : null; }

    public AdminRegistration? AdminRegistration(string id) { lock (_gate) return _adminRegistrations.TryGetValue(id, out var r) ? Copy(r) : null; }

    public Administrator? Administrator(string id) { lock (_gate) return _administrators.TryGetValue(id, out var a) ? Copy(a) : null; }

    /// <summary>Closes an account, as an administrator's close-account would.</summary>
    public void Close(string id) { lock (_gate) { var a = _accounts[id]; a.ClosedAt = DateTime.UtcNow; a.KeyHash = null; a.ChangedAt = a.ClosedAt; } }
    /// <summary>An admin registration's device code past its expiry, whatever its status.</summary>
    public void ExpireAdminRegistration(string id) { lock (_gate) _adminRegistrations[id] = Copy(_adminRegistrations[id], DateTime.UtcNow.AddSeconds(-1)); }

    public Task SendAsync(CloudEventRequest request)
    {
        var (schema, version) = BestEnvelopeNormalizer.ParseDataSchema(request.DataSchema?.ToString());
        Assert.Multiple(() =>
        {
            Assert.That(request.Source?.ToString(), Is.EqualTo("accounting"), "the component's source");
            Assert.That(version, Is.EqualTo("1.0"));
            Assert.That(AccountingCommands.Takes(schema), Is.True, $"'{schema}' is not Accounting's");
            Assert.That(request.Time, Is.Not.EqualTo(default(DateTime)), "the platform's clock, the component's $applies");
            Assert.That(request.DataContentType, Is.EqualTo("application/json"));
        });
        var data = (JsonObject)request.Data!;
        Assert.That(data.Select(p => p.Key), Is.SubsetOf(AccountingCommands.Fields[schema!].Append(CommandSender.IdField).Append(CommandSender.KindField)), $"{schema} carries only what its schema declares, and its sender");
        lock (_gate)
        {
            _sent.Add(request);
            if (Applies) Apply(request);
            else _held.Add(request);
        }
        return Task.CompletedTask;
    }

    private void Apply(CloudEventRequest request)
    {
        var (schema, _) = BestEnvelopeNormalizer.ParseDataSchema(request.DataSchema?.ToString());
        var data = (JsonObject)request.Data!;
        var now = DateTime.UtcNow;
        {
            switch (schema)
            {
                case "onboard-individual":
                    if (!_accounts.ContainsKey(Text(data, "UserId")!))
                        _accounts[Text(data, "UserId")!] = new Account { Id = Text(data, "UserId")!, Email = Text(data, "Email"), CreatedAt = now, ChangedAt = now };
                    break;
                case "record-object-stored":
                    if (_accounts.TryGetValue(Text(data, "TenantId")!, out var storing) && storing.ClosedAt is null && _uploads.Add(Text(data, "Upload")!))
                        _objects[(storing.Id, Text(data, "Key")!)] = new StoredObject(Text(data, "Key")!, data["Bytes"]!.GetValue<long>(), now, Text(data, "Upload")!);
                    break;
                case "record-object-deleted":
                    if (_objects.TryGetValue((Text(data, "TenantId")!, Text(data, "Key")!), out var current) && current.Upload == Text(data, "Upload")) _objects.Remove((Text(data, "TenantId")!, Text(data, "Key")!));
                    break;
                case "record-output-failure":
                    _outputFailures.Add((Text(data, "TenantId")!, Text(data, "Order")!, Text(data, "Reason")!));
                    break;
                case "generate-api-key":
                    if (_accounts.TryGetValue(Text(data, "TenantId")!, out var keyed) && keyed.ClosedAt is null)
                    {
                        keyed.KeyHash = Text(data, "Hash");
                        keyed.KeyLabel = Text(data, "Label") ?? string.Empty;
                        keyed.KeyCreatedAt = now;
                        keyed.ChangedAt = now;
                    }
                    break;
                case "revoke-api-key":
                    if (_accounts.TryGetValue(Text(data, "TenantId")!, out var revoked))
                    {
                        revoked.KeyHash = null;
                        revoked.KeyLabel = string.Empty;
                        revoked.KeyCreatedAt = null;
                        revoked.ChangedAt = now;
                    }
                    break;
                case "request-registration":
                    var id = Text(data, "CorrelationId")!;
                    if (!_registrations.ContainsKey(id))
                        _registrations[id] = new Registration
                        {
                            Id = id,
                            UserCode = UserCode.Normalize(UserCode.Mint()),
                            AgentLabel = Text(data, "AgentLabel")!,
                            Connection = Text(data, "Connection"),
                            CredentialLifetime = Text(data, "CredentialLifetime") ?? "durable",
                            CreatedAt = now,
                            ExpiresAt = now.AddMinutes(15)
                        };
                    break;
                case "approve-registration":
                case "deny-registration":
                    if (_registrations.TryGetValue(Text(data, "CorrelationId")!, out var decided)
                        && decided.EffectiveStatus(now) == RegistrationStatus.Pending
                        && decided.UserCode == UserCode.Normalize(Text(data, "UserCode")))
                    {
                        decided.TenantId = Text(data, "TenantId");
                        if (schema == "approve-registration") { decided.Status = RegistrationStatus.Approved; decided.ApprovedAt = now; }
                        else { decided.Status = RegistrationStatus.Denied; decided.DeniedAt = now; }
                    }
                    break;
                case "request-admin-registration":
                    var adminRegistration = Text(data, "CorrelationId")!;
                    if (!_adminRegistrations.ContainsKey(adminRegistration))
                        _adminRegistrations[adminRegistration] = new AdminRegistration
                        {
                            Id = adminRegistration,
                            UserCode = UserCode.Normalize(UserCode.Mint()),
                            AgentLabel = Text(data, "AgentLabel")!,
                            CreatedAt = now,
                            ExpiresAt = now.AddMinutes(15)
                        };
                    break;
                case "approve-admin-registration":
                case "deny-admin-registration":
                    if (_adminRegistrations.TryGetValue(Text(data, "CorrelationId")!, out var adminDecided)
                        && adminDecided.EffectiveStatus(now) == RegistrationStatus.Pending
                        && adminDecided.UserCode == UserCode.Normalize(Text(data, "UserCode")))
                    {
                        adminDecided.AdminId = Text(data, "AdminId");
                        if (schema == "approve-admin-registration") { adminDecided.Status = RegistrationStatus.Approved; adminDecided.ApprovedAt = now; adminDecided.Email = Text(data, "AdminEmail"); }
                        else { adminDecided.Status = RegistrationStatus.Denied; adminDecided.DeniedAt = now; }
                    }
                    break;
                case "claim-admin-registration":
                    // As the component claims: the administrator records the key (their stream born with the first), then the registration completes.
                    if (_adminRegistrations.TryGetValue(Text(data, "CorrelationId")!, out var adminClaimed)
                        && adminClaimed.EffectiveStatus(now) == RegistrationStatus.Approved
                        && adminClaimed.AdminId == Text(data, "AdminId"))
                    {
                        var adminId = Text(data, "AdminId")!;
                        if (!_administrators.TryGetValue(adminId, out var keyHolder)) _administrators[adminId] = keyHolder = new Administrator { Id = adminId };
                        keyHolder.Email = Text(data, "AdminEmail") ?? keyHolder.Email;
                        keyHolder.KeyHash = Text(data, "KeyHash");
                        keyHolder.KeyLabel = Text(data, "KeyLabel") ?? string.Empty;
                        keyHolder.KeyCreatedAt = now;
                        adminClaimed.Status = RegistrationStatus.Claimed;
                        adminClaimed.ClaimedAt = now;
                    }
                    break;
                case "set-setting":
                    if (Text(data, "TenantId") is { } settingTenant && _accounts.ContainsKey(settingTenant)
                        && (!_tenantSettings.TryGetValue((settingTenant, Text(data, "Name")!), out var heldSetting) || heldSetting.Value != Text(data, "Value")))
                        _tenantSettings[(settingTenant, Text(data, "Name")!)] = new PlatformSetting { Name = Text(data, "Name")!, Value = Text(data, "Value")!, SenderId = Text(data, CommandSender.IdField), SenderKind = Text(data, CommandSender.KindField), SetAt = now };
                    break;
                case "set-platform-setting":
                    // As the component records it: the platform's stream alone, a value it already holds changing nothing.
                    if (Text(data, "CorrelationId") == "platform-001" && (!_settings.TryGetValue(Text(data, "Name")!, out var held) || held.Value != Text(data, "Value")))
                        _settings[Text(data, "Name")!] = new PlatformSetting { Name = Text(data, "Name")!, Value = Text(data, "Value")!, SenderId = Text(data, CommandSender.IdField), SenderKind = Text(data, CommandSender.KindField), SetAt = now };
                    break;
                case "revoke-admin-key":
                    if (_administrators.TryGetValue(Text(data, "CorrelationId")!, out var adminRevoked))
                    {
                        adminRevoked.KeyHash = null;
                        adminRevoked.KeyLabel = string.Empty;
                    }
                    break;
                case "claim-registration":
                    // As the component claims: an approved registration for this account completes, and the account records
                    // the key only while it is open (a closed one: the registration completes with nothing to redeem).
                    if (_registrations.TryGetValue(Text(data, "CorrelationId")!, out var claimed)
                        && claimed.EffectiveStatus(now) == RegistrationStatus.Approved
                        && claimed.TenantId == Text(data, "TenantId")
                        && _accounts.TryGetValue(Text(data, "TenantId")!, out var holder))
                    {
                        claimed.Status = RegistrationStatus.Claimed;
                        claimed.ClaimedAt = now;
                        if (holder.ClosedAt is null)
                        {
                            var (hash, label) = (Text(data, "KeyHash"), Text(data, "KeyLabel") ?? string.Empty);
                            void Fold() { holder.KeyHash = hash; holder.KeyLabel = label; holder.KeyCreatedAt = now; holder.ChangedAt = now; }
                            if (AccountFoldLags) _lagging.Add(Fold);
                            else Fold();
                        }
                    }
                    break;
            }
        }
    }

    public Task<(bool Success, Account? Account)> TryGetAccountAsync(string tenantId) =>
        Task.FromResult(Readable ? (true, Account(tenantId)) : (false, (Account?)null));

    public Task<(bool Success, string? TenantId)> TryFindTenantByApiKeyHashAsync(string apiKeyHash)
    {
        if (!Readable) return Task.FromResult((false, (string?)null));
        lock (_gate) return Task.FromResult((true, _accounts.Values.FirstOrDefault(a => a.OpensWith(apiKeyHash))?.Id));
    }

    public Task<(bool Success, Registration? Registration)> TryGetRegistrationAsync(string registrationId) =>
        Task.FromResult(Readable ? (true, Registration(registrationId)) : (false, (Registration?)null));

    public Task<(bool Success, Registration? Registration)> TryGetPendingRegistrationByUserCodeAsync(string normalizedUserCode)
    {
        if (!Readable) return Task.FromResult((false, (Registration?)null));
        var now = DateTime.UtcNow;
        lock (_gate)
            return Task.FromResult((true, _registrations.Values
                .Where(r => r.EffectiveStatus(now) == RegistrationStatus.Pending && r.UserCode == normalizedUserCode)
                .Select(Copy).FirstOrDefault()));
    }

    public Task<(bool Success, AdminRegistration? Registration)> TryGetAdminRegistrationAsync(string registrationId) =>
        Task.FromResult(Readable ? (true, AdminRegistration(registrationId)) : (false, (AdminRegistration?)null));

    public Task<(bool Success, AdminRegistration? Registration)> TryGetPendingAdminRegistrationByUserCodeAsync(string normalizedUserCode)
    {
        if (!Readable) return Task.FromResult((false, (AdminRegistration?)null));
        var now = DateTime.UtcNow;
        lock (_gate)
            return Task.FromResult((true, _adminRegistrations.Values
                .Where(r => r.EffectiveStatus(now) == RegistrationStatus.Pending && r.UserCode == normalizedUserCode)
                .Select(r => Copy(r)).FirstOrDefault()));
    }

    public Task<(bool Success, Administrator? Administrator)> TryFindAdministratorByKeyHashAsync(string keyHash)
    {
        if (!Readable) return Task.FromResult((false, (Administrator?)null));
        lock (_gate) return Task.FromResult((true, _administrators.Values.Where(a => a.OpensWith(keyHash)).Select(Copy).FirstOrDefault()));
    }

    public Task<(bool Success, IReadOnlyList<Administrator> Administrators)> TryGetAdministratorsAsync()
    {
        if (!Readable) return Task.FromResult((false, (IReadOnlyList<Administrator>)[]));
        lock (_gate) return Task.FromResult((true, (IReadOnlyList<Administrator>)_administrators.Values.Select(Copy).ToList()));
    }

    public Task<(bool Success, IReadOnlyList<PlatformSetting> Settings)> TryGetPlatformSettingsAsync()
    {
        if (!Readable) return Task.FromResult((false, (IReadOnlyList<PlatformSetting>)[]));
        lock (_gate) return Task.FromResult((true, (IReadOnlyList<PlatformSetting>)_settings.Values.ToList()));
    }

    public async Task<(bool Success, IReadOnlyList<PlatformSetting> Settings)> TryGetTenantSettingsAsync(string tenantId)
    {
        Interlocked.Increment(ref SettingsReads);
        if (!Readable || !SettingsReadable) return (false, []);
        List<PlatformSetting> set;
        lock (_gate) set = _tenantSettings.Where(s => s.Key.Tenant == tenantId).Select(s => s.Value).ToList();
        if (SettingsAnswered is { } answered) await answered();
        return (true, set);
    }

    private static Account Copy(Account a) => new()
    {
        Id = a.Id, Email = a.Email, CreatedAt = a.CreatedAt, ClosedAt = a.ClosedAt, KeyHash = a.KeyHash, KeyLabel = a.KeyLabel, KeyCreatedAt = a.KeyCreatedAt,
        ChangedAt = a.ChangedAt
    };

    private static Registration Copy(Registration r) => new()
    {
        Id = r.Id, Status = r.Status, UserCode = r.UserCode, AgentLabel = r.AgentLabel, Connection = r.Connection, CredentialLifetime = r.CredentialLifetime,
        CreatedAt = r.CreatedAt, ExpiresAt = r.ExpiresAt, TenantId = r.TenantId, ApprovedAt = r.ApprovedAt, DeniedAt = r.DeniedAt, ClaimedAt = r.ClaimedAt
    };

    private static AdminRegistration Copy(AdminRegistration r, DateTime? expiresAt = null) => new()
    {
        Id = r.Id, Status = r.Status, UserCode = r.UserCode, AgentLabel = r.AgentLabel, CreatedAt = r.CreatedAt, ExpiresAt = expiresAt ?? r.ExpiresAt,
        AdminId = r.AdminId, Email = r.Email, ApprovedAt = r.ApprovedAt, DeniedAt = r.DeniedAt, ClaimedAt = r.ClaimedAt
    };

    private static Administrator Copy(Administrator a) => new() { Id = a.Id, Email = a.Email, KeyHash = a.KeyHash, KeyLabel = a.KeyLabel, KeyCreatedAt = a.KeyCreatedAt };

    private static string? Text(JsonObject o, string name) => o[name] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;
}
