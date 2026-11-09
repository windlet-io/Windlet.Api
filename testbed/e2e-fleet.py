"""THE FLEET LANE THROUGH THE API (spec#129): a node of the platform's fleet onboarded, claimed by its machine with a key it made,
opened, closed and retired from the admin lane, over Windlet.Market, Windlet.Synchroniser and the telemetry, no account.

The administrator's commands are sent with the platform's dev credential, the one thing here that stands in for them. The lane
plays the machine: it claims the onboarding with the startup script's token and the hash of a key it made, as windlet-node
does, reports one reading with that key (market-pm marks it up), hears its next reading on the admin lane's stream under an administrator's own key, since the dev credential opens no stream (spec#151), measures its link by get-speed-test's layer as a node does
when it starts (spec#165; e2e-admin.py puts the layer on the testbed's registry) and reports the rate, which get-fleet-node
shows with its free disk and its image bound (spec#191, spec#163: both kept by the telemetry and read back from its index), and is refused once the node is retired (market-pm marks it
lost at once, since it holds no key). Every answer comes from the stores, never
the API's memory. Free, seconds.

    python Windlet.Api/testbed/e2e-fleet.py           (KEEP=1 leaves the node standing)

THE RULE: the run cleans up after itself, whatever happens (atexit): the administrator's key is revoked and its registration's
stream tombstoned, the node's Hosting stream is tombstoned, its document deleted, and its readings deleted from the telemetry's
store once the telemetry's queues are read. The sweep deletes the documents of the lane's earlier nodes (named `e2e-...` on the
fleet) and admin registrations (labelled `e2e-fleet lane ...`) whose stream is tombstoned, after the sweep every lane runs
(`e2e_support.sweep`): another lane's account a Synchroniser restart folded back holds orders whose output stays pending, which
market-pm asks the market to fail, backing off and in the background, so they never hold up marking this lane's node
(TESTBED.md, rule 7).
"""
import atexit
import datetime
import hashlib
import json
import os
import re
import secrets
import subprocess
import sys
import threading
import time
import urllib.error
import urllib.parse
import urllib.request
import uuid

from e2e_support import (API, ES, HISTORY_STREAM, INDEX, KURRENT, PLATFORM, PLATFORM_KEY, TELEMETRY_ES, TELEMETRY_INDEX,
                         delete_by_query, drain_telemetry, fail, http, require_consumer, tombstoned)
from e2e_support import sweep as sweep_accounts

FLEET = "fleet-001"
LANE = f"{API}/api/best/tenants/{PLATFORM}"
SURFACE = f"{API}/api/best/tenants/{FLEET}"
CLAIM = f"{API}/api/best/auth/node-onboarding"
NAME = f"e2e-{uuid.uuid4().hex[:12]}"
ADMIN = "e2e-fleet-testbed"
ADMIN_LABEL = "e2e-fleet lane"
nodes = set()
registrations = set()


def command(schema, kind, data, key=PLATFORM_KEY, expect=201, surface=LANE):
    envelope = {"specversion": "1.0", "id": str(uuid.uuid4()), "source": "e2e-fleet", "type": kind,
                "datacontenttype": "application/json", "dataschema": f"{schema}/1.0", "data": data}
    s, r = http("POST", f"{surface}/commands", envelope, headers={"X-Api-Key": key, "Content-Type": "application/cloudevents+json"})
    if s != expect:
        fail(f"{schema} answered {s}, not {expect}: {str(r)[:300]}")
    print(f"ok: {schema} answered {s}")
    return r


def fleet_node():
    s, r = http("GET", f"{LANE}/queries/get-fleet-node?node={NAME}", headers={"X-Api-Key": PLATFORM_KEY})
    if s != 200:
        fail(f"get-fleet-node answered {s}: {str(r)[:300]}")
    return r["node"]


def fleet_node_state(state, what, seconds=30):
    """The node's state once it is `state`, which market-pm decides off the readings and the market's events."""
    deadline, node = time.time() + seconds, {}
    while time.time() < deadline:
        node = fleet_node()
        if node.get("state") == state:
            print(f"ok: {what}")
            return node
        time.sleep(1)
    fail(f"{what}: the node is {node.get('state')} after {seconds} s (is market-pm running?)")


def node_documents(query):
    """The fleet's node documents matching `query`, as (id, name); None when the index could not say."""
    http("POST", f"{ES}/{INDEX}/_refresh")
    s, r = http("POST", f"{ES}/{INDEX}/_search?size=500",
                {"query": {"bool": {"filter": [{"term": {"partition.keyword": FLEET}}, {"term": {"docType.keyword": "Node"}}, query]}},
                 "_source": ["id", "name"]})
    if s == 404:
        return []
    if s != 200 or not isinstance(r, dict):
        return None
    return [(h["_source"]["id"], h["_source"].get("name")) for h in r["hits"]["hits"] if h["_source"].get("id")]


def claim(token, key_hash):
    return http("POST", CLAIM, {"account": FLEET, "node": NAME, "token": token, "key_hash": key_hash})


ANSWERED = {}


def readings(key, smallest=None, link=None):
    device = {"id": "GPU-e2e-0", "vendor": "nvidia", "name": "NVIDIA A100 80GB PCIe",
              "memory": {"total_bytes": 80 << 30, "free_bytes": 80 << 30}, "compute": [{"api": "cuda", "version": "13.0"}],
              "slicing": "none", "isolation": "user-namespace", "availability": {"state": "free"}}
    envelope = {"specversion": "1.0", "id": str(uuid.uuid4()), "source": "e2e-fleet", "type": "ReportReadings",
                "datacontenttype": "application/json", "dataschema": "report-readings/1.0",
                "data": {"TenantId": FLEET, "Node": NAME, "Driver": "580.95", "Contract": 2, "Devices": [device], "HostMemoryBytes": 200 << 30}}
    if smallest is not None:
        envelope["data"]["SmallestSize"] = smallest
    envelope["data"].update(link or {})
    s, r = http("POST", f"{SURFACE}/commands", envelope, headers={"X-Api-Key": key, "Content-Type": "application/cloudevents+json"})
    ANSWERED.clear()
    ANSWERED.update(r.get("answer", {}) if s == 201 and isinstance(r, dict) else {})
    return s


def speed_test(key):
    """get-speed-test's layer downloaded as a node does: the token as a bearer token, for its seconds or its bytes at most. Answers
    the bytes a second, having checked that what was read is the layer the url names."""
    s, test = http("GET", f"{SURFACE}/queries/get-speed-test", headers={"X-Api-Key": key})
    if s != 200 or not {"url", "token", "seconds", "max_bytes"} <= set(test):
        fail(f"get-speed-test answered {s}: {str(test)[:200] if s != 200 else sorted(test)}")
    request = urllib.request.Request(test["url"], headers={"Authorization": f"Bearer {test['token']}"})
    started, read, sha = time.monotonic(), 0, hashlib.sha256()
    try:
        with urllib.request.urlopen(request, timeout=test["seconds"]) as r:
            while read < test["max_bytes"] and time.monotonic() - started < test["seconds"]:
                chunk = r.read(1 << 20)
                if not chunk:
                    break
                read += len(chunk)
                sha.update(chunk)
    except urllib.error.HTTPError as e:
        fail(f"the registry answered the speed test's layer with {e.code}: run e2e-admin.py, which puts it on the testbed's registry")
    seconds = max(time.monotonic() - started, 0.001)
    if read == test["max_bytes"] and not test["url"].endswith(sha.hexdigest()):
        fail("what the speed test read is not the layer its url names")
    return int(read / seconds), read, seconds


def delete_node(node_id):
    total = 0
    for query, index, es in (({"term": {"id.keyword": node_id}}, INDEX, ES), ({"ids": {"values": [node_id]}}, TELEMETRY_INDEX, TELEMETRY_ES),
                             ({"term": {"nodeId": node_id}}, HISTORY_STREAM, TELEMETRY_ES)):
        if index == INDEX:
            query = {"bool": {"filter": [{"term": {"partition.keyword": FLEET}}, query]}}
        deleted = delete_by_query(query, index, es)
        if deleted is None:
            return None
        total += deleted
    return total


def delete_admin_registration(rid):
    http("POST", f"{ES}/{INDEX}/_refresh")
    s, r = http("POST", f"{ES}/{INDEX}/_delete_by_query?refresh=true",
                {"query": {"bool": {"filter": [{"term": {"partition.keyword": PLATFORM}}, {"term": {"docType.keyword": "AdminRegistration"}}, {"term": {"id.keyword": rid}}]}}})
    return r.get("deleted", 0) if s == 200 and isinstance(r, dict) else 0 if s == 404 else None


def admin_key():
    """An administrator's own key by the admin device flow, approved with the platform's dev credential."""
    s, asked = http("POST", f"{API}/api/best/admin/auth/device", form={"client_id": "e2e-lane", "agent_label": f"{ADMIN_LABEL} {uuid.uuid4()}"})
    if s != 200:
        fail(f"the admin device endpoint answered {s}")
    registration = str(uuid.UUID(asked["device_code"].split(".", 1)[0]))
    registrations.add(registration)
    command("approve-admin-registration", "ApproveAdminRegistration", {"CorrelationId": registration, "AdminId": ADMIN, "UserCode": asked["user_code"]})
    deadline = time.time() + 30
    while time.time() < deadline:
        s, token = http("POST", f"{API}/api/best/auth/token", form={"grant_type": "urn:ietf:params:oauth:grant-type:device_code", "device_code": asked["device_code"], "client_id": "e2e-lane"})
        if s == 200:
            return token["access_token"]
        time.sleep(1)
    fail("the approved registration answered no admin key within 30 s")


def sweep():
    """The lane's nodes and admin registrations a Synchroniser restart folded back after their run tombstoned them."""
    http("POST", f"{ES}/{INDEX}/_refresh")
    s, r = http("POST", f"{ES}/{INDEX}/_search?size=500",
                {"query": {"bool": {"filter": [{"term": {"partition.keyword": PLATFORM}}, {"term": {"docType.keyword": "AdminRegistration"}},
                                               {"prefix": {"agentLabel.keyword": ADMIN_LABEL}}]}}, "_source": ["id"]})
    if s not in (200, 404):
        fail(f"could not list the leftover admin registrations: {s}")
    for hit in (r["hits"]["hits"] if s == 200 else []):
        rid = hit["_source"].get("id")
        if rid and tombstoned(f"WindletAccounting-AdminRegistering-{rid}"):
            print(f"swept {delete_admin_registration(rid)} admin registration document(s) of an e2e run")
    found = node_documents({"prefix": {"name.keyword": "e2e-"}})
    if found is None:
        fail("could not list the fleet's leftover e2e nodes")
    for node_id, _ in found:
        if tombstoned(f"WindletMarket-Hosting-{node_id}"):
            print(f"swept {delete_node(node_id)} document(s) of an e2e fleet node")


def cleanup():
    if os.environ.get("KEEP") == "1":
        print(f"KEEP=1: {NAME} left standing on the fleet")
        return
    problems = []
    found = node_documents({"term": {"name.keyword": NAME}})
    if found is None:
        problems.append("the index could not find the run's node")
    else:
        nodes.update(node_id for node_id, _ in found)
    if not drain_telemetry():
        problems.append("the telemetry's queues were not read to their end")
    if registrations:
        envelope = {"specversion": "1.0", "id": str(uuid.uuid4()), "source": "e2e-fleet", "type": "RevokeAdminKey",
                    "datacontenttype": "application/json", "dataschema": "revoke-admin-key/1.0", "data": {"CorrelationId": ADMIN, "AdminId": ADMIN}}
        try:
            s, _ = http("POST", f"{LANE}/commands", envelope, headers={"X-Api-Key": PLATFORM_KEY, "Content-Type": "application/cloudevents+json"})
        except Exception as e:
            s = type(e).__name__
        print(f"revoked {ADMIN}'s admin key: {s}")
        if s != 201:
            problems.append(f"revoke-admin-key answered {s}")
    for rid in sorted(registrations):
        try:
            s, _ = http("DELETE", f"{KURRENT}/streams/{urllib.parse.quote(f'WindletAccounting-AdminRegistering-{rid}', safe='')}", headers={"ES-HardDelete": "true"}, auth="admin:changeit")
        except Exception as e:
            s = type(e).__name__
        print(f"tombstoned WindletAccounting-AdminRegistering-<registration>: {s}")
        if s not in (204, 404, 410):
            problems.append(f"an admin registration's stream answered {s} to its tombstone")
        try:
            gone = delete_admin_registration(rid)
        except Exception:
            gone = None
        if gone is None:
            problems.append("the index did not delete an admin registration's document")
    for node_id in sorted(nodes):
        stream = f"WindletMarket-Hosting-{node_id}"
        try:
            s, _ = http("DELETE", f"{KURRENT}/streams/{urllib.parse.quote(stream, safe='')}", headers={"ES-HardDelete": "true"}, auth="admin:changeit")
        except Exception as e:
            s = type(e).__name__
        print(f"tombstoned {stream}: {s}")
        if s not in (204, 404, 410):
            problems.append(f"{stream} answered {s} to its tombstone")
        gone = delete_node(node_id)
        print(f"deleted {gone} document(s) of {NAME}")
        if gone is None:
            problems.append(f"the stores did not delete {NAME}'s documents")
    if problems:
        print("CLEANUP RED: " + "; ".join(problems))
        sys.stdout.flush()
        os._exit(1)


s, _ = http("GET", f"{API}/healthz")
if s != 200:
    fail(f"the API does not answer on {API} (start the testbed first): {s}")
require_consumer()
sweep_accounts()
sweep()
atexit.register(cleanup)

# 1. Onboarded: the 201 answers the machine's startup script once, the token in it alone; the store keeps the token's hash.
answer = command("onboard-node", "OnboardNode", {"Name": NAME})
script = ((answer or {}).get("answer") or {}).get("startup_script", "") if isinstance(answer, dict) else ""
match = re.search(r"^WINDLET_ONBOARDING_TOKEN=(\S+)$", script, re.M)
if not match or f"WINDLET_ACCOUNT={FLEET}" not in script or f"WINDLET_NODE={NAME}" not in script \
        or "/etc/windlet-node/env" not in script or not re.search(r'^curl -fsSL --retry 5 --retry-connrefused https://\S+/install\.sh -o "\$installer"$', script, re.M):
    fail("onboard-node did not answer a startup script with the token, the fleet's account and the node, that installs the node")
token = match.group(1)
nodes.update(node_id for node_id, _ in node_documents({"term": {"name.keyword": NAME}}) or [])
node = fleet_node()
if (node.get("status"), node.get("account"), node.get("holds_key"), node.get("on_market")) != ("onboarding", FLEET, False, False) or not node.get("expires_at"):
    fail(f"get-fleet-node does not show the node onboarding: {node}")
if token in str(node):
    fail("get-fleet-node shows the token")
print("ok: the node is onboarding, with its token's expiry and no key; the token is in the script alone")

# 2. The machine claims it with a key it made: a wrong token is refused naming nothing, the right one answered, and again.
key = secrets.token_hex(32)
key_hash = hashlib.sha256(key.encode()).hexdigest()
s, r = claim(secrets.token_urlsafe(16), key_hash)
if s != 401 or "INVALID_TOKEN" not in str(r):
    fail(f"a wrong token was answered {s}: {str(r)[:300]}")
print("ok: a wrong token is refused")
s, r = claim(token, key_hash)
if s != 200 or r.get("node") != NAME or r.get("account") != FLEET or key in str(r):
    fail(f"the claim answered {s}: {str(r)[:300]}")
print("ok: the claim is answered once the key opens the node")
s, _ = claim(token, key_hash)
if s != 200:
    fail(f"the same claim again answered {s}")
s, _ = claim(token, hashlib.sha256(secrets.token_hex(32).encode()).hexdigest())
if s != 401:
    fail(f"the spent token claimed the node for another key: {s}")
print("ok: the same claim is answered again, the spent token refused for another key")

# 3. Its own key opens its surface; it is onboarded, and not on the market until opened.
if readings(key) != 201:
    fail("the node's own key did not open the fleet's surface")
node = fleet_node()
if (node.get("status"), node.get("holds_key"), node.get("on_market")) != ("onboarded", True, False) or node.get("expires_at") is not None:
    fail(f"get-fleet-node does not show the node onboarded and off the market: {node}")
print("ok: the node is onboarded, keyed, reporting, and off the market")
fleet_node_state("up", "market-pm heard the node and marked it up")

# 3a. Its readings on the admin lane's stream (spec#151), as the fleet page hears them: telemetry with no id, naming the node.
heard = []
stream = subprocess.Popen(["curl", "-sN", "-H", f"X-Api-Key: {admin_key()}", "-H", "Accept: text/event-stream", "--max-time", "15", f"{LANE}/events/stream?type=NodeReadings"], stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, text=True)
threading.Thread(target=lambda: heard.extend((time.time(), line) for line in stream.stdout), daemon=True).start()
try:
    deadline = time.time() + 5
    while not any("listening" in line for _, line in heard) and time.time() < deadline:
        time.sleep(0.1)
    if not any("listening" in line for _, line in heard):
        fail("the admin lane's stream did not open for the administrator")
    told = time.time()
    if readings(key) != 201:
        fail("the node's reading was refused")
    reading = None
    deadline = time.time() + 5
    while reading is None and time.time() < deadline:
        for at, line in list(heard):
            if line.startswith("data: ") and json.loads(line[6:]).get("data", {}).get("node") == NAME:
                reading = (at, json.loads(line[6:]))
        time.sleep(0.05)
    if reading is None:
        fail("the node's reading did not arrive on the admin lane's stream within 5 s")
finally:
    stream.kill()
if reading[1].get("type") != "NodeReadings" or "id" in reading[1] or reading[1]["data"].get("driver") != "580.95" or reading[1]["data"]["devices"][0].get("name") != "NVIDIA A100 80GB PCIe":
    fail(f"the reading on the admin lane's stream is not telemetry showing what the node said: {reading[1]}")
print(f"ok: the node's reading arrived on the admin lane's stream {reading[0] - told:.2f} s after it was sent, with no id, showing its driver and device")

# 3b. A node of an earlier release still names its owner's smallest size in its readings: they are taken and the size ignored
# (spec#255), so its A100 is still sold as small and market-pm's board carries nothing of it.
for smallest in ("xlarge", "huge"):
    if readings(key, smallest=smallest) != 201:
        fail(f"readings naming the smallest size {smallest} were refused")
sells, on_board = None, None
for _ in range(30):
    s, fleet_read = http("GET", f"{LANE}/queries/get-fleet-node?node={NAME}", headers={"X-Api-Key": PLATFORM_KEY})
    sells = next((d.get("sells_as") for d in (fleet_read or {}).get("node", {}).get("sizes", [])), None) if s == 200 else None
    s, board = http("GET", f"{LANE}/queries/get-market-board", headers={"X-Api-Key": PLATFORM_KEY})
    on_board = next((n for n in (board or {}).get("nodes", []) if n.get("name") == NAME), None) if s == 200 else None
    if sells and "small" in sells and on_board is not None:
        break
    time.sleep(1)
if not sells or "small" not in sells:
    fail(f"get-fleet-node does not sell the A100 as small after readings naming xlarge as the smallest size: {sells}")
if on_board is None or any(k.startswith("smallest") for k in on_board):
    fail(f"get-market-board's node is missing or still carries a smallest size: {on_board}")
print(f"ok: readings still naming a smallest size are taken and the size ignored: the A100 sells as {', '.join(sells)}, and market-pm's board names none")

# 3c. Its link (spec#165): the speed test's layer from the registry with get-speed-test's pull, the rate in its readings, on
# get-fleet-node for the administrators.
rate, read, seconds = speed_test(key)
print(f"ok: the speed test read {read >> 20} MiB of the layer get-speed-test names in {seconds:.2f} s, {rate / 1e6:.0f} MB/s")
measured = datetime.datetime.now(datetime.timezone.utc).isoformat().replace("+00:00", "Z")
if readings(key, link={"DownloadBytesPerSecond": rate, "DownloadMeasuredAt": measured, "LinkMbps": 1000, "FreeDiskBytes": 125_000_000_000, "ImageRoomBytes": 5 << 30, "ImageBoundBytes": 25 << 30}) != 201:
    fail("readings with the node's link were refused")
if readings(key, link={"DownloadBytesPerSecond": -1}) != 400:
    fail("a rate under nothing was taken")
node = {}
for _ in range(30):
    node = fleet_node()
    if node.get("download_bytes_per_second") == rate:
        break
    time.sleep(1)
if (node.get("download_bytes_per_second"), node.get("link_mbps")) != (rate, 1000) or not node.get("download_measured_at"):
    fail(f"get-fleet-node does not show the node's link: {[(k, v) for k, v in node.items() if k.startswith(('download', 'link'))]}")
print("ok: get-fleet-node shows the node's download rate, when it was measured and its link's speed")
if node.get("image_room_bytes") != 5 << 30:
    fail(f"get-fleet-node does not show the room left for images its readings said: {node.get('image_room_bytes')}")
if (node.get("free_disk_bytes"), node.get("image_bound_bytes")) != (125_000_000_000, 25 << 30):
    fail(f"get-fleet-node does not show the free disk and the image bound its readings said: {node.get('free_disk_bytes')} {node.get('image_bound_bytes')}")
print("ok: and its free disk and image bound, kept by the telemetry")

# 3d. What the readings are answered with and draining to upgrade (spec#134): the build the platform wants (the release store's
# latest, or none when the API cannot read it) and the account's choice, manual for the fleet's; a draining node is read so on
# get-fleet-node, through the telemetry, until its readings say it takes orders again.
if readings(key) != 201:
    fail("the node's readings were refused")
if set(ANSWERED) != {"wanted_build", "upgrades", "held", "tunnel", "settings"} or ANSWERED["upgrades"] != "manual" or ANSWERED["held"] is not None \
        or not (ANSWERED["wanted_build"] is None or re.fullmatch(r"[0-9a-f]{40}", ANSWERED["wanted_build"])):
    fail(f"the readings were not answered with the wanted build, the account's choice and no hold: {ANSWERED}")
for drains in (True, False):
    if readings(key, link={"Draining": drains}) != 201:
        fail(f"readings that say Draining {drains} were refused")
    for _ in range(30):
        if fleet_node().get("draining") is drains:
            break
        time.sleep(1)
    else:
        fail(f"get-fleet-node does not show the node draining {drains}")
print(f"ok: readings answered wanted_build {ANSWERED['wanted_build']} and upgrades manual; draining read on get-fleet-node and back")

# 3e. A node whose build names neither its contract nor its build speaks contract 0, below the two the platform serves: held,
# told why in the answer and on get-fleet-node, until it reports contract 2 again; the build its installer put back is read there.
FAILED = "0" * 40
if readings(key, link={"Contract": None, "FailedBuild": FAILED}) != 201:
    fail("readings that name no contract were refused")
if not (ANSWERED.get("held") or "").count("sudo sh"):
    fail(f"readings of contract 0 were not answered with why the node is held: {ANSWERED}")
for _ in range(30):
    node = fleet_node()
    if (node.get("contract"), bool(node.get("held")), node.get("failed_build")) == (0, True, FAILED):
        break
    time.sleep(1)
else:
    fail(f"get-fleet-node does not show the node held at contract 0 with its failed build: {node.get('contract')} {node.get('held')} {node.get('failed_build')}")
if readings(key) != 201 or ANSWERED.get("held") is not None:
    fail(f"readings of contract 2 were still answered held: {ANSWERED}")
for _ in range(30):
    node = fleet_node()
    if (node.get("contract"), node.get("held"), node.get("failed_build")) == (2, None, None):
        break
    time.sleep(1)
else:
    fail(f"get-fleet-node does not show the node served at contract 2: {node.get('contract')} {node.get('held')} {node.get('failed_build')}")
print("ok: contract 0 held with why, in the answer and on get-fleet-node, with its failed build; contract 2 served again")

# 4. Opened, closed and retired from the admin lane, each answered once the store says so.
command("open-node", "OpenNode", {"Node": NAME})
if (fleet_node().get("status"), fleet_node().get("on_market")) != ("open", True):
    fail("open-node did not put the node on the market")
command("retire-node", "RetireNode", {"Node": NAME}, expect=400)
command("close-node", "CloseNode", {"Node": NAME})
if (fleet_node().get("status"), fleet_node().get("on_market")) != ("closed", False):
    fail("close-node did not take the node off the market")
command("retire-node", "RetireNode", {"Node": NAME})
node = fleet_node()
if (node.get("status"), node.get("holds_key")) != ("retired", False) or not node.get("retired_at"):
    fail(f"get-fleet-node does not show the node retired and keyless: {node}")
print("ok: opened, refused retirement while open, closed and retired")
fleet_node_state("lost", "market-pm marked the retired node lost at once, since it holds no key", seconds=15)

# 5. Retired for good: its key opens nothing, its token claims nothing, and its name is not onboarded again.
if readings(key) != 401:
    fail("the retired node's key still opens the fleet's surface")
s, _ = claim(token, key_hash)
if s != 401:
    fail(f"the retired node's claim was answered {s}")
command("onboard-node", "OnboardNode", {"Name": NAME}, expect=400)
print("ok: the retired node's key and claim open nothing, and its name is not onboarded again")

print("E2E GREEN: onboarded, claimed by its machine's own key, opened, closed and retired from the admin lane, all from the stores")
