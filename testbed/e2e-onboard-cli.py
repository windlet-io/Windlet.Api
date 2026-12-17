"""A WORKSPACE'S MEMBER BRINGS A MACHINE OF THEIR OWN ON, WITH best-cli (Windlet.Ui#172, Windlet.Ui#223), as outsiders signed in with `best login`: a member is
offered the node commands and not set-member-role (the API says who may to a client that sends it anyway); list-workspace-roles says what each role may
do; the member's agent sends onboard-node on the workspace's route and has the startup script once; the lane plays the machine, which claims the node
with the script's token and the hash of a key it made (another account's name refused); the node is open at once, listed in the workspace's get-nodes
with the member as brought_on_by, up on its own key and placed the workspace's order by market-pm, whose run the owner's get-usage counts on the node
and names the member for (Windlet.Ui#174); the member closes and retires it. Then a node the owner brought on: the member is refused it and told who may,
the owner's set-member-role makes them admin, who closes it, and taken back holds on their next call. The script's token is never printed. Seconds,
with market-pm running.
"""
import atexit
import datetime
import hashlib
import json
import os
import re
import shutil
import subprocess
import tempfile
import threading
import time
import uuid

from e2e_support import API, ES, INDEX, PLATFORM_KEY, Cleanup, delete_invitations, end_cleanup, fail, http, new_account, require_consumer, sweep

BEST = os.environ.get("WINDLET_BEST", "best")
CLAIM = f"{API}/api/best/auth/node-onboarding"
NODE = "e2e-onboard-node"
NODE_COMMANDS = {"onboard-node", "open-node", "close-node", "retire-node"}
home = tempfile.mkdtemp(prefix="windlet-e2e-best-")
credentials = os.path.join(home, "credentials.json")
cleanups = {}
workspace = None


def clean_up():
    if os.environ.get("KEEP") == "1":
        print(f"KEEP=1: {list(cleanups)} left standing; the credential file is {credentials}")
        return
    problems = []
    for cleanup in cleanups.values():
        problems += cleanup.tidy()
    if workspace:
        try:
            if delete_invitations(workspace) is None:
                problems.append("the workspace's invitations could not be deleted")
        except Exception as e:
            problems.append(f"the workspace's invitations could not be deleted: {e}")
    shutil.rmtree(home, ignore_errors=True)
    if os.path.exists(home):
        problems.append("the run's credential file still stands")
    end_cleanup("a member onboarding a machine", problems)


atexit.register(clean_up)


def eventually(what, probe, seconds=30):
    deadline = time.time() + seconds
    while True:
        value = probe()
        if value:
            return value
        if time.time() > deadline:
            fail(f"{what} did not hold within {seconds}s")
        time.sleep(0.5)


def platform(tenant, schema, kind, data):
    """What stands in for the person's browser, and for what opens an account."""
    envelope = {"specversion": "1.0", "id": str(uuid.uuid4()), "source": "e2e-onboard-cli", "type": kind,
                "datacontenttype": "application/json", "dataschema": f"{schema}/1.0", "data": data}
    s, r = http("POST", f"{API}/api/best/tenants/{tenant}/commands", envelope, headers={"X-Api-Key": PLATFORM_KEY, "Content-Type": "application/cloudevents+json"})
    if s != 201:
        fail(f"{schema} answered {s}: {str(r)[:300]}")
    return r


def best(*args, tenant=None, stdin=None):
    command = [BEST, "--json", *(["--tenant", tenant] if tenant else []), *args]
    p = subprocess.run(command, input=stdin, capture_output=True, text=True, encoding="utf-8", timeout=120, env={**os.environ, "BEST_MCP_CREDENTIALS_FILE": credentials})
    return p.returncode, p.stdout, p.stderr


def holds(args, tenant=None):
    code, out, err = best(*args, tenant=tenant)
    if code != 0:
        fail(f"best {args[0]} {args[2] if len(args) > 2 else ''} exited {code}: {err.strip()[:400]}")
    return json.loads(out) if out.strip() else None


def ask(person, query, tenant=None, **params):
    return holds(["query", person, query, *[x for k, v in params.items() for x in ("--param", f"{k}={v}")]], tenant)


def send(person, schema, data, tenant=None):
    return holds(["send", person, schema, "--data", json.dumps(data), "--yes"], tenant)


def hidden(text):
    """A wrongly answered onboard-node carries the script's token: never on a failure's line either."""
    return re.sub(r"WINDLET_NODE_MEMBER_ONBOARDING_TOKEN=\S+", "WINDLET_NODE_MEMBER_ONBOARDING_TOKEN=<hidden>", text)


def refused(person, schema, data, tenant, words):
    code, out, err = best("send", person, schema, "--data", json.dumps(data), "--yes", tenant=tenant)
    if code == 0 or not all(w in out + err for w in words):
        fail(f"{schema} by {person} should be refused saying {words}, and exited {code}: {hidden(out + err).strip()[:400]}")


def told_who_may(person, schema, kind, data, words):
    """What the API says to a client that sends it anyway: best-cli stops at the catalogue, which leaves the command out, before the API is reached."""
    p = subprocess.run([BEST, "credential", person], capture_output=True, text=True, timeout=30, env={**os.environ, "BEST_MCP_CREDENTIALS_FILE": credentials})
    envelope = {"specversion": "1.0", "id": str(uuid.uuid4()), "source": "e2e-onboard-cli", "type": kind,
                "datacontenttype": "application/json", "dataschema": f"{schema}/1.0", "data": data}
    s, r = http("POST", f"{API}/api/best/tenants/{workspace}/commands", envelope, headers={"X-Api-Key": p.stdout.strip(), "Content-Type": "application/cloudevents+json"})
    if s != 403 or not all(w in str(r) for w in words):
        fail(f"{schema} by {person} should be a 403 saying {words}, and answered {s}: {hidden(str(r))[:400]}")


def catalogue(person, tenant):
    return {c["schema"] for c in holds(["commands", person], tenant)}


def sign_in(connection, tenant, email):
    cleanups[tenant] = Cleanup(tenant, walk=False)
    platform(tenant, "onboard-individual", "OnboardIndividual", {"UserId": tenant, "Email": email})
    eventually(f"{tenant} opened", lambda: http("GET", f"{API}/api/best/tenants/{tenant}/queries/get-account", headers={"X-Api-Key": PLATFORM_KEY})[0] == 200)
    s, asked = http("POST", f"{API}/api/best/auth/device", form={"client_id": "best-cli", "connection": connection, "agent_label": f"{tenant} onboard lane"})
    if s != 200:
        fail(f"the device endpoint answered {s}: {str(asked)[:300]}")
    registration = str(uuid.UUID(asked["device_code"].split(".", 1)[0]))
    cleanups[tenant].registration(registration)
    platform(tenant, "approve-registration", "ApproveRegistration", {"CorrelationId": registration, "TenantId": tenant, "UserCode": asked["user_code"]})
    code, out, err = best("login", connection, "--manifest", API, "--device-code", "-", stdin=asked["device_code"])
    if code != 0:
        fail(f"best login {connection} exited {code}: {err.strip()[:400]}")


def fact(kind, order, data=None):
    return {"specversion": "1.0", "id": str(uuid.uuid4()), "source": f"windlet-node/{NODE}", "type": kind,
            "time": datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"), "datacontenttype": "application/json",
            "correlationid": order, "data": {"job": order, "order": order, **(data or {})}}


s, _ = http("GET", f"{API}/healthz")
if s != 200:
    fail(f"the API does not answer on {API} (start the testbed first): {s}")
require_consumer()
sweep()

started = datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
OWNER, OWNER_EMAIL = new_account()
MARIA, MARIA_EMAIL = new_account()
sign_in("e2e-owner", OWNER, OWNER_EMAIL)
sign_in("e2e-maria", MARIA, MARIA_EMAIL)
workspace = send("e2e-owner", "create-workspace", {"TenantId": OWNER, "Name": "Acme Robotics"})["correlationId"]
cleanups[workspace] = Cleanup(workspace, walk=False)
cleanups[workspace].stream(f"WindletAccounting-Collaborating-{workspace}")
send("e2e-owner", "invite-member", {"TenantId": workspace, "Email": MARIA_EMAIL}, tenant=workspace)
invitation = ask("e2e-maria", "list-invitations")["invitations"][0]["invitation_id"]
send("e2e-maria", "accept-invitation", {"TenantId": MARIA, "InvitationId": invitation})
eventually("the member in", lambda: ask("e2e-maria", "get-account", tenant=workspace)["role"] == "member")

# 1. A member is offered the node commands, not set-member-role, and the refusal of that one says who may.
offered = catalogue("e2e-maria", workspace)
if not NODE_COMMANDS <= offered or "set-member-role" in offered:
    fail(f"a member's catalogue is not a member's: node commands {sorted(NODE_COMMANDS & offered)}, set-member-role {'set-member-role' in offered}")
told_who_may("e2e-maria", "set-member-role", "SetMemberRole", {"TenantId": workspace, "MemberId": MARIA, "RoleId": "admin"}, ["owner"])
print("ok: a member is offered onboard-node, open-node, close-node and retire-node, and not set-member-role, which the API says is the owner's")

# 2. What each role may do, generated.
roles = {r["id"]: r for r in ask("e2e-maria", "list-workspace-roles", tenant=workspace)["roles"]}
if set(roles["admin"]["commands"]) != NODE_COMMANDS or set(roles["member"]["commands"]) != NODE_COMMANDS or set(roles["owner"]["may_set"]) != {"admin", "member"} \
        or {p["key"] for p in roles["member"]["permissions"]} != {"NodesBringOn"} or {p["key"] for p in roles["admin"]["permissions"]} != {"NodesBringOn", "NodesManage"}:
    fail(f"list-workspace-roles is not what the gates enforce: {json.dumps(roles)[:600]}")
refused("e2e-owner", "set-member-role", {"TenantId": workspace, "MemberId": OWNER, "RoleId": "member"}, workspace, ["own role"])
print("ok: list-workspace-roles says a member brings their own machines on and an admin manages every one")

# 3. The member's agent sends it on the workspace's route; the script comes once and names the workspace.
answer = send("e2e-maria", "onboard-node", {"TenantId": workspace, "Name": NODE}, tenant=workspace)["answer"]
script = answer["startup_script"]
token = re.search(r"WINDLET_NODE_MEMBER_ONBOARDING_TOKEN=(\S+)", script).group(1)
if f"WINDLET_NODE_MEMBER_ACCOUNT={workspace}" not in script or f"WINDLET_NODE_MEMBER_NODE={NODE}" not in script:
    fail("the startup script does not name the workspace and the node")
listed = eventually("the node onboarding", lambda: next((n for n in ask("e2e-owner", "get-nodes", tenant=workspace)["nodes"] if n["name"] == NODE), None))
if listed["status"] != "onboarding" or token in json.dumps(listed):
    fail(f"the node waiting reads {listed['status']}, or its token is on the read")
if listed.get("brought_on_by") != MARIA:
    fail(f"get-nodes does not say the member brought it on: {listed.get('brought_on_by')}")
print("ok: the member's agent had the startup script once, naming the workspace, and the node waits on get-nodes, brought on by them")

# 4. The machine, played here: its key is its own, and the token claims on this account alone.
node_key = uuid.uuid4().hex + uuid.uuid4().hex
key_hash = hashlib.sha256(node_key.encode()).hexdigest()
s, _ = http("POST", CLAIM, {"account": OWNER, "node": NODE, "token": token, "key_hash": key_hash})
if s != 401:
    fail(f"the token on another account answered {s}")
s, r = http("POST", CLAIM, {"account": workspace, "node": NODE, "token": token, "key_hash": key_hash})
if s != 200:
    fail(f"the claim answered {s}: {str(r)[:300]}")
eventually("the node open with no further command", lambda: ask("e2e-maria", "get-node", tenant=workspace, node=NODE)["node"]["status"] == "open")
print("ok: the machine claimed the node with its own key, and it is open with no further command")


def node_doc():
    http("POST", f"{ES}/{INDEX}/_refresh")
    s, r = http("POST", f"{ES}/{INDEX}/_search?size=1", {"query": {"bool": {"filter": [
        {"term": {"partition.keyword": workspace}}, {"term": {"docType.keyword": "Node"}}, {"term": {"name.keyword": NODE}}]}}})
    hits = r["hits"]["hits"] if s == 200 else []
    return hits[0]["_source"] if hits else None


def by_node(schema, kind, payload):
    envelope = {"specversion": "1.0", "id": str(uuid.uuid4()), "source": f"windlet-node/{NODE}", "type": kind,
                "datacontenttype": "application/json", "dataschema": f"{schema}/1.0", "data": {"TenantId": workspace, "Node": NODE, **payload}}
    s, r = http("POST", f"{API}/api/best/tenants/{workspace}/commands", envelope, headers={"X-Api-Key": node_key, "Content-Type": "application/cloudevents+json"})
    if s != 201:
        fail(f"{schema} by the node answered {s}: {str(r)[:300]}")


device = {"id": "GPU-e2e-0", "vendor": "nvidia", "name": "NVIDIA A100 80GB PCIe", "memory": {"total_bytes": 80 << 30, "free_bytes": 80 << 30},
          "compute": [{"api": "cuda", "version": "13.0"}], "slicing": "none", "isolation": "user-namespace", "availability": {"state": "free"}}
readings = {"Driver": "580.95", "Contract": 2, "Devices": [device], "HostMemoryBytes": 200 << 30, "FreeDiskBytes": 500 << 30}


def node_up():
    by_node("report-readings", "ReportReadings", readings)
    time.sleep(1)
    return (d := node_doc()) and d.get("state") == "up"


# 5. It takes the workspace's order.
eventually("the node up on its own key (is market-pm running?)", node_up, seconds=45)
stop_reporting = threading.Event()


def keep_reporting():
    while not stop_reporting.wait(5):
        by_node("report-readings", "ReportReadings", readings)


threading.Thread(target=keep_reporting, daemon=True).start()
atexit.register(stop_reporting.set)
order = str(uuid.uuid4())
send("e2e-maria", "run-job", {"CorrelationId": order, "TenantId": workspace, "Model": "NVIDIA A100 80GB PCIe", "Image": "busybox:1.36", "DeadlineSeconds": 600}, tenant=workspace)
eventually("market-pm placing the order on the node", lambda: http("GET", f"{API}/api/best/tenants/{workspace}/queries/get-job-inputs?order={order}", headers={"X-Api-Key": node_key})[0] == 200, seconds=45)
by_node("report-facts", "ReportFacts", {"Facts": [fact("JobStarted", order, {"peer": NODE, "device": "gpu-0"})]})


def phase():
    return next((o.get("phase") for o in ask("e2e-maria", "get-orders", tenant=workspace)["orders"] if o["order"] == order), None)


eventually("the job running", lambda: phase() == "running")
print("ok: market-pm placed the workspace's order on the node it onboarded")

# 6. Off the market only once it is closed; then gone, and the role taken back holds.
refused("e2e-maria", "retire-node", {"TenantId": workspace, "Node": NODE}, workspace, ["close-node"])
time.sleep(1.2)
by_node("report-facts", "ReportFacts", {"Facts": [fact("JobFinished", order, {"peer": NODE, "exit_code": 0})]})
eventually("the job ended", lambda: phase() == "ended")
usage = ask("e2e-owner", "get-usage", tenant=workspace, **{"from": started})
lab = next((n for n in usage.get("nodes") or [] if n["node"] == NODE), None)
maria = next((m for m in usage.get("members") or [] if m["member_id"] == MARIA), None)
if lab is None or lab["seconds"] <= 0 or not any(g["seconds"] > 0 and g["busy_share"] is not None and 0 < g["busy_share"] <= 1 for g in lab["gpus"]):
    fail(f"get-usage's team view does not count the job on {NODE}: {json.dumps(usage.get('nodes'))[:400]}")
if maria is None or (maria["email"], maria["kind"], maria["jobs"]) != (MARIA_EMAIL, "agent", 1):
    fail(f"get-usage's members do not name the member who ran it: {json.dumps(usage.get('members'))[:400]}")
print("ok: the owner's get-usage names the node, its card's run time and busy share, and the member who ran the job (Windlet.Ui#174)")
send("e2e-maria", "close-node", {"TenantId": workspace, "Node": NODE}, tenant=workspace)
eventually("the node closed", lambda: ask("e2e-maria", "get-node", tenant=workspace, node=NODE)["node"]["status"] == "closed")
stop_reporting.set()
eventually("retired", lambda: best("send", "e2e-maria", "retire-node", "--data", json.dumps({"TenantId": workspace, "Node": NODE}), "--yes", tenant=workspace)[0] == 0)
eventually("the node retired", lambda: ask("e2e-owner", "get-node", tenant=workspace, node=NODE)["node"]["status"] == "retired")
print("ok: the member closed the machine they brought on and retired it")

# 6. A node the owner brought on: the member is refused it and told who may; made admin, they close it; taken back, it holds on their next call.
OTHER = "e2e-onboard-other"
owners = re.search(r"WINDLET_NODE_MEMBER_ONBOARDING_TOKEN=(\S+)", send("e2e-owner", "onboard-node", {"TenantId": workspace, "Name": OTHER}, tenant=workspace)["answer"]["startup_script"]).group(1)
told_who_may("e2e-maria", "onboard-node", "OnboardNode", {"TenantId": workspace, "Name": OTHER}, ["someone else", "another Name"])
s, r = http("POST", CLAIM, {"account": workspace, "node": OTHER, "token": owners, "key_hash": hashlib.sha256(uuid.uuid4().hex.encode()).hexdigest()})
if s != 200:
    fail(f"the owner's script no longer claims after the member's refused onboard-node: {s} {str(r)[:300]}")
eventually("the owner's node open", lambda: ask("e2e-owner", "get-node", tenant=workspace, node=OTHER)["node"]["status"] == "open")
told_who_may("e2e-maria", "close-node", "CloseNode", {"TenantId": workspace, "Node": OTHER}, ["someone else", "owner or admin", "list-workspace-members"])
print("ok: a member is refused the owner's node, in words that say who may, and cannot take its startup script")
send("e2e-owner", "set-member-role", {"TenantId": workspace, "MemberId": MARIA, "RoleId": "admin"}, tenant=workspace)
eventually("the member an admin", lambda: ask("e2e-maria", "get-account", tenant=workspace)["role"] == "admin")
send("e2e-maria", "close-node", {"TenantId": workspace, "Node": OTHER}, tenant=workspace)
eventually("the owner's node closed", lambda: ask("e2e-owner", "get-node", tenant=workspace, node=OTHER)["node"]["status"] == "closed")
send("e2e-owner", "set-member-role", {"TenantId": workspace, "MemberId": MARIA, "RoleId": "member"}, tenant=workspace)
eventually("the admin a member again", lambda: ask("e2e-maria", "get-account", tenant=workspace)["role"] == "member")
told_who_may("e2e-maria", "retire-node", "RetireNode", {"TenantId": workspace, "Node": OTHER}, ["someone else"])
send("e2e-owner", "retire-node", {"TenantId": workspace, "Node": OTHER}, tenant=workspace)
eventually("the owner's node retired", lambda: ask("e2e-owner", "get-node", tenant=workspace, node=OTHER)["node"]["status"] == "retired")
print("ok: made admin, the member closed the owner's node; taken back, the role holds on their next call")
print("E2E ONBOARD CLI GREEN")
