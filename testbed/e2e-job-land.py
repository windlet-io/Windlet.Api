"""AN ORDER THAT LANDS ITS RESULTS (spec#218): through the API, Windlet.Market, Windlet.Synchroniser, Windlet.Telemetry, Windlet.Accounting and market-pm.

A throwaway account is onboarded and keyed through the bus, and a node of its own that does not offer landing is brought up, which this
lane plays with its key; its registration is told on the account's stream as NodeChanged by name alone, which the node's own key, reading
its stream, never reads (spec#246). An order that asks for Land is left queued by market-pm on that node. A second node comes up saying JobLand:
get-menu names the size it serves, the order is placed on that node alone and the JobPlaced it hears says land. The node, as a real one
does for each file its job renames into /land, sends begin-job-landing, PUTs the bytes to the one signed url and sends complete-job-landing:
the file is the account's object landed/<order>/<name>, counted on get-job-output and told on the stream as ResultLanded, with no url on
the event or in the read model. A name that is not one plain segment, a landed name again, and another node's key are refused. The order
fails, and what landed reads back after it, and the last sweep lands too. An order that did not ask is refused a landing and reads back
with none. What a job can do to /land is the node's and the engine's, proven on a GPU host (Windlet.Node/acceptance/job-land.md). Free,
about a minute.

    python Windlet.Api/testbed/e2e-job-land.py           (KEEP=1 leaves the account standing)

THE RULE: the run cleans up after itself, whatever happens (atexit): the account, its nodes and its orders (`e2e_support.Cleanup`), and everything under its prefix in the bucket (`sweep_prefix`)
"""
import atexit
import datetime
import hashlib
import json
import os
import time
import urllib.parse
import urllib.request
import uuid

from e2e_storage_support import sweep_prefix
from e2e_support import API, ES, INDEX, MARKET_QUEUE, QUEUE, RABBIT, Cleanup, end_cleanup, fail, http, new_account, require_consumer, sweep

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


def clean_up(cleanup):
    tenant = cleanup.tenant
    if os.environ.get("KEEP") == "1":
        print(f"KEEP=1: {tenant} left standing")
        return
    problems = cleanup.tidy()
    problem = sweep_prefix(tenant)
    end_cleanup(tenant, problems + [problem] if problem else problems)


def keyed_account():
    tenant, email = new_account()
    atexit.register(clean_up, Cleanup(tenant))
    key = uuid.uuid4().hex + uuid.uuid4().hex
    key_hash = hashlib.sha256(key.encode()).hexdigest()
    publish("OnboardIndividual", "onboard-individual/1.0", {"UserId": tenant, "Email": email})
    publish("GenerateApiKey", "generate-api-key/1.0", {"TenantId": tenant, "Hash": key_hash})
    eventually(f"{tenant} keyed", lambda: (s := http("GET", f"{ES}/{INDEX}/_doc/{urllib.parse.quote(tenant + ':' + tenant, safe='')}"))[0] == 200
               and key_hash in (s[1]["_source"].get("keyHashes") or []))
    return tenant, key


def send(tenant, schema, kind, data, key):
    envelope = {"specversion": "1.0", "id": str(uuid.uuid4()), "source": "e2e-job-land", "type": kind,
                "datacontenttype": "application/json", "dataschema": f"{schema}/1.0", "data": data}
    return http("POST", f"{API}/api/best/tenants/{tenant}/commands", envelope, headers={"X-Api-Key": key, "Content-Type": "application/cloudevents+json"})


def command(tenant, schema, kind, data, key):
    s, r = send(tenant, schema, kind, data, key)
    if s != 201:
        fail(f"{schema} answered {s}: {str(r)[:400]}")
    return r


def query(tenant, path, key):
    return http("GET", f"{API}/api/best/tenants/{tenant}/queries/{path}", headers={"X-Api-Key": key})


def keyed_node(tenant, name):
    key = uuid.uuid4().hex + uuid.uuid4().hex
    key_hash = hashlib.sha256(key.encode()).hexdigest()
    publish("RegisterNode", "register-node/1.0", {"TenantId": tenant, "Name": name, "KeyHash": key_hash}, source="market", queue=MARKET_QUEUE)
    node = eventually(f"node {name} keyed", lambda: (d := search(tenant, {"term": {"docType.keyword": "Node"}}, {"term": {"name.keyword": name}})) and d.get("keyHash") == key_hash and d)
    return node["id"], key


def up(tenant, name, node_id, key, offers):
    device = {"id": "GPU-e2e-0", "vendor": "nvidia", "name": "NVIDIA A100 80GB PCIe", "memory": {"total_bytes": 80 << 30, "free_bytes": 80 << 30},
              "compute": [{"api": "cuda", "version": "13.0"}], "slicing": "none", "isolation": "user-namespace", "availability": {"state": "free"}}
    said = {"TenantId": tenant, "Node": name, "Driver": "580.95", "Contract": 2, "Devices": [device], "HostMemoryBytes": 200 << 30, "FreeDiskBytes": 500 << 30}
    if offers:
        said["JobLand"] = True
    command(tenant, "report-readings", "ReportReadings", said, key)
    eventually(f"{name} up (is market-pm running?)", lambda: (d := search(tenant, {"term": {"id.keyword": node_id}})) and d.get("state") == "up")


def fact(kind, order, name, data=None):
    return {"specversion": "1.0", "id": str(uuid.uuid4()), "source": f"best-peer/{name}", "type": kind,
            "time": datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"), "datacontenttype": "application/json",
            "correlationid": order, "data": {"job": order, "order": order, **(data or {})}}


def order_doc(tenant, order):
    return search(tenant, {"term": {"docType.keyword": "Order"}}, {"term": {"id.keyword": order}})


def events(tenant, kind, order, key):
    s, r = http("GET", f"{API}/api/best/tenants/{tenant}/events?type={kind}&correlationid={order}", headers={"X-Api-Key": key})
    return (r.get("events") or []) if s == 200 and isinstance(r, dict) else []


def run_job(tenant, key, land):
    order = str(uuid.uuid4())
    data = {"CorrelationId": order, "TenantId": tenant, "Size": "small", "Image": "ghcr.io/example/train:1", "DeadlineSeconds": 600}
    if land:
        data["Land"] = True
    command(tenant, "run-job", "RunJob", data, key)
    return order


def begin(tenant, node, order, name, size, key):
    return send(tenant, "begin-job-landing", "BeginJobLanding", {"TenantId": tenant, "Node": node, "Order": order, "Name": name, "Bytes": size}, key)


def land(tenant, node, order, name, body, key):
    s, r = begin(tenant, node, order, name, len(body), key)
    if s != 201:
        fail(f"begin-job-landing answered {s}: {str(r)[:400]}")
    answer = r["answer"]
    put = urllib.request.Request(answer["url"], data=body, method="PUT")
    with urllib.request.urlopen(put, timeout=30) as stored:
        if stored.status >= 300:
            fail(f"the store answered the PUT with {stored.status}")
    command(tenant, "complete-job-landing", "CompleteJobLanding",
            {"TenantId": tenant, "Node": node, "Order": order, "Upload": answer["upload"], "Sha256": hashlib.sha256(body).hexdigest()}, key)
    return answer["url"]


def read_object(tenant, key_name, key):
    s, r = query(tenant, f"get-object-url?key={urllib.parse.quote(key_name, safe='')}", key)
    if s != 200:
        fail(f"get-object-url answered {s}: {str(r)[:300]}")
    with urllib.request.urlopen(r["url"], timeout=30) as got:
        return got.read()


def refused(what, field, answer):
    s, r = answer
    if s == 201 or field not in json.dumps(r):
        fail(f"{what} answered {s}, not a refusal naming {field}: {str(r)[:400]}")
    print(f"ok: {what} refused, naming {field}")


require_consumer()
sweep()
owner, owner_key = keyed_account()
s, menu = query(owner, "get-menu", owner_key)
if s != 200 or menu["job_land"]["sizes"]:
    fail(f"get-menu names a size that lands with no node up: {s} {str(menu)[:300]}")

plain_id, plain_key = keyed_node(owner, "e2e-land-none")
up(owner, "e2e-land-none", plain_id, plain_key, False)
print("ok: a node up that does not offer landing")
told = eventually("NodeChanged for the node registered", lambda: events(owner, "NodeChanged", plain_id, owner_key))
if [e["data"] for e in told] != [{"node": "e2e-land-none", "event": "NodeRegistered"}] or "windletnode" in json.dumps(told):
    fail(f"the account's stream did not tell its node registered as NodeChanged by name alone: {str(told)[:400]}")
s, r = http("GET", f"{API}/api/best/tenants/{owner}/events?type=NodeChanged&correlationid={plain_id}", headers={"X-Api-Key": plain_key})
if s != 200 or not isinstance(r, dict) or r.get("events"):
    fail(f"the node's own key did not read its stream without its account's NodeChanged, which is not addressed to it: {s} {str(r)[:300]}")
print("ok: the account's stream tells its node registered as NodeChanged, by name alone and not to the node (spec#246)")

order = run_job(owner, owner_key, True)
time.sleep(5)
if (order_doc(owner, order) or {}).get("nodeId"):
    fail("an order that lands was placed on a node that does not offer it")
print("ok: the order that lands waits, and is not placed on that node")

land_id, land_key = keyed_node(owner, "e2e-land-yes")
up(owner, "e2e-land-yes", land_id, land_key, True)
eventually("get-menu naming the size that node serves", lambda: "small" in query(owner, "get-menu", owner_key)[1]["job_land"]["sizes"])
placed_on = eventually("market-pm placing the order that lands", lambda: (d := order_doc(owner, order)) and d.get("nodeId"))
if placed_on != land_id:
    fail("the order that lands went to the node that does not offer it")
told = eventually("the node told JobPlaced", lambda: events(owner, "JobPlaced", order, land_key))
if told[0].get("data", {}).get("land") is not True:
    fail(f"the node did not hear that the order lands: {str(told[0])[:400]}")
print("ok: placed on the node that offers it, which heard that the order lands")

command(owner, "report-facts", "ReportFacts", {"TenantId": owner, "Node": "e2e-land-yes", "Facts": [fact("JobStarted", order, "e2e-land-yes")]}, land_key)
body = b"a result of the job\n" * 100
url = land(owner, "e2e-land-yes", order, "clip-1.bin", body, land_key)
if read_object(owner, f"landed/{order}/clip-1.bin", owner_key) != body:
    fail("the landed file does not read back the same")
landed = eventually("get-job-output counting what landed", lambda: (r := query(owner, f"get-job-output?order={order}", owner_key)[1].get("landed")) and r["count"] == 1 and r)
if landed != {"count": 1, "bytes": len(body), "prefix": f"landed/{order}/"}:
    fail(f"get-job-output's landed is wrong: {landed}")
print("ok: the file is the account's object while the job runs, and get-job-output counts it")

told = eventually("the account told ResultLanded", lambda: events(owner, "ResultLanded", order, owner_key))
data = told[0]["data"]
if (data["name"], data["bytes"], data["sha256"], data["key"]) != ("clip-1.bin", len(body), hashlib.sha256(body).hexdigest(), f"landed/{order}/clip-1.bin"):
    fail(f"ResultLanded says the wrong thing: {data}")
signature = url.split("?")[1] if "?" in url else url
for place, text in (("the event", json.dumps(told[0])), ("the read model", json.dumps(order_doc(owner, order)))):
    if signature in text or "X-Amz" in text or "http" in text.replace("best-peer", ""):
        fail(f"a signed url is on {place}: {text[:400]}")
print("ok: ResultLanded says its name, bytes, sha256 and key, and no url is on the event or in the read model")

refused("a name that climbs", "Name", begin(owner, "e2e-land-yes", order, "../other", 1, land_key))
refused("a dot name", "Name", begin(owner, "e2e-land-yes", order, ".hidden", 1, land_key))
refused("a landed name again", "Name", begin(owner, "e2e-land-yes", order, "clip-1.bin", 1, land_key))
refused("another node's landing", "Order", begin(owner, "e2e-land-none", order, "x.bin", 1, plain_key))

command(owner, "report-facts", "ReportFacts", {"TenantId": owner, "Node": "e2e-land-yes", "Facts": [fact("JobFailed", order, "e2e-land-yes", {"reason": "the job failed"})]}, land_key)
eventually("the order ended", lambda: (d := order_doc(owner, order)) and d.get("phase") == "ended")
land(owner, "e2e-land-yes", order, "swept.bin", b"the last sweep\n", land_key)
if read_object(owner, f"landed/{order}/clip-1.bin", owner_key) != body or read_object(owner, f"landed/{order}/swept.bin", owner_key) != b"the last sweep\n":
    fail("what landed does not read back after the order failed")
eventually("the second file counted", lambda: query(owner, f"get-job-output?order={order}", owner_key)[1].get("landed", {}).get("count") == 2)
print("ok: what landed stands after the order failed, and the last sweep lands too")

asked_nothing = run_job(owner, owner_key, False)
node = eventually("market-pm placing the order that asked for nothing", lambda: (d := order_doc(owner, asked_nothing)) and d.get("nodeId"))
name, key = ("e2e-land-yes", land_key) if node == land_id else ("e2e-land-none", plain_key)
refused("a landing for an order that did not ask", "Order", begin(owner, name, asked_nothing, "x.bin", 1, key))
if "landed" in query(owner, f"get-job-output?order={asked_nothing}", owner_key)[1]:
    fail("get-job-output counts landings for an order that did not ask")
print("ok: an order that did not ask lands nothing")

command(owner, "delete-objects", "DeleteObjects", {"TenantId": owner, "Prefix": f"landed/{order}/"}, owner_key)
print("E2E JOB LAND GREEN")
