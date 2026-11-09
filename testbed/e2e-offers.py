"""THE MENU AS OFFERS BY GPU MODEL (spec#251): through the API, Windlet.Market, Windlet.Synchroniser, Windlet.Telemetry and market-pm.

A throwaway account is onboarded and keyed through the bus, and a node of its own is brought up with two cards, which this lane plays
with its key: an A100 80GB, a model the menu offers, and a 96 GB card no offer names. get-menu, read by the account, then counts the
A100 under its own offer (a100-80gb) and under every filter that accepts that offer (cuda-24gb, cuda-32gb, cuda-80gb), never under
another model's offer, and the unnamed card under no offer while it still serves the sizes its floors meet. Every filter lists the offers
it accepts with their price range, every offer its model, title and price by the second and the hour, and no speed. Read anonymously,
get-menu counts no cards, and neither answer names the node, its id or a device. On the admin lane (the platform's dev credential on
behalf of the testbed's administrator, as e2e-registry), get-offers counts the A100 among a100-80gb's cards and the unnamed card among
the unsold names; once an administrator closes the node, neither counts it, since the market places nothing on it (spec#285). Free,
under a minute.

    python Windlet.Api/testbed/e2e-offers.py           (KEEP=1 leaves the account standing)

THE RULE: the run cleans up after itself, whatever happens (atexit): the account, its nodes and its orders (`e2e_support.Cleanup`)
"""
import atexit
import hashlib
import json
import time
import urllib.parse
import uuid

from e2e_support import API, ES, INDEX, MARKET_QUEUE, PLATFORM, PLATFORM_KEY, QUEUE, RABBIT, Cleanup, fail, http, new_account, require_consumer, sweep

last_ms = 0
NODE = "e2e-offers"
A100 = {"id": "GPU-e2e-0", "vendor": "nvidia", "name": "NVIDIA A100 80GB PCIe", "memory": {"total_bytes": 80 << 30, "free_bytes": 80 << 30},
        "compute": [{"api": "cuda", "version": "13.0"}], "slicing": "none", "isolation": "user-namespace", "availability": {"state": "free"}}
LANE = f"{API}/api/best/tenants/{PLATFORM}"
AS_ADMIN = {"X-Api-Key": PLATFORM_KEY, "X-On-Behalf-Of": "admin:e2e-admin-testbed", "Content-Type": "application/cloudevents+json"}
UNNAMED = {"id": "GPU-e2e-1", "vendor": "nvidia", "name": "NVIDIA RTX PRO 6000 Blackwell Workstation Edition", "memory": {"total_bytes": 96 << 30, "free_bytes": 96 << 30},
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
    envelope = {"specversion": "1.0", "id": str(uuid.uuid4()), "source": "e2e-offers", "type": kind,
                "datacontenttype": "application/json", "dataschema": f"{schema}/1.0", "data": data}
    s, r = http("POST", f"{API}/api/best/tenants/{tenant}/commands", envelope, headers={"X-Api-Key": key, "Content-Type": "application/cloudevents+json"})
    if s != 201:
        fail(f"{schema} answered {s}: {str(r)[:400]}")
    return r


def menu(tenant=None, key=None):
    s, r = http("GET", f"{API}/api/best/tenants/{tenant}/queries/get-menu", headers={"X-Api-Key": key}) if tenant else \
        http("GET", f"{API}/api/best/public/queries/get-menu")
    if s != 200 or "offers" not in r or "filters" not in r:
        fail(f"get-menu answered {s} with no offers or filters: {str(r)[:400]}")
    return r


def keyed_node(tenant, name):
    key = uuid.uuid4().hex + uuid.uuid4().hex
    key_hash = hashlib.sha256(key.encode()).hexdigest()
    publish("RegisterNode", "register-node/1.0", {"TenantId": tenant, "Name": name, "KeyHash": key_hash}, source="market", queue=MARKET_QUEUE)
    node = eventually(f"node {name} keyed", lambda: (d := search(tenant, {"term": {"docType.keyword": "Node"}}, {"term": {"name.keyword": name}})) and d.get("keyHash") == key_hash and d)
    return node["id"], key


def cards():
    s, r = http("GET", f"{LANE}/queries/get-offers", headers=AS_ADMIN)
    if s != 200 or "unsold" not in r:
        fail(f"get-offers answered {s}: {str(r)[:400]}")
    offer = next((o["cards"] for o in r["offers"] if o["id"] == "a100-80gb"), None)
    if offer is None:
        fail(f"get-offers has no a100-80gb: {[o['id'] for o in r['offers']]}")
    return offer, sum(u["cards"] for u in r["unsold"] if u["device_name"] == UNNAMED["name"])


def counts(answer):
    return {(kind, e.get("id") or e.get("name")): e.get("devices") for kind in ("offers", "filters", "sizes") for e in answer[kind]}


def entry(answer, kind, name):
    found = next((e for e in answer[kind] if (e.get("id") or e.get("name")) == name), None)
    if found is None:
        fail(f"get-menu has no {kind[:-1]} {name}: {[e.get('id') or e.get('name') for e in answer[kind]]}")
    return found


require_consumer()
sweep()
owner, owner_key = keyed_account()

before = menu(owner, owner_key)
cards_before = cards()
for name in ("a100-80gb", "rtx-5090", "rtx-4090", "rtx-3090"):
    offer = entry(before, "offers", name)
    if not offer.get("model") or not offer.get("title") or offer.get("price_per_hour") != round(offer["price_per_second"] * 3600, 6) \
            or "speed" in offer:
        fail(f"offer {name} does not say its model, title and price by the second and the hour, or tells a speed: {offer}")
print(f"ok: get-menu lists {len(before['offers'])} offers by model, each with its title and price per second and per hour, and no speed")

wide = entry(before, "filters", "cuda-24gb")
prices = {o["id"]: o["price_per_second"] for o in before["offers"]}
if wide["offers"] != sorted(wide["offers"], key=lambda o: (prices[o], o)) or "a100-80gb" not in wide["offers"] or "rtx-3090" not in wide["offers"] \
        or wide["price_per_second"] != {"low": min(prices[o] for o in wide["offers"]), "high": max(prices[o] for o in wide["offers"])}:
    fail(f"filter cuda-24gb does not list its offers cheapest first with their price range: {wide}")
print(f"ok: filter cuda-24gb accepts {', '.join(wide['offers'])}, {wide['price_per_hour']['low']}-{wide['price_per_hour']['high']} {before['currency']} an hour")

node_id, node_key = keyed_node(owner, NODE)
command(owner, "report-readings", "ReportReadings", {"TenantId": owner, "Node": NODE, "Driver": "580.95", "Contract": 2, "Devices": [A100, UNNAMED],
                                                      "HostMemoryBytes": 200 << 30, "FreeDiskBytes": 500 << 30}, node_key)
eventually(f"{NODE} up (is market-pm running?)", lambda: (d := search(owner, {"term": {"id.keyword": node_id}})) and d.get("state") == "up")

was = counts(before)
expected = {("offers", "a100-80gb"): 1, ("offers", "rtx-5090"): 0, ("offers", "rtx-4090"): 0, ("offers", "rtx-3090"): 0,
            ("filters", "cuda-24gb"): 1, ("filters", "cuda-32gb"): 1, ("filters", "cuda-80gb"): 1, ("sizes", "xlarge"): 2}


def moved():
    now = counts(menu(owner, owner_key))
    return {k: now.get(k, 0) - was.get(k, 0) for k in expected} == expected and now


eventually("get-menu counting the A100 under its offer and filters, and the unnamed card under no offer", moved, seconds=30)
after = menu(owner, owner_key)
print("ok: the A100 counts under a100-80gb and cuda-24gb, cuda-32gb, cuda-80gb, and under no other model's offer")
if sum(entry(after, "offers", o["id"])["devices"] - was[("offers", o["id"])] for o in after["offers"]) != 1:
    fail("the card no offer names was counted under an offer")
print("ok: the 96 GB card no offer names counts under no offer, and both cards still serve xlarge, whose floors they meet")
if not entry(after, "offers", "a100-80gb")["available_now"] or not entry(after, "filters", "cuda-80gb")["available_now"]:
    fail(f"the free A100 is not available now on its offer and filter: {entry(after, 'offers', 'a100-80gb')}")
print("ok: the free A100 is available now on its offer and on cuda-80gb")

public = menu()
if any("devices" in e or "devices_free" in e for kind in ("offers", "filters") for e in public[kind]):
    fail("the anonymous get-menu counts the platform's cards")
for answer, who in ((after, "the account's"), (public, "the anonymous")):
    text = json.dumps({k: v for k, v in answer.items() if k != "own_models" or who == "the anonymous"})
    own = json.dumps(answer.get("own_models") or [])
    if any(secret in own for secret in (NODE, node_id, A100["id"], UNNAMED["id"])):
        fail(f"{who} get-menu's own_models names a node or a device: {own}")
    for secret in (NODE, node_id, A100["id"], UNNAMED["id"], A100["name"], UNNAMED["name"]):
        if secret in text:
            fail(f"{who} get-menu names {secret}")
print("ok: read anonymously get-menu counts no cards, and neither answer names the node, its id, a device or a driver's name for it")

eventually("get-offers counting the A100 among a100-80gb's cards and the unnamed card as unsold",
           lambda: cards() == (cards_before[0] + 1, cards_before[1] + 1))
print("ok: get-offers counts the A100 among a100-80gb's cards and the 96 GB card among the unsold names")
envelope = {"specversion": "1.0", "id": str(uuid.uuid4()), "source": "e2e-offers", "type": "CloseNode", "datacontenttype": "application/json",
            "dataschema": "close-node/1.0", "data": {"TenantId": owner, "Node": NODE}}
s, r = http("POST", f"{LANE}/commands", envelope, headers=AS_ADMIN)
if s != 201:
    fail(f"close-node answered {s}: {str(r)[:400]}")
eventually(f"{NODE} closed", lambda: (d := search(owner, {"term": {"id.keyword": node_id}})) and d.get("status") == "closed")
eventually("get-offers no longer counting the closed node's cards", lambda: cards() == cards_before)
print("ok: closed by an administrator, the node's cards count neither among a100-80gb's nor among the unsold names (spec#285)")

print("E2E GREEN: the menu as offers by model, a card under its own model's offer and the filters that accept it, and get-offers counting only the nodes the market can place on")
