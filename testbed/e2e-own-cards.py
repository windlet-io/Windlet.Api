"""OWN CARDS (spec#291, the private fleet): through the API, Windlet.Accounting, Windlet.Market, Windlet.Synchroniser and market-pm.

An administrator sets market.own_nodes_only to 0, so that the rule under test is the order's own and not the setting's. Two throwaway accounts are keyed through the bus.
1. A stranger brings up a node with a free H100, a card no menu offer names. The first account, with no node, is refused an order by that model, told to register a machine with register-node.
2. The account brings up its own node with the same card. Its get-menu lists it under own_models, up and free. The public surface lists none.
3. Its order by the model, written in another case, goes to its own node, holding market.own_job_memory_bytes of its job memory (spec#312). The receipt says own at price 0, and the model shows taken on its menu.
4. A second order by the model waits while the stranger's card stays free. It is never placed there.
5. A model the account has none of is refused, naming the account's own, and so is a Model beside a Size.
6. The first order runs to JobFinished and costs nothing, and get-usage names the agent key that sent it, by its id and label, on the job and in members (spec#311). The second is then placed on the account's own card.

The setting is put back at exit to what the lane found. Free, about a minute. Run it alone: while it holds, the other lanes' orders see the setting this lane set.

    python Windlet.Api/testbed/e2e-own-cards.py

THE RULE: the run cleans up after itself, whatever happens (atexit): the accounts, their nodes and their orders (`e2e_support.Cleanup`), and the setting as it was found.
"""
import atexit
import datetime
import hashlib
import json
import time
import urllib.parse
import uuid

from e2e_support import API, ES, INDEX, MARKET_QUEUE, PLATFORM, PLATFORM_KEY, QUEUE, RABBIT, Cleanup, fail, http, new_account, require_consumer, sweep

SETTING = "market.own_nodes_only"
AS_ADMIN = {"X-Api-Key": PLATFORM_KEY, "X-On-Behalf-Of": "admin:e2e-admin-testbed", "Content-Type": "application/cloudevents+json"}
H100 = "NVIDIA H100 80GB HBM3"
last_ms = 0


def card(gpu):
    return {"id": gpu, "vendor": "nvidia", "name": H100, "memory": {"total_bytes": 80 << 30, "free_bytes": 80 << 30},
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
    envelope = {"specversion": "1.0", "id": str(uuid.uuid4()), "source": "e2e-own-cards", "type": "SetPlatformSetting", "datacontenttype": "application/json",
                "dataschema": "set-platform-setting/1.0", "data": {"Name": SETTING, "Value": value}}
    return http("POST", f"{API}/api/best/tenants/{PLATFORM}/commands", envelope, headers=AS_ADMIN)


def found_setting():
    s, r = http("GET", f"{API}/api/best/tenants/{PLATFORM}/queries/get-platform-settings", headers=AS_ADMIN)
    if s != 200:
        fail(f"get-platform-settings answered {s}")
    return next(x["value"] for x in r["settings"] if x["name"] == SETTING)


def platform_bytes(name):
    s, r = http("GET", f"{API}/api/best/tenants/{PLATFORM}/queries/get-platform-settings", headers=AS_ADMIN)
    if s != 200:
        fail(f"get-platform-settings answered {s}")
    return next(int(x["value"]) for x in r["settings"] if x["name"] == name)


def own_disk():
    return platform_bytes("market.own_disk_bytes")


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


def send(tenant, schema, kind, data, key):
    envelope = {"specversion": "1.0", "id": str(uuid.uuid4()), "source": "e2e-own-cards", "type": kind,
                "datacontenttype": "application/json", "dataschema": f"{schema}/1.0", "data": data}
    return http("POST", f"{API}/api/best/tenants/{tenant}/commands", envelope, headers={"X-Api-Key": key, "Content-Type": "application/cloudevents+json"})


def command(tenant, schema, kind, data, key):
    s, r = send(tenant, schema, kind, data, key)
    if s != 201:
        fail(f"{schema} answered {s}: {str(r)[:400]}")
    return r


def up_node(tenant, name, gpu):
    """A node of the account, keyed, reporting one free H100, and up: its id, its key and how to report its readings again."""
    key = uuid.uuid4().hex + uuid.uuid4().hex
    key_hash = hashlib.sha256(key.encode()).hexdigest()
    publish("RegisterNode", "register-node/1.0", {"TenantId": tenant, "Name": name, "KeyHash": key_hash}, source="market", queue=MARKET_QUEUE)
    node = eventually(f"node {name} keyed", lambda: (d := search(tenant, {"term": {"docType.keyword": "Node"}}, {"term": {"name.keyword": name}})) and d.get("keyHash") == key_hash and d)
    report = lambda: command(tenant, "report-readings", "ReportReadings", {"TenantId": tenant, "Node": name, "Driver": "580.95", "Contract": 2, "Devices": [card(gpu)],
                                                                           "HostMemoryBytes": 200 << 30, "FreeDiskBytes": 500 << 30}, key)
    report()
    eventually(f"node {name} up", lambda: (report(), (search(tenant, {"term": {"id.keyword": node["id"]}}) or {}).get("state") == "up")[1], seconds=60)
    return node["id"], key, report


def menu(tenant, key):
    s, r = http("GET", f"{API}/api/best/tenants/{tenant}/queries/get-menu", headers={"X-Api-Key": key})
    if s != 200:
        fail(f"get-menu answered {s}: {str(r)[:300]}")
    return r


def own_model(tenant, key):
    """The account's one own model on get-menu, or None."""
    models = menu(tenant, key)["own_models"]
    if len(models) > 1:
        fail(f"{tenant} lists more than one own model: {models}")
    return models[0] if models else None


def view(tenant, key, order):
    s, r = http("GET", f"{API}/api/best/tenants/{tenant}/queries/get-order?order={order}", headers={"X-Api-Key": key})
    if s != 200:
        fail(f"get-order answered {s}: {str(r)[:300]}")
    return r["order"]


def order_doc(tenant, order):
    return search(tenant, {"term": {"docType.keyword": "Order"}}, {"term": {"id.keyword": order}}) or {}


def run_job(tenant, key, fields):
    order = str(uuid.uuid4())
    return order, send(tenant, "run-job", "RunJob", {"CorrelationId": order, "TenantId": tenant, "Image": "busybox:1.36", "DeadlineSeconds": 600, **fields}, key)


def fact(tenant, name, key, kind, order, data=None):
    event = {"specversion": "1.0", "id": str(uuid.uuid4()), "source": f"best-peer/{name}", "type": kind,
             "time": datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"), "datacontenttype": "application/json",
             "correlationid": order, "data": {"job": order, "order": order, **(data or {})}}
    command(tenant, "report-facts", "ReportFacts", {"TenantId": tenant, "Node": name, "Facts": [event]}, key)


def refused(what, answer, *words):
    s, r = answer
    said = json.dumps(r)
    if s != 400 or any(word not in said for word in words):
        fail(f"{what}: answered {s}, wanting 400 naming {words}: {said[:400]}")


require_consumer()
sweep()
found = found_setting()
atexit.register(put_back, found)
s, r = setting(0)
if s != 201:
    fail(f"set-platform-setting {SETTING} answered {s}: {str(r)[:300]}")
print(f"ok: {SETTING} is 0 (it was {found}, and is put back at exit)", flush=True)

renter, renter_key = keyed_account()
stranger, stranger_key = keyed_account()
if named := [o["id"] for o in menu(renter, renter_key)["offers"] if "H100" in (o.get("model") or "")]:
    fail(f"the lane needs a card no offer names, and {named} name an H100")
strangers, _, stranger_report = up_node(stranger, "strangers-h100", "GPU-stranger-0")
print("ok: a stranger's node is up with a free H100, a card no offer names", flush=True)

refused("an order by a model only a stranger's node has", run_job(renter, renter_key, {"Model": H100})[1], "Model", "register-node")
if menu(renter, renter_key)["own_models"]:
    fail("an account with no node lists own models")
print("ok: an account with no node of that card is refused, pointed to onboarding, and lists no own model", flush=True)

own, node_key, own_report = up_node(renter, "own-h100", "GPU-own-0")
listed = eventually("the account's menu listing its card up and free", lambda: (m := own_model(renter, renter_key)) and m["devices"] == 1 and m["devices_free"] == 1 and m)
if (listed["model"], listed["memory_bytes"], listed["compute"]["api"]) != (H100, 80 << 30, "cuda"):
    fail(f"get-menu does not state the card from its readings: {listed}")
if listed["disk_bytes"] != own_disk():
    fail(f"own_models' disk is not market.own_disk_bytes ({own_disk()}): {listed['disk_bytes']}")
s, public = http("GET", f"{API}/api/best/public/queries/get-menu")
if s != 200 or public.get("own_models"):
    fail(f"the public surface lists own models: {s} {str(public.get('own_models'))[:200]}")
if "own-h100" in json.dumps(listed) or own in json.dumps(listed) or "GPU-own-0" in json.dumps(listed):
    fail(f"own_models names the node or the device: {listed}")
print("ok: get-menu lists the card by its model, one up and free, with market.own_disk_bytes as its disk; the public surface lists none", flush=True)

first, answer = run_job(renter, renter_key, {"Model": " nvidia h100 80gb HBM3"})
if answer[0] != 201:
    fail(f"run-job by the model answered {answer[0]}: {str(answer[1])[:400]}")
doc = eventually(f"market-pm placing {first}", lambda: (d := order_doc(renter, first)).get("nodeId") and d, seconds=60)
if (doc["nodeId"], doc.get("device")) != (own, "GPU-own-0"):
    fail(f"{first} went to {doc['nodeId']}'s {doc.get('device')}, not the account's own card")
if doc.get("hostMemoryBytes") != platform_bytes("market.own_job_memory_bytes"):
    fail(f"{first} holds {doc.get('hostMemoryBytes')} of its node's job memory, not market.own_job_memory_bytes (spec#312)")
receipt = eventually(f"{first}'s receipt naming the card", lambda: (r := view(renter, renter_key, first)["receipt"]).get("offer") == "own" and r)
if (receipt["asked"], receipt["model"], receipt["price_per_second"]) != ("own", H100, 0):
    fail(f"the receipt is not the card's at no price: {receipt}")
fact(renter, "own-h100", node_key, "JobStarted", first)
eventually("the card showing taken on the account's menu", lambda: (m := own_model(renter, renter_key)) and m["devices"] == 1 and m["devices_free"] == 0)
print("ok: the order by the model went to the account's own card, holding market.own_job_memory_bytes of its job memory, at price 0, and the menu shows it taken", flush=True)

second, answer = run_job(renter, renter_key, {"Model": H100})
if answer[0] != 201:
    fail(f"the second run-job by the model answered {answer[0]}: {str(answer[1])[:400]}")
for _ in range(4):
    time.sleep(5)
    own_report()
    stranger_report()
    if placed := order_doc(renter, second).get("nodeId"):
        fail(f"{second} was placed on {placed} while the account's own card was taken; the stranger's is {strangers}")
print(f"ok: with {SETTING} off and the stranger's H100 free, a second order waits 20 s for the account's own card", flush=True)

refused("an order by a model the account has none of", run_job(renter, renter_key, {"Model": "NVIDIA L40S"})[1], "Model", H100)
refused("a Model beside a Size", run_job(renter, renter_key, {"Model": H100, "Size": "small"})[1], "one of Model, Offer, Filter or Size")
print("ok: a model the account has none of is refused naming its own, and so is a Model beside a Size", flush=True)

fact(renter, "own-h100", node_key, "JobFinished", first, {"exit_code": 0})
eventually(f"{first} finished", lambda: order_doc(renter, first).get("phase") == "ended")
def usage_of(order):
    s, r = http("GET", f"{API}/api/best/tenants/{renter}/queries/get-usage", headers={"X-Api-Key": renter_key})
    if s != 200:
        fail(f"get-usage answered {s}")
    return next((j for j in r["jobs"] if j["order"] == order and j.get("cause")), None)


job = eventually(f"get-usage metering {first}", lambda: usage_of(first))
if job["cost"] != 0 or job["intervals"][0]["price_per_second"] != 0:
    fail(f"get-usage bills the order by its own card: {job}")
print(f"ok: the order ran to JobFinished, and get-usage meters it at no cost for {job['seconds']} s", flush=True)
s, account = http("GET", f"{API}/api/best/tenants/{renter}/queries/get-account", headers={"X-Api-Key": renter_key})
if s != 200:
    fail(f"get-account answered {s}")
agent_keys = [k for k in account["keys"] if k.get("kind", "agent") == "agent"]
if len(agent_keys) != 1:
    fail(f"the renter holds {len(agent_keys)} agent keys, not the one the lane made")
if (job.get("ordered_by_key"), job.get("ordered_by_key_label")) != (agent_keys[0]["id"], agent_keys[0]["label"]):
    fail(f"get-usage does not name the key that sent {first}: {job.get('ordered_by_key')} {job.get('ordered_by_key_label')}, the account's is {agent_keys[0]['id']} {agent_keys[0]['label']}")
s, usage = http("GET", f"{API}/api/best/tenants/{renter}/queries/get-usage", headers={"X-Api-Key": renter_key})
row = next((m for m in usage["members"] if m["kind"] == "agent" and m.get("key") == agent_keys[0]["id"]), None)
if row is None or row.get("key_label") != agent_keys[0]["label"]:
    fail(f"get-usage's members do not name the agent key: {usage['members']}")
print("ok: get-usage names the agent key that sent the order, by its id and label, on the job and in members (spec#311)", flush=True)

doc = eventually(f"market-pm placing {second} once the card is free", lambda: (d := order_doc(renter, second)).get("nodeId") and d, seconds=60)
if (doc["nodeId"], doc.get("device")) != (own, "GPU-own-0"):
    fail(f"{second} went to {doc['nodeId']}'s {doc.get('device')}, not the account's own card")
print("ok: the second order took the account's own card once it was free, never the stranger's (spec#291)", flush=True)
print("E2E OWN CARDS GREEN", flush=True)
