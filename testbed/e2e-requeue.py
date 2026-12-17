"""AN ORDER ITS NODE FAILS, PLACED AGAIN ON ANOTHER (Windlet.Ui#59): through the API, Windlet.Market, Windlet.Synchroniser and market-pm.

A throwaway account is onboarded and keyed through the bus, and two nodes of its own are registered and brought up, which this
lane plays with their keys. Its order is placed by market-pm, not by the lane, on one of them; that node tells JobFailed before
the job starts, for one of a node's own reasons ("the node that ran it was restarted"). The market queues it again as attempt 2:
get-orders shows it queued with the first attempt and its reason (never the node), the node that failed it is told JobStopping on
its events, and market-pm places it on the other node, never the same one. That node runs it to JobFinished, and the order ends
finished on attempt 2, its end metered once (Windlet.Ui#94): RunMetered on the account's stream with its cause and no node, and
get-usage billing it from that metering. Free, under a minute.

    python Windlet.Api/testbed/e2e-requeue.py           (KEEP=1 leaves the account standing)

THE RULE: the run cleans up after itself, whatever happens (atexit): the account, its nodes and its orders (`e2e_support.Cleanup`).
"""
import atexit
import datetime
import hashlib
import json
import time
import urllib.parse
import uuid

from e2e_support import API, ES, INDEX, MARKET_QUEUE, QUEUE, RABBIT, Cleanup, fail, http, new_account, require_consumer, sweep

REASON = "the node that ran it was restarted"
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
    envelope = {"specversion": "1.0", "id": str(uuid.uuid4()), "source": "e2e-requeue", "type": kind,
                "datacontenttype": "application/json", "dataschema": f"{schema}/1.0", "data": data}
    s, r = http("POST", f"{API}/api/best/tenants/{tenant}/commands", envelope, headers={"X-Api-Key": key, "Content-Type": "application/cloudevents+json"})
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


def readings(tenant, name, key):
    # SmallestSize as a node of an earlier release still sends it: ignored (Windlet.Ui#144), so the small order is placed on the A100 all the same.
    device = {"id": "GPU-e2e-0", "vendor": "nvidia", "name": "NVIDIA A100 80GB PCIe", "memory": {"total_bytes": 80 << 30, "free_bytes": 80 << 30},
              "compute": [{"api": "cuda", "version": "13.0"}], "slicing": "none", "isolation": "user-namespace", "availability": {"state": "free"}}
    command(tenant, "report-readings", "ReportReadings", {"TenantId": tenant, "Node": name, "Driver": "580.95", "Contract": 2, "Devices": [device],
                                                          "HostMemoryBytes": 200 << 30, "FreeDiskBytes": 500 << 30, "SmallestSize": "xlarge"}, key)


def fact(kind, order, name, data=None):
    return {"specversion": "1.0", "id": str(uuid.uuid4()), "source": f"windlet-node/{name}", "type": kind,
            "time": datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"), "datacontenttype": "application/json",
            "correlationid": order, "data": {"job": order, "order": order, **(data or {})}}


def order_doc(tenant, order):
    return search(tenant, {"term": {"docType.keyword": "Order"}}, {"term": {"id.keyword": order}})


require_consumer()
sweep()
owner, owner_key = keyed_account()
nodes = {}
for name in ("e2e-requeue-a", "e2e-requeue-b"):
    node_id, key = keyed_node(owner, name)
    nodes[node_id] = (name, key)
for node_id, (name, key) in nodes.items():
    readings(owner, name, key)
    eventually(f"{name} up (is market-pm running?)", lambda: (d := search(owner, {"term": {"id.keyword": node_id}})) and d.get("state") == "up")
print(f"account {owner}: two nodes up")

order = str(uuid.uuid4())
command(owner, "run-job", "RunJob", {"CorrelationId": order, "TenantId": owner, "Model": "NVIDIA A100 80GB PCIe", "Image": "ghcr.io/example/train:1.2", "DeadlineSeconds": 600}, owner_key)
first = eventually("market-pm placing the order", lambda: (d := order_doc(owner, order)) and d.get("nodeId"))
first_name, first_key = nodes[first]
print(f"ok: market-pm placed it on {first_name}")

command(owner, "report-facts", "ReportFacts", {"TenantId": owner, "Node": first_name, "Facts": [
    fact("ImagePulling", order, first_name, {"progress_pct": 10}), fact("JobFailed", order, first_name, {"reason": REASON})]}, first_key)
second = eventually("the order placed again on the other node", lambda: (d := order_doc(owner, order)) and d.get("attempt") == 2 and d.get("nodeId"))
if second == first:
    fail(f"attempt 2 was placed on {first_name}, the node that failed it")
second_name, second_key = nodes[second]
print(f"ok: queued again as attempt 2 and placed by market-pm on {second_name}, not {first_name}")

def stops(key):
    s, r = http("GET", f"{API}/api/best/tenants/{owner}/events?type=JobStopping&correlationid={order}", headers={"X-Api-Key": key})
    return [e for e in r.get("events", [])] if s == 200 and isinstance(r, dict) else None


told = eventually("the node that failed it told JobStopping", lambda: stops(first_key))
if told[0].get("data", {}).get("reason") != REASON:
    fail(f"the node that failed it was told JobStopping without its reason: {told}")
if stops(owner_key) != [] or stops(second_key) != []:
    fail("the account's own key or the other node's reads the stop kept to the node that failed it")
print(f"ok: {first_name} alone is told JobStopping, '{REASON}'")

command(owner, "report-facts", "ReportFacts", {"TenantId": owner, "Node": second_name, "Facts": [fact("JobStarted", order, second_name)]}, second_key)
time.sleep(2.5)
command(owner, "report-facts", "ReportFacts", {"TenantId": owner, "Node": second_name, "Facts": [fact("JobFinished", order, second_name, {"exit_code": 0})]}, second_key)
ended = eventually("the order finished", lambda: (s := query(owner, "get-orders", owner_key))[0] == 200
                   and next((o for o in s[1]["orders"] if o["order"] == order and o["phase"] == "ended"), None))
attempts = ended.get("attempts") or []
if (ended["outcome"], ended["attempt"]) != ("finished", 2) or [(a["attempt"], a["reason"]) for a in attempts] != [(1, REASON)] or "node_id" in json.dumps(attempts):
    fail(f"get-orders does not show one order that finished on attempt 2 with the first attempt's reason and no node: {ended}")
print(f"ok: get-orders: finished on attempt 2, attempt 1 ended '{REASON}', no node named")


def metered():
    s, r = http("GET", f"{API}/api/best/tenants/{owner}/events?type=RunMetered&correlationid={order}", headers={"X-Api-Key": owner_key})
    return [e for e in r.get("events", [])] if s == 200 and isinstance(r, dict) else None


told = eventually("its end metered on the account's stream", metered)
data = told[0].get("data", {})
if len(told) != 1 or data.get("order") != order or data.get("cause") != "job" or not data.get("billed_seconds") or data.get("billed_seconds") != data.get("seconds") or any(k in data for k in ("node", "node_id", "peer", "device")):
    fail(f"the account's stream does not tell its end metered once, caused by the job and naming no node: {told}")
s, usage = query(owner, "get-usage", owner_key)
job = next((j for j in (usage or {}).get("jobs", []) if j.get("order") == order), None) if s == 200 else None
if job is None or job.get("cause") != "job" or abs(job.get("cost", -1) - float(data.get("cost", -2))) > 1e-9:
    fail(f"get-usage does not bill the order from its metering: {s} {job} against {data}")
print(f"ok: RunMetered once, cause job, {data.get('billed_seconds')} s billed, and get-usage bills it from that metering")
print("E2E REQUEUE GREEN")
