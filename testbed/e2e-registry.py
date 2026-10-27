"""THE ACCOUNT'S REGISTRY (spec#144): the testbed's registry on :5187, its tokens from the API on :5180.

Two throwaway accounts are onboarded and keyed through the bus (as e2e-accounts.py does). The first reads get-registry, logs
in with its id and key (`docker login --password-stdin`), pushes a small image to its own namespace and pulls it back; the
second logs in with its own key and is refused both pushing to the first's namespace and pulling from it. Docker runs on a
config of the run's own, so no login of the person's is touched. Free, under a minute.

    python Windlet.Api/testbed/e2e-registry.py           (KEEP=1 leaves the accounts and the image standing)

THE RULE: the run cleans up after itself, whatever happens (atexit): the accounts (`e2e_support.Cleanup`), the logins and
the local tags, and the first account's repositories in the registry, its layers freed by a garbage collection.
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

from e2e_support import API, ES, INDEX, QUEUE, RABBIT, Cleanup, fail, http, new_account, require_consumer, sweep

REGISTRY = os.environ.get("WINDLET_REGISTRY", "localhost:5187")
CONTAINER = "windlet-registry"
SOURCE = "busybox:1.36"
last_ms = 0


def stamp():
    global last_ms
    last_ms = max(int(time.time() * 1000), last_ms + 1)
    return time.strftime("%Y-%m-%dT%H:%M:%S", time.gmtime(last_ms // 1000)) + f".{last_ms % 1000:03d}Z"


def publish(kind, schema, data):
    envelope = {"Id": str(uuid.uuid4()), "Time": stamp(),
                "Type": kind, "Source": "accounting", "DataSchema": schema, "DataContentType": "application/json", "Data": data}
    s, r = http("POST", f"{RABBIT}/api/exchanges/%2F/amq.default/publish",
                {"properties": {}, "routing_key": QUEUE, "payload": json.dumps(envelope), "payload_encoding": "string"}, auth="guest:guest")
    if s != 200 or not r.get("routed"):
        fail(f"{kind} was not routed to {QUEUE}: {s} {r}")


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

print("E2E GREEN: an account pushes and pulls its own namespace with its key; another account can do neither")
