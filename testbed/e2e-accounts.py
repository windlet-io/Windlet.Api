"""THE ACCOUNT'S LIFE THROUGH THE BUS: Windlet.Accounting and Windlet.Synchroniser on the testbed, no API, no person.

A throwaway account (`e2e-<uuid>`, an @example.com address) is onboarded, given a key (its hash) and closed by commands
published straight onto `sbq-windlet-accounting`, as the API will send them; each step is read back from the one document
the Synchroniser projects into `windlet-platform-dev`. Free, seconds.

    python Windlet.Api/testbed/e2e-accounts.py           (KEEP=1 leaves the account standing)

THE RULE: the run cleans up after itself, whatever happens (atexit): the account's WindletAccounting streams are tombstoned
in KurrentDB, then its partition is deleted from the index, so the next catch-up has nothing to fold back.
"""
import atexit
import base64
import hashlib
import json
import os
import sys
import time
import urllib.parse
import urllib.request
import uuid

RABBIT = os.environ.get("WINDLET_RABBIT_MGMT", "http://127.0.0.1:15672")
KURRENT = os.environ.get("WINDLET_KURRENT", "http://127.0.0.1:2113")
ES = os.environ.get("WINDLET_ES", "http://127.0.0.1:9200")
INDEX = "windlet-platform-dev"
QUEUE = "sbq-windlet-accounting"
TENANT = f"e2e-{uuid.uuid4()}"
EMAIL = f"{TENANT}@example.com"


def http(method, url, body=None, headers=None, auth=None):
    data = json.dumps(body).encode() if body is not None else None
    h = {"Content-Type": "application/json", **(headers or {})}
    if auth:
        h["Authorization"] = "Basic " + base64.b64encode(auth.encode()).decode()
    req = urllib.request.Request(url, data=data, method=method, headers=h)
    try:
        with urllib.request.urlopen(req, timeout=15) as r:
            raw = r.read()
            return r.status, (json.loads(raw) if raw else None)
    except urllib.error.HTTPError as e:
        raw = e.read()
        try:
            return e.code, json.loads(raw)
        except ValueError:
            return e.code, raw.decode(errors="replace")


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


def fail(message):
    print(f"E2E RED: {message}")
    sys.exit(1)


def cleanup():
    if os.environ.get("KEEP") == "1":
        print(f"KEEP=1: {TENANT} left standing")
        return
    atom = {"Accept": "application/vnd.eventstore.atom+json"}
    streams, url = set(), f"{KURRENT}/streams/%24all/head/backward/500"
    for _ in range(6):
        s, page = http("GET", url, headers=atom, auth="admin:changeit")
        if s != 200:
            break
        for e in page.get("entries", []):
            sid = e.get("title", "").split("@", 1)[-1]
            if sid.startswith("WindletAccounting-") and sid.endswith(TENANT):
                streams.add(sid)
        nxt = [l["uri"] for l in page.get("links", []) if l.get("relation") == "next"]
        if not nxt:
            break
        url = nxt[0]
    for sid in sorted(streams):
        s, _ = http("DELETE", f"{KURRENT}/streams/{urllib.parse.quote(sid, safe='')}", headers={"ES-HardDelete": "true"}, auth="admin:changeit")
        print(f"tombstoned {sid}: {s}")
    http("POST", f"{ES}/{INDEX}/_refresh")
    s, r = http("POST", f"{ES}/{INDEX}/_delete_by_query?refresh=true",
                {"query": {"term": {"partition.keyword": TENANT}}})
    print(f"deleted {r.get('deleted') if isinstance(r, dict) else r} document(s) of {TENANT}")


atexit.register(cleanup)
print(f"account {TENANT}")

publish("OnboardIndividual", "onboard-individual/1.0", {"UserId": TENANT, "Email": EMAIL})
account(lambda d: d.get("docType") == "Account" and d.get("kind") == "individual", "onboarded: an individual Account in its own partition")

key_hash = hashlib.sha256(uuid.uuid4().bytes).hexdigest()
publish("GenerateApiKey", "generate-api-key/1.0", {"TenantId": TENANT, "Hash": key_hash})
account(lambda d: d.get("keyHash") == key_hash, "a key: its hash on the Account, never the key")

publish("CloseAccount", "close-account/1.0", {"TenantId": TENANT, "Reason": "e2e run"})
doc = account(lambda d: d.get("closedAt"), "closed: closedAt set and the key cleared")
if doc.get("keyHash"):
    fail("the closed account still carries its key's hash")

print("E2E GREEN: onboarded, keyed and closed through the bus, each step read back from the projection")
