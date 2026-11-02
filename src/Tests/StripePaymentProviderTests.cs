using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Stripe;
using Windlet.Contracts;
using Windlet.Contracts.Model;
using Windlet.Contracts.Model.Platform;
using Windlet.Payments;

namespace Windlet.Tests;

/// <summary>The adapter on a fake wire: what it asks the provider, what a notification signed as the provider signs says, and what a failure becomes.</summary>
[TestFixture]
public class StripePaymentProviderTests
{
    private const string Secret = "whsec_test_fixture";

    private sealed class Wire : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Path, string Query, string Body, string? Key)> Asked { get; } = [];
        public Func<HttpRequestMessage, (HttpStatusCode Status, string Json)> Answer { get; set; } = _ => (HttpStatusCode.OK, "{}");

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(token);
            Asked.Add((request.Method, request.RequestUri!.AbsolutePath, WebUtility.UrlDecode(request.RequestUri.Query), WebUtility.UrlDecode(body), request.Headers.TryGetValues("Idempotency-Key", out var keys) ? keys.Single() : null));
            var (status, json) = Answer(request);
            return new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }

    private Wire _wire = null!;

    [SetUp]
    public void SetUp() => _wire = new Wire();

    [TearDown]
    public void TearDown() => _wire.Dispose();

    private StripePaymentProvider Provider(bool automaticTax = true) => new(
        new StripeClient("rk_test_fake", httpClient: new SystemNetHttpClient(new HttpClient(_wire))),
        new PaymentsSettings { ApiKey = "rk_test_fake", WebhookSecret = Secret, AutomaticTax = automaticTax },
        NullLogger<StripePaymentProvider>.Instance);

    private static readonly BillingIdentity Identity = new("Dinuzzo Ltd", "12345678", ["1 High Street", "Floor 2", "London"], "GB", "bills@example.test", null);
    private static readonly BillingIdentity UsIdentity = new("Dinuzzo Inc", null, ["1 Market Street", "San Francisco"], "US", "bills@example.test", null, "94105", "CA");

    private static TopUpRequest Ask(string? number = "12345678") => new("start-top-up-t-1", "t", "cus_1", 5000, "EUR", number, "person-1", "https://site.test/ok", "https://site.test/no");

    private static string Signed(string body, string secret = Secret, long? at = null)
    {
        var stamp = (at ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds()).ToString();
        return $"t={stamp},v1={EventUtility.ComputeSignature(secret, stamp, body)}";
    }

    private static string Notification(string type, string data) =>
        "{\"id\":\"evt_1\",\"object\":\"event\",\"api_version\":\"2019-01-01\",\"created\":1793534400,\"type\":\"" + type + "\",\"data\":{\"object\":" + data + "}}";

    private const string PaidSession = """{"id":"cs_test_1","object":"checkout.session","payment_status":"paid","amount_subtotal":5000,"amount_total":6100,"currency":"eur","customer":"cus_1","invoice":"in_1","metadata":{"windlet_tenant":"t","windlet_by":"person-1"}}""";

    [Test]
    public async Task A_top_up_opens_a_payment_with_tax_on_top_an_invoice_and_who_it_is_for_under_its_key()
    {
        _wire.Answer = _ => (HttpStatusCode.OK, """{"id":"cs_test_1","object":"checkout.session","url":"https://pay.test/1","expires_at":1893456000}""");

        var opened = await Provider().OpenTopUpAsync(Ask());

        var asked = _wire.Asked.Single();
        Assert.Multiple(() =>
        {
            Assert.That((opened.PaymentRef, opened.Url, opened.ExpiresAt), Is.EqualTo(("cs_test_1", "https://pay.test/1", (DateTime?)new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc))));
            Assert.That(asked.Path, Is.EqualTo("/v1/checkout/sessions"));
            Assert.That(asked.Key, Is.EqualTo("start-top-up-t-1"));
            foreach (var part in new[]
                     {
                         "mode=payment", "customer=cus_1", "client_reference_id=t", "automatic_tax[enabled]=true", "invoice_creation[enabled]=true",
                         "line_items[0][price_data][unit_amount]=5000", "line_items[0][price_data][currency]=eur", "line_items[0][price_data][tax_behavior]=exclusive",
                         "metadata[windlet_tenant]=t", "metadata[windlet_by]=person-1", "payment_intent_data[metadata][windlet_tenant]=t", "payment_method_types[0]=card",
                         "invoice_creation[invoice_data][custom_fields][0][name]=Customer's registration number", "invoice_creation[invoice_data][custom_fields][0][value]=12345678"
                     })
                Assert.That(asked.Body, Does.Contain(part));
            Assert.That(asked.Body, Does.Not.Contain("customer_update"), "the billing identity is the only source of what the invoice names");
        });
    }

    [Test]
    public async Task An_identity_without_a_number_prints_none_and_tax_can_be_off_for_an_account_not_set_up_for_it()
    {
        _wire.Answer = _ => (HttpStatusCode.OK, """{"id":"cs_test_1","object":"checkout.session","url":"https://pay.test/1"}""");

        await Provider(automaticTax: false).OpenTopUpAsync(Ask(number: null));

        Assert.That(_wire.Asked.Single().Body, Does.Contain("automatic_tax[enabled]=false").And.Not.Contain("custom_fields"));
    }

    [Test]
    public async Task A_new_customer_is_created_under_a_key_of_the_tenant_with_the_same_parameters_and_then_takes_the_identity()
    {
        _wire.Answer = r => r.RequestUri!.AbsolutePath.EndsWith("/search")
            ? (HttpStatusCode.OK, """{"object":"search_result","data":[],"has_more":false}""")
            : (HttpStatusCode.OK, """{"id":"cus_1","object":"customer"}""");

        var customer = await Provider().SaveCustomerAsync("t", null, Identity);

        Assert.Multiple(() =>
        {
            Assert.That(customer, Is.EqualTo("cus_1"));
            Assert.That(_wire.Asked[0].Query, Does.Contain("metadata['windlet_tenant']:'t'"));
            Assert.That((_wire.Asked[1].Path, _wire.Asked[1].Key, _wire.Asked[1].Body), Is.EqualTo(("/v1/customers", (string?)"customer-t", "metadata[windlet_tenant]=t")));
            Assert.That(_wire.Asked[2].Path, Is.EqualTo("/v1/customers/cus_1"));
            foreach (var part in new[] { "name=Dinuzzo Ltd", "email=bills@example.test", "address[line1]=1 High Street", "address[line2]=Floor 2, London", "address[country]=GB" })
                Assert.That(_wire.Asked[2].Body, Does.Contain(part));
            Assert.That(_wire.Asked[2].Body.Split('&'), Does.Contain("address[postal_code]=").And.Contain("address[state]="), "none is sent empty, so what an earlier identity held is cleared");
        });
    }

    [Test]
    public async Task An_address_of_one_line_clears_the_second_line_an_earlier_identity_held()
    {
        _wire.Answer = _ => (HttpStatusCode.OK, """{"id":"cus_9","object":"customer"}""");

        await Provider().SaveCustomerAsync("t", "cus_9", Identity with { AddressLines = ["1 High Street"] });

        Assert.That(_wire.Asked.Single().Body.Split('&'), Does.Contain("address[line1]=1 High Street").And.Contain("address[line2]="));
    }

    [Test]
    public async Task A_postal_code_and_state_reach_the_customers_address()
    {
        _wire.Answer = _ => (HttpStatusCode.OK, """{"id":"cus_9","object":"customer"}""");

        await Provider().SaveCustomerAsync("t", "cus_9", UsIdentity);

        foreach (var part in new[] { "address[line1]=1 Market Street", "address[line2]=San Francisco", "address[postal_code]=94105", "address[state]=CA", "address[country]=US" })
            Assert.That(_wire.Asked.Single().Body, Does.Contain(part));
    }

    [Test]
    public async Task A_known_customer_is_only_updated()
    {
        _wire.Answer = _ => (HttpStatusCode.OK, """{"id":"cus_9","object":"customer"}""");

        Assert.That(await Provider().SaveCustomerAsync("t", "cus_9", Identity), Is.EqualTo("cus_9"));
        Assert.That(_wire.Asked.Single().Path, Is.EqualTo("/v1/customers/cus_9"));
    }

    [Test]
    public async Task A_payment_is_found_by_its_charge_only_when_a_top_up_opened_it()
    {
        _wire.Answer = _ => (HttpStatusCode.OK, $$"""{"object":"list","data":[{{PaidSession}}],"has_more":false}""");
        var found = await Provider().FindPaymentAsync("pi_1");
        Assert.That(found, Is.EqualTo(new PaymentSplit("cs_test_1", "t", 5000, 6100)));
        Assert.That(_wire.Asked.Single().Query, Does.Contain("payment_intent=pi_1"));

        _wire.Answer = _ => (HttpStatusCode.OK, """{"object":"list","data":[{"id":"cs_other","object":"checkout.session","amount_subtotal":1,"amount_total":1}],"has_more":false}""");
        Assert.That(await Provider().FindPaymentAsync("pi_2"), Is.Null);
    }

    [TestCase(HttpStatusCode.BadRequest, """{"error":{"type":"invalid_request_error","code":"customer_tax_location_invalid"}}""", PaymentFailure.TaxLocation)]
    [TestCase(HttpStatusCode.BadRequest, """{"error":{"type":"idempotency_error"}}""", PaymentFailure.ReusedId)]
    [TestCase(HttpStatusCode.Conflict, """{"error":{"type":"invalid_request_error","code":"idempotency_key_in_use"}}""", PaymentFailure.ReusedId)]
    [TestCase(HttpStatusCode.BadRequest, """{"error":{"type":"invalid_request_error","code":"stripe_tax_inactive","message":"Tax is not active"}}""", PaymentFailure.Unavailable)]
    public async Task A_failure_of_the_provider_comes_through_the_seam_in_its_terms(HttpStatusCode status, string json, PaymentFailure failure)
    {
        _wire.Answer = _ => (status, json);
        var thrown = await Assert.ThrowsAsync<PaymentProviderException>(() => Provider().OpenTopUpAsync(Ask()));
        Assert.That(thrown!.Failure, Is.EqualTo(failure));
    }

    [Test]
    public void A_paid_session_says_the_amount_before_tax_and_the_references()
    {
        var body = Notification("checkout.session.completed", PaidSession);
        var read = Provider().ReadNotification(body, Signed(body));
        Assert.That(read, Is.EqualTo(new PaymentConfirmed("evt_1", DateTimeOffset.FromUnixTimeSeconds(1793534400).UtcDateTime, "t", "cs_test_1", 5000, "EUR", "cus_1", "in_1", "person-1")));
    }

    [Test]
    public void A_session_not_paid_is_nothing_the_platform_takes()
    {
        var body = Notification("checkout.session.completed", PaidSession.Replace("\"paid\"", "\"unpaid\""));
        Assert.That(Provider().ReadNotification(body, Signed(body)), Is.TypeOf<PaymentNotificationIgnored>());
    }

    [TestCase("refund.created", """{"id":"re_1","object":"refund","amount":1220,"payment_intent":"pi_1","status":"pending","reason":"requested_by_customer","metadata":{"reason":"asked for"}}""", "re_1", 1220L, "asked for", true)]
    [TestCase("refund.created", """{"id":"re_1","object":"refund","amount":1220,"payment_intent":"pi_1","status":"succeeded","reason":"duplicate","metadata":{}}""", "re_1", 1220L, "duplicate", true)]
    [TestCase("refund.failed", """{"id":"re_1","object":"refund","amount":1220,"payment_intent":"pi_1","status":"failed"}""", "re_1", 1220L, "the refund failed", false)]
    [TestCase("charge.dispute.funds_withdrawn", """{"id":"dp_1","object":"dispute","amount":6100,"payment_intent":"pi_1","reason":"fraudulent"}""", "dp_1", 6100L, "the dispute was opened: fraudulent", true)]
    [TestCase("charge.dispute.funds_reinstated", """{"id":"dp_1","object":"dispute","amount":6100,"payment_intent":"pi_1"}""", "dp_1", 6100L, "the dispute was won", false)]
    public void What_left_a_charge_or_came_back_is_read_off_the_event(string type, string data, string reference, long cents, string reason, bool taken)
    {
        var body = Notification(type, data);
        var read = Provider().ReadNotification(body, Signed(body));
        var at = DateTimeOffset.FromUnixTimeSeconds(1793534400).UtcDateTime;
        Assert.That(read, Is.EqualTo(taken ? new PaymentTakenBack("evt_1", at, reference, "pi_1", cents, reason) : new PaymentGivenBack("evt_1", at, reference, "pi_1", cents, reason)));
    }

    [TestCase("""{"id":"re_1","object":"refund","amount":1220,"payment_intent":"pi_1","status":"canceled"}""")]
    [TestCase("""{"id":"re_1","object":"refund","amount":1220,"payment_intent":null,"status":"succeeded"}""")]
    public void A_refund_that_took_nothing_or_of_no_payment_is_nothing_the_platform_takes(string data)
    {
        var body = Notification("refund.created", data);
        Assert.That(Provider().ReadNotification(body, Signed(body)), Is.TypeOf<PaymentNotificationIgnored>());
    }

    [Test]
    public void An_event_it_does_not_take_is_named_for_the_log()
    {
        var body = Notification("customer.updated", """{"id":"cus_1","object":"customer"}""");
        Assert.That(((PaymentNotificationIgnored)Provider().ReadNotification(body, Signed(body))).Kind, Is.EqualTo("customer.updated"));
    }

    [Test]
    public void A_signature_that_does_not_hold_is_refused_whatever_it_is_missing()
    {
        var body = Notification("checkout.session.completed", PaidSession);
        var cases = new[]
        {
            null, "", "garbage", Signed(body, secret: "whsec_other"), Signed(body + " "),
            Signed(body, at: DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeSeconds())
        };
        foreach (var signature in cases)
            Assert.Throws<PaymentNotificationRefusedException>(() => Provider().ReadNotification(body, signature), signature ?? "null");
    }
}
