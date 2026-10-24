using System.Text.Json.Nodes;
using CloudEventData;
using Windlet.Contracts;
using Windlet.Contracts.Model.Platform;
using Windlet.Services;
using Windlet.Services.Platform;

namespace Windlet.Tests;

/// <summary>
/// Windlet.Accounting and the store Windlet.Synchroniser folds its facts into, as one fake behind the two seams the API sends and
/// reads through (<see cref="ICommandBus"/>, <see cref="IAccountStore"/>). A command is applied as the component applies it,
/// silently refused where it refuses, and shows in the store at once, unless <see cref="Applies"/> is off, when nothing sent
/// ever shows. Every envelope is checked as the component's own: source accounting, the schema's dataschema, a time, and only
/// the fields the component's schema declares.
/// </summary>
public sealed class FakeAccounting : ICommandBus, IAccountStore
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Account> _accounts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Registration> _registrations = new(StringComparer.Ordinal);
    private readonly List<CloudEventRequest> _sent = [];

    /// <summary>Off: the component takes the command and nothing ever shows in the store (a component down, a fold stuck).</summary>
    public bool Applies { get; set; } = true;

    public IReadOnlyList<CloudEventRequest> Sent { get { lock (_gate) return _sent.ToList(); } }

    public Account? Account(string id) { lock (_gate) return _accounts.TryGetValue(id, out var a) ? Copy(a) : null; }

    public Registration? Registration(string id) { lock (_gate) return _registrations.TryGetValue(id, out var r) ? Copy(r) : null; }

    /// <summary>Closes an account, as an administrator's close-account would.</summary>
    public void Close(string id) { lock (_gate) { var a = _accounts[id]; a.ClosedAt = DateTime.UtcNow; a.KeyHash = null; } }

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
        Assert.That(data.Select(p => p.Key), Is.SubsetOf(AccountingCommands.Fields[schema!]), $"{schema} carries only what its schema declares");
        lock (_gate)
        {
            _sent.Add(request);
            if (!Applies) return Task.CompletedTask;
            var now = DateTime.UtcNow;
            switch (schema)
            {
                case "onboard-individual":
                    if (!_accounts.ContainsKey(Text(data, "UserId")!))
                        _accounts[Text(data, "UserId")!] = new Account { Id = Text(data, "UserId")!, Email = Text(data, "Email"), CreatedAt = now };
                    break;
                case "generate-api-key":
                    if (_accounts.TryGetValue(Text(data, "TenantId")!, out var keyed) && keyed.ClosedAt is null)
                    {
                        keyed.KeyHash = Text(data, "Hash");
                        keyed.KeyLabel = Text(data, "Label") ?? string.Empty;
                        keyed.KeyCreatedAt = now;
                    }
                    break;
                case "revoke-api-key":
                    if (_accounts.TryGetValue(Text(data, "TenantId")!, out var revoked))
                    {
                        revoked.KeyHash = null;
                        revoked.KeyLabel = string.Empty;
                        revoked.KeyCreatedAt = null;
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
                case "claim-registration":
                    if (_registrations.TryGetValue(Text(data, "CorrelationId")!, out var claimed)
                        && claimed.EffectiveStatus(now) == RegistrationStatus.Approved
                        && _accounts.TryGetValue(Text(data, "TenantId")!, out var holder) && holder.ClosedAt is null)
                    {
                        claimed.Status = RegistrationStatus.Claimed;
                        claimed.ClaimedAt = now;
                        holder.KeyHash = Text(data, "KeyHash");
                        holder.KeyLabel = Text(data, "KeyLabel") ?? string.Empty;
                        holder.KeyCreatedAt = now;
                    }
                    break;
            }
        }
        return Task.CompletedTask;
    }

    public Task<(bool Success, Account? Account)> TryGetAccountAsync(string tenantId) => Task.FromResult((true, Account(tenantId)));

    public Task<(bool Success, string? TenantId)> TryFindTenantByApiKeyHashAsync(string apiKeyHash)
    {
        lock (_gate) return Task.FromResult((true, _accounts.Values.FirstOrDefault(a => a.OpensWith(apiKeyHash))?.Id));
    }

    public Task<(bool Success, Registration? Registration)> TryGetRegistrationAsync(string registrationId) => Task.FromResult((true, Registration(registrationId)));

    public Task<(bool Success, Registration? Registration)> TryGetPendingRegistrationByUserCodeAsync(string normalizedUserCode)
    {
        var now = DateTime.UtcNow;
        lock (_gate)
            return Task.FromResult((true, _registrations.Values
                .Where(r => r.EffectiveStatus(now) == RegistrationStatus.Pending && r.UserCode == normalizedUserCode)
                .Select(Copy).FirstOrDefault()));
    }

    private static Account Copy(Account a) => new()
    {
        Id = a.Id, Email = a.Email, CreatedAt = a.CreatedAt, ClosedAt = a.ClosedAt, KeyHash = a.KeyHash, KeyLabel = a.KeyLabel, KeyCreatedAt = a.KeyCreatedAt
    };

    private static Registration Copy(Registration r) => new()
    {
        Id = r.Id, Status = r.Status, UserCode = r.UserCode, AgentLabel = r.AgentLabel, Connection = r.Connection, CredentialLifetime = r.CredentialLifetime,
        CreatedAt = r.CreatedAt, ExpiresAt = r.ExpiresAt, TenantId = r.TenantId, ApprovedAt = r.ApprovedAt, DeniedAt = r.DeniedAt, ClaimedAt = r.ClaimedAt
    };

    private static string? Text(JsonObject o, string name) => o[name] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;
}
