"""A CONVERSATION WITH THE PEOPLE WHO RUN WINDLET, WITH best-cli, AS OUTSIDERS: Windlet.Api on the testbed over Accounting and the Synchroniser (Windlet.Ui#120).

A renter, signed in with `best login` on their own account, writes with `submit-feedback`, reads it back on `get-support-thread` and hears it on
their event stream. An administrator's agent, signed in the same way on the admin manifest, sees who waits on `list-open-support-threads` (the
longest wait first, and an unanswered thread's words only on `get-account-support-thread`, with what the client attached) and answers with
`submit-support-reply`, naming nobody to the person: the renter reads an answer by `support`, on their thread and on their stream, and the feed
says who answered. The same message again appends nothing; what a message cannot take is refused in words naming the field; words that are not
theirs to read are refused. The answer waits on `list-unsent-support-replies` for its email, and the platform's credential sends
`send-support-reply-email`: with no provider on the testbed nothing leaves, so the lane asserts it stays unsent, then that closing the account
ends the waiting.

Everything goes through `best`. What stands in for what no outsider does: the platform's dev credential opens each account, approves each
sign-in for the person (a browser, on windlet.io) and plays market-pm's read, and the lane reads the stream to count the events. Free, under a minute.

    python Windlet.Api/testbed/e2e-support-cli.py     (KEEP=1 leaves it all standing)

`WINDLET_BEST` names the best-cli to run, by default `best` on the PATH: it must know `--tenant`.

THE RULE: the run cleans up after itself, whatever happens (atexit, `e2e_support.Cleanup`, the administrator's key and registration, and the
run's credential file).
"""
import atexit
import json
import os
import shutil
import subprocess
import tempfile
import time
import urllib.parse
import uuid

from e2e_support import API, ATOM, ES, INDEX, KURRENT, PLATFORM, PLATFORM_KEY, QUEUE, RABBIT, Cleanup, end_cleanup, fail, http, new_account, require_consumer, sweep, tombstoned

BEST = os.environ.get("WINDLET_BEST", "best")
ADMIN = "e2e-support-testbed"
ADMIN_LABEL = "e2e-support lane"
LANE = f"{API}/api/best/tenants/{PLATFORM}"
home = tempfile.mkdtemp(prefix="windlet-e2e-best-")
credentials = os.path.join(home, "credentials.json")
cleanups = {}
registrations = set()


def delete_admin_registration(rid):
    http("POST", f"{ES}/{INDEX}/_refresh")
    s, r = http("POST", f"{ES}/{INDEX}/_delete_by_query?refresh=true",
                {"query": {"bool": {"filter": [{"term": {"partition.keyword": PLATFORM}}, {"term": {"docType.keyword": "AdminRegistration"}}, {"term": {"id.keyword": rid}}]}}})
    return r.get("deleted", 0) if s == 200 and isinstance(r, dict) else 0 if s == 404 else None


def sweep_admin_registrations():
    """The lane's admin registrations a Synchroniser restart folded back after their run tombstoned them (their label names the lane)."""
    http("POST", f"{ES}/{INDEX}/_refresh")
    s, r = http("POST", f"{ES}/{INDEX}/_search?size=500",
                {"query": {"bool": {"filter": [{"term": {"partition.keyword": PLATFORM}}, {"term": {"docType.keyword": "AdminRegistration"}},
                                               {"prefix": {"agentLabel.keyword": ADMIN_LABEL}}]}}, "_source": ["id"]})
    if s not in (200, 404):
        fail(f"could not list the leftover admin registrations: {s} {r}")
    for hit in (r["hits"]["hits"] if s == 200 else []):
        rid = hit["_source"].get("id")
        if rid and tombstoned(f"WindletAccounting-AdminRegistering-{rid}"):
            print(f"swept {delete_admin_registration(rid)} admin registration document(s) of an e2e run")


def clean_up():
    if os.environ.get("KEEP") == "1":
        print(f"KEEP=1: {list(cleanups)} left standing; the credential file is {credentials}")
        return
    problems = []
    for tenant, cleanup in cleanups.items():
        problems += cleanup.tidy()
    envelope = {"specversion": "1.0", "id": str(uuid.uuid4()), "source": "e2e-support-cli", "type": "RevokeAdminKey",
                "datacontenttype": "application/json", "dataschema": "revoke-admin-key/1.0", "data": {"CorrelationId": ADMIN, "AdminId": ADMIN}}
    try:
        s, _ = http("POST", f"{LANE}/commands", envelope, headers={"X-Api-Key": PLATFORM_KEY, "Content-Type": "application/cloudevents+json"})
    except Exception as e:
        s = type(e).__name__
    print(f"revoked {ADMIN}'s admin key: {s}")
    if s != 201:
        problems.append(f"revoke-admin-key answered {s}")
    for rid in sorted(registrations):
        stream = f"WindletAccounting-AdminRegistering-{rid}"
        try:
            s, _ = http("DELETE", f"{KURRENT}/streams/{urllib.parse.quote(stream, safe='')}", headers={"ES-HardDelete": "true"}, auth="admin:changeit")
        except Exception as e:
            s = type(e).__name__
        # A registration id is a secret until claimed: the log names the stream's kind, not the id.
        print(f"tombstoned WindletAccounting-AdminRegistering-<registration>: {s}")
        if s not in (204, 404, 410):
            problems.append(f"an admin registration's stream answered {s} to its tombstone")
        if delete_admin_registration(rid) is None:
            problems.append("the index did not delete an admin registration's document")
    shutil.rmtree(home, ignore_errors=True)
    end_cleanup("a support conversation", problems)


atexit.register(clean_up)


def eventually(what, probe, seconds=30):
    deadline = time.time() + seconds
    while True:
        value = probe()
        if value:
            return value
        if time.time() > deadline:
            fail(f"{what} did not hold within {seconds}s")
        time.sleep(0.5)


def platform(tenant, schema, kind, data):
    """What stands in for the person's browser, and for what opens an account."""
    envelope = {"specversion": "1.0", "id": str(uuid.uuid4()), "source": "e2e-support-cli", "type": kind,
                "datacontenttype": "application/json", "dataschema": f"{schema}/1.0", "data": data}
    s, r = http("POST", f"{API}/api/best/tenants/{tenant}/commands", envelope, headers={"X-Api-Key": PLATFORM_KEY, "Content-Type": "application/cloudevents+json"})
    if s != 201:
        fail(f"{schema} answered {s}: {str(r)[:300]}")
    return r


def close(tenant):
    """Straight on the queue, as e2e-accounts closes one: no outsider, and no command of the API, closes an account on the testbed."""
    time.sleep(0.01)
    envelope = {"Id": str(uuid.uuid4()), "Time": time.strftime("%Y-%m-%dT%H:%M:%S", time.gmtime()) + f".{int(time.time() * 1000) % 1000:03d}Z", "Type": "CloseAccount", "Source": "accounting",
                "DataSchema": "close-account/1.0", "DataContentType": "application/json", "Data": {"TenantId": tenant, "Reason": "e2e run"}}
    s, r = http("POST", f"{RABBIT}/api/exchanges/%2F/amq.default/publish",
                {"properties": {}, "routing_key": QUEUE, "payload": json.dumps(envelope), "payload_encoding": "string"}, auth="guest:guest")
    if s != 200 or not r.get("routed"):
        fail(f"CloseAccount was not routed to {QUEUE}: {s} {r}")


def best(*args, tenant=None, stdin=None):
    """`best` as a person runs it, on the run's own credential file: its exit code, what it printed, what it said on stderr."""
    command = [BEST, "--json", *(["--tenant", tenant] if tenant else []), *args]
    p = subprocess.run(command, input=stdin, capture_output=True, text=True, encoding="utf-8", timeout=120,
                       env={**os.environ, "BEST_MCP_CREDENTIALS_FILE": credentials})
    return p.returncode, p.stdout, p.stderr


def holds(args, tenant=None):
    code, out, err = best(*args, tenant=tenant)
    if code != 0:
        fail(f"best {' '.join(args)}{f' on {tenant}' if tenant else ''} exited {code}: {err.strip()[:400]}")
    return json.loads(out) if out.strip() else None


def ask(person, query, tenant=None, **params):
    return holds(["query", person, query, *[x for k, v in params.items() for x in ("--param", f"{k}={v}")]], tenant)


def send(person, schema, data, tenant=None):
    """--yes is a script's answer to the confirmation a high-impact command asks of a person."""
    return holds(["send", person, schema, "--data", json.dumps(data), "--yes"], tenant)


def refused(person, schema, data, words, tenant=None):
    code, out, err = best("send", person, schema, "--data", json.dumps(data), "--yes", tenant=tenant)
    if code == 0 or not all(w in out + err for w in words):
        fail(f"{schema} by {person} should be refused saying {words}, and exited {code}: {(out + err).strip()[:400]}")


def not_read(person, query, words, tenant=None, **params):
    code, out, err = best("query", person, query, *[x for k, v in params.items() for x in ("--param", f"{k}={v}")], tenant=tenant)
    if code == 0 or not all(w in out + err for w in words):
        fail(f"{query} by {person} with {params} should be refused saying {words}, and exited {code}: {(out + err).strip()[:400]}")


def catalogue(person, tenant=None):
    return {c["schema"] for c in holds(["commands", person], tenant)}


def queries(person, tenant=None):
    return {q["schema"] for q in holds(["queries", person], tenant)}


def recipes(person, tenant=None):
    return {w["id"].rsplit(".", 1)[-1] for w in holds(["workflows", person], tenant)["workflows"]}


def told(person, kind, correlation=None):
    args = ["events", person, "--type", kind, *(["--correlation-id", correlation] if correlation else [])]
    answer = holds(args)
    return answer["events"] if isinstance(answer, dict) else answer


def said(tenant, *types):
    s, page = http("GET", f"{KURRENT}/streams/{urllib.parse.quote(f'WindletAccounting-ManagingAccount-{tenant}', safe='')}/head/backward/100?embed=body", headers=ATOM, auth="admin:changeit")
    if s != 200:
        fail(f"the account's stream could not be read: {s}")
    return [e for e in reversed(page.get("entries", [])) if any(e["eventType"].endswith(t) for t in types)]


def unsent():
    s, r = http("GET", f"{LANE}/queries/list-unsent-support-replies", headers={"X-Api-Key": PLATFORM_KEY})
    if s != 200:
        fail(f"list-unsent-support-replies answered {s}: {str(r)[:300]}")
    return r["replies"]


def sign_in(connection, tenant, email):
    """A first sign-in, then `best login` redeeming the device flow the person approved in their browser."""
    cleanup = Cleanup(tenant, walk=False)
    cleanups[tenant] = cleanup
    platform(tenant, "onboard-individual", "OnboardIndividual", {"UserId": tenant, "Email": email})
    eventually(f"{tenant} opened", lambda: http("GET", f"{API}/api/best/tenants/{tenant}/queries/get-account", headers={"X-Api-Key": PLATFORM_KEY})[0] == 200)
    s, asked = http("POST", f"{API}/api/best/auth/device", form={"client_id": "best-cli", "connection": connection, "agent_label": f"{tenant} support lane"})
    if s != 200:
        fail(f"the device endpoint answered {s}: {str(asked)[:300]}")
    registration = str(uuid.UUID(asked["device_code"].split(".", 1)[0]))
    cleanup.registration(registration)
    platform(tenant, "approve-registration", "ApproveRegistration", {"CorrelationId": registration, "TenantId": tenant, "UserCode": asked["user_code"]})
    code, out, err = best("login", connection, "--manifest", API, "--device-code", "-", stdin=asked["device_code"])
    if code != 0:
        fail(f"best login {connection} exited {code}: {err.strip()[:400]}")
    print(f"ok: {connection} signed in with best login on their own account")


def sign_in_admin(connection):
    """The admin manifest's device flow, approved for the testbed's administrator, then `best login` redeeming it."""
    s, asked = http("POST", f"{API}/api/best/admin/auth/device", form={"client_id": "best-cli", "connection": connection, "agent_label": f"{ADMIN_LABEL} {uuid.uuid4()}"})
    if s != 200:
        fail(f"the admin device endpoint answered {s}: {str(asked)[:300]}")
    registration = str(uuid.UUID(asked["device_code"].split(".", 1)[0]))
    registrations.add(registration)
    platform(PLATFORM, "approve-admin-registration", "ApproveAdminRegistration", {"CorrelationId": registration, "AdminId": ADMIN, "UserCode": asked["user_code"]})
    code, out, err = best("login", connection, "--manifest", f"{API}/.well-known/best/admin", "--device-code", "-", stdin=asked["device_code"])
    if code != 0:
        fail(f"best login {connection} on the admin manifest exited {code}: {err.strip()[:400]}")
    print(f"ok: {connection} signed in with best login on the admin lane")


s, _ = http("GET", f"{API}/healthz")
if s != 200:
    fail(f"the API does not answer on {API} (start the testbed first): {s}")
if "--tenant" not in subprocess.run([BEST, "query", "--help"], capture_output=True, text=True).stdout:
    fail(f"{BEST} does not know --tenant: install a newer best-cli, or name one with WINDLET_BEST")
require_consumer()
sweep()
sweep_admin_registrations()

RENTER, RENTER_EMAIL = new_account()
OTHER, OTHER_EMAIL = new_account()
sign_in("e2e-renter", RENTER, RENTER_EMAIL)
sign_in("e2e-other", OTHER, OTHER_EMAIL)
sign_in_admin("e2e-support-admin")

# 1. What each is offered: the renter writes and reads their own, the administrator's agent reads who waits and answers.
if "submit-feedback" not in catalogue("e2e-renter") or "get-support-thread" not in queries("e2e-renter") or "ask-for-support" not in recipes("e2e-renter"):
    fail("the renter's route does not offer submit-feedback, get-support-thread and their recipe")
if "submit-support-reply" in catalogue("e2e-renter") or "send-support-reply-email" in catalogue("e2e-renter"):
    fail("the renter's catalogue offers answering or emailing")
if "submit-support-reply" not in catalogue("e2e-support-admin") or "answer-support-requests" not in recipes("e2e-support-admin"):
    fail("the admin lane does not offer submit-support-reply and its recipe")
if not {"list-open-support-threads", "get-account-support-thread", "list-feedbacks"} <= queries("e2e-support-admin"):
    fail("the admin lane does not offer the support queries")
refused("e2e-renter", "submit-support-reply", {"TenantId": RENTER, "ReplyId": str(uuid.uuid4()), "Message": "I answer myself"}, ["submit-support-reply"])
print("ok: the renter writes and is not let answer, and the admin lane offers what answers")

# 2. An account that never wrote reads nothing.
thread = ask("e2e-renter", "get-support-thread")
if thread != {"messages": [], "last_message_at": None, "last_author": None}:
    fail(f"get-support-thread before any message reads {thread}")
print("ok: an account that never wrote reads an empty thread")

# 3. A message reads back at once, its lines kept, and is told on the person's stream and on the feed.
FIRST = str(uuid.uuid4())
WORDS = "My order stayed queued.\nIs something wrong?"
message = {"FeedbackId": FIRST, "TenantId": RENTER, "Message": WORDS, "Page": "/accounts/current/bill",
           "Context": {"route": "/accounts/[accountId]/bill", "theme": "dark", "not a key": "dropped"}, "Trail": ["09:30:05 opened /accounts/[accountId]/bill"]}
send("e2e-renter", "submit-feedback", message)
thread = ask("e2e-renter", "get-support-thread")
mine = thread["messages"][0] if len(thread["messages"]) == 1 else fail(f"get-support-thread reads {thread}")
if (mine["id"], mine["author"], mine["message"], mine["page"], thread["last_author"]) != (FIRST, "user", WORDS, "/accounts/current/bill", "user") or not mine["at"]:
    fail(f"the thread's message reads {mine}")
if "context" in mine or "trail" in mine or ADMIN in json.dumps(thread):
    fail("the person's own thread reads what only the admin lane reads")
print("ok: a message reads back as soon as it is answered, its lines kept")
heard = eventually("the message on the renter's event stream", lambda: told("e2e-renter", "FeedbackSubmitted"))
if heard[0]["data"].get("message_id") != FIRST or WORDS in json.dumps(heard):
    fail(f"best events on the renter reads {heard}")
fed = eventually("the message on the admin feed", lambda: [e for e in told("e2e-support-admin", "FeedbackSubmitted") if e["data"].get("account") == RENTER])
if len(fed) != 1 or fed[0]["data"].get("message_id") != FIRST or WORDS in json.dumps(fed):
    fail(f"best events on the admin feed reads {fed}")
print("ok: the renter and the feed hear that a message came, each by its id and never its words")

# 4. Sent twice it counts once.
send("e2e-renter", "submit-feedback", message)
time.sleep(2)
if len(said(RENTER, "FeedbackSubmittedV2")) != 1 or len(ask("e2e-renter", "get-support-thread")["messages"]) != 1:
    fail("the same message again appended")
print("ok: sent twice it is one message, one event")

# 5. What a message cannot take is refused naming the field.
refused("e2e-renter", "submit-feedback", {"FeedbackId": str(uuid.uuid4()), "TenantId": RENTER, "Message": " "}, ["Message"])
refused("e2e-renter", "submit-feedback", {"FeedbackId": str(uuid.uuid4()), "TenantId": RENTER, "Message": "x" * 4001}, ["Message"])
refused("e2e-renter", "submit-feedback", {"FeedbackId": str(uuid.uuid4()), "TenantId": RENTER, "Message": "hi", "Page": "/bill?signed=1"}, ["Page"])
refused("e2e-renter", "submit-feedback", {"FeedbackId": "not-a-uuid", "TenantId": RENTER, "Message": "hi"}, ["FeedbackId"])
if len(said(RENTER, "FeedbackSubmittedV2")) != 1:
    fail("a refused message appended")
print("ok: no words, too many, a page with a query string and a bad id are refused naming the field")

# 6. The person's thread is theirs.
not_read("e2e-other", "get-support-thread", ["NOT_A_MEMBER"], tenant=RENTER)
if ask("e2e-other", "get-support-thread")["messages"] != []:
    fail("another account reads the renter's messages")
not_read("e2e-renter", "list-open-support-threads", ["list-open-support-threads"])
not_read("e2e-renter", "get-account-support-thread", ["get-account-support-thread"], account=RENTER)
print("ok: another account reads only its own, and the renter is not let read the admin's queries")

# 7. The administrator's agent sees who waits, the longest first, and the thread with what the client attached.
OTHERS_FIRST = str(uuid.uuid4())
send("e2e-other", "submit-feedback", {"FeedbackId": OTHERS_FIRST, "TenantId": OTHER, "Message": "A later question"})


def waiting():
    open_threads = ask("e2e-support-admin", "list-open-support-threads", limit=100)
    ours = [t for t in open_threads["threads"] if t["account"] in (RENTER, OTHER)]
    return (open_threads, ours) if len(ours) == 2 else None


open_threads, ours = eventually("both threads on list-open-support-threads", waiting)
if [t["account"] for t in ours] != [RENTER, OTHER]:
    fail(f"list-open-support-threads does not read the longest wait first: {ours}")
if not ours[0].get("waiting_since") or ours[0].get("unanswered") != 1 or WORDS in json.dumps(ours):
    fail(f"list-open-support-threads reads {ours[0]}")
read = ask("e2e-support-admin", "get-account-support-thread", account=RENTER)
their = read["messages"][0]
if (read["account"], their["message"], their["page"]) != (RENTER, WORDS, "/accounts/current/bill"):
    fail(f"get-account-support-thread reads {read}")
if their["context"] != {"route": "/accounts/[accountId]/bill", "theme": "dark"} or their["trail"] != message["Trail"]:
    fail(f"the context and trail read {their.get('context')} and {their.get('trail')}")
not_read("e2e-support-admin", "get-account-support-thread", ["account"], account=f"e2e-{uuid.uuid4()}")
print("ok: the admin lane reads who waits, the longest first, and the thread with its context, what it could not use dropped")

# 8. The answer: the person reads it by nobody's name, the feed says who, and the thread no longer waits.
REPLY = str(uuid.uuid4())
ANSWER = "Every small card was taken.\nIt has started now."
send("e2e-support-admin", "submit-support-reply", {"ReplyId": REPLY, "TenantId": RENTER, "Message": ANSWER})
thread = ask("e2e-renter", "get-support-thread")
answer = thread["messages"][-1]
if (answer["id"], answer["author"], answer["message"], thread["last_author"]) != (REPLY, "support", ANSWER, "support"):
    fail(f"the renter reads {thread}")
if ADMIN in json.dumps(thread):
    fail("the renter reads who answered")
print("ok: the renter reads the answer by support, never by a name")
heard = eventually("the answer on the renter's event stream", lambda: told("e2e-renter", "SupportReplyPosted"))
if heard[0]["data"].get("message_id") != REPLY or ADMIN in json.dumps(heard):
    fail(f"best events on the renter reads {heard}")
fact = said(RENTER, "SupportReplyPostedV3")
if len(fact) != 1:
    fail(f"the account's stream holds {len(fact)} SupportReplyPostedV3")
metadata = json.loads(fact[0]["metaData"]) if isinstance(fact[0].get("metaData"), str) else fact[0].get("metaData", {})
if metadata.get("sender-id") != ADMIN or metadata.get("sender-kind") != "admin":
    fail(f"the answer's metadata names {metadata.get('sender-id')} as {metadata.get('sender-kind')}")
print("ok: the renter's stream tells the answer, the event's metadata alone names the administrator")
gone = eventually("the answered thread off the list", lambda: (lambda o: o if RENTER not in [t["account"] for t in o["threads"]] and OTHER in [t["account"] for t in o["threads"]] else None)(ask("e2e-support-admin", "list-open-support-threads", limit=100)))
print("ok: an answered thread stops waiting, the other still does")
refused("e2e-support-admin", "submit-support-reply", {"ReplyId": str(uuid.uuid4()), "TenantId": f"e2e-{uuid.uuid4()}", "Message": "hello"}, ["TenantId"])
refused("e2e-support-admin", "submit-support-reply", {"ReplyId": str(uuid.uuid4()), "TenantId": RENTER, "Message": " "}, ["Message"])
print("ok: an answer to nobody and an answer with no words are refused naming the field")

# 9. The answer waits for its email, which only the platform's credential may send, and the testbed has no provider so nothing leaves.
if REPLY not in [r["reply_id"] for r in eventually("the answer on list-unsent-support-replies", lambda: [r for r in unsent() if r["account"] == RENTER])]:
    fail(f"list-unsent-support-replies reads {unsent()}")
refused("e2e-renter", "send-support-reply-email", {"TenantId": RENTER, "ReplyId": REPLY}, ["send-support-reply-email"])
refused("e2e-support-admin", "send-support-reply-email", {"TenantId": RENTER, "ReplyId": REPLY}, ["send-support-reply-email"])
platform(RENTER, "send-support-reply-email", "SendSupportReplyEmail", {"TenantId": RENTER, "ReplyId": REPLY})
time.sleep(2)
if said(RENTER, "SupportReplyEmailedV1", "SupportReplyEmailRejectedV1") or REPLY not in [r["reply_id"] for r in unsent()]:
    fail("an email is recorded on a testbed with no provider, or the answer stopped waiting for it")
print("ok: the answer waits for its email, neither the renter nor the administrator's agent may send it, and the platform's send with no provider records nothing")

# 10. Closing the account ends what waited on it.
close(RENTER)
eventually("the closed account's answer off the unsent", lambda: not [r for r in unsent() if r["account"] == RENTER])
closed = [m for m in ask("e2e-support-admin", "get-account-support-thread", account=RENTER)["messages"] if m["id"] == REPLY]
if [m["email"] for m in closed] != ["closed"]:
    fail(f"the closed account's answer reads {closed}")
refused("e2e-support-admin", "submit-support-reply", {"ReplyId": str(uuid.uuid4()), "TenantId": RENTER, "Message": "too late"}, ["TenantId"])
print("ok: a closed account's answer waits for no email, and it takes no more answers")

print("ALL GREEN")
