"""AN ORDER THAT ASKS FOR A NETWORK (Windlet.Ui#104): through the API, Windlet.Market, Windlet.Synchroniser, Windlet.Telemetry and market-pm.

A throwaway account is onboarded and keyed through the bus, and a node of its own that offers no network is brought up, which this
lane plays with its key. run-job refuses Network sites without a DiskBytes, a Network that is not one and a list of the account's
own, each naming the field. An order for sites is left queued by market-pm on that node, get-orders saying it waits for a network
(waits_for, Windlet.Ui#153), and ends unplaced once the platform's queue wait (market.queue_wait_seconds, set to 60 s for the run) is over, with nothing billed. A second node comes up saying JobNetwork: get-nodes says it gives one, the next order for
sites is placed on that node alone, and the JobPlaced its node hears carries the sites the platform listed when it was taken. An
order that says nothing goes anywhere, reads back as network none and carries no sites. What a job can reach is the node's and the
engine's, proven on a GPU host (Windlet.Node/acceptance/job-network.md). Free, about two minutes.

    python Windlet.Api/testbed/e2e-job-network.py           (KEEP=1 leaves the account standing)

THE RULE: the run cleans up after itself, whatever happens (atexit): the account, its nodes and its orders (`e2e_support.Cleanup`)
"""
import atexit
import datetime
import hashlib
import json
import time
import urllib.parse
import uuid

from e2e_support import API, ES, INDEX, MARKET_QUEUE, QUEUE, RABBIT, Cleanup, fail, http, new_account, queue_wait, require_consumer, sweep

last_ms = 0
EXPIRES_IN = 60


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


def send(tenant, schema, kind, data, key):
    envelope = {"specversion": "1.0", "id": str(uuid.uuid4()), "source": "e2e-job-network", "type": kind,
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


def readings(tenant, name, key, offers):
    device = {"id": "GPU-e2e-0", "vendor": "nvidia", "name": "NVIDIA A100 80GB PCIe", "memory": {"total_bytes": 80 << 30, "free_bytes": 80 << 30},
              "compute": [{"api": "cuda", "version": "13.0"}], "slicing": "none", "isolation": "user-namespace", "availability": {"state": "free"}}
    said = {"TenantId": tenant, "Node": name, "Driver": "580.95", "Contract": 2, "Devices": [device], "HostMemoryBytes": 200 << 30, "FreeDiskBytes": 500 << 30}
    if offers:
        said["JobNetwork"] = True
    command(tenant, "report-readings", "ReportReadings", said, key)


def fact(kind, order, name, data=None):
    return {"specversion": "1.0", "id": str(uuid.uuid4()), "source": f"windlet-node/{name}", "type": kind,
            "time": datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"), "datacontenttype": "application/json",
            "correlationid": order, "data": {"job": order, "order": order, **(data or {})}}


def order_doc(tenant, order):
    return search(tenant, {"term": {"docType.keyword": "Order"}}, {"term": {"id.keyword": order}})


def order_read(tenant, order, key):
    s, r = query(tenant, "get-orders", key)
    return next((o for o in r["orders"] if o["order"] == order), None) if s == 200 else None


def refused(tenant, key, field, **fields):
    data = {"CorrelationId": str(uuid.uuid4()), "TenantId": tenant, "Model": "NVIDIA A100 80GB PCIe", "Image": "ghcr.io/example/fetch:1", "DeadlineSeconds": 600, **fields}
    s, r = send(tenant, "run-job", "RunJob", data, key)
    if s != 400 or field not in json.dumps(r):
        fail(f"run-job with {fields} answered {s}, not a refusal naming {field}: {str(r)[:400]}")
    print(f"ok: {fields} refused, naming {field}")


def placed_event(tenant, order, key):
    s, r = http("GET", f"{API}/api/best/tenants/{tenant}/events?type=JobPlaced&correlationid={order}", headers={"X-Api-Key": key})
    return (r.get("events") or [None])[0] if s == 200 and isinstance(r, dict) else None


def up(tenant, name, node_id, key, offers):
    readings(tenant, name, key, offers)
    eventually(f"{name} up (is market-pm running?)", lambda: (d := search(tenant, {"term": {"id.keyword": node_id}})) and d.get("state") == "up")


require_consumer()
sweep()
owner, owner_key = keyed_account()
s, menu = query(owner, "get-menu", owner_key)
if s != 200 or "pypi.org" not in menu["job_network"]["sites"]:
    fail(f"get-menu does not say what Network sites reaches: {s} {str(menu)[:400]}")
disk = min(20 << 30, menu.get("max_disk_bytes") or 20 << 30)
print(f"ok: get-menu lists {len(menu['job_network']['sites'])} sites an order may reach")

closed_id, closed_key = keyed_node(owner, "e2e-network-none")
up(owner, "e2e-network-none", closed_id, closed_key, False)
print("ok: a node up that offers no network")

refused(owner, owner_key, "DiskBytes", Network="sites")
refused(owner, owner_key, "Network", Network="open", DiskBytes=disk)
refused(owner, owner_key, "Sites", Network="sites", DiskBytes=disk, Sites=["ifconfig.me"])

queue_wait(EXPIRES_IN, "e2e-job-network")
unplaced = str(uuid.uuid4())
command(owner, "run-job", "RunJob", {"CorrelationId": unplaced, "TenantId": owner, "Model": "NVIDIA A100 80GB PCIe", "Image": "ghcr.io/example/fetch:1", "DeadlineSeconds": EXPIRES_IN,
                                     "Network": "sites", "DiskBytes": disk}, owner_key)
waiting = eventually("get-orders saying the queued order waits for a network", lambda: (o := order_read(owner, unplaced, owner_key)) and o.get("waits_for") == ["network"] and o)
print(f"ok: while it is queued, get-orders says it waits for {waiting['waits_for']}, in get-menu's words (Windlet.Ui#153)")
ended = eventually("the order nothing can take ending once its queue wait is over", lambda: (o := order_read(owner, unplaced, owner_key)) and o["phase"] == "ended" and o, seconds=EXPIRES_IN + 60)
s, usage = query(owner, "get-usage", owner_key)
if ended["outcome"] != "failed" or ended.get("started_at") or s != 200 or unplaced in json.dumps(usage):
    fail(f"an order nothing could take did not end unstarted, with nothing on the account's usage: {ended} {str(usage)[:300]}")
if (order_doc(owner, unplaced) or {}).get("nodeId") or placed_event(owner, unplaced, closed_key):
    fail("an order for sites was placed on a node that offers no network")
print("ok: an order for sites on a market with no such node ended unplaced at no charge, and was never placed")

open_id, open_key = keyed_node(owner, "e2e-network-sites")
up(owner, "e2e-network-sites", open_id, open_key, True)
eventually("get-nodes saying e2e-network-sites gives it", lambda: any(n["name"] == "e2e-network-sites" and n.get("job_network") for n in query(owner, "get-nodes", owner_key)[1].get("nodes", [])))
print("ok: get-nodes says the second node offers a network")

sited = str(uuid.uuid4())
command(owner, "run-job", "RunJob", {"CorrelationId": sited, "TenantId": owner, "Model": "NVIDIA A100 80GB PCIe", "Image": "ghcr.io/example/fetch:1", "DeadlineSeconds": 600,
                                     "Network": "sites", "DiskBytes": disk}, owner_key)
placed_on = eventually("market-pm placing the order for sites", lambda: (d := order_doc(owner, sited)) and d.get("nodeId"))
if placed_on != open_id:
    fail("an order for sites went to the node that offers no network")
told = eventually("the node told JobPlaced", lambda: placed_event(owner, sited, open_key))
data = told.get("data", {})
if data.get("network") != "sites" or data.get("sites") != menu["job_network"]["sites"]:
    fail(f"the node did not hear the order's network and the sites listed when it was taken: {str(data)[:400]}")
if order_read(owner, sited, owner_key)["network"] != "sites":
    fail("get-orders does not say the order asked for sites")
print("ok: the order for sites placed on the node that offers it, and that node heard the listed sites")

command(owner, "report-facts", "ReportFacts", {"TenantId": owner, "Node": "e2e-network-sites", "Facts": [
    fact("JobStarted", sited, "e2e-network-sites"), fact("JobFinished", sited, "e2e-network-sites", {"exit_code": 0})]}, open_key)

plain = str(uuid.uuid4())
command(owner, "run-job", "RunJob", {"CorrelationId": plain, "TenantId": owner, "Model": "NVIDIA A100 80GB PCIe", "Image": "ghcr.io/example/train:1", "DeadlineSeconds": 600}, owner_key)
node = eventually("market-pm placing the order that asked for nothing", lambda: (d := order_doc(owner, plain)) and d.get("nodeId"))
key = closed_key if node == closed_id else open_key
told = eventually("the node told JobPlaced", lambda: placed_event(owner, plain, key))
if told.get("data", {}).get("sites") or told.get("data", {}).get("network") or order_read(owner, plain, owner_key)["network"] != "none":
    fail(f"an order that asked for nothing carries a network: {str(told)[:400]}")
print("ok: an order that asked for nothing reads back as none, and its node heard no sites")
print("E2E JOB NETWORK GREEN")
