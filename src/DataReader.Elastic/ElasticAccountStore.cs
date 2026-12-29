using Elastic.Clients.Elasticsearch;
using Elastic.Clients.Elasticsearch.QueryDsl;
using Elastic.Transport;
using Microsoft.Extensions.Logging;
using Windlet.Contracts;
using Windlet.Contracts.Model;
using Windlet.Contracts.Model.Platform;

namespace Windlet.DataReader.Elastic;

/// <summary>
/// The accounts, the registrations and the administrators in the index Windlet.Synchroniser keeps (its README, "What Windlet.Api's data reader
/// queries"): ONE index every account shares, each document stored under <c>{partition}:{id}</c>, an account in its own
/// partition, a registration in the platform's. A GET checks the document's type after the fetch; a search filters on
/// <c>docType.keyword</c> (and <c>partition.keyword</c> where it is held to one). A registration id is a secret until claimed:
/// no log line names one.
/// </summary>
public sealed class ElasticAccountStore(AppSettings settings, ILogger<ElasticAccountStore> logger) : IAccountStore
{
    private ElasticsearchClient? _client;
    private ElasticsearchClient Client => _client ??= Create(settings);

    /// <summary>Over a client the caller made: the tests' over a fake Elasticsearch.</summary>
    internal ElasticAccountStore(AppSettings settings, ILogger<ElasticAccountStore> logger, ElasticsearchClient client) : this(settings, logger) => _client = client;

    private string Index => settings.PlatformElasticSearchIndex;

    /// <summary>The telemetry store's client: its own link and user, or the read models' store's while it has none of its own.</summary>
    internal static ElasticsearchClient CreateTelemetry(AppSettings settings)
    {
        if (string.IsNullOrWhiteSpace(settings.TelemetryElastic_Link)) return Create(settings);
        var config = new ElasticsearchClientSettings(new Uri(settings.TelemetryElastic_Link))
            .ServerCertificateValidationCallback((_, _, _, _) => true);
        if (!string.IsNullOrEmpty(settings.TelemetryElasticUsername))
            config = config.Authentication(new BasicAuthentication(settings.TelemetryElasticUsername, settings.TelemetryElasticPassword));
        return new ElasticsearchClient(config);
    }

    /// <summary>The cluster's Elasticsearch presents a private CA; the Synchroniser accepts it the same way.</summary>
    internal static ElasticsearchClient Create(AppSettings settings)
    {
        if (string.IsNullOrWhiteSpace(settings.ElasticSearch_Link))
            throw new InvalidOperationException("ElasticSearch_Link is not set: the accounts cannot be read.");
        var config = new ElasticsearchClientSettings(new Uri(settings.ElasticSearch_Link))
            .ServerCertificateValidationCallback((_, _, _, _) => true);
        if (!string.IsNullOrEmpty(settings.ElasticSearchUsername))
            config = config.Authentication(new BasicAuthentication(settings.ElasticSearchUsername, settings.ElasticSearchPassword));
        return new ElasticsearchClient(config);
    }

    public async Task<(bool Success, Account? Account)> TryGetAccountAsync(string tenantId)
    {
        var (read, doc) = await GetAsync($"{tenantId}:{tenantId}", DocTypes.Account, "account");
        return (read, doc is null ? null : ToAccount(doc));
    }

    public async Task<(bool Success, string? TenantId)> TryFindTenantByApiKeyHashAsync(string apiKeyHash)
    {
        try
        {
            var response = await Client.SearchAsync<PlatformDocument>(s => s
                .Indices(Index)
                .IgnoreUnavailable(true)
                .Size(2)
                .Query(q => q.Bool(b => b
                    .Filter(
                        f => f.Term(t => t.Field("docType.keyword").Value(DocTypes.Account)),
                        f => f.Bool(k => k.MinimumShouldMatch(1).Should(
                            s => s.Term(t => t.Field("keyHash.keyword").Value(apiKeyHash)),
                            s => s.Term(t => t.Field("keyHashes.keyword").Value(apiKeyHash)))))
                    .MustNot(m => m.Exists(e => e.Field("closedAt"))))));
            if (!response.IsValidResponse)
            {
                if (response.ApiCallDetails?.HttpStatusCode == 404) return (true, null);
                logger.LogError("The key lookup failed: {Status}", response.ApiCallDetails?.HttpStatusCode);
                return (false, null);
            }
            var tenants = response.Hits.Select(h => h.Source?.Partition ?? h.Source?.Id).OfType<string>().Where(t => t.Length > 0).Distinct().ToList();
            if (tenants.Count != 1) return (true, null);
            // The search lags a refresh behind the GET: confirmed the way authentication confirms a key, on the account itself.
            var (read, account) = await TryGetAccountAsync(tenants[0]);
            if (!read) return (false, null);
            return (true, account is not null && account.OpensWith(apiKeyHash) ? tenants[0] : null);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The key lookup failed");
            return (false, null);
        }
    }

    public async Task<(bool Success, Registration? Registration)> TryGetRegistrationAsync(string registrationId)
    {
        var (read, doc) = await GetAsync($"{settings.PlatformTenantId}:{registrationId}", DocTypes.Registration, "registration");
        return (read, doc is null ? null : ToRegistration(doc));
    }

    public async Task<(bool Success, Registration? Registration)> TryGetPendingRegistrationByUserCodeAsync(string normalizedUserCode)
    {
        try
        {
            // Accounting keeps the code normalised; the formatted spelling is asked too, so a fold that kept it as shown still matches.
            var codes = new FieldValue[] { normalizedUserCode, normalizedUserCode.Length == 8 ? $"{normalizedUserCode[..4]}-{normalizedUserCode[4..]}" : normalizedUserCode };
            var response = await Client.SearchAsync<PlatformDocument>(s => s
                .Indices(Index)
                .IgnoreUnavailable(true)
                .Size(5)
                .Query(q => q.Bool(b => b.Filter(
                    f => f.Term(t => t.Field("partition.keyword").Value(settings.PlatformTenantId)),
                    f => f.Term(t => t.Field("docType.keyword").Value(DocTypes.Registration)),
                    f => f.Term(t => t.Field("status.keyword").Value(RegistrationStatus.Pending)),
                    f => f.Terms(t => t.Field("userCode.keyword").Terms(new TermsQueryField(codes)))))));
            if (!response.IsValidResponse)
            {
                if (response.ApiCallDetails?.HttpStatusCode == 404) return (true, null);
                logger.LogError("The registration lookup by code failed: {Status}", response.ApiCallDetails?.HttpStatusCode);
                return (false, null);
            }
            var now = DateTime.UtcNow;
            return (true, response.Hits.Select(h => h.Source).OfType<PlatformDocument>().Select(ToRegistration)
                .FirstOrDefault(r => r.EffectiveStatus(now) == RegistrationStatus.Pending));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The registration lookup by code failed");
            return (false, null);
        }
    }

    // ── the admin lane: in the platform's partition, an admin registration under its id, an administrator under theirs ──

    public async Task<(bool Success, AdminRegistration? Registration)> TryGetAdminRegistrationAsync(string registrationId)
    {
        var (read, doc) = await GetAsync($"{settings.PlatformTenantId}:{registrationId}", DocTypes.AdminRegistration, "admin registration");
        return (read, doc is null ? null : ToAdminRegistration(doc));
    }

    public async Task<(bool Success, AdminRegistration? Registration)> TryGetPendingAdminRegistrationByUserCodeAsync(string normalizedUserCode)
    {
        // Both spellings, as a person's registration is looked up.
        var codes = new FieldValue[] { normalizedUserCode, normalizedUserCode.Length == 8 ? $"{normalizedUserCode[..4]}-{normalizedUserCode[4..]}" : normalizedUserCode };
        var (read, docs) = await SearchPlatformAsync(DocTypes.AdminRegistration, "the admin registration lookup by code", 5,
            f => f.Term(t => t.Field("status.keyword").Value(RegistrationStatus.Pending)),
            f => f.Terms(t => t.Field("userCode.keyword").Terms(new TermsQueryField(codes))));
        if (!read) return (false, null);
        var now = DateTime.UtcNow;
        return (true, docs.Select(ToAdminRegistration).FirstOrDefault(r => r.EffectiveStatus(now) == RegistrationStatus.Pending));
    }

    public async Task<(bool Success, Administrator? Administrator)> TryFindAdministratorByKeyHashAsync(string keyHash)
    {
        var (read, docs) = await SearchPlatformAsync(DocTypes.Administrator, "the admin key lookup", 2,
            f => f.Term(t => t.Field("keyHash.keyword").Value(keyHash)));
        if (!read) return (false, null);
        var ids = docs.Select(d => d.Id).Where(i => i.Length > 0).Distinct().ToList();
        if (ids.Count != 1) return (true, null);
        // The search lags a refresh behind the GET: confirmed on the administrator itself, as an account's key is.
        var (got, doc) = await GetAsync($"{settings.PlatformTenantId}:{ids[0]}", DocTypes.Administrator, "administrator");
        if (!got) return (false, null);
        var administrator = doc is null ? null : ToAdministrator(doc);
        return (true, administrator is not null && administrator.OpensWith(keyHash) ? administrator : null);
    }

    public async Task<(bool Success, IReadOnlyList<Administrator> Administrators)> TryGetAdministratorsAsync()
    {
        // Only those holding a key: a revoked administrator keeps their document, and must not take a place among the 200.
        var (read, docs) = await SearchPlatformAsync(DocTypes.Administrator, "the administrators' read", 200,
            f => f.Exists(e => e.Field("keyHash.keyword")));
        return (read, read ? docs.Select(ToAdministrator).ToList() : []);
    }

    public async Task<(bool Success, IReadOnlyList<PlatformSetting> Settings)> TryGetPlatformSettingsAsync()
    {
        var (read, docs) = await SearchPlatformAsync(DocTypes.PlatformSetting, "the platform settings' read", 200);
        return (read, read ? docs.Where(d => d.SettingValue is { Length: > 0 }).Select(ToPlatformSetting).ToList() : []);
    }

    public async Task<(bool Success, IReadOnlyList<PlatformSetting> Settings)> TryGetTenantSettingsAsync(string tenantId)
    {
        var (read, docs) = await SearchPartitionAsync(tenantId, DocTypes.TenantSetting, "the account settings' read", 200);
        return (read, read ? docs.Where(d => d.SettingValue is { Length: > 0 } && d.Name is { Length: > 0 }).Select(ToPlatformSetting).ToList() : []);
    }

    public async Task<(bool Success, IReadOnlyList<SavedTemplate> Templates)> TryGetTemplatesAsync(string tenantId)
    {
        var (read, docs) = await SearchPartitionAsync(tenantId, DocTypes.Template, "the account's templates", 200);
        return (read, read
            ? docs.Where(d => d.Name is { Length: > 0 } && d.TemplateJson is { Length: > 0 })
                .Select(d => new SavedTemplate { Name = d.Name!, Json = d.TemplateJson!, SavedAt = d.Applies }).ToList()
            : []);
    }

    public async Task<(bool Success, IReadOnlyList<ModelProviderKey> Keys)> TryGetModelProviderKeysAsync(string tenantId)
    {
        var (read, docs) = await SearchPartitionAsync(tenantId, DocTypes.ModelKey, "the account's model keys", 20);
        return (read, read
            ? docs.Where(d => d.Name is { Length: > 0 } && d.ModelKeyCiphertext is { Length: > 0 })
                .Select(d => new ModelProviderKey { Provider = d.Name!, Ciphertext = d.ModelKeyCiphertext!, Hint = d.ModelKeyHint ?? string.Empty, SetAt = d.Applies }).ToList()
            : []);
    }

    public async Task<(bool Success, WorkspaceMember? Member)> TryGetMemberAsync(string workspaceId, string personId)
    {
        var (read, doc) = await GetAsync($"{workspaceId}:member:{personId}", DocTypes.Member, "member");
        return (read, doc is null ? null : ToMember(doc));
    }

    public async Task<(bool Success, IReadOnlyList<WorkspaceMember> Members)> TryGetMembersAsync(string workspaceId)
    {
        var (read, docs) = await SearchPartitionAsync(workspaceId, DocTypes.Member, "the workspace's people", 200);
        return (read, read ? docs.Select(ToMember).ToList() : []);
    }

    public async Task<(bool Success, IReadOnlyList<WorkspaceMember> Memberships)> TryGetMembershipsAsync(string personId)
    {
        var (read, docs) = await SearchPartitionAsync(personId, DocTypes.Membership, "the person's workspaces", 200);
        return (read, read ? docs.Select(ToMember).ToList() : []);
    }

    public async Task<(bool Success, string? WorkspaceId)> TryGetDirectoryWorkspaceAsync(string provider, string directory)
    {
        var (read, doc) = await GetAsync($"{settings.PlatformTenantId}:directory:{provider}:{directory}", DocTypes.Directory, "directory");
        return (read, doc?.WorkspaceId);
    }

    public async Task<(bool Success, IReadOnlyList<string> Providers)> TryGetConnectedProvidersAsync()
    {
        var (read, docs) = await SearchPlatformAsync(DocTypes.Directory, "the connected directories", 200);
        return (read, docs.Select(d => d.Id.Split(':')).Where(id => id.Length > 2).Select(id => id[1]).Distinct().ToList());
    }

    public async Task<(bool Success, string? AccountId)> TryGetIdentityAccountAsync(string provider, string directory, string subject)
    {
        var digest = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{provider}|{directory}|{subject}")));
        var (read, doc) = await GetAsync($"{settings.PlatformTenantId}:identity:{digest}", DocTypes.Identity, "identity");
        return (read, doc?.MemberId);
    }

    public async Task<(bool Success, RemovedMember? Removed)> TryGetRemovedMemberAsync(string workspaceId, string personId)
    {
        var (read, doc) = await GetAsync($"{workspaceId}:removed-member:{personId}", DocTypes.RemovedMember, "removed member");
        return (read, doc is null ? null : new RemovedMember(doc.Email, doc.CreatedAt ?? DateTime.MaxValue));
    }

    public async Task<(bool Success, Invitation? Invitation)> TryGetInvitationAsync(string invitationId)
    {
        var (read, doc) = await GetAsync($"{settings.PlatformTenantId}:{invitationId}", DocTypes.Invitation, "invitation");
        return (read, doc is null ? null : ToInvitation(doc));
    }

    public async Task<(bool Success, IReadOnlyList<Invitation> Invitations)> TryGetPendingInvitationsOfWorkspaceAsync(string workspaceId)
    {
        var (read, docs) = await SearchPlatformAsync(DocTypes.Invitation, "the workspace's invitations", 200,
            f => f.Term(t => t.Field("workspaceId.keyword").Value(workspaceId)),
            f => f.Term(t => t.Field("status.keyword").Value(Invitation.Pending)),
            f => f.Range(r => r.Date(d => d.Field("expiresAt").Gt(DateMath.Now))));
        return (read, read ? docs.Select(ToInvitation).ToList() : []);
    }

    public async Task<(bool Success, IReadOnlyList<Invitation> Invitations)> TryGetInvitationsForEmailAsync(string email)
    {
        var (read, docs) = await SearchPlatformAsync(DocTypes.Invitation, "the invitations for an address", 200,
            f => f.Term(t => t.Field("email.keyword").Value(email)),
            f => f.Term(t => t.Field("status.keyword").Value(Invitation.Pending)),
            f => f.Range(r => r.Date(d => d.Field("expiresAt").Gt(DateMath.Now))));
        return (read, read ? docs.Select(ToInvitation).ToList() : []);
    }

    public async Task<(bool Success, int Count)> TryCountInvitationsByAsync(string workspaceId, string personId, DateTime since)
    {
        var (read, docs) = await SearchPlatformAsync(DocTypes.Invitation, "the invitations a person sent", 200,
            f => f.Term(t => t.Field("workspaceId.keyword").Value(workspaceId)),
            f => f.Term(t => t.Field("invitedBy.keyword").Value(personId)),
            f => f.Range(r => r.Date(d => d.Field("createdAt").Gte(since))));
        return (read, docs.Count);
    }

    public async Task<(bool Success, IReadOnlyList<Invitation> Invitations)> TryGetUnsentInvitationsAsync(DateTime now, int limit)
    {
        try
        {
            var response = await Client.SearchAsync<PlatformDocument>(s => s
                .Indices(Index)
                .IgnoreUnavailable(true)
                .Size(limit)
                .Query(q => q.Bool(b => b
                    .Filter(
                        f => f.Term(t => t.Field("partition.keyword").Value(settings.PlatformTenantId)),
                        f => f.Term(t => t.Field("docType.keyword").Value(DocTypes.Invitation)),
                        f => f.Term(t => t.Field("status.keyword").Value(Invitation.Pending)),
                        f => f.Range(r => r.Date(d => d.Field("expiresAt").Gt(now))))
                    .MustNot(m => m.Exists(e => e.Field("emailedAt")), m => m.Exists(e => e.Field("emailError")))))
                .Sort(so => so.Field("createdAt", f => f.Order(SortOrder.Asc).UnmappedType(global::Elastic.Clients.Elasticsearch.Mapping.FieldType.Date))));
            if (!response.IsValidResponse)
            {
                if (response.ApiCallDetails?.HttpStatusCode == 404) return (true, []);
                logger.LogError("The unsent invitations' read failed: {Status}", response.ApiCallDetails?.HttpStatusCode);
                return (false, []);
            }
            return (true, response.Hits.Select(h => h.Source).OfType<PlatformDocument>().Select(ToInvitation).ToList());
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The unsent invitations' read failed");
            return (false, []);
        }
    }

    public async Task<(bool Success, AccountCash? Cash)> TryGetCashAsync(string tenantId)
    {
        var (read, doc) = await GetAsync($"{tenantId}:cash", DocTypes.Cash, "cash");
        return (read, doc is null ? null : new AccountCash(doc.CashBalance ?? 0, doc.Applies is { } at ? DateTime.SpecifyKind(at, DateTimeKind.Utc) : null, doc.CashCustomerRef));
    }

    public async Task<(bool Success, CashFact? Fact)> TryGetCashFactAsync(string tenantId, string type, string reference)
    {
        var (read, doc) = await GetAsync($"{tenantId}:cash:{type}:{reference}", DocTypes.CashFact, "cash fact");
        return (read, doc is null ? null : ToCashFact(doc));
    }

    public async Task<(bool Success, IReadOnlyList<CashFact> Facts)> TryGetCashHistoryAsync(string tenantId, DateTime? from, DateTime? to, string? after, int limit)
    {
        try
        {
            var filters = new List<Action<QueryDescriptor<PlatformDocument>>>
            {
                f => f.Term(t => t.Field("partition.keyword").Value(tenantId)),
                f => f.Term(t => t.Field("docType.keyword").Value(DocTypes.CashFact))
            };
            if (from is { } earliest) filters.Add(f => f.Range(r => r.Date(d => d.Field("applies").Gte(earliest))));
            if (to is { } latest) filters.Add(f => f.Range(r => r.Date(d => d.Field("applies").Lte(latest))));
            if (after is not null) filters.Add(f => f.Range(r => r.Term(t => t.Field("cashKey.keyword").Lt(after))));
            var response = await Client.SearchAsync<PlatformDocument>(s => s
                .Indices(Index)
                .IgnoreUnavailable(true)
                .Size(limit)
                .Query(q => q.Bool(b => b.Filter(filters.ToArray())))
                .Sort(so => so.Field("cashKey.keyword", f => f.Order(SortOrder.Desc).UnmappedType(global::Elastic.Clients.Elasticsearch.Mapping.FieldType.Keyword))));
            if (!response.IsValidResponse)
            {
                if (response.ApiCallDetails?.HttpStatusCode == 404) return (true, []);
                logger.LogError("The cash history's read failed: {Status}", response.ApiCallDetails?.HttpStatusCode);
                return (false, []);
            }
            return (true, response.Hits.Select(h => h.Source).OfType<PlatformDocument>().Select(ToCashFact).ToList());
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The cash history's read failed");
            return (false, []);
        }
    }

    public async Task<(bool Success, IReadOnlyList<CashFact> Facts)> TryGetCashTakenBackAsync(string tenantId, string paymentRef)
    {
        try
        {
            var response = await Client.SearchAsync<PlatformDocument>(s => s
                .Indices(Index)
                .Size(1000)
                .Query(q => q.Bool(b => b.Filter(
                    f => f.Term(t => t.Field("partition.keyword").Value(tenantId)),
                    f => f.Term(t => t.Field("docType.keyword").Value(DocTypes.CashFact)),
                    f => f.Term(t => t.Field("cashFactType.keyword").Value(CashFactTypes.TakenBack)),
                    f => f.Term(t => t.Field("cashPaymentRef.keyword").Value(paymentRef))))));
            if (!response.IsValidResponse)
            {
                if (response.ApiCallDetails?.HttpStatusCode == 404) return (true, []);
                logger.LogError("The cash taken back's read failed: {Status}", response.ApiCallDetails?.HttpStatusCode);
                return (false, []);
            }
            return (true, response.Hits.Select(h => h.Source).OfType<PlatformDocument>().Select(ToCashFact).ToList());
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The cash taken back's read failed");
            return (false, []);
        }
    }

    public async Task<(bool Success, SupportMessage? Message)> TryGetSupportMessageAsync(string tenantId, string messageId)
    {
        var (read, doc) = await GetAsync($"{tenantId}:{messageId}", DocTypes.Feedback, "support message");
        if (read && doc is null) (read, doc) = await GetAsync($"{tenantId}:{messageId}", DocTypes.SupportReply, "support message");
        return (read, doc is null ? null : ToSupportMessage(doc));
    }

    public async Task<(bool Success, SupportThread? Thread)> TryGetSupportThreadAsync(string tenantId)
    {
        var (read, doc) = await GetAsync($"{tenantId}:support-thread", DocTypes.SupportThread, "support thread");
        return (read, doc is null ? null : ToSupportThread(doc));
    }

    public async Task<(bool Success, IReadOnlyList<SupportMessage> Messages)> TryGetSupportMessagesAsync(string tenantId, int limit)
    {
        var (read, docs, _) = await SearchSupportAsync("support thread", limit, b => b.Filter(
            f => f.Term(t => t.Field("partition.keyword").Value(tenantId)),
            f => f.Terms(t => t.Field("docType.keyword").Terms(new TermsQueryField([DocTypes.Feedback, DocTypes.SupportReply])))),
            "createdAt", SortOrder.Desc, global::Elastic.Clients.Elasticsearch.Mapping.FieldType.Date);
        return (read, docs.Select(ToSupportMessage).Reverse().ToList());
    }

    public async Task<(bool Success, IReadOnlyList<SupportThread> Threads, long Waiting)> TryGetOpenSupportThreadsAsync(int limit)
    {
        // The key is text, as a cash fact's: an index keeps the mapping it was created with, so a date field added since is no date there, and one sorted by would refuse.
        var (read, docs, total) = await SearchSupportAsync("open support threads", limit, b => b
            .Filter(
                f => f.Term(t => t.Field("docType.keyword").Value(DocTypes.SupportThread)),
                f => f.Exists(e => e.Field("supportWaitingKey")))
            .MustNot(m => m.Exists(e => e.Field("closedAt"))),
            "supportWaitingKey.keyword", SortOrder.Asc, global::Elastic.Clients.Elasticsearch.Mapping.FieldType.Keyword);
        return (read, docs.Select(ToSupportThread).ToList(), total);
    }

    public async Task<(bool Success, IReadOnlyList<SupportMessage> Messages)> TryGetFeedbacksAsync(string? account, int limit)
    {
        var filters = new List<Action<QueryDescriptor<PlatformDocument>>> { f => f.Term(t => t.Field("docType.keyword").Value(DocTypes.Feedback)) };
        if (account is not null) filters.Add(f => f.Term(t => t.Field("partition.keyword").Value(account)));
        var (read, docs, _) = await SearchSupportAsync("feedbacks", limit, b => b.Filter(filters.ToArray()), "createdAt", SortOrder.Desc, global::Elastic.Clients.Elasticsearch.Mapping.FieldType.Date);
        return (read, docs.Select(ToSupportMessage).ToList());
    }

    public async Task<(bool Success, IReadOnlyList<SupportMessage> Replies)> TryGetUnsentSupportRepliesAsync(DateTime since, int limit)
    {
        var (read, docs, _) = await SearchSupportAsync("unsent support replies", limit, b => b.Filter(
            f => f.Term(t => t.Field("docType.keyword").Value(DocTypes.SupportReply)),
            f => f.Term(t => t.Field("supportEmail.keyword").Value(SupportEmailStates.Pending)),
            f => f.Range(r => r.Date(d => d.Field("createdAt").Gte(since)))),
            "createdAt", SortOrder.Asc, global::Elastic.Clients.Elasticsearch.Mapping.FieldType.Date);
        return (read, docs.Select(ToSupportMessage).ToList());
    }

    private async Task<(bool Success, IReadOnlyList<PlatformDocument> Docs, long Total)> SearchSupportAsync(string what, int limit, Action<BoolQueryDescriptor<PlatformDocument>> query, string sortBy, SortOrder order, global::Elastic.Clients.Elasticsearch.Mapping.FieldType unmapped)
    {
        try
        {
            var response = await Client.SearchAsync<PlatformDocument>(s => s
                .Indices(Index)
                .IgnoreUnavailable(true)
                .Size(limit)
                .TrackTotalHits(new global::Elastic.Clients.Elasticsearch.Core.Search.TrackHits(true))
                .Query(q => q.Bool(query))
                .Sort(so => so.Field(sortBy, f => f.Order(order).UnmappedType(unmapped))));
            if (!response.IsValidResponse)
            {
                if (response.ApiCallDetails?.HttpStatusCode == 404) return (true, [], 0);
                logger.LogError("The {What} read failed: {Status}", what, response.ApiCallDetails?.HttpStatusCode);
                return (false, [], 0);
            }
            return (true, response.Hits.Select(h => h.Source).OfType<PlatformDocument>().ToList(), response.Total);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The {What} read failed", what);
            return (false, [], 0);
        }
    }

    private static SupportMessage ToSupportMessage(PlatformDocument d) => new(
        d.Id, d.TenantId ?? d.Partition ?? string.Empty, d.DocType == DocTypes.Feedback ? SupportAuthors.User : SupportAuthors.Support, d.Message ?? string.Empty, d.Page,
        string.IsNullOrEmpty(d.ContextJson) ? null : System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(d.ContextJson),
        string.IsNullOrEmpty(d.TrailJson) ? null : System.Text.Json.JsonSerializer.Deserialize<List<string>>(d.TrailJson),
        DateTime.SpecifyKind(d.CreatedAt ?? d.Applies ?? default, DateTimeKind.Utc), d.SenderId, d.SenderKind, d.SupportEmail);

    private static SupportThread ToSupportThread(PlatformDocument d) => new(
        d.TenantId ?? d.Partition ?? string.Empty, d.SupportLastAuthor, Utc(d.SupportLastMessageAt), Utc(d.SupportWaitingSince), d.Message, d.Page, d.SupportMessages ?? 0, d.SupportUnanswered ?? 0, Utc(d.ClosedAt));

    private static DateTime? Utc(DateTime? at) => at is { } value ? DateTime.SpecifyKind(value, DateTimeKind.Utc) : null;

    private static CashFact ToCashFact(PlatformDocument d) => new(
        d.CashFactType ?? string.Empty, d.CashRef ?? string.Empty, d.CashAmount ?? 0, d.CashBalance ?? 0, d.Reason,
        DateTime.SpecifyKind(d.Applies ?? default, DateTimeKind.Utc), d.CashKey ?? string.Empty, d.CashPaymentRef, d.CashBoughtBy, d.SenderId, d.SenderKind);

    /// <summary>A search of one document type in the platform's partition. A missing index holds nothing; any other failure is the store's.</summary>
    private Task<(bool Success, IReadOnlyList<PlatformDocument> Docs)> SearchPlatformAsync(string docType, string what, int size,
        params Action<QueryDescriptor<PlatformDocument>>[] filters) =>
        SearchPartitionAsync(settings.PlatformTenantId, docType, what, size, filters);

    /// <summary>A search of one document type in one partition. A missing index holds nothing; any other failure is the store's.</summary>
    private async Task<(bool Success, IReadOnlyList<PlatformDocument> Docs)> SearchPartitionAsync(string partition, string docType, string what, int size,
        params Action<QueryDescriptor<PlatformDocument>>[] filters)
    {
        try
        {
            var all = new List<Action<QueryDescriptor<PlatformDocument>>>
            {
                f => f.Term(t => t.Field("partition.keyword").Value(partition)),
                f => f.Term(t => t.Field("docType.keyword").Value(docType))
            };
            all.AddRange(filters);
            var response = await Client.SearchAsync<PlatformDocument>(s => s
                .Indices(Index)
                .IgnoreUnavailable(true)
                .Size(size)
                .Query(q => q.Bool(b => b.Filter(all.ToArray()))));
            if (!response.IsValidResponse)
            {
                if (response.ApiCallDetails?.HttpStatusCode == 404) return (true, []);
                logger.LogError("{What} failed: {Status}", what, response.ApiCallDetails?.HttpStatusCode);
                return (false, []);
            }
            return (true, response.Hits.Select(h => h.Source).OfType<PlatformDocument>().ToList());
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "{What} failed", what);
            return (false, []);
        }
    }

    /// <summary>One document by its stored id, of the type asked for. A 404 (no document, no index) is the only honest not-found.</summary>
    private async Task<(bool Success, PlatformDocument? Doc)> GetAsync(string storedId, string docType, string what)
    {
        try
        {
            var response = await Client.GetAsync<PlatformDocument>(storedId, g => g.Index(Index));
            if (!response.IsValidResponse && response.ApiCallDetails?.HttpStatusCode != 404)
            {
                logger.LogError("The {What} read failed: {Status}", what, response.ApiCallDetails?.HttpStatusCode);
                return (false, null);
            }
            var doc = response.Found ? response.Source : null;
            return (true, doc is not null && doc.DocType == docType ? doc : null);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The {What} read failed", what);
            return (false, null);
        }
    }

    internal static Account ToAccount(PlatformDocument d) => new()
    {
        Id = d.Partition ?? d.Id,
        Email = d.Email,
        CreatedAt = d.CreatedAt ?? default,
        ClosedAt = d.ClosedAt,
        KeyHash = d.KeyHash is { Length: > 0 } ? d.KeyHash : null,
        KeyLabel = d.KeyLabel ?? string.Empty,
        KeyCreatedAt = d.KeyCreatedAt,
        ApiKeys = d.ApiKeysJson is { Length: > 0 } keys ? System.Text.Json.JsonSerializer.Deserialize<List<AgentKey>>(keys) ?? [] : [],
        ChangedAt = d.Applies,
        Kind = d.Kind is { Length: > 0 } kind ? kind : AccountKinds.Individual,
        Name = d.Name,
        OwnerId = d.OwnerId,
        Directory = d.DirectoryProvider is { Length: > 0 } provider && d.DirectoryId is { Length: > 0 } directory ? new WorkspaceDirectory(provider, directory, d.DirectoryConnectedAt) : null,
        Billing = d.LegalName is { Length: > 0 } legalName
            ? new BillingIdentity(legalName, d.RegistrationNumber, System.Text.Json.JsonSerializer.Deserialize<List<string>>(d.AddressLinesJson ?? "[]") ?? [], d.Country ?? string.Empty, d.BillingEmail ?? string.Empty, d.BillingSetAt is { } set ? DateTime.SpecifyKind(set, DateTimeKind.Utc) : null, d.BillingPostalCode, d.BillingState)
            : null
    };

    internal static WorkspaceMember ToMember(PlatformDocument d) => new()
    {
        WorkspaceId = d.WorkspaceId ?? string.Empty,
        MemberId = d.MemberId ?? string.Empty,
        Email = d.Email,
        Role = d.Role is WorkspaceRoles.Owner or WorkspaceRoles.Admin ? d.Role : WorkspaceRoles.Member,
        WorkspaceName = d.Name,
        JoinedAt = d.CreatedAt
    };

    internal static Invitation ToInvitation(PlatformDocument d) => new()
    {
        Id = d.Id,
        WorkspaceId = d.WorkspaceId ?? string.Empty,
        WorkspaceName = d.Name,
        Email = d.Email ?? string.Empty,
        InvitedBy = d.InvitedBy,
        InvitedByEmail = d.InvitedByEmail,
        Status = d.Status ?? Invitation.Pending,
        CreatedAt = d.CreatedAt,
        ExpiresAt = d.ExpiresAt,
        EmailedAt = d.EmailedAt,
        EmailError = d.EmailError
    };

    internal static AdminRegistration ToAdminRegistration(PlatformDocument d) => new()
    {
        Id = d.Id,
        Status = d.Status ?? RegistrationStatus.Pending,
        UserCode = d.UserCode ?? string.Empty,
        AgentLabel = d.AgentLabel ?? string.Empty,
        CreatedAt = d.CreatedAt ?? default,
        ExpiresAt = d.ExpiresAt ?? default,
        AdminId = d.AdminId,
        Email = d.Email,
        ApprovedAt = d.ApprovedAt,
        DeniedAt = d.DeniedAt,
        ClaimedAt = d.ClaimedAt
    };

    internal static PlatformSetting ToPlatformSetting(PlatformDocument d) => new()
    {
        Name = d.Name is { Length: > 0 } name ? name : d.Id,
        Value = d.SettingValue!,
        SenderId = d.SenderId,
        SenderKind = d.SenderKind,
        SetAt = d.Applies
    };

    internal static Administrator ToAdministrator(PlatformDocument d) => new()
    {
        Id = d.AdminId is { Length: > 0 } admin ? admin : d.Id,
        Email = d.Email,
        KeyHash = d.KeyHash is { Length: > 0 } ? d.KeyHash : null,
        KeyLabel = d.KeyLabel ?? string.Empty,
        KeyCreatedAt = d.KeyCreatedAt
    };

    internal static Registration ToRegistration(PlatformDocument d) => new()
    {
        Id = d.Id,
        Status = d.Status ?? RegistrationStatus.Pending,
        UserCode = d.UserCode ?? string.Empty,
        AgentLabel = d.AgentLabel ?? string.Empty,
        Connection = d.Connection is { Length: > 0 } ? d.Connection : null,
        CredentialLifetime = d.CredentialLifetime == "session" ? "session" : "durable",
        CreatedAt = d.CreatedAt ?? default,
        ExpiresAt = d.ExpiresAt ?? default,
        TenantId = d.TenantId,
        ApprovedAt = d.ApprovedAt,
        DeniedAt = d.DeniedAt,
        ClaimedAt = d.ClaimedAt
    };
}
