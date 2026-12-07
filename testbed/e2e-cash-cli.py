"""AN ACCOUNT'S CASH WITH best-cli, AS OUTSIDERS: Windlet.Api on the testbed over Accounting and the Synchroniser (Windlet.Ui#96, its first slice).

An administrator's agent, signed in with `best login` on the admin manifest, gives a renter cash. The renter, signed in the same way on
their own account, reads it on `get-cash` and `get-cash-history` and hears it on their event stream, and the admin feed tells it with who gave
it. The administrator's agent reads back on `get-account-cash` what the account holds and who gave each grant, which the renter cannot read.
Sent twice it counts once, one event on the account's Funding stream; another amount under the same id, and what a grant cannot take, are
refused in words naming the field. The renter is never offered it, and says who their invoices name, read back on `get-account`, the same
again appending nothing. A workspace's people share one figure, and only its owner sets who it is invoiced as.

Everything goes through `best`. What stands in for what no outsider does: the platform's dev credential opens each account and approves each
sign-in for the person (a browser, on windlet.io), and the lane reads the streams to count the events. Free, under a minute.

    python Windlet.Api/testbed/e2e-cash-cli.py             (KEEP=1 leaves it all standing)
    python Windlet.Api/testbed/e2e-cash-cli.py --restart   (also restarts the Synchroniser: what it replays over the last index adds nothing)

`WINDLET_BEST` names the best-cli to run, by default `best` on the PATH: it must know `--tenant`.

THE RULE: the run cleans up after itself, whatever happens (atexit, `e2e_support.Cleanup`, the administrator's key and registration, the
workspace's invitations and the run's credential file).
"""
import atexit
import json
import os
import shutil
import subprocess
import sys
import tempfile
import time
import urllib.parse
import uuid

from e2e_support import API, ATOM, ES, INDEX, KURRENT, PLATFORM, PLATFORM_KEY, Cleanup, delete_invitations, end_cleanup, fail, http, new_account, require_consumer, sweep, tombstoned

BEST = os.environ.get("WINDLET_BEST", "best")
ADMIN = "e2e-cash-testbed"
ADMIN_LABEL = "e2e-cash lane"
LANE = f"{API}/api/best/tenants/{PLATFORM}"
home = tempfile.mkdtemp(prefix="windlet-e2e-best-")
credentials = os.path.join(home, "credentials.json")
cleanups = {}
registrations = set()
workspace = None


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
    if workspace and delete_invitations(workspace) is None:
        problems.append("the workspace's invitations could not be deleted")
    envelope = {"specversion": "1.0", "id": str(uuid.uuid4()), "source": "e2e-cash-cli", "type": "RevokeAdminKey",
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
    end_cleanup("an account's cash", problems)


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


def platform(tenant, schema, kind, data, headers=None):
    """What stands in for the person's browser, and for what opens an account."""
    envelope = {"specversion": "1.0", "id": str(uuid.uuid4()), "source": "e2e-cash-cli", "type": kind,
                "datacontenttype": "application/json", "dataschema": f"{schema}/1.0", "data": data}
    s, r = http("POST", f"{API}/api/best/tenants/{tenant}/commands", envelope, headers={"X-Api-Key": PLATFORM_KEY, "Content-Type": "application/cloudevents+json", **(headers or {})})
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


def catalogue(person, tenant=None):
    return {c["schema"] for c in holds(["commands", person], tenant)}


def recipes(person, tenant=None):
    return {w["id"].rsplit(".", 1)[-1] for w in holds(["workflows", person], tenant)["workflows"]}


def told(person, grant, tenant=None):
    """What `best events` reads of this grant; the change stream tells it just after the read model reads it."""
    answer = holds(["events", person, "--type", "CashGranted", "--correlation-id", grant], tenant)
    return answer["events"] if isinstance(answer, dict) else answer


def stream_events(stream):
    """The events on a stream, oldest first, their types and bodies, as the lane counts them: [] while it has none."""
    s, page = http("GET", f"{KURRENT}/streams/{urllib.parse.quote(stream, safe='')}/head/backward/100?embed=body", headers=ATOM, auth="admin:changeit")
    if s == 404:
        return []
    if s != 200:
        fail(f"{stream} could not be read: {s}")
    return list(reversed(page.get("entries", [])))


def funding(tenant):
    return stream_events(f"WindletAccounting-Funding-{tenant}")


def billing_facts(tenant):
    return [e for e in stream_events(f"WindletAccounting-ManagingAccount-{tenant}") if e["eventType"].endswith("BillingIdentitySetV1")]


def sign_in(connection, tenant, email):
    """A first sign-in, then `best login` redeeming the device flow the person approved in their browser."""
    cleanup = Cleanup(tenant, walk=False)
    cleanups[tenant] = cleanup
    platform(tenant, "onboard-individual", "OnboardIndividual", {"UserId": tenant, "Email": email})
    eventually(f"{tenant} opened", lambda: http("GET", f"{API}/api/best/tenants/{tenant}/queries/get-account", headers={"X-Api-Key": PLATFORM_KEY})[0] == 200)
    s, asked = http("POST", f"{API}/api/best/auth/device", form={"client_id": "best-cli", "connection": connection, "agent_label": f"{tenant} cash lane"})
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
MARIA, MARIA_EMAIL = new_account()
sign_in("e2e-renter", RENTER, RENTER_EMAIL)
sign_in("e2e-maria", MARIA, MARIA_EMAIL)
sign_in_admin("e2e-cash-admin")

# 1. What each is offered: the administrator's agent gives cash, the renter reads it and is never offered giving it.
if "grant-cash" not in catalogue("e2e-cash-admin") or "give-an-account-cash" not in recipes("e2e-cash-admin"):
    fail("the admin lane does not offer grant-cash and its recipe")
if "grant-cash" in catalogue("e2e-renter") or "set-billing-identity" not in catalogue("e2e-renter"):
    fail("the renter's catalogue is not an account's")
if not {"see-your-cash", "set-who-your-invoices-name"} <= recipes("e2e-renter"):
    fail("the renter's route does not offer its recipes")
refused("e2e-renter", "grant-cash", {"TenantId": RENTER, "GrantId": "mine", "Amount": 1, "Reason": "free money"}, ["grant-cash"])
print("ok: the admin lane offers grant-cash, and the renter is neither offered nor let send it")

# 2. An account that never held any reads nothing held.
cash = ask("e2e-renter", "get-cash")
if (cash["currency"], cash["balance"], cash["available"], cash["changed_at"]) != ("EUR", 0, 0, None):
    fail(f"get-cash before any grant reads {cash}")
history = ask("e2e-renter", "get-cash-history")
if history["entries"] != [] or history["next"] is not None:
    fail(f"get-cash-history before any grant reads {history}")
print("ok: an account that never held any reads 0 in the menu's currency")

# 3. A grant shows on the renter's get-cash and history at once, and on the stream, with who gave it on the feed alone.
send("e2e-cash-admin", "grant-cash", {"TenantId": RENTER, "GrantId": "beta-1", "Amount": 25000000, "Reason": "beta credit"})
cash = ask("e2e-renter", "get-cash")
if (cash["balance"], cash["available"]) != (25000000, 25000000) or not cash["changed_at"]:
    fail(f"get-cash after the grant reads {cash}")
print("ok: the grant shows on the renter's get-cash as soon as it is answered")
history = ask("e2e-renter", "get-cash-history")
entry = history["entries"][0] if len(history["entries"]) == 1 else fail(f"get-cash-history reads {history}")
if (entry["type"], entry["ref"], entry["amount"], entry["balance"], entry["reason"]) != ("CashGranted", "beta-1", 25000000, 25000000, "beta credit"):
    fail(f"the history's entry reads {entry}")
if ADMIN in json.dumps(history):
    fail("the account reads who the administrator was on its history")
print("ok: the renter's get-cash-history holds the fact, and never who gave it")
mine = eventually("the grant on the renter's event stream", lambda: told("e2e-renter", "beta-1"))
data = mine[0]["data"]
if (len(mine), data.get("grant_id"), data.get("amount"), data.get("balance"), data.get("reason")) != (1, "beta-1", 25000000, 25000000, "beta credit") or "granted_by" in data or "account" in data:
    fail(f"best events on the renter reads {mine}")
print("ok: best events tells the renter the grant, without who gave it")
feed = eventually("the grant on the admin feed", lambda: [e for e in told("e2e-cash-admin", "beta-1") if e["data"].get("account") == RENTER])
data = feed[0]["data"]
if (len(feed), data.get("amount"), data.get("balance"), data.get("granted_by")) != (1, 25000000, 25000000, ADMIN):
    fail(f"best events on the admin feed reads {feed}")
print("ok: the admin feed tells the grant with the account and who gave it")
facts = funding(RENTER)
if len(facts) != 1 or not facts[0]["eventType"].endswith("CashGrantedV1"):
    fail(f"the account's Funding stream holds {[e['eventType'] for e in facts]}")
held = facts[0]
metadata = json.loads(held["metaData"]) if isinstance(held.get("metaData"), str) else held.get("metaData", {})
if metadata.get("sender-id") != ADMIN or metadata.get("sender-kind") != "admin":
    fail(f"the fact's metadata names {metadata.get('sender-id')} as {metadata.get('sender-kind')}, not the administrator")
print("ok: one CashGrantedV1 on WindletAccounting-Funding-<account>, the administrator its sender in the metadata")

# 4. Sent twice, it counts once.
send("e2e-cash-admin", "grant-cash", {"TenantId": RENTER, "GrantId": "beta-1", "Amount": 25000000, "Reason": "beta credit"})
time.sleep(2)
cash = ask("e2e-renter", "get-cash")
if cash["balance"] != 25000000 or len(funding(RENTER)) != 1:
    fail(f"the same grant again moved the balance to {cash['balance']} with {len(funding(RENTER))} events")
told_grants = len(told("e2e-renter", "beta-1"))
if told_grants != 1:
    fail(f"the same grant sent twice was told {told_grants} times, not once")
print("ok: sent twice it counts once: the balance, the one event, the one told")

# 4b. The administrator's agent reads what the account holds and who gave each grant; the renter cannot, and what it names wrong is refused in words.
held = ask("e2e-cash-admin", "get-account-cash", account=RENTER)
entry = held["entries"][0] if len(held["entries"]) == 1 else fail(f"get-account-cash reads {held}")
if (held["account"], held["currency"], held["balance"], held["available"]) != (RENTER, "EUR", 25000000, 25000000) or not held["changed_at"]:
    fail(f"get-account-cash reads {held}")
if (entry["type"], entry["ref"], entry["amount"], entry["granted_by"], entry["granted_by_self"]) != ("CashGranted", "beta-1", 25000000, ADMIN, True):
    fail(f"get-account-cash's entry reads {entry}")
print("ok: get-account-cash reads the renter's balance and the grant, with the administrator who gave it")
for person, tenant, params, words in [("e2e-renter", None, {"account": RENTER}, ["get-account-cash"]),
                                      ("e2e-cash-admin", None, {"account": f"e2e-{uuid.uuid4()}"}, ["account", "no account"]),
                                      ("e2e-cash-admin", None, {"account": "fleet-001"}, ["account", "fleet"])]:
    code, out, err = best("query", person, "get-account-cash", *[x for k, v in params.items() for x in ("--param", f"{k}={v}")], tenant=tenant)
    if code == 0 or not all(w in out + err for w in words):
        fail(f"get-account-cash by {person} with {params} should be refused saying {words}, and exited {code}: {(out + err).strip()[:400]}")
print("ok: the renter is refused get-account-cash, and an unknown account or the fleet's is refused in words")

# 5. What it cannot take is refused in words naming the field, appending nothing.
refused("e2e-cash-admin", "grant-cash", {"TenantId": RENTER, "GrantId": "beta-1", "Amount": 1, "Reason": "beta credit"}, ["GrantId", "25000000"])
refused("e2e-cash-admin", "grant-cash", {"TenantId": RENTER, "GrantId": "zero", "Amount": 0, "Reason": "beta credit"}, ["Amount"])
refused("e2e-cash-admin", "grant-cash", {"TenantId": RENTER, "GrantId": "too-much", "Amount": 1000000000001, "Reason": "beta credit"}, ["Amount"])
refused("e2e-cash-admin", "grant-cash", {"TenantId": RENTER, "GrantId": "with space", "Amount": 1, "Reason": "beta credit"}, ["GrantId"])
refused("e2e-cash-admin", "grant-cash", {"TenantId": RENTER, "GrantId": "no-reason", "Amount": 1, "Reason": " "}, ["Reason"])
refused("e2e-cash-admin", "grant-cash", {"TenantId": f"e2e-{uuid.uuid4()}", "GrantId": "nobody", "Amount": 1, "Reason": "beta credit"}, ["TenantId"])
refused("e2e-cash-admin", "grant-cash", {"TenantId": "fleet-001", "GrantId": "fleet", "Amount": 1, "Reason": "beta credit"}, ["TenantId", "fleet"])
if len(funding(RENTER)) != 1:
    fail("a refused grant appended to the account's Funding stream")
print("ok: another amount under the same id, a bad amount, id or reason, an unknown account and the fleet are refused naming the field")

# 6. Another grant adds, under an id in another case, and the history pages newest first.
send("e2e-cash-admin", "grant-cash", {"TenantId": RENTER, "GrantId": "Beta.2_B", "Amount": 1000000, "Reason": "compensation"})
cash = ask("e2e-renter", "get-cash")
if cash["balance"] != 26000000:
    fail(f"the second grant left {cash}")
first = ask("e2e-renter", "get-cash-history", limit=1)
if [e["ref"] for e in first["entries"]] != ["Beta.2_B"] or first["entries"][0]["balance"] != 26000000 or not first["next"]:
    fail(f"the history's first page reads {first}")
second = ask("e2e-renter", "get-cash-history", limit=1, after=first["next"])
if [e["ref"] for e in second["entries"]] != ["beta-1"] or second["next"] is not None:
    fail(f"the history's second page reads {second}")
stamp = first["entries"][0]["at"]
if "Beta.2_B" not in [e["ref"] for e in ask("e2e-renter", "get-cash-history", **{"from": stamp, "to": stamp})["entries"]]:
    fail("a fact is not found by a window of its own time, both ends included")
if ask("e2e-renter", "get-cash-history", to="2000-01-01T00:00:00Z")["entries"] != []:
    fail("a window before the first fact reads facts")
send("e2e-cash-admin", "grant-cash", {"TenantId": RENTER, "GrantId": "Beta.2_B", "Amount": 1000000, "Reason": "compensation"})
if ask("e2e-renter", "get-cash")["balance"] != 26000000 or len(funding(RENTER)) != 2:
    fail("the id in another case was not found again, so it counted twice")
print("ok: another grant adds, the history pages newest first and narrows by time, and an id keeps its case")

# 7. The renter's own cash is theirs: another account reads none of it.
if ask("e2e-maria", "get-cash")["balance"] != 0:
    fail("another account reads the renter's cash")
code, out, err = best("query", "e2e-maria", "get-cash", tenant=RENTER)
if code == 0 or "NOT_A_MEMBER" not in out + err:
    fail(f"another account's key on the renter's route exited {code}: {(out + err).strip()[:300]}")
print("ok: another account reads its own 0, and is refused on the renter's route")

# 8. The renter's agent says who the invoices name, read back on get-account; the same again appends nothing.
if ask("e2e-renter", "get-account")["billing_identity"] is not None:
    fail("an account reads a billing identity before one is set")
identity = {"TenantId": RENTER, "LegalName": "Windlet Test Ltd", "RegistrationNumber": "12345678", "AddressLines": ["1 High Street", "London"], "Country": "gb", "BillingEmail": "Bills@Example.com"}
send("e2e-renter", "set-billing-identity", identity)
billing = ask("e2e-renter", "get-account")["billing_identity"]
if (billing["legal_name"], billing["registration_number"], billing["address_lines"], billing["country"], billing["billing_email"]) != ("Windlet Test Ltd", "12345678", ["1 High Street", "London"], "GB", "bills@example.com") or not billing["set_at"]:
    fail(f"get-account's billing_identity reads {billing}")
print("ok: a person's agent sets a billing identity, read back on get-account as the component keeps it")
if len(billing_facts(RENTER)) != 1:
    fail(f"the account's stream holds {len(billing_facts(RENTER))} BillingIdentitySetV1")
send("e2e-renter", "set-billing-identity", {**identity, "Country": "GB", "BillingEmail": "bills@example.com"})
time.sleep(2)
if len(billing_facts(RENTER)) != 1:
    fail("the same billing identity again appended a fact")
refused("e2e-renter", "set-billing-identity", {**identity, "Country": "GBR"}, ["Country"])
refused("e2e-renter", "set-billing-identity", {**identity, "BillingEmail": "not-an-email"}, ["BillingEmail"])
refused("e2e-renter", "set-billing-identity", {**identity, "LegalName": " "}, ["LegalName"])
send("e2e-renter", "set-billing-identity", {"TenantId": RENTER, "LegalName": "Windlet Test Holdings", "AddressLines": ["2 High Street"], "Country": "IE", "BillingEmail": "bills@example.com"})
billing = ask("e2e-renter", "get-account")["billing_identity"]
if (billing["legal_name"], billing["registration_number"], billing["country"]) != ("Windlet Test Holdings", None, "IE") or len(billing_facts(RENTER)) != 2:
    fail(f"another identity did not replace it whole: {billing}")
print("ok: the same identity again appends nothing, what an invoice cannot carry is refused naming the field, and another replaces it whole")
us = {"TenantId": RENTER, "LegalName": "Windlet Test Inc", "AddressLines": ["1 Market Street", "San Francisco"], "Country": "US", "BillingEmail": "bills@example.com", "PostalCode": " 94105", "State": "CA"}
send("e2e-renter", "set-billing-identity", us)
billing = ask("e2e-renter", "get-account")["billing_identity"]
if (billing["country"], billing["postal_code"], billing["state"]) != ("US", "94105", "CA") or len(billing_facts(RENTER)) != 3:
    fail(f"a US identity reads {billing}")
facts = [json.loads(f["data"]) if isinstance(f.get("data"), str) else f.get("data", {}) for f in billing_facts(RENTER)]
if (facts[-1].get("PostalCode"), facts[-1].get("State")) != ("94105", "CA") or facts[-2].get("PostalCode") is not None:
    fail(f"the facts carry {[(f.get('PostalCode'), f.get('State')) for f in facts]}")
refused("e2e-renter", "set-billing-identity", {**us, "PostalCode": "9" * 17}, ["PostalCode"])
send("e2e-renter", "set-billing-identity", {**us, "PostalCode": "94103"})
if ask("e2e-renter", "get-account")["billing_identity"]["postal_code"] != "94103" or len(billing_facts(RENTER)) != 4:
    fail("another postal code alone did not set a new identity")
print("ok: a US identity holds its postal code and state, trimmed, on get-account and on its fact; one too long is refused naming it, and another alone is a new identity")

# 9. A workspace's people share one figure, and only its owner says who it is invoiced as.
workspace = send("e2e-renter", "create-workspace", {"TenantId": RENTER, "Name": "Cash Lane Ltd"})["correlationId"]
cleanups[workspace] = Cleanup(workspace, walk=False)
cleanups[workspace].stream(f"WindletAccounting-Collaborating-{workspace}")
send("e2e-renter", "invite-member", {"TenantId": workspace, "Email": MARIA_EMAIL}, tenant=workspace)
invitation = ask("e2e-maria", "list-invitations")["invitations"][0]["invitation_id"]
send("e2e-maria", "accept-invitation", {"TenantId": MARIA, "InvitationId": invitation})
send("e2e-cash-admin", "grant-cash", {"TenantId": workspace, "GrantId": "team-1", "Amount": 5000000, "Reason": "beta credit"})
for person in ("e2e-renter", "e2e-maria"):
    if ask(person, "get-cash", tenant=workspace)["balance"] != 5000000:
        fail(f"{person} does not read the workspace's cash")
    if [e["ref"] for e in ask(person, "get-cash-history", tenant=workspace)["entries"]] != ["team-1"]:
        fail(f"{person} does not read the workspace's history")
if ask("e2e-renter", "get-cash")["balance"] != 26000000 or ask("e2e-maria", "get-cash")["balance"] != 0:
    fail("the workspace's grant moved a person's own cash")
print("ok: a workspace's people read one figure, apart from each person's own")
if "set-billing-identity" in catalogue("e2e-maria", workspace) or "set-billing-identity" not in catalogue("e2e-renter", workspace):
    fail("the workspace's catalogue does not keep set-billing-identity to its owner")
theirs = {"TenantId": workspace, "LegalName": "Cash Lane Ltd", "AddressLines": ["1 Lane"], "Country": "GB", "BillingEmail": "team@example.com"}
refused("e2e-maria", "set-billing-identity", theirs, ["set-billing-identity"], tenant=workspace)
send("e2e-renter", "set-billing-identity", theirs, tenant=workspace)
if ask("e2e-maria", "get-account", tenant=workspace)["billing_identity"]["legal_name"] != "Cash Lane Ltd":
    fail("the workspace does not read the billing identity its owner set")
print("ok: a member is neither offered nor let set the workspace's billing identity, and its owner sets it")

# 10. What every start replays over the last index adds nothing, and what comes after adds once.
if "--restart" in sys.argv:
    before = ask("e2e-renter", "get-cash")
    p = subprocess.run(["pwsh", os.path.join(os.path.dirname(os.path.abspath(__file__)), "restart-component.ps1"), "synchroniser"], capture_output=True, text=True, encoding="utf-8", timeout=280)
    if p.returncode != 0:
        fail(f"the Synchroniser did not restart: {(p.stdout + p.stderr)[-400:]}")
    if ask("e2e-renter", "get-cash")["balance"] != before["balance"]:
        fail("the balance moved as the Synchroniser came back")
    grant = {"TenantId": RENTER, "GrantId": "after-restart", "Amount": 3000000, "Reason": "beta credit"}

    def granted():
        # Not confirmed while it replays: the same GrantId again counts once, as the command says.
        return best("send", "e2e-cash-admin", "grant-cash", "--data", json.dumps(grant), "--yes")[0] == 0
    eventually("the grant after the restart", granted, seconds=240)
    balance = eventually("the balance after the restart", lambda: (lambda c: c if c["balance"] != before["balance"] else None)(ask("e2e-renter", "get-cash")), seconds=240)["balance"]
    if balance != 29000000 or len(funding(RENTER)) != 3:
        fail(f"after the restart the balance is {balance}, with {len(funding(RENTER))} events: the replay added what it had added")
    if [e["balance"] for e in ask("e2e-renter", "get-cash-history")["entries"]] != [29000000, 26000000, 25000000]:
        fail("the history's balances moved over the replay")
    if len(eventually("the grant told after the restart", lambda: told("e2e-renter", "beta-1"))) != 1:
        fail("the replay told a grant again")
    print("ok: a Synchroniser restart leaves the balance, the history and the stream as they were, and a grant after it adds once")

print("ALL GREEN")
