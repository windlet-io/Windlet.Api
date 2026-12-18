"""AN ORDER LIVE ON ITS ACCOUNT'S STREAM (Windlet.Ui#159), A NODE'S READINGS ON ITS OWNER'S (Windlet.Ui#160), AND AN ORDER'S LOGS ON ITS ACCOUNT'S (Windlet.Ui#161): through the API, Windlet.Market, Windlet.Synchroniser, Windlet.Telemetry and market-pm.

A throwaway team opens its account's events stream, as the order page does once signed in, and so does a throwaway stranger. The team's
own node, played by the lane, comes up with an A100 80GB; the team's order by that card's model (Windlet.Ui#234) is placed on it, and the team
hears JobPlaced, then JobStarted, as the node tells them, each with the order as its correlation id and with no read again. While the job
runs the node reports its readings, and the team hears OrderReadings: telemetry with no id, naming the order and the device's point as
get-job-stats charts it (utilisation, memory used of its total, power, temperature), never the node or the device, at most once a second.
It hears its own node's NodeReadings too, as get-node shows its node (driver, build, devices, contract, held, free_disk_bytes and the rest of what
readings give, never its state or status), following the readings at most once a second. The node sends what the job wrote (report-logs),
and the team hears each report's new lines as OrderLogs, telemetry with no id, in seq order as get-job-logs reads them, the last one saying
so, never naming the node. With its logs let go, as Windlet.Telemetry does past their days, get-job-training still reads its training line (Windlet.Ui#246). The stranger hears none of it. Once the job ends, the node's readings tell the team no OrderReadings more.
Free, under a minute.

    python Windlet.Api/testbed/e2e-order-live.py

THE RULE: the run cleans up after itself, whatever happens (atexit): both accounts, the node and the order (`e2e_support.Cleanup`).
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

from e2e_support import API, ES, INDEX, LOGS_STREAM, MARKET_QUEUE, PLATFORM, PLATFORM_KEY, QUEUE, RABBIT, TELEMETRY_ES, TRAINING_STREAM, Cleanup, delete_by_query, fail, http, new_account, require_consumer, sweep

last_ms = 0
NODE = "e2e-order-live"
NODE_VIEW = {"node", "driver", "build", "wanted_build", "observed_at", "devices", "host_memory_bytes", "draining", "job_network", "job_port", "job_land", "contract", "held", "failed_build", "settings_said", "image_bound_bytes", "image_room_bytes", "download_bytes_per_second", "download_measured_at", "free_disk_bytes"}
MODEL = "NVIDIA A100 80GB PCIe"
DEVICE = "GPU-e2e-ol-0"
POINT = {"order", "at", "utilisation_pct", "memory_used_bytes", "memory_total_bytes", "power_w", "temperature_c"}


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


def eventually(what, probe, seconds=30, every=0.2):
    deadline = time.time() + seconds
    while True:
        value = probe()
        if value:
            return value
        if time.time() > deadline:
            fail(f"{what} did not hold within {seconds}s")
        time.sleep(every)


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
    envelope = {"specversion": "1.0", "id": str(uuid.uuid4()), "source": "e2e-order-live", "type": kind,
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
    return {"specversion": "1.0", "id": str(uuid.uuid4()), "source": f"windlet-node/{name}", "type": kind,
            "time": datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"), "datacontenttype": "application/json",
            "correlationid": order, "data": {"job": order, "order": order, **(data or {})}}


def readings(tenant, key, use=None):
    device = {"id": DEVICE, "vendor": "nvidia", "name": MODEL, "memory": {"total_bytes": 80 << 30, "free_bytes": 60 << 30},
              "compute": [{"api": "cuda", "version": "13.0"}], "slicing": "none", "isolation": "user-namespace", "availability": {"state": "free"}}
    if use is not None:
        device.update({"utilisation_pct": use, "power_w": 210, "temperature_c": 64})
    command(tenant, "report-readings", "ReportReadings", {"TenantId": tenant, "Node": NODE, "Driver": "580.95", "Contract": 2, "Devices": [device],
                                                        "HostMemoryBytes": 200 << 30, "FreeDiskBytes": 500 << 30}, key)


class Stream:
    """An account's events stream as its signed-in page reads it: every frame kept, with when it came."""

    def __init__(self, tenant, key, types=None):
        self.frames = []
        self.lock = threading.Lock()
        self.process = subprocess.Popen(["curl", "-sN", "-H", f"X-Api-Key: {key}", "-H", "Accept: text/event-stream", "--max-time", "120",
                                         f"{API}/api/best/tenants/{tenant}/events/stream" + (f"?type={types}" if types else "")],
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

    def of(self, kind, since=0):
        with self.lock:
            return [f for f in self.frames if f[0] >= since and f[2].get("type") == kind]

    def fact(self, kind, order):
        return next((f for f in self.of(kind) if f[2].get("correlationid") == order), None)


require_consumer()
sweep()
renter, renter_key = keyed_account()
stranger, stranger_key = keyed_account()
page = Stream(renter, renter_key)
charts = Stream(renter, renter_key, "OrderReadings")
outside = Stream(stranger, stranger_key)
eventually("the streams open", lambda: all(s.process.poll() is None for s in (page, charts, outside)), seconds=5)
time.sleep(1)

node_id, node_key = keyed_node(renter, NODE)
readings(renter, node_key)
eventually(f"{NODE} up (is market-pm running?)", lambda: (d := search(renter, {"term": {"id.keyword": node_id}})) and d.get("state") == "up")
eventually(f"get-menu listing the team's {MODEL}", lambda: (r := http("GET", f"{API}/api/best/tenants/{renter}/queries/get-menu", headers={"X-Api-Key": renter_key}))[0] == 200
           and any(m.get("model") == MODEL for m in r[1].get("own_models") or []))
print(f"ok: the team's and the stranger's streams open, and the team's own node up with an A100 80GB on its menu")

order = str(uuid.uuid4())
command(renter, "run-job", "RunJob", {"CorrelationId": order, "TenantId": renter, "Model": MODEL, "Image": "busybox:1.36", "DeadlineSeconds": 300}, renter_key)
eventually(f"{order} placed on {NODE}", lambda: (d := search(renter, {"term": {"docType.keyword": "Order"}}, {"term": {"id.keyword": order}})) and d.get("nodeId") == node_id)
eventually("the renter's stream telling JobPlaced", lambda: page.fact("JobPlaced", order))
print("ok: the order placed on the team's own node, and the team heard JobPlaced on its stream with no read again")

command(renter, "report-facts", "ReportFacts", {"TenantId": renter, "Node": NODE, "Facts": [fact("JobStarted", order, NODE)]}, node_key)
eventually("the renter's stream telling JobStarted", lambda: page.fact("JobStarted", order))
print("ok: the node started the job, and the renter heard JobStarted")

started = time.time()
sent = [0]


def heard_readings():
    readings(renter, node_key, 70 + sent[0] % 20)
    sent[0] += 1
    return page.of("OrderReadings", started)


points = eventually("the renter's stream telling OrderReadings", heard_readings, seconds=30, every=0.5)
for _ in range(6):
    readings(renter, node_key, 75)
    time.sleep(0.25)
time.sleep(1)
points = page.of("OrderReadings", started)
for _, frame_id, e in points:
    if frame_id is not None or "id" in e:
        fail("OrderReadings carries an id: it is telemetry, never a fact to resume from")
    data = e.get("data") or {}
    if set(data) != POINT or data["order"] != order:
        fail(f"OrderReadings is not the order's point as get-job-stats charts it: {e}")
first = points[0][2]["data"]
if first["memory_used_bytes"] != 20 << 30 or first["memory_total_bytes"] != 80 << 30 or first["power_w"] != 210 or first["temperature_c"] != 64 or not 70 <= first["utilisation_pct"] < 90:
    fail(f"OrderReadings does not carry the device's point: {first}")
text = json.dumps([e for _, _, e in points])
for secret in (NODE, node_id, DEVICE):
    if secret in text:
        fail(f"OrderReadings names {secret}")
times = [t for t, _, _ in points]
if any(b - a < 0.8 for a, b in zip(times, times[1:])):
    fail(f"OrderReadings came more often than once a second: {[round(b - a, 2) for a, b in zip(times, times[1:])]}")
if not charts.of("OrderReadings", started) or any(e.get("type") != "OrderReadings" for _, _, e in charts.frames):
    fail("a stream filtered by ?type=OrderReadings did not hear the readings alone")
if outside.of("OrderReadings"):
    fail("the stranger heard OrderReadings of another account's order")
print(f"ok: the team heard {len(points)} OrderReadings in {time.time() - started:.1f} s, none within a second of another, naming the order and never the node "
      "or the device, as did a stream filtered by ?type=OrderReadings; the stranger heard none")

host_since = time.time()
for use in (41, 52, 63):
    readings(renter, node_key, use)
    time.sleep(1.2)
time.sleep(1)
own = page.of("NodeReadings", host_since)
if len(own) < 2:
    fail(f"the team heard {len(own)} NodeReadings of its own node while it reported three times, over a second apart: its page cannot follow them (Windlet.Ui#160)")
for _, frame_id, e in own:
    if frame_id is not None or "id" in e:
        fail("NodeReadings carries an id: it is telemetry, never a fact to resume from")
    if set(e.get("data") or {}) != NODE_VIEW or e["data"]["node"] != NODE:
        fail(f"NodeReadings is not the node as get-node shows what its readings give: {e}")
uses = {e["data"]["devices"][0].get("utilisation_pct") for _, _, e in own}
if len(uses) < 2:
    fail(f"the team's NodeReadings did not follow the device's use: {uses}")
held_times = [t for t, _, _ in own]
if any(b - a < 0.8 for a, b in zip(held_times, held_times[1:])):
    fail(f"NodeReadings came more often than once a second: {[round(b - a, 2) for a, b in zip(held_times, held_times[1:])]}")
s, detail = http("GET", f"{API}/api/best/tenants/{renter}/queries/get-node?node={NODE}", headers={"X-Api-Key": renter_key})
if s != 200:
    fail(f"get-node answered {s}: {str(detail)[:300]}")
last = own[-1][2]["data"]
for key in ("driver", "build", "host_memory_bytes", "contract", "held", "failed_build", "job_network", "job_port", "job_land", "draining"):
    if last[key] != detail["node"].get(key):
        fail(f"NodeReadings' {key} is {last[key]!r} where get-node shows {detail['node'].get(key)!r}")
if outside.of("NodeReadings") or charts.of("NodeReadings"):
    fail("the stranger, or a stream filtered by ?type=OrderReadings, heard NodeReadings of the team's node")
print(f"ok: the team heard {len(own)} NodeReadings of its own node, none within a second of another, its device's use moving ({sorted(uses)}), "
      "each as get-node shows what readings give; the stranger heard none")

logs_since = time.time()


def chunk(seq, text, last=False):
    return {"Seq": seq, "Stream": "out", "At": datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%S.%fZ"), "Text": text, "DroppedBytes": 0, "Last": last}


TRAINING_LINE = 'windlet-training/1 {"step": 10, "loss": 0.5, "val_loss": 0.6}\n'


def training_days(value=None):
    """The platform's setting jobs.training_days, as an administrator reads it; set to value when one is given."""
    admin = {"X-Api-Key": PLATFORM_KEY, "X-On-Behalf-Of": "admin:e2e-admin-testbed", "Content-Type": "application/cloudevents+json"}
    if value is not None:
        envelope = {"specversion": "1.0", "id": str(uuid.uuid4()), "source": "e2e-order-live", "type": "SetPlatformSetting", "datacontenttype": "application/json",
                    "dataschema": "set-platform-setting/1.0", "data": {"Name": "jobs.training_days", "Value": value}}
        return http("POST", f"{API}/api/best/tenants/{PLATFORM}/commands", envelope, headers=admin)
    s, r = http("GET", f"{API}/api/best/tenants/{PLATFORM}/queries/get-platform-settings", headers=admin)
    if s != 200:
        fail(f"get-platform-settings answered {s}")
    return next(x["value"] for x in r["settings"] if x["name"] == "jobs.training_days")


def put_days_back(value):
    try:
        restore_days(value)
    except Exception as e:
        print(f"WARNING: jobs.training_days may not be back at {value}: {type(e).__name__} {e}; set it by hand", flush=True)


def restore_days(value):
    s, r = training_days(value)
    if s != 201:
        print(f"WARNING: jobs.training_days could not be put back to {value}: {s} {str(r)[:200]}; set it by hand", flush=True)
        return
    # The store takes the value with the next training line, so the lane's order sends one more before its account goes,
    # always: it is behind the lane's own in the queue, so the store ends at this value though it has not read those yet.
    envelope = {"specversion": "1.0", "id": str(uuid.uuid4()), "source": "e2e-order-live", "type": "ReportLogs", "datacontenttype": "application/json", "dataschema": "report-logs/1.0",
                "data": {"TenantId": renter, "Node": NODE, "Logs": [{"Order": order, "Chunks": [chunk(3, TRAINING_LINE)]}]}}
    http("POST", f"{API}/api/best/tenants/{renter}/commands", envelope, headers={"X-Api-Key": node_key, "Content-Type": "application/cloudevents+json"})
    for _ in range(60):
        if store_days() == value:
            return
        time.sleep(0.5)
    print(f"WARNING: the telemetry store keeps its training lines {store_days()} days, not {value}; the next job's training line puts it back", flush=True)


def store_days():
    """The days the telemetry store keeps its training lines, as its policy says; None where it has none yet."""
    s, r = http("GET", f"{TELEMETRY_ES}/_ilm/policy/{TRAINING_STREAM}")
    return int(r[TRAINING_STREAM]["policy"]["phases"]["delete"]["min_age"].removesuffix("d")) if s == 200 else None


# A value neither the platform nor the store holds, and longer, so nothing the testbed keeps is let go while it is in force.
found_days, found_store = int(training_days()), store_days()
days = max(found_days, found_store or 0, 365) + 1
if days > 3650:
    fail(f"jobs.training_days is {found_days} and the store keeps {found_store}: no longer value to try")
atexit.register(put_days_back, found_days)
s, r = training_days(days)
if s != 201:
    fail(f"set-platform-setting answered {s} to jobs.training_days {days}: {str(r)[:300]}")

command(renter, "report-logs", "ReportLogs", {"TenantId": renter, "Node": NODE, "Logs": [{"Order": order, "Chunks": [chunk(1, "two\n" + TRAINING_LINE), chunk(0, "one\n")]}]}, node_key)
command(renter, "report-logs", "ReportLogs", {"TenantId": renter, "Node": NODE, "Logs": [{"Order": order, "Chunks": [chunk(2, "done\n", last=True)]}]}, node_key)
told = eventually("the renter's stream telling OrderLogs", lambda: len(page.of("OrderLogs", logs_since)) >= 2 and page.of("OrderLogs", logs_since), seconds=15)
for _, frame_id, e in told:
    if frame_id is not None or "id" in e:
        fail("OrderLogs carries an id: it is telemetry, never a fact to resume from")
    if set(e.get("data") or {}) != {"order", "lines", "dropped_bytes", "last"} or e["data"]["order"] != order:
        fail(f"OrderLogs is not the order's lines: {e}")
heard_lines = [(l["seq"], l["text"]) for _, _, e in told for l in e["data"]["lines"]]
if heard_lines != [(0, "one\n"), (1, "two\n" + TRAINING_LINE), (2, "done\n")]:
    fail(f"OrderLogs did not tell the lines in seq order, each once: {heard_lines}")
if [e["data"]["last"] for _, _, e in told] != [False, True]:
    fail(f"OrderLogs did not say the run's last line with it: {[e['data'] for _, _, e in told]}")
if any(secret in json.dumps([e for _, _, e in told]) for secret in (NODE, node_id)):
    fail("OrderLogs names the node")
if outside.of("OrderLogs"):
    fail("the stranger heard OrderLogs of another account's order")


def read_back():
    s, page = http("GET", f"{API}/api/best/tenants/{renter}/queries/get-job-logs?order={order}", headers={"X-Api-Key": renter_key})
    return s == 200 and [(l["seq"], l["text"]) for l in page["lines"]] == heard_lines


eventually("get-job-logs reading what OrderLogs told, once Windlet.Telemetry keeps it", read_back, seconds=20, every=0.5)
print(f"ok: the node sent what the job wrote and the team heard {len(told)} OrderLogs, the lines in seq order as get-job-logs reads them, the last saying so; the stranger heard none")

if delete_by_query({"term": {"order": order}}, LOGS_STREAM, TELEMETRY_ES) is None:
    fail("the order's logs could not be let go, as Windlet.Telemetry does past their days")
s, gone = http("GET", f"{API}/api/best/tenants/{renter}/queries/get-job-logs?order={order}", headers={"X-Api-Key": renter_key})
if s != 200 or gone["lines"]:
    fail(f"get-job-logs still reads the logs let go: {s} {gone}")


def training():
    s, kept = http("GET", f"{API}/api/best/tenants/{renter}/queries/get-job-training?order={order}", headers={"X-Api-Key": renter_key})
    return s == 200 and [(l["seq"], l["text"]) for l in kept["lines"]] == [(1, TRAINING_LINE), (2, "")] and kept["complete"] and kept


kept = eventually("get-job-training reading the run's training line after its logs are gone", training, seconds=20, every=0.5)
s, other = http("GET", f"{API}/api/best/tenants/{stranger}/queries/get-job-training?order={order}", headers={"X-Api-Key": stranger_key})
if s != 404:
    fail(f"the stranger read the team's training: {s} {other}")
kept_for = (datetime.datetime.fromisoformat(kept["kept_until"]) - datetime.datetime.now(datetime.timezone.utc)).total_seconds() / 86400
if not days - 1 < kept_for <= days:
    fail(f"get-job-training says the training is kept {kept_for:.2f} days more, not jobs.training_days' {days}")
if store_days() != days:
    fail(f"the telemetry store keeps the training lines {store_days()} days, not {days} (it kept {found_store} before)")
print(f"ok: with its logs let go, get-job-training still reads the run's training line alone under its seq and its last piece, kept until {kept['kept_until']}, "
      f"the {days} days an administrator set, as the store keeps them; the stranger is told there is no such order")

command(renter, "report-facts", "ReportFacts", {"TenantId": renter, "Node": NODE, "Facts": [fact("JobFinished", order, NODE, {"exit_code": 0})]}, node_key)
eventually("the renter's stream telling JobFinished", lambda: page.fact("JobFinished", order))
eventually(f"{order} ended", lambda: (search(renter, {"term": {"docType.keyword": "Order"}}, {"term": {"id.keyword": order}}) or {}).get("phase") == "ended")


def quiet():
    since = time.time()
    for _ in range(4):
        readings(renter, node_key, 50)
        time.sleep(1)
    return not page.of("OrderReadings", since)


eventually("the node's readings telling the renter nothing once the job ended", quiet, seconds=40, every=0)
print("ok: the job ended, the renter heard JobFinished, and the node's readings tell it nothing more")

print("E2E GREEN: an order's moves and its device's readings reach its account's stream live, a node's readings its owner's, an order's logs its account's, and no one else's")
