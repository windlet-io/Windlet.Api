"""THE ACCOUNT'S LIFE THROUGH THE BUS: Windlet.Accounting and Windlet.Synchroniser on the testbed, no API, no person.

A throwaway account (`e2e-<uuid>`, an @example.com address) is onboarded, given a key (its hash) and closed by commands
published straight onto `sbq-windlet-accounting`, as the API sends them; each step is read back from the one document
the Synchroniser projects into `windlet-platform-dev`. Free, seconds.

    python Windlet.Api/testbed/e2e-accounts.py           (KEEP=1 leaves the account standing)

THE RULE: the run cleans up after itself, whatever happens (atexit, `e2e_support.Cleanup`).
"""
import atexit
import hashlib
import json
import time
import urllib.parse
import uuid

from e2e_support import ES, INDEX, QUEUE, RABBIT, Cleanup, fail, http, new_account, require_consumer, sweep

TENANT, EMAIL = new_account()
last_ms = 0


def stamp():
    # The account takes a command stamped at or before its last change as a replay, so every step is stamped strictly later
    # than the one before, to the millisecond: two steps in the same second must not read as one.
    global last_ms
    last_ms = max(int(time.time() * 1000), last_ms + 1)
    return time.strftime("%Y-%m-%dT%H:%M:%S", time.gmtime(last_ms // 1000)) + f".{last_ms % 1000:03d}Z"


def publish(kind, schema, data):
    # The envelope as the worker binds it (CloudEventRequest's own names); the Source is the one its mappers are keyed by.
    envelope = {"Id": str(uuid.uuid4()), "Time": stamp(),
                "Type": kind, "Source": "accounting", "DataSchema": schema, "DataContentType": "application/json", "Data": data}
    s, r = http("POST", f"{RABBIT}/api/exchanges/%2F/amq.default/publish",
                {"properties": {}, "routing_key": QUEUE, "payload": json.dumps(envelope), "payload_encoding": "string"}, auth="guest:guest")
    if s != 200 or not r.get("routed"):
        fail(f"{kind} was not routed to {QUEUE}: {s} {r}")
    print(f"published {kind}")


def account(until, what, seconds=20):
    deadline = time.time() + seconds
    doc = None
    while time.time() < deadline:
        s, r = http("GET", f"{ES}/{INDEX}/_doc/{urllib.parse.quote(TENANT + ':' + TENANT, safe='')}")
        if s == 200:
            doc = r["_source"]
            if until(doc):
                print(f"ok: {what}")
                return doc
        time.sleep(0.5)
    fail(f"{what}: the Account document reads {json.dumps(doc)[:400] if doc else 'nothing'}")


require_consumer()
sweep()
atexit.register(Cleanup(TENANT).run)
print(f"account {TENANT}")

publish("OnboardIndividual", "onboard-individual/1.0", {"UserId": TENANT, "Email": EMAIL})
account(lambda d: d.get("docType") == "Account" and d.get("kind") == "individual", "onboarded: an individual Account in its own partition")

key_hash = hashlib.sha256(uuid.uuid4().bytes).hexdigest()
publish("GenerateApiKey", "generate-api-key/1.0", {"TenantId": TENANT, "Hash": key_hash})
account(lambda d: key_hash in (d.get("keyHashes") or []), "a key: its hash on the Account, never the key")

publish("CloseAccount", "close-account/1.0", {"TenantId": TENANT, "Reason": "e2e run"})
doc = account(lambda d: d.get("closedAt"), "closed: closedAt set and the key cleared")
if doc.get("keyHash") or doc.get("keyHashes") or doc.get("apiKeysJson"):
    fail("the closed account still carries a key's hash")

print("E2E GREEN: onboarded, keyed and closed through the bus, each step read back from the projection")
