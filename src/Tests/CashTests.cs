using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Windlet.Contracts;
using Windlet.Services;
using Windlet.Services.Platform;

namespace Windlet.Tests;

/// <summary>
/// An account's cash on the surface (behavioralstate/spec#203, its first slice): an administrator grants it and the account reads it,
/// a grant counts once by its id, and a person or their agent says who the account's invoices name. Nothing is refused for lack of it yet.
/// </summary>
[TestFixture]
public class CashTests
{
    private const string Lane = "/api/best/tenants/platform-001";
    private WindletServerFactory _factory = null!;
    private string _admin = null!, _person = null!;
    private HttpClient _agent = null!, _session = null!;

    [SetUp]
    public async Task SetUp()
    {
        _factory = new WindletServerFactory();
        _admin = Guid.NewGuid().ToString();
        _person = Guid.NewGuid().ToString();
        _agent = _factory.WithKey(await Testbed.KeyFor(_factory, _person));
        await Testbed.OwnCardFor(_factory, _person);
        _session = _factory.WithAdminSession(_admin);
    }

    [TearDown]
    public void TearDown()
    {
        _agent.Dispose();
        _session.Dispose();
        _factory.Dispose();
    }

    private Task<HttpResponseMessage> Grant(string grantId = "beta-1", object? amount = null, string reason = "beta credit", string? account = null, HttpClient? client = null) =>
        (client ?? _session).PostAsync($"{Lane}/commands", Testbed.Envelope("grant-cash", "GrantCash", new { TenantId = account ?? _person, GrantId = grantId, Amount = amount ?? 25_000_000L, Reason = reason }));

    private Task<HttpResponseMessage> SetBilling(HttpClient client, string? tenant = null, string legalName = "Dinuzzo Ltd", string? number = "12345678", string country = "gb", string email = "Bills@Example.test",
        string? postalCode = null, string? state = null) =>
        client.PostAsync($"/api/best/tenants/{tenant ?? _person}/commands", Testbed.Envelope("set-billing-identity", "SetBillingIdentity", new
        {
            TenantId = tenant ?? _person, LegalName = legalName, RegistrationNumber = number, AddressLines = new[] { "1 High Street", "London" }, Country = country, BillingEmail = email,
            PostalCode = postalCode, State = state
        }));

    private static async Task<JsonElement> Query(HttpClient client, string tenant, string query)
    {
        var read = await client.GetAsync($"/api/best/tenants/{tenant}/queries/{query}");
        Assert.That(read.StatusCode, Is.EqualTo(HttpStatusCode.OK), await read.Content.ReadAsStringAsync());
        return await Testbed.Json(read);
    }

    private Task<JsonElement> Cash() => Query(_agent, _person, "get-cash");

    private int Sent(string schema) => _factory.Accounting.Sent.Count(s => s.DataSchema!.ToString() == $"{schema}/1.0");

    private async Task<string> Ended(long billed, string cause = "job", long? drawn = null)
    {
        var id = Guid.NewGuid().ToString();
        var sent = await _agent.PostAsync($"/api/best/tenants/{_person}/commands",
            Testbed.Envelope("run-job", "RunJob", new { CorrelationId = id, TenantId = _person, Model = Testbed.OwnModel, Image = "ghcr.io/example/train:1", Args = new[] { "--epochs", "1" } }));
        Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.Created), await sent.Content.ReadAsStringAsync());
        _factory.Market.End(id, "finished", "exited 0");
        var order = _factory.Market.Order(id)!;
        (order.MeteredSeconds, order.BilledSeconds, order.BilledMillionths, order.MeteredCause, order.DrawnMillionths) = (100, billed > 0 ? 100 : 0, billed, cause, drawn);
        return id;
    }

    private Task<HttpResponseMessage> Draw(HttpClient client, string order, long amount) =>
        client.PostAsync($"/api/best/tenants/{_person}/commands", Testbed.Envelope("draw-cash", "DrawCash", new { TenantId = _person, Ref = order, Kind = "compute", Amount = amount, Currency = "EUR", At = DateTime.UtcNow }));

    [Test]
    public async Task The_platform_lists_each_run_billed_and_not_drawn_and_its_draw_takes_the_amount_from_the_cash_once()
    {
        Assert.That((await Grant()).StatusCode, Is.EqualTo(HttpStatusCode.Created));
        var billed = await Ended(40_000);
        await Ended(0, "node");
        await Ended(12_000, drawn: 12_000);

        using var platform = _factory.AsPlatform();
        var runs = (await Query(platform, "platform-001", "list-undrawn-runs")).GetProperty("runs");
        Assert.That(runs.EnumerateArray().Select(r => r.GetProperty("order").GetString()), Is.EqualTo(new[] { billed }), "neither the run its node ended nor the one drawn");
        Assert.That((runs[0].GetProperty("account").GetString(), runs[0].GetProperty("amount").GetInt64(), runs[0].GetProperty("currency").GetString()), Is.EqualTo((_person, 40_000L, "EUR")));

        var draw = await Draw(platform, billed, 40_000);
        Assert.That(draw.StatusCode, Is.EqualTo(HttpStatusCode.Created), await draw.Content.ReadAsStringAsync());
        Assert.That((await Draw(platform, billed, 40_000)).StatusCode, Is.EqualTo(HttpStatusCode.Created), "a second send is taken and records nothing");
        Assert.That((await Cash()).GetProperty("balance").GetInt64(), Is.EqualTo(25_000_000L - 40_000L), "drawn once");
        var drawnFact = (await Query(_agent, _person, "get-cash-history")).GetProperty("entries").EnumerateArray().First();
        Assert.That((drawnFact.GetProperty("type").GetString(), drawnFact.GetProperty("ref").GetString(), drawnFact.GetProperty("amount").GetInt64()), Is.EqualTo(("CashDrawn", billed, -40_000L)));
    }

    [Test]
    public async Task Neither_a_person_nor_their_agent_draws_cash_or_lists_the_undrawn_runs()
    {
        var order = await Ended(40_000);
        Assert.That((await Draw(_agent, order, 40_000)).IsSuccessStatusCode, Is.False);
        Assert.That(Sent("draw-cash"), Is.Zero);
        Assert.That(await _agent.GetStringAsync($"/api/best/tenants/{_person}/commands"), Does.Not.Contain("draw-cash"));
        Assert.That(await _agent.GetStringAsync($"/api/best/tenants/{_person}/queries"), Does.Not.Contain("list-undrawn-runs"));
        Assert.That((await _agent.GetAsync($"{Lane}/queries/list-undrawn-runs")).IsSuccessStatusCode, Is.False);
        Assert.That((await _session.GetAsync($"{Lane}/queries/list-undrawn-runs")).IsSuccessStatusCode, Is.False, "an administrator's lane does not list it either: it is the platform's");
    }

    private static async Task Created(Task<HttpResponseMessage> sent)
    {
        var answer = await sent;
        Assert.That(answer.StatusCode, Is.EqualTo(HttpStatusCode.Created), await answer.Content.ReadAsStringAsync());
    }

    private static async Task<string> Refused(Task<HttpResponseMessage> sent, HttpStatusCode status = HttpStatusCode.BadRequest)
    {
        var answer = await sent;
        var body = await answer.Content.ReadAsStringAsync();
        Assert.That(answer.StatusCode, Is.EqualTo(status), body);
        return body;
    }

    [Test]
    public async Task An_account_that_never_held_any_reads_nothing_held_in_the_menus_currency()
    {
        var cash = await Cash();
        Assert.Multiple(() =>
        {
            Assert.That(cash.GetProperty("currency").GetString(), Is.EqualTo("EUR"));
            Assert.That(cash.GetProperty("balance").GetInt64(), Is.Zero);
            Assert.That(cash.GetProperty("available").GetInt64(), Is.Zero);
            Assert.That(cash.GetProperty("changed_at").ValueKind, Is.EqualTo(JsonValueKind.Null));
        });
        var history = await Query(_agent, _person, "get-cash-history");
        Assert.That(history.GetProperty("entries").GetArrayLength(), Is.Zero);
        Assert.That(history.GetProperty("next").ValueKind, Is.EqualTo(JsonValueKind.Null));
    }

    [Test]
    public async Task An_administrators_grant_shows_on_the_accounts_cash_and_history_with_the_administrator_its_sender_and_never_told_to_the_account()
    {
        await Created(Grant());

        var cash = await Cash();
        Assert.Multiple(() =>
        {
            Assert.That(cash.GetProperty("balance").GetInt64(), Is.EqualTo(25_000_000));
            Assert.That(cash.GetProperty("available").GetInt64(), Is.EqualTo(25_000_000));
            Assert.That(cash.GetProperty("changed_at").ValueKind, Is.EqualTo(JsonValueKind.String));
        });
        var history = await Query(_agent, _person, "get-cash-history");
        var entry = history.GetProperty("entries").EnumerateArray().Single();
        Assert.Multiple(() =>
        {
            Assert.That(entry.GetProperty("type").GetString(), Is.EqualTo("CashGranted"));
            Assert.That(entry.GetProperty("ref").GetString(), Is.EqualTo("beta-1"));
            Assert.That(entry.GetProperty("amount").GetInt64(), Is.EqualTo(25_000_000));
            Assert.That(entry.GetProperty("balance").GetInt64(), Is.EqualTo(25_000_000));
            Assert.That(entry.GetProperty("reason").GetString(), Is.EqualTo("beta credit"));
            Assert.That(history.GetRawText(), Does.Not.Contain(_admin));
        });
        var sent = (JsonObject)_factory.Accounting.Sent.Last(s => s.DataSchema!.ToString() == "grant-cash/1.0").Data!;
        Assert.That(sent[CommandSender.IdField]!.GetValue<string>(), Is.EqualTo(_admin));
        Assert.That(sent[CommandSender.KindField]!.GetValue<string>(), Is.EqualTo("admin"));
    }

    [Test]
    public async Task The_same_grant_sent_twice_counts_once_and_sends_one_command()
    {
        await Created(Grant());
        await Created(Grant());

        Assert.That((await Cash()).GetProperty("balance").GetInt64(), Is.EqualTo(25_000_000));
        Assert.That(Sent("grant-cash"), Is.EqualTo(1));
    }

    [Test]
    public async Task The_same_id_for_another_amount_is_refused_naming_it_and_another_id_adds()
    {
        await Created(Grant());
        Assert.That(await Refused(Grant(amount: 1L)), Does.Contain("GrantId").And.Contain("25000000"));
        Assert.That(Sent("grant-cash"), Is.EqualTo(1));

        await Created(Grant("beta-2", 1_000_000L));
        Assert.That((await Cash()).GetProperty("balance").GetInt64(), Is.EqualTo(26_000_000));
    }

    [Test]
    public async Task What_a_grant_cannot_take_is_refused_naming_the_field_and_nothing_is_sent()
    {
        Assert.Multiple(async () =>
        {
            foreach (var amount in new object[] { 0L, -1L, 1_000_000_000_001L, 2.5, "ten" })
                Assert.That(await Refused(Grant(amount: amount)), Does.Contain("Amount"), $"{amount}");
            foreach (var id in new[] { " ", "with space", "-first", "two\nlines", "two\n", new string('a', 65) })
                Assert.That(await Refused(Grant(id)), Does.Contain("GrantId"), id);
            Assert.That(await Refused(Grant(reason: " ")), Does.Contain("Reason"));
            Assert.That(await Refused(Grant(reason: "\u0001")), Does.Contain("Reason"));
            Assert.That(await Refused(Grant(account: "no-such-account")), Does.Contain("TenantId"));
            Assert.That(await Refused(Grant(account: "fleet-001")), Does.Contain("TenantId").And.Contain("fleet"));
        });
        Assert.That(Sent("grant-cash"), Is.Zero);
    }

    [Test]
    public async Task An_amount_written_with_a_fraction_of_nothing_is_refused_in_words_and_never_reaches_the_component()
    {
        var sent = await _session.PostAsync($"{Lane}/commands", new StringContent(
            $$$"""{"specversion":"1.0","id":"{{{Guid.NewGuid()}}}","source":"test","type":"GrantCash","datacontenttype":"application/json","dataschema":"grant-cash/1.0","data":{"TenantId":"{{{_person}}}","GrantId":"beta-1","Amount":25000000.0,"Reason":"beta credit"}}""",
            System.Text.Encoding.UTF8, "application/cloudevents+json"));
        Assert.That(sent.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), await sent.Content.ReadAsStringAsync());
        Assert.That(await sent.Content.ReadAsStringAsync(), Does.Contain("Amount"));
        Assert.That(Sent("grant-cash"), Is.Zero);
    }

    [Test]
    public async Task A_closed_account_takes_no_grant()
    {
        _factory.Accounting.Close(_person);
        Assert.That(await Refused(Grant()), Does.Contain("TenantId"));
    }

    [Test]
    public async Task A_store_that_cannot_answer_is_a_503_and_a_grant_not_folded_says_not_confirmed_and_counts_once_when_sent_again()
    {
        _factory.Accounting.Readable = false;
        await Refused(Grant(), HttpStatusCode.ServiceUnavailable);
        await Refused(_agent.GetAsync($"/api/best/tenants/{_person}/queries/get-cash"), HttpStatusCode.ServiceUnavailable);
        _factory.Accounting.Readable = true;

        _factory.Accounting.Applies = false;
        Assert.That(await Refused(Grant(), HttpStatusCode.ServiceUnavailable), Does.Contain("same GrantId"));
        _factory.Accounting.Applies = true;
        _factory.Accounting.Deliver();
        await Created(Grant());
        Assert.That((await Cash()).GetProperty("balance").GetInt64(), Is.EqualTo(25_000_000));
    }

    [Test]
    public async Task Only_the_admin_lane_grants_and_an_account_is_never_offered_it()
    {
        await Refused(_agent.PostAsync($"/api/best/tenants/{_person}/commands", Testbed.Envelope("grant-cash", "GrantCash", new { TenantId = _person, GrantId = "mine", Amount = 1L, Reason = "free money" })));
        var offered = (await Testbed.Json(await _agent.GetAsync($"/api/best/tenants/{_person}/commands"))).GetProperty("commands").EnumerateArray().Select(c => c.GetProperty("schema").GetString());
        Assert.That(offered, Does.Not.Contain("grant-cash").And.Contain("set-billing-identity"));
        Assert.That(Sent("grant-cash"), Is.Zero);
    }

    [Test]
    public async Task An_administrators_agent_and_the_platform_grant_too_each_the_sender()
    {
        using var adminAgent = _factory.WithKey(await Testbed.AdminKeyFor(_factory, _admin, "Claude", null));
        await Created(Grant("by-agent", client: adminAgent));
        using var platform = _factory.AsPlatform();
        await Created(Grant("by-platform", client: platform));
        Assert.That((await Cash()).GetProperty("balance").GetInt64(), Is.EqualTo(50_000_000));
    }

    [Test]
    public async Task Another_account_never_reads_this_ones_cash()
    {
        await Created(Grant());
        var other = Guid.NewGuid().ToString();
        using var stranger = _factory.WithKey(await Testbed.KeyFor(_factory, other));

        Assert.That((await stranger.GetAsync($"/api/best/tenants/{_person}/queries/get-cash")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        Assert.That((await Query(stranger, other, "get-cash")).GetProperty("balance").GetInt64(), Is.Zero);
    }

    [Test]
    public async Task The_history_is_newest_first_pages_by_next_and_narrows_by_time()
    {
        await Created(Grant("g-1", 1L));
        await Created(Grant("g-2", 2L));
        await Created(Grant("g-3", 3L));

        var first = await Query(_agent, _person, "get-cash-history?limit=2");
        Assert.That(first.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("ref").GetString()), Is.EqualTo(new[] { "g-3", "g-2" }));
        Assert.That(first.GetProperty("entries")[0].GetProperty("balance").GetInt64(), Is.EqualTo(6));
        var next = first.GetProperty("next").GetString()!;
        var second = await Query(_agent, _person, $"get-cash-history?limit=2&after={Uri.EscapeDataString(next)}");
        Assert.That(second.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("ref").GetString()), Is.EqualTo(new[] { "g-1" }));
        Assert.That(second.GetProperty("next").ValueKind, Is.EqualTo(JsonValueKind.Null));

        var at = first.GetProperty("entries")[1].GetProperty("at").GetDateTime().ToString("O");
        var narrowed = await Query(_agent, _person, $"get-cash-history?from={Uri.EscapeDataString(at)}&to={Uri.EscapeDataString(at)}");
        Assert.That(narrowed.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("ref").GetString()), Does.Contain("g-2"));
        Assert.That((await Query(_agent, _person, "get-cash-history?to=2000-01-01T00:00:00Z")).GetProperty("entries").GetArrayLength(), Is.Zero);

        foreach (var (bad, word) in new[] { ("from=yesterday", "from"), ("to=soon", "to"), ("limit=0", "limit"), ("limit=1001", "limit"), ("cursor=1", "cursor") })
            Assert.That(await Refused(_agent.GetAsync($"/api/best/tenants/{_person}/queries/get-cash-history?{bad}")), Does.Contain(word), bad);
    }

    [Test]
    public async Task A_person_or_their_agent_sets_who_the_invoices_name_read_back_as_the_component_keeps_it()
    {
        Assert.That((await Query(_agent, _person, "get-account")).GetProperty("billing_identity").ValueKind, Is.EqualTo(JsonValueKind.Null));

        await Created(SetBilling(_agent));

        var billing = (await Query(_agent, _person, "get-account")).GetProperty("billing_identity");
        Assert.Multiple(() =>
        {
            Assert.That(billing.GetProperty("legal_name").GetString(), Is.EqualTo("Dinuzzo Ltd"));
            Assert.That(billing.GetProperty("registration_number").GetString(), Is.EqualTo("12345678"));
            Assert.That(billing.GetProperty("address_lines").EnumerateArray().Select(l => l.GetString()), Is.EqualTo(new[] { "1 High Street", "London" }));
            Assert.That(billing.GetProperty("country").GetString(), Is.EqualTo("GB"));
            Assert.That(billing.GetProperty("billing_email").GetString(), Is.EqualTo("bills@example.test"));
            Assert.That(billing.GetProperty("postal_code").ValueKind, Is.EqualTo(JsonValueKind.Null));
            Assert.That(billing.GetProperty("state").ValueKind, Is.EqualTo(JsonValueKind.Null));
            Assert.That(billing.GetProperty("set_at").ValueKind, Is.EqualTo(JsonValueKind.String));
        });
        var sent = (JsonObject)_factory.Accounting.Sent.Last(s => s.DataSchema!.ToString() == "set-billing-identity/1.0").Data!;
        Assert.That(sent[CommandSender.IdField]!.GetValue<string>(), Is.EqualTo(_person));
    }

    [Test]
    public async Task The_same_identity_again_sends_nothing_and_another_replaces_it_whole()
    {
        await Created(SetBilling(_agent));
        await Created(SetBilling(_agent, country: "GB", email: "bills@example.test"));
        Assert.That(Sent("set-billing-identity"), Is.EqualTo(1));

        await Created(SetBilling(_agent, legalName: "Dinuzzo Holdings", number: null));
        var billing = (await Query(_agent, _person, "get-account")).GetProperty("billing_identity");
        Assert.That(billing.GetProperty("legal_name").GetString(), Is.EqualTo("Dinuzzo Holdings"));
        Assert.That(billing.GetProperty("registration_number").ValueKind, Is.EqualTo(JsonValueKind.Null));
    }

    [Test]
    public async Task A_postal_code_and_state_are_read_back_trimmed_and_another_postal_code_alone_is_a_new_identity()
    {
        await Created(SetBilling(_agent, country: "us", postalCode: " 94105", state: "CA"));
        var billing = (await Query(_agent, _person, "get-account")).GetProperty("billing_identity");
        Assert.That((billing.GetProperty("country").GetString(), billing.GetProperty("postal_code").GetString(), billing.GetProperty("state").GetString()), Is.EqualTo(("US", "94105", "CA")));

        await Created(SetBilling(_agent, country: "US", postalCode: "94105", state: "CA"));
        Assert.That(Sent("set-billing-identity"), Is.EqualTo(1));

        await Created(SetBilling(_agent, country: "US", postalCode: "94103", state: "CA"));
        Assert.That(Sent("set-billing-identity"), Is.EqualTo(2));
        Assert.That((await Query(_agent, _person, "get-account")).GetProperty("billing_identity").GetProperty("postal_code").GetString(), Is.EqualTo("94103"));
    }

    [Test]
    public async Task An_email_the_component_keeps_in_another_form_is_answered_once_it_reads_so_and_again_sends_nothing()
    {
        foreach (var (given, kept) in new[] { ("jose\u0301@example.test", "jos\u00e9@example.test"), ("\uFEFFbills@example.test", "bills@example.test") })
        {
            await Created(SetBilling(_agent, email: given));
            Assert.That((await Query(_agent, _person, "get-account")).GetProperty("billing_identity").GetProperty("billing_email").GetString(), Is.EqualTo(kept));
            var sent = Sent("set-billing-identity");
            await Created(SetBilling(_agent, email: given));
            Assert.That(Sent("set-billing-identity"), Is.EqualTo(sent), given);
        }
    }

    [Test]
    public async Task A_registration_number_the_component_keeps_trimmed_is_answered_once_it_reads_so()
    {
        await Created(SetBilling(_agent, number: " 12345678"));
        Assert.That((await Query(_agent, _person, "get-account")).GetProperty("billing_identity").GetProperty("registration_number").GetString(), Is.EqualTo("12345678"));
    }

    [Test]
    public async Task What_an_invoice_cannot_carry_is_refused_naming_the_field_and_nothing_is_sent()
    {
        Assert.Multiple(async () =>
        {
            Assert.That(await Refused(SetBilling(_agent, legalName: " ")), Does.Contain("LegalName"));
            Assert.That(await Refused(SetBilling(_agent, legalName: "\u0001")), Does.Contain("LegalName"));
            Assert.That(await Refused(SetBilling(_agent, number: "\u0001")), Does.Contain("RegistrationNumber"));
            Assert.That(await Refused(SetBilling(_agent, country: "GBR")), Does.Contain("Country"));
            Assert.That(await Refused(SetBilling(_agent, country: "G1")), Does.Contain("Country"));
            Assert.That(await Refused(SetBilling(_agent, email: "not-an-email")), Does.Contain("BillingEmail"));
            Assert.That(await Refused(SetBilling(_agent, postalCode: "\u0001")), Does.Contain("PostalCode"));
            Assert.That(await Refused(SetBilling(_agent, postalCode: new string('9', 17))), Does.Contain("PostalCode"));
            Assert.That(await Refused(SetBilling(_agent, state: "\u0001")), Does.Contain("State"));
        });
        Assert.That(Sent("set-billing-identity"), Is.Zero);
    }

    [Test]
    public async Task A_billing_identity_not_folded_says_not_confirmed()
    {
        _factory.Accounting.Applies = false;
        Assert.That(await Refused(SetBilling(_agent), HttpStatusCode.ServiceUnavailable), Does.Contain("get-account"));
        _factory.Accounting.Applies = true;
    }

    [Test]
    public async Task Each_stream_says_it_carries_a_grant_and_a_grant_told_reaches_the_account_and_the_feed()
    {
        _factory.Events.Tell(_person, "CashGranted", new JsonObject { ["grant_id"] = "g-1", ["amount"] = 1, ["balance"] = 1, ["reason"] = "beta credit" }, "g-1");
        _factory.Events.Tell(AdminFeed.Tenant, "CashGranted", new JsonObject { ["grant_id"] = "g-1", ["account"] = _person, ["granted_by"] = _admin }, "g-1");

        var own = await Testbed.ReadStreamAsync(_agent, $"/api/best/tenants/{_person}/events/stream?type=CashGranted", e => e.Count >= 1, TimeSpan.FromSeconds(8), "0");
        Assert.That(own.Select(e => e.Type()), Is.EqualTo(new[] { "CashGranted" }));
        var feed = await Testbed.ReadStreamAsync(_session, $"{Lane}/events/stream?type=CashGranted", e => e.Count >= 1, TimeSpan.FromSeconds(8), "0");
        Assert.That(feed.Select(e => e.Type()), Is.EqualTo(new[] { "CashGranted" }));
        Assert.That(BestEvents.Described, Does.Contain("CashGranted"));
        Assert.That(BestEvents.AdminDescribed, Does.Contain("CashGranted").And.Contain("granted_by"));
    }

    private Task<JsonElement> AccountCash(HttpClient client, string more = "") =>
        Query(client, "platform-001", $"get-account-cash?account={_person}{more}");

    [Test]
    public async Task An_administrators_agent_reads_what_an_account_holds_and_who_granted_each_fact()
    {
        var other = Guid.NewGuid().ToString();
        using var otherSession = _factory.WithAdminSession(other);
        await Created(Grant("beta-1", 25_000_000L));
        await Created(Grant("beta-2", 5_000_000L, client: otherSession));
        using var agent = _factory.WithKey(await Testbed.AdminKeyFor(_factory, _admin));

        var cash = await AccountCash(agent);
        var entries = cash.GetProperty("entries").EnumerateArray().ToList();
        Assert.Multiple(() =>
        {
            Assert.That(cash.GetProperty("account").GetString(), Is.EqualTo(_person));
            Assert.That(cash.GetProperty("currency").GetString(), Is.EqualTo("EUR"));
            Assert.That(cash.GetProperty("balance").GetInt64(), Is.EqualTo(30_000_000));
            Assert.That(cash.GetProperty("available").GetInt64(), Is.EqualTo(30_000_000));
            Assert.That(cash.GetProperty("changed_at").ValueKind, Is.EqualTo(JsonValueKind.String));
            Assert.That(entries.Select(e => e.GetProperty("ref").GetString()), Is.EqualTo(new[] { "beta-2", "beta-1" }));
            Assert.That(entries.Select(e => e.GetProperty("granted_by").GetString()), Is.EqualTo(new[] { other, _admin }));
            Assert.That(entries.Select(e => e.GetProperty("granted_by_self").GetBoolean()), Is.EqualTo(new[] { false, true }));
            Assert.That(cash.GetProperty("next").ValueKind, Is.EqualTo(JsonValueKind.Null));
        });

        var first = await AccountCash(_session, "&limit=1");
        Assert.That(first.GetProperty("entries").EnumerateArray().Single().GetProperty("ref").GetString(), Is.EqualTo("beta-2"));
        var second = await AccountCash(_session, $"&limit=1&after={Uri.EscapeDataString(first.GetProperty("next").GetString()!)}");
        Assert.That(second.GetProperty("entries").EnumerateArray().Single().GetProperty("ref").GetString(), Is.EqualTo("beta-1"));
        Assert.That(second.GetProperty("balance").GetInt64(), Is.EqualTo(30_000_000), "a page of the facts still reads the whole balance");
    }

    [Test]
    public async Task An_account_never_granted_any_and_a_closed_one_read_what_they_hold()
    {
        var never = await AccountCash(_session);
        Assert.Multiple(() =>
        {
            Assert.That(never.GetProperty("balance").GetInt64(), Is.Zero);
            Assert.That(never.GetProperty("changed_at").ValueKind, Is.EqualTo(JsonValueKind.Null));
            Assert.That(never.GetProperty("entries").GetArrayLength(), Is.Zero);
        });

        await Created(Grant());
        _factory.Accounting.Close(_person);
        Assert.That((await AccountCash(_session)).GetProperty("balance").GetInt64(), Is.EqualTo(25_000_000), "a closed account's cash can still be refunded, so it is still read");
    }

    [Test]
    public async Task An_accounts_own_credential_is_refused_and_an_unknown_or_the_fleets_account_is_refused_in_words()
    {
        var own = await _agent.GetAsync($"/api/best/tenants/{_person}/queries/get-account-cash?account={_person}");
        Assert.That(own.StatusCode, Is.AnyOf(HttpStatusCode.BadRequest, HttpStatusCode.Forbidden, HttpStatusCode.NotFound), await own.Content.ReadAsStringAsync());
        Assert.That((await _agent.GetAsync($"{Lane}/queries/get-account-cash?account={_person}")).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));

        Assert.Multiple(async () =>
        {
            Assert.That(await Refused(_session.GetAsync($"{Lane}/queries/get-account-cash")), Does.Contain("account"));
            Assert.That(await Refused(_session.GetAsync($"{Lane}/queries/get-account-cash?account=no-such-account")), Does.Contain("account").And.Contain("no account"));
            Assert.That(await Refused(_session.GetAsync($"{Lane}/queries/get-account-cash?account=fleet-001")), Does.Contain("account").And.Contain("fleet"));
            Assert.That(await Refused(_session.GetAsync($"{Lane}/queries/get-account-cash?account={_person}&from=yesterday")), Does.Contain("from"));
        });
    }

    [Test]
    public async Task A_store_that_cannot_answer_an_administrators_read_is_a_503()
    {
        _factory.Accounting.Readable = false;
        await Refused(_session.GetAsync($"{Lane}/queries/get-account-cash?account={_person}"), HttpStatusCode.ServiceUnavailable);
        _factory.Accounting.Readable = true;
    }

    [Test]
    public async Task Giving_an_account_cash_ends_by_reading_it_back()
    {
        var recipe = await Testbed.Json(await _session.GetAsync($"{Lane}/workflows/io.windlet.workflows.give-an-account-cash"));
        Assert.That(recipe.GetProperty("steps").EnumerateArray().Last().GetProperty("dataschema").GetString(), Does.EndWith("/queries/get-account-cash/1.0"));
    }
}
