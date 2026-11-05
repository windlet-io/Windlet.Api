"""PLACEMENT ON THE CARD'S MODEL AND ITS BILL (spec#253, #254): through the API, Windlet.Market, Windlet.Synchroniser and market-pm.

A throwaway account is onboarded and keyed through the bus, and two nodes of its own are brought up, which this lane plays with their
keys: one with an RTX 3090 and a 96 GB card no offer names, the other with an RTX 4090. An order by filter (cuda-24gb), with the 3090
and the 4090 both free, is placed by market-pm on the 3090, the cheaper offer, and its receipt names rtx-3090, its model and its price.
With the 4090 busy an order by offer (rtx-4090) waits, as does a second order by filter, while the card no offer names is free: that
card takes no order. get-usage's cap then holds the placed order at rtx-3090's price and each waiting one at the highest it accepts.
Once the 4090 is free again the order by offer is placed on it at rtx-4090's price and runs a few seconds to JobFinished: get-usage
bills it at that price and names the offer and its model. The 3090's node then fails the first order before it starts: it is queued
again, placed on the 4090, and its receipt names rtx-4090 at that price, the model it got; it runs there and get-usage bills it
at that price. No account read names a host, a node or a device. Free, about a minute.

    python Windlet.Api/testbed/e2e-offer-placement.py           (KEEP=1 leaves the account standing)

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

last_ms = 0
REASON = "the node that ran it was restarted"
CUDA = [{"api": "cuda", "version": "13.0"}]


def card(gpu, name, gib, state="free"):
    return {"id": gpu, "vendor": "nvidia", "name": name, "memory": {"total_bytes": gib << 30, "free_bytes": gib << 30}, "compute": CUDA,
            "slicing": "none", "isolation": "user-namespace", "availability": {"state": state}}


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
    envelope = {"specversion": "1.0", "id": str(uuid.uuid4()), "source": "e2e-offer-placement", "type": kind,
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


def readings(tenant, name, key, devices):
    command(tenant, "report-readings", "ReportReadings", {"TenantId": tenant, "Node": name, "Driver": "580.95", "Contract": 2, "Devices": devices,
                                                          "HostMemoryBytes": 200 << 30, "FreeDiskBytes": 500 << 30}, key)


def fact(kind, order, name, data=None):
    return {"specversion": "1.0", "id": str(uuid.uuid4()), "source": f"best-peer/{name}", "type": kind,
            "time": datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"), "datacontenttype": "application/json",
            "correlationid": order, "data": {"job": order, "order": order, **(data or {})}}


def order_doc(tenant, order):
    return search(tenant, {"term": {"docType.keyword": "Order"}}, {"term": {"id.keyword": order}})


def run_job(fields):
    order = str(uuid.uuid4())
    command(owner, "run-job", "RunJob", {"CorrelationId": order, "TenantId": owner, "Image": "busybox:1.36", "DeadlineSeconds": 600, **fields}, owner_key)
    return order


def view(order):
    s, r = http("GET", f"{API}/api/best/tenants/{owner}/queries/get-orders", headers={"X-Api-Key": owner_key})
    if s != 200:
        fail(f"get-orders answered {s}")
    return next((o for o in r["orders"] if o["order"] == order), None) or fail(f"get-orders does not list {order}")


def placed_as(order, node_id, gpu, offer, attempt=1):
    """The order placed by market-pm on that node's card, and its receipt naming the offer, its model and its price."""
    doc = eventually(f"market-pm placing {order} on {gpu}", lambda: (d := order_doc(owner, order)) and d.get("nodeId") and d.get("attempt", 1) == attempt and d, seconds=40)
    if (doc["nodeId"], doc.get("device")) != (node_id, gpu):
        fail(f"{order} went to {doc['nodeId']}'s {doc.get('device')}, not {node_id}'s {gpu}")
    receipt = eventually(f"{order}'s receipt naming {offer}", lambda: (r := view(order)["receipt"]).get("offer") == offer and r)
    if (receipt["model"], receipt["price_per_second"]) != (models[offer], prices[offer]):
        fail(f"{order}'s receipt does not name {offer}'s model and price: {receipt}")
    return receipt


def usage():
    s, r = http("GET", f"{API}/api/best/tenants/{owner}/queries/get-usage", headers={"X-Api-Key": owner_key})
    if s != 200:
        fail(f"get-usage answered {s}")
    return r


def waits(order, seconds=6):
    time.sleep(seconds)
    if (order_doc(owner, order) or {}).get("nodeId"):
        fail(f"{order} was placed, on {order_doc(owner, order).get('device')}: it should have waited")


require_consumer()
sweep()
owner, owner_key = keyed_account()
s, menu = http("GET", f"{API}/api/best/tenants/{owner}/queries/get-menu", headers={"X-Api-Key": owner_key})
if s != 200:
    fail(f"get-menu answered {s}")
prices = {o["id"]: o["price_per_second"] for o in menu["offers"]}
models = {o["id"]: o["model"] for o in menu["offers"]}
if not prices["rtx-3090"] < prices["rtx-4090"]:
    fail(f"this lane needs rtx-3090 cheaper than rtx-4090 on the menu: {prices}")

RTX_3090 = card("GPU-e2e-3090", "NVIDIA GeForce RTX 3090", 24)
UNNAMED = card("GPU-e2e-96", "NVIDIA RTX PRO 6000 Blackwell Workstation Edition", 96)
a_id, a_key = keyed_node(owner, "e2e-place-a")
b_id, b_key = keyed_node(owner, "e2e-place-b")
readings(owner, "e2e-place-a", a_key, [UNNAMED, RTX_3090])
readings(owner, "e2e-place-b", b_key, [card("GPU-e2e-4090", "NVIDIA GeForce RTX 4090", 24)])
for node_id, name in ((a_id, "e2e-place-a"), (b_id, "e2e-place-b")):
    eventually(f"{name} up (is market-pm running?)", lambda: (d := search(owner, {"term": {"id.keyword": node_id}})) and d.get("state") == "up")
print("ok: two nodes up, an RTX 3090 and a card no offer names on one, an RTX 4090 on the other")

by_filter = run_job({"Filter": "cuda-24gb"})
receipt = placed_as(by_filter, a_id, "GPU-e2e-3090", "rtx-3090")
if [a["offer"] for a in receipt["accepted"]][:2] != ["rtx-3090", "rtx-4090"]:
    fail(f"the order by filter does not accept rtx-3090 and rtx-4090: {receipt}")
print(f"ok: with the 3090 and the 4090 free an order by cuda-24gb is placed on the 3090, as rtx-3090 at {prices['rtx-3090']} a second")

readings(owner, "e2e-place-a", a_key, [UNNAMED, card("GPU-e2e-3090", "NVIDIA GeForce RTX 3090", 24, "busy")])
readings(owner, "e2e-place-b", b_key, [card("GPU-e2e-4090", "NVIDIA GeForce RTX 4090", 24, "busy")])
by_offer = run_job({"Offer": "rtx-4090"})
second = run_job({"Filter": "cuda-24gb"})
waits(by_offer)
waits(second, 0)
print("ok: with the 4090 busy an order by rtx-4090 waits, and so does another by cuda-24gb, while the card no offer names is free")
highest = max(a["price_per_second"] for a in view(second)["receipt"]["accepted"])
expected = round(600 * (prices["rtx-3090"] + prices["rtx-4090"] + highest), 6)
held = usage()["cap"]["held"]
if abs(held - expected) > 1e-6:
    fail(f"the cap holds {held}, not {expected}: the placed order at rtx-3090's price and each waiting one at the highest it accepts")
print(f"ok: the cap holds the placed order at rtx-3090's price and the waiting ones at the highest they accept ({held})")

readings(owner, "e2e-place-b", b_key, [card("GPU-e2e-4090", "NVIDIA GeForce RTX 4090", 24)])
placed_as(by_offer, b_id, "GPU-e2e-4090", "rtx-4090")
print(f"ok: once the 4090 is free the order by rtx-4090 is placed on it, at {prices['rtx-4090']} a second")
# The other order by cuda-24gb is stopped while the 4090 is still taken, so it never reaches the card the requeue below needs.
command(owner, "stop-job", "StopJob", {"CorrelationId": second, "TenantId": owner}, owner_key)
stopped = eventually(f"{second} stopped", lambda: (d := order_doc(owner, second) or {}).get("phase") == "ended" and d)
if stopped.get("nodeId"):
    fail(f"{second} was placed before it was stopped, on {stopped.get('device')}")
command(owner, "report-facts", "ReportFacts", {"TenantId": owner, "Node": "e2e-place-b", "Facts": [fact("JobStarted", by_offer, "e2e-place-b")]}, b_key)
time.sleep(3)
command(owner, "report-facts", "ReportFacts", {"TenantId": owner, "Node": "e2e-place-b", "Facts": [fact("JobFinished", by_offer, "e2e-place-b", {"exit_code": 0})]}, b_key)
eventually(f"{by_offer} finished", lambda: (order_doc(owner, by_offer) or {}).get("phase") == "ended")
job = eventually(f"get-usage billing {by_offer}", lambda: next((j for j in usage()["jobs"] if j["order"] == by_offer and j.get("cause")), None))
if (job["asked"], job["offer"], job["model"], job["intervals"][0]["price_per_second"]) != ("rtx-4090", "rtx-4090", models["rtx-4090"], prices["rtx-4090"]) \
        or job["seconds"] <= 0 or abs(job["cost"] - round(job["seconds"] * prices["rtx-4090"], 6)) > 1e-6:
    fail(f"get-usage does not bill the order by rtx-4090 at that offer's price, naming it and its model: {job}")
print(f"ok: get-usage bills the order by rtx-4090 {job['cost']} for {job['seconds']} s at {prices['rtx-4090']} a second, naming the offer and its model")
readings(owner, "e2e-place-b", b_key, [card("GPU-e2e-4090", "NVIDIA GeForce RTX 4090", 24)])

command(owner, "report-facts", "ReportFacts", {"TenantId": owner, "Node": "e2e-place-a", "Facts": [fact("JobFailed", by_filter, "e2e-place-a", {"reason": REASON})]}, a_key)
placed_as(by_filter, b_id, "GPU-e2e-4090", "rtx-4090", attempt=2)
print(f"ok: failed on the 3090's node, the order by cuda-24gb is queued again and placed on the 4090, its receipt rtx-4090 at {prices['rtx-4090']} a second")

s, r = http("GET", f"{API}/api/best/tenants/{owner}/queries/get-orders", headers={"X-Api-Key": owner_key})
for what, text in (("get-orders", json.dumps(r)), ("get-usage", json.dumps(usage()))):
    for secret in ("NVIDIA", "GPU-e2e", "device_names", "e2e-place-a", "e2e-place-b", a_id, b_id):
        if secret in text:
            fail(f"{what} names {secret}")
print("ok: get-orders and get-usage name no node, no node id, no device and no device name")

command(owner, "report-facts", "ReportFacts", {"TenantId": owner, "Node": "e2e-place-b", "Facts": [fact("JobStarted", by_filter, "e2e-place-b")]}, b_key)
time.sleep(3)
command(owner, "report-facts", "ReportFacts", {"TenantId": owner, "Node": "e2e-place-b", "Facts": [fact("JobFinished", by_filter, "e2e-place-b", {"exit_code": 0})]}, b_key)
job = eventually(f"get-usage billing {by_filter}", lambda: next((j for j in usage()["jobs"] if j["order"] == by_filter and j.get("cause")), None))
if (job["asked"], job["offer"], job["model"], job["intervals"][0]["price_per_second"]) != ("cuda-24gb", "rtx-4090", models["rtx-4090"], prices["rtx-4090"])         or job["seconds"] <= 0 or abs(job["cost"] - round(job["seconds"] * prices["rtx-4090"], 6)) > 1e-6:
    fail(f"get-usage does not bill the order by cuda-24gb at rtx-4090's price, the model it ran on: {job}")
print(f"ok: the order by cuda-24gb runs on the 4090 and get-usage bills it {job['cost']} for {job['seconds']} s at rtx-4090's price, naming that model")
print("E2E OFFER PLACEMENT GREEN: an order by offer or filter is placed on the cheapest card its offers name, at that offer's price, on every attempt")
