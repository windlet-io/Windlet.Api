"""AN IDLE NODE (Windlet.Ui#204): through the API, Windlet.Accounting, Windlet.Market, Windlet.Synchroniser and market-pm.

An administrator sets market.idle_node_seconds to 15. One throwaway account is onboarded and keyed through the bus, with a node of its own
that this lane plays with its key.
1. The node is up with a free card and nothing to run: within the notice market-pm tells the market, and get-nodes gives its idle_since.
2. The account orders small: market-pm places it on the node, and the idle stretch ends (idle_since reads none).
3. The account stops the order: the node is free again, and a new stretch is told, later than the first.
4. The account closes the node: a closed node waits for no order, and idle_since reads none.
5. The node's stream holds exactly two NodeIdledV1 and one NodeIdleEndedV1: one fact a stretch, none at a cadence.
6. market-pm asked the accounts' component to email each stretch, once: the API's log (testbed/logs/api.log) holds two send-idle-node-email
   commands on the account's route, each with its stretch's Since. The testbed has no mail settings, so no email leaves it.

The setting is put back at exit to what the lane found. Free, about a minute and a half. Run it alone: while it holds, every other lane's
free nodes are said idle after 15 seconds.

    python Windlet.Api/testbed/e2e-idle-node.py

THE RULE: the run cleans up after itself, whatever happens (atexit): the account, its node and its order (`e2e_support.Cleanup`), and the setting as it was found.
"""
import atexit
import hashlib
import json
import os
import time
import urllib.parse
import uuid

from e2e_support import API, ATOM, ES, INDEX, KURRENT, MARKET_QUEUE, PLATFORM, PLATFORM_KEY, QUEUE, RABBIT, Cleanup, fail, http, new_account, require_consumer

SETTING = "market.idle_node_seconds"
NOTICE = 15
AS_ADMIN = {"X-Api-Key": PLATFORM_KEY, "X-On-Behalf-Of": "admin:e2e-admin-testbed", "Content-Type": "application/cloudevents+json"}
A100 = {"id": "GPU-idle-0", "vendor": "nvidia", "name": "NVIDIA A100 80GB PCIe", "memory": {"total_bytes": 80 << 30, "free_bytes": 80 << 30},
        "compute": [{"api": "cuda", "version": "13.0"}], "slicing": "none", "isolation": "user-namespace", "availability": {"state": "free"}}
NODE = "idle-a100"
last_ms = 0


def stamp():
    global last_ms
    last_ms = max(int(time.time() * 1000), last_ms + 1)
    return time.strftime("%Y-%m-%dT%H:%M:%S", time.gmtime(last_ms // 1000)) + f".{last_ms % 1000:03d}Z"


def publish(kind, schema, data, source="accounting", queue=QUEUE):
    envelope = {"Id": str(uuid.uuid4()), "Time": stamp(), "Type": kind, "Source": source, "DataSchema": schema, "DataContentType": "application/json", "Data": data}
    s, r = http("POST", f"{RABBIT}/api/exchanges/%2F/amq.default/publish",
                {"properties": {}, "routing_key": queue, "payload": json.dumps(envelope), "payload_encoding": "string"}, auth="guest:guest")
    if s != 200 or not r.get("routed"):
        fail(f"{kind} was not routed to {queue}: {s} {r}")


def eventually(what, probe, seconds=40):
    deadline = time.time() + seconds
    while True:
        value = probe()
        if value:
            return value
        if time.time() > deadline:
            fail(f"{what} did not hold within {seconds}s")
        time.sleep(0.5)


def search(tenant, *terms):
    http("POST", f"{ES}/{INDEX}/_refresh")
    s, r = http("POST", f"{ES}/{INDEX}/_search?size=1", {"query": {"bool": {"filter": [{"term": {"partition.keyword": tenant}}, *terms]}}})
    hits = r["hits"]["hits"] if s == 200 else []
    return hits[0]["_source"] if hits else None


def setting(value):
    envelope = {"specversion": "1.0", "id": str(uuid.uuid4()), "source": "e2e-idle-node", "type": "SetPlatformSetting", "datacontenttype": "application/json",
                "dataschema": "set-platform-setting/1.0", "data": {"Name": SETTING, "Value": value}}
    return http("POST", f"{API}/api/best/tenants/{PLATFORM}/commands", envelope, headers=AS_ADMIN)


def found_setting():
    s, r = http("GET", f"{API}/api/best/tenants/{PLATFORM}/queries/get-platform-settings", headers=AS_ADMIN)
    if s != 200:
        fail(f"get-platform-settings answered {s}")
    return next(x["value"] for x in r["settings"] if x["name"] == SETTING)


def put_back(value):
    s, r = setting(value)
    if s != 201:
        print(f"WARNING: {SETTING} could not be put back to {value}: {s} {str(r)[:200]}; set it by hand", flush=True)


def keyed_account():
    tenant, email = new_account()
    atexit.register(Cleanup(tenant).run)
    key = uuid.uuid4().hex + uuid.uuid4().hex
    key_hash = hashlib.sha256(key.encode()).hexdigest()
    publish("OnboardIndividual", "onboard-individual/1.0", {"UserId": tenant, "Email": email})
    publish("GenerateApiKey", "generate-api-key/1.0", {"TenantId": tenant, "Hash": key_hash})
    eventually(f"{tenant} keyed", lambda: (s := http("GET", f"{ES}/{INDEX}/_doc/{urllib.parse.quote(tenant + ':' + tenant, safe='')}"))[0] == 200
               and key_hash in (s[1]["_source"].get("keyHashes") or []))
    return tenant, key


def command(tenant, schema, kind, data, key):
    envelope = {"specversion": "1.0", "id": str(uuid.uuid4()), "source": "e2e-idle-node", "type": kind,
                "datacontenttype": "application/json", "dataschema": f"{schema}/1.0", "data": data}
    s, r = http("POST", f"{API}/api/best/tenants/{tenant}/commands", envelope, headers={"X-Api-Key": key, "Content-Type": "application/cloudevents+json"})
    if s != 201:
        fail(f"{schema} answered {s}: {str(r)[:400]}")
    return r


def idle_since(tenant, key):
    """The node's idle_since as its account reads it; the lane's readings keep the node up while it waits."""
    report()
    s, r = http("GET", f"{API}/api/best/tenants/{tenant}/queries/get-nodes", headers={"X-Api-Key": key})
    if s != 200:
        fail(f"get-nodes answered {s}: {str(r)[:300]}")
    node = next(n for n in r["nodes"] if n["name"] == NODE)
    if "idle_since" not in node:
        fail("get-nodes names no idle_since")
    return node["idle_since"]


def facts(node_id):
    """The types on the node's stream, oldest first."""
    types, url = [], f"{KURRENT}/streams/{urllib.parse.quote('WindletMarket-Hosting-' + node_id, safe='')}/0/forward/200"
    s, page = http("GET", url, headers=ATOM, auth="admin:changeit")
    if s != 200:
        fail(f"the node's stream answered {s}")
    for entry in reversed(page.get("entries") or []):
        types.append(entry.get("summary") or entry.get("eventType"))
    return types


require_consumer()
found = found_setting()
atexit.register(put_back, found)
s, r = setting(NOTICE)
if s != 201:
    fail(f"set-platform-setting {SETTING} answered {s}: {str(r)[:300]}")
print(f"ok: {SETTING} is {NOTICE} (it was {found}, and is put back at exit)", flush=True)

tenant, key = keyed_account()
node_key = uuid.uuid4().hex + uuid.uuid4().hex
publish("RegisterNode", "register-node/1.0", {"TenantId": tenant, "Name": NODE, "KeyHash": hashlib.sha256(node_key.encode()).hexdigest()}, source="market", queue=MARKET_QUEUE)
node = eventually(f"node {NODE} keyed", lambda: (d := search(tenant, {"term": {"docType.keyword": "Node"}}, {"term": {"name.keyword": NODE}})) and d.get("keyHash") and d)
report = lambda: command(tenant, "report-readings", "ReportReadings", {"TenantId": tenant, "Node": NODE, "Driver": "580.95", "Contract": 2, "Devices": [A100],
                                                                       "HostMemoryBytes": 200 << 30, "FreeDiskBytes": 500 << 30}, node_key)
eventually(f"node {NODE} up", lambda: (report(), (search(tenant, {"term": {"id.keyword": node["id"]}}) or {}).get("state") == "up")[1], seconds=60)
if idle_since(tenant, key) is not None:
    fail("a node just up is said idle already")
print("ok: the account's node is up with a free card, and not said idle yet", flush=True)

first = eventually("the node said idle", lambda: idle_since(tenant, key), seconds=NOTICE + 60)
print(f"ok: with nothing to run for {NOTICE} s, get-nodes gives its idle_since {first}", flush=True)

order = str(uuid.uuid4())
command(tenant, "run-job", "RunJob", {"CorrelationId": order, "TenantId": tenant, "Model": "NVIDIA A100 80GB PCIe", "Image": "busybox:1.36", "DeadlineSeconds": 600}, key)
eventually(f"market-pm placing {order} on the node",
           lambda: (report(), (d := search(tenant, {"term": {"docType.keyword": "Order"}}, {"term": {"id.keyword": order}})) and d.get("nodeId") == node["id"])[1], seconds=60)
eventually("the idle stretch ending with the order placed on it", lambda: idle_since(tenant, key) is None, seconds=40)
print("ok: an order placed on it ends the stretch: idle_since reads none", flush=True)

command(tenant, "stop-job", "StopJob", {"CorrelationId": order, "TenantId": tenant}, key)
eventually("the order ending", lambda: (report(), (search(tenant, {"term": {"docType.keyword": "Order"}}, {"term": {"id.keyword": order}}) or {}).get("phase") == "ended")[1], seconds=90)
second = eventually("the node said idle again", lambda: idle_since(tenant, key), seconds=NOTICE + 60)
if second <= first:
    fail(f"the second stretch is since {second}, not later than the first, {first}")
print(f"ok: the order gone, a new stretch is told, since {second}", flush=True)

command(tenant, "close-node", "CloseNode", {"TenantId": tenant, "Node": NODE}, key)
eventually("a closed node reading no idle_since", lambda: idle_since(tenant, key) is None, seconds=40)
print("ok: closed, it waits for no order: idle_since reads none", flush=True)

time.sleep(NOTICE + 5)
report()
told = facts(node["id"])
idled, ended = told.count("NodeIdledV1"), told.count("NodeIdleEndedV1")
if (idled, ended) != (2, 1):
    fail(f"the node's stream holds {idled} NodeIdledV1 and {ended} NodeIdleEndedV1, not 2 and 1: {told}")
print(f"ok: the node's stream holds 2 NodeIdledV1 and 1 NodeIdleEndedV1, {NOTICE + 5} s after it closed: one fact a stretch", flush=True)


def emails_asked():
    """The Since of every send-idle-node-email the API was sent on the account's route, from its request log."""
    asked, route = [], f"POST Request: /api/best/tenants/{tenant}/commands"
    with open(os.path.join(os.path.dirname(os.path.abspath(__file__)), "logs", "api.log"), encoding="utf-8", errors="replace") as log:
        for line in log:
            if route in line and '"dataschema":"send-idle-node-email/1.0"' in line and '"Since":"' in line:
                asked.append(line.split('"Since":"', 1)[1].split('"', 1)[0])
    return asked


asked = eventually("market-pm asking for each stretch's email", lambda: len(a := emails_asked()) >= 2 and a, seconds=30)
if len(asked) != 2 or len(set(asked)) != 2:
    fail(f"the API was sent {len(asked)} send-idle-node-email on the account's route, not one for each of the two stretches: {asked}")
print(f"ok: the accounts' component was asked to email each stretch once (since {asked[0]} and {asked[1]})", flush=True)
print("E2E IDLE NODE GREEN", flush=True)
