"""THE ACCOUNT'S REGISTRY (Windlet.Ui#44): the testbed's registry on :5187, its tokens from the API on :5180.

Two throwaway accounts are onboarded and keyed through the bus (as e2e-accounts.py does). The first reads get-registry (its
quota the platform's registry.quota_bytes setting, Windlet.Ui#47; an administrator then gives it a quota of its own with
set-account-setting, which get-registry serves to it and not to the second, and default gives it the platform's again), logs in with its id and key (`docker login --password-stdin`),
pushes a small image to its own namespace and pulls it back; the second logs in with its own key and is refused both
pushing to the first's namespace and pulling from it. Then the first
orders its image (run-job refuses the second's namespace), the order is placed on a node of the second's, as market-pm would
place it, and that node's get-pull-credential pulls the image's manifest from the registry, and nothing else of it: not
another repository, not a push. Neither account pushes into the platform's stacks or is granted a pull of one, get-stacks
answers a signed-in account alone, and run-job refuses a stack the catalogue does not pin (Windlet.Ui#53). Anyone reads
get-runtimes, which lists only the runtimes on this registry: none on the testbed, the shipped one being on
registry.windlet.io. A node's get-pull-credential with runtime= is RUNTIME_NOT_LISTED for that one and for an unknown name, and
an account's key is given none (Windlet.Ui#60); that a listed runtime's pull is of stacks/<its name> alone is StackTests', and the
loop below checks it too on a registry that lists one. The first account's node then reports an image bound of one byte
(Windlet.Ui#62): get-market-board shows it, and the order's image_bytes as the registry's manifest sums its layers; with no other node of
the account's holding the card, a second order of the image is refused at run-job naming its size and the largest a node takes.
Docker runs on a
config of the run's own, so no login of the person's is touched. Free, under a minute.

    python Windlet.Api/testbed/e2e-registry.py           (KEEP=1 leaves the accounts and the image standing)

THE RULE: the run cleans up after itself, whatever happens (atexit): the accounts (`e2e_support.Cleanup`), the logins and
the local tags, and the first account's repositories in the registry, its layers freed by a garbage collection; the order and
the node go with their accounts.
"""
import atexit
import base64
import hashlib
import json
import os
import time
import urllib.parse
import uuid

from e2e_support import (API, ES, INDEX, MARKET_QUEUE, PLATFORM, PLATFORM_KEY, QUEUE, RABBIT, REGISTRY, Cleanup, Docker, end_cleanup, fail, http,
                         new_account, remove_repositories, require_consumer, sweep)

SOURCE = "busybox:1.36"
last_ms = 0
cleanups = []


def stamp():
    global last_ms
    last_ms = max(int(time.time() * 1000), last_ms + 1)
    return time.strftime("%Y-%m-%dT%H:%M:%S", time.gmtime(last_ms // 1000)) + f".{last_ms % 1000:03d}Z"


def publish(kind, schema, data, source="accounting", queue=QUEUE):
    envelope = {"Id": str(uuid.uuid4()), "Time": stamp(),
                "Type": kind, "Source": source, "DataSchema": schema, "DataContentType": "application/json", "Data": data}
    s, r = http("POST", f"{RABBIT}/api/exchanges/%2F/amq.default/publish",
                {"properties": {}, "routing_key": queue, "payload": json.dumps(envelope), "payload_encoding": "string"}, auth="guest:guest")
    if s != 200 or not r.get("routed"):
        fail(f"{kind} was not routed to {queue}: {s} {r}")


def keyed_account():
    """An e2e account with a key of the run's: onboarded and keyed through the bus, read back from the projection."""
    tenant, email = new_account()
    cleanups.append(Cleanup(tenant))
    key = uuid.uuid4().hex + uuid.uuid4().hex
    key_hash = hashlib.sha256(key.encode()).hexdigest()
    publish("OnboardIndividual", "onboard-individual/1.0", {"UserId": tenant, "Email": email})
    publish("GenerateApiKey", "generate-api-key/1.0", {"TenantId": tenant, "Hash": key_hash})
    deadline = time.time() + 30
    while time.time() < deadline:
        s, r = http("GET", f"{ES}/{INDEX}/_doc/{urllib.parse.quote(tenant + ':' + tenant, safe='')}")
        if s == 200 and key_hash in (r["_source"].get("keyHashes") or []):
            print(f"account {tenant}: onboarded and keyed")
            return tenant, key
        time.sleep(0.5)
    fail(f"{tenant} was not keyed within 30s")


docker = Docker()


def clean_up():
    if os.environ.get("KEEP") == "1":
        print(f"KEEP=1: {[cleanup.tenant for cleanup in cleanups]} left standing")
        return
    problems = docker.forget()
    if cleanups:
        try:
            problem = remove_repositories(cleanups[0].tenant)
        except Exception as e:
            problem = str(e)
        if problem:
            problems.append(f"the registry's cleanup failed: {problem}")
    for cleanup in cleanups:
        problems += cleanup.tidy()
    end_cleanup("the run's accounts", problems)


require_consumer()
sweep()
atexit.register(clean_up)
owner, owner_key = keyed_account()
stranger, stranger_key = keyed_account()

s, registry = http("GET", f"{API}/api/best/tenants/{owner}/queries/get-registry", headers={"X-API-Key": owner_key})
if s != 200:
    fail(f"get-registry answered {s} {registry}")
if registry["host"] != REGISTRY or registry["namespace"] != owner or "--password-stdin" not in registry["login"]["command"]:
    fail(f"get-registry reads {registry}")
print(f"ok: get-registry names {registry['host']}/{owner} and the login")
s, settings = http("GET", f"{API}/api/best/tenants/{PLATFORM}/queries/get-platform-settings", headers={"X-API-Key": PLATFORM_KEY})
quota = [x["value"] for x in (settings or {}).get("settings", []) if x.get("name") == "registry.quota_bytes"] if s == 200 else []
if quota != [registry["quota_bytes"]]:
    fail(f"get-registry's quota {registry['quota_bytes']} is not the platform's registry.quota_bytes setting: {s} {str(settings)[:300]}")
print(f"ok: get-registry's quota is the platform's setting ({registry['quota_bytes']} bytes)")

# The first account's own quota (Windlet.Ui#47 decision 8), sent for the testbed's administrator as the admin site sends it.
AS_ADMIN = {"X-Api-Key": PLATFORM_KEY, "X-On-Behalf-Of": "admin:e2e-admin-testbed", "Content-Type": "application/cloudevents+json"}


def account_quota(value, expect=201):
    envelope = {"specversion": "1.0", "id": str(uuid.uuid4()), "source": "e2e-registry", "type": "SetAccountSetting", "datacontenttype": "application/json",
                "dataschema": "set-account-setting/1.0", "data": {"TenantId": owner, "Name": "registry.quota_bytes", "Value": value}}
    s, r = http("POST", f"{API}/api/best/tenants/{PLATFORM}/commands", envelope, headers=AS_ADMIN)
    if s != expect:
        fail(f"set-account-setting {value} answered {s}, not {expect}: {str(r)[:300]}")
    return r


def registry_quota(tenant, key):
    s, r = http("GET", f"{API}/api/best/tenants/{tenant}/queries/get-registry", headers={"X-API-Key": key})
    if s != 200:
        fail(f"get-registry answered {s} {str(r)[:300]}")
    return r["quota_bytes"]


platform_quota = registry["quota_bytes"]
own = platform_quota + 2**30
account_quota(str(own))
if (registry_quota(owner, owner_key), registry_quota(stranger, stranger_key)) != (own, platform_quota):
    fail(f"get-registry does not serve the first account its own quota {own} and the second the platform's {platform_quota}")
s, held = http("GET", f"{API}/api/best/tenants/{PLATFORM}/queries/get-account-settings?account={owner}", headers={"X-Api-Key": PLATFORM_KEY, "X-On-Behalf-Of": "admin:e2e-admin-testbed"})
row = [x for x in (held or {}).get("settings", []) if x.get("name") == "registry.quota_bytes"] if s == 200 else []
if [(x["override"], x["global"], x["set_by"]) for x in row] != [(own, platform_quota, "e2e-admin-testbed")]:
    fail(f"get-account-settings does not hold the first account's own quota: {s} {str(held)[:300]}")
s, refused = http("GET", f"{API}/api/best/tenants/{owner}/queries/get-account-settings?account={owner}", headers={"X-API-Key": owner_key})
if s == 200:
    fail("the account read the administrator's view of its own settings")
account_quota(str(10 * 1024 * 2**30 + 1), expect=400)
account_quota(str(own))  # the same value again: no change, still answered
envelope = {"specversion": "1.0", "id": str(uuid.uuid4()), "source": "e2e-registry", "type": "SetSetting", "datacontenttype": "application/json",
            "dataschema": "set-setting/1.0", "data": {"TenantId": owner, "Name": "registry.quota_bytes", "Value": "1"}}
s, r = http("POST", f"{API}/api/best/tenants/{owner}/commands", envelope, headers={"X-API-Key": owner_key, "Content-Type": "application/cloudevents+json"})
if s != 400 or "Name" not in str(r) or registry_quota(owner, owner_key) != own:
    fail(f"the account gave itself a quota with set-setting: {s} {str(r)[:300]}")
account_quota("default")
if registry_quota(owner, owner_key) != platform_quota:
    fail("default did not give the first account the platform's quota again")
print(f"ok: an administrator gave the first account its own quota ({own} bytes), served to it alone, and default ended it")

code, out = docker("pull", "-q", SOURCE)
if code != 0:
    fail(f"could not pull {SOURCE}: {out}")
image = f"{REGISTRY}/{owner}/lane:1"
docker.tag(SOURCE, image)

code, out = docker("login", REGISTRY, "--username", owner, "--password-stdin", stdin=owner_key)
if code != 0:
    fail(f"the owner's login was refused: {out}")
print("ok: docker login with the account id and key")
code, out = docker("push", image)
if code != 0:
    fail(f"the owner's push was refused: {out}")
print(f"ok: pushed {image}")
docker("rmi", image)
code, out = docker("pull", image)
if code != 0:
    fail(f"the owner's pull was refused: {out}")
print("ok: pulled it back")

code, out = docker("login", REGISTRY, "--username", owner, "--password-stdin", stdin="not-the-key")
if code == 0:
    fail("a wrong key logged in")
print("ok: a wrong key is refused at login")

code, out = docker("login", REGISTRY, "--username", stranger, "--password-stdin", stdin=stranger_key)
if code != 0:
    fail(f"the second account's login was refused: {out}")
docker("rmi", image)
code, out = docker("pull", image)
if code == 0:
    fail("another account pulled the owner's image")
print("ok: another account cannot pull it")
theirs = f"{REGISTRY}/{owner}/planted:1"
docker.tag(SOURCE, theirs)
code, out = docker("push", theirs)
if code == 0:
    fail("another account pushed into the owner's namespace")
print("ok: another account cannot push into it")

# The platform's stacks (Windlet.Ui#53): no account pushes there or is granted a pull, whatever it asks; get-stacks answers a
# signed-in account alone, and run-job takes no image under stacks/ the catalogue does not pin.
planted = f"{REGISTRY}/stacks/planted:1"
docker.tag(SOURCE, planted)
code, out = docker("push", planted)
if code == 0:
    fail("an account pushed into the platform's stacks")
print("ok: an account cannot push into stacks/")
basic = base64.b64encode(f"{owner}:{owner_key}".encode()).decode()
s, granted = http("GET", f"{API}/api/best/auth/registry-token?service={urllib.parse.quote(REGISTRY)}&scope=repository:stacks/qwen2.5-coder-7b:pull",
                  headers={"Authorization": f"Basic {basic}"})
if s != 200:
    fail(f"the owner's login was refused at the token endpoint: {s}")
claims = json.loads(base64.urlsafe_b64decode(granted["token"].split(".")[1] + "=="))
if claims.get("access"):
    fail(f"an account was granted a pull of a stack: {claims['access']}")
print("ok: an account is granted no pull of a stack: the weights are pulled by a node for an order alone")
s, stacks = http("GET", f"{API}/api/best/tenants/{owner}/queries/get-stacks", headers={"X-Api-Key": owner_key})
if s != 200 or not isinstance((stacks or {}).get("stacks"), list)         or any("/stacks/" not in x["image"] or "@sha256:" not in x["image"] for x in stacks["stacks"]):
    fail(f"get-stacks did not answer the catalogue's stacks, each pinned by digest: {s} {str(stacks)[:300]}")
s, _ = http("GET", f"{API}/api/best/tenants/{owner}/queries/get-stacks")
if s != 401:
    fail(f"get-stacks answered {s} without a credential")
print(f"ok: get-stacks lists {len(stacks['stacks'])} stack(s), pinned by digest, to the signed-in account alone")



def command(tenant, schema, kind, data, key):
    envelope = {"specversion": "1.0", "id": str(uuid.uuid4()), "source": "e2e-registry", "type": kind,
                "datacontenttype": "application/json", "dataschema": f"{schema}/1.0", "data": data}
    return http("POST", f"{API}/api/best/tenants/{tenant}/commands", envelope,
                headers={"X-Api-Key": key, "Content-Type": "application/cloudevents+json"})


def keyed_node(tenant, name):
    """A node of the account's with a key of the run's: registered through the bus, as the person's session would, read back."""
    key = uuid.uuid4().hex + uuid.uuid4().hex
    key_hash = hashlib.sha256(key.encode()).hexdigest()
    publish("RegisterNode", "register-node/1.0", {"TenantId": tenant, "Name": name, "KeyHash": key_hash}, source="market", queue=MARKET_QUEUE)
    deadline = time.time() + 30
    while time.time() < deadline:
        http("POST", f"{ES}/{INDEX}/_refresh")
        s, r = http("POST", f"{ES}/{INDEX}/_search?size=1", {"query": {"bool": {"filter": [
            {"term": {"partition.keyword": tenant}}, {"term": {"docType.keyword": "Node"}}, {"term": {"name.keyword": name}}]}}})
        hits = r["hits"]["hits"] if s == 200 else []
        if hits and hits[0]["_source"].get("keyHash") == key_hash:
            print(f"node {tenant}/{name}: registered and keyed")
            return hits[0]["_source"]["id"], key
        time.sleep(0.5)
    fail(f"node {name} was not keyed within 30s")


def up(tenant, name, node_id, key, bound=None):
    """The node reporting readings, as a node does, until market-pm marks it up: an order placed on a node that is not up is failed at once."""
    device = {"id": "GPU-e2e-0", "vendor": "nvidia", "name": "NVIDIA A100 80GB PCIe",
              "memory": {"total_bytes": 80 << 30, "free_bytes": 80 << 30}, "compute": [{"api": "cuda", "version": "13.0"}],
              "slicing": "none", "isolation": "user-namespace", "availability": {"state": "free"}}
    deadline = time.time() + 30
    while time.time() < deadline:
        s, r = command(tenant, "report-readings", "ReportReadings",
                       {"TenantId": tenant, "Node": name, "Driver": "580.95", "Contract": 2, "Devices": [device], "HostMemoryBytes": 200 << 30, "ImageBoundBytes": bound}, key)
        if s != 201:
            fail(f"report-readings answered {s}: {str(r)[:300]}")
        http("POST", f"{ES}/{INDEX}/_refresh")
        s, r = http("POST", f"{ES}/{INDEX}/_search?size=1", {"query": {"bool": {"filter": [
            {"term": {"partition.keyword": tenant}}, {"term": {"docType.keyword": "Node"}}, {"term": {"id.keyword": node_id}}]}}})
        hits = r["hits"]["hits"] if s == 200 else []
        if hits and hits[0]["_source"].get("state") == "up":
            print(f"node {tenant}/{name}: up")
            return
        time.sleep(1)
    fail(f"node {name} was not up within 30s (is market-pm running?)")


def placed_on(tenant, order, node_id):
    """Whether market-pm placed the order on the node already, as it does an order of the account on its own node."""
    http("POST", f"{ES}/{INDEX}/_refresh")
    s, r = http("POST", f"{ES}/{INDEX}/_search?size=1", {"query": {"bool": {"filter": [
        {"term": {"partition.keyword": tenant}}, {"term": {"docType.keyword": "Order"}}, {"term": {"id.keyword": order}}]}}})
    hits = r["hits"]["hits"] if s == 200 else []
    return bool(hits) and hits[0]["_source"].get("nodeId") == node_id


def manifest(repository, token, reference="1"):
    accept = ", ".join(["application/vnd.oci.image.index.v1+json", "application/vnd.oci.image.manifest.v1+json",
                        "application/vnd.docker.distribution.manifest.list.v2+json", "application/vnd.docker.distribution.manifest.v2+json"])
    s, _ = http("GET", f"http://{REGISTRY}/v2/{repository}/manifests/{reference}", headers={"Authorization": f"Bearer {token}", "Accept": accept})
    return s


s, r = command(owner, "run-job", "RunJob", {"CorrelationId": str(uuid.uuid4()), "TenantId": owner, "Model": "NVIDIA A100 80GB PCIe", "Image": f"{REGISTRY}/{stranger}/lane:1"}, owner_key)
if s != 400 or "Image" not in json.dumps(r):
    fail(f"run-job took an image of another account's namespace: {s} {r}")
print("ok: run-job refuses an image under another account's id")
s, r = command(owner, "run-job", "RunJob", {"CorrelationId": str(uuid.uuid4()), "TenantId": owner, "Model": "NVIDIA A100 80GB PCIe",
                                             "Image": f"{REGISTRY}/stacks/qwen2.5-coder-7b@sha256:{'1' * 64}"}, owner_key)
if s != 400 or "get-stacks" not in json.dumps(r):
    fail(f"run-job took an image under stacks/ the catalogue does not pin: {s} {r}")
print("ok: run-job refuses an image under stacks/ the catalogue does not pin, naming get-stacks")
node_name = "e2e-pull"
node_id, node_key = keyed_node(owner, node_name)
up(owner, node_name, node_id, node_key)
# The market marks the node up before the telemetry index serves the card its readings report, which run-job's Model is checked against.
deadline = time.time() + 30
while not any(m.get("model") == "NVIDIA A100 80GB PCIe" for m in (http("GET", f"{API}/api/best/tenants/{owner}/queries/get-menu", headers={"X-Api-Key": owner_key})[1] or {}).get("own_models", [])):
    if time.time() > deadline:
        fail("get-menu's own_models never listed the node's card")
    time.sleep(0.5)
order = str(uuid.uuid4())
s, r = command(owner, "run-job", "RunJob", {"CorrelationId": order, "TenantId": owner, "Model": "NVIDIA A100 80GB PCIe", "Image": image, "Args": ["true"]}, owner_key)
if s != 201:
    fail(f"run-job refused the account's own image: {s} {r}")
print(f"ok: ordered {image}")
s, r = command(owner, "place-job", "PlaceJob", {"CorrelationId": order, "TenantId": owner, "NodeId": node_id, "Node": node_name,
                                               "NodeTenantId": owner, "Device": "gpu-0", "Offer": "own"}, PLATFORM_KEY)
if s != 201 and not placed_on(owner, order, node_id):
    fail(f"place-job was refused and the order is not on the node: {s} {r}")

pull_credential = f"{API}/api/best/tenants/{owner}/queries/get-pull-credential?order={order}"
deadline = time.time() + 30
while True:
    s, credential = http("GET", pull_credential, headers={"X-Api-Key": node_key})
    if s == 200 or time.time() > deadline:
        break
    time.sleep(0.5)
if s != 200 or credential.get("registry") != REGISTRY:
    fail(f"the node it is placed on was not given a pull credential: {s} {credential}")
token = credential["token"]
print(f"ok: the node it is placed on is given a pull for {credential['expires_in']}s")

if manifest(f"{owner}/lane", token) != 200:
    fail("the node's credential did not pull the order's image")
print("ok: the node pulls the order's image with it")
if manifest(f"{owner}/planted", token) == 200 or manifest(f"{stranger}/lane", token) == 200:
    fail("the node's credential reached another repository")
s, _ = http("POST", f"http://{REGISTRY}/v2/{owner}/lane/blobs/uploads/", headers={"Authorization": f"Bearer {token}"})
if s not in (401, 403):
    fail(f"the node's credential opened an upload: {s}")
print("ok: and nothing else: no other repository, no push")
s, _ = http("GET", pull_credential, headers={"X-Api-Key": owner_key})
if s == 200:
    fail("the account's own key was given a node's pull credential")
print("ok: only a node asks for it")

# The image's size against the node's bound (Windlet.Ui#62): sized from the registry's manifest at run-job, the bound from the readings.
accept = "application/vnd.oci.image.manifest.v1+json, application/vnd.docker.distribution.manifest.v2+json"
s, layered = http("GET", f"http://{REGISTRY}/v2/{owner}/lane/manifests/1", headers={"Authorization": f"Bearer {token}", "Accept": accept})
if s != 200 or not layered.get("layers"):
    fail(f"the lane could not read its image's manifest: {s}")
image_bytes = sum(layer["size"] for layer in layered["layers"])
up(owner, node_name, node_id, node_key, bound=1)
# The node is up already, so up() returns at once: the board joins its readings once the telemetry index serves the new bound.
deadline = time.time() + 30
while True:
    s, board = http("GET", f"{API}/api/best/tenants/{PLATFORM}/queries/get-market-board", headers={"X-Api-Key": PLATFORM_KEY})
    if s != 200:
        fail(f"get-market-board answered {s}")
    ordered = next((o for o in board["orders"] if o["order"] == order), None)
    pull_node = next((n for n in board["nodes"] if n["node_id"] == node_id), None)
    if (pull_node and pull_node.get("image_bound_bytes") == 1) or time.time() > deadline:
        break
    time.sleep(0.5)
if not ordered or ordered.get("image_bytes") != image_bytes or not pull_node or pull_node.get("image_bound_bytes") != 1:
    fail(f"the board does not show the order's image_bytes {image_bytes} and the node's bound of 1: {ordered} {pull_node and pull_node.get('image_bound_bytes')}")
print(f"ok: the board shows the order's image as {image_bytes} bytes, its manifest's layers, and the node's bound of 1 byte")
s, r = command(owner, "run-job", "RunJob", {"CorrelationId": str(uuid.uuid4()), "TenantId": owner, "Model": "NVIDIA A100 80GB PCIe", "Image": image, "Args": ["true"]}, owner_key)
if s != 400 or "Image" not in json.dumps(r) or str(image_bytes) not in json.dumps(r):
    fail(f"run-job took an image no node of the account's pulls: {s} {r}")
print("ok: with no node of the account's pulling an image that large, run-job refuses it at once, naming its size and the largest a node takes")

# The runtimes the nodes keep (Windlet.Ui#60): anyone reads them, each on this registry; a node is given a pull of a listed one's
# stacks/<its name> alone, read from the token's own grant; any name get-runtimes does not list is RUNTIME_NOT_LISTED.
s, runtimes = http("GET", f"{API}/api/best/public/queries/get-runtimes")
if s != 200 or not isinstance((runtimes or {}).get("runtimes"), list) or not runtimes.get("layering")         or any("@sha256:" not in r["from"] or not r["image"].startswith(REGISTRY + "/stacks/") for r in runtimes["runtimes"]):
    fail(f"get-runtimes did not answer anyone the runtimes on this registry, each pinned by digest, and how to layer: {s} {str(runtimes)[:300]}")
print(f"ok: anyone reads get-runtimes: {len(runtimes['runtimes'])} runtime(s) on this registry, and how to layer an image")
runtime_credential = f"{API}/api/best/tenants/{owner}/queries/get-pull-credential?runtime="


def granted(token):
    claims = token.split(".")[1]
    return json.loads(base64.urlsafe_b64decode(claims + "=" * (-len(claims) % 4))).get("access")


for runtime in runtimes["runtimes"]:
    s, r = http("GET", runtime_credential + urllib.parse.quote(runtime["name"]), headers={"X-Api-Key": node_key})
    if s != 200 or granted(r["token"]) != [{"type": "repository", "name": f"stacks/{runtime['name']}", "actions": ["pull"]}]:
        fail(f"the runtime {runtime['name']}'s pull is not a pull of stacks/{runtime['name']} alone: {s}")
    print(f"ok: a node is given a pull of stacks/{runtime['name']} alone")
listed = {r["name"] for r in runtimes["runtimes"]}
for name in [n for n in ("llama.cpp-server-cuda", "no-such-runtime") if n not in listed]:
    s, r = http("GET", runtime_credential + name, headers={"X-Api-Key": node_key})
    if s != 404 or "RUNTIME_NOT_LISTED" not in json.dumps(r):
        fail(f"a node was given a pull of {name}, which get-runtimes does not list: {s} {r}")
    print(f"ok: {name}, not listed here, is RUNTIME_NOT_LISTED")
s, _ = http("GET", f"{API}/api/best/tenants/{owner}/queries/get-pull-credential?runtime=llama.cpp-server-cuda", headers={"X-Api-Key": owner_key})
if s == 200:
    fail("the account's own key was given a runtime's pull")
print("ok: an account's key is given no runtime's pull")

print("E2E GREEN: an account pushes and pulls its own namespace with its key; another account can do neither; no account reaches the stacks; the node its order is placed on pulls that image alone; anyone reads the runtimes, and a node is given none it does not list")
