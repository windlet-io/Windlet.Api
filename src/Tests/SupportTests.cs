using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Windlet.Contracts.Model.Platform;

namespace Windlet.Tests;

/// <summary>
/// The support thread on the surface (behavioralstate/spec#230): a person or their agent writes, an administrator or their agent reads who
/// waits and answers, each on their own lane, and what the person reads never names who answered.
/// </summary>
[TestFixture]
public class SupportTests
{
    private const string Lane = "/api/best/tenants/platform-001";
    private WindletServerFactory _factory = null!;
    private string _admin = null!, _person = null!, _other = null!;
    private HttpClient _agent = null!, _session = null!, _adminSession = null!;

    [SetUp]
    public async Task SetUp()
    {
        _factory = new WindletServerFactory();
        _admin = Guid.NewGuid().ToString();
        _person = Guid.NewGuid().ToString();
        _other = Guid.NewGuid().ToString();
        _agent = _factory.WithKey(await Testbed.KeyFor(_factory, _person));
        _session = _factory.WithSession(_person);
        _adminSession = _factory.WithAdminSession(_admin);
    }

    [TearDown]
    public void TearDown()
    {
        _agent.Dispose();
        _session.Dispose();
        _adminSession.Dispose();
        _factory.Dispose();
    }

    private static string NewId() => Guid.NewGuid().ToString();

    private Task<HttpResponseMessage> Write(HttpClient? client = null, string? id = null, string words = "my job never started", string? tenant = null, object? extra = null)
    {
        var data = new Dictionary<string, object?> { ["TenantId"] = tenant ?? _person, ["FeedbackId"] = id ?? NewId(), ["Message"] = words };
        foreach (var (key, value) in (extra as Dictionary<string, object?>) ?? []) data[key] = value;
        return (client ?? _agent).PostAsync($"/api/best/tenants/{tenant ?? _person}/commands", Testbed.Envelope("submit-feedback", "SubmitFeedback", data));
    }

    private Task<HttpResponseMessage> Answer(HttpClient? client = null, string? id = null, string words = "looking now", string? account = null, string lane = Lane) =>
        (client ?? _adminSession).PostAsync($"{lane}/commands", Testbed.Envelope("submit-support-reply", "SubmitSupportReply", new { TenantId = account ?? _person, ReplyId = id ?? NewId(), Message = words }));

    private static async Task<JsonElement> Query(HttpClient client, string tenant, string query)
    {
        var read = await client.GetAsync($"/api/best/tenants/{tenant}/queries/{query}");
        Assert.That(read.StatusCode, Is.EqualTo(HttpStatusCode.OK), await read.Content.ReadAsStringAsync());
        return await Testbed.Json(read);
    }

    private Task<JsonElement> Thread() => Query(_agent, _person, "get-support-thread");
    private Task<JsonElement> AdminThread() => Query(_adminSession, "platform-001", $"get-account-support-thread?account={_person}");
    private int Sent(string schema) => _factory.Accounting.Sent.Count(s => s.DataSchema!.ToString() == $"{schema}/1.0");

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
    public async Task A_person_and_their_agent_write_and_read_the_conversation_with_what_was_attached_kept_for_the_administrators()
    {
        await Created(Write(_session, words: "first, from the page", extra: new Dictionary<string, object?>
        {
            ["Page"] = "/accounts/a/orders", ["Context"] = new Dictionary<string, string> { ["pageTitle"] = "Orders" }, ["Trail"] = new[] { "09:00:00 open orders" }
        }));
        await Created(Write(_agent, words: "line one\nline two, from the agent"));

        var thread = await Thread();
        var messages = thread.GetProperty("messages");
        Assert.Multiple(() =>
        {
            Assert.That(messages.GetArrayLength(), Is.EqualTo(2));
            Assert.That(messages[0].GetProperty("message").GetString(), Is.EqualTo("first, from the page"));
            Assert.That(messages[0].GetProperty("page").GetString(), Is.EqualTo("/accounts/a/orders"));
            Assert.That(messages[1].GetProperty("message").GetString(), Is.EqualTo("line one\nline two, from the agent"), "the lines are kept");
            Assert.That(messages[1].GetProperty("author").GetString(), Is.EqualTo("user"));
            Assert.That(thread.GetProperty("last_author").GetString(), Is.EqualTo("user"));
            Assert.That(messages[0].TryGetProperty("context", out _), Is.False, "what the client attached is the administrators' reading");
        });

        var feedbacks = (await Query(_adminSession, "platform-001", $"list-feedbacks?account={_person}")).GetProperty("feedbacks");
        var first = feedbacks.EnumerateArray().Single(f => f.GetProperty("message").GetString() == "first, from the page");
        Assert.Multiple(() =>
        {
            Assert.That(first.GetProperty("account").GetString(), Is.EqualTo(_person));
            Assert.That(first.GetProperty("context").GetProperty("pageTitle").GetString(), Is.EqualTo("Orders"));
            Assert.That(first.GetProperty("trail")[0].GetString(), Is.EqualTo("09:00:00 open orders"));
            Assert.That(feedbacks.GetArrayLength(), Is.EqualTo(2));
        });
    }

    [Test]
    public async Task The_same_id_counts_once_and_with_other_words_is_refused_naming_it_and_an_id_answered_cannot_be_reused()
    {
        var id = NewId();
        await Created(Write(id: id));
        await Created(Write(id: id.ToUpperInvariant()));
        Assert.That(Sent("submit-feedback"), Is.EqualTo(1), "answered as the first was, nothing sent");

        Assert.That(await Refused(Write(id: id, words: "other words")), Does.Contain("FeedbackId"));
        Assert.That(Sent("submit-feedback"), Is.EqualTo(1));
        Assert.That((await Thread()).GetProperty("messages").GetArrayLength(), Is.EqualTo(1));

        Assert.That(await Refused(Answer(id: id)), Does.Contain("ReplyId"), "a person's message is not an answer");
    }

    [Test]
    public async Task Past_twenty_unanswered_it_is_refused_in_words_and_an_answer_opens_the_thread_again()
    {
        for (var i = 0; i < SupportThread.MaxUnanswered; i++) await Created(Write(words: $"message {i}"));
        Assert.That(await Refused(Write(words: "one too many")), Does.Contain("20").And.Contain("unanswered"));
        Assert.That(Sent("submit-feedback"), Is.EqualTo(SupportThread.MaxUnanswered));

        await Created(Answer());
        await Created(Write(words: "thanks"));
    }

    [Test]
    public async Task A_workspaces_route_is_refused_naming_the_persons_own_and_an_account_not_open_in_words()
    {
        await Created(_agent.PostAsync($"/api/best/tenants/{_person}/commands", Testbed.Envelope("create-workspace", "CreateWorkspace", new { TenantId = _person, Name = "Acme" })));
        var made = (await Query(_agent, _person, "list-workspaces")).GetProperty("workspaces")[0].GetProperty("workspace_id").GetString()!;

        Assert.That(await Refused(Write(tenant: made), HttpStatusCode.Forbidden), Does.Contain(_person));
        Assert.That(await Refused(Answer(account: made)), Does.Contain("TenantId"), "a workspace has no thread to answer on");
        Assert.That(await Refused(Answer(account: "nobody")), Does.Contain("TenantId"));

        _factory.Accounting.Close(_person);
        Assert.That(await Refused(Answer()), Does.Contain("TenantId"));
    }

    [Test]
    public async Task An_administrator_reads_who_waits_the_longest_first_and_answers_as_themselves()
    {
        var other = _factory.WithKey(await Testbed.KeyFor(_factory, _other));
        await Created(Write(words: "first in"));
        await Created(Write(other, words: "second in", tenant: _other));

        var open = await Query(_adminSession, "platform-001", "list-open-support-threads");
        var threads = open.GetProperty("threads");
        Assert.Multiple(() =>
        {
            Assert.That(open.GetProperty("waiting").GetInt32(), Is.EqualTo(2));
            Assert.That(threads[0].GetProperty("account").GetString(), Is.EqualTo(_person), "the longest wait first");
            Assert.That(threads[0].GetProperty("last_message").GetString(), Is.EqualTo("first in"));
            Assert.That(threads[0].GetProperty("unanswered").GetInt32(), Is.EqualTo(1));
            Assert.That(threads[0].TryGetProperty("email", out _), Is.False);
        });

        var reply = NewId();
        await Created(Answer(id: reply));
        await Created(Answer(id: reply));
        Assert.That(Sent("submit-support-reply"), Is.EqualTo(1), "a retry is safe");
        Assert.That(await Refused(Answer(id: reply, words: "other words")), Does.Contain("ReplyId"));
        var sent = (JsonObject)_factory.Accounting.Sent.Last(s => s.DataSchema!.ToString() == "submit-support-reply/1.0").Data!;
        Assert.That((sent["SenderId"]!.GetValue<string>(), sent["SenderKind"]!.GetValue<string>()), Is.EqualTo((_admin, "admin")), "who answered is the sender, never a field");

        var after = await Query(_adminSession, "platform-001", "list-open-support-threads");
        Assert.That(after.GetProperty("threads").EnumerateArray().Select(t => t.GetProperty("account").GetString()), Is.EqualTo(new[] { _other }), "answered, no longer waiting");

        var theirs = await AdminThread();
        var answer = theirs.GetProperty("messages")[1];
        Assert.Multiple(() =>
        {
            Assert.That(answer.GetProperty("author").GetString(), Is.EqualTo("support"));
            Assert.That(answer.GetProperty("answered_by").GetString(), Is.EqualTo(_admin));
            Assert.That(answer.GetProperty("answered_by_self").GetBoolean(), Is.True);
            Assert.That(answer.GetProperty("email").ValueKind, Is.EqualTo(JsonValueKind.Null), "still waiting");
            Assert.That(theirs.GetProperty("messages")[0].GetProperty("answered_by").ValueKind, Is.EqualTo(JsonValueKind.Null));
            Assert.That(theirs.GetProperty("last_author").GetString(), Is.EqualTo("support"));
        });

        var read = (await Thread()).GetRawText();
        Assert.That(read, Does.Contain("looking now").And.Not.Contain(_admin).And.Not.Contain("answered_by"), "the person is answered by Windlet");
    }

    [Test]
    public async Task An_administrators_agent_answers_on_its_own_key_and_is_told_it_is_not_them_when_another_wrote()
    {
        await Created(Write());
        await Created(Answer());
        using var adminAgent = _factory.WithKey(await Testbed.AdminKeyFor(_factory, Guid.NewGuid().ToString()));
        Assert.That((await Query(adminAgent, "platform-001", $"get-account-support-thread?account={_person}")).GetProperty("messages")[1].GetProperty("answered_by_self").GetBoolean(), Is.False);
        await Created(Answer(adminAgent, words: "and from an agent"));
        Assert.That((await AdminThread()).GetProperty("messages").GetArrayLength(), Is.EqualTo(3));
    }

    [Test]
    public async Task An_accounts_credential_is_refused_all_of_the_administrators_lane_and_a_person_never_sends_the_email()
    {
        await Created(Write());
        await Refused(Answer(_agent), HttpStatusCode.Unauthorized);
        await Refused(Answer(_agent, lane: $"/api/best/tenants/{_person}"));
        foreach (var query in new[] { "list-open-support-threads", $"get-account-support-thread?account={_person}", "list-feedbacks" })
        {
            var read = await _agent.GetAsync($"{Lane}/queries/{query}");
            Assert.That(read.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), query);
            Assert.That((await _agent.GetAsync($"/api/best/tenants/{_person}/queries/{query}")).IsSuccessStatusCode, Is.False, query);
        }

        var offered = await _agent.GetStringAsync($"/api/best/tenants/{_person}/commands");
        Assert.That(offered, Does.Contain("submit-feedback").And.Not.Contain("submit-support-reply").And.Not.Contain("send-support-reply-email"));
        var queries = await _agent.GetStringAsync($"/api/best/tenants/{_person}/queries");
        Assert.That(queries, Does.Contain("get-support-thread").And.Not.Contain("list-open-support-threads").And.Not.Contain("list-unsent-support-replies"));
        Assert.That((await _agent.PostAsync($"/api/best/tenants/{_person}/commands", Testbed.Envelope("send-support-reply-email", "SendSupportReplyEmail", new { TenantId = _person, ReplyId = NewId() }))).IsSuccessStatusCode, Is.False);
    }

    [Test]
    public async Task The_platform_lists_each_answer_not_yet_emailed_and_its_command_settles_it()
    {
        await Created(Write());
        var (sent, waiting) = (NewId(), NewId());
        await Created(Answer(id: sent));
        await Created(Answer(id: waiting));

        using var platform = _factory.AsPlatform();
        var unsent = (await Query(platform, "platform-001", "list-unsent-support-replies")).GetProperty("replies");
        Assert.That(unsent.EnumerateArray().Select(r => r.GetProperty("reply_id").GetString()), Is.EqualTo(new[] { sent, waiting }), "oldest first");
        Assert.That(unsent[0].GetProperty("account").GetString(), Is.EqualTo(_person));

        await Created(platform.PostAsync($"/api/best/tenants/{_person}/commands", Testbed.Envelope("send-support-reply-email", "SendSupportReplyEmail", new { TenantId = _person, ReplyId = sent })));
        Assert.That((await Query(platform, "platform-001", "list-unsent-support-replies")).GetProperty("replies").EnumerateArray().Select(r => r.GetProperty("reply_id").GetString()), Is.EqualTo(new[] { waiting }));
        Assert.That((await AdminThread()).GetProperty("messages").EnumerateArray().Single(m => m.GetProperty("id").GetString() == sent).GetProperty("email").GetString(), Is.EqualTo("sent"));

        _factory.Accounting.Close(_person);
        Assert.That((await Query(platform, "platform-001", "list-unsent-support-replies")).GetProperty("replies").GetArrayLength(), Is.Zero, "the closed account's answer waits for nothing");
        var messages = (await AdminThread()).GetProperty("messages").EnumerateArray().ToList();
        Assert.That(messages.Single(m => m.GetProperty("id").GetString() == waiting).GetProperty("email").GetString(), Is.EqualTo("closed"), "never read as still waiting");
        Assert.That(messages.Single(m => m.GetProperty("id").GetString() == sent).GetProperty("email").GetString(), Is.EqualTo("sent"));
    }

    [Test]
    public async Task No_email_address_is_on_any_read_of_the_admin_lane()
    {
        _factory.Accounting.SetEmail(_person, "person@example.test");
        await Created(Write());
        await Created(Answer());

        foreach (var query in new[] { "list-open-support-threads", $"get-account-support-thread?account={_person}", "list-feedbacks" })
            Assert.That((await Query(_adminSession, "platform-001", query)).GetRawText(), Does.Not.Contain("person@example.test"), query);
    }

    [Test]
    public async Task A_message_not_yet_read_back_is_a_503_and_sending_it_again_counts_once()
    {
        _factory.Accounting.Applies = false;
        var id = NewId();
        await Refused(Write(id: id), HttpStatusCode.ServiceUnavailable);
        _factory.Accounting.Deliver();
        await Created(Write(id: id));
        Assert.That((await Thread()).GetProperty("messages").GetArrayLength(), Is.EqualTo(1));
    }

    [Test]
    public async Task A_message_too_long_blank_or_with_a_query_string_is_refused_by_name_and_nothing_is_sent()
    {
        Assert.That(await Refused(Write(words: "   ")), Does.Contain("Message"));
        Assert.That(await Refused(Write(words: new string('x', 4001))), Does.Contain("Message"));
        Assert.That(await Refused(Write(id: "not-a-uuid")), Does.Contain("FeedbackId"));
        Assert.That(await Refused(Write(extra: new Dictionary<string, object?> { ["Page"] = "/accounts?token=secret" })), Does.Contain("Page"));
        Assert.That(Sent("submit-feedback"), Is.Zero);
    }
}
