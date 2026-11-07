"""A SIZE'S NODE FLOORS (spec#287): through the API, Windlet.Accounting, Windlet.Market, Windlet.Synchroniser, Windlet.Telemetry and market-pm.

An administrator (the platform's dev credential on behalf of the testbed's administrator, as e2e-registry) sets xlarge's node floors: an
image room of 50 GiB and a link of 15 MB/s. A throwaway account's node, played by this lane with its key, comes up with an A100 80GB, its
image bound 80 GiB but 5 GiB of room on its engine's disk and a 20 MB/s link: get-menu states xlarge's floors and does not count the
card under xlarge, get-node's floors say image_room unmet with what it has, and its sizes' next names image_room. Its next readings say
60 GiB of room: get-node's floors are met, get-menu counts it under xlarge, and an order of xlarge carries the floors on its document
and is placed by market-pm on that node. Readings with a 2.4 MB/s link take it off xlarge again, though the order runs, since only image
room holds while an order runs. The floors the run found are put back. Free, under a minute.

    python Windlet.Api/testbed/e2e-node-floors.py           (KEEP=1 leaves the account standing)

THE RULE: the run cleans up after itself, whatever happens (atexit): the account, its node and its order (`e2e_support.Cleanup`),
and xlarge's floors set back to what they were.
"""
import atexit
import hashlib
import json
import time
import urllib.parse
import uuid

from e2e_support import API, ES, INDEX, MARKET_QUEUE, PLATFORM, PLATFORM_KEY, QUEUE, RABBIT, Cleanup, fail, http, new_account, require_consumer, sweep

last_ms = 0
NODE = "e2e-node-floors"
GIB = 1 << 30
ROOM = "size.xlarge.image_room_bytes"
LINK = "size.xlarge.download_bytes_per_second"
LANE = f"{API}/api/best/tenants/{PLATFORM}"
AS_ADMIN = {"X-Api-Key": PLATFORM_KEY, "X-On-Behalf-Of": "admin:e2e-admin-testbed", "Content-Type": "application/cloudevents+json"}
A100 = {"id": "GPU-e2e-0", "vendor": "nvidia", "name": "NVIDIA A100 80GB PCIe", "memory": {"total_bytes": 80 * GIB, "free_bytes": 80 * GIB},
        "compute": [{"api": "cuda", "version": "13.0"}], "slicing": "none", "isolation": "user-namespace", "availability": {"state": "free"}}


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


def eventually(what, probe, seconds=30):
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
    envelope = {"specversion": "1.0", "id": str(uuid.uuid4()), "source": "e2e-node-floors", "type": kind,
                "datacontenttype": "application/json", "dataschema": f"{schema}/1.0", "data": data}
    s, r = http("POST", f"{API}/api/best/tenants/{tenant}/commands", envelope, headers={"X-Api-Key": key, "Content-Type": "application/cloudevents+json"})
    if s != 201:
        fail(f"{schema} answered {s}: {str(r)[:400]}")
    return r


def setting(name):
    s, r = http("GET", f"{LANE}/queries/get-platform-settings", headers=AS_ADMIN)
    held = [x for x in (r or {}).get("settings", []) if x.get("name") == name] if s == 200 else []
    if len(held) != 1:
        fail(f"get-platform-settings does not hold {name}: {s} {str(r)[:300]}")
    return held[0]["value"]


def set_setting(name, value):
    envelope = {"specversion": "1.0", "id": str(uuid.uuid4()), "source": "e2e-node-floors", "type": "SetPlatformSetting",
                "datacontenttype": "application/json", "dataschema": "set-platform-setting/1.0", "data": {"Name": name, "Value": str(value)}}
    s, r = http("POST", f"{LANE}/commands", envelope, headers=AS_ADMIN)
    if s != 201:
        fail(f"set-platform-setting {name}={value} answered {s}: {str(r)[:300]}")
    eventually(f"{name} read back as {value}", lambda: int(setting(name)) == int(value))


def menu_size(tenant, key, name):
    s, r = http("GET", f"{API}/api/best/tenants/{tenant}/queries/get-menu", headers={"X-Api-Key": key})
    if s != 200:
        fail(f"get-menu answered {s}: {str(r)[:300]}")
    return next(x for x in r["sizes"] if x["name"] == name)


def get_node(tenant, key):
    s, r = http("GET", f"{API}/api/best/tenants/{tenant}/queries/get-node?node={NODE}", headers={"X-Api-Key": key})
    if s != 200:
        fail(f"get-node answered {s}: {str(r)[:300]}")
    return r["node"]


def floors_of(node, size):
    return next((f for f in node.get("floors") or [] if f["size"] == size), None)


def readings(tenant, node_key, room, rate):
    command(tenant, "report-readings", "ReportReadings", {"TenantId": tenant, "Node": NODE, "Driver": "580.95", "Contract": 2, "Devices": [A100],
                                                          "HostMemoryBytes": 200 * GIB, "FreeDiskBytes": 500 * GIB, "ImageBoundBytes": 80 * GIB,
                                                          "ImageRoomBytes": room, "DownloadBytesPerSecond": rate, "DownloadMeasuredAt": stamp()}, node_key)


require_consumer()
sweep()
found = {ROOM: int(setting(ROOM)), LINK: int(setting(LINK))}
atexit.register(lambda: [set_setting(n, v) for n, v in found.items()])
owner, owner_key = keyed_account()
before = menu_size(owner, owner_key, "xlarge").get("devices", 0)

set_setting(ROOM, 50 * GIB)
set_setting(LINK, 15_000_000)
xlarge = menu_size(owner, owner_key, "xlarge")
if (xlarge.get("image_room_floor_bytes"), xlarge.get("download_floor_bytes_per_second")) != (50 * GIB, 15_000_000):
    fail(f"get-menu does not state xlarge's floors: {xlarge}")
print("ok: an administrator set xlarge's floors, 50 GiB of image room and 15 MB/s, and get-menu states them")

key = uuid.uuid4().hex + uuid.uuid4().hex
publish("RegisterNode", "register-node/1.0", {"TenantId": owner, "Name": NODE, "KeyHash": hashlib.sha256(key.encode()).hexdigest()}, source="market", queue=MARKET_QUEUE)
node_id = eventually(f"node {NODE} keyed", lambda: (d := search(owner, {"term": {"docType.keyword": "Node"}}, {"term": {"name.keyword": NODE}})) and d.get("keyHash") and d["id"])
readings(owner, key, 5 * GIB, 20_000_000)
eventually(f"{NODE} up (is market-pm running?)", lambda: (d := search(owner, {"term": {"id.keyword": node_id}})) and d.get("state") == "up")

short = eventually("get-node's floors saying the 5 GiB of room", lambda: (f := floors_of(get_node(owner, owner_key), "xlarge")) and f["met"] is False
                   and next(x for x in f["floors"] if x["floor"] == "image_room")["has"] is not None and f)
room = next(x for x in short["floors"] if x["floor"] == "image_room")
if (room["needs"], room["has"], room["met"]) != (50 * GIB, 5 * GIB, False) or not next(x for x in short["floors"] if x["floor"] == "download")["met"]:
    fail(f"get-node's xlarge floors do not say image room unmet at 5 GiB and the link met: {short}")
node = get_node(owner, owner_key)
stops = [s["floor"] for d in node["sizes"] for s in (d.get("next") or {}).get("stopped_by", []) if (d.get("next") or {}).get("size") == "xlarge"]
if "image_room" not in stops or (node.get("image_room_bytes"), node.get("download_bytes_per_second")) != (5 * GIB, 20_000_000):
    fail(f"get-node does not name image_room as what stops xlarge, or its figures: {stops} {node.get('image_room_bytes')} {node.get('download_bytes_per_second')}")
if menu_size(owner, owner_key, "xlarge").get("devices", 0) != before:
    fail("get-menu counts under xlarge a card whose node has 5 GiB of image room")
print("ok: a node with 5 GiB of room is not offered at xlarge: get-node's floors and next say image_room, with what it has, and get-menu does not count it")

readings(owner, key, 60 * GIB, 20_000_000)
eventually("get-node's xlarge floors met at 60 GiB of room", lambda: (f := floors_of(get_node(owner, owner_key), "xlarge")) and f["met"])
eventually("get-menu counting the card under xlarge", lambda: menu_size(owner, owner_key, "xlarge").get("devices", 0) == before + 1)
print("ok: with 60 GiB of room it meets xlarge's floors on its next readings, and get-menu counts it")

order = str(uuid.uuid4())
command(owner, "run-job", "RunJob", {"CorrelationId": order, "TenantId": owner, "Size": "xlarge", "Image": "busybox:1.36", "DeadlineSeconds": 600}, owner_key)
doc = eventually("the order placed by market-pm", lambda: (d := search(owner, {"term": {"docType.keyword": "Order"}}, {"term": {"id.keyword": order}})) and d.get("nodeId") and d, seconds=45)
if doc["nodeId"] != node_id or (doc.get("imageRoomFloorBytes"), doc.get("downloadFloorBytesPerSecond")) != (50 * GIB, 15_000_000):
    fail(f"the xlarge order is not on {NODE} with its size's floors: {doc.get('nodeId')} {doc.get('imageRoomFloorBytes')} {doc.get('downloadFloorBytesPerSecond')}")
s, told = http("GET", f"{API}/api/best/tenants/{owner}/queries/get-orders", headers={"X-Api-Key": owner_key})
if "floor" in json.dumps(told):
    fail("get-orders tells the account a node floor")
print("ok: an order of xlarge carries the floors on its document, never to its account, and market-pm placed it on the node that meets them")

readings(owner, key, 1 * GIB, 2_400_000)
held = eventually("get-node's floors after a 2.4 MB/s link", lambda: (f := floors_of(get_node(owner, owner_key), "xlarge")) and not f["met"] and f)
met = {x["floor"]: x["met"] for x in held["floors"]}
if met.get("image_room") is not True or met.get("download") is not False:
    fail(f"with its order running, image room should hold and the link not: {held}")
print("ok: with the order running, its 1 GiB of room still holds the image room floor, and a 2.4 MB/s link takes it off xlarge")

print("E2E GREEN: a size's node floors, held on every reading by get-menu, get-node and market-pm")
