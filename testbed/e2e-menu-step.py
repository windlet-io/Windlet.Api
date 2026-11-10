"""THE MENU'S STEP (spec#298): through the API, Windlet.Accounting, Windlet.Market, Windlet.Synchroniser, Windlet.Telemetry and market-pm.

An administrator (the platform's dev credential on behalf of the testbed's administrator, as e2e-node-floors) sets market.menu_step_bytes
to 5 GiB and get-platform-settings reads it back. A throwaway account's node, played by this lane with its key, comes up with an A100
80GB, an 8 GiB image bound and 73.5 GiB of free disk: the account's get-menu reads small's image_most_bytes as 5 GiB and its
disk_most_bytes as 70 GiB, whole steps. The administrator sets the step to 0: get-menu reads 8 GiB and 73.5 GiB, and the account's stream,
open all along, tells each in its Menu. The step the run found is put back. Free, under a minute.

    python Windlet.Api/testbed/e2e-menu-step.py           (KEEP=1 leaves the account standing)

THE RULE: the run cleans up after itself, whatever happens (atexit): the account and its node (`e2e_support.Cleanup`), and the step set
back to what it was.
"""
import atexit
import hashlib
import json
import subprocess
import threading
import time
import urllib.parse
import uuid

from e2e_support import API, ES, INDEX, MARKET_QUEUE, PLATFORM, PLATFORM_KEY, QUEUE, RABBIT, Cleanup, fail, http, new_account, require_consumer, sweep

last_ms = 0
NODE = "e2e-menu-step"
GIB = 1 << 30
STEP = "market.menu_step_bytes"
LANE = f"{API}/api/best/tenants/{PLATFORM}"
AS_ADMIN = {"X-Api-Key": PLATFORM_KEY, "X-On-Behalf-Of": "admin:e2e-admin-testbed", "Content-Type": "application/cloudevents+json"}
A100 = {"id": "GPU-e2e-step-0", "vendor": "nvidia", "name": "NVIDIA A100 80GB PCIe", "memory": {"total_bytes": 80 * GIB, "free_bytes": 80 * GIB},
        "compute": [{"api": "cuda", "version": "13.0"}], "slicing": "none", "isolation": "user-namespace", "availability": {"state": "free"}}
FREE_DISK = 73 * GIB + GIB // 2
BOUND = 8 * GIB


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
    envelope = {"specversion": "1.0", "id": str(uuid.uuid4()), "source": "e2e-menu-step", "type": kind,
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
    return held[0]


def set_setting(name, value):
    envelope = {"specversion": "1.0", "id": str(uuid.uuid4()), "source": "e2e-menu-step", "type": "SetPlatformSetting",
                "datacontenttype": "application/json", "dataschema": "set-platform-setting/1.0", "data": {"Name": name, "Value": str(value)}}
    s, r = http("POST", f"{LANE}/commands", envelope, headers=AS_ADMIN)
    if s != 201:
        fail(f"set-platform-setting {name}={value} answered {s}: {str(r)[:300]}")
    eventually(f"{name} read back as {value}", lambda: int(setting(name)["value"]) == int(value))


def small(tenant, key):
    s, r = http("GET", f"{API}/api/best/tenants/{tenant}/queries/get-menu", headers={"X-Api-Key": key})
    if s != 200:
        fail(f"get-menu answered {s}: {str(r)[:300]}")
    return next(x for x in r["sizes"] if x["name"] == "small")


def figures(size):
    return size.get("image_most_bytes"), size.get("disk_most_bytes")


class Stream:
    """The account's own stream as its page reads it: the small size as each Menu frame tells it."""

    def __init__(self, tenant, key):
        self.told = []
        self.lock = threading.Lock()
        self.process = subprocess.Popen(["curl", "-sN", "-H", "Accept: text/event-stream", "-H", f"X-Api-Key: {key}", "--max-time", "120",
                                         f"{API}/api/best/tenants/{tenant}/events/stream"], stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, text=True, encoding="utf-8")
        atexit.register(self.process.kill)
        threading.Thread(target=self.read, daemon=True).start()

    def read(self):
        data = None
        for line in self.process.stdout:
            line = line.rstrip("\n")
            if line.startswith("data:"):
                data = line[5:].strip()
            elif line == "" and data:
                frame = json.loads(data)
                data = None
                if frame.get("type") == "Menu":
                    with self.lock:
                        self.told.append(figures(next(x for x in frame["data"]["sizes"] if x["name"] == "small")))

    def until(self, what, wanted, seconds=30):
        def last():
            with self.lock:
                return self.told[-1] if self.told else None
        try:
            eventually(f"the account's stream telling {what}", lambda: last() == wanted, seconds)
        except SystemExit:
            print(f"the stream told: {self.told[-5:]}")
            raise


require_consumer()
sweep()
found = int(setting(STEP)["value"])
atexit.register(lambda: set_setting(STEP, found))

set_setting(STEP, 5 * GIB)
held = setting(STEP)
if held.get("category") not in (None, "Market"):
    fail(f"{STEP} is not in the Market group: {held}")
print("ok: an administrator set market.menu_step_bytes to 5 GiB, and get-platform-settings reads it in the Market group")

owner, owner_key = keyed_account()
key = uuid.uuid4().hex + uuid.uuid4().hex
publish("RegisterNode", "register-node/1.0", {"TenantId": owner, "Name": NODE, "KeyHash": hashlib.sha256(key.encode()).hexdigest()}, source="market", queue=MARKET_QUEUE)
node_id = eventually(f"node {NODE} keyed", lambda: (d := search(owner, {"term": {"docType.keyword": "Node"}}, {"term": {"name.keyword": NODE}})) and d.get("keyHash") and d["id"])
command(owner, "report-readings", "ReportReadings", {"TenantId": owner, "Node": NODE, "Driver": "580.95", "Contract": 2, "Devices": [A100],
                                                     "HostMemoryBytes": 200 * GIB, "FreeDiskBytes": FREE_DISK, "ImageBoundBytes": BOUND,
                                                     "ImageRoomBytes": 60 * GIB}, key)
eventually(f"{NODE} up (is market-pm running?)", lambda: (d := search(owner, {"term": {"id.keyword": node_id}})) and d.get("state") == "up")

eventually("get-menu in whole 5 GiB steps", lambda: figures(small(owner, owner_key)) == (5 * GIB, 70 * GIB))
stream = Stream(owner, owner_key)
stream.until("whole 5 GiB steps", (5 * GIB, 70 * GIB))
print("ok: at 5 GiB, an 8 GiB bound reads 5 GiB as image_most_bytes and 73.5 GiB of free disk 70 GiB as disk_most_bytes, on get-menu and the stream")

set_setting(STEP, 0)
eventually("get-menu with exact figures", lambda: figures(small(owner, owner_key)) == (BOUND, FREE_DISK))
stream.until("the exact figures once the step is 0", (BOUND, FREE_DISK))
print("ok: at 0, get-menu and the account's stream's Menu read 8 GiB and 73.5 GiB exactly")

print("E2E MENU STEP GREEN: market.menu_step_bytes, set by an administrator, rounds get-menu and the stream, and 0 tells exact figures")
