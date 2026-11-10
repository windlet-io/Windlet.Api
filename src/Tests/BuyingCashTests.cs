using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Windlet.Contracts;
using Windlet.Contracts.Model;
using Windlet.Services.Platform;

namespace Windlet.Tests;

/// <summary>
/// Buying cash on the surface (behavioralstate/spec#203, its second slice): a top-up opens a page and moves nothing, the provider's signed word brings the fact, once,
/// and a refund and a dispute take cash back. On the real pipeline over a fake of the provider's seam.
/// </summary>
[TestFixture]
public class BuyingCashTests
{
    private const string Lane = "/api/best/tenants/platform-001";
    private WindletServerFactory _factory = null!;
    private string _person = null!;
    private HttpClient _agent = null!, _session = null!, _anonymous = null!;
    private static readonly DateTime At = new(2026, 11, 1, 10, 0, 0, DateTimeKind.Utc);

    [SetUp]
    public async Task SetUp()
    {
        _factory = new WindletServerFactory();
        _person = Guid.NewGuid().ToString();
        _agent = _factory.WithKey(await Testbed.KeyFor(_factory, _person));
        _session = _factory.WithAdminSession(Guid.NewGuid().ToString());
        _anonymous = _factory.CreateClient();
    }

    [TearDown]
    public void TearDown()
    {
        _agent.Dispose();
        _session.Dispose();
        _anonymous.Dispose();
        _factory.Dispose();
    }

    private Task<HttpResponseMessage> SetBilling() =>
        _agent.PostAsync($"/api/best/tenants/{_person}/commands", Testbed.Envelope("set-billing-identity", "SetBillingIdentity", new
        {
            TenantId = _person, LegalName = "Dinuzzo Ltd", RegistrationNumber = "12345678", AddressLines = new[] { "1 High Street", "London" }, Country = "GB", BillingEmail = "bills@example.test"
        }));

    private Task<HttpResponseMessage> TopUp(object? amount = null) =>
        _agent.PostAsync($"/api/best/tenants/{_person}/commands", Testbed.Envelope("start-top-up", "StartTopUp", new { TenantId = _person, Amount = amount ?? 50_000_000L }));

    private Task<HttpResponseMessage> Refund(string payment = "pay-1", long? amount = null, string refund = "r-1") =>
        _session.PostAsync($"{Lane}/commands", Testbed.Envelope("refund-cash", "RefundCash", new { TenantId = _person, RefundId = refund, PaymentRef = payment, Amount = amount, Reason = "asked for by the customer" }));

    private Task<HttpResponseMessage> Notify(PaymentNotification notification, string signature = FakePayments.Signature)
    {
        var body = $"{{\"n\":\"{Guid.NewGuid()}\"}}";
        _factory.Payments.Notifications[body] = notification;
        return Post(body, signature);
    }

    private Task<HttpResponseMessage> Post(string body, string signature)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, PaymentWebhook.Path) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Add(_factory.Payments.SignatureHeader, signature);
        return _anonymous.SendAsync(request);
    }

    private static PaymentConfirmed Paid(string tenant, string payment = "pay-1", long cents = 5000) =>
        new($"evt-{payment}", At, tenant, payment, cents, "EUR", "cus_1", "in_1", tenant);

    private async Task Bought(string payment = "pay-1", long subtotal = 5000, long total = 6100)
    {
        await Ok(Notify(Paid(_person, payment, subtotal)));
        _factory.Payments.Payments[$"pi_{payment}"] = new PaymentSplit(payment, _person, subtotal, total);
    }

    private static async Task Ok(Task<HttpResponseMessage> sent)
    {
        var answer = await sent;
        Assert.That(answer.StatusCode, Is.EqualTo(HttpStatusCode.OK), await answer.Content.ReadAsStringAsync());
    }

    private static async Task<JsonElement> Created(Task<HttpResponseMessage> sent)
    {
        var answer = await sent;
        Assert.That(answer.StatusCode, Is.EqualTo(HttpStatusCode.Created), await answer.Content.ReadAsStringAsync());
        return await Testbed.Json(answer);
    }

    private static async Task<string> Refused(Task<HttpResponseMessage> sent, HttpStatusCode status = HttpStatusCode.BadRequest)
    {
        var answer = await sent;
        var body = await answer.Content.ReadAsStringAsync();
        Assert.That(answer.StatusCode, Is.EqualTo(status), body);
        return body;
    }

    private int Sent(string schema) => _factory.Accounting.Sent.Count(s => s.DataSchema!.ToString() == $"{schema}/1.0");

    private async Task<long> Balance()
    {
        var read = await _agent.GetAsync($"/api/best/tenants/{_person}/queries/get-cash");
        return (await Testbed.Json(read)).GetProperty("balance").GetInt64();
    }

    private async Task<JsonElement.ArrayEnumerator> History()
    {
        var read = await _agent.GetAsync($"/api/best/tenants/{_person}/queries/get-cash-history");
        return (await Testbed.Json(read)).GetProperty("entries").EnumerateArray();
    }

    [Test]
    public async Task A_top_up_without_a_billing_identity_is_refused_naming_it_and_how_to_set_it_and_asks_the_provider_nothing()
    {
        var refusal = await Refused(TopUp());
        Assert.Multiple(() =>
        {
            Assert.That(refusal, Does.Contain("billing_identity").And.Contain("set-billing-identity"));
            Assert.That(_factory.Payments.TopUps, Is.Empty);
            Assert.That(_factory.Payments.Customers, Is.Empty);
        });
    }

    [Test]
    public async Task A_top_up_answers_the_page_and_its_reference_copies_the_identity_to_the_customer_and_moves_no_cash()
    {
        await Created(SetBilling());

        var body = await Created(TopUp());

        var answer = body.GetProperty("answer");
        var request = _factory.Payments.TopUps.Single();
        Assert.Multiple(async () =>
        {
            Assert.That(answer.GetProperty("url").GetString(), Does.StartWith("https://pay.test/"));
            Assert.That(answer.GetProperty("payment_ref").GetString(), Is.Not.Empty);
            Assert.That(body.GetProperty("correlationId").GetString(), Is.EqualTo(answer.GetProperty("payment_ref").GetString()), "what CashBought is correlated by");
            Assert.That((answer.GetProperty("amount").GetInt64(), answer.GetProperty("currency").GetString()), Is.EqualTo((50_000_000L, "EUR")));
            Assert.That((request.Tenant, request.AmountCents, request.Currency, request.RegistrationNumber, request.By), Is.EqualTo((_person, 5000L, "EUR", (string?)"12345678", _person)));
            Assert.That(request.SuccessUrl, Is.EqualTo($"https://windlet.test/accounts/{_person}/bill"));
            Assert.That(_factory.Payments.Customers[_person].LegalName, Is.EqualTo("Dinuzzo Ltd"));
            Assert.That(await Balance(), Is.Zero);
            Assert.That(Sent("record-cash-bought"), Is.Zero);
        });
    }

    [Test]
    public async Task A_retry_of_the_same_command_id_asks_with_the_same_key()
    {
        await Created(SetBilling());
        var envelope = await Testbed.Envelope("start-top-up", "StartTopUp", new { TenantId = _person, Amount = 50_000_000L }).ReadAsStringAsync();

        await Created(_agent.PostAsync($"/api/best/tenants/{_person}/commands", new StringContent(envelope, Encoding.UTF8, "application/cloudevents+json")));
        await Created(_agent.PostAsync($"/api/best/tenants/{_person}/commands", new StringContent(envelope, Encoding.UTF8, "application/cloudevents+json")));

        Assert.That(_factory.Payments.TopUps.Select(t => t.IdempotencyKey).Distinct().Count(), Is.EqualTo(1));
    }

    [TestCase(4_990_000L, "between")]
    [TestCase(1_000_010_000L, "between")]
    [TestCase(50_000_001L, "whole cent")]
    public async Task An_amount_out_of_bounds_or_short_of_a_cent_is_refused_naming_it(long amount, string word)
    {
        await Created(SetBilling());
        var refusal = await Refused(TopUp(amount));
        Assert.Multiple(() =>
        {
            Assert.That(refusal, Does.Contain("Amount").And.Contain(word));
            Assert.That(_factory.Payments.TopUps, Is.Empty);
        });
    }

    [Test]
    public async Task The_bounds_are_a_platform_setting()
    {
        await Created(SetBilling());
        await Created(_session.PostAsync($"{Lane}/commands", Testbed.Envelope("set-platform-setting", "SetPlatformSetting", new { Name = PlatformSettings.FundingMaxTopUp, Value = "20000000" })));

        Assert.That(await Refused(TopUp(30_000_000L)), Does.Contain("20000000"));
        await Created(TopUp(20_000_000L));
    }

    [Test]
    public async Task The_bounds_never_cross_and_never_pass_what_one_charge_can_hold()
    {
        var set = (string name, string value) => _session.PostAsync($"{Lane}/commands", Testbed.Envelope("set-platform-setting", "SetPlatformSetting", new { Name = name, Value = value }));

        Assert.That(await Refused(set(PlatformSettings.FundingMinTopUp, "2000000000")), Does.Contain("Value").And.Contain("set the other first"));
        Assert.That(await Refused(set(PlatformSettings.FundingMaxTopUp, "4000000")), Does.Contain("Value").And.Contain("set the other first"));
        Assert.That(await Refused(set(PlatformSettings.FundingMaxTopUp, "1000000000000")), Does.Contain("Value"));
        Assert.That(await Refused(set(PlatformSettings.FundingMaxTopUp, "5000002")), Does.Contain("Value").And.Contain("whole cent"));
        await Created(set(PlatformSettings.FundingMaxTopUp, "999999990000"));
    }

    [Test]
    public async Task A_long_command_id_still_asks_with_a_key_the_provider_takes()
    {
        await Created(SetBilling());
        var envelope = new StringContent(JsonSerializer.Serialize(new
        {
            specversion = "1.0", id = new string('x', 400), source = "tests", type = "StartTopUp", datacontenttype = "application/json", dataschema = "start-top-up/1.0",
            data = new { TenantId = _person, Amount = 50_000_000L }
        }), System.Text.Encoding.UTF8, "application/cloudevents+json");

        await Created(_agent.PostAsync($"/api/best/tenants/{_person}/commands", envelope));

        Assert.That(_factory.Payments.TopUps.Single().IdempotencyKey.Length, Is.LessThanOrEqualTo(255));
    }

    [Test]
    public async Task A_refund_of_less_than_a_whole_cent_is_refused_naming_it()
    {
        await Bought();

        Assert.That(await Refused(Refund(amount: 14_999)), Does.Contain("Amount").And.Contain("whole cent"));
        Assert.That(Sent("refund-cash"), Is.Zero);
    }

    [TestCase(PaymentFailure.TaxLocation, HttpStatusCode.BadRequest, "PostalCode")]
    [TestCase(PaymentFailure.ReusedId, HttpStatusCode.BadRequest, "new id")]
    [TestCase(PaymentFailure.Unavailable, HttpStatusCode.ServiceUnavailable, "Nothing was charged")]
    public async Task What_the_provider_will_not_do_is_said_in_the_edges_words_never_its_own(PaymentFailure failure, HttpStatusCode status, string word)
    {
        await Created(SetBilling());
        _factory.Payments.Failing = failure;
        Assert.That(await Refused(TopUp(), status), Does.Contain(word));
    }

    [Test]
    public async Task A_paid_notification_brings_the_cash_before_tax_once_however_often_it_comes()
    {
        var paid = Paid(_person);
        await Ok(Notify(paid));
        await Ok(Notify(paid));
        await Ok(Notify(paid with { Id = "evt-other-delivery" }));

        var sent = (JsonObject)_factory.Accounting.Sent.First(s => s.DataSchema!.ToString() == "record-cash-bought/1.0").Data!;
        Assert.Multiple(async () =>
        {
            Assert.That(await Balance(), Is.EqualTo(50_000_000));
            Assert.That(sent["Amount"]!.GetValue<long>(), Is.EqualTo(50_000_000));
            Assert.That((sent["PaymentRef"]!.GetValue<string>(), sent["CustomerRef"]!.GetValue<string>(), sent["InvoiceRef"]!.GetValue<string>(), sent["Kind"]!.GetValue<string>()), Is.EqualTo(("pay-1", "cus_1", "in_1", "top-up")));
            Assert.That(sent[CommandSender.IdField]!.GetValue<string>(), Is.EqualTo(PaymentWebhook.SenderId));
            Assert.That((await History()).Count(), Is.EqualTo(1));
        });
    }

    [Test]
    public async Task A_forged_or_absent_signature_is_refused_and_appends_nothing()
    {
        var before = _factory.Accounting.Sent.Count;

        await Refused(Notify(Paid(_person), "forged"));
        var request = new HttpRequestMessage(HttpMethod.Post, PaymentWebhook.Path) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
        await Refused(_anonymous.SendAsync(request));

        Assert.Multiple(async () =>
        {
            Assert.That(_factory.Accounting.Sent, Has.Count.EqualTo(before));
            Assert.That(await Balance(), Is.Zero);
        });
    }

    [Test]
    public async Task A_notification_the_platform_does_not_take_or_for_no_account_of_its_own_is_answered_and_records_nothing()
    {
        await Ok(Notify(new PaymentNotificationIgnored("evt-x", At, "customer.updated")));
        await Ok(Notify(Paid(_person) with { Tenant = null }));
        await Ok(Notify(new PaymentTakenBack("evt-y", At, "re_x", "pi_not_ours", 100, "refunded")));

        Assert.Multiple(() =>
        {
            Assert.That(Sent("record-cash-bought"), Is.Zero);
            Assert.That(Sent("record-cash-taken-back"), Is.Zero);
        });
    }

    [Test]
    public async Task A_broken_bus_answers_503_so_the_provider_sends_it_again_and_it_counts_then()
    {
        var paid = Paid(_person);
        _factory.Accounting.Sending = false;
        await Refused(Notify(paid), HttpStatusCode.ServiceUnavailable);
        _factory.Accounting.Sending = true;
        await Ok(Notify(paid));

        Assert.That(await Balance(), Is.EqualTo(50_000_000));
    }

    [Test]
    public async Task A_refund_takes_back_its_share_of_the_cash_before_tax_rounded_down_once()
    {
        await Bought();
        var refund = new PaymentTakenBack("evt-re", At, "re_1", "pi_pay-1", 1220, "asked for by the customer");

        await Ok(Notify(refund));
        await Ok(Notify(refund));

        var taken = (await History()).Single(f => f.GetProperty("type").GetString() == "CashTakenBack");
        Assert.Multiple(async () =>
        {
            Assert.That(await Balance(), Is.EqualTo(40_000_000));
            Assert.That((taken.GetProperty("ref").GetString(), taken.GetProperty("payment_ref").GetString(), taken.GetProperty("amount").GetInt64(), taken.GetProperty("reason").GetString()), Is.EqualTo(("re_1", "pay-1", -10_000_000L, "asked for by the customer")));
        });
    }

    [Test]
    public async Task All_that_a_charge_paid_is_all_the_cash_it_bought_and_a_rounding_never_takes_more()
    {
        var split = new PaymentSplit("p", "t", 3333, 4066);
        Assert.Multiple(() =>
        {
            Assert.That(PaymentWebhook.CashOf(4066, split), Is.EqualTo(33_330_000));
            Assert.That(PaymentWebhook.CashOf(1, split), Is.EqualTo(8_197));
            Assert.That(PaymentWebhook.CashOf(1, split with { TotalCents = 0 }), Is.Zero);
        });
    }

    [Test]
    public async Task A_lost_dispute_can_leave_the_balance_below_zero_and_a_won_one_restores_it_each_once()
    {
        await Bought();
        await Ok(Notify(new PaymentTakenBack("evt-re", At, "re_1", "pi_pay-1", 2440, "refunded")));
        var withdrawn = new PaymentTakenBack("evt-dw", At, "dp_1", "pi_pay-1", 6100, "the dispute was opened: fraudulent");

        await Ok(Notify(withdrawn));
        await Ok(Notify(withdrawn));
        Assert.That(await Balance(), Is.EqualTo(-20_000_000));

        var won = new PaymentGivenBack("evt-dr", At, "dp_1", "pi_pay-1", 6100, "the dispute was won");
        await Ok(Notify(won));
        await Ok(Notify(won));
        Assert.That(await Balance(), Is.EqualTo(30_000_000));
    }

    [Test]
    public async Task What_comes_back_before_what_left_was_told_still_counts_once()
    {
        await Bought();

        await Ok(Notify(new PaymentGivenBack("evt-rf", At, "re_1", "pi_pay-1", 6100, "the refund failed")));
        await Ok(Notify(new PaymentTakenBack("evt-rc", At, "re_1", "pi_pay-1", 6100, "refunded")));

        Assert.That(await Balance(), Is.EqualTo(50_000_000));
    }

    [Test]
    public async Task Refund_cash_goes_to_the_component_for_a_payment_the_account_bought_and_only_what_is_left_of_it()
    {
        await Bought();

        await Created(Refund(amount: 20_000_000));
        var sent = (JsonObject)_factory.Accounting.Sent.Last(s => s.DataSchema!.ToString() == "refund-cash/1.0").Data!;
        Assert.That((sent["PaymentRef"]!.GetValue<string>(), sent["Amount"]!.GetValue<long>(), sent[CommandSender.KindField]!.GetValue<string>()), Is.EqualTo(("pay-1", 20_000_000L, CommandSender.Admin)));

        await Ok(Notify(new PaymentTakenBack("evt-re", At, "re_1", "pi_pay-1", 2440, "asked for")));
        Assert.That(await Refused(Refund(amount: 30_010_000, refund: "r-2")), Does.Contain("Amount").And.Contain("30000000"));
        Assert.That(await Refused(Refund(payment: "pay-2", refund: "r-3")), Does.Contain("PaymentRef"));
        Assert.That(Sent("refund-cash"), Is.EqualTo(1));

        await Ok(Notify(new PaymentGivenBack("evt-rf", At, "re_1", "pi_pay-1", 2440, "the refund failed")));
        await Created(Refund(amount: 50_000_000, refund: "r-4"));
    }

    [Test]
    public async Task All_taken_back_leaves_nothing_to_refund()
    {
        await Bought();
        await Ok(Notify(new PaymentTakenBack("evt-dw", At, "dp_1", "pi_pay-1", 6100, "the dispute was opened")));

        Assert.That(await Refused(Refund()), Does.Contain("nothing is left"));
    }

    [Test]
    public async Task A_person_or_their_agent_cannot_send_a_money_fact_or_a_refund()
    {
        var offered = await (await _agent.GetAsync($"/api/best/tenants/{_person}/commands")).Content.ReadAsStringAsync();
        Assert.That(offered, Does.Contain("start-top-up").And.Contain("open-payment-portal").And.Not.Contain("refund-cash").And.Not.Contain("record-cash"));
        await Refused(_agent.PostAsync($"/api/best/tenants/{_person}/commands", Testbed.Envelope("record-cash-bought", "RecordCashBought", new
        {
            TenantId = _person, PaymentRef = "free", Amount = 1_000_000_000L, Currency = "EUR", Kind = "top-up", CustomerRef = "c", BoughtBy = _person, At = "2026-11-01T10:00:00Z"
        })));
        Assert.That(Sent("record-cash-bought"), Is.Zero);
    }

    [Test]
    public async Task A_workspaces_member_may_start_a_top_up_and_only_its_owner_opens_the_portal()
    {
        const string ownerEmail = "owner@example.test", memberEmail = "member@example.test";
        _factory.Accounting.SetEmail(_person, ownerEmail);
        var memberId = Guid.NewGuid().ToString();
        var memberKey = await Testbed.KeyFor(_factory, memberId);
        _factory.Accounting.SetEmail(memberId, memberEmail);
        using var member = _factory.WithKey(memberKey);
        var workspace = (await Created(_agent.PostAsync($"/api/best/tenants/{_person}/commands", Testbed.Envelope("create-workspace", "CreateWorkspace", new { TenantId = _person, Name = "Team" })))).GetProperty("id").GetString()!;
        await Created(_agent.PostAsync($"/api/best/tenants/{workspace}/commands", Testbed.Envelope("invite-member", "InviteMember", new { TenantId = workspace, Email = memberEmail })));
        var waiting = await Testbed.Json(await _agent.GetAsync($"/api/best/tenants/{workspace}/queries/list-workspace-members"));
        var invitation = waiting.GetProperty("invitations").EnumerateArray().Single().GetProperty("invitation_id").GetString()!;
        await Created(member.PostAsync($"/api/best/tenants/{memberId}/commands", Testbed.Envelope("accept-invitation", "AcceptInvitation", new { TenantId = memberId, InvitationId = invitation })));
        await Created(_agent.PostAsync($"/api/best/tenants/{workspace}/commands", Testbed.Envelope("set-billing-identity", "SetBillingIdentity", new
        {
            TenantId = workspace, LegalName = "Team Ltd", AddressLines = new[] { "1 High Street" }, Country = "GB", BillingEmail = "bills@example.test"
        })));

        Assert.That((await member.GetAsync($"/api/best/tenants/{workspace}/workflows/io.windlet.workflows.buy-cash")).StatusCode, Is.EqualTo(HttpStatusCode.OK), "a member is walked to it too");
        await Created(member.PostAsync($"/api/best/tenants/{workspace}/commands", Testbed.Envelope("start-top-up", "StartTopUp", new { TenantId = workspace, Amount = 50_000_000L })));
        Assert.That(_factory.Payments.TopUps.Single().By, Is.EqualTo(memberId), "who started it, on a workspace's purchase");
        await Refused(member.PostAsync($"/api/best/tenants/{workspace}/commands", Testbed.Envelope("open-payment-portal", "OpenPaymentPortal", new { TenantId = workspace })), HttpStatusCode.Forbidden);
        await Ok(Notify(Paid(workspace)));
        await Created(_agent.PostAsync($"/api/best/tenants/{workspace}/commands", Testbed.Envelope("open-payment-portal", "OpenPaymentPortal", new { TenantId = workspace })));
    }

    [Test]
    public async Task The_portal_is_refused_in_words_before_any_purchase_and_opens_the_customer_after_one()
    {
        var portal = () => _agent.PostAsync($"/api/best/tenants/{_person}/commands", Testbed.Envelope("open-payment-portal", "OpenPaymentPortal", new { TenantId = _person }));
        Assert.That(await Refused(portal()), Does.Contain("start-top-up"));
        await Created(SetBilling());
        await Created(TopUp());
        Assert.That(await Refused(portal()), Does.Contain("start-top-up"), "a page opened and not paid is no purchase, though the customer exists");

        await Bought();

        var answer = (await Created(portal())).GetProperty("answer");
        Assert.Multiple(() =>
        {
            Assert.That(answer.GetProperty("url").GetString(), Is.EqualTo("https://portal.test/cus_1"));
            Assert.That(_factory.Payments.Portals.Single(), Is.EqualTo($"cus_1 https://windlet.test/accounts/{_person}/bill"));
        });
    }

    [Test]
    public void A_notifications_body_holds_a_customers_details_and_is_never_logged()
    {
        Assert.That(Windlet.Api.Middleware.RequestLoggingMiddleware.IsSecretBearing(PaymentWebhook.Path), Is.True);
    }

    [Test]
    public async Task Get_cash_never_serves_the_customer()
    {
        await Bought();
        var read = await (await _agent.GetAsync($"/api/best/tenants/{_person}/queries/get-cash")).Content.ReadAsStringAsync();
        Assert.That(read, Does.Not.Contain("cus_1"));
    }

    [Test]
    public async Task The_surface_never_names_the_provider()
    {
        foreach (var path in new[] { "commands", "workflows" })
            Assert.That(await (await _agent.GetAsync($"/api/best/tenants/{_person}/{path}")).Content.ReadAsStringAsync(), Does.Not.Contain("tripe"), path);
        foreach (var schema in new[] { "start-top-up", "open-payment-portal" })
            Assert.That(await (await _agent.GetAsync($"/api/best/tenants/{_person}/commands/{schema}/1.0")).Content.ReadAsStringAsync(), Does.Not.Contain("tripe"), schema);
    }

    [Test]
    public async Task The_recipe_walks_a_person_to_a_top_up()
    {
        var recipe = await Testbed.Json(await _agent.GetAsync($"/api/best/tenants/{_person}/workflows/io.windlet.workflows.buy-cash"));
        Assert.That(recipe.ToString(), Does.Contain("start-top-up").And.Contain("CashBought").And.Contain("set-billing-identity").And.Contain("get-cash"));
    }

    [Test]
    public async Task A_host_without_the_providers_key_offers_none_of_it_and_has_no_webhook()
    {
        using var dark = new WindletServerFactory();
        dark.Settings["Payments:ApiKey"] = "";
        using var agent = dark.WithKey(await Testbed.KeyFor(dark, _person));
        using var anonymous = dark.CreateClient();
        var request = new HttpRequestMessage(HttpMethod.Post, PaymentWebhook.Path) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
        request.Headers.Add(dark.Payments.SignatureHeader, FakePayments.Signature);
        Assert.Multiple(async () =>
        {
            Assert.That(await (await agent.GetAsync($"/api/best/tenants/{_person}/commands")).Content.ReadAsStringAsync(), Does.Not.Contain("\"schema\":\"start-top-up\"").And.Not.Contain("\"schema\":\"set-billing-identity\""));
            Assert.That((await agent.GetAsync($"/api/best/tenants/{_person}/workflows/io.windlet.workflows.buy-cash")).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
            var queries = await (await agent.GetAsync($"/api/best/tenants/{_person}/queries")).Content.ReadAsStringAsync();
            Assert.That(queries, Does.Not.Contain("\"schema\":\"get-cash\"").And.Not.Contain("\"schema\":\"get-cash-history\""), "a host that charges nothing shows no cash");
            foreach (var recipe in new[] { "see-your-cash", "see-your-invoices", "set-who-your-invoices-name" })
                Assert.That((await agent.GetAsync($"/api/best/tenants/{_person}/workflows/io.windlet.workflows.{recipe}")).StatusCode, Is.EqualTo(HttpStatusCode.NotFound), recipe);
            Assert.That((await agent.PostAsync($"/api/best/tenants/{_person}/commands", Testbed.Envelope("start-top-up", "StartTopUp", new { TenantId = _person, Amount = 50_000_000L }))).StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
        });
    }

    [TestCase("rk_test_x", "", true)]
    [TestCase("rk_live_x", "whsec_x", true)]
    [TestCase("rk_test_x", "whsec_x", false)]
    [TestCase("", "", false)]
    public void A_host_refuses_to_start_on_a_key_it_could_not_verify_for_or_a_live_key_in_development(string key, string secret, bool refused)
    {
        var settings = new PaymentsSettings { ApiKey = key, WebhookSecret = secret };
        Assert.That(settings.Refusal(development: true) is not null, Is.EqualTo(refused));
    }

    [Test]
    public void A_live_key_with_its_secret_starts_a_host_that_is_not_for_development()
    {
        Assert.That(new PaymentsSettings { ApiKey = "rk_live_x", WebhookSecret = "whsec_x" }.Refusal(development: false), Is.Null);
    }
}
