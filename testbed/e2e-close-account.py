"""A PERSON'S ACCOUNT CLOSES (Windlet.Ui#72): through Windlet.Accounting and Windlet.Synchroniser, on the real stores.

One throwaway account is onboarded and keyed through the bus, and its agent sets a setting, so the read model holds more of it than
the account itself. Its close is put on Accounting's queue, where the API routes the person's `close-account` (only a signed-in person
sends it at the edge, which a lane cannot be):
1. Accounting's aggregate records AccountClosedV1 on the account's stream, once.
2. The Synchroniser stamps the Account document closed and removes what the account's own stream had put in its partition.
3. The account's key opens nothing any more.
4. The close delivered again records nothing more.

Free, seconds.

    python Windlet.Api/testbed/e2e-close-account.py

THE RULE: the run cleans up after itself, whatever happens (atexit): the account and its streams (`e2e_support.Cleanup`).
"""
import atexit
import hashlib
import json
import time
import urllib.parse
import uuid

from e2e_support import API, ATOM, ES, INDEX, KURRENT, QUEUE, RABBIT, Cleanup, fail, http, new_account, require_consumer

last_ms = 0


def stamp():
    global last_ms
    last_ms = max(int(time.time() * 1000), last_ms + 1)
    return time.strftime("%Y-%m-%dT%H:%M:%S", time.gmtime(last_ms // 1000)) + f".{last_ms % 1000:03d}Z"


def publish(kind, schema, data):
    envelope = {"Id": str(uuid.uuid4()), "Time": stamp(), "Type": kind, "Source": "accounting", "DataSchema": schema, "DataContentType": "application/json", "Data": data}
    s, r = http("POST", f"{RABBIT}/api/exchanges/%2F/amq.default/publish",
                {"properties": {}, "routing_key": QUEUE, "payload": json.dumps(envelope), "payload_encoding": "string"}, auth="guest:guest")
    if s != 200 or not r.get("routed"):
        fail(f"{kind} was not routed to {QUEUE}: {s} {r}")


def eventually(what, probe, seconds=40):
    deadline = time.time() + seconds
    while True:
        value = probe()
        if value:
            return value
        if time.time() > deadline:
            fail(f"{what} did not hold within {seconds}s")
        time.sleep(0.5)


def partition(tenant):
    """Every document of the account's partition, as (docType, id)."""
    http("POST", f"{ES}/{INDEX}/_refresh")
    s, r = http("POST", f"{ES}/{INDEX}/_search?size=200", {"query": {"term": {"partition.keyword": tenant}}})
    if s != 200:
        fail(f"the index answered {s}")
    return sorted((h["_source"].get("docType"), h["_source"].get("id")) for h in r["hits"]["hits"])


def account_doc(tenant):
    s, r = http("GET", f"{ES}/{INDEX}/_doc/{urllib.parse.quote(tenant + ':' + tenant, safe='')}")
    return r["_source"] if s == 200 else None


def facts(tenant):
    s, page = http("GET", f"{KURRENT}/streams/WindletAccounting-ManagingAccount-{tenant}/0/forward/200", headers=ATOM, auth="admin:changeit")
    if s != 200:
        fail(f"the account's stream answered {s}")
    return [e.get("summary") or e.get("eventType") for e in reversed(page.get("entries") or [])]


require_consumer()
tenant, email = new_account()
atexit.register(Cleanup(tenant).run)
key = uuid.uuid4().hex + uuid.uuid4().hex
key_hash = hashlib.sha256(key.encode()).hexdigest()
publish("OnboardIndividual", "onboard-individual/1.0", {"UserId": tenant, "Email": email})
publish("GenerateApiKey", "generate-api-key/1.0", {"TenantId": tenant, "Hash": key_hash})
eventually(f"{tenant} keyed", lambda: (d := account_doc(tenant)) and key_hash in (d.get("keyHashes") or []))

envelope = {"specversion": "1.0", "id": str(uuid.uuid4()), "source": "e2e-close-account", "type": "SetSetting", "datacontenttype": "application/json",
            "dataschema": "set-setting/1.0", "data": {"Name": "node.upgrades", "Value": "automatic"}}
s, r = http("POST", f"{API}/api/best/tenants/{tenant}/commands", envelope, headers={"X-Api-Key": key, "Content-Type": "application/cloudevents+json"})
if s != 201:
    fail(f"set-setting answered {s}: {str(r)[:300]}")
before = eventually("the account's setting in the read model", lambda: (p := partition(tenant)) and any(t == "TenantSetting" for t, _ in p) and p)
print(f"ok: the account is open with a key and a setting; its partition holds {[t for t, _ in before]}", flush=True)

s, r = http("POST", f"{API}/api/best/tenants/{tenant}/commands",
            {**envelope, "id": str(uuid.uuid4()), "type": "CloseAccount", "dataschema": "close-account/1.0", "data": {}}, headers={"X-Api-Key": key, "Content-Type": "application/cloudevents+json"})
if s != 403:
    fail(f"an agent's close-account answered {s}, not 403: {str(r)[:300]}")
print("ok: the account's agent is refused close-account at the edge: only the signed-in person sends it", flush=True)

publish("CloseAccount", "close-account/1.0", {"TenantId": tenant, "Reason": "e2e close"})
closed = eventually("the account reading closed", lambda: (d := account_doc(tenant)) and d.get("closedAt") and d)
after = eventually("the account's own documents gone", lambda: (p := partition(tenant)) is not None and not any(t == "TenantSetting" for t, _ in p) and (p or [("none", "")]))
if [t for t, _ in after] != ["Account"]:
    fail(f"after the close the partition holds {after}, not the closed account alone")
if closed.get("keyHashes") or closed.get("keyHash"):
    fail("the closed account still holds a key")
print(f"ok: closed at {closed['closedAt']}: its partition holds the closed account alone, its key gone", flush=True)

s, _ = http("GET", f"{API}/api/best/tenants/{tenant}/queries/get-account", headers={"X-Api-Key": key})
if s not in (401, 403):
    fail(f"the closed account's key still opens it: get-account answered {s}")
print(f"ok: its key opens nothing any more ({s})", flush=True)

publish("CloseAccount", "close-account/1.0", {"TenantId": tenant, "Reason": "e2e close, again"})
time.sleep(3)
told = facts(tenant)
if told.count("AccountClosedV1") != 1:
    fail(f"the account's stream holds {told.count('AccountClosedV1')} AccountClosedV1, not 1: {told}")
print("ok: the close delivered again records nothing: one AccountClosedV1 on the account's stream", flush=True)
print("E2E CLOSE ACCOUNT GREEN", flush=True)
