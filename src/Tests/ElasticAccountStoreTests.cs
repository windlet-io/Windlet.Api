using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Elastic.Clients.Elasticsearch;
using Elastic.Transport;
using Microsoft.Extensions.Logging.Abstractions;
using Windlet.Contracts.Model;
using Windlet.DataReader.Elastic;

namespace Windlet.Tests;

/// <summary>
/// The adapter over the index Windlet.Synchroniser keeps, against a fake Elasticsearch: documents in the Synchroniser's shape
/// (camelCase, stored under <c>{partition}:{id}</c>) read as the API's accounts and registrations, the searches filter as its
/// README says, and a store that cannot answer is never read as "absent".
/// </summary>
[TestFixture]
public class ElasticAccountStoreTests
{
    private FakeElastic _elastic = null!;
    private ElasticAccountStore _store = null!;

    [SetUp]
    public void SetUp()
    {
        _elastic = new FakeElastic();
        var settings = new AppSettings { PlatformElasticSearchIndex = "windlet-platform-test" };
        var client = new ElasticsearchClient(new ElasticsearchClientSettings(new SingleNodePool(new Uri("http://es.test:9200")),
            new HttpRequestInvoker((_, _) => _elastic)).EnableHttpCompression(false));
        _store = new ElasticAccountStore(settings, NullLogger<ElasticAccountStore>.Instance, client);
    }

    [TearDown]
    public void TearDown() => _elastic.Dispose();

    private static JsonObject Account(string id, string? keyHash = "abc123", string? closedAt = null) => new()
    {
        ["id"] = id, ["docType"] = "Account", ["partition"] = id, ["tenantId"] = id, ["kind"] = "individual",
        ["email"] = "ada@example.test", ["createdAt"] = "2026-10-24T08:00:00Z", ["applies"] = "2026-10-24T09:00:00Z",
        ["keyHash"] = keyHash, ["keyLabel"] = "windlet-dev", ["keyCreatedAt"] = "2026-10-24T09:00:00Z", ["closedAt"] = closedAt
    };

    private static JsonObject Registration(string id, string status = "pending", string userCode = "CDFGHJKM", string expiresAt = "2999-01-01T00:00:00Z") => new()
    {
        ["id"] = id, ["docType"] = "Registration", ["partition"] = "platform-001", ["status"] = status, ["userCode"] = userCode,
        ["agentLabel"] = "Claude", ["connection"] = "windlet-dev", ["credentialLifetime"] = "session",
        ["createdAt"] = "2026-10-24T08:00:00Z", ["expiresAt"] = expiresAt, ["tenantId"] = status == "pending" ? null : "t-1"
    };

    private static JsonObject CashFact(string reference, long amount, long balance, string at) => new()
    {
        ["id"] = $"cash:CashGranted:{reference}", ["docType"] = "CashFact", ["partition"] = "t-1", ["cashFactType"] = "CashGranted", ["cashRef"] = reference,
        ["cashAmount"] = amount, ["cashBalance"] = balance, ["reason"] = "beta credit", ["applies"] = at, ["cashKey"] = $"{at}:{reference}", ["senderId"] = "an-admin", ["senderKind"] = "admin"
    };

    [Test]
    public async Task An_accounts_cash_is_read_by_its_stored_id_and_one_that_never_held_any_holds_none()
    {
        _elastic.Docs["t-1:cash"] = new JsonObject { ["id"] = "cash", ["docType"] = "Cash", ["partition"] = "t-1", ["cashBalance"] = 25_000_001L, ["cashPosition"] = 9, ["applies"] = "2026-11-01T10:00:00Z" };
        var (read, cash) = await _store.TryGetCashAsync("t-1");
        Assert.That(read, Is.True);
        Assert.That(cash!.Balance, Is.EqualTo(25_000_001));
        Assert.That(cash.ChangedAt, Is.EqualTo(new DateTime(2026, 11, 1, 10, 0, 0, DateTimeKind.Utc)));
        Assert.That(await _store.TryGetCashAsync("t-2"), Is.EqualTo((true, (Windlet.Contracts.Model.Platform.AccountCash?)null)));

        _elastic.Failing = true;
        Assert.That((await _store.TryGetCashAsync("t-1")).Success, Is.False);
    }

    [Test]
    public async Task A_cash_fact_is_read_by_its_type_and_reference_and_a_document_of_another_type_is_none()
    {
        _elastic.Docs["t-1:cash:CashGranted:g-1"] = CashFact("g-1", 25_000_000, 25_000_000, "2026-11-01T10:00:00Z");
        var (_, fact) = await _store.TryGetCashFactAsync("t-1", "CashGranted", "g-1");
        Assert.That((fact!.Type, fact.Ref, fact.Amount, fact.Balance, fact.Reason), Is.EqualTo(("CashGranted", "g-1", 25_000_000L, 25_000_000L, (string?)"beta credit")));
        Assert.That((fact.SenderId, fact.SenderKind), Is.EqualTo(((string?)"an-admin", (string?)"admin")));
        Assert.That((await _store.TryGetCashFactAsync("t-1", "CashGranted", "g-2")).Fact, Is.Null);

        _elastic.Docs["t-1:cash:CashGranted:g-3"] = Account("t-1");
        Assert.That((await _store.TryGetCashFactAsync("t-1", "CashGranted", "g-3")).Fact, Is.Null);
    }

    [Test]
    public async Task The_cash_history_is_held_to_the_account_and_its_range_newest_key_first_and_a_store_that_cannot_answer_is_not_an_empty_history()
    {
        _elastic.Hits.Add(CashFact("g-2", 2, 3, "2026-11-01T10:01:00Z"));
        _elastic.Hits.Add(CashFact("g-1", 1, 1, "2026-11-01T10:00:00Z"));

        var (read, facts) = await _store.TryGetCashHistoryAsync("t-1", new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 11, 2, 0, 0, 0, DateTimeKind.Utc), "some-key", 11);

        Assert.That(read, Is.True);
        Assert.That(facts.Select(f => f.Ref), Is.EqualTo(new[] { "g-2", "g-1" }));
        var search = _elastic.Bodies.Single(b => b.Contains("cashKey.keyword"));
        Assert.Multiple(() =>
        {
            Assert.That(search, Does.Contain("\"partition.keyword\"").And.Contain("t-1").And.Contain("CashFact").And.Contain("\"applies\"").And.Contain("gte").And.Contain("lte"));
            Assert.That(search, Does.Contain("\"lt\"").And.Contain("some-key"));
            Assert.That(search, Does.Contain("\"desc\""));
            Assert.That(search, Does.Contain("\"size\":11"));
        });

        _elastic.Failing = true;
        Assert.That((await _store.TryGetCashHistoryAsync("t-1", null, null, null, 10)).Success, Is.False);
    }

    [Test]
    public async Task A_billing_identity_is_read_off_the_accounts_flat_document_and_none_is_null()
    {
        var doc = Account("t-1");
        _elastic.Docs["t-1:t-1"] = doc;
        Assert.That((await _store.TryGetAccountAsync("t-1")).Account!.Billing, Is.Null);

        doc["legalName"] = "Dinuzzo Ltd";
        doc["registrationNumber"] = "123";
        doc["addressLinesJson"] = "[\"1 High Street\",\"London\"]";
        doc["country"] = "GB";
        doc["billingEmail"] = "bills@example.test";
        doc["billingSetAt"] = "2026-11-01T10:00:00Z";
        var billing = (await _store.TryGetAccountAsync("t-1")).Account!.Billing!;
        Assert.That((billing.LegalName, billing.RegistrationNumber, billing.Country, billing.BillingEmail), Is.EqualTo(("Dinuzzo Ltd", (string?)"123", "GB", "bills@example.test")));
        Assert.That(billing.AddressLines, Is.EqualTo(new[] { "1 High Street", "London" }));
        Assert.That(billing.SetAt, Is.EqualTo(new DateTime(2026, 11, 1, 10, 0, 0, DateTimeKind.Utc)));
        Assert.That((billing.PostalCode, billing.State), Is.EqualTo(((string?)null, (string?)null)));

        doc["billingPostalCode"] = "94105";
        doc["billingState"] = "CA";
        billing = (await _store.TryGetAccountAsync("t-1")).Account!.Billing!;
        Assert.That((billing.PostalCode, billing.State), Is.EqualTo(((string?)"94105", (string?)"CA")));
    }

    [Test]
    public async Task An_account_is_read_by_its_stored_id_in_the_Synchronisers_shape()
    {
        _elastic.Docs["t-1:t-1"] = Account("t-1");
        var (read, account) = await _store.TryGetAccountAsync("t-1");
        Assert.That(read, Is.True);
        Assert.That(account, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(account!.Id, Is.EqualTo("t-1"));
            Assert.That(account.Email, Is.EqualTo("ada@example.test"));
            Assert.That(account.KeyHash, Is.EqualTo("abc123"));
            Assert.That(account.KeyLabel, Is.EqualTo("windlet-dev"));
            Assert.That(account.KeyCreatedAt, Is.EqualTo(new DateTime(2026, 10, 24, 9, 0, 0, DateTimeKind.Utc)));
            Assert.That(account.ChangedAt, Is.EqualTo(new DateTime(2026, 10, 24, 9, 0, 0, DateTimeKind.Utc)), "the document's applies");
            Assert.That(account.OpensWith("abc123"), Is.True);
            Assert.That(_elastic.Requests.Single(), Does.StartWith("GET /windlet-platform-test/_doc/t-1%3At-1"));
        });
    }

    [Test]
    public async Task An_invitation_past_its_expiry_is_not_read_as_waiting_so_it_crowds_out_none_that_is()
    {
        await _store.TryGetPendingInvitationsOfWorkspaceAsync("w-1");
        await _store.TryGetInvitationsForEmailAsync("maria@example.test");

        Assert.That(_elastic.Bodies, Has.Count.EqualTo(2).And.All.Contain("expiresAt").And.All.Contain("\"gt\":\"now\""));
    }

    [Test]
    public async Task A_missing_document_or_one_of_another_type_is_absent_and_a_failing_store_is_no_verdict()
    {
        Assert.That(await _store.TryGetAccountAsync("nobody"), Is.EqualTo((true, (Contracts.Model.Platform.Account?)null)));

        _elastic.Docs["platform-001:t-2"] = Registration("t-2");
        _elastic.Docs["t-2:t-2"] = Registration("t-2");
        Assert.That((await _store.TryGetAccountAsync("t-2")).Account, Is.Null, "a registration under an account's id is no account");

        _elastic.Failing = true;
        Assert.That((await _store.TryGetAccountAsync("t-1")).Success, Is.False);
        Assert.That((await _store.TryGetRegistrationAsync("r-1")).Success, Is.False);
        Assert.That((await _store.TryFindTenantByApiKeyHashAsync("abc")).Success, Is.False);
        Assert.That((await _store.TryGetPendingRegistrationByUserCodeAsync("CDFGHJKM")).Success, Is.False);
    }

    [Test]
    public async Task An_accounts_several_keys_are_read_beside_the_one_from_before_and_a_key_is_searched_in_both_fields()
    {
        var doc = Account("t-1", keyHash: "from-before");
        doc["keyHashes"] = new JsonArray("hash-one", "hash-two");
        doc["apiKeysJson"] = """[{"Id":"k1","Label":"best-cli on one","Hash":"hash-one","CreatedAt":"2026-11-03T09:00:00Z"},{"Id":"k2","Label":"best-cli on two","Hash":"hash-two","CreatedAt":"2026-11-03T10:00:00Z"}]""";
        _elastic.Docs["t-1:t-1"] = doc;

        var (_, account) = await _store.TryGetAccountAsync("t-1");
        Assert.That(account!.AgentKeys.Select(k => (k.Id, k.Label)), Is.EqualTo(new[] { ("default", "windlet-dev"), ("k1", "best-cli on one"), ("k2", "best-cli on two") }));
        Assert.That(account.AgentKeyOf("hash-two")?.Id, Is.EqualTo("k2"));
        Assert.That(account.OpensWith("from-before"), Is.True, "the one from before still opens it");
        Assert.That(account.OpensWith("hash-other"), Is.False);

        _elastic.Hits.Add(doc);
        Assert.That(await _store.TryFindTenantByApiKeyHashAsync("hash-two"), Is.EqualTo((true, (string?)"t-1")));
        Assert.That(_elastic.Bodies.Single(b => b.Contains("keyHash.keyword")), Does.Contain("keyHashes.keyword"));
    }

    [Test]
    public async Task A_key_is_found_across_the_accounts_and_confirmed_on_the_account_itself()
    {
        _elastic.Docs["t-1:t-1"] = Account("t-1", keyHash: "abc123");
        _elastic.Hits.Add(Account("t-1", keyHash: "abc123"));
        Assert.That(await _store.TryFindTenantByApiKeyHashAsync("abc123"), Is.EqualTo((true, (string?)"t-1")));
        var search = _elastic.Bodies.Single(b => b.Contains("keyHash.keyword"));
        Assert.That(search, Does.Contain("\"docType.keyword\"").And.Contain("\"Account\"").And.Contain("closedAt"));

        // The search lags the GET: a key the account no longer holds is no key, whatever the search still says.
        _elastic.Docs["t-1:t-1"] = Account("t-1", keyHash: "newer");
        Assert.That(await _store.TryFindTenantByApiKeyHashAsync("abc123"), Is.EqualTo((true, (string?)null)));
    }

    [Test]
    public async Task A_registration_is_read_in_the_platforms_partition_and_by_its_code_only_while_pending()
    {
        _elastic.Docs["platform-001:r-1"] = Registration("r-1");
        var (read, registration) = await _store.TryGetRegistrationAsync("r-1");
        Assert.That(read, Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(registration!.Id, Is.EqualTo("r-1"));
            Assert.That(registration.UserCode, Is.EqualTo("CDFGHJKM"));
            Assert.That(registration.Connection, Is.EqualTo("windlet-dev"));
            Assert.That(registration.CredentialLifetime, Is.EqualTo("session"));
            Assert.That(registration.EffectiveStatus(DateTime.UtcNow), Is.EqualTo("pending"));
        });

        _elastic.Hits.Add(Registration("old", expiresAt: "2020-01-01T00:00:00Z"));
        _elastic.Hits.Add(Registration("r-1"));
        Assert.That((await _store.TryGetPendingRegistrationByUserCodeAsync("CDFGHJKM")).Registration?.Id, Is.EqualTo("r-1"), "an expired one is passed over");
        var search = _elastic.Bodies.Single(b => b.Contains("userCode.keyword"));
        Assert.That(search, Does.Contain("\"platform-001\"").And.Contain("\"Registration\"").And.Contain("\"pending\"").And.Contain("CDFG-HJKM"));
    }

    private static JsonObject Invitation(string id, string status = "pending", string? emailedAt = null) => new()
    {
        ["id"] = id, ["docType"] = "Invitation", ["partition"] = "platform-001", ["status"] = status, ["workspaceId"] = "w-1", ["name"] = "Acme",
        ["email"] = "maria@example.test", ["invitedBy"] = "t-1", ["invitedByEmail"] = "ada@example.test",
        ["createdAt"] = "2026-10-24T08:00:00Z", ["expiresAt"] = "2999-01-01T00:00:00Z", ["emailedAt"] = emailedAt
    };

    [Test]
    public async Task A_workspace_its_people_and_its_invitations_are_read_in_the_Synchronisers_shape_and_a_failing_store_is_no_verdict()
    {
        var workspace = Account("w-1", keyHash: null);
        workspace["kind"] = "workspace"; workspace["name"] = "Acme"; workspace["ownerId"] = "t-1";
        _elastic.Docs["w-1:w-1"] = workspace;
        var account = (await _store.TryGetAccountAsync("w-1")).Account!;
        Assert.That((account.IsWorkspace, account.Name, account.OwnerId), Is.EqualTo((true, "Acme", "t-1")));
        _elastic.Docs["t-1:t-1"] = Account("t-1");
        Assert.That((await _store.TryGetAccountAsync("t-1")).Account!.IsWorkspace, Is.False);

        _elastic.Docs["w-1:member:t-1"] = new JsonObject { ["id"] = "member:t-1", ["docType"] = "Member", ["partition"] = "w-1", ["workspaceId"] = "w-1", ["memberId"] = "t-1", ["email"] = "ada@example.test", ["role"] = "owner", ["createdAt"] = "2026-10-24T08:00:00Z" };
        var member = (await _store.TryGetMemberAsync("w-1", "t-1")).Member!;
        Assert.That((member.WorkspaceId, member.MemberId, member.Role), Is.EqualTo(("w-1", "t-1", "owner")));
        Assert.That((await _store.TryGetMemberAsync("w-1", "nobody")), Is.EqualTo((true, (Contracts.Model.Platform.WorkspaceMember?)null)), "absent, a verdict");

        workspace["directoryProvider"] = "microsoft"; workspace["directoryId"] = "tid-1"; workspace["directoryConnectedAt"] = "2026-12-18T08:00:00Z";
        Assert.That((await _store.TryGetAccountAsync("w-1")).Account!.Directory is { Provider: "microsoft", Id: "tid-1" }, Is.True);
        _elastic.Docs["platform-001:directory:microsoft:tid-1"] = new JsonObject { ["id"] = "directory:microsoft:tid-1", ["docType"] = "Directory", ["workspaceId"] = "w-1" };
        Assert.That(await _store.TryGetDirectoryWorkspaceAsync("microsoft", "tid-1"), Is.EqualTo((true, (string?)"w-1")));
        _elastic.Hits.Add(_elastic.Docs["platform-001:directory:microsoft:tid-1"]!.DeepClone().AsObject());
        _elastic.Hits.Add(new JsonObject { ["id"] = "directory:microsoft:tid-2", ["docType"] = "Directory" });
        Assert.That((await _store.TryGetConnectedProvidersAsync()).Providers, Is.EqualTo(new[] { "microsoft" }));
        Assert.That(_elastic.Bodies.Last(), Does.Contain("Directory").And.Contain("platform-001"));
        _elastic.Hits.Clear();
        // The id Windlet.Synchroniser writes: SynchroniserService.IdentityDocId.
        const string identity = "identity:87329db3653d12e4d093f08859251b8515233bbc6e8c201d80d82ed3ce22f7a7";
        _elastic.Docs[$"platform-001:{identity}"] = new JsonObject { ["id"] = identity, ["docType"] = "Identity", ["memberId"] = "t-1" };
        Assert.That(await _store.TryGetIdentityAccountAsync("microsoft", "tid-1", "oid-1"), Is.EqualTo((true, (string?)"t-1")));
        _elastic.Docs["w-1:removed-member:t-2"] = new JsonObject { ["id"] = "removed-member:t-2", ["docType"] = "RemovedMember", ["email"] = "ben@example.test", ["createdAt"] = "2026-12-18T08:00:00Z" };
        Assert.That(await _store.TryGetRemovedMemberAsync("w-1", "t-2"), Is.EqualTo((true, (Contracts.Model.Platform.RemovedMember?)new Contracts.Model.Platform.RemovedMember("ben@example.test", new DateTime(2026, 12, 18, 8, 0, 0, DateTimeKind.Utc)))));
        Assert.That(await _store.TryGetRemovedMemberAsync("w-1", "t-1"), Is.EqualTo((true, (Contracts.Model.Platform.RemovedMember?)null)));

        _elastic.Docs["platform-001:i-1"] = Invitation("i-1", emailedAt: "2026-10-24T08:01:00Z");
        var invitation = (await _store.TryGetInvitationAsync("i-1")).Invitation!;
        Assert.That((invitation.WorkspaceId, invitation.WorkspaceName, invitation.Email, invitation.Emailed), Is.EqualTo(("w-1", "Acme", "maria@example.test", "sent")));

        _elastic.Hits.Add(Invitation("i-2"));
        Assert.That((await _store.TryGetUnsentInvitationsAsync(DateTime.UtcNow, 10)).Invitations.Single().Id, Is.EqualTo("i-2"));
        var unsent = _elastic.Bodies.Single(b => b.Contains("emailedAt"));
        Assert.That(unsent, Does.Contain("emailError").And.Contain("expiresAt").And.Contain("\"pending\"").And.Contain("\"platform-001\""));

        _elastic.Failing = true;
        Assert.That((await _store.TryGetMemberAsync("w-1", "t-1")).Success, Is.False);
        Assert.That((await _store.TryGetMembersAsync("w-1")).Success, Is.False);
        Assert.That((await _store.TryGetMembershipsAsync("t-1")).Success, Is.False);
        Assert.That((await _store.TryGetInvitationAsync("i-1")).Success, Is.False);
        Assert.That((await _store.TryGetInvitationsForEmailAsync("maria@example.test")).Success, Is.False);
        Assert.That((await _store.TryGetPendingInvitationsOfWorkspaceAsync("w-1")).Success, Is.False);
        Assert.That((await _store.TryCountInvitationsByAsync("w-1", "t-1", DateTime.UtcNow)).Success, Is.False);
        Assert.That((await _store.TryGetUnsentInvitationsAsync(DateTime.UtcNow, 10)).Success, Is.False);
    }

    [Test]
    public async Task A_support_thread_is_read_by_its_documents_and_the_inbox_by_a_key_that_sorts_on_any_index()
    {
        _elastic.Docs["t-1:f-1"] = new JsonObject
        {
            ["id"] = "f-1", ["docType"] = "Feedback", ["partition"] = "t-1", ["tenantId"] = "t-1", ["message"] = "line one\nline two", ["page"] = "/orders",
            ["contextJson"] = "{\"pageTitle\":\"Orders\"}", ["trailJson"] = "[\"09:00:00 open orders\"]", ["createdAt"] = "2026-11-02T09:00:00Z", ["senderId"] = "t-1", ["senderKind"] = "person"
        };
        _elastic.Docs["t-1:r-1"] = new JsonObject
        {
            ["id"] = "r-1", ["docType"] = "SupportReply", ["partition"] = "t-1", ["tenantId"] = "t-1", ["message"] = "looking now", ["createdAt"] = "2026-11-02T09:05:00Z",
            ["senderId"] = "admin-7", ["senderKind"] = "admin", ["supportEmail"] = "pending"
        };
        _elastic.Docs["t-1:support-thread"] = new JsonObject
        {
            ["id"] = "support-thread", ["docType"] = "SupportThread", ["partition"] = "t-1", ["tenantId"] = "t-1", ["supportLastAuthor"] = "user", ["message"] = "line one", ["page"] = "/orders",
            ["supportLastMessageAt"] = "2026-11-02T09:00:00Z", ["supportWaitingSince"] = "2026-11-02T09:00:00Z", ["supportMessages"] = 3, ["supportUnanswered"] = 2
        };

        var message = (await _store.TryGetSupportMessageAsync("t-1", "f-1")).Message!;
        Assert.Multiple(() =>
        {
            Assert.That((message.Author, message.Message, message.Page, message.Context!["pageTitle"], message.Trail![0]), Is.EqualTo(("user", "line one\nline two", "/orders", "Orders", "09:00:00 open orders")));
            Assert.That(message.At, Is.EqualTo(new DateTime(2026, 11, 2, 9, 0, 0, DateTimeKind.Utc)));
        });
        var reply = (await _store.TryGetSupportMessageAsync("t-1", "r-1")).Message!;
        Assert.That((reply.Author, reply.SenderId, reply.Email, reply.Context), Is.EqualTo(("support", (string?)"admin-7", (string?)"pending", (IReadOnlyDictionary<string, string>?)null)));
        Assert.That(await _store.TryGetSupportMessageAsync("t-1", "support-thread"), Is.EqualTo((true, (Contracts.Model.Platform.SupportMessage?)null)), "the thread is no message");

        var thread = (await _store.TryGetSupportThreadAsync("t-1")).Thread!;
        Assert.That((thread.Account, thread.LastAuthor, thread.Messages, thread.Unanswered, thread.LastMessage), Is.EqualTo(("t-1", (string?)"user", 3, 2, (string?)"line one")));

        _elastic.Hits.Add(_elastic.Docs["t-1:support-thread"].DeepClone().AsObject());
        var open = await _store.TryGetOpenSupportThreadsAsync(10);
        var body = _elastic.Bodies.Last();
        Assert.Multiple(() =>
        {
            Assert.That(open.Threads.Single().WaitingSince, Is.EqualTo(new DateTime(2026, 11, 2, 9, 0, 0, DateTimeKind.Utc)));
            Assert.That(body, Does.Contain("supportWaitingKey.keyword").And.Contain("closedAt").And.Contain("SupportThread"));
        });

        _elastic.Hits.Clear();
        _elastic.Hits.Add(_elastic.Docs["t-1:r-1"].DeepClone().AsObject());
        Assert.That((await _store.TryGetUnsentSupportRepliesAsync(DateTime.UtcNow.AddDays(-7), 10)).Replies.Single().Id, Is.EqualTo("r-1"));
        Assert.That(_elastic.Bodies.Last(), Does.Contain("supportEmail.keyword").And.Contain("pending"));

        _elastic.Hits.Clear();
        _elastic.Hits.Add(_elastic.Docs["t-1:r-1"].DeepClone().AsObject());
        _elastic.Hits.Add(_elastic.Docs["t-1:f-1"].DeepClone().AsObject());
        Assert.That((await _store.TryGetSupportMessagesAsync("t-1", 10)).Messages.Select(m => m.Id), Is.EqualTo(new[] { "f-1", "r-1" }), "the search reads the newest first, the thread the oldest first");

        _elastic.Hits.Clear();
        _elastic.Hits.Add(_elastic.Docs["t-1:f-1"].DeepClone().AsObject());
        Assert.That((await _store.TryGetFeedbacksAsync("t-1", 10)).Messages.Single().Id, Is.EqualTo("f-1"));

        _elastic.Failing = true;
        Assert.That((await _store.TryGetSupportMessageAsync("t-1", "f-1")).Success, Is.False);
        Assert.That((await _store.TryGetSupportThreadAsync("t-1")).Success, Is.False);
        Assert.That((await _store.TryGetSupportMessagesAsync("t-1", 10)).Success, Is.False);
        Assert.That((await _store.TryGetOpenSupportThreadsAsync(10)).Success, Is.False);
        Assert.That((await _store.TryGetFeedbacksAsync(null, 10)).Success, Is.False);
        Assert.That((await _store.TryGetUnsentSupportRepliesAsync(DateTime.UtcNow, 10)).Success, Is.False);
    }

    private static JsonObject AdminRegistration(string id, string status = "pending", string userCode = "CDFGHJKM") => new()
    {
        ["id"] = id, ["docType"] = "AdminRegistration", ["partition"] = "platform-001", ["status"] = status, ["userCode"] = userCode,
        ["agentLabel"] = "Claude for the admin", ["createdAt"] = "2026-10-24T08:00:00Z", ["expiresAt"] = "2999-01-01T00:00:00Z",
        ["adminId"] = status == "pending" ? null : "admin-1", ["email"] = status == "pending" ? null : "admin@example.test"
    };

    private static JsonObject Administrator(string id, string? keyHash = "def456") => new()
    {
        ["id"] = id, ["docType"] = "Administrator", ["partition"] = "platform-001", ["adminId"] = id, ["email"] = "admin@example.test",
        ["keyHash"] = keyHash, ["keyLabel"] = "Claude for the admin", ["keyCreatedAt"] = "2026-10-24T09:00:00Z"
    };

    [Test]
    public async Task An_admin_registration_and_an_administrator_are_read_in_the_platforms_partition_by_their_own_type()
    {
        _elastic.Docs["platform-001:a-1"] = AdminRegistration("a-1", status: "approved");
        var (read, registration) = await _store.TryGetAdminRegistrationAsync("a-1");
        Assert.That(read, Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(registration!.AgentLabel, Is.EqualTo("Claude for the admin"));
            Assert.That(registration.AdminId, Is.EqualTo("admin-1"));
            Assert.That(registration.Email, Is.EqualTo("admin@example.test"));
            Assert.That(registration.EffectiveStatus(DateTime.UtcNow), Is.EqualTo("approved"));
        });
        _elastic.Docs["platform-001:r-1"] = Registration("r-1");
        Assert.That((await _store.TryGetAdminRegistrationAsync("r-1")).Registration, Is.Null, "an account's registration is no admin registration");

        _elastic.Hits.Add(AdminRegistration("a-2"));
        Assert.That((await _store.TryGetPendingAdminRegistrationByUserCodeAsync("CDFGHJKM")).Registration?.Id, Is.EqualTo("a-2"));
        var search = _elastic.Bodies.Last(b => b.Contains("userCode.keyword"));
        Assert.That(search, Does.Contain("\"platform-001\"").And.Contain("\"AdminRegistration\"").And.Contain("\"pending\"").And.Contain("CDFG-HJKM"));

        _elastic.Failing = true;
        Assert.That((await _store.TryGetAdminRegistrationAsync("a-1")).Success, Is.False);
        Assert.That((await _store.TryGetPendingAdminRegistrationByUserCodeAsync("CDFGHJKM")).Success, Is.False);
        Assert.That((await _store.TryFindAdministratorByKeyHashAsync("def456")).Success, Is.False);
        Assert.That((await _store.TryGetAdministratorsAsync()).Success, Is.False);
    }

    [Test]
    public async Task The_platforms_settings_are_read_in_its_partition_by_their_own_type_each_with_its_value_who_set_it_and_when()
    {
        _elastic.Hits.Add(new JsonObject
        {
            ["id"] = "registry.quota_bytes", ["docType"] = "PlatformSetting", ["partition"] = "platform-001", ["name"] = "registry.quota_bytes",
            ["settingValue"] = "107374182400", ["senderId"] = "admin-1", ["senderKind"] = "admin", ["applies"] = "2026-10-28T10:00:00Z"
        });
        var (read, settings) = await _store.TryGetPlatformSettingsAsync();
        Assert.That(read, Is.True);
        var quota = settings.Single();
        Assert.That((quota.Name, quota.Value, quota.SenderId, quota.SenderKind, quota.SetAt), Is.EqualTo(("registry.quota_bytes", "107374182400", (string?)"admin-1", (string?)"admin", (DateTime?)new DateTime(2026, 10, 28, 10, 0, 0, DateTimeKind.Utc))));
        Assert.That(_elastic.Bodies.Last(), Does.Contain("\"platform-001\"").And.Contain("\"PlatformSetting\""));

        _elastic.Failing = true;
        Assert.That((await _store.TryGetPlatformSettingsAsync()).Success, Is.False, "a store that does not answer is never the defaults");
    }

    [Test]
    public async Task An_admin_key_is_found_among_the_administrators_and_confirmed_on_the_administrator_itself()
    {
        _elastic.Docs["platform-001:admin-1"] = Administrator("admin-1");
        _elastic.Hits.Add(Administrator("admin-1"));
        var (read, administrator) = await _store.TryFindAdministratorByKeyHashAsync("def456");
        Assert.That(read, Is.True);
        Assert.That(administrator?.Id, Is.EqualTo("admin-1"));
        var search = _elastic.Bodies.Single(b => b.Contains("keyHash.keyword"));
        Assert.That(search, Does.Contain("\"platform-001\"").And.Contain("\"Administrator\""));
        Assert.That((await _store.TryGetAdministratorsAsync()).Administrators.Single().KeyLabel, Is.EqualTo("Claude for the admin"));
        Assert.That(_elastic.Bodies.Last(), Does.Contain("\"exists\"").And.Contain("keyHash.keyword"), "only the administrators holding a key take a place among the 200 read");

        // The search lags the GET: a key the administrator no longer holds is no key, whatever the search still says.
        _elastic.Docs["platform-001:admin-1"] = Administrator("admin-1", keyHash: null);
        Assert.That((await _store.TryFindAdministratorByKeyHashAsync("def456")).Administrator, Is.Null);
    }

    /// <summary>Elasticsearch as the client sees it over HTTP: GET by stored id from <see cref="Docs"/>, every search answers <see cref="Hits"/>.</summary>
    internal sealed class FakeElastic : HttpMessageHandler
    {
        public Dictionary<string, JsonObject> Docs { get; } = new(StringComparer.Ordinal);
        public List<JsonObject> Hits { get; } = [];
        /// <summary>The hits a search of one index answers (its <c>_id</c> each hit's own), instead of <see cref="Hits"/>.</summary>
        public Dictionary<string, List<JsonObject>> HitsIn { get; } = new(StringComparer.Ordinal);
        public List<string> Requests { get; } = [];
        public List<string> Bodies { get; } = [];
        public bool Failing { get; set; }
        /// <summary>The one index whose searches fail, the others answering.</summary>
        public string? FailingIndex { get; set; }
        /// <summary>The whole answer a search of one index gives (its hits and aggregations), instead of hits.</summary>
        public Dictionary<string, JsonObject> AnswerIn { get; } = new(StringComparer.Ordinal);
        /// <summary>The one index not made yet: its searches answer 404.</summary>
        public string? MissingIndex { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add($"{request.Method} {request.RequestUri!.PathAndQuery}");
            if (request.Content is not null) Bodies.Add(await request.Content.ReadAsStringAsync(ct));
            if (Failing) return Answer(HttpStatusCode.InternalServerError, new JsonObject { ["error"] = "boom" });
            var path = request.RequestUri.AbsolutePath;
            if (path.Contains("/_search"))
            {
                var index = Uri.UnescapeDataString(path.TrimStart('/').Split('/')[0]);
                if (index == FailingIndex) return Answer(HttpStatusCode.ServiceUnavailable, new JsonObject { ["error"] = "no shard", ["status"] = 503 });
                if (index == MissingIndex) return Answer(HttpStatusCode.NotFound, new JsonObject { ["error"] = new JsonObject { ["type"] = "index_not_found_exception" }, ["status"] = 404 });
                if (AnswerIn.TryGetValue(index, out var whole)) return Answer(HttpStatusCode.OK, (JsonObject)whole.DeepClone());
                var hits = HitsIn.TryGetValue(index, out var own)
                    ? own.Select(h => (JsonNode)new JsonObject { ["_index"] = index, ["_id"] = h["_id"]!.GetValue<string>(), ["_score"] = 1.0, ["_source"] = Without(h, "_id") })
                    : Hits.Select(h => (JsonNode)new JsonObject { ["_index"] = "windlet-platform-test", ["_id"] = $"{h["partition"]}:{h["id"]}", ["_score"] = 1.0, ["_source"] = h.DeepClone() });
                var answered = hits.ToArray();
                return Answer(HttpStatusCode.OK, new JsonObject
                {
                    ["took"] = 1, ["timed_out"] = false,
                    ["_shards"] = new JsonObject { ["total"] = 1, ["successful"] = 1, ["skipped"] = 0, ["failed"] = 0 },
                    ["hits"] = new JsonObject
                    {
                        ["total"] = new JsonObject { ["value"] = answered.Length, ["relation"] = "eq" },
                        ["hits"] = new JsonArray(answered)
                    }
                });
            }
            var id = Uri.UnescapeDataString(path[(path.LastIndexOf('/') + 1)..]);
            return Docs.TryGetValue(id, out var doc)
                ? Answer(HttpStatusCode.OK, new JsonObject { ["_index"] = "windlet-platform-test", ["_id"] = id, ["_version"] = 1, ["found"] = true, ["_source"] = doc.DeepClone() })
                : Answer(HttpStatusCode.NotFound, new JsonObject { ["_index"] = "windlet-platform-test", ["_id"] = id, ["found"] = false });
        }

        private static JsonObject Without(JsonObject o, string name)
        {
            var copy = (JsonObject)o.DeepClone();
            copy.Remove(name);
            return copy;
        }

        private static HttpResponseMessage Answer(HttpStatusCode status, JsonObject body)
        {
            var response = new HttpResponseMessage(status) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
            response.Headers.Add("X-Elastic-Product", "Elasticsearch");
            return response;
        }
    }
}
