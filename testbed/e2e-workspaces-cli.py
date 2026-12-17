"""A WORKSPACE WITH best-cli, AS THREE OUTSIDERS: Windlet.Api on the testbed over Accounting, the Market, the Synchroniser and market-pm.

Three throwaway people, each signed in with `best login` by the device flow. One opens a workspace from their own account, reading
what to do from the catalogue and the recipes. They invite another by email, whom a stranger cannot stand in for; the invitation and the join are told as WorkspaceChanged on the invited
person's own stream and the workspace's, read with `best events`. The member pushes an
image to the workspace's namespace with Docker, uploads data to its storage and orders a job from them, on the workspace's bill, named
as who ordered it, with nothing of it on the member's own account. A member is neither offered nor let do what is the owner's. The owner
hands it over and takes it back, is refused closing it while the order runs, removes the member, whose stream ends and whose key opens
it no more, and closes it.

Everything a person does goes through `best`, or Docker as `get-registry` says. What stands in for what no outsider does: the platform's dev
credential opens each account and approves its sign-in for the person (a browser, on windlet.io), the node is played by this lane with
its own key, and it is registered on the bus because `register-node` is a signed-in person's. Free, a minute or two.

    python Windlet.Api/testbed/e2e-workspaces-cli.py           (KEEP=1 leaves it all standing)

`WINDLET_BEST` names the best-cli to run, by default `best` on the PATH: it must know `--tenant` and `credential`.

THE RULE: the run cleans up after itself, whatever happens (atexit, `e2e_support.Cleanup`, the invitations by their workspace, the
workspace's objects and images, the run's Docker logins and its credential file).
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

from e2e_storage_support import ensure_bucket, raw, sweep_prefix
from e2e_support import (API, ES, INDEX, MARKET_QUEUE, PLATFORM, PLATFORM_KEY, RABBIT, REGISTRY, Cleanup, Docker, delete_invitations, end_cleanup, fail, http,
                         new_account, remove_repositories, require_consumer, sweep)

BEST = os.environ.get("WINDLET_BEST", "best")
IMAGE_SOURCE = "busybox:1.36"
home = tempfile.mkdtemp(prefix="windlet-e2e-best-")
credentials = os.path.join(home, "credentials.json")
docker = Docker()
cleanups = {}
workspace = None
last_ms = 0


def clean_up():
    if os.environ.get("KEEP") == "1":
        print(f"KEEP=1: {list(cleanups)} left standing; the credential file is {credentials}")
        return
    problems = []
    for tenant, cleanup in cleanups.items():
        problems += cleanup.tidy()
    if workspace:
        try:
            if delete_invitations(workspace) is None:
                problems.append("the workspace's invitations could not be deleted")
        except Exception as e:
            problems.append(f"the workspace's invitations could not be deleted: {e}")
        problem = sweep_prefix(workspace)
        if problem:
            problems.append(problem)
        try:
            problem = remove_repositories(workspace)
        except Exception as e:
            problem = str(e)
        if problem:
            problems.append(f"the registry's cleanup failed: {problem}")
    problems += docker.forget()
    shutil.rmtree(home, ignore_errors=True)
    if os.path.exists(home):
        problems.append("the run's credential file still stands")
    end_cleanup("a workspace's people", problems)


atexit.register(clean_up)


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
    envelope = {"specversion": "1.0", "id": str(uuid.uuid4()), "source": "e2e-workspaces-cli", "type": kind,
                "datacontenttype": "application/json", "dataschema": f"{schema}/1.0", "data": data}
    s, r = http("POST", f"{API}/api/best/tenants/{tenant}/commands", envelope, headers={"X-Api-Key": PLATFORM_KEY, "Content-Type": "application/cloudevents+json"})
    if s != 201:
        fail(f"{schema} answered {s}: {str(r)[:300]}")
    return r


def best(*args, tenant=None, stdin=None):
    """`best` as a person runs it, on the run's own credential file: its exit code, what it printed, what it said on stderr."""
    command = [BEST, "--json", *(["--tenant", tenant] if tenant else []), *args]
    p = subprocess.run(command, input=stdin, capture_output=True, text=True, encoding="utf-8", timeout=120,
                       env={**os.environ, "BEST_MCP_CREDENTIALS_FILE": credentials})
    return p.returncode, p.stdout, p.stderr


def holds(args, tenant=None):
    code, out, err = best(*args, tenant=tenant)
    if code != 0:
        fail(f"best {' '.join(args)}{f' on {tenant}' if tenant else ''} exited {code}: {err.strip()[:400]}")
    return json.loads(out) if out.strip() else None


def ask(person, query, tenant=None, **params):
    return holds(["query", person, query, *[x for k, v in params.items() for x in ("--param", f"{k}={v}")]], tenant)


def send(person, schema, data, tenant=None):
    """--yes is a script's answer to the confirmation a high-impact command asks of a person."""
    return holds(["send", person, schema, "--data", json.dumps(data), "--yes"], tenant)


def refused(person, schema, data, tenant, words):
    code, out, err = best("send", person, schema, "--data", json.dumps(data), "--yes", tenant=tenant)
    if code == 0 or not all(w in out + err for w in words):
        fail(f"{schema} by {person} should be refused saying {words}, and exited {code}: {(out + err).strip()[:400]}")


def catalogue(person, tenant):
    return {c["schema"] for c in holds(["commands", person], tenant)}


def recipes(person, tenant=None):
    return {w["id"].rsplit(".", 1)[-1] for w in holds(["workflows", person], tenant)["workflows"]}


def sign_in(connection, tenant, email):
    """A first sign-in, then `best login` redeeming the device flow the person approved in their browser."""
    cleanup = Cleanup(tenant, walk=False)
    cleanups[tenant] = cleanup
    platform(tenant, "onboard-individual", "OnboardIndividual", {"UserId": tenant, "Email": email})
    eventually(f"{tenant} opened", lambda: http("GET", f"{API}/api/best/tenants/{tenant}/queries/get-account", headers={"X-Api-Key": PLATFORM_KEY})[0] == 200)
    s, asked = http("POST", f"{API}/api/best/auth/device", form={"client_id": "best-cli", "connection": connection, "agent_label": f"{tenant} workspaces lane"})
    if s != 200:
        fail(f"the device endpoint answered {s}: {str(asked)[:300]}")
    registration = str(uuid.UUID(asked["device_code"].split(".", 1)[0]))
    cleanup.registration(registration)
    platform(tenant, "approve-registration", "ApproveRegistration", {"CorrelationId": registration, "TenantId": tenant, "UserCode": asked["user_code"]})
    code, out, err = best("login", connection, "--manifest", API, "--device-code", "-", stdin=asked["device_code"])
    if code != 0:
        fail(f"best login {connection} exited {code}: {err.strip()[:400]}")
    if ask(connection, "get-account").get("kind") != "individual":
        fail(f"{connection} did not land on their own account")
    print(f"ok: {connection} signed in with best login on their own account")


def saved_key(connection):
    """The key, as get-registry says to take it: `best credential`, for Docker's password through stdin."""
    p = subprocess.run([BEST, "credential", connection], capture_output=True, text=True, timeout=30, env={**os.environ, "BEST_MCP_CREDENTIALS_FILE": credentials})
    if p.returncode != 0 or not p.stdout.strip():
        fail(f"best credential {connection} exited {p.returncode}: {p.stderr[:200]}")
    return p.stdout.strip()


def fact(kind, order, node, data=None):
    return {"specversion": "1.0", "id": str(uuid.uuid4()), "source": f"windlet-node/{node}", "type": kind,
            "time": datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"), "datacontenttype": "application/json",
            "correlationid": order, "data": {"job": order, "order": order, **(data or {})}}


s, _ = http("GET", f"{API}/healthz")
if s != 200:
    fail(f"the API does not answer on {API} (start the testbed first): {s}")
if "--tenant" not in subprocess.run([BEST, "query", "--help"], capture_output=True, text=True).stdout:
    fail(f"{BEST} does not know --tenant: install a newer best-cli, or name one with WINDLET_BEST")
require_consumer()
sweep()
ensure_bucket()

OWNER, OWNER_EMAIL = new_account()
MARIA, MARIA_EMAIL = new_account()
STRANGER, STRANGER_EMAIL = new_account()
sign_in("e2e-owner", OWNER, OWNER_EMAIL)
sign_in("e2e-maria", MARIA, MARIA_EMAIL)
sign_in("e2e-stranger", STRANGER, STRANGER_EMAIL)

# 1. Opened by a name alone, from the person's own account, as its recipe says.
if "open-a-workspace" not in recipes("e2e-owner"):
    fail("the person's own account does not offer the open-a-workspace recipe")
if "create-workspace" not in catalogue("e2e-owner", None) or "invite-member" in catalogue("e2e-owner", None):
    fail("the person's own account's catalogue is not a person's")
workspace = send("e2e-owner", "create-workspace", {"TenantId": OWNER, "Name": "Acme Robotics"})["correlationId"]
cleanups[workspace] = Cleanup(workspace, walk=False)
cleanups[workspace].stream(f"WindletAccounting-Collaborating-{workspace}")
print(f"ok: workspace {workspace} opened by name")
mine = ask("e2e-owner", "list-workspaces")
if [(w["workspace_id"], w["name"], w["role"]) for w in mine["workspaces"]] != [(workspace, "Acme Robotics", "owner")] or mine["personal"]["tenant_id"] != OWNER:
    fail(f"list-workspaces reads {mine}")
its = ask("e2e-owner", "get-account", tenant=workspace)
if (its["kind"], its["name"], its["role"], its["owner_id"]) != ("workspace", "Acme Robotics", "owner", OWNER):
    fail(f"get-account on the workspace reads {its}")
if ask("e2e-owner", "get-account")["kind"] != "individual" or [w["workspace_id"] for w in ask("e2e-owner", "get-account")["workspaces"]] != [workspace]:
    fail("get-account on their own account does not name the workspace, or changed kind")
if not {"work-in-a-workspace", "own-a-workspace"} <= recipes("e2e-owner", workspace):
    fail("the workspace's route does not offer its owner's recipes")
print("ok: it reads on list-workspaces and both get-accounts, and --tenant reaches it with the same connection")

# 2. An invitation goes by the address, and only its account answers it.
send("e2e-owner", "invite-member", {"TenantId": workspace, "Email": MARIA_EMAIL}, tenant=workspace)
people = ask("e2e-owner", "list-workspace-members", tenant=workspace)
waiting = [i for i in people["invitations"] if i["email"] == MARIA_EMAIL]
# Settled already when the testbed's market-pm has the invitation emails on and a mail provider to send through.
if len(waiting) != 1 or waiting[0]["emailed"] not in ("waiting", "sent", "refused"):
    fail(f"list-workspace-members reads {people}")
invitation = waiting[0]["invitation_id"]
s, unsent = http("GET", f"{API}/api/best/tenants/{PLATFORM}/queries/list-unsent-invitations", headers={"X-Api-Key": PLATFORM_KEY})
listed = s == 200 and any(i["invitation_id"] == invitation and i["workspace_id"] == workspace for i in unsent["invitations"])
if s != 200 or (waiting[0]["emailed"] == "waiting" and not listed and ask("e2e-owner", "list-workspace-members", tenant=workspace)["invitations"][0]["emailed"] == "waiting"):
    fail(f"the process manager's read does not hold the invitation: {s} {str(unsent)[:300]}")
if "send-invitation-email" in catalogue("e2e-owner", workspace):
    fail("a person is offered what the process manager sends")
refused("e2e-stranger", "accept-invitation", {"TenantId": STRANGER, "InvitationId": invitation}, None, ["InvitationId", "another email address"])
code, out, err = best("query", "e2e-stranger", "get-account", tenant=workspace)
if code == 0 or "NOT_A_MEMBER" not in out + err:
    fail(f"a stranger's key on the workspace exited {code}: {(out + err).strip()[:300]}")
print("ok: a stranger cannot answer it, and their key is refused on its route as NOT_A_MEMBER")
offered = ask("e2e-maria", "list-invitations")["invitations"]
if [(i["invitation_id"], i["workspace_name"], i["invited_by_email"]) for i in offered] != [(invitation, "Acme Robotics", OWNER_EMAIL)]:
    fail(f"list-invitations reads {offered}")
send("e2e-maria", "accept-invitation", {"TenantId": MARIA, "InvitationId": invitation})
if ask("e2e-maria", "get-account", tenant=workspace)["role"] != "member":
    fail("the invited person is not a member of it")
print("ok: the invited person read it on their own account and joined, on their own key")


def workspace_told(person, tenant, events):
    """The WorkspaceChanged a person's agent reads with `best events`, once each of the events has been told, by their names alone."""
    def told():
        seen = (holds(["events", person, "--type", "WorkspaceChanged", "--limit", "100"], tenant) or {}).get("events", [])
        return seen if set(events) <= {e["data"].get("event") for e in seen} else None
    seen = eventually(f"WorkspaceChanged for {events} on {person}'s {'workspace' if tenant else 'own'} stream", told)
    if any(e["data"] != {"workspace": workspace, "event": e["data"].get("event")} for e in seen) or "@" in json.dumps(seen):
        fail(f"WorkspaceChanged carries more than the workspace and the change's name: {str(seen)[:400]}")


workspace_told("e2e-maria", None, ["MemberInvited", "MemberJoined"])
workspace_told("e2e-owner", workspace, ["WorkspaceOnboarded", "MemberInvited", "MemberJoined"])
print("ok: the invitation and the join are told as WorkspaceChanged on the invited person's own stream and the workspace's, by name alone (Windlet.Ui#136)")

# 3. A member is neither offered nor let do what is the owner's.
owners = {"remove-member", "hand-over-workspace", "close-workspace", "set-setting"}
offered = catalogue("e2e-maria", workspace)
if offered & owners or not {"run-job", "invite-member", "leave-workspace", "request-upload"} <= offered:
    fail(f"the member's catalogue is {sorted(offered)}")
if not owners <= catalogue("e2e-owner", workspace):
    fail("the owner's catalogue does not hold what is theirs")
# best-cli sends what the catalogue names, so what is hidden goes no further; the API's own 403 is its tests'.
for schema, data in (("remove-member", {"MemberId": OWNER}), ("hand-over-workspace", {"NewOwnerId": MARIA}), ("set-setting", {"Name": "node.upgrades", "Value": "auto"}), ("close-workspace", {})):
    refused("e2e-maria", schema, {"TenantId": workspace, **data}, workspace, ["no command called"])
print("ok: the member is neither offered nor let remove, hand over, close or change a setting")

# 4. Its image, in its namespace: Docker as get-registry says, the workspace's id and the member's own key.
registry = ask("e2e-maria", "get-registry", tenant=workspace)
if registry["namespace"] != workspace or registry["host"] != REGISTRY or "--password-stdin" not in registry["login"]["command"] or "best credential" not in registry["login"]["password"]:
    fail(f"get-registry on the workspace reads {registry}")
image = f"{REGISTRY}/{workspace}/job:1"
code, out = docker("pull", IMAGE_SOURCE)
if code != 0:
    fail(f"docker could not pull {IMAGE_SOURCE}: {out}")
code, out = docker("login", REGISTRY, "--username", workspace, "--password-stdin", stdin=saved_key("e2e-stranger"))
if code == 0:
    fail("a stranger's key logged in to the workspace's namespace")
code, out = docker("login", REGISTRY, "--username", workspace, "--password-stdin", stdin=saved_key("e2e-maria"))
if code != 0:
    fail(f"the member's key did not log in to the workspace's namespace: {out}")
docker.tag(IMAGE_SOURCE, image)
code, out = docker("push", image)
if code != 0:
    fail(f"the member could not push to the workspace's namespace: {out}")
print(f"ok: the member logged in with their own key and pushed {image}; a stranger's key was refused")

# 5. Its data, in its storage.
data = os.urandom(120_000)
answer = send("e2e-maria", "request-upload", {"TenantId": workspace, "Key": "data/train.bin", "Bytes": len(data)}, tenant=workspace)["answer"]
s, _, _ = raw("PUT", answer["single"]["url"], data)
if s != 200:
    fail(f"the store refused the member's presigned PUT: {s}")
send("e2e-maria", "complete-upload", {"TenantId": workspace, "Upload": answer["upload"]}, tenant=workspace)
if [o["key"] for o in ask("e2e-owner", "get-storage", tenant=workspace)["objects"]] != ["data/train.bin"]:
    fail("the owner does not read what the member uploaded to the workspace")
if ask("e2e-maria", "get-storage")["objects"]:
    fail("the workspace's object is on the member's own account")
print("ok: the member uploaded to the workspace's storage; everyone in it reads it, and it is not on their own account")

# 6. Its node, played here, and a job from them on its bill.
node = "e2e-workspace-node"
node_key = uuid.uuid4().hex + uuid.uuid4().hex
publish("RegisterNode", "register-node/1.0", {"TenantId": workspace, "Name": node, "KeyHash": hashlib.sha256(node_key.encode()).hexdigest()}, "market", MARKET_QUEUE)


def node_doc():
    http("POST", f"{ES}/{INDEX}/_refresh")
    s, r = http("POST", f"{ES}/{INDEX}/_search?size=1", {"query": {"bool": {"filter": [
        {"term": {"partition.keyword": workspace}}, {"term": {"docType.keyword": "Node"}}, {"term": {"name.keyword": node}}]}}})
    hits = r["hits"]["hits"] if s == 200 else []
    return hits[0]["_source"] if hits else None


def by_node(schema, kind, payload):
    envelope = {"specversion": "1.0", "id": str(uuid.uuid4()), "source": f"windlet-node/{node}", "type": kind,
                "datacontenttype": "application/json", "dataschema": f"{schema}/1.0", "data": {"TenantId": workspace, "Node": node, **payload}}
    s, r = http("POST", f"{API}/api/best/tenants/{workspace}/commands", envelope, headers={"X-Api-Key": node_key, "Content-Type": "application/cloudevents+json"})
    if s != 201:
        fail(f"{schema} by the node answered {s}: {str(r)[:300]}")


eventually("the node keyed", lambda: (d := node_doc()) and d.get("keyHash"))
device = {"id": "GPU-e2e-0", "vendor": "nvidia", "name": "NVIDIA A100 80GB PCIe", "memory": {"total_bytes": 80 << 30, "free_bytes": 80 << 30},
          "compute": [{"api": "cuda", "version": "13.0"}], "slicing": "none", "isolation": "user-namespace", "availability": {"state": "free"}}


def node_up():
    by_node("report-readings", "ReportReadings", {"Driver": "580.95", "Contract": 2, "Devices": [device], "HostMemoryBytes": 200 << 30, "FreeDiskBytes": 500 << 30})
    time.sleep(1)
    return (d := node_doc()) and d.get("state") == "up"


eventually("the workspace's node up (is market-pm running?)", node_up, seconds=45)
node_reports = threading.Event()


def keep_reporting():
    # A node that stops reporting is lost and its order failed; this one reports until its order has ended.
    while not node_reports.wait(5):
        by_node("report-readings", "ReportReadings", {"Driver": "580.95", "Contract": 2, "Devices": [device], "HostMemoryBytes": 200 << 30, "FreeDiskBytes": 500 << 30})


threading.Thread(target=keep_reporting, daemon=True).start()
# The owner's own stream, open before the order: it is told the work going on in their workspaces (Windlet.Ui#240). To a file, as below.
told = os.path.join(home, "told.txt")
with open(told, "w", encoding="utf-8") as out:
    listening = subprocess.Popen([BEST, "events", "e2e-owner", "--follow"], stdout=out, stderr=subprocess.STDOUT,
                                 env={**os.environ, "BEST_MCP_CREDENTIALS_FILE": credentials})
atexit.register(listening.kill)


def told_lines():
    with open(told, encoding="utf-8") as f:
        return f.read().splitlines()


# Open once it holds the menu a stream opens with: an order sent before that would be told to nobody.
eventually("the owner's own stream open", lambda: any('"Menu"' in line for line in told_lines()))


def going(person):
    w = next(w for w in ask(person, "list-workspaces")["workspaces"] if w["workspace_id"] == workspace)
    return w["orders_queued"], w["orders_running"], w["machines_onboarding"]


def told_running(count):
    said = [line for line in told_lines() if '"Workspaces"' in line]
    return bool(said) and re.search(rf'orders_running\W+{count}\b', said[-1]) is not None


if going("e2e-owner") != (0, 0, 0):
    fail(f"list-workspaces says work is going on before any is: {going('e2e-owner')}")
order = str(uuid.uuid4())
send("e2e-maria", "run-job", {"CorrelationId": order, "TenantId": workspace, "Model": "NVIDIA A100 80GB PCIe", "Image": image, "Inputs": ["data/train.bin"], "DeadlineSeconds": 600}, tenant=workspace)


def the_order(person, tenant=None):
    return next((o for o in ask(person, "get-orders", tenant=tenant)["orders"] if o["order"] == order), None)


if not the_order("e2e-owner", workspace) or the_order("e2e-maria"):
    fail("the workspace's order is not read on its route, or it is on the member's own account")
print("ok: the member ordered it on the workspace's route, the owner reads it, and it is not on the member's own account")
s, inputs = eventually("market-pm placing it, so its node reads its inputs", lambda: (r := http("GET", f"{API}/api/best/tenants/{workspace}/queries/get-job-inputs?order={order}", headers={"X-Api-Key": node_key}))[0] == 200 and r)
if [i["key"] for i in inputs] != ["data/train.bin"]:
    fail(f"the node reads other inputs than the order's: {inputs}")
s, body, _ = raw("GET", inputs[0]["url"])
if s != 200 or body != data:
    fail(f"the node's URL does not give the workspace's object: {s}")
print("ok: the node downloads the workspace's object for the order")
by_node("report-facts", "ReportFacts", {"Facts": [fact("InputsFetched", order, node, {"objects": 1, "bytes": len(data), "seconds": 1}),
                                                  fact("JobStarted", order, node, {"peer": node, "device": "gpu-0"})]})
eventually("the job running", lambda: (o := the_order("e2e-owner", workspace)) and o.get("phase") == "running")
if going("e2e-owner") != (0, 1, 0) or going("e2e-maria") != (0, 1, 0):
    fail(f"list-workspaces does not say the order running in the workspace: {going('e2e-owner')}, {going('e2e-maria')}")
eventually("the owner's own stream told the order running in their workspace", lambda: told_running(1))
print("ok: list-workspaces says the order running in the workspace to everyone in it, and the owner's own stream was told it as Workspaces")

# 7. While it runs the workspace does not close; the bill says who ordered.
refused("e2e-owner", "close-workspace", {"TenantId": workspace}, workspace, [order, "stop-job"])
print("ok: close-workspace is refused while the order runs, naming it")
time.sleep(1.2)
by_node("report-facts", "ReportFacts", {"Facts": [fact("JobFinished", order, node, {"peer": node, "exit_code": 0})]})
eventually("the job ended", lambda: (o := the_order("e2e-owner", workspace)) and o.get("phase") == "ended")
eventually("the owner's own stream told nothing going on any more", lambda: told_running(0) and going("e2e-owner") == (0, 0, 0))
listening.kill()
print("ok: once it ended, the stream and list-workspaces say nothing is going on")
node_reports.set()
job = next((j for j in ask("e2e-owner", "get-usage", tenant=workspace)["jobs"] if j.get("order") == order), None)
if not job or job["ordered_by"] != MARIA or job["ordered_by_kind"] != "agent":
    fail(f"get-usage on the workspace does not say who ordered it: {job}")
if any(j.get("order") == order for j in ask("e2e-maria", "get-usage")["jobs"]):
    fail("the workspace's job is on the member's own bill")
print("ok: get-usage on the workspace names who ordered it, and it is not on the member's own bill")

# 8. A hand-over moves the owner's powers on the next call, and back.
send("e2e-owner", "hand-over-workspace", {"TenantId": workspace, "NewOwnerId": MARIA}, tenant=workspace)
if ask("e2e-maria", "get-account", tenant=workspace)["role"] != "owner" or not owners <= catalogue("e2e-maria", workspace) or catalogue("e2e-owner", workspace) & owners:
    fail("the hand-over did not move the owner's powers on the next call")
send("e2e-maria", "hand-over-workspace", {"TenantId": workspace, "NewOwnerId": OWNER}, tenant=workspace)
print("ok: handed over and back, each holding the owner's powers on their next call")

# 9. Someone removed: their stream ends and their key opens it no more; their own account stands.
# To a file, never a pipe: telemetry comes on the stream too, and a pipe nobody reads would hold the client up on a write.
followed = os.path.join(home, "followed.txt")
with open(followed, "w", encoding="utf-8") as out:
    follow = subprocess.Popen([BEST, "--tenant", workspace, "events", "e2e-maria", "--follow"], stdout=out, stderr=subprocess.STDOUT,
                              env={**os.environ, "BEST_MCP_CREDENTIALS_FILE": credentials})
atexit.register(follow.kill)
time.sleep(2)
if follow.poll() is not None:
    fail("the member's stream ended before they were removed")
send("e2e-owner", "remove-member", {"TenantId": workspace, "MemberId": MARIA}, tenant=workspace)
code, out, err = best("query", "e2e-maria", "get-account", tenant=workspace)
if code == 0 or "NOT_A_MEMBER" not in out + err:
    fail(f"the removed member's next call exited {code}: {(out + err).strip()[:300]}")
try:
    follow.wait(timeout=60)
except subprocess.TimeoutExpired:
    fail("the removed member's open stream did not end within 60s")
with open(followed, encoding="utf-8") as f:
    if "NOT_A_MEMBER" not in f.read():
        fail("the removed member's client was not told why its stream ended")
docker("logout", REGISTRY)
code, out = docker("login", REGISTRY, "--username", workspace, "--password-stdin", stdin=saved_key("e2e-maria"))
if code == 0:
    fail("the removed member's key still logs in to the workspace's namespace")
if ask("e2e-maria", "list-workspaces")["workspaces"] or ask("e2e-maria", "get-account")["kind"] != "individual":
    fail("the removed member's own account does not read right")
if not any(o["order"] == order for o in ask("e2e-owner", "get-orders", tenant=workspace)["orders"]):
    fail("what the removed member ordered left the workspace")
print("ok: the removed member's stream ended, their next call and registry login were refused, and what they ordered stayed on its bill")

# 10. Closed, it opens for nobody.
send("e2e-owner", "close-workspace", {"TenantId": workspace}, tenant=workspace)
code, out, err = best("query", "e2e-owner", "get-account", tenant=workspace)
if code == 0:
    fail(f"a closed workspace still opens: {out[:300]}")
if ask("e2e-owner", "list-workspaces")["workspaces"]:
    fail("list-workspaces still names the closed workspace")
print("ok: closed, it opens for nobody and is gone from list-workspaces")
print("E2E WORKSPACES CLI GREEN")
