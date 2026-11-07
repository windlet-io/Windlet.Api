"""THE MENU LIVE ON THE PUBLIC STREAM (spec#278): through the API, Windlet.Market, Windlet.Synchroniser, Windlet.Telemetry and market-pm.

A viewer with no credential opens the public surface's events stream, as windlet.io's public page does. A throwaway host account is
keyed through the bus and a node of its own is brought up with an A100 80GB, which this lane plays with its key; a throwaway renter
account orders a100-80gb, market-pm places it on that card, and the node runs it to JobFinished. The viewer hears each change as it
happens, with no read again: a100-80gb offered and free once the node is up, taken once the order is placed, free again once it ends.
Every frame is Menu telemetry with no id, as get-menu answers a caller with no credential: never a count, a fact, the node or a device.
Free, under a minute.

    python Windlet.Api/testbed/e2e-public-menu.py           (KEEP=1 leaves the accounts standing)

THE RULE: the run cleans up after itself, whatever happens (atexit): the accounts, their nodes and their orders (`e2e_support.Cleanup`)
"""
import atexit
import datetime
import hashlib
import json
import subprocess
import threading
import time
import urllib.parse
import uuid

from e2e_support import API, ES, INDEX, MARKET_QUEUE, QUEUE, RABBIT, Cleanup, fail, http, new_account, require_consumer, sweep

last_ms = 0
NODE = "e2e-public-menu"
OFFER = "a100-80gb"
A100 = {"id": "GPU-e2e-pm-0", "vendor": "nvidia", "name": "NVIDIA A100 80GB PCIe", "memory": {"total_bytes": 80 << 30, "free_bytes": 80 << 30},
        "compute": [{"api": "cuda", "version": "13.0"}], "slicing": "none", "isolation": "user-namespace", "availability": {"state": "free"}}
STREAM = f"{API}/api/best/public/events/stream"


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
        time.sleep(0.2)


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
    envelope = {"specversion": "1.0", "id": str(uuid.uuid4()), "source": "e2e-public-menu", "type": kind,
                "datacontenttype": "application/json", "dataschema": f"{schema}/1.0", "data": data}
    s, r = http("POST", f"{API}/api/best/tenants/{tenant}/commands", envelope, headers={"X-Api-Key": key, "Content-Type": "application/cloudevents+json"})
    if s != 201:
        fail(f"{schema} answered {s}: {str(r)[:400]}")
    return r


def keyed_node(tenant, name):
    key = uuid.uuid4().hex + uuid.uuid4().hex
    key_hash = hashlib.sha256(key.encode()).hexdigest()
    publish("RegisterNode", "register-node/1.0", {"TenantId": tenant, "Name": name, "KeyHash": key_hash}, source="market", queue=MARKET_QUEUE)
    node = eventually(f"node {name} keyed", lambda: (d := search(tenant, {"term": {"docType.keyword": "Node"}}, {"term": {"name.keyword": name}})) and d.get("keyHash") == key_hash and d)
    return node["id"], key


def fact(kind, order, name, data=None):
    return {"specversion": "1.0", "id": str(uuid.uuid4()), "source": f"best-peer/{name}", "type": kind,
            "time": datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"), "datacontenttype": "application/json",
            "correlationid": order, "data": {"job": order, "order": order, **(data or {})}}


class Viewer:
    """The public stream as a page with no credential reads it: every frame kept, with when it came."""

    def __init__(self):
        self.frames = []
        self.lock = threading.Lock()
        self.process = subprocess.Popen(["curl", "-sN", "-H", "Accept: text/event-stream", "--max-time", "120", STREAM],
                                        stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, text=True, encoding="utf-8")
        atexit.register(self.process.kill)
        threading.Thread(target=self.read, daemon=True).start()

    def read(self):
        event = {}
        for line in self.process.stdout:
            line = line.rstrip("\n")
            if line.startswith("id:"):
                event["id"] = line[3:].strip()
            elif line.startswith("data:"):
                event["data"] = line[5:].strip()
            elif line == "" and "data" in event:
                with self.lock:
                    self.frames.append((time.time(), event.get("id"), json.loads(event["data"])))
                event = {}

    def offer(self, since):
        """The offer as the newest frame after `since` tells it, or None while none came."""
        with self.lock:
            after = [f for f in self.frames if f[0] >= since]
        if not after:
            return None
        found = next((o for o in after[-1][2]["data"]["offers"] if o["id"] == OFFER), None)
        if found is None:
            fail(f"the public stream's menu has no offer {OFFER}")
        return found

    def until(self, what, since, wanted, seconds=20):
        return eventually(f"the public stream telling {what}", lambda: (o := self.offer(since)) is not None and wanted(o) and time.time(), seconds)


require_consumer()
sweep()
viewer = Viewer()
first = viewer.until("the menu as it stands on opening", 0, lambda o: True, seconds=10)
if viewer.offer(0)["available_now"]:
    fail(f"{OFFER} is available before this lane's node is up: another node on this testbed sells it, so this lane cannot see it taken")
print(f"ok: a viewer with no credential opened the public stream and heard the menu at once, {OFFER} not available now")

host, host_key = keyed_account()
renter, renter_key = keyed_account()
node_id, node_key = keyed_node(host, NODE)
up_at = time.time()
command(host, "report-readings", "ReportReadings", {"TenantId": host, "Node": NODE, "Driver": "580.95", "Contract": 2, "Devices": [A100],
                                                    "HostMemoryBytes": 200 << 30, "FreeDiskBytes": 500 << 30}, node_key)
eventually(f"{NODE} up (is market-pm running?)", lambda: (d := search(host, {"term": {"id.keyword": node_id}})) and d.get("state") == "up")
heard = viewer.until(f"{OFFER} offered and free", up_at, lambda o: o["offered"] and o["available_now"])
print(f"ok: the node came up and the viewer heard {OFFER} offered and free {heard - up_at:.1f} s after its first reading, with no read again")

order = str(uuid.uuid4())
command(renter, "run-job", "RunJob", {"CorrelationId": order, "TenantId": renter, "Offer": OFFER, "Image": "busybox:1.36", "DeadlineSeconds": 300}, renter_key)
placed = eventually(f"{order} placed on {NODE}", lambda: (d := search(renter, {"term": {"docType.keyword": "Order"}}, {"term": {"id.keyword": order}})) and d.get("nodeId") == node_id and time.time())
heard = viewer.until(f"{OFFER} taken by the renter's order", placed - 1, lambda o: not o["available_now"])
print(f"ok: another account's order took the card and the viewer heard {OFFER} taken within {max(0.0, heard - placed):.1f} s of its placement being read")

command(host, "report-facts", "ReportFacts", {"TenantId": host, "Node": NODE, "Facts": [fact("JobStarted", order, NODE)]}, node_key)
time.sleep(1)
command(host, "report-facts", "ReportFacts", {"TenantId": host, "Node": NODE, "Facts": [fact("JobFinished", order, NODE, {"exit_code": 0})]}, node_key)
ended = eventually(f"{order} ended", lambda: (search(renter, {"term": {"docType.keyword": "Order"}}, {"term": {"id.keyword": order}}) or {}).get("phase") == "ended" and time.time())
heard = viewer.until(f"{OFFER} free again", ended - 1, lambda o: o["available_now"])
print(f"ok: the job ended and the viewer heard {OFFER} free again within {max(0.0, heard - ended):.1f} s, with no reload")

with viewer.lock:
    frames = list(viewer.frames)
if any(frame_id is not None for _, frame_id, _ in frames):
    fail("a public frame carries an id: the public stream tells no fact and has nothing to resume from")
if any(e.get("type") != "Menu" for _, _, e in frames):
    fail(f"the public stream told something other than the menu: {sorted({e.get('type') for _, _, e in frames})}")
text = json.dumps([e for _, _, e in frames])
for counted in ('"devices"', '"devices_free"', '"disk_most_bytes"', '"image_most_bytes"'):
    if counted in text:
        fail(f"the public stream's menu carries {counted}: a caller with no credential never reads the counts")
for secret in (NODE, node_id, A100["id"], A100["name"], host, renter, order):
    if secret in text:
        fail(f"the public stream names {secret}")
print(f"ok: {len(frames)} frames, each Menu telemetry with no id and no count, naming no account, order, node or device")

print("E2E GREEN: a viewer with no credential hears the menu change on the public stream as a card is taken and freed")
