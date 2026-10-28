"""THE ACCOUNT'S REGISTRY (spec#144): the testbed's registry on :5187, its tokens from the API on :5180.

Two throwaway accounts are onboarded and keyed through the bus (as e2e-accounts.py does). The first reads get-registry (its
quota the platform's registry.quota_bytes setting, spec#148), logs in with its id and key (`docker login --password-stdin`),
pushes a small image to its own namespace and pulls it back; the second logs in with its own key and is refused both
pushing to the first's namespace and pulling from it. Then the first
orders its image (run-job refuses the second's namespace), the order is placed on a node of the second's, as market-pm would
place it, and that node's get-pull-credential pulls the image's manifest from the registry, and nothing else of it: not
another repository, not a push. Docker runs on a config of the run's own, so no login of the person's is touched. Free,
under a minute.

    python Windlet.Api/testbed/e2e-registry.py           (KEEP=1 leaves the accounts and the image standing)

THE RULE: the run cleans up after itself, whatever happens (atexit): the accounts (`e2e_support.Cleanup`), the logins and
the local tags, and the first account's repositories in the registry, its layers freed by a garbage collection; the order and
the node go with their accounts.
"""
import atexit
import hashlib
import json
import os
import shutil
import subprocess
import tempfile
import time
import urllib.parse
import uuid

from e2e_support import API, ES, INDEX, MARKET_QUEUE, PLATFORM, PLATFORM_KEY, QUEUE, RABBIT, Cleanup, fail, http, new_account, require_consumer, sweep

REGISTRY = os.environ.get("WINDLET_REGISTRY", "localhost:5187")
CONTAINER = "windlet-registry"
SOURCE = "busybox:1.36"
last_ms = 0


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
    atexit.register(Cleanup(tenant).run)
    key = uuid.uuid4().hex + uuid.uuid4().hex
    key_hash = hashlib.sha256(key.encode()).hexdigest()
    publish("OnboardIndividual", "onboard-individual/1.0", {"UserId": tenant, "Email": email})
    publish("GenerateApiKey", "generate-api-key/1.0", {"TenantId": tenant, "Hash": key_hash})
    deadline = time.time() + 30
    while time.time() < deadline:
        s, r = http("GET", f"{ES}/{INDEX}/_doc/{urllib.parse.quote(tenant + ':' + tenant, safe='')}")
        if s == 200 and r["_source"].get("keyHash") == key_hash:
            print(f"account {tenant}: onboarded and keyed")
            return tenant, key
        time.sleep(0.5)
    fail(f"{tenant} was not keyed within 30s")


config = tempfile.mkdtemp(prefix="windlet-e2e-docker-")
# The engine the person's docker reaches, so the run's own config reaches it too; their logins stay where they are.
engine = subprocess.run(["docker", "context", "inspect", "--format", "{{.Endpoints.docker.Host}}"], capture_output=True, text=True).stdout.strip()
with open(os.path.join(config, "config.json"), "w", encoding="utf-8") as f:
    json.dump({}, f)
DOCKER_ENV = {**os.environ, "DOCKER_CONFIG": config, **({"DOCKER_HOST": engine} if engine else {})}


def docker(*args, stdin=None):
    p = subprocess.run(["docker", *args], input=stdin, capture_output=True, text=True, env=DOCKER_ENV, timeout=300)
    return p.returncode, (p.stdout + p.stderr).strip()


tags = []


def cleanup_registry(tenant):
    if os.environ.get("KEEP") == "1":
        return
    for tag in tags:
        docker("rmi", "-f", tag)
    shutil.rmtree(config, ignore_errors=True)
    # The registry's own disk: the account's repositories, then the layers nothing else uses.
    for cmd in (["rm", "-rf", f"/var/lib/registry/docker/registry/v2/repositories/{tenant}"],
                ["registry", "garbage-collect", "--delete-untagged", "/etc/distribution/config.yml"]):
        p = subprocess.run(["docker", "exec", CONTAINER, *cmd], capture_output=True, text=True)
        if p.returncode != 0:
            print(f"E2E RED: the registry's cleanup failed: {(p.stdout + p.stderr).strip()[-300:]}")
            os._exit(1)


require_consumer()
sweep()
owner, owner_key = keyed_account()
stranger, stranger_key = keyed_account()
atexit.register(cleanup_registry, owner)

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

code, out = docker("pull", "-q", SOURCE)
if code != 0:
    fail(f"could not pull {SOURCE}: {out}")
image = f"{REGISTRY}/{owner}/lane:1"
tags.append(image)
docker("tag", SOURCE, image)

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
tags.append(theirs)
docker("tag", SOURCE, theirs)
code, out = docker("push", theirs)
if code == 0:
    fail("another account pushed into the owner's namespace")
print("ok: another account cannot push into it")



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


def up(tenant, name, node_id, key):
    """The node reporting readings, as a node does, until market-pm marks it up: an order placed on a node that is not up is failed at once."""
    device = {"id": "GPU-e2e-0", "vendor": "nvidia", "name": "NVIDIA A100 80GB PCIe",
              "memory": {"total_bytes": 80 << 30, "free_bytes": 80 << 30}, "compute": [{"api": "cuda", "version": "13.0"}],
              "slicing": "none", "isolation": "user-namespace", "availability": {"state": "free"}}
    deadline = time.time() + 30
    while time.time() < deadline:
        s, r = command(tenant, "report-readings", "ReportReadings",
                       {"TenantId": tenant, "Node": name, "Driver": "580.95", "Devices": [device], "HostMemoryBytes": 200 << 30}, key)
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


def manifest(repository, token, reference="1"):
    accept = ", ".join(["application/vnd.oci.image.index.v1+json", "application/vnd.oci.image.manifest.v1+json",
                        "application/vnd.docker.distribution.manifest.list.v2+json", "application/vnd.docker.distribution.manifest.v2+json"])
    s, _ = http("GET", f"http://{REGISTRY}/v2/{repository}/manifests/{reference}", headers={"Authorization": f"Bearer {token}", "Accept": accept})
    return s


s, r = command(owner, "run-job", "RunJob", {"CorrelationId": str(uuid.uuid4()), "TenantId": owner, "Size": "small", "Image": f"{REGISTRY}/{stranger}/lane:1"}, owner_key)
if s != 400 or "Image" not in json.dumps(r):
    fail(f"run-job took an image of another account's namespace: {s} {r}")
print("ok: run-job refuses an image under another account's id")
order = str(uuid.uuid4())
s, r = command(owner, "run-job", "RunJob", {"CorrelationId": order, "TenantId": owner, "Size": "small", "Image": image, "Args": ["true"]}, owner_key)
if s != 201:
    fail(f"run-job refused the account's own image: {s} {r}")
print(f"ok: ordered {image}")

node_name = "e2e-pull"
node_id, node_key = keyed_node(stranger, node_name)
up(stranger, node_name, node_id, node_key)
s, r = command(owner, "place-job", "PlaceJob", {"CorrelationId": order, "TenantId": owner, "NodeId": node_id, "Node": node_name,
                                               "NodeTenantId": stranger, "Device": "gpu-0"}, PLATFORM_KEY)
if s != 201:
    fail(f"place-job was refused: {s} {r}")

pull_credential = f"{API}/api/best/tenants/{stranger}/queries/get-pull-credential?order={order}"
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

print("E2E GREEN: an account pushes and pulls its own namespace with its key; another account can do neither; the node its order is placed on pulls that image alone")
