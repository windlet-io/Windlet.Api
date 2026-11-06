#!/usr/bin/env python3
"""ORDERS BY OFFER AND BY FILTER, AND THE MENU SET BY AN ADMINISTRATOR (spec#252, #257): through the API, Windlet.Accounting, Windlet.Market
and Windlet.Synchroniser.

An administrator's agent is keyed by the admin device flow and a throwaway account is keyed through the bus. The account orders by an
offer and by a filter: each order's get-orders shows what it asked for and the offers it accepts with their prices, the highest as its
price; a MaxPricePerSecond below every accepted offer is refused naming it, and an order by size still reads as it did. The
administrator then reads get-offers, prices an offer up and adds a device name to another through set-offers alone: get-menu answers the
new price and get-offers the new name, both orders keep the prices they were queued with, and a new order takes the new one. A device
name on two offers is refused, and an offer's disk lowered under a filter's is named in set-offers' answer as no longer in it (spec#274). The menu is put back with the lists the run found,
as the menu.offers and menu.filters settings, which then stand (a platform setting is never unset): from then on set-offers,
not menu.json, changes this testbed's menu. Free (nothing is placed), under a minute.

    python Windlet.Api/testbed/e2e-offer-orders.py           (KEEP=1 leaves the account standing)

THE RULE: the run cleans up after itself, whatever happens (atexit): the account and its orders (`e2e_support.Cleanup`), the menu's
offers and filters as the run found them, and the administrator's key.
"""
import atexit
import hashlib
import json
import os
import time
import urllib.parse
import uuid

from e2e_support import API, ES, INDEX, KURRENT, PLATFORM, PLATFORM_KEY, QUEUE, RABBIT, Cleanup, end_cleanup, fail, http, new_account, require_consumer, sweep

ADMIN = "e2e-offer-orders-testbed"
LANE = f"{API}/api/best/tenants/{PLATFORM}"
GRANT = "urn:ietf:params:oauth:grant-type:device_code"
NEW_NAME = "NVIDIA A100 80GB e2e-offer-orders"
PLATFORM_HEADERS = {"X-Api-Key": PLATFORM_KEY, "Content-Type": "application/cloudevents+json"}
registrations = set()
accounts = []
found = {}
last_ms = 0


GIB = 1024 ** 3


def stamp():
    global last_ms
    last_ms = max(int(time.time() * 1000), last_ms + 1)
    return time.strftime("%Y-%m-%dT%H:%M:%S", time.gmtime(last_ms // 1000)) + f".{last_ms % 1000:03d}Z"


def publish(kind, schema, data):
    envelope = {"Id": str(uuid.uuid4()), "Time": stamp(), "Type": kind, "Source": "accounting", "DataSchema": schema, "DataContentType": "application/json", "Data": data}
    s, r = http("POST", f"{RABBIT}/api/exchanges/%2F/amq.default/publish",
                {"properties": {}, "routing_key": QUEUE, "payload": json.dumps(envelope), "payload_encoding": "string"}, auth="guest:guest")
    if s != 200 or not r.get("routed"):
        fail(f"{kind} was not routed to {QUEUE}: {s} {r}")


def eventually(what, probe, seconds=30):
    deadline = time.time() + seconds
    while True:
        value = probe()
        if value:
            return value
        if time.time() > deadline:
            fail(f"{what} did not hold within {seconds}s")
        time.sleep(0.5)


def send(surface, schema, kind, data, headers, expect=201):
    envelope = {"specversion": "1.0", "id": str(uuid.uuid4()), "source": "e2e-offer-orders", "type": kind, "datacontenttype": "application/json",
                "dataschema": f"{schema}/1.0", "data": data}
    s, r = http("POST", f"{surface}/commands", envelope, headers=headers)
    if s != expect:
        fail(f"{schema} answered {s}, not {expect}: {str(r)[:400]}")
    return r


def poll(device_code):
    deadline = time.time() + 30
    while True:
        s, r = http("POST", f"{API}/api/best/auth/token", form={"grant_type": GRANT, "device_code": device_code, "client_id": "e2e-offer-orders"})
        if s == 200:
            return r
        if time.time() > deadline:
            fail(f"the admin key did not come within 30s: {s}")
        time.sleep(0.5)


def wire_offer(o):
    w = {"Id": o["id"], "Model": o["model"], "DeviceNames": o["device_names"], "MemoryBytes": o["memory_bytes"], "ComputeApi": o["compute"]["api"],
         "PricePerSecond": o["price_per_second"]}
    for key, field in (("Description", "description"), ("HostMemoryBytes", "host_memory_bytes"), ("DiskBytes", "disk_bytes")):
        if o.get(field) is not None:
            w[key] = o[field]
    if o["compute"].get("version"):
        w["ComputeVersion"] = o["compute"]["version"]
    return w


def wire_filter(f):
    w = {"Id": f["id"], "MemoryBytes": f["memory_bytes"], "ComputeApi": f["compute"]["api"]}
    for key, field in (("Description", "description"), ("HostMemoryBytes", "host_memory_bytes"), ("DiskBytes", "disk_bytes")):
        if f.get(field) is not None:
            w[key] = f[field]
    if f["compute"].get("version"):
        w["ComputeVersion"] = f["compute"]["version"]
    return w


def clean_up():
    problems = []
    if found:
        try:
            send(LANE, "set-offers", "SetOffers", {"Offers": [wire_offer(o) for o in found["offers"]], "Filters": [wire_filter(f) for f in found["filters"]]}, AS_ADMIN)
            print("put the menu's offers and filters back as the run found them")
        except (SystemExit, Exception) as e:
            problems.append(f"the menu could not be put back: {e}")
    if os.environ.get("KEEP") == "1":
        print(f"KEEP=1: {[c.tenant for c in accounts]} left standing")
    else:
        for cleanup in accounts:
            problems += cleanup.tidy()
    try:
        envelope = {"specversion": "1.0", "id": str(uuid.uuid4()), "source": "e2e-offer-orders", "type": "RevokeAdminKey", "datacontenttype": "application/json",
                    "dataschema": "revoke-admin-key/1.0", "data": {"CorrelationId": ADMIN, "AdminId": ADMIN}}
        s, _ = http("POST", f"{LANE}/commands", envelope, headers=PLATFORM_HEADERS)
        if s != 201:
            problems.append(f"the admin key's revoke answered {s}")
        for rid in registrations:
            http("DELETE", f"{KURRENT}/streams/{urllib.parse.quote(f'WindletAccounting-AdminRegistering-{rid}', safe='')}", headers={"ES-HardDelete": "true"}, auth="admin:changeit")
            http("POST", f"{ES}/{INDEX}/_delete_by_query?refresh=true", {"query": {"bool": {"filter": [{"term": {"partition.keyword": PLATFORM}}, {"term": {"docType.keyword": "AdminRegistration"}}, {"term": {"id.keyword": rid}}]}}})
    except Exception as e:
        problems.append(f"the admin key could not be revoked: {e}")
    end_cleanup("the run's account, the menu and the admin key", problems)


s, _ = http("GET", f"{API}/healthz")
if s != 200:
    fail(f"the API does not answer on {API} (start the testbed first): {s}")
require_consumer()
sweep()
atexit.register(clean_up)

s, asked = http("POST", f"{API}/api/best/admin/auth/device", form={"client_id": "e2e-offer-orders", "agent_label": "e2e-offer-orders lane"})
if s != 200:
    fail(f"the admin device endpoint answered {s}: {str(asked)[:300]}")
registration_id = str(uuid.UUID(asked["device_code"].split(".", 1)[0]))
registrations.add(registration_id)
send(LANE, "approve-admin-registration", "ApproveAdminRegistration", {"CorrelationId": registration_id, "AdminId": ADMIN, "AdminEmail": f"{ADMIN}@example.com", "UserCode": asked["user_code"]}, PLATFORM_HEADERS)
AS_ADMIN = {"X-Api-Key": poll(asked["device_code"])["access_token"], "Content-Type": "application/cloudevents+json"}
s, listed = http("GET", f"{LANE}/commands", headers=AS_ADMIN)
if s != 200 or "set-offers" not in [c["schema"] for c in listed["commands"]]:
    fail(f"the administrator's catalogue does not list set-offers: {s} {str(listed)[:300]}")
s, offers = http("GET", f"{LANE}/queries/get-offers", headers=AS_ADMIN)
if s != 200 or not offers.get("offers"):
    fail(f"get-offers answered {s}: {str(offers)[:300]}")
found.update(offers)
print(f"ok: an administrator's agent is keyed, lists set-offers, and reads {len(offers['offers'])} offers and {len(offers['filters'])} filters with their device names")

tenant, email = new_account()
cleanup = Cleanup(tenant)
accounts.append(cleanup)
key = uuid.uuid4().hex + uuid.uuid4().hex
key_hash = hashlib.sha256(key.encode()).hexdigest()
publish("OnboardIndividual", "onboard-individual/1.0", {"UserId": tenant, "Email": email})
publish("GenerateApiKey", "generate-api-key/1.0", {"TenantId": tenant, "Hash": key_hash})
eventually(f"{tenant} keyed", lambda: (d := http("GET", f"{ES}/{INDEX}/_doc/{urllib.parse.quote(tenant + ':' + tenant, safe='')}"))[0] == 200
           and key_hash in (d[1]["_source"].get("keyHashes") or []))
SURFACE = f"{API}/api/best/tenants/{tenant}"
AS_RENTER = {"X-Api-Key": key, "Content-Type": "application/cloudevents+json"}
price = {o["id"]: o["price_per_second"] for o in offers["offers"]}
wide = next(f for f in offers["filters"] if f["id"] == "cuda-24gb")


def order(fields, expect=201):
    oid = str(uuid.uuid4())
    answer = send(SURFACE, "run-job", "RunJob", {"CorrelationId": oid, "TenantId": tenant, "Image": "busybox:1.36", "DeadlineSeconds": 60, **fields}, AS_RENTER, expect)
    return oid if expect == 201 else answer


def view(oid):
    s, r = http("GET", f"{SURFACE}/queries/get-orders", headers={"X-Api-Key": key})
    if s != 200:
        fail(f"get-orders answered {s}")
    return next((o for o in r["orders"] if o["order"] == oid), None) or fail(f"get-orders does not list {oid}")


def accepted(o):
    return [(a["offer"], a["price_per_second"]) for a in o["receipt"].get("accepted", [])]


by_offer = order({"Offer": "rtx-4090"})
by_filter = order({"Filter": "cuda-24gb", "MaxPricePerSecond": price["rtx-5090"]})
o, f = view(by_offer), view(by_filter)
if (o["asked"], o["size"], accepted(o), o["receipt"]["price_per_second"]) != ("rtx-4090", None, [("rtx-4090", price["rtx-4090"])], price["rtx-4090"]):
    fail(f"the order by offer does not say what it asked for and the offer it accepts at its price: {o}")
print(f"ok: an order by offer rtx-4090 accepts it alone at {price['rtx-4090']} a second and names no size")
under = [x for x in wide["offers"] if price[x] <= price["rtx-5090"]]
if f["asked"] != "cuda-24gb" or accepted(f) != [(x, price[x]) for x in under] or f["receipt"]["price_per_second"] != max(price[x] for x in under):
    fail(f"the order by filter does not accept {under} at their prices with the highest as its price: {f}")
print(f"ok: an order by filter cuda-24gb under {price['rtx-5090']} a second accepts {', '.join(under)} at their prices, the highest its price")

refused = order({"Filter": "cuda-24gb", "MaxPricePerSecond": min(price.values()) / 2}, expect=400)
if "MaxPricePerSecond" not in json.dumps(refused):
    fail(f"a MaxPricePerSecond below every offer is not refused naming it: {refused}")
by_size = order({"Size": "small"})
if (view(by_size)["size"], view(by_size)["asked"], sorted(view(by_size)["receipt"])) != ("small", None, ["currency", "disk_bytes", "price_per_second", "size"]):
    fail(f"an order by size does not read as it did: {view(by_size)}")
print("ok: a MaxPricePerSecond below every offer is refused naming it, and an order by size reads as it did")

before = {oid: view(oid)["receipt"] for oid in (by_offer, by_filter)}
dearer = round(price["rtx-4090"] * 2, 9)
changed = [wire_offer({**x, "price_per_second": dearer} if x["id"] == "rtx-4090" else x) for x in offers["offers"]]
twice = [dict(w, DeviceNames=w["DeviceNames"] + ["NVIDIA GeForce RTX 3090"]) if w["Id"] == "a100-80gb" else w for w in changed]
refused = send(LANE, "set-offers", "SetOffers", {"Offers": twice}, AS_ADMIN, expect=400)
if "NVIDIA GeForce RTX 3090" not in json.dumps(refused):
    fail(f"a device name on two offers is not refused naming it: {refused}")
print("ok: a device name on two offers is refused naming it")
named = [dict(w, DeviceNames=w["DeviceNames"] + [NEW_NAME]) if w["Id"] == "a100-80gb" else w for w in changed]
answered = send(LANE, "set-offers", "SetOffers", {"Offers": named}, AS_ADMIN)
if (answered.get("answer") or {}).get("dropped") != []:
    fail(f"a price and a device name changed took an offer out of a filter, says set-offers: {answered.get('answer')}")
s, menu = http("GET", f"{API}/api/best/public/queries/get-menu")
if next(x for x in menu["offers"] if x["id"] == "rtx-4090")["price_per_second"] != dearer:
    fail("get-menu does not answer the price set-offers set")
s, now = http("GET", f"{LANE}/queries/get-offers", headers=AS_ADMIN)
if NEW_NAME not in next(x for x in now["offers"] if x["id"] == "a100-80gb")["device_names"] or (now.get("offers_set") or {}).get("set_by") != ADMIN:
    fail(f"get-offers does not hold the name set-offers added, or who set it: {now.get('offers_set')}")
print(f"ok: through set-offers alone rtx-4090 is {dearer} a second on get-menu and a100-80gb holds the new device name on get-offers")
for oid, receipt in before.items():
    if view(oid)["receipt"] != receipt:
        fail(f"order {oid}'s receipt moved with the menu: {receipt} then {view(oid)['receipt']}")
after = order({"Offer": "rtx-4090"})
if view(after)["receipt"]["price_per_second"] != dearer:
    fail(f"a new order does not take the price as set: {view(after)['receipt']}")
print("ok: both orders keep the prices they were queued with, and a new order takes the price as set")

s, menu = http("GET", f"{API}/api/best/public/queries/get-menu")
pair = next(((o, f["id"]) for f in offers["filters"] if (f.get("disk_bytes") or 0) > GIB
             for o in next(x for x in menu["filters"] if x["id"] == f["id"])["offers"]
             if len(next(x for x in menu["filters"] if x["id"] == f["id"])["offers"]) > 1), None)
if pair is None:
    fail("no filter with a disk floor accepts two offers, so no offer can be lowered out of one")
lowered_offer, lowered_from = pair
under = [dict(w, DiskBytes=next(f for f in offers["filters"] if f["id"] == lowered_from)["disk_bytes"] - GIB) if w["Id"] == lowered_offer else w for w in named]
answered = send(LANE, "set-offers", "SetOffers", {"Offers": under}, AS_ADMIN)
if {"offer": lowered_offer, "filter": lowered_from} not in (answered.get("answer") or {}).get("dropped", []):
    fail(f"set-offers does not name {lowered_offer} as no longer in {lowered_from} once its disk is under the filter's: {answered.get('answer')}")
print(f"ok: {lowered_offer}'s disk lowered under {lowered_from}'s, set-offers answers it is no longer in that filter (spec#274)")

for oid in (by_offer, by_filter, by_size, after):
    send(SURFACE, "stop-job", "StopJob", {"CorrelationId": oid, "TenantId": tenant}, AS_RENTER)
print("E2E OFFER ORDERS GREEN: orders by offer and by filter record what they accept at their queued prices, and set-offers sets the menu")
