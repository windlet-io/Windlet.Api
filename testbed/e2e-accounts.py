"""THE ACCOUNT'S LIFE THROUGH THE BUS: Windlet.Accounting and Windlet.Synchroniser on the testbed, no API, no person.

A throwaway account (`e2e-<uuid>`, an @example.com address) is onboarded, given a key (its hash) and closed by commands
published straight onto `sbq-windlet-accounting`, as the API will send them; each step is read back from the one document
the Synchroniser projects into `windlet-platform-dev`. Free, seconds.

    python Windlet.Api/testbed/e2e-accounts.py           (KEEP=1 leaves the account standing)

THE RULE: the run cleans up after itself, whatever happens (atexit): the account's WindletAccounting streams are tombstoned
in KurrentDB, then its partition is deleted from the index; a cleanup that could not finish ends the run red. A tombstoned
stream's events stay in $all until a scavenge, so a Synchroniser started within the day folds a run back (its TestAccounts
rule); every run therefore starts by sweeping the index of the e2e accounts whose stream is tombstoned.
"""
import atexit
import base64
import hashlib
import json
import os
import sys
import time
from datetime import datetime, timedelta, timezone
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


ATOM = {"Accept": "application/vnd.eventstore.atom+json"}


def delete_partition(partition):
    http("POST", f"{ES}/{INDEX}/_refresh")
    s, r = http("POST", f"{ES}/{INDEX}/_delete_by_query?refresh=true", {"query": {"term": {"partition.keyword": partition}}})
    if s != 200 or not isinstance(r, dict):
        return None
    return r.get("deleted", 0)


def kurrent_time(entry):
    try:
        return datetime.fromisoformat(entry["updated"][:26].rstrip("Z") + "+00:00")
    except (KeyError, TypeError, ValueError):
        return None


def kurrent_now():
    # The store's own clock (its newest event), so the walk back to the run's start never compares two machines' clocks;
    # None when the store could not be read.
    try:
        s, page = http("GET", f"{KURRENT}/streams/%24all/head/backward/1", headers=ATOM, auth="admin:changeit")
    except Exception:
        return None
    if s != 200 or not isinstance(page, dict):
        return None
    entries = page.get("entries") or []
    return kurrent_time(entries[0]) if entries else datetime(1970, 1, 1, tzinfo=timezone.utc)


def run_streams():
    # The run's other streams, walking $all back from its head to the store's time when the run started; None when the walk
    # could not finish.
    if STARTED is None:
        return None
    streams, url = set(), f"{KURRENT}/streams/%24all/head/backward/500"
    for _ in range(200):
        try:
            s, page = http("GET", url, headers=ATOM, auth="admin:changeit")
        except Exception:
            return None
        if s != 200:
            return None
        for e in page.get("entries", []):
            sid = e.get("title", "").split("@", 1)[-1]
            if sid.startswith("WindletAccounting-") and sid.endswith(TENANT):
                streams.add(sid)
            when = kurrent_time(e)
            if when and when < STARTED:
                return streams
        nxt = [l["uri"] for l in page.get("links", []) if l.get("relation") == "next"]
        if not nxt:
            return streams
        url = nxt[0]
    return None


def cleanup():
    if os.environ.get("KEEP") == "1":
        print(f"KEEP=1: {TENANT} left standing")
        return
    problems = []
    # The account stream by name whatever the walk finds, so a walk that fails still tombstones the account; each step is
    # tried on its own, so one that fails does not leave the others undone.
    streams = {f"WindletAccounting-ManagingAccount-{TENANT}"}
    try:
        walked = run_streams()
    except Exception:
        walked = None
    if walked is None:
        problems.append("could not walk $all back to the run's start, so only its account stream was tombstoned")
    else:
        streams |= walked
    for sid in sorted(streams):
        try:
            s, _ = http("DELETE", f"{KURRENT}/streams/{urllib.parse.quote(sid, safe='')}", headers={"ES-HardDelete": "true"}, auth="admin:changeit")
        except Exception as e:
            s = f"{type(e).__name__}: {e}"
        print(f"tombstoned {sid}: {s}")
        if s not in (204, 404, 410):
            problems.append(f"{sid} answered {s} to its tombstone")
    try:
        deleted = delete_partition(TENANT)
    except Exception as e:
        deleted = None
    if deleted is None:
        problems.append(f"the index did not delete {TENANT}'s documents")
    else:
        print(f"deleted {deleted} document(s) of {TENANT}")
    if problems:
        print(f"CLEANUP RED: {TENANT} may still stand: " + "; ".join(problems))
        sys.stdout.flush()
        os._exit(1)


def sweep():
    # The e2e accounts a Synchroniser restart folded back after their run tombstoned them.
    s, r = http("POST", f"{ES}/{INDEX}/_search?size=0",
                {"query": {"prefix": {"partition.keyword": "e2e-"}}, "aggs": {"p": {"terms": {"field": "partition.keyword", "size": 500}}}})
    if s == 404:
        return
    if s != 200:
        fail(f"could not list the leftover e2e accounts: {s} {r}")
    for bucket in r["aggregations"]["p"]["buckets"]:
        partition = bucket["key"]
        s, _ = http("GET", f"{KURRENT}/streams/WindletAccounting-ManagingAccount-{partition}/head", headers=ATOM, auth="admin:changeit")
        if s in (404, 410):
            print(f"swept {delete_partition(partition)} document(s) of {partition}, folded back after its run")


def require_consumer():
    # A command published with nobody consuming would wait in the queue and make its account after the run cleaned up.
    s, r = http("GET", f"{RABBIT}/api/queues/%2F/{QUEUE}", auth="guest:guest")
    if s != 200 or not r.get("consumers"):
        fail(f"Windlet.Accounting is not consuming {QUEUE} (start the testbed first): {s} {r if s != 200 else 'consumers=0'}")


require_consumer()
sweep()
STARTED = kurrent_now()
STARTED = STARTED - timedelta(seconds=5) if STARTED else None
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
