"""BUYING CASH WITH best-cli, AS OUTSIDERS, IN THE PROVIDER'S TEST MODE: Windlet.Api and Accounting on the testbed over the sandbox (Windlet.Ui#96, its second slice).

A renter signed in with `best login` is refused a top-up until they say who their invoices name, then starts one, pays its link with a test card, and hears
`CashBought` with the amount before tax; the invoice names their billing identity. The webhook delivered again adds nothing, and a forged signature is refused
appending nothing. An administrator's agent refunds part of it; a lost dispute takes cash back and a won one restores it, each counted once. A member of a
workspace buys for it, and a refund still reaches it once closed. The lane says what tax the page added.

Everything an account does goes through `best`. What stands in for what no outsider does: the platform's dev credential opens each account and approves each
sign-in, a headless browser is the person on the payment page with the provider's published test cards, the Stripe CLI forwards the notifications and plays the bank, and
the lane reads the streams to count the events. A few minutes; a won dispute takes the provider a while.

    python Windlet.Api/testbed/e2e-payments-cli.py             (KEEP=1 leaves it all standing)

Needs, on top of the testbed: `testbed/set-stripe-test-keys.ps1` run and accounting and api restarted; the Stripe CLI logged in to the sandbox, which the lane checks
before anything (never `--live`); Python's `playwright` and its chromium. `WINDLET_BEST` names the best-cli to run, by default `best` on the PATH.

THE RULE: the run cleans up after itself, whatever happens (atexit, `e2e_support.Cleanup`, the administrator's key and registration, the workspace's invitations, the
run's credential file and the listener). What it leaves is the sandbox's test customers and payments, which a person may want to read and which cost nothing. A secret never
reaches this lane's output: what the listener says is kept to the lines about deliveries.
"""
import atexit
import json
import os
import shutil
import subprocess
import sys
import tempfile
import threading
import time
import urllib.parse
import uuid

from e2e_support import API, ATOM, ES, INDEX, KURRENT, PLATFORM, PLATFORM_KEY, Cleanup, delete_invitations, end_cleanup, fail, http, new_account, require_consumer, sweep, tombstoned

BEST = os.environ.get("WINDLET_BEST", "best")
SANDBOX = "acct_1Sl8lUErkxeMFtvN"
WEBHOOK = f"{API}/api/best/webhooks/payments"
NOTIFICATIONS = "checkout.session.completed,refund.created,refund.failed,charge.dispute.funds_withdrawn,charge.dispute.funds_reinstated"
PAYS = "4242424242424242"
DISPUTED = "4000000000000259"
ADMIN = "e2e-payments-testbed"
ADMIN_LABEL = "e2e-payments lane"
LANE = f"{API}/api/best/tenants/{PLATFORM}"
home = tempfile.mkdtemp(prefix="windlet-e2e-best-")
credentials = os.path.join(home, "credentials.json")
cleanups = {}
registrations = set()
workspace = None
listener = None
deliveries = []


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
    if listener:
        listener.terminate()
    if os.environ.get("KEEP") == "1":
        print(f"KEEP=1: {list(cleanups)} left standing; the credential file is {credentials}")
        return
    problems = []
    for tenant, cleanup in cleanups.items():
        problems += cleanup.tidy()
    if workspace and delete_invitations(workspace) is None:
        problems.append("the workspace's invitations could not be deleted")
    envelope = {"specversion": "1.0", "id": str(uuid.uuid4()), "source": "e2e-payments-cli", "type": "RevokeAdminKey",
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
    end_cleanup("buying cash", problems)


atexit.register(clean_up)


def eventually(what, probe, seconds=60):
    deadline = time.time() + seconds
    while True:
        value = probe()
        if value:
            return value
        if time.time() > deadline:
            fail(f"{what} did not hold within {seconds}s")
        time.sleep(1)


def platform(tenant, schema, kind, data):
    """What stands in for the person's browser, and for what opens an account."""
    envelope = {"specversion": "1.0", "id": str(uuid.uuid4()), "source": "e2e-payments-cli", "type": kind,
                "datacontenttype": "application/json", "dataschema": f"{schema}/1.0", "data": data}
    s, r = http("POST", f"{API}/api/best/tenants/{tenant}/commands", envelope, headers={"X-Api-Key": PLATFORM_KEY, "Content-Type": "application/cloudevents+json"})
    if s != 201:
        fail(f"{schema} answered {s}: {str(r)[:300]}")
    return r


def best(*args, tenant=None, stdin=None):
    """`best` as a person runs it, on the run's own credential file: its exit code, what it printed, what it said on stderr."""
    command = [BEST, "--json", *(["--tenant", tenant] if tenant else []), *args]
    p = subprocess.run(command, input=stdin, capture_output=True, text=True, encoding="utf-8", timeout=120,
                       env={**os.environ, "BEST_MCP_CREDENTIALS_FILE": credentials})
    return p.returncode, p.stdout, p.stderr


def holds(args, tenant=None):
    code, out, err = best(*args, tenant=tenant)
    if code != 0:
        fail(f"best {' '.join(args[:3])}{f' on {tenant}' if tenant else ''} exited {code}: {(out + err).strip()[:400]}")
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


def catalogue(person, tenant=None):
    return {c["schema"] for c in holds(["commands", person], tenant)}


def recipes(person, tenant=None):
    return {w["id"].rsplit(".", 1)[-1] for w in holds(["workflows", person], tenant)["workflows"]}


def told(person, kind, tenant=None):
    answer = holds(["events", person, "--type", kind], tenant)
    return answer["events"] if isinstance(answer, dict) else answer


def stream_events(stream):
    s, page = http("GET", f"{KURRENT}/streams/{urllib.parse.quote(stream, safe='')}/head/backward/100?embed=body", headers=ATOM, auth="admin:changeit")
    if s == 404:
        return []
    if s != 200:
        fail(f"{stream} could not be read: {s}")
    return list(reversed(page.get("entries", [])))


def funding(tenant):
    return stream_events(f"WindletAccounting-Funding-{tenant}")


def count(tenant, kind):
    return sum(1 for e in funding(tenant) if e["eventType"].endswith(kind))


def stripe(*args):
    """The CLI on the sandbox, in test mode, read as JSON."""
    p = subprocess.run(["stripe", *args], capture_output=True, text=True, encoding="utf-8", timeout=120)
    if p.returncode != 0:
        fail(f"stripe {' '.join(args[:2])} exited {p.returncode}: {p.stderr.strip()[:300]}")
    return json.loads(p.stdout) if p.stdout.strip() else None


def listen():
    """`stripe listen`, forwarding to the webhook. It names the signing secret as it starts, so only its lines about deliveries are kept."""
    global listener
    listener = subprocess.Popen(["stripe", "listen", "--forward-to", WEBHOOK, "--events", NOTIFICATIONS], stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, encoding="utf-8")
    ready = threading.Event()

    def read():
        for line in listener.stdout:
            if "Ready!" in line:
                ready.set()
            elif "evt_" in line and "whsec_" not in line:
                deliveries.append(line.strip())
    threading.Thread(target=read, daemon=True).start()
    if not ready.wait(60):
        fail("stripe listen was not ready within a minute")


def delivered(event):
    """How many times the webhook answered this notification 200, by what the listener saw."""
    return sum(1 for line in deliveries if event in line and "[200]" in line)


def notification(kind, ref):
    """The provider's own notification of this kind about this object, from its log."""
    found = stripe("get", "/v1/events", "-d", f"type={kind}", "-d", "limit=50")["data"]
    for event in found:
        if ref in (event["data"]["object"].get("id"), event["data"]["object"].get("payment_intent")):
            return event
    return None


def deliver_again(event, tenant, why):
    """Replays a notification and shows it reached the webhook again and appended nothing."""
    before, balance = len(funding(tenant)), account_cash(tenant)
    times = delivered(event["id"])
    stripe("events", "resend", event["id"])
    eventually(f"{event['type']} delivered again", lambda: delivered(event["id"]) > times)
    time.sleep(2)
    if len(funding(tenant)) != before or account_cash(tenant) != balance:
        fail(f"{why} delivered again moved the account: {before} events to {len(funding(tenant))}, {balance} to {account_cash(tenant)}")
    print(f"ok: {why} delivered again answers 200 and adds nothing")


def account_cash(tenant):
    s, r = http("GET", f"{API}/api/best/tenants/{tenant}/queries/get-cash", headers={"X-Api-Key": PLATFORM_KEY})
    if s != 200:
        fail(f"get-cash answered {s}: {str(r)[:200]}")
    return r["balance"]


def pay(url, card):
    """The person on the payment page, with a published test card. The card goes to the provider's test mode and nowhere else."""
    from playwright.sync_api import sync_playwright
    with sync_playwright() as p:
        browser = p.chromium.launch(headless=True)
        page = browser.new_page(locale="en-GB")
        try:
            page.goto(url, wait_until="domcontentloaded", timeout=60000)
            page.locator("#cardNumber").wait_for(timeout=60000)
            page.fill("#cardNumber", card)
            page.fill("#cardExpiry", "12 / 34")
            page.fill("#cardCvc", "123")
            for field, value in (("#billingName", "Windlet Test Ltd"), ("#billingPostalCode", "W1A 1AA")):
                if page.locator(field).count() and page.locator(field).is_visible():
                    page.fill(field, value)
            page.locator("button[type=submit]").click()
            page.wait_for_url(lambda u: "stripe.com" not in u, timeout=90000, wait_until="commit")
        except Exception as e:
            shot = os.path.join(tempfile.gettempdir(), f"windlet-payments-{uuid.uuid4().hex[:8]}.png")
            page.screenshot(path=shot)
            fail(f"the payment page was not paid: {type(e).__name__}: {str(e)[:300]} (what it showed: {shot})")
        finally:
            browser.close()


def buy(person, amount, card, tenant, payer=None):
    """A top-up started on the route and paid: its reference, and what the account's stream tells of it."""
    answer = send(person, "start-top-up", {"TenantId": tenant, "Amount": amount}, tenant=None if tenant == payer else tenant)["answer"]
    if answer["amount"] != amount or answer["currency"] != "EUR" or not answer["url"] or not answer["payment_ref"]:
        fail(f"start-top-up answered {answer}")
    if "stripe" in json.dumps({k: v for k, v in answer.items() if k != "url"}).lower():
        fail(f"start-top-up names the provider on the surface: {answer}")
    ref = answer["payment_ref"]
    pay(answer["url"], card)
    event = eventually(f"CashBought for {ref}", lambda: next((e for e in told(person, "CashBought", None if tenant == payer else tenant) if e["data"].get("payment_ref") == ref), None), seconds=90)
    return ref, event["data"]


def sign_in(connection, tenant, email):
    cleanup = Cleanup(tenant, walk=False)
    cleanups[tenant] = cleanup
    platform(tenant, "onboard-individual", "OnboardIndividual", {"UserId": tenant, "Email": email})
    eventually(f"{tenant} opened", lambda: http("GET", f"{API}/api/best/tenants/{tenant}/queries/get-account", headers={"X-Api-Key": PLATFORM_KEY})[0] == 200)
    s, asked = http("POST", f"{API}/api/best/auth/device", form={"client_id": "best-cli", "connection": connection, "agent_label": f"{tenant} payments lane"})
    if s != 200:
        fail(f"the device endpoint answered {s}: {str(asked)[:300]}")
    registration = str(uuid.UUID(asked["device_code"].split(".", 1)[0]))
    cleanup.registration(registration)
    platform(tenant, "approve-registration", "ApproveRegistration", {"CorrelationId": registration, "TenantId": tenant, "UserCode": asked["user_code"]})
    code, out, err = best("login", connection, "--manifest", API, "--device-code", "-", stdin=asked["device_code"])
    if code != 0:
        fail(f"best login {connection} exited {code}: {err.strip()[:400]}")


def sign_in_admin(connection):
    s, asked = http("POST", f"{API}/api/best/admin/auth/device", form={"client_id": "best-cli", "connection": connection, "agent_label": f"{ADMIN_LABEL} {uuid.uuid4()}"})
    if s != 200:
        fail(f"the admin device endpoint answered {s}: {str(asked)[:300]}")
    registration = str(uuid.UUID(asked["device_code"].split(".", 1)[0]))
    registrations.add(registration)
    platform(PLATFORM, "approve-admin-registration", "ApproveAdminRegistration", {"CorrelationId": registration, "AdminId": ADMIN, "UserCode": asked["user_code"]})
    code, out, err = best("login", connection, "--manifest", f"{API}/.well-known/best/admin", "--device-code", "-", stdin=asked["device_code"])
    if code != 0:
        fail(f"best login {connection} on the admin manifest exited {code}: {err.strip()[:400]}")


s, _ = http("GET", f"{API}/healthz")
if s != 200:
    fail(f"the API does not answer on {API} (start the testbed first): {s}")
if "--tenant" not in subprocess.run([BEST, "query", "--help"], capture_output=True, text=True).stdout:
    fail(f"{BEST} does not know --tenant: install a newer best-cli, or name one with WINDLET_BEST")
if shutil.which("stripe") is None:
    fail("the Stripe CLI is not on the PATH")
try:
    import playwright  # noqa: F401
except ImportError:
    fail("Python's playwright is missing: pip install playwright, then playwright install chromium")
account = stripe("get", "/v1/account")
if account.get("id") != SANDBOX:
    fail(f"the Stripe CLI is logged in to {account.get('id')}, not the sandbox {SANDBOX}: stripe login, choosing the sandbox")
print(f"ok: the Stripe CLI is on the sandbox {SANDBOX}, in test mode")
require_consumer()
sweep()
sweep_admin_registrations()
listen()

RENTER, RENTER_EMAIL = new_account()
MARIA, MARIA_EMAIL = new_account()
sign_in("e2e-pay-renter", RENTER, RENTER_EMAIL)
sign_in("e2e-pay-maria", MARIA, MARIA_EMAIL)
sign_in_admin("e2e-pay-admin")
print("ok: a renter, a member and an administrator's agent signed in with best login")

# 1. What each is offered, and what is kept from them.
offered = catalogue("e2e-pay-renter")
if not {"start-top-up", "open-payment-portal"} <= offered:
    fail("the renter is not offered the payment commands: run set-stripe-test-keys.ps1, then restart accounting and api")
if {"refund-cash", "record-cash-bought", "record-cash-taken-back", "record-cash-restored"} & offered:
    fail("the renter is offered what only the platform sends")
if not {"buy-cash", "see-your-invoices"} <= recipes("e2e-pay-renter"):
    fail("the renter's route does not offer its recipes")
if "refund-cash" not in catalogue("e2e-pay-admin") or "refund-an-account-cash" not in recipes("e2e-pay-admin"):
    fail("the admin lane does not offer refund-cash and its recipe")
refused("e2e-pay-renter", "record-cash-bought", {"TenantId": RENTER, "PaymentRef": "cs_x", "Amount": 5000000, "Currency": "EUR", "Kind": "top-up", "CustomerRef": "c", "At": "2026-01-01T00:00:00Z"}, ["record-cash-bought"])
print("ok: the renter buys and the administrator refunds, and only the platform records")

# 2. A top-up needs a billing identity, whole cents and the platform's bounds: refused in words, appending nothing.
refused("e2e-pay-renter", "start-top-up", {"TenantId": RENTER, "Amount": 50000000}, ["billing_identity", "set-billing-identity"])
print("ok: start-top-up without a billing identity is refused naming it and the fix")
LEGAL_NAME = "Windlet Test Ltd"
send("e2e-pay-renter", "set-billing-identity", {"TenantId": RENTER, "LegalName": LEGAL_NAME, "RegistrationNumber": "12345678", "AddressLines": ["1 High Street", "London"], "Country": "GB", "BillingEmail": "bills@example.com"})
eventually("the billing identity read back", lambda: ask("e2e-pay-renter", "get-account")["billing_identity"])
refused("e2e-pay-renter", "start-top-up", {"TenantId": RENTER, "Amount": 50000001}, ["Amount"])
refused("e2e-pay-renter", "start-top-up", {"TenantId": RENTER, "Amount": 4990000}, ["Amount"])
refused("e2e-pay-renter", "start-top-up", {"TenantId": RENTER, "Amount": 1000010000}, ["Amount"])
refused("e2e-pay-renter", "open-payment-portal", {"TenantId": RENTER}, ["top-up"])
if funding(RENTER):
    fail("what was refused appended to the account's Funding stream")
print("ok: an amount out of bounds or not a whole cent, and a portal before any purchase, are refused in words, appending nothing")

# 3. Paid with a test card, CashBought arrives on the stream with the amount before tax, once.
BOUGHT = 20000000
first, data = buy("e2e-pay-renter", BOUGHT, PAYS, RENTER, payer=RENTER)
if (data.get("amount"), data.get("currency"), data.get("balance"), data.get("kind")) != (BOUGHT, "EUR", BOUGHT, "top-up"):
    fail(f"CashBought reads {data}")
if count(RENTER, "CashBoughtV1") != 1 or account_cash(RENTER) != BOUGHT:
    fail(f"after the payment: {count(RENTER, 'CashBoughtV1')} CashBoughtV1, balance {account_cash(RENTER)}")
entry = ask("e2e-pay-renter", "get-cash-history")["entries"][0]
if (entry["type"], entry["amount"], entry["payment_ref"]) != ("CashBought", BOUGHT, first):
    fail(f"the history's entry reads {entry}")
print(f"ok: a link paid with a test card brings CashBought onto the stream with the amount before tax, {BOUGHT}, once")

# 4. The invoice names the billing identity, and what tax the page added is reported.
session = stripe("get", f"/v1/checkout/sessions/{first}")
tax_status, tax = session["automatic_tax"]["status"], session["total_details"]["amount_tax"]
print(f"REPORT: the provider's tax on this page: enabled {session['automatic_tax']['enabled']}, status {tax_status}, {tax} cents on {session['amount_subtotal']}")
invoice = stripe("get", f"/v1/invoices/{data['invoice_ref'] if data.get('invoice_ref') else session['invoice']}")
if invoice["customer_name"] != LEGAL_NAME or invoice["customer_address"]["country"] != "GB" or invoice["customer_email"] != "bills@example.com":
    fail(f"the invoice names {invoice['customer_name']}, {invoice['customer_address']}, {invoice['customer_email']}")
if not any(f["name"] == "Customer's registration number" and f["value"] == "12345678" for f in invoice.get("custom_fields") or []):
    fail(f"the invoice does not carry the registration number: {invoice.get('custom_fields')}")
print(f"ok: the invoice names the billing identity, with its registration number ({invoice['subtotal']} before tax, {invoice['total']} in all)")

# 5. The webhook delivered again adds nothing, and a forged signature is refused, appending nothing.
bought = eventually("the payment's notification in the provider's log", lambda: notification("checkout.session.completed", first))
deliver_again(bought, RENTER, "the payment's notification")
before = len(funding(RENTER))
for signature in (f"t={int(time.time())},v1={'0' * 64}", None):
    s, _ = http("POST", WEBHOOK, bought, headers={"Stripe-Signature": signature} if signature else None)
    if s != 400:
        fail(f"a {'forged' if signature else 'missing'} signature answered {s}")
time.sleep(2)
if len(funding(RENTER)) != before or account_cash(RENTER) != BOUGHT:
    fail("a forged notification appended or moved the balance")
print("ok: a forged signature and none at all are refused with a 400, appending nothing")

# 6. The portal opens once there is a purchase.
portal = send("e2e-pay-renter", "open-payment-portal", {"TenantId": RENTER})["answer"]
if not portal.get("url"):
    fail(f"open-payment-portal answered {portal}")
print("ok: open-payment-portal answers a link once the account has bought")

# 7. A refund takes the cash back, counted once; the same id and more than is left add nothing.
PART = 5000000
refused("e2e-pay-admin", "refund-cash", {"TenantId": RENTER, "RefundId": "too-much", "PaymentRef": first, "Amount": BOUGHT + 10000, "Reason": "lane"}, ["Amount"])
refused("e2e-pay-admin", "refund-cash", {"TenantId": RENTER, "RefundId": "not-theirs", "PaymentRef": "cs_test_nobody", "Reason": "lane"}, ["PaymentRef"])
refund = {"TenantId": RENTER, "RefundId": "part-1", "PaymentRef": first, "Amount": PART, "Reason": "goodwill"}
send("e2e-pay-admin", "refund-cash", refund)
taken = eventually("CashTakenBack for the refund", lambda: next((e for e in told("e2e-pay-renter", "CashTakenBack") if e["data"].get("payment_ref") == first), None), seconds=90)["data"]
back = taken["amount"]
if not PART - 10000 <= abs(back) <= PART:
    fail(f"the refund took {back} for {PART}: {taken}")
if count(RENTER, "CashTakenBackV1") != 1 or account_cash(RENTER) != BOUGHT - abs(back):
    fail(f"after the refund: {count(RENTER, 'CashTakenBackV1')} CashTakenBackV1, balance {account_cash(RENTER)}")
print(f"ok: refund-cash takes {abs(back)} back through the provider, CashTakenBack on the stream, once")
send("e2e-pay-admin", "refund-cash", refund)
time.sleep(5)
if count(RENTER, "CashTakenBackV1") != 1 or len(stripe("get", "/v1/refunds", "-d", f"payment_intent={session['payment_intent']}")["data"]) != 1:
    fail("the same refund id again refunded twice")
print("ok: the same refund id again refunds nothing more")
deliver_again(eventually("the refund's notification", lambda: notification("refund.created", session["payment_intent"])), RENTER, "the refund's notification")


def disputed(amount):
    """A payment the bank disputes: the money leaves on the dispute's opening, so the cash does too."""
    ref, _ = buy("e2e-pay-renter", amount, DISPUTED, RENTER, payer=RENTER)
    intent = stripe("get", f"/v1/checkout/sessions/{ref}")["payment_intent"]
    dispute = eventually("the dispute", lambda: (stripe("get", "/v1/disputes", "-d", f"payment_intent={intent}")["data"] or [None])[0], seconds=120)
    eventually("CashTakenBack for the dispute", lambda: next((e for e in told("e2e-pay-renter", "CashTakenBack") if e["data"].get("ref") == dispute["id"]), None), seconds=120)
    return dispute, intent


# 8. A lost dispute takes the cash back, once.
balance = account_cash(RENTER)
LOST = 10000000
dispute, intent = disputed(LOST)
if account_cash(RENTER) != balance:
    fail(f"a payment bought and disputed at once should leave {balance}, and left {account_cash(RENTER)}")
deliver_again(eventually("the dispute's notification", lambda: notification("charge.dispute.funds_withdrawn", intent) or None), RENTER, "the dispute's notification")
stripe("post", f"/v1/disputes/{dispute['id']}", "-d", "evidence[uncategorized_text]=losing_evidence", "-d", "submit=true")
eventually("the dispute lost", lambda: stripe("get", f"/v1/disputes/{dispute['id']}")["status"] == "lost", seconds=180)
time.sleep(5)
if account_cash(RENTER) != balance or count(RENTER, "CashRestoredV1") != 0:
    fail("a lost dispute moved the cash again")
print("ok: a lost dispute takes the cash back once and nothing more comes of losing it")

# 9. A won dispute restores it, once.
WON = 7000000
dispute, intent = disputed(WON)
if account_cash(RENTER) != balance:
    fail(f"a payment bought and disputed at once should leave {balance}, and left {account_cash(RENTER)}")
stripe("post", f"/v1/disputes/{dispute['id']}", "-d", "evidence[uncategorized_text]=winning_evidence", "-d", "submit=true")
restored = eventually("CashRestored for the won dispute", lambda: next((e for e in told("e2e-pay-renter", "CashRestored") if e["data"].get("ref") == dispute["id"]), None), seconds=420)["data"]
if account_cash(RENTER) != balance + WON or count(RENTER, "CashRestoredV1") != 1 or restored["amount"] != WON:
    fail(f"after the dispute won: {restored}, balance {account_cash(RENTER)}")
print(f"ok: a won dispute restores {WON}, once")
deliver_again(eventually("the win's notification", lambda: notification("charge.dispute.funds_reinstated", intent)), RENTER, "the win's notification")

# 10. A workspace's member buys for it, only its owner opens its portal, and a refund still reaches it once closed.
workspace = send("e2e-pay-renter", "create-workspace", {"TenantId": RENTER, "Name": "Payments Lane Ltd"})["correlationId"]
cleanups[workspace] = Cleanup(workspace, walk=False)
cleanups[workspace].stream(f"WindletAccounting-Collaborating-{workspace}")
send("e2e-pay-renter", "invite-member", {"TenantId": workspace, "Email": MARIA_EMAIL}, tenant=workspace)
invitation = eventually("the invitation", lambda: ask("e2e-pay-maria", "list-invitations")["invitations"])[0]["invitation_id"]
send("e2e-pay-maria", "accept-invitation", {"TenantId": MARIA, "InvitationId": invitation})
send("e2e-pay-renter", "set-billing-identity", {"TenantId": workspace, "LegalName": "Payments Lane Ltd", "AddressLines": ["1 Lane"], "Country": "GB", "BillingEmail": "team@example.com"}, tenant=workspace)
eventually("the workspace's identity", lambda: ask("e2e-pay-maria", "get-account", tenant=workspace)["billing_identity"])
TEAM = 6000000
team, data = buy("e2e-pay-maria", TEAM, PAYS, workspace)
if data.get("bought_by") != MARIA or account_cash(workspace) != TEAM:
    fail(f"the member's purchase reads {data}, balance {account_cash(workspace)}")
print("ok: a workspace's member buys for it, the fact saying who")
if "open-payment-portal" in catalogue("e2e-pay-maria", workspace):
    fail("a member is offered the workspace's portal")
refused("e2e-pay-maria", "open-payment-portal", {"TenantId": workspace}, ["open-payment-portal"], tenant=workspace)
if not send("e2e-pay-renter", "open-payment-portal", {"TenantId": workspace}, tenant=workspace)["answer"].get("url"):
    fail("the workspace's owner got no portal")
print("ok: only the workspace's owner opens its portal")
send("e2e-pay-renter", "close-workspace", {"TenantId": workspace, "Reason": "lane"}, tenant=workspace)
send("e2e-pay-admin", "refund-cash", {"TenantId": workspace, "RefundId": "after-close", "PaymentRef": team, "Reason": "closing"})
eventually("the refund on the closed workspace", lambda: count(workspace, "CashTakenBackV1") == 1, seconds=90)
time.sleep(3)
if count(workspace, "CashTakenBackV1") != 1:
    fail("the refund on the closed workspace counted more than once")
print("ok: a refund reaches a workspace once closed, counted once")

# 11. A US address: without a postal code the page cannot place it for tax, refused in words; with one and a state the page opens, the customer's address carrying both.
US = {"TenantId": RENTER, "LegalName": "Windlet Test Inc", "AddressLines": ["1 Market Street", "San Francisco"], "Country": "US", "BillingEmail": "bills@example.com"}
if session["automatic_tax"]["enabled"]:
    send("e2e-pay-renter", "set-billing-identity", US)
    eventually("the US identity", lambda: (ask("e2e-pay-renter", "get-account")["billing_identity"] or {}).get("country") == "US")
    refused("e2e-pay-renter", "start-top-up", {"TenantId": RENTER, "Amount": 10000000}, ["billing_identity", "PostalCode"])
    print("ok: a US address without a postal code is refused naming PostalCode, nothing charged")
send("e2e-pay-renter", "set-billing-identity", {**US, "PostalCode": "94105", "State": "CA"})
billing = eventually("the postal code read back", lambda: (b := ask("e2e-pay-renter", "get-account")["billing_identity"]) and b.get("postal_code") == "94105" and b)
if (billing["country"], billing["postal_code"], billing["state"]) != ("US", "94105", "CA"):
    fail(f"get-account reads {billing}")
answer = send("e2e-pay-renter", "start-top-up", {"TenantId": RENTER, "Amount": 10000000})["answer"]
if not answer.get("url") or not answer.get("payment_ref"):
    fail(f"start-top-up with a US address answered {answer}")
us_session = stripe("get", f"/v1/checkout/sessions/{answer['payment_ref']}")
address = stripe("get", f"/v1/customers/{us_session['customer']}")["address"]
if us_session["status"] != "open" or (address["postal_code"], address["state"], address["country"]) != ("94105", "CA", "US"):
    fail(f"the US page is {us_session['status']}, the customer's address {address}")
print(f"ok: a US address with its postal code and state opens the payment page (tax {us_session['automatic_tax']['status']}), the customer's address carrying both")
send("e2e-pay-renter", "set-billing-identity", {"TenantId": RENTER, "LegalName": LEGAL_NAME, "AddressLines": ["1 High Street"], "Country": "GB", "BillingEmail": "bills@example.com"})
eventually("the GB identity", lambda: (ask("e2e-pay-renter", "get-account")["billing_identity"] or {}).get("country") == "GB")
answer = send("e2e-pay-renter", "start-top-up", {"TenantId": RENTER, "Amount": 10000000})["answer"]
gb_session = stripe("get", f"/v1/checkout/sessions/{answer['payment_ref']}")
address = stripe("get", f"/v1/customers/{gb_session['customer']}")["address"]
if address["postal_code"] or address["state"] or address["line2"] or address["country"] != "GB":
    fail(f"back on a GB address of one line, the customer's address keeps {address}")
print("ok: back on a GB address of one line, the customer's postal code, state and second line are cleared")

print("ALL GREEN")
