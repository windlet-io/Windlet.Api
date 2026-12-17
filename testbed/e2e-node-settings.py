"""NODE SETTINGS (Windlet.Ui#154): through the API, Windlet.Market, Windlet.Synchroniser and Windlet.Telemetry.

An account's agent changes a setting of its own node with no edit on the machine, the node played by the lane:
1. A node saying nothing of its settings reads takes_settings false, and set-node-setting says how to upgrade it.
2. Once the node says what it runs on, get-node-settings lists all eighteen in their five groups, with value and no set.
3. The account's agent, never a person, sets the image bound. The node's readings are answered with it, as its env file would hold it.
4. The same value again appends nothing: the node's stream holds exactly one NodeSettingSetV1.
5. The node says it runs on the new value: value and set agree. Refused and waiting are read as the node said them.
6. A null puts it back: the answer no longer names it, and the stream holds the second event.
7. A value past its bounds, a pinned setting and an unknown name are refused in words, naming the field.
8. The node speaks contract 3, windlet-node member's (Windlet.Ui#284): it is answered by its own names, read by them, refused naming them,
   held from nothing and wanted the build windlet-node's latest release names, never Windlet.Node's.

Free, a few seconds.

    python Windlet.Api/testbed/e2e-node-settings.py

THE RULE: the run cleans up after itself, whatever happens (atexit): the account, its node and their streams (`e2e_support.Cleanup`).
"""
import atexit
import hashlib
import json
import re
import time
import urllib.parse
import uuid

from e2e_support import API, ATOM, ES, INDEX, KURRENT, MARKET_QUEUE, QUEUE, RABBIT, Cleanup, fail, http, new_account, require_consumer

GIB = 1 << 30
GROUPS = ["Network", "Images", "Job resources", "Sharing with your own use", "Reporting and updates"]
ENV = "WINDLET_IMAGE_BOUND"
SETTING = "image_bound_bytes"
NAME = "lab-settings"
last_ms = 0


def stamp():
    global last_ms
    last_ms = max(int(time.time() * 1000), last_ms + 1)
    return time.strftime("%Y-%m-%dT%H:%M:%S", time.gmtime(last_ms // 1000)) + f".{last_ms % 1000:03d}Z"


def publish(kind, schema, data, source, queue):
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


def send(schema, kind, data, key):
    envelope = {"specversion": "1.0", "id": str(uuid.uuid4()), "source": "e2e-node-settings", "type": kind,
                "datacontenttype": "application/json", "dataschema": f"{schema}/1.0", "data": data}
    return http("POST", f"{API}/api/best/tenants/{tenant}/commands", envelope, headers={"X-Api-Key": key, "Content-Type": "application/cloudevents+json"})


def set_it(name, value):
    return send("set-node-setting", "SetNodeSetting", {"TenantId": tenant, "Node": NAME, "Name": name, "Value": value}, agent)


def report(settings, contract=2):
    data = {"TenantId": tenant, "Node": NAME, "Driver": "580.95", "Contract": contract, "Devices": []}
    if settings is not None:
        data["Settings"] = settings
    s, r = send("report-readings", "ReportReadings", data, node_key)
    if s != 201:
        fail(f"report-readings answered {s}: {str(r)[:400]}")
    return r["answer"]


def said(values=None, pinned=None, refused=None, waiting=False):
    return {"Values": values or {}, "Pinned": pinned or [], "Refused": refused or [], "Waiting": waiting}


def settings():
    s, r = http("GET", f"{API}/api/best/tenants/{tenant}/queries/get-node-settings?node={NAME}", headers={"X-Api-Key": agent})
    if s != 200:
        fail(f"get-node-settings answered {s}: {str(r)[:300]}")
    return r


def one(answer, name):
    return next(x for x in answer["settings"] if x["name"] == name)


def refused(what, answer, *words):
    s, r = answer
    text = json.dumps(r)
    if s != 400 or any(word not in text for word in words):
        fail(f"{what}: answered {s}, wanting 400 naming {words}: {text[:400]}")


def events_on_stream():
    s, page = http("GET", f"{KURRENT}/streams/{urllib.parse.quote('WindletMarket-Hosting-' + node_id, safe='')}/head/backward/50?embed=content", headers=ATOM, auth="admin:changeit")
    if s != 200:
        fail(f"the node's stream answered {s}")
    return [e.get("summary") or e.get("title") for e in page["entries"]]


def settings_on_stream():
    return sum(1 for e in events_on_stream() if "NodeSettingSet" in (e or ""))


require_consumer()
tenant, email = new_account()
atexit.register(Cleanup(tenant).run)
agent = uuid.uuid4().hex + uuid.uuid4().hex
agent_hash = hashlib.sha256(agent.encode()).hexdigest()
publish("OnboardIndividual", "onboard-individual/1.0", {"UserId": tenant, "Email": email}, "accounting", QUEUE)
publish("GenerateApiKey", "generate-api-key/1.0", {"TenantId": tenant, "Hash": agent_hash}, "accounting", QUEUE)
eventually("the account keyed", lambda: (s := http("GET", f"{ES}/{INDEX}/_doc/{urllib.parse.quote(tenant + ':' + tenant, safe='')}"))[0] == 200
           and agent_hash in (s[1]["_source"].get("keyHashes") or []))
node_key = uuid.uuid4().hex + uuid.uuid4().hex
node_hash = hashlib.sha256(node_key.encode()).hexdigest()
publish("RegisterNode", "register-node/1.0", {"TenantId": tenant, "Name": NAME, "KeyHash": node_hash}, "market", MARKET_QUEUE)
node_id = eventually("the node keyed", lambda: (d := search(tenant, {"term": {"docType.keyword": "Node"}}, {"term": {"name.keyword": NAME}})) and d.get("keyHash") == node_hash and d["id"])

report(None)
eventually("the node's silence on its settings read", lambda: settings()["takes_settings"] is False and http("GET", f"{API}/api/best/tenants/{tenant}/queries/get-node?node={NAME}", headers={"X-Api-Key": agent})[1]["node"]["observed_at"] is not None)
refused("a build that takes none", set_it(SETTING, 40 * GIB), "takes no settings", "install command")
print("1. a node saying nothing takes none, and the command says how to upgrade it", flush=True)

answer = report(said({ENV: 8 * GIB, "WINDLET_CPUS": 4}))
if answer.get("settings") != {}:
    fail(f"nothing set answers an empty object, got {answer.get('settings')}")
listed = eventually("the node's settings read", lambda: (a := settings())["takes_settings"] and one(a, SETTING)["value"] == 8 * GIB and a)
if len(listed["settings"]) != 18 or listed["groups"] != GROUPS or {x["group"] for x in listed["settings"]} != set(GROUPS):
    fail(f"wanted eighteen settings in the five groups: {len(listed['settings'])}, {listed['groups']}")
if one(listed, SETTING)["set"] is not None:
    fail("nothing is set yet")
print("2. eighteen settings in five groups, with what the node runs on", flush=True)

s, r = set_it(SETTING, 40 * GIB)
if s != 201:
    fail(f"set-node-setting answered {s}: {str(r)[:400]}")
told = eventually("the node's readings answered with the setting", lambda: report(said({ENV: 8 * GIB}))["settings"].get(ENV))
if told != str(40 * GIB):
    fail(f"the node is told {told!r}")
print("3. the agent set it, and the node's readings are answered with it as its env file would hold it", flush=True)

s, r = set_it(SETTING, 40 * GIB)
if s != 201:
    fail(f"the same value again answered {s}: {str(r)[:400]}")
eventually("one event on the node's stream", lambda: settings_on_stream() == 1)
time.sleep(2)
if settings_on_stream() != 1:
    fail(f"the same value again appended an event: {events_on_stream()}")
print("4. the same value again appends nothing", flush=True)

report(said({ENV: 40 * GIB}, refused=[{"Name": "WINDLET_CPUS", "Why": "this host has 4 cores"}], waiting=True))
now = eventually("what the node runs on read", lambda: (a := settings())["waiting"] and one(a, SETTING)["value"] == 40 * GIB and a)
if one(now, SETTING)["set"] != 40 * GIB or one(now, "cpus")["refused"] != "this host has 4 cores":
    fail(f"value and set, or refused: {json.dumps(one(now, SETTING))[:300]}")
print("5. value and set agree, and refused and waiting read as the node said them", flush=True)

s, r = set_it(SETTING, None)
if s != 201:
    fail(f"a null answered {s}: {str(r)[:400]}")
eventually("the node told nothing is set", lambda: report(said({ENV: 8 * GIB})).get("settings") == {})
eventually("two events on the node's stream", lambda: settings_on_stream() == 2)
print("6. a null puts it back, and the node is told", flush=True)

refused("past its bounds", set_it("cpus", 0), "Value", "cpus")
report(said({ENV: 8 * GIB}, pinned=["WINDLET_JOB_NETWORK"]))
eventually("pinned read", lambda: one(settings(), "job_network")["pinned"])
refused("pinned", set_it("job_network", 1), "WINDLET_PINNED")
refused("no such setting", set_it("registries", 1), "Name")
print("7. past its bounds, pinned and unknown are refused in words", flush=True)

s, r = set_it("cpus", 8)
if s != 201:
    fail(f"set-node-setting cpus answered {s}: {str(r)[:400]}")
member = eventually("a member answered by its own names", lambda: (a := report(said({"WINDLET_NODE_MEMBER_CPUS": 4}, pinned=["WINDLET_NODE_MEMBER_DISK_FLOOR"]), 3))["settings"].get("WINDLET_NODE_MEMBER_CPUS") and a)
if member["settings"] != {"WINDLET_NODE_MEMBER_CPUS": "8"} or not re.fullmatch(r"[0-9a-f]{40}", member.get("wanted_build") or "") or member.get("held") is not None:
    fail(f"a member is answered its names alone, wanted windlet-node's latest build, not Windlet.Node's, and held from nothing: {json.dumps(member)[:400]}")
read = eventually("a member's settings read", lambda: (a := settings()) and one(a, "cpus")["value"] == 4 and one(a, "disk_floor_bytes")["pinned"] and a)
if one(read, SETTING)["value"] is not None:
    fail("a contract 2 name is not a member's")
refused("pinned on a member", set_it("disk_floor_bytes", GIB), "WINDLET_NODE_MEMBER_DISK_FLOOR", "WINDLET_NODE_MEMBER_PINNED")
eventually("get-node says contract 3, served", lambda: (n := http("GET", f"{API}/api/best/tenants/{tenant}/queries/get-node?node={NAME}", headers={"X-Api-Key": agent})[1]["node"]).get("contract") == 3 and n.get("held") is None)
print("8. a member of contract 3 is answered, read and refused by its own names, served and wanted windlet-node's latest build", flush=True)

print("E2E NODE SETTINGS GREEN", flush=True)
