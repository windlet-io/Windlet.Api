"""THE ACCOUNT'S STORAGE (Windlet.Ui#49): the testbed's S3 store on :5189, the API its only holder of the credential.

Two throwaway accounts are onboarded and keyed through the bus (as e2e-registry.py does), and a node of each is
registered and brought up. The first uploads an object (one presigned PUT, completed, listed from its facts); the second reads
none of it and cannot complete its upload, and keeps an object of its own under the same prefix, which the first's listing,
paging, inputs, usage and deletion never reach. The first orders a run with that object as its Input, the second's order naming it is
refused by field, the order is placed on the first's node (with the platform's credential, as market-pm would place it) and the node,
which this lane plays with its own key, reads the inputs through get-job-inputs and downloads them from the store; a URL for
another key opens nothing. It tells JobStarted and JobFinished, begins the output (a multipart upload), asks for each part when it is
due, PUTs two parts, completes it with a listing, and the first account reads get-job-output and downloads the archive, a file of that
tar.gz alone refused. The failed order's output is a plain output.tar whose listing names each file's offset, and one file of it is
read alone by the byte range get-job-output answers (Windlet.Ui#247); its results.md is its results, results set later
read first and cleared back to it, which another account neither sets nor reads (Windlet.Ui#271). A second order
resumes from `orders/<order>/` (the node is told to unpack it). An order failed by a JobFailed saying output_follows has its output stored the same
way, and one that says nothing has none. An object uploaded with KeepDays and the failed order's output are each set to expire a few
seconds ahead with set-expiry, and market-pm's expiry-pm deletes both once due, the output reading forgotten with the reason it expired
(Windlet.Ui#248; its ProcessManager:ExpiryEnabled is on in the testbed's appsettings.Development.json). The outputs are forgotten, the object
deleted, the store left empty.
Last the bucket's CORS allows PUT and GET from windlet.io alone and exposes ETag, and a URL whose signed expiry was changed opens nothing.
Free, a few minutes.

    python Windlet.Api/testbed/e2e-storage.py           (KEEP=1 leaves the accounts and the objects standing)

THE RULE: the run cleans up after itself, whatever happens (atexit): the accounts (`e2e_support.Cleanup`) and everything under each
account's prefix in the bucket.

Not covered here, proven by the repositories' tests: the output past its disk (it needs the node's loop volume), the two
timeouts market-pm owns (they wait out a setting's minimum of 60 s), the quota (it needs 1 GiB of facts), a URL past its expiry
(the store's own check, shown by the smoke test).
"""
import atexit
import base64
import datetime
import hashlib
import io
import json
import os
import tarfile
import time
import urllib.parse
import uuid

from e2e_storage_support import BUCKET, ENDPOINT, ensure_bucket, raw, s3, sweep_prefix
from e2e_support import (API, ES, INDEX, MARKET_QUEUE, PLATFORM, PLATFORM_KEY, QUEUE, RABBIT, Cleanup, end_cleanup, fail, http, new_account,
                         require_consumer, sweep)

last_ms = 0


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


cleanups = []


def clean_up():
    if os.environ.get("KEEP") == "1":
        print(f"KEEP=1: {[cleanup.tenant for cleanup in cleanups]} left standing")
        return
    problems = []
    for cleanup in cleanups:
        problems += cleanup.tidy()
        problem = sweep_prefix(cleanup.tenant)
        if problem:
            problems.append(problem)
    end_cleanup("the run's accounts", problems)


atexit.register(clean_up)


def keyed_account():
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


def command(tenant, schema, kind, data, key):
    envelope = {"specversion": "1.0", "id": str(uuid.uuid4()), "source": "e2e-storage", "type": kind,
                "datacontenttype": "application/json", "dataschema": f"{schema}/1.0", "data": data}
    return http("POST", f"{API}/api/best/tenants/{tenant}/commands", envelope, headers={"X-Api-Key": key, "Content-Type": "application/cloudevents+json"})


def query(tenant, path, key):
    return http("GET", f"{API}/api/best/tenants/{tenant}/queries/{path}", headers={"X-Api-Key": key})


def ok(tenant, schema, kind, data, key):
    s, r = command(tenant, schema, kind, data, key)
    if s != 201:
        fail(f"{schema} answered {s}: {str(r)[:400]}")
    return r


def keyed_node(tenant, name):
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
            return hits[0]["_source"]["id"], key
        time.sleep(0.5)
    fail(f"node {name} was not keyed within 30s")


def up(tenant, name, node_id, key):
    device = {"id": "GPU-e2e-0", "vendor": "nvidia", "name": "NVIDIA A100 80GB PCIe", "memory": {"total_bytes": 80 << 30, "free_bytes": 80 << 30},
              "compute": [{"api": "cuda", "version": "13.0"}], "slicing": "none", "isolation": "user-namespace", "availability": {"state": "free"}}
    deadline = time.time() + 30
    while time.time() < deadline:
        s, r = command(tenant, "report-readings", "ReportReadings", {"TenantId": tenant, "Node": name, "Driver": "580.95", "Contract": 2, "Devices": [device],
                                                                       "HostMemoryBytes": 200 << 30, "FreeDiskBytes": 500 << 30}, key)
        if s != 201:
            fail(f"report-readings answered {s}: {str(r)[:300]}")
        http("POST", f"{ES}/{INDEX}/_refresh")
        s, r = http("POST", f"{ES}/{INDEX}/_search?size=1", {"query": {"bool": {"filter": [
            {"term": {"partition.keyword": tenant}}, {"term": {"docType.keyword": "Node"}}, {"term": {"id.keyword": node_id}}]}}})
        hits = r["hits"]["hits"] if s == 200 else []
        if hits and hits[0]["_source"].get("state") == "up":
            return
        time.sleep(1)
    fail(f"node {name} was not up within 30s (is market-pm running?)")


def eventually(what, probe, seconds=30):
    deadline = time.time() + seconds
    while True:
        value = probe()
        if value:
            return value
        if time.time() > deadline:
            fail(f"{what} did not hold within {seconds}s")
        time.sleep(0.5)


def fact(kind, order, data=None):
    return {"specversion": "1.0", "id": str(uuid.uuid4()), "source": "windlet-node/e2e-out", "type": kind, "time": datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"),
            "datacontenttype": "application/json", "correlationid": order, "data": data or {"job": order}}


def told(tenant, kind, correlation, key, matching):
    """The account's own events of one kind and correlation, from the event log, once one of them matches."""
    def probe():
        s, r = http("GET", f"{API}/api/best/tenants/{tenant}/events?type={kind}&correlationid={correlation}", headers={"X-Api-Key": key})
        events = (r.get("events") or []) if s == 200 and isinstance(r, dict) else []
        return events if any(matching(e) for e in events) else None
    return eventually(f"{kind} on {tenant}'s stream", probe)


def run_order(owner, owner_key, node_tenant, node_id, node_name, **extra):
    order = str(uuid.uuid4())
    s, r = command(owner, "run-job", "RunJob", {"CorrelationId": order, "TenantId": owner, "Model": "NVIDIA A100 80GB PCIe", "Image": "ghcr.io/example/train:1.2",
                                                 "DeadlineSeconds": 600, **extra}, owner_key)
    return order, s, r


def place(order, owner, node_tenant, node_id, node_name):
    """Places the order on the account's own node, as market-pm would; market-pm may have placed it there first."""
    s, r = command(owner, "place-job", "PlaceJob", {"CorrelationId": order, "TenantId": owner, "NodeId": node_id, "Node": node_name,
                                                  "NodeTenantId": node_tenant, "Device": "gpu-0", "Offer": "own"}, PLATFORM_KEY)
    if s != 201 and not eventually(f"order {order} placed", lambda: next((o for o in query(owner, "get-orders", owner_key)[1].get("orders", [])
                                                                           if o["order"] == order and o["phase"] != "queued"), None)):
        fail(f"place-job was refused: {s} {r}")


require_consumer()
sweep()
ensure_bucket()
owner, owner_key = keyed_account()
stranger, stranger_key = keyed_account()
node_name = "e2e-out"
node_id, node_key = keyed_node(owner, node_name)
up(owner, node_name, node_id, node_key)
print(f"node {owner}/{node_name}: up")
theirs_id, theirs_key = keyed_node(stranger, "e2e-out-theirs")
up(stranger, "e2e-out-theirs", theirs_id, theirs_key)
print(f"node {stranger}/e2e-out-theirs: up")

data = os.urandom(300_000)
answer = ok(owner, "request-upload", "RequestUpload", {"TenantId": owner, "Key": "data/train.bin", "Bytes": len(data)}, owner_key)["answer"]
if "single" not in answer or "multipart" in answer:
    fail(f"a small object is one PUT: {answer}")
s, _, headers = raw("PUT", answer["single"]["url"], data)
if s != 200:
    fail(f"the store refused the renter's presigned PUT: {s}")
ok(owner, "complete-upload", "CompleteUpload", {"TenantId": owner, "Upload": answer["upload"]}, owner_key)
s, storage = query(owner, "get-storage", owner_key)
if s != 200 or [(o["key"], o["bytes"]) for o in storage["objects"]] != [("data/train.bin", len(data))] or storage["used_bytes"] != len(data):
    fail(f"get-storage does not list the upload from its facts: {s} {storage}")
print(f"ok: the upload is stored and listed from the facts ({storage['used_bytes']} of {storage['quota_bytes']} bytes)")
stored = told(owner, "StorageChanged", owner, owner_key, lambda e: e["data"].get("event") == "ObjectStored")
if "data/train.bin" in json.dumps(stored):
    fail(f"StorageChanged names the object's key: {stored}")
print("ok: the account's stream tells the object stored as StorageChanged, never its key (Windlet.Ui#136)")
s, url = query(owner, "get-object-url?key=data/train.bin", owner_key)
s2, body, _ = raw("GET", url["url"])
if s != 200 or s2 != 200 or body != data:
    fail(f"the renter's download is not the bytes uploaded: {s} {s2}")
print("ok: the renter downloads it through get-object-url")

s, theirs = query(stranger, "get-storage", stranger_key)
if s != 200 or theirs["objects"] or theirs["used_bytes"] != 0:
    fail(f"another account reads the first's storage: {theirs}")
s, r = command(stranger, "complete-upload", "CompleteUpload", {"TenantId": stranger, "Upload": answer["upload"]}, stranger_key)
if s != 400 or "Upload" not in json.dumps(r):
    fail(f"another account completed the first's upload: {s} {r}")
s, r = query(stranger, "get-object-url?key=data/train.bin", stranger_key)
if s != 404:
    fail(f"another account was given a URL for the first's object: {s} {r}")
order_theirs, s, r = run_order(stranger, stranger_key, stranger, theirs_id, "e2e-out-theirs", Inputs=["data/train.bin"])
if s != 400 or "Inputs" not in json.dumps(r):
    fail(f"run-job took another account's key as an input: {s} {r}")
print("ok: another account reads none of it, completes nothing of it and is refused naming it as an input, by field")
theirs_data = os.urandom(1000)
theirs_answer = ok(stranger, "request-upload", "RequestUpload", {"TenantId": stranger, "Key": "data/zz.bin", "Bytes": len(theirs_data)}, stranger_key)["answer"]
s, _, _ = raw("PUT", theirs_answer["single"]["url"], theirs_data)
if s != 200:
    fail(f"the store refused the second account's presigned PUT: {s}")
ok(stranger, "complete-upload", "CompleteUpload", {"TenantId": stranger, "Upload": theirs_answer["upload"]}, stranger_key)
for path, who, key, expected in (("get-storage?prefix=data/", owner, owner_key, ["data/train.bin"]), ("get-storage?after=data/train.bin", owner, owner_key, []),
                                 ("get-storage?prefix=data/", stranger, stranger_key, ["data/zz.bin"]), ("get-storage?prefix=data/&after=data/a", stranger, stranger_key, ["data/zz.bin"])):
    s, listed = query(who, path, key)
    if s != 200 or [o["key"] for o in listed["objects"]] != expected:
        fail(f"{path} lists another account's objects: {s} {listed}")
print("ok: with a second account's object under the same prefix, a listing by prefix or after reads the account's own alone")

order, s, r = run_order(owner, owner_key, owner, node_id, node_name, Inputs=["data/"])
if s != 201:
    fail(f"run-job refused the account's own input: {s} {r}")
place(order, owner, owner, node_id, node_name)
told(owner, "OrderChanged", order, owner_key, lambda e: e["data"] == {"order": order, "event": "InputsResolved"})
print("ok: the order's inputs resolved are told to its account as OrderChanged, the order and the event alone (Windlet.Ui#136)")
inputs_url = f"{API}/api/best/tenants/{owner}/queries/get-job-inputs?order={order}"
inputs = eventually("the inputs", lambda: (lambda sr: sr[1] if sr[0] == 200 else None)(http("GET", inputs_url, headers={"X-Api-Key": node_key})))
if [(i["key"], i["bytes"], i["unpack"]) for i in inputs] != [("data/train.bin", len(data), False)]:
    fail(f"the node reads other inputs than the order's: {inputs}")
s, body, _ = raw("GET", inputs[0]["url"])
if s != 200 or body != data:
    fail(f"the node's URL does not give the input: {s}")
print("ok: the node reads the order's inputs and downloads them from the owner's prefix")
tampered = inputs[0]["url"].replace(f"/{owner}/data/train.bin", f"/{owner}/data/other.bin")
s, _, _ = raw("GET", tampered)
if s not in (403, 404):
    fail(f"a URL for another key opened something: {s}")
s, r = http("GET", inputs_url, headers={"X-Api-Key": owner_key})
if s == 200:
    fail("the account's own key read the node's surface")
print("ok: a URL for another key opens nothing, and the account's own key reads no node surface")

s, menu = query(owner, "get-menu", owner_key)
own = next((m for m in menu.get("own_models") or [] if m["model"] == "NVIDIA A100 80GB PCIe"), None) if s == 200 else None
if not own or not own.get("disk_bytes") or not menu.get("max_disk_bytes"):
    fail(f"get-menu does not list the account's card with its disk and the most an order may name: {s} {str(menu)[:400]}")
smaller, s, r = run_order(owner, owner_key, owner, node_id, node_name, DiskBytes=own["disk_bytes"] // 2)
if s != 201:
    fail(f"run-job refused less disk than the card's: {s} {r}")
s, orders = query(owner, "get-orders", owner_key)
receipt = next((o["receipt"] for o in orders.get("orders", []) if o["order"] == smaller), None) if s == 200 else None
if not receipt or receipt.get("disk_bytes") != own["disk_bytes"] // 2 or receipt.get("price_per_second"):
    fail(f"the receipt does not carry the order's disk at no price: {receipt}")
command(owner, "stop-job", "StopJob", {"CorrelationId": smaller, "TenantId": owner}, owner_key)
_, s, r = run_order(owner, owner_key, owner, node_id, node_name, DiskBytes=menu["max_disk_bytes"] + 1)
if s != 400 or "DiskBytes" not in json.dumps(r):
    fail(f"run-job took a disk past the most: {s} {r}")
print("ok: an order on the account's own card may name less disk than the card's, at no price, and one past the most is refused by DiskBytes")

ok(owner, "report-facts", "ReportFacts", {"TenantId": owner, "Node": node_name, "Facts": [
    fact("InputsFetched", order, {"job": order, "objects": 1, "bytes": len(data), "seconds": 1}), fact("JobStarted", order), fact("JobFinished", order)]}, node_key)
eventually("the output pending", lambda: query(owner, f"get-job-output?order={order}", owner_key)[1].get("state") == "pending")
print("ok: a run that started and ended has an output pending")

begun = ok(owner, "begin-job-output", "BeginJobOutput", {"TenantId": owner, "Order": order}, node_key)["answer"]
part_one, part_two = os.urandom(5 * 1024 * 1024), os.urandom(1000)
etags = []
for number, body in ((1, part_one), (2, part_two)):
    s, part = query(owner, f"get-job-output-part?order={order}&part={number}", node_key)
    if s != 200:
        fail(f"get-job-output-part answered {s}: {part}")
    s, _, headers = raw("PUT", part["url"], body)
    if s != 200 or "ETag" not in headers:
        fail(f"the store refused part {number}: {s} {headers}")
    etags.append({"Number": number, "ETag": headers["ETag"]})
s, r = command(owner, "complete-job-output", "CompleteJobOutput", {"TenantId": owner, "Order": order, "Parts": etags,
                                                                       "Files": [{"Path": "checkpoint.pt", "Bytes": len(part_one) + len(part_two)}], "FilesTruncated": False, "Seconds": 2}, node_key)
if s != 201:
    fail(f"complete-job-output answered {s}: {str(r)[:300]}")
output = eventually("the output stored", lambda: (lambda sr: sr[1] if sr[1].get("state") == "stored" else None)(query(owner, f"get-job-output?order={order}", owner_key)))
if output["bytes"] != len(part_one) + len(part_two) or [f["path"] for f in output["files"]] != ["checkpoint.pt"]:
    fail(f"get-job-output reads {output}")
s, body, _ = raw("GET", output["url"])
if s != 200 or body != part_one + part_two:
    fail(f"the renter's download of the output is not the parts uploaded: {s}")
print(f"ok: the node uploaded the output in two parts and the renter downloaded {output['bytes']} bytes with its URL")
s, r = query(owner, f"get-job-output?order={order}&path=checkpoint.pt", owner_key)
if s != 404 or "FILE_NOT_FOUND" not in json.dumps(r):
    fail(f"a file of an output.tar.gz was answered alone: {s} {r}")
print("ok: an output stored as one tar.gz is read whole, a file of it alone refused (Windlet.Ui#247)")
s, r = query(stranger, f"get-job-output?order={order}", stranger_key)
if s != 404:
    fail(f"another account read the output: {s}")
s, storage = query(owner, "get-storage", owner_key)
if storage["used_bytes"] != len(data) + output["bytes"]:
    fail(f"the output does not count toward the storage: {storage}")
if [{k: o.get(k) for k in ("order", "bytes", "files", "files_truncated", "expires_at", "expiry")} for o in storage.get("outputs") or []] != [{"order": order, "bytes": output["bytes"], "files": None, "files_truncated": None, "expires_at": None, "expiry": "platform"}]:
    fail(f"get-storage does not list the stored output beside the objects (Windlet.Ui#215): {storage.get('outputs')}")
s, named = query(owner, "get-storage?files_named=model.gguf,checkpoint.pt", owner_key)
def listed_files(outputs):
    return [{"order": o.get("order"), "bytes": o.get("bytes"), "files": [{k: f.get(k) for k in ("path", "bytes")} for f in o.get("files") or []], "files_truncated": o.get("files_truncated")} for o in outputs or []]


if s != 200 or listed_files(named.get("outputs")) != [{"order": order, "bytes": output["bytes"], "files": [{"path": "checkpoint.pt", "bytes": output["bytes"]}], "files_truncated": False}]:
    fail(f"get-storage with files_named does not list the output's files of those names (Windlet.Ui#220): {s} {named.get('outputs')}")
print("ok: another account reads none of it, and the output counts toward the storage, listed by its order (Windlet.Ui#215) with its files of the names asked (Windlet.Ui#220)")


def model_name():
    s, r = query(owner, "get-storage?files_named=checkpoint.pt", owner_key)
    files = (r.get("outputs") or [{}])[0].get("files") or [{}] if s == 200 else [{}]
    return files[0].get("name"), files[0].get("named")


if model_name() != (f"Order {order[:6]}", "made"):
    fail(f"a file of an order of no template is not named by its order's short id (Windlet.Ui#252): {model_name()}")
ok(owner, "name-model", "NameModel", {"Order": order, "Path": "checkpoint.pt", "Name": "Lane model"}, owner_key)
if model_name() != ("Lane model", "own"):
    fail(f"name-model's name is not what get-storage reads (Windlet.Ui#252): {model_name()}")
s, r = command(owner, "name-model", "NameModel", {"Order": order, "Path": "./checkpoint.pt", "Name": "x"}, owner_key)
if s != 400 or "Path" not in str(r):
    fail(f"name-model took a path the market would drop: {s} {str(r)[:300]}")
s, r = command(stranger, "name-model", "NameModel", {"Order": order, "Path": "checkpoint.pt", "Name": "theirs"}, stranger_key)
if s != 400 or model_name() != ("Lane model", "own"):
    fail(f"another account named this account's model: {s} {str(r)[:300]} {model_name()}")
ok(owner, "name-model", "NameModel", {"Order": order, "Path": "checkpoint.pt"}, owner_key)
if model_name() != (f"Order {order[:6]}", "made"):
    fail(f"name-model with no name does not give the file back its made name (Windlet.Ui#252): {model_name()}")
print("ok: a model reads its order's made name, the name its account gives it through the market and the projector, and the made name again once cleared; another account and a path the market drops are refused (Windlet.Ui#252)")


def models(path=""):
    s, r = query(owner, f"get-models{path}", owner_key)
    if s != 200:
        fail(f"get-models answered {s}: {str(r)[:300]}")
    return {m["model"]: m for m in r["models"]}


trained = f"orders/{order}/"
row = models().get(trained)
if not row or (row["kind"], row["order"], row["name"], row["tags"]) != ("order", order, f"Order {order[:6]}", []):
    fail(f"get-models does not list the output's checkpoint.pt as a model at its root (Windlet.Ui#276): {row}")
ok(owner, "tag-model", "TagModel", {"Model": trained, "Tag": "lane"}, owner_key)
if list(models("?tag=lane")) != [trained] or models("?tag=other"):
    fail(f"tag-model's tag is not what get-models filters by (Windlet.Ui#276): {models('?tag=lane')}")
envelope = {"specversion": "1.0", "id": str(uuid.uuid4()), "source": "e2e-storage", "type": "NameModel", "datacontenttype": "application/json",
            "dataschema": "name-model/2.0", "data": {"Model": trained, "Name": "Lane model two"}}
s, r = http("POST", f"{API}/api/best/tenants/{owner}/commands", envelope, headers={"X-Api-Key": owner_key, "Content-Type": "application/cloudevents+json"})
if s != 201 or models()[trained]["name"] != "Lane model two" or model_name() != ("Lane model two", "own"):
    fail(f"name-model/2.0's name is not what get-models and get-storage read (Windlet.Ui#276): {s} {str(r)[:300]} {model_name()}")
s, r = command(stranger, "tag-model", "TagModel", {"Model": trained, "Tag": "theirs"}, stranger_key)
if s != 400 or models()[trained]["tags"] != ["lane"]:
    fail(f"another account tagged this account's model: {s} {str(r)[:300]}")
results = "# Lane results\n".encode()
upload = ok(owner, "request-upload", "RequestUpload", {"TenantId": owner, "Key": "models/lane/x/results.md", "Bytes": len(results)}, owner_key)["answer"]
s, _, _ = raw("PUT", upload["single"]["url"], results)
if s != 200:
    fail(f"the store refused the model's results: {s}")
ok(owner, "complete-upload", "CompleteUpload", {"TenantId": owner, "Upload": upload["upload"]}, owner_key)
row = models().get("models/lane/x/")
s, read = query(owner, "get-model-results?model=models/lane/x/", owner_key)
if not row or (row["kind"], row["name"], row["has_results"]) != ("upload", "x", True) or s != 200 or (read["source"], read["markdown"]) != ("upload", "# Lane results\n"):
    fail(f"an uploaded folder is not listed with its results (Windlet.Ui#276): {row} {s} {read}")
ok(owner, "delete-objects", "DeleteObjects", {"TenantId": owner, "Key": "models/lane/x/results.md"}, owner_key)
if "models/lane/x/" in models():
    fail("a deleted upload is still listed as a model (Windlet.Ui#276)")
print("ok: get-models lists the output's model and an uploaded folder with its results; a tag and a name of name-model/2.0 go through Accounting and the projector to get-models and get-storage; another account tags nothing (Windlet.Ui#276)")

failed, s, r = run_order(owner, owner_key, owner, node_id, node_name, DiskBytes=own["disk_bytes"])
if s != 201:
    fail(f"run-job refused an order with its card's disk: {s} {r}")
place(failed, owner, owner, node_id, node_name)
ok(owner, "report-facts", "ReportFacts", {"TenantId": owner, "Node": node_name, "Facts": [
    fact("JobStarted", failed), fact("JobFailed", failed, {"job": failed, "reason": "the container engine says its container failed", "output_follows": True})]}, node_key)
eventually("a failed job's output pending", lambda: query(owner, f"get-job-output?order={failed}", owner_key)[1].get("state") == "pending")
ok(owner, "begin-job-output", "BeginJobOutput", {"TenantId": owner, "Order": failed, "Archive": "output.tar"}, node_key)
s, part = query(owner, f"get-job-output-part?order={failed}&part=1", node_key)
if s != 200:
    fail(f"get-job-output-part answered {s} for a failed job's output: {part}")
left = {"left.txt": b"what the job left", "run/losses.json": b"[0.9,0.4,0.2]", "results.md": "# Found\n\nThe loss fell. \u2713\n".encode()}
packed = io.BytesIO()
with tarfile.open(fileobj=packed, mode="w", format=tarfile.GNU_FORMAT) as t:
    for name, body in left.items():
        info = tarfile.TarInfo(name)
        info.size = len(body)
        t.addfile(info, io.BytesIO(body))
with tarfile.open(fileobj=io.BytesIO(packed.getvalue())) as t:
    listed = [{"Path": m.name, "Bytes": m.size, "Offset": m.offset_data} for m in t.getmembers()]
s, _, headers = raw("PUT", part["url"], packed.getvalue())
if s != 200 or "ETag" not in headers:
    fail(f"the store refused a failed job's output: {s} {headers}")
ok(owner, "complete-job-output", "CompleteJobOutput", {"TenantId": owner, "Order": failed, "Parts": [{"Number": 1, "ETag": headers["ETag"]}],
                                                          "Files": listed, "FilesTruncated": False, "Seconds": 1}, node_key)
plain = eventually("a failed job's output stored", lambda: (lambda sr: sr[1] if sr[1].get("state") == "stored" else None)(query(owner, f"get-job-output?order={failed}", owner_key)))
if plain.get("archive") != "output.tar" or not urllib.parse.urlsplit(plain["url"]).path.endswith(f"/orders/{failed}/output.tar"):
    fail(f"a plain tar output reads {plain.get('archive')} at {urllib.parse.urlsplit(plain['url']).path}")
s, one = query(owner, f"get-job-output?order={failed}&path=run/losses.json", owner_key)
if s != 200 or one.get("file", {}).get("bytes") != len(left["run/losses.json"]) or not one["file"].get("range"):
    fail(f"get-job-output with a path answered {s}: {one}")
s, body, _ = raw("GET", one["url"], headers={"Range": f"bytes={one['file']['range']}"})
if s != 206 or body != left["run/losses.json"]:
    fail(f"the store's byte range of one file is not that file: {s} {body[:80]}")
s, r = query(owner, f"get-job-output?order={failed}&path=nothing.json", owner_key)
if s != 404 or "FILE_NOT_FOUND" not in json.dumps(r):
    fail(f"a file the output does not list was answered: {s} {r}")
s, r = query(stranger, f"get-job-output?order={failed}&path=run/losses.json", stranger_key)
if s != 404:
    fail(f"another account read one file of the output: {s}")
print("ok: an output packed as a plain output.tar answers one file's byte range, which the store serves alone, and refuses a file it does not list or another account (Windlet.Ui#247)")
s, r = query(owner, f"get-order-results?order={failed}", owner_key)
if s != 200 or r.get("source") != "run" or r.get("markdown") != left["results.md"].decode():
    fail(f"get-order-results did not read the results.md the run left: {s} {r}")
used_before = query(owner, "get-storage", owner_key)[1].get("used_bytes")
ok(owner, "set-order-results", "SetOrderResults", {"TenantId": owner, "Order": failed, "Markdown": "## Set later\n"}, owner_key)
if query(owner, "get-storage", owner_key)[1].get("used_bytes") != used_before + len("## Set later\n"):
    fail("results set afterwards do not count in the account's storage")
if not (query(owner, f"get-order?order={failed}", owner_key)[1].get("order") or {}).get("results_set_at"):
    fail("get-order does not say when results were set")
s, r = query(owner, f"get-order-results?order={failed}", owner_key)
if s != 200 or r.get("source") != "set" or r.get("markdown") != "## Set later\n" or not r.get("set_at"):
    fail(f"results set afterwards do not read first: {s} {r}")
s, r = command(stranger, "set-order-results", "SetOrderResults", {"TenantId": stranger, "Order": failed, "Markdown": "# Not mine\n"}, stranger_key)
if s != 400:
    fail(f"another account set this order's results: {s} {r}")
if query(stranger, f"get-order-results?order={failed}", stranger_key)[0] != 404:
    fail("another account read this order's results")
ok(owner, "set-order-results", "SetOrderResults", {"TenantId": owner, "Order": failed, "Markdown": ""}, owner_key)
if query(owner, f"get-order-results?order={failed}", owner_key)[1].get("source") != "run":
    fail("clearing the results set afterwards did not show the run's own again")
if query(owner, "get-storage", owner_key)[1].get("used_bytes") != used_before:
    fail("cleared results still count in the account's storage")
print("ok: an order's results read the results.md its run left by the store's byte range, results set later read first, counted in the account's storage, and clear back to the run's, and another account neither sets nor reads them (Windlet.Ui#271)")
silent, s, r = run_order(owner, owner_key, owner, node_id, node_name, DiskBytes=own["disk_bytes"])
if s != 201:
    fail(f"run-job refused an order with its card's disk: {s} {r}")
place(silent, owner, owner, node_id, node_name)
ok(owner, "report-facts", "ReportFacts", {"TenantId": owner, "Node": node_name, "Facts": [
    fact("JobStarted", silent), fact("JobFailed", silent, {"job": silent, "reason": "the node that ran it was stopped by its owner"})]}, node_key)
eventually("the failure folded", lambda: next((o for o in query(owner, "get-orders", owner_key)[1].get("orders", []) if o["order"] == silent and o["phase"] == "ended"), None))
if query(owner, f"get-job-output?order={silent}", owner_key)[1].get("state") != "none":
    fail("a failure that says nothing of its output left one pending")
print("ok: a job that failed on a node that lives has its output stored, and a failure that says nothing of it has none")
s, theirs = query(stranger, "get-storage", stranger_key)
if theirs["used_bytes"] != len(theirs_data):
    fail(f"another account's stored output counts toward this one's storage: {theirs}")
print("ok: the output counts toward its own account's storage alone")

second, s, r = run_order(owner, owner_key, owner, node_id, node_name, Inputs=[f"orders/{order}/"])
if s != 201:
    fail(f"run-job refused an earlier output as an input: {s} {r}")
place(second, owner, owner, node_id, node_name)
chained = eventually("the chained inputs", lambda: (lambda sr: sr[1] if sr[0] == 200 else None)(
    http("GET", f"{API}/api/best/tenants/{owner}/queries/get-job-inputs?order={second}", headers={"X-Api-Key": node_key})))
if [(i["key"], i["unpack"]) for i in chained] != [(f"orders/{order}/output.tar.gz", True)]:
    fail(f"the resumed order reads {chained}")
print("ok: an order resumes from an earlier order's output, the node told to unpack it")

short = b"kept a moment"
asked = ok(owner, "request-upload", "RequestUpload", {"TenantId": owner, "Key": "keep/short.bin", "Bytes": len(short), "KeepDays": 30}, owner_key)["answer"]
if raw("PUT", asked["single"]["url"], short)[0] != 200:
    fail("the store refused the short-lived object's PUT")
ok(owner, "complete-upload", "CompleteUpload", {"TenantId": owner, "Upload": asked["upload"]}, owner_key)


def kept(key):
    return next((o for o in query(owner, "get-storage?prefix=keep/", owner_key)[1].get("objects", []) if o["key"] == key), None)


stored_short = eventually("the short-lived object listed with its own expiry", lambda: (o := kept("keep/short.bin")) and o.get("expiry") == "own" and o)
if stored_short.get("expiry") != "own" or not stored_short.get("expires_at", "").startswith(
        (datetime.datetime.fromisoformat(stored_short["stored_at"].replace("Z", "+00:00")) + datetime.timedelta(days=30)).strftime("%Y-%m-%d")):
    fail(f"an upload's KeepDays is not its own expiry: {stored_short}")
s, output = query(owner, f"get-job-output?order={failed}", owner_key)
if output.get("expiry") not in ("account", "platform") or "expires_at" not in output:
    fail(f"get-job-output says nothing of when the output expires: {output}")
print("ok: an upload's KeepDays is its own expiry, and an output says when it expires and whose value decides")
s, r = command(stranger, "set-expiry", "SetExpiry", {"TenantId": stranger, "Key": "keep/short.bin", "Until": "deleted"}, stranger_key)
if s == 201:
    fail("another account set how long the owner's object is kept")
soon = (datetime.datetime.now(datetime.timezone.utc) + datetime.timedelta(seconds=20)).isoformat().replace("+00:00", "Z")
answer = ok(owner, "set-expiry", "SetExpiry", {"TenantId": owner, "Key": "keep/short.bin", "Until": soon}, owner_key)["answer"]
if answer.get("expiry") != "own" or not answer.get("expires_at"):
    fail(f"set-expiry's answer says no new expiry: {answer}")
ok(owner, "set-expiry", "SetExpiry", {"TenantId": owner, "Order": failed, "Until": soon}, owner_key)
before = query(owner, "get-storage", owner_key)[1]["used_bytes"]
eventually("expiry-pm to delete the object once due", lambda: kept("keep/short.bin") is None, seconds=120)
expired = eventually("expiry-pm to delete the output once due",
                     lambda: (lambda o: o if o.get("state") == "forgotten" else None)(query(owner, f"get-job-output?order={failed}", owner_key)[1]), seconds=120)
if "expired" not in (expired.get("reason") or ""):
    fail(f"an expired output gives no reason it was deleted: {expired}")
after = query(owner, "get-storage", owner_key)[1]["used_bytes"]
if after >= before - len(short):
    fail(f"what expired still counts toward the quota: {before} then {after}")
for key in ("keep/short.bin", f"orders/{failed}/output.tar"):
    if s3("HEAD", f"/{BUCKET}/{owner}/{key}")[0] != 404:
        fail(f"the store still holds {key} after it expired")
print(f"ok: an object and an output set to expire are deleted by expiry-pm once due, from the facts and the store, the output forgotten: {expired['reason']}")

ok(owner, "forget-job-output", "ForgetJobOutput", {"TenantId": owner, "Order": order}, owner_key)
s, output = query(owner, f"get-job-output?order={order}", owner_key)
if output["state"] != "forgotten":
    fail(f"a forgotten output reads {output}")
ok(owner, "delete-objects", "DeleteObjects", {"TenantId": owner, "Prefix": "data/"}, owner_key)
s, storage = query(owner, "get-storage", owner_key)
if storage["objects"] or storage["used_bytes"] != 0 or storage.get("outputs") != []:
    fail(f"the storage is not empty after its deletions: {storage}")
s, body, _ = s3("GET", f"/{BUCKET}/", {"list-type": "2", "prefix": f"{owner}/"})
if b"<Key>" in body:
    fail(f"the store still holds the owner's objects: {body[:300]!r}")
print("ok: the output is forgotten and the object deleted, from the facts and from the store")
s, theirs = query(stranger, "get-storage?prefix=data/", stranger_key)
if [o["key"] for o in theirs["objects"]] != ["data/zz.bin"]:
    fail(f"deleting a prefix touched another account's objects: {theirs}")
ok(stranger, "delete-objects", "DeleteObjects", {"TenantId": stranger, "Key": "data/zz.bin"}, stranger_key)
print("ok: the second account's object under the same prefix is untouched by the first's deletion")

origin_ok, origin_bad = "https://windlet.io", "https://evil.example"
cors = ("<CORSConfiguration><CORSRule><AllowedOrigin>https://windlet.io</AllowedOrigin><AllowedMethod>PUT</AllowedMethod><AllowedMethod>GET</AllowedMethod>"
        "<AllowedHeader>*</AllowedHeader><ExposeHeader>ETag</ExposeHeader><MaxAgeSeconds>3000</MaxAgeSeconds></CORSRule></CORSConfiguration>").encode()
md5 = base64.b64encode(hashlib.md5(cors).digest()).decode()
s, body, _ = s3("PUT", f"/{BUCKET}", {"cors": ""}, cors, {"content-md5": md5})
if s != 200:
    fail(f"the store took no CORS configuration: {s} {body[:200]!r}")
for origin, allowed in ((origin_ok, True), (origin_bad, False)):
    s, _, headers = raw("OPTIONS", f"{ENDPOINT}/{BUCKET}/{owner}/preflight.bin", None,
                        {"Origin": origin, "Access-Control-Request-Method": "PUT", "Access-Control-Request-Headers": "content-type"})
    got = {k.lower(): v for k, v in headers.items()}.get("access-control-allow-origin")
    if allowed and got not in (origin, "*") or not allowed and got in (origin_bad, "*"):
        fail(f"CORS preflight from {origin} answered {s} with allow-origin {got}")
print("ok: the bucket's CORS answers windlet.io and no other origin")

again = ok(owner, "request-upload", "RequestUpload", {"TenantId": owner, "Key": "expiry.bin", "Bytes": 3}, owner_key)["answer"]
longer = again["single"]["url"].replace("X-Amz-Expires=900", "X-Amz-Expires=604800")
s, _, _ = raw("PUT", longer, b"abc")
if s == 200 or longer == again["single"]["url"]:
    fail(f"a URL whose expiry was changed opened the store, or the URL's expiry is not 900 s: {s}")
print("ok: a URL whose expiry was changed opens nothing: the expiry is signed")

print("E2E GREEN: an account uploads, lists and downloads its own storage; another reads none of it; an order names its own disk; the node reads one order's inputs and writes its output in parts; "
      "the output is downloaded, chained, expired and forgotten; the CORS holds windlet.io alone")
