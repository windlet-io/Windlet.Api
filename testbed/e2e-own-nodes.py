"""OWN NODES ONLY (spec#290, the private fleet): through the API, Windlet.Accounting, Windlet.Market, Windlet.Synchroniser and market-pm.

An administrator sets market.own_nodes_only to 1. Two throwaway accounts are onboarded and keyed through the bus.
1. A stranger brings up a node of its own with a free A100, which this lane plays with its key.
2. The first account orders small. market-pm leaves it queued on the stranger's free card.
3. The order's waits_for reads ["not_offered"], and the account's get-menu counts no device of small.
4. The account then brings up a node of its own. market-pm places the order there, never on the stranger's, and the account's menu counts that one card.

The setting is put back at exit to what the lane found. Free, about a minute. Run it alone: while it holds, every other lane's orders wait for their own account's nodes.

    python Windlet.Api/testbed/e2e-own-nodes.py

THE RULE: the run cleans up after itself, whatever happens (atexit): the accounts, their nodes and their orders (`e2e_support.Cleanup`), and the setting as it was found.
"""
import atexit
import hashlib
import json
import time
import urllib.parse
import uuid

from e2e_support import API, ES, INDEX, MARKET_QUEUE, PLATFORM, PLATFORM_KEY, QUEUE, RABBIT, Cleanup, fail, http, new_account, require_consumer

SETTING = "market.own_nodes_only"
AS_ADMIN = {"X-Api-Key": PLATFORM_KEY, "X-On-Behalf-Of": "admin:e2e-admin-testbed", "Content-Type": "application/cloudevents+json"}
A100 = {"id": "GPU-own-0", "vendor": "nvidia", "name": "NVIDIA A100 80GB PCIe", "memory": {"total_bytes": 80 << 30, "free_bytes": 80 << 30},
        "compute": [{"api": "cuda", "version": "13.0"}], "slicing": "none", "isolation": "user-namespace", "availability": {"state": "free"}}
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
    envelope = {"specversion": "1.0", "id": str(uuid.uuid4()), "source": "e2e-own-nodes", "type": "SetPlatformSetting", "datacontenttype": "application/json",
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
    envelope = {"specversion": "1.0", "id": str(uuid.uuid4()), "source": "e2e-own-nodes", "type": kind,
                "datacontenttype": "application/json", "dataschema": f"{schema}/1.0", "data": data}
    s, r = http("POST", f"{API}/api/best/tenants/{tenant}/commands", envelope, headers={"X-Api-Key": key, "Content-Type": "application/cloudevents+json"})
    if s != 201:
        fail(f"{schema} answered {s}: {str(r)[:400]}")
    return r


def up_node(tenant, name):
    """A node of the account, keyed, reporting one free A100, and up."""
    key = uuid.uuid4().hex + uuid.uuid4().hex
    key_hash = hashlib.sha256(key.encode()).hexdigest()
    publish("RegisterNode", "register-node/1.0", {"TenantId": tenant, "Name": name, "KeyHash": key_hash}, source="market", queue=MARKET_QUEUE)
    node = eventually(f"node {name} keyed", lambda: (d := search(tenant, {"term": {"docType.keyword": "Node"}}, {"term": {"name.keyword": name}})) and d.get("keyHash") == key_hash and d)
    report = lambda: command(tenant, "report-readings", "ReportReadings", {"TenantId": tenant, "Node": name, "Driver": "580.95", "Contract": 2, "Devices": [A100],
                                                                           "HostMemoryBytes": 200 << 30, "FreeDiskBytes": 500 << 30}, key)
    report()
    eventually(f"node {name} up", lambda: (report(), (search(tenant, {"term": {"id.keyword": node["id"]}}) or {}).get("state") == "up")[1], seconds=60)
    return node["id"]


def small_devices(tenant, key):
    s, r = http("GET", f"{API}/api/best/tenants/{tenant}/queries/get-menu", headers={"X-Api-Key": key})
    if s != 200:
        fail(f"get-menu answered {s}")
    return next(z for z in r["sizes"] if z["name"] == "small").get("devices")


def order_of(tenant, key, order):
    s, r = http("GET", f"{API}/api/best/tenants/{tenant}/queries/get-order?order={order}", headers={"X-Api-Key": key})
    if s != 200:
        fail(f"get-order answered {s}: {str(r)[:300]}")
    return r["order"]


require_consumer()
found = found_setting()
atexit.register(put_back, found)
s, r = setting(1)
if s != 201:
    fail(f"set-platform-setting {SETTING} answered {s}: {str(r)[:300]}")
print(f"ok: {SETTING} is 1 (it was {found}, and is put back at exit)", flush=True)

renter, renter_key = keyed_account()
stranger, _ = keyed_account()
strangers = up_node(stranger, "strangers-a100")
print("ok: a stranger's node is up with a free A100", flush=True)

order = str(uuid.uuid4())
command(renter, "run-job", "RunJob", {"CorrelationId": order, "TenantId": renter, "Size": "small", "Image": "busybox:1.36", "DeadlineSeconds": 600}, renter_key)
waits = eventually("the order saying what it waits for", lambda: (o := order_of(renter, renter_key, order)).get("waits_for") is not None and o["waits_for"])
if waits != ["not_offered"]:
    fail(f"with only a stranger's node, the order waits for {waits}, not ['not_offered']")
time.sleep(20)
doc = search(renter, {"term": {"docType.keyword": "Order"}}, {"term": {"id.keyword": order}}) or {}
if doc.get("nodeId"):
    fail(f"market-pm placed {order} on {doc['nodeId']}, another account's node")
if (devices := small_devices(renter, renter_key)) != 0:
    fail(f"the renter's menu counts {devices} devices of small, not its own 0")
print("ok: 20 s on, the order is not placed on the stranger's free card; waits_for is ['not_offered'] and the renter's menu counts no device", flush=True)

own = up_node(renter, "own-a100")
doc = eventually(f"market-pm placing {order} on the renter's own node",
                 lambda: (d := search(renter, {"term": {"docType.keyword": "Order"}}, {"term": {"id.keyword": order}})) and d.get("nodeId") and d, seconds=60)
if doc["nodeId"] != own:
    fail(f"{order} went to {doc['nodeId']}, not the renter's own {own}")
if doc["nodeId"] == strangers:
    fail("placed on the stranger's node")
eventually("the renter's menu counting its own card", lambda: small_devices(renter, renter_key) == 1)
print("ok: the renter's own node took it, and its menu counts that one card (spec#290)", flush=True)
print("E2E OWN NODES GREEN", flush=True)
