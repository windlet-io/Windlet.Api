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
    private readonly Dictionary<(string Tenant, string Provider), ModelProviderKey> _modelKeys = [];
    private readonly Dictionary<(string Tenant, string Name), SavedTemplate> _templates = [];
    private readonly Dictionary<(string Tenant, string Name), PlatformSetting> _tenantSettings = [];
    private readonly Dictionary<string, List<CashFact>> _cash = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _customers = new(StringComparer.Ordinal);
    private readonly List<CloudEventRequest> _sent = [];
    private readonly List<CloudEventRequest> _held = [];
    private readonly Dictionary<(string Account, string Key), StoredObject> _objects = new();
    private readonly Dictionary<(string Account, string Model), ModelFact> _models = new();
    private readonly HashSet<string> _uploads = new(StringComparer.Ordinal);
    private readonly List<(string Account, string Order, string Reason)> _outputFailures = [];
    private readonly Dictionary<(string Workspace, string Person), WorkspaceMember> _members = [];
    private readonly Dictionary<(string Provider, string Directory), string> _directories = [];
    private readonly Dictionary<(string Provider, string Directory, string Subject), string> _identities = [];
    private readonly Dictionary<(string Workspace, string Person), RemovedMember> _removed = [];
    private readonly Dictionary<string, Invitation> _invitations = new(StringComparer.Ordinal);
    private readonly List<SupportMessage> _messages = [];

    /// <summary>The address a person's sign-in verified, for the test that needs two people: every session's first sign-in reads the same one.</summary>
    public void SetEmail(string id, string email) { lock (_gate) _accounts[id].Email = email; }

    public Invitation? Invitation(string id) { lock (_gate) return _invitations.TryGetValue(id, out var i) ? i : null; }

    /// <summary>An invitation past its expiry, as a waiting one becomes after 14 days.</summary>
    public void ExpireInvitation(string id)
    {
        lock (_gate)
        {
            var i = _invitations[id];
            _invitations[id] = new Invitation
            {
                Id = i.Id, WorkspaceId = i.WorkspaceId, WorkspaceName = i.WorkspaceName, Email = i.Email, InvitedBy = i.InvitedBy, InvitedByEmail = i.InvitedByEmail,
                Status = i.Status, CreatedAt = i.CreatedAt, ExpiresAt = DateTime.UtcNow.AddSeconds(-1), EmailedAt = i.EmailedAt, EmailError = i.EmailError
            };
        }
    }

    /// <summary>The provider refused the address for good, as Accounting records it.</summary>
    public void RefuseEmail(string id, string reason) { lock (_gate) _invitations[id].EmailError = reason; }

    private void AddMember(string workspace, string person, string? email, string role, string? name, DateTime at) =>
        _members[(workspace, person)] = new WorkspaceMember { WorkspaceId = workspace, MemberId = person, Email = email, Role = role, WorkspaceName = name, JoinedAt = at };

    public IReadOnlyList<StoredObject> ObjectsOf(string account) { lock (_gate) return _objects.Where(o => o.Key.Account == account).Select(o => o.Value).OrderBy(o => o.Key, StringComparer.Ordinal).ToList(); }

    public IReadOnlyList<(string Account, string Order, string Reason)> OutputFailures { get { lock (_gate) return _outputFailures.ToList(); } }

    public void Seed(string account, string key, long bytes, DateTime? storedAt = null, string upload = "seed") { lock (_gate) _objects[(account, key)] = new StoredObject(key, bytes, storedAt ?? DateTime.UtcNow, upload); }

    public IReadOnlyList<ModelFact> ModelFactsOf(string account) { lock (_gate) return _models.Where(m => m.Key.Account == account).Select(m => m.Value).ToList(); }

    public Action<string, JsonObject>? Applying { get; set; }

    public void TagBehind(string account, string model, string tag)
    {
        lock (_gate)
            if (_models.TryGetValue((account, model), out var held)) _models[(account, model)] = held with { Tags = held.Tags.Append(tag).Order(StringComparer.Ordinal).ToList() };
    }

    private readonly Dictionary<(string Account, string Model), string?> _anchorKeys = [];

    private bool Anchored(JsonObject data)
    {
        var (account, model, anchor, key) = (Text(data, "TenantId")!, Text(data, "Model")!, Text(data, "Anchor")!, Text(data, "AnchorKey"));
        if (model.StartsWith("orders/", StringComparison.Ordinal)) return key is null && model.StartsWith($"orders/{anchor}/", StringComparison.Ordinal);
        if (!Holds(account, model, anchor, key, out var stored)) return false;
        if (!_models.TryGetValue((account, model), out var said) || said.Anchor == anchor) return true;
        return !Holds(account, model, said.Anchor, _anchorKeys.GetValueOrDefault((account, model)), out var heldStored) || stored > heldStored;
    }

    private bool Holds(string account, string model, string anchor, string? key, out DateTime storedAt)
    {
        storedAt = default;
        if (key is null || Windlet.Services.Storage.Models.FolderOf(key) != model || !_objects.TryGetValue((account, key), out var held) || held.Upload != anchor) return false;
        storedAt = held.StoredAt;
        return true;
    }

    private void Anchor(JsonObject data) => _anchorKeys[(Text(data, "TenantId")!, Text(data, "Model")!)] = Text(data, "AnchorKey");

    private ModelFact FactOf(JsonObject data)
    {
        var (account, model, anchor) = (Text(data, "TenantId")!, Text(data, "Model")!, Text(data, "Anchor")!);
        return _models.TryGetValue((account, model), out var held) && held.Anchor == anchor ? held : new ModelFact(model, anchor, [], null, false);
    }

    public IReadOnlyList<(string Account, StoredObject Object)> AllObjects() { lock (_gate) return _objects.Select(o => (o.Key.Account, o.Value)).ToList(); }

    public IReadOnlyDictionary<string, string> AccountValuesOf(string setting) { lock (_gate) return _tenantSettings.Where(s => s.Key.Name == setting).ToDictionary(s => s.Key.Tenant, s => s.Value.Value); }

    /// <summary>Off: the command waits in the queue and nothing of it shows in the store (a component down, a fold stuck).</summary>
    public bool Applies { get; set; } = true;

    /// <summary>Off: every read of the store fails (Elasticsearch down), which is never the same as a document that is absent.</summary>
    public bool Readable { get; set; } = true;
    /// <summary>False: the broker takes nothing, so what was sent to the queue fails.</summary>
    public bool Sending { get; set; } = true;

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

    /// <summary>The one key an account held before it could hold several, as the read model keeps it: no rebuild moved it.</summary>
    public void KeyFromBefore(string id, string hash, string label)
    {
        lock (_gate)
        {
            var a = _accounts[id];
            a.KeyHash = hash;
            a.KeyLabel = label;
            a.KeyCreatedAt = DateTime.UtcNow;
        }
    }

    /// <summary>The account filled to the most keys, as if they had landed while something else waited in the queue.</summary>
    public void FillKeys(string id)
    {
        lock (_gate)
        {
            var a = _accounts[id];
            while (!a.HoldsMostKeys) a.ApiKeys.Add(new AgentKey($"{a.ApiKeys.Count:x16}", $"key {a.ApiKeys.Count}", $"{a.ApiKeys.Count:x64}", DateTime.UtcNow));
        }
    }

    /// <summary>Closes an account, as an administrator's close-account would.</summary>
    public void Close(string id)
    {
        lock (_gate)
        {
            var a = _accounts[id];
            a.ClosedAt = DateTime.UtcNow;
            a.KeyHash = null;
            a.ApiKeys.Clear();
            a.ChangedAt = a.ClosedAt;
            for (var i = 0; i < _messages.Count; i++)
                if (_messages[i].Account == id && _messages[i].Email == SupportEmailStates.Pending) _messages[i] = _messages[i] with { Email = SupportEmailStates.Closed };
        }
    }
    /// <summary>An admin registration's device code past its expiry, whatever its status.</summary>
    public void ExpireAdminRegistration(string id) { lock (_gate) _adminRegistrations[id] = Copy(_adminRegistrations[id], DateTime.UtcNow.AddSeconds(-1)); }

    public Task SendAsync(CloudEventRequest request)
    {
        if (!Sending) throw new InvalidOperationException("the broker is down");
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
        Assert.That(data.Select(p => p.Key), Is.SubsetOf(AccountingCommands.Fields[schema!].Append(CommandSender.IdField).Append(CommandSender.KindField).Append(CommandSender.KeyField).Append(CommandSender.KeyLabelField)), $"{schema} carries only what its schema declares, and its sender");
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
        Applying?.Invoke(schema ?? string.Empty, data);
        {
            switch (schema)
            {
                case "onboard-individual":
                    if (!_accounts.ContainsKey(Text(data, "UserId")!))
                        _accounts[Text(data, "UserId")!] = new Account { Id = Text(data, "UserId")!, Email = Text(data, "Email"), CreatedAt = now, ChangedAt = now };
                    break;
                case "create-workspace":
                {
                    var (workspace, owner) = (Text(data, "CorrelationId")!, Text(data, "TenantId")!);
                    _accounts[workspace] = new Account { Id = workspace, Kind = AccountKinds.Workspace, Name = Text(data, "Name"), OwnerId = owner, CreatedAt = now, ChangedAt = now };
                    AddMember(workspace, owner, Text(data, "OwnerEmail"), WorkspaceRoles.Owner, Text(data, "Name"), now);
                    break;
                }
                case "invite-member":
                {
                    var workspace = Text(data, "CorrelationId")!;
                    _invitations[Text(data, "InvitationId")!] = new Invitation
                    {
                        Id = Text(data, "InvitationId")!, WorkspaceId = workspace, WorkspaceName = _accounts[workspace].Name, Email = Text(data, "Email")!,
                        InvitedBy = Text(data, "InvitedBy"), InvitedByEmail = Text(data, "InvitedByEmail"), CreatedAt = now, ExpiresAt = now.AddDays(14)
                    };
                    break;
                }
                case "accept-invitation":
                {
                    var invitation = _invitations[Text(data, "InvitationId")!];
                    invitation.Status = "accepted";
                    AddMember(invitation.WorkspaceId, Text(data, "MemberId")!, Text(data, "MemberEmail"), WorkspaceRoles.Member, invitation.WorkspaceName, now);
                    break;
                }
                case "decline-invitation":
                    _invitations[Text(data, "InvitationId")!].Status = "declined";
                    break;
                case "cancel-invitation":
                    _invitations[Text(data, "InvitationId")!].Status = "cancelled";
                    break;
                case "send-invitation-email":
                    if (_invitations.TryGetValue(Text(data, "InvitationId")!, out var emailed)) emailed.EmailedAt = now;
                    break;
                case "connect-directory":
                {
                    var (workspace, provider, directory) = (Text(data, "CorrelationId")!, Text(data, "Provider")!, Text(data, "Directory")!);
                    _accounts[workspace].Directory = new WorkspaceDirectory(provider, directory, now);
                    _directories[(provider, directory)] = workspace;
                    _identities[(provider, directory, Text(data, "Subject")!)] = Text(data, "ConnectedBy")!;
                    break;
                }
                case "admit-member":
                {
                    var (workspace, person) = (Text(data, "CorrelationId")!, Text(data, "MemberId")!);
                    if (!_members.ContainsKey((workspace, person)))
                    {
                        AddMember(workspace, person, Text(data, "MemberEmail"), WorkspaceRoles.Member, _accounts[workspace].Name, now);
                        if (_invitations.Values.FirstOrDefault(i => i.WorkspaceId == workspace && i.Status == "pending" && i.Email == Text(data, "MemberEmail")) is { } taken) taken.Status = "accepted";
                    }
                    _identities[(Text(data, "Provider")!, Text(data, "Directory")!, Text(data, "Subject")!)] = person;
                    _removed.Remove((workspace, person));
                    break;
                }
                case "disconnect-directory":
                {
                    var workspace = _accounts[Text(data, "CorrelationId")!];
                    if (workspace.Directory is { } connected) _directories.Remove((connected.Provider, connected.Id));
                    workspace.Directory = null;
                    break;
                }
                case "remove-member":
                    _removed[(Text(data, "CorrelationId")!, Text(data, "MemberId")!)] = new RemovedMember(_members[(Text(data, "CorrelationId")!, Text(data, "MemberId")!)].Email, now);
                    goto case "leave-workspace";
                case "leave-workspace":
                    _members.Remove((Text(data, "CorrelationId")!, Text(data, "MemberId")!));
                    break;
                case "hand-over-workspace":
                {
                    var (workspace, next) = (Text(data, "CorrelationId")!, Text(data, "NewOwnerId")!);
                    var from = _members.Values.Single(m => m.WorkspaceId == workspace && m.Role == WorkspaceRoles.Owner);
                    var to = _members[(workspace, next)];
                    AddMember(workspace, from.MemberId, from.Email, WorkspaceRoles.Member, from.WorkspaceName, from.JoinedAt ?? now);
                    AddMember(workspace, next, to.Email, WorkspaceRoles.Owner, to.WorkspaceName, to.JoinedAt ?? now);
                    _accounts[workspace].OwnerId = next;
                    break;
                }
                case "set-member-role":
                {
                    var (workspace, member) = (Text(data, "CorrelationId")!, Text(data, "MemberId")!);
                    var roleHolder = _members[(workspace, member)];
                    AddMember(workspace, member, roleHolder.Email, Text(data, "RoleId")!, roleHolder.WorkspaceName, roleHolder.JoinedAt ?? now);
                    break;
                }
                case "close-workspace":
                {
                    var workspace = Text(data, "CorrelationId")!;
                    _accounts[workspace].ClosedAt = now;
                    foreach (var key in _members.Keys.Where(k => k.Workspace == workspace).ToList()) _members.Remove(key);
                    foreach (var waiting in _invitations.Values.Where(i => i.WorkspaceId == workspace && i.Status == Windlet.Contracts.Model.Platform.Invitation.Pending)) waiting.Status = "closed";
                    break;
                }
                case "close-account":
                    if (_accounts.TryGetValue(Text(data, "TenantId")!, out var closing) && closing.ClosedAt is null && closing.Kind != AccountKinds.Workspace)
                    {
                        closing.ClosedAt = now; closing.KeyHash = null; closing.ApiKeys.Clear(); closing.ChangedAt = now;
                    }
                    break;
                case "record-object-stored":
                    if (_accounts.TryGetValue(Text(data, "TenantId")!, out var storing) && storing.ClosedAt is null && _uploads.Add(Text(data, "Upload")!))
                        _objects[(storing.Id, Text(data, "Key")!)] = new StoredObject(Text(data, "Key")!, data["Bytes"]!.GetValue<long>(), now, Text(data, "Upload")!, data["KeepDays"]?.GetValue<int>());
                    break;
                case "set-object-keep":
                    if (_objects.TryGetValue((Text(data, "TenantId")!, Text(data, "Key")!), out var kept) && kept.Upload == Text(data, "Upload"))
                        _objects[(Text(data, "TenantId")!, Text(data, "Key")!)] = kept with { KeepDays = data["Days"]?.GetValue<int>(), KeepUntil = Text(data, "Until") is { } until ? DateTime.Parse(until, null, System.Globalization.DateTimeStyles.AdjustToUniversal) : null };
                    break;
                case "add-model-tag":
                {
                    var fact = FactOf(data);
                    if (Anchored(data) && _accounts.TryGetValue(Text(data, "TenantId")!, out var tagging) && tagging.ClosedAt is null && !fact.Tags.Contains(Text(data, "Tag")!) && (Text(data, "Tag") == Windlet.Services.Storage.Models.HiddenTag || Windlet.Services.Storage.Models.Counted(fact.Tags) < 16))
                    {
                        _models[(tagging.Id, fact.Model)] = fact with { Tags = fact.Tags.Append(Text(data, "Tag")!).Order(StringComparer.Ordinal).ToList() };
                        Anchor(data);
                    }
                    break;
                }
                case "remove-model-tag":
                {
                    var fact = FactOf(data);
                    if (Anchored(data) && _accounts.TryGetValue(Text(data, "TenantId")!, out var untagging) && untagging.ClosedAt is null && fact.Tags.Contains(Text(data, "Tag")!))
                    {
                        _models[(untagging.Id, fact.Model)] = fact with { Tags = fact.Tags.Where(t => t != Text(data, "Tag")).ToList() };
                        Anchor(data);
                    }
                    break;
                }
                case "set-model-name":
                {
                    var fact = FactOf(data);
                    if (Anchored(data) && _accounts.TryGetValue(Text(data, "TenantId")!, out var naming) && naming.ClosedAt is null)
                    {
                        _models[(naming.Id, fact.Model)] = fact with { Name = Text(data, "Name"), Named = true };
                        Anchor(data);
                    }
                    break;
                }
                case "record-object-deleted":
                    if (_objects.TryGetValue((Text(data, "TenantId")!, Text(data, "Key")!), out var current) && current.Upload == Text(data, "Upload")) _objects.Remove((Text(data, "TenantId")!, Text(data, "Key")!));
                    break;
                case "record-output-failure":
                    _outputFailures.Add((Text(data, "TenantId")!, Text(data, "Order")!, Text(data, "Reason")!));
                    break;
                case "generate-api-key":
                    if (_accounts.TryGetValue(Text(data, "TenantId")!, out var keyed) && keyed.ClosedAt is null)
                    {
                        keyed.ApiKeys.Add(new AgentKey(Text(data, "Hash")![..16], Text(data, "Label") ?? string.Empty, Text(data, "Hash")!, now));
                        keyed.ChangedAt = now;
                    }
                    break;
                case "revoke-api-key":
                    if (_accounts.TryGetValue(Text(data, "TenantId")!, out var revoked))
                    {
                        if (Text(data, "KeyId") == Windlet.Contracts.Model.Platform.Account.DefaultKeyId)
                        {
                            revoked.KeyHash = null;
                            revoked.KeyLabel = string.Empty;
                            revoked.KeyCreatedAt = null;
                        }
                        revoked.ApiKeys.RemoveAll(k => k.Id == Text(data, "KeyId"));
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
                case "submit-feedback":
                    // As the component records it: a person's open account, once by its id, and no more than it may leave unanswered.
                    if (_accounts.TryGetValue(Text(data, "TenantId")!, out var writer) && writer is { ClosedAt: null, IsWorkspace: false } && _messages.All(m => m.Id != Text(data, "FeedbackId"))
                        && UnansweredOf(writer.Id) < SupportThread.MaxUnanswered)
                        _messages.Add(new SupportMessage(Text(data, "FeedbackId")!, writer.Id, SupportAuthors.User, Text(data, "Message")!, Text(data, "Page"),
                            data["Context"]?.AsObject().ToDictionary(p => p.Key, p => p.Value!.GetValue<string>()), data["Trail"]?.AsArray().Select(l => l!.GetValue<string>()).ToList(),
                            now.AddTicks(_messages.Count), Text(data, CommandSender.IdField), Text(data, CommandSender.KindField)));
                    break;
                case "submit-support-reply":
                    if (_accounts.TryGetValue(Text(data, "TenantId")!, out var answered) && answered is { ClosedAt: null, IsWorkspace: false } && _messages.All(m => m.Id != Text(data, "ReplyId")))
                        _messages.Add(new SupportMessage(Text(data, "ReplyId")!, answered.Id, SupportAuthors.Support, Text(data, "Message")!, null, null, null,
                            now.AddTicks(_messages.Count), Text(data, CommandSender.IdField), Text(data, CommandSender.KindField), SupportEmailStates.Pending));
                    break;
                case "send-support-reply-email":
                    if (_messages.FindIndex(m => m.Id == Text(data, "ReplyId") && m.Email == SupportEmailStates.Pending) is >= 0 and var due)
                        _messages[due] = _messages[due] with { Email = SupportEmailStates.Sent };
                    break;
                case "grant-cash":
                    // As the component records it: once by its id, whatever the amount the second says.
                    if (Text(data, "TenantId") is { } granted && _accounts.ContainsKey(granted))
                    {
                        if (!_cash.TryGetValue(granted, out var facts)) _cash[granted] = facts = [];
                        if (facts.All(f => f.Ref != Text(data, "GrantId")))
                        {
                            var amount = data["Amount"]!.GetValue<long>();
                            facts.Add(new CashFact(CashFactTypes.Granted, Text(data, "GrantId")!, amount, (facts.LastOrDefault()?.Balance ?? 0) + amount, Text(data, "Reason"), now,
                                $"{now:yyyyMMdd'T'HHmmss.fffffff}:{Text(data, "GrantId")}", SenderId: Text(data, CommandSender.IdField), SenderKind: Text(data, CommandSender.KindField)));
                        }
                    }
                    break;
                case "draw-cash":
                    // As the component records it: once by its Ref, on an account open or closed, and below zero if it must.
                    if (Text(data, "TenantId") is { } drawer && _accounts.ContainsKey(drawer))
                    {
                        if (!_cash.TryGetValue(drawer, out var drawn)) _cash[drawer] = drawn = [];
                        if (drawn.All(f => f.Type != CashFactTypes.Drawn || f.Ref != Text(data, "Ref")))
                        {
                            var amount = data["Amount"]!.GetValue<long>();
                            drawn.Add(new CashFact(CashFactTypes.Drawn, Text(data, "Ref")!, -amount, (drawn.LastOrDefault()?.Balance ?? 0) - amount, null, now,
                                $"{now:yyyyMMdd'T'HHmmss.fffffff}:{Text(data, "Ref")}", SenderId: Text(data, CommandSender.IdField), SenderKind: Text(data, CommandSender.KindField)));
                        }
                    }
                    break;
                case "record-cash-bought":
                    if (Text(data, "TenantId") is { } buyer && _accounts.ContainsKey(buyer))
                    {
                        if (!_cash.TryGetValue(buyer, out var bought)) _cash[buyer] = bought = [];
                        if (bought.All(f => f.Type != CashFactTypes.Bought || f.Ref != Text(data, "PaymentRef")))
                        {
                            var amount = data["Amount"]!.GetValue<long>();
                            bought.Add(new CashFact(CashFactTypes.Bought, Text(data, "PaymentRef")!, amount, (bought.LastOrDefault()?.Balance ?? 0) + amount, null, now, $"{now:yyyyMMdd'T'HHmmss.fffffff}:{Text(data, "PaymentRef")}", null, Text(data, "BoughtBy")));
                            _customers[buyer] = Text(data, "CustomerRef")!;
                        }
                    }
                    break;
                case "record-cash-taken-back":
                    if (Text(data, "TenantId") is { } payer && _accounts.ContainsKey(payer))
                    {
                        if (!_cash.TryGetValue(payer, out var paid)) _cash[payer] = paid = [];
                        if (paid.All(f => f.Type != CashFactTypes.TakenBack || f.Ref != Text(data, "Ref")))
                        {
                            var amount = data["Amount"]!.GetValue<long>();
                            paid.Add(new CashFact(CashFactTypes.TakenBack, Text(data, "Ref")!, -amount, (paid.LastOrDefault()?.Balance ?? 0) - amount, Text(data, "Reason"), now, $"{now:yyyyMMdd'T'HHmmss.fffffff}:{Text(data, "Ref")}", Text(data, "PaymentRef")));
                        }
                    }
                    break;
                case "record-cash-restored":
                    if (Text(data, "TenantId") is { } won && _cash.TryGetValue(won, out var reversed) && reversed.Any(f => f.Type == CashFactTypes.TakenBack && f.Ref == Text(data, "Ref"))
                        && reversed.All(f => f.Type != CashFactTypes.Restored || f.Ref != Text(data, "Ref")))
                    {
                        var amount = data["Amount"]!.GetValue<long>();
                        reversed.Add(new CashFact(CashFactTypes.Restored, Text(data, "Ref")!, amount, reversed[^1].Balance + amount, Text(data, "Reason"), now, $"{now:yyyyMMdd'T'HHmmss.fffffff}:r:{Text(data, "Ref")}"));
                    }
                    break;
                case "set-billing-identity":
                    if (Text(data, "TenantId") is { } invoiced && _accounts.TryGetValue(invoiced, out var billed))
                        // As the component normalises it: its text read the platform's way, the country upper case, the email lower case.
                        billed.Billing = new BillingIdentity(InputText.Sanitise(Text(data, "LegalName"), 200)!, InputText.Sanitise(Text(data, "RegistrationNumber"), 64), data["AddressLines"]!.AsArray().Select(l => InputText.Sanitise(l!.GetValue<string>(), 120)!).ToList(),
                            Text(data, "Country")!.ToUpperInvariant(), InputText.Sanitise(Text(data, "BillingEmail"), 256)!.ToLowerInvariant(), now,
                            InputText.Sanitise(Text(data, "PostalCode"), 16), InputText.Sanitise(Text(data, "State"), 64));
                    break;
                case "set-setting":
                    if (Text(data, "TenantId") is { } settingTenant && _accounts.ContainsKey(settingTenant)
                        && (!_tenantSettings.TryGetValue((settingTenant, Text(data, "Name")!), out var heldSetting) || heldSetting.Value != Text(data, "Value")))
                        _tenantSettings[(settingTenant, Text(data, "Name")!)] = new PlatformSetting { Name = Text(data, "Name")!, Value = Text(data, "Value")!, SenderId = Text(data, CommandSender.IdField), SenderKind = Text(data, CommandSender.KindField), SetAt = now };
                    break;
                case "set-model-provider-key":
                    if (Text(data, "TenantId") is { } keyTenant && _accounts.ContainsKey(keyTenant))
                        _modelKeys[(keyTenant, Text(data, "Provider")!)] = new ModelProviderKey { Provider = Text(data, "Provider")!, Ciphertext = "fake-ciphertext", Hint = Text(data, "ProviderKey")![^4..], SetAt = now };
                    break;
                case "clear-model-provider-key":
                    _modelKeys.Remove((Text(data, "TenantId")!, Text(data, "Provider")!));
                    break;
                case "save-template":
                    if (Text(data, "TenantId") is { } templateTenant && _accounts.ContainsKey(templateTenant))
                        _templates[(templateTenant, Text(data, "Name")!)] = new SavedTemplate { Name = Text(data, "Name")!, Json = Text(data, "Template")!, SavedAt = now };
                    break;
                case "remove-template":
                    _templates.Remove((Text(data, "TenantId")!, Text(data, "Name")!));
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
                    // the key only while it is open (a closed one: the registration completes with nothing to redeem); one holding
                    // the most keys records nothing and the registration stays approved.
                    if (_registrations.TryGetValue(Text(data, "CorrelationId")!, out var claimed)
                        && claimed.EffectiveStatus(now) == RegistrationStatus.Approved
                        && claimed.TenantId == Text(data, "TenantId")
                        && _accounts.TryGetValue(Text(data, "TenantId")!, out var holder)
                        && !holder.HoldsMostKeys)
                    {
                        claimed.Status = RegistrationStatus.Claimed;
                        claimed.ClaimedAt = now;
                        if (holder.ClosedAt is null)
                        {
                            var (hash, label) = (Text(data, "KeyHash"), Text(data, "KeyLabel") ?? string.Empty);
                            void Fold() { holder.ApiKeys.Add(new AgentKey(hash![..16], label, hash, now)); holder.ChangedAt = now; }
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

    public Task<(bool Success, WorkspaceMember? Member)> TryGetMemberAsync(string workspaceId, string personId)
    {
        if (!Readable) return Task.FromResult((false, (WorkspaceMember?)null));
        lock (_gate) return Task.FromResult((true, _members.TryGetValue((workspaceId, personId), out var m) ? m : null));
    }

    public Task<(bool Success, IReadOnlyList<WorkspaceMember> Members)> TryGetMembersAsync(string workspaceId)
    {
        if (!Readable) return Task.FromResult((false, (IReadOnlyList<WorkspaceMember>)[]));
        lock (_gate) return Task.FromResult((true, (IReadOnlyList<WorkspaceMember>)_members.Values.Where(m => m.WorkspaceId == workspaceId).ToList()));
    }

    /// <summary>Memberships still read after their member is gone, as a search that lags the fold reads them: held until cleared.</summary>
    public List<WorkspaceMember> MembershipsHeld { get; } = [];

    /// <summary>How many times each person's workspaces were read: what a test counts to see who a fact made the host read for.</summary>
    public System.Collections.Concurrent.ConcurrentDictionary<string, int> MembershipReads { get; } = new();

    public Task<(bool Success, IReadOnlyList<WorkspaceMember> Memberships)> TryGetMembershipsAsync(string personId)
    {
        MembershipReads.AddOrUpdate(personId, 1, (_, n) => n + 1);
        if (!Readable) return Task.FromResult((false, (IReadOnlyList<WorkspaceMember>)[]));
        lock (_gate) return Task.FromResult((true, (IReadOnlyList<WorkspaceMember>)_members.Values.Concat(MembershipsHeld.Where(h => !_members.ContainsKey((h.WorkspaceId, h.MemberId)))).Where(m => m.MemberId == personId).ToList()));
    }

    public Task<(bool Success, AccountCash? Cash)> TryGetCashAsync(string tenantId)
    {
        if (!Readable) return Task.FromResult((false, (AccountCash?)null));
        lock (_gate) return Task.FromResult((true, _cash.TryGetValue(tenantId, out var facts) && facts.Count > 0 ? new AccountCash(facts[^1].Balance, facts[^1].At, _customers.GetValueOrDefault(tenantId)) : null));
    }

    public Task<(bool Success, CashFact? Fact)> TryGetCashFactAsync(string tenantId, string type, string reference)
    {
        if (!Readable) return Task.FromResult((false, (CashFact?)null));
        lock (_gate) return Task.FromResult((true, _cash.TryGetValue(tenantId, out var facts) ? facts.FirstOrDefault(f => f.Type == type && f.Ref == reference) : null));
    }

    public Task<(bool Success, IReadOnlyList<CashFact> Facts)> TryGetCashTakenBackAsync(string tenantId, string paymentRef)
    {
        if (!Readable) return Task.FromResult((false, (IReadOnlyList<CashFact>)[]));
        lock (_gate) return Task.FromResult((true, (IReadOnlyList<CashFact>)(_cash.TryGetValue(tenantId, out var facts) ? facts.Where(f => f.Type == CashFactTypes.TakenBack && f.PaymentRef == paymentRef).ToList() : [])));
    }

    public Task<(bool Success, IReadOnlyList<CashFact> Facts)> TryGetCashHistoryAsync(string tenantId, DateTime? from, DateTime? to, string? after, int limit)
    {
        if (!Readable) return Task.FromResult((false, (IReadOnlyList<CashFact>)[]));
        lock (_gate)
        {
            var held = _cash.TryGetValue(tenantId, out var facts) ? facts : [];
            return Task.FromResult((true, (IReadOnlyList<CashFact>)held
                .Where(f => (from is null || f.At >= from) && (to is null || f.At <= to) && (after is null || string.CompareOrdinal(f.Key, after) < 0))
                .OrderByDescending(f => f.Key, StringComparer.Ordinal).Take(limit).ToList()));
        }
    }

    public Task<(bool Success, string? WorkspaceId)> TryGetDirectoryWorkspaceAsync(string provider, string directory)
    {
        lock (_gate) return Task.FromResult((Readable, _directories.GetValueOrDefault((provider, directory))));
    }

    public Task<(bool Success, IReadOnlyList<string> Providers)> TryGetConnectedProvidersAsync()
    {
        lock (_gate) return Task.FromResult((Readable, (IReadOnlyList<string>)_directories.Keys.Select(d => d.Item1).Distinct().ToList()));
    }

    public Task<(bool Success, string? AccountId)> TryGetIdentityAccountAsync(string provider, string directory, string subject)
    {
        lock (_gate) return Task.FromResult((Readable, _identities.GetValueOrDefault((provider, directory, subject))));
    }

    public Task<(bool Success, RemovedMember? Removed)> TryGetRemovedMemberAsync(string workspaceId, string personId)
    {
        lock (_gate) return Task.FromResult((Readable, _removed.GetValueOrDefault((workspaceId, personId))));
    }

    public Task<(bool Success, Invitation? Invitation)> TryGetInvitationAsync(string invitationId)
    {
        if (!Readable) return Task.FromResult((false, (Invitation?)null));
        lock (_gate) return Task.FromResult((true, _invitations.TryGetValue(invitationId, out var i) ? i : null));
    }

    private Task<(bool Success, IReadOnlyList<Invitation> Invitations)> Invitations(Func<Invitation, bool> which)
    {
        if (!Readable) return Task.FromResult((false, (IReadOnlyList<Invitation>)[]));
        lock (_gate) return Task.FromResult((true, (IReadOnlyList<Invitation>)_invitations.Values.Where(which).ToList()));
    }

    public Task<(bool Success, IReadOnlyList<Invitation> Invitations)> TryGetPendingInvitationsOfWorkspaceAsync(string workspaceId) =>
        Invitations(i => i.WorkspaceId == workspaceId && i.Status == Windlet.Contracts.Model.Platform.Invitation.Pending);

    public Task<(bool Success, IReadOnlyList<Invitation> Invitations)> TryGetInvitationsForEmailAsync(string email) =>
        Invitations(i => i.Email == email && i.Status == Windlet.Contracts.Model.Platform.Invitation.Pending);

    public async Task<(bool Success, int Count)> TryCountInvitationsByAsync(string workspaceId, string personId, DateTime since)
    {
        var (read, sent) = await Invitations(i => i.WorkspaceId == workspaceId && i.InvitedBy == personId && i.CreatedAt >= since);
        return (read, sent.Count);
    }

    private int UnansweredOf(string account) => _messages.Where(m => m.Account == account).Reverse().TakeWhile(m => m.Author == SupportAuthors.User).Count();

    public Task<(bool Success, SupportMessage? Message)> TryGetSupportMessageAsync(string tenantId, string messageId)
    {
        if (!Readable) return Task.FromResult((false, (SupportMessage?)null));
        lock (_gate) return Task.FromResult((true, _messages.FirstOrDefault(m => m.Account == tenantId && m.Id == messageId)));
    }

    private SupportThread? ThreadOf(string account)
    {
        var all = _messages.Where(m => m.Account == account).ToList();
        if (all.Count == 0) return null;
        var waiting = all.AsEnumerable().Reverse().TakeWhile(m => m.Author == SupportAuthors.User).ToList();
        return new SupportThread(account, all[^1].Author, all[^1].At, waiting.Count > 0 ? waiting[^1].At : null, all[^1].Message, all[^1].Page, all.Count, waiting.Count, _accounts.GetValueOrDefault(account)?.ClosedAt);
    }

    public Task<(bool Success, SupportThread? Thread)> TryGetSupportThreadAsync(string tenantId)
    {
        if (!Readable) return Task.FromResult((false, (SupportThread?)null));
        lock (_gate) return Task.FromResult((true, ThreadOf(tenantId)));
    }

    public Task<(bool Success, IReadOnlyList<SupportMessage> Messages)> TryGetSupportMessagesAsync(string tenantId, int limit)
    {
        if (!Readable) return Task.FromResult((false, (IReadOnlyList<SupportMessage>)[]));
        lock (_gate) return Task.FromResult((true, (IReadOnlyList<SupportMessage>)_messages.Where(m => m.Account == tenantId).TakeLast(limit).ToList()));
    }

    public Task<(bool Success, IReadOnlyList<SupportThread> Threads, long Waiting)> TryGetOpenSupportThreadsAsync(int limit)
    {
        if (!Readable) return Task.FromResult((false, (IReadOnlyList<SupportThread>)[], 0L));
        lock (_gate)
        {
            var open = _messages.Select(m => m.Account).Distinct().Select(ThreadOf).OfType<SupportThread>().Where(t => t.WaitingSince is not null && t.ClosedAt is null).OrderBy(t => t.WaitingSince).ToList();
            return Task.FromResult((true, (IReadOnlyList<SupportThread>)open.Take(limit).ToList(), (long)open.Count));
        }
    }

    public Task<(bool Success, IReadOnlyList<SupportMessage> Messages)> TryGetFeedbacksAsync(string? account, int limit)
    {
        if (!Readable) return Task.FromResult((false, (IReadOnlyList<SupportMessage>)[]));
        lock (_gate) return Task.FromResult((true, (IReadOnlyList<SupportMessage>)_messages.Where(m => m.Author == SupportAuthors.User && (account is null || m.Account == account)).Reverse().Take(limit).ToList()));
    }

    public Task<(bool Success, IReadOnlyList<SupportMessage> Replies)> TryGetUnsentSupportRepliesAsync(DateTime since, int limit)
    {
        if (!Readable) return Task.FromResult((false, (IReadOnlyList<SupportMessage>)[]));
        lock (_gate) return Task.FromResult((true, (IReadOnlyList<SupportMessage>)_messages.Where(m => m.Email == SupportEmailStates.Pending && m.At >= since).Take(limit).ToList()));
    }

    public async Task<(bool Success, IReadOnlyList<Invitation> Invitations)> TryGetUnsentInvitationsAsync(DateTime now, int limit)
    {
        var (read, unsent) = await Invitations(i => i.IsWaiting(now) && i.EmailedAt is null && i.EmailError is null);
        return (read, unsent.OrderBy(i => i.CreatedAt).Take(limit).ToList());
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

    public void HoldModelKey(string tenant, ModelProviderKey key) { lock (_gate) _modelKeys[(tenant, key.Provider)] = key; }

    public void HoldPlatformSetting(string name, string value) { lock (_gate) _settings[name] = new PlatformSetting { Name = name, Value = value }; }

    public Task<(bool Success, IReadOnlyList<SavedTemplate> Templates)> TryGetTemplatesAsync(string tenantId)
    {
        if (!Readable) return Task.FromResult((false, (IReadOnlyList<SavedTemplate>)[]));
        lock (_gate) return Task.FromResult((true, (IReadOnlyList<SavedTemplate>)_templates.Where(t => t.Key.Tenant == tenantId).Select(t => t.Value).ToList()));
    }

    public Task<(bool Success, IReadOnlyList<ModelProviderKey> Keys)> TryGetModelProviderKeysAsync(string tenantId)
    {
        if (!Readable) return Task.FromResult((false, (IReadOnlyList<ModelProviderKey>)[]));
        lock (_gate) return Task.FromResult((true, (IReadOnlyList<ModelProviderKey>)_modelKeys.Where(k => k.Key.Tenant == tenantId).Select(k => k.Value).ToList()));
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
        Id = a.Id, Email = a.Email, CreatedAt = a.CreatedAt, ClosedAt = a.ClosedAt, KeyHash = a.KeyHash, KeyLabel = a.KeyLabel, KeyCreatedAt = a.KeyCreatedAt, ApiKeys = [.. a.ApiKeys],
        ChangedAt = a.ChangedAt, Kind = a.Kind, Name = a.Name, OwnerId = a.OwnerId, Directory = a.Directory, Billing = a.Billing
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
