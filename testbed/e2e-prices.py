#!/usr/bin/env python3
"""The price's amounts on the real path (spec#201): an administrator sets a size's base and return and the fleet's multiplier,
get-menu and a new order's receipt carry the price they make, and the amounts are put back; then a price overridden for one
account, read back, refused to the account itself and ended; then the disk a size includes (spec#241), set, served by get-menu and
given to a new order, which keeps it once the disk is put back. Counts the facts on each stream.

    python Windlet.Api/testbed/e2e-prices.py

THE RULE: the run cleans up after itself, whatever happens (atexit): the account and its order (`e2e_support.Cleanup`), and every
amount as the run found it.
"""
import atexit
import hashlib
import json
import os
import time
import urllib.parse
import uuid

from e2e_support import API, ES, INDEX, KURRENT, ATOM, PLATFORM, PLATFORM_KEY, QUEUE, RABBIT, Cleanup, end_cleanup, fail, http, new_account, require_consumer, sweep

ADMIN = "e2e-prices-testbed"
LANE = f"{API}/api/best/tenants/{PLATFORM}"
PUBLIC = f"{API}/api/best/public"
SETTINGS = f"WindletAccounting-ConfiguringPlatform-{PLATFORM}"
BASE = "price.small.datacenter.base"
RETURN = "price.small.datacenter.return"
MULTIPLIER = "price.fleet_return_multiplier"
OVERRIDE = "price.small.consumer.base"
DISK = "size.small.disk_bytes"
GIB = 1024 ** 3
AS_ADMIN = {"X-Api-Key": PLATFORM_KEY, "X-On-Behalf-Of": f"admin:{ADMIN}", "Content-Type": "application/cloudevents+json"}
GRANT = "urn:ietf:params:oauth:grant-type:device_code"
registrations = set()
found = {}
account = []
last_ms = 0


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


def send(schema, kind, data, headers=None, surface=LANE, expect=201):
    headers = headers or AS_ADMIN
    envelope = {"specversion": "1.0", "id": str(uuid.uuid4()), "source": "e2e-prices", "type": kind, "datacontenttype": "application/json",
                "dataschema": f"{schema}/1.0", "data": data}
    s, r = http("POST", f"{surface}/commands", envelope, headers=headers)
    if s != expect:
        fail(f"{schema} answered {s}, not {expect}: {str(r)[:300]}")
    return r


def setting(name):
    s, r = http("GET", f"{LANE}/queries/get-platform-settings", headers=AS_ADMIN)
    held = [x for x in (r or {}).get("settings", []) if x.get("name") == name] if s == 200 else []
    if len(held) != 1:
        fail(f"get-platform-settings does not hold {name}: {s} {str(r)[:300]}")
    return held[0]


def set_amount(name, value):
    send("set-platform-setting", "SetPlatformSetting", {"Name": name, "Value": str(value)})


def small_price():
    s, r = http("GET", f"{PUBLIC}/queries/get-menu")
    if s != 200:
        fail(f"get-menu answered {s}: {str(r)[:300]}")
    return [x for x in r["sizes"] if x["name"] == "small"][0]["price_per_second"]


def head(stream):
    s, page = http("GET", f"{KURRENT}/streams/{urllib.parse.quote(stream, safe='')}/head/backward/1?embed=body", headers=ATOM, auth="admin:changeit")
    if s == 404:
        return -1
    if s != 200 or not page.get("entries"):
        fail(f"{stream} could not be read: {s}")
    return page["entries"][0]["eventNumber"]


def amount(account, name):
    s, r = http("GET", f"{LANE}/queries/get-account-prices?account={account}", headers=AS_ADMIN)
    if s != 200:
        fail(f"get-account-prices answered {s}: {str(r)[:300]}")
    return [a for a in r["amounts"] if a["name"] == name][0]


def poll(device_code, until, what):
    deadline = time.time() + 30
    while True:
        s, r = http("POST", f"{API}/api/best/auth/token", form={"grant_type": GRANT, "device_code": device_code, "client_id": "e2e-prices"})
        if until(s, r):
            return r
        if time.time() > deadline:
            fail(f"{what} did not hold within 30s: {s}")
        time.sleep(0.5)


def forget_agent():
    """The run's admin key and registrations, each step tried on its own. Answers what could not go."""
    problems = []

    def step(what, call, fine):
        try:
            s = call()
            print(f"{what}: {s}")
            if s not in fine:
                problems.append(f"{what} answered {s}")
        except Exception as e:
            problems.append(f"{what} did not answer: {e}")

    envelope = {"specversion": "1.0", "id": str(uuid.uuid4()), "source": "e2e-prices", "type": "RevokeAdminKey", "datacontenttype": "application/json",
                "dataschema": "revoke-admin-key/1.0", "data": {"CorrelationId": ADMIN, "AdminId": ADMIN}}
    step(f"revoked {ADMIN}'s admin key", lambda: http("POST", f"{LANE}/commands", envelope, headers={"X-Api-Key": PLATFORM_KEY, "Content-Type": "application/cloudevents+json"})[0], (201,))
    for rid in registrations:
        step("tombstoned WindletAccounting-AdminRegistering-<registration>",
             lambda: http("DELETE", f"{KURRENT}/streams/{urllib.parse.quote(f'WindletAccounting-AdminRegistering-{rid}', safe='')}", headers={"ES-HardDelete": "true"}, auth="admin:changeit")[0], (204, 404, 410))
        step("refreshed the index", lambda: http("POST", f"{ES}/{INDEX}/_refresh")[0], (200,))
        step("deleted the registration's document",
             lambda: http("POST", f"{ES}/{INDEX}/_delete_by_query?refresh=true", {"query": {"bool": {"filter": [{"term": {"partition.keyword": PLATFORM}}, {"term": {"docType.keyword": "AdminRegistration"}}, {"term": {"id.keyword": rid}}]}}})[0], (200,))
    return problems


def close(actual, wanted):
    return abs(actual - wanted) < 1e-12


def restore():
    """Every amount tried on its own; what could not go back, in words."""
    problems = []
    for name, value in found.items():
        try:
            set_amount(name, value)
        except (SystemExit, Exception):
            problems.append(f"{name} could not be put back to {value}")
    if found and not problems:
        print(f"put back {sorted(found)}")
    return problems


def clean_up():
    problems = []
    if os.environ.get("KEEP") == "1":
        print(f"KEEP=1: {[cleanup.tenant for cleanup in account]} left standing")
    else:
        for cleanup in account:
            problems += cleanup.tidy()
    problems += restore()
    problems += forget_agent()
    end_cleanup("the run's account, amounts and key", problems)


s, _ = http("GET", f"{API}/healthz")
if s != 200:
    fail(f"the API does not answer on {API} (start the testbed first): {s}")
require_consumer()
sweep()

# An administrator's agent, keyed by the admin device flow: everything below is sent with its key, as an outsider would.
atexit.register(clean_up)
s, asked = http("POST", f"{API}/api/best/admin/auth/device", form={"client_id": "e2e-prices", "agent_label": "e2e-prices lane"})
if s != 200:
    fail(f"the admin device endpoint answered {s}: {str(asked)[:300]}")
registration_id = str(uuid.UUID(asked["device_code"].split(".", 1)[0]))
registrations.add(registration_id)
send("approve-admin-registration", "ApproveAdminRegistration", {"CorrelationId": registration_id, "AdminId": ADMIN, "AdminEmail": f"{ADMIN}@example.com", "UserCode": asked["user_code"]},
     headers={"X-Api-Key": PLATFORM_KEY, "Content-Type": "application/cloudevents+json"})
AS_ADMIN = {"X-Api-Key": poll(asked["device_code"], lambda s, a: s == 200, "the admin key")["access_token"], "Content-Type": "application/cloudevents+json"}
s, listed = http("GET", f"{LANE}/commands", headers=AS_ADMIN)
if s != 200 or "set-account-price" not in [c["schema"] for c in listed["commands"]]:
    fail(f"the agent's catalogue does not list set-account-price: {s} {str(listed)[:300]}")
print("ok: an administrator's agent is keyed, and its catalogue lists set-account-price")

# An administrator reads the menu's currency and the amounts on their own lane, as the admin site does.
s, menu = http("GET", f"{LANE}/queries/get-menu", headers=AS_ADMIN)
if s != 200 or not menu.get("currency"):
    fail(f"get-menu did not answer on the admin lane: {s} {str(menu)[:200]}")
print(f"ok: the admin lane reads the menu's currency, {menu['currency']}")

# 1. The price is the base plus the return times the multiplier: one fact a setting, and the same value again appends nothing.
wanted = {BASE: 72_000, RETURN: 36_000, MULTIPLIER: 100}
for name, value in wanted.items():
    found[name] = setting(name)["value"]
    if float(found[name]) == value:
        set_amount(name, value + 1)
before = head(SETTINGS)
for name, value in wanted.items():
    set_amount(name, value)
held_facts = head(SETTINGS) - before
if held_facts != len(wanted):
    fail(f"the settings stream moved {held_facts}, not one fact for each change")
at_one = head(SETTINGS)
set_amount(BASE, 72_000)
if head(SETTINGS) != at_one:
    fail("the same value again appended a fact")
print(f"ok: {held_facts} facts on the platform's stream for {held_facts} changes, none for the same value again")
if not close(small_price(), 108_000 / 3_600_000_000):
    fail(f"get-menu says {small_price()} at 1.00")
set_amount(MULTIPLIER, 120)
if not close(small_price(), 115_200 / 3_600_000_000):
    fail(f"get-menu says {small_price()} at 1.20: a return 20% larger is {115_200 / 3_600_000_000}")
print("ok: at 1.20 get-menu carries a return 20% larger, not a price 20% higher")

# 2. A new order's receipt carries that price; an account opened through the bus, as every lane opens one.
tenant, email = new_account()
account.append(Cleanup(tenant))
key = uuid.uuid4().hex + uuid.uuid4().hex
publish("OnboardIndividual", "onboard-individual/1.0", {"UserId": tenant, "Email": email})
publish("GenerateApiKey", "generate-api-key/1.0", {"TenantId": tenant, "Hash": hashlib.sha256(key.encode()).hexdigest()})
eventually(f"{tenant} keyed", lambda: (d := http("GET", f"{ES}/{INDEX}/_doc/{urllib.parse.quote(tenant + ':' + tenant, safe='')}"))[0] == 200
           and hashlib.sha256(key.encode()).hexdigest() in (d[1]["_source"].get("keyHashes") or []))
AS_AGENT = {"X-Api-Key": key, "Content-Type": "application/cloudevents+json"}
ACCOUNT = f"{API}/api/best/tenants/{tenant}"
order = str(uuid.uuid4())
send("run-job", "RunJob", {"CorrelationId": order, "TenantId": tenant, "Size": "small", "Image": "ghcr.io/example/train:1.2", "DeadlineSeconds": 30}, headers=AS_AGENT, surface=ACCOUNT)
s, orders = http("GET", f"{ACCOUNT}/queries/get-orders", headers=AS_AGENT)
receipt = [o for o in (orders or {}).get("orders", []) if o.get("id") == order or o.get("order") == order]
if s != 200 or not receipt or not close(receipt[0]["receipt"]["price_per_second"], 115_200 / 3_600_000_000):
    fail(f"the order's receipt does not carry the price: {s} {str(receipt)[:300]}")
print("ok: a new order's receipt carries the price the amounts make")

set_amount(MULTIPLIER, 0)
if not close(small_price(), 72_000 / 3_600_000_000):
    fail(f"get-menu says {small_price()} at 0: the base is still paid")
print("ok: at 0 get-menu still charges the base, never nothing")
s, orders = http("GET", f"{ACCOUNT}/queries/get-orders", headers=AS_AGENT)
kept = [o for o in orders["orders"] if o.get("id") == order or o.get("order") == order]
if not close(kept[0]["receipt"]["price_per_second"], 115_200 / 3_600_000_000):
    fail(f"a change moved an order placed already: {str(kept)[:300]}")
print("ok: the order placed already keeps its receipt")

# 3. A price for one account: read back, one fact on its own stream, refused to the account, and ended.
stream = f"WindletAccounting-ManagingAccount-{tenant}"
global_value = amount(tenant, OVERRIDE)["global"]
before = head(stream)
send("set-account-price", "SetAccountPrice", {"TenantId": tenant, "Name": OVERRIDE, "Value": "20000"})
held = amount(tenant, OVERRIDE)
if (held["override"], held["value"], held["global"], held["set_by"]) != (20_000, 20_000, global_value, ADMIN):
    fail(f"get-account-prices does not hold the override: {held}")
if head(stream) != before + 1:
    fail(f"the account's stream went from {before} to {head(stream)}, not one fact on")
print("ok: the override is one fact on the account's stream, read back as set by its administrator")
s, listed = http("GET", f"{ACCOUNT}/queries/get-settings", headers=AS_AGENT)
if s != 200 or OVERRIDE in str(listed):
    fail(f"the account reads its override on get-settings: {s} {str(listed)[:300]}")
send("set-setting", "SetSetting", {"TenantId": tenant, "Name": OVERRIDE, "Value": "1"}, headers=AS_AGENT, surface=ACCOUNT, expect=400)
s, r = http("POST", f"{ACCOUNT}/commands", {"specversion": "1.0", "id": str(uuid.uuid4()), "source": "e2e-prices", "type": "SetAccountPrice", "datacontenttype": "application/json",
                                             "dataschema": "set-account-price/1.0", "data": {"TenantId": tenant, "Name": OVERRIDE, "Value": "1"}}, headers=AS_AGENT)
if 200 <= s < 300:
    fail(f"the account sent set-account-price itself: {s} {str(r)[:300]}")
s, r = http("GET", f"{ACCOUNT}/queries/get-account-prices?account={tenant}", headers=AS_AGENT)
if 200 <= s < 300:
    fail(f"the account read get-account-prices: {s}")
print("ok: the account neither reads nor sets it")
send("set-account-price", "SetAccountPrice", {"TenantId": "fleet-001", "Name": BASE, "Value": "1"}, expect=400)
send("set-platform-setting", "SetPlatformSetting", {"Name": BASE, "Value": "0"}, expect=400)
print("ok: a base of 0 is refused, so no multiplier makes a free job")
print("ok: the fleet takes no override")
s, r = http("GET", f"{LANE}/queries/get-account-prices?account=fleet-001", headers=AS_ADMIN)
if s != 400:
    fail(f"get-account-prices answered for the fleet: {s} {str(r)[:300]}")
s, r = http("GET", f"{LANE}/queries/get-account-prices?account=no-such-account", headers=AS_ADMIN)
if s != 400:
    fail(f"get-account-prices answered for no account: {s} {str(r)[:300]}")
print("ok: get-account-prices refuses the fleet and an account that does not exist")
told = []
for _ in range(20):
    s, feed = http("GET", f"{LANE}/events?type=AccountPriceSet&limit=50", headers=AS_ADMIN)
    told = [e for e in (feed or {}).get("events", []) if e["data"].get("account") == tenant] if s == 200 else []
    if told:
        break
    time.sleep(0.5)
if [(e["data"].get("name"), e["data"].get("value"), e["data"].get("set_by")) for e in told] != [(OVERRIDE, "20000", ADMIN)]:
    fail(f"the admin feed did not tell the override once: {s} {str(told)[:300]}")
s, own = http("GET", f"{ACCOUNT}/events?type=AccountPriceSet&limit=50", headers=AS_AGENT)
if s == 200 and own.get("events"):
    fail(f"the account's stream told an override: {str(own)[:300]}")
s, own = http("GET", f"{ACCOUNT}/events?type=AccountChanged&limit=50", headers=AS_AGENT)
if s != 200 or any(e["data"].get("event") == "TenantSettingSet" for e in own.get("events", [])):
    fail(f"the account's stream told it a price moved, or could not be read: {s} {str(own)[:300]}")
print("ok: told on the admin feed, never on the account's stream, not even as AccountChanged")
send("set-account-price", "SetAccountPrice", {"TenantId": tenant, "Name": OVERRIDE, "Value": "default"})
ended = amount(tenant, OVERRIDE)
if ended["override"] is not None or ended["value"] != global_value or ended["set_by"] is not None:
    fail(f"the override did not end: {ended}")
print("ok: ended, the account holds the global amount again")
before = head(stream)
send("set-account-price", "SetAccountPrice", {"TenantId": tenant, "Name": "price.medium.consumer.base", "Value": "default"})
time.sleep(1)
if head(stream) != before:
    fail(f"ending an override never set added a fact: {before} to {head(stream)}")
print("ok: ending an override it does not hold is no fact")

# 3b. The account's own registry quota (spec#148 decision 8), told on the admin feed as AccountSettingSet and never on its stream.
QUOTA = "registry.quota_bytes"
s, registry = http("GET", f"{ACCOUNT}/queries/get-registry", headers=AS_AGENT)
own_quota = registry["quota_bytes"] + GIB if s == 200 else fail(f"get-registry answered {s}: {str(registry)[:300]}")
send("set-account-setting", "SetAccountSetting", {"TenantId": tenant, "Name": QUOTA, "Value": own_quota})
told = []
for _ in range(20):
    s, feed = http("GET", f"{LANE}/events?type=AccountSettingSet&limit=50", headers=AS_ADMIN)
    told = [e for e in (feed or {}).get("events", []) if e["data"].get("account") == tenant] if s == 200 else []
    if told:
        break
    time.sleep(0.5)
if [(e["data"].get("name"), e["data"].get("value"), e["data"].get("set_by")) for e in told] != [(QUOTA, str(own_quota), ADMIN)]:
    fail(f"the admin feed did not tell the account's own quota once: {s} {str(told)[:300]}")
s, mine = http("GET", f"{ACCOUNT}/events?type=AccountSettingSet&limit=50", headers=AS_AGENT)
if s == 200 and mine.get("events"):
    fail(f"the account's stream told its own quota: {str(mine)[:300]}")
changed = []
for _ in range(20):
    s, mine = http("GET", f"{ACCOUNT}/events?type=AccountChanged&limit=50", headers=AS_AGENT)
    changed = [e for e in (mine or {}).get("events", []) if e["data"].get("event") == "TenantSettingSet"] if s == 200 else []
    if changed:
        break
    time.sleep(0.5)
if len(changed) != 1 or set(changed[0]["data"]) != {"event"}:
    fail(f"the account's stream did not tell it once that a setting moved, by name alone (spec#246): {s} {str(changed)[:300]}")
send("set-account-setting", "SetAccountSetting", {"TenantId": tenant, "Name": QUOTA, "Value": "default"})
print("ok: an account's own registry quota is told on the admin feed as AccountSettingSet, its stream hears only AccountChanged, and it ended")

# 4. The disk a size includes is a platform setting (spec#241): get-menu serves it, a new order gets it and is refused less, and an
# order taken keeps its own once the disk is put back.
found[DISK] = setting(DISK)["value"]
wanted_disk = 10 * GIB if int(found[DISK]) != 10 * GIB else 11 * GIB
set_amount(DISK, wanted_disk)
held_disk = setting(DISK)
if (held_disk["value"], held_disk["category"], held_disk["is_default"]) != (wanted_disk, "Sizes", False):
    fail(f"get-platform-settings does not hold the disk as set: {held_disk}")
s, r = http("GET", f"{PUBLIC}/queries/get-menu")
served = [x for x in (r or {}).get("sizes", []) if x["name"] == "small"]
if s != 200 or not served or served[0].get("disk_bytes") != wanted_disk:
    fail(f"get-menu does not serve small's disk as set: {s} {str(served)[:300]}")
print(f"ok: get-menu serves small with the disk as set, {wanted_disk // GIB} GiB")
disked = str(uuid.uuid4())
send("run-job", "RunJob", {"CorrelationId": disked, "TenantId": tenant, "Size": "small", "Image": "ghcr.io/example/train:1.2", "DeadlineSeconds": 30}, headers=AS_AGENT, surface=ACCOUNT)


def disk_of(order_id):
    s, r = http("GET", f"{ACCOUNT}/queries/get-orders", headers=AS_AGENT)
    mine = [o for o in (r or {}).get("orders", []) if o.get("order") == order_id] if s == 200 else []
    if not mine:
        fail(f"get-orders does not list {order_id}: {s} {str(r)[:300]}")
    return mine[0]["receipt"]["disk_bytes"]


if disk_of(disked) != wanted_disk:
    fail(f"a new order did not get small's disk as set: {disk_of(disked)}")
refused = send("run-job", "RunJob", {"CorrelationId": str(uuid.uuid4()), "TenantId": tenant, "Size": "small", "Image": "ghcr.io/example/train:1.2", "DiskBytes": wanted_disk - GIB},
               headers=AS_AGENT, surface=ACCOUNT, expect=400)
if "DiskBytes" not in json.dumps(refused):
    fail(f"an order under small's disk was refused without naming DiskBytes: {str(refused)[:300]}")
print("ok: a new order gets that disk, and one asking for less is refused naming DiskBytes")
set_amount(DISK, found[DISK])
if disk_of(disked) != wanted_disk:
    fail(f"putting small's disk back moved an order taken already: {disk_of(disked)}")
print("ok: put back, the order taken keeps its disk")
print("E2E PRICES GREEN")
