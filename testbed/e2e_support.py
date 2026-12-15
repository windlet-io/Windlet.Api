"""What every testbed lane that makes an account shares: the HTTP helper, the stores' addresses, and THE RULE's cleanup.

A lane's account is a real one in the store every testbed on the machine shares, so the lane registers `Cleanup.run` with
atexit the moment the account exists: its nodes' keys are revoked through the API (so market-pm places nothing more on
them), the account's (and its registrations') WindletAccounting streams and its orders' and nodes' WindletMarket streams
are tombstoned in KurrentDB, the market's found both from the index and by their events' tenant-id in $all, so an order the
Synchroniser had not folded yet goes too (Windlet.Ui#186); once the index holds a document for each of those, their documents are
deleted from the index, so none lands after the cleanup as a live order market-pm keeps acting on; and from the telemetry store its nodes'
readings (the latest and the history) and its jobs' logs; a cleanup that could not finish ends the run red. A tombstoned
stream's events stay in $all until a scavenge, so a Synchroniser started within the day folds a run back: `sweep()` first
deletes the e2e accounts and registrations whose stream is tombstoned.

A lane's registration names its account in its label (`<e2e-account> ...`), so the cleanup finds it by that, whether or not
the lane ever learned its id (a device endpoint that answered 503 had already queued it).

    python Windlet.Api/testbed/e2e_support.py ready                                            (a lane in another language)
    python Windlet.Api/testbed/e2e_support.py cleanup <e2e-account> [<registration id> ...]
"""
import atexit
import base64
import json
import os
import re
import shutil
import subprocess
import sys
import tempfile
import time
import urllib.error
import urllib.parse
import urllib.request
import uuid
from datetime import datetime, timedelta, timezone

RABBIT = os.environ.get("WINDLET_RABBIT_MGMT", "http://127.0.0.1:15672")
KURRENT = os.environ.get("WINDLET_KURRENT", "http://127.0.0.1:2113")
ES = os.environ.get("WINDLET_ES", "http://127.0.0.1:9200")
API = os.environ.get("WINDLET_URL", "http://localhost:5180")
INDEX = "windlet-platform-dev"
# The telemetry store, Windlet's own on :5188, apart from the read models' store above.
TELEMETRY_ES = os.environ.get("WINDLET_TELEMETRY_ES", "http://127.0.0.1:5188")
TELEMETRY_INDEX = "windlet-telemetry-dev"
HISTORY_STREAM = "windlet-readings-history"
LOGS_STREAM = "windlet-logs"
TRAINING_STREAM = "windlet-training"
KEY_USES_STREAM = "windlet-key-uses"
TELEMETRY_QUEUES = ("windlet-telemetry", "windlet-telemetry-logs", "windlet-telemetry-key-uses")
QUEUE = "sbq-windlet-accounting"
MARKET_QUEUE = "sbq-windlet-market"
PLATFORM_KEY = os.environ.get("WINDLET_PLATFORM_KEY", "dev-only-platform-key-windlet")
PLATFORM = "platform-001"
REGISTRY = os.environ.get("WINDLET_REGISTRY", "localhost:5187")
REGISTRY_CONTAINER = "windlet-registry"
E2E_ACCOUNT = re.compile(r"^e2e-[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}")
ATOM = {"Accept": "application/vnd.eventstore.atom+json"}


def http(method, url, body=None, headers=None, auth=None, form=None):
    if form is not None:
        data = urllib.parse.urlencode(form).encode()
        h = {"Content-Type": "application/x-www-form-urlencoded", **(headers or {})}
    else:
        data = json.dumps(body).encode() if body is not None else None
        h = {"Content-Type": "application/json", **(headers or {})}
    if auth:
        h["Authorization"] = "Basic " + base64.b64encode(auth.encode()).decode()
    req = urllib.request.Request(url, data=data, method=method, headers=h)
    try:
        with urllib.request.urlopen(req, timeout=30) as r:
            raw = r.read()
            try:
                return r.status, (json.loads(raw) if raw else None)
            except ValueError:
                return r.status, raw.decode(errors="replace")
    except urllib.error.HTTPError as e:
        raw = e.read()
        try:
            return e.code, json.loads(raw)
        except ValueError:
            return e.code, raw.decode(errors="replace")


def queue_wait(seconds, source):
    """Sets the platform's market.queue_wait_seconds for this run, so an order nothing can take ends unplaced within it (Windlet.Ui#278),
    and puts back what it found when the run ends, whatever happens."""
    admin = {"X-Api-Key": PLATFORM_KEY, "X-On-Behalf-Of": "admin:e2e-admin-testbed", "Content-Type": "application/cloudevents+json"}

    def set_to(value):
        envelope = {"specversion": "1.0", "id": str(uuid.uuid4()), "source": source, "type": "SetPlatformSetting", "datacontenttype": "application/json",
                    "dataschema": "set-platform-setting/1.0", "data": {"Name": "market.queue_wait_seconds", "Value": value}}
        return http("POST", f"{API}/api/best/tenants/{PLATFORM}/commands", envelope, headers=admin)

    s, r = http("GET", f"{API}/api/best/tenants/{PLATFORM}/queries/get-platform-settings", headers=admin)
    if s != 200:
        fail(f"get-platform-settings answered {s}")
    found = next(x["value"] for x in r["settings"] if x["name"] == "market.queue_wait_seconds")
    if str(found) == str(seconds):
        fail(f"market.queue_wait_seconds is {found} already: another lane holds it, or a run left it so; wait for that lane, or set it back by hand, then run again")

    def put_back():
        s, r = http("GET", f"{API}/api/best/tenants/{PLATFORM}/queries/get-platform-settings", headers=admin)
        now = next((x["value"] for x in r["settings"] if x["name"] == "market.queue_wait_seconds"), None) if s == 200 else None
        if str(now) != str(seconds):
            print(f"WARNING: market.queue_wait_seconds is {now}, not this run's {seconds}: someone else changed it, so it is left as it is", flush=True)
            return
        s, r = set_to(found)
        if s != 201:
            print(f"WARNING: market.queue_wait_seconds could not be put back to {found}: {s} {str(r)[:200]}; set it by hand", flush=True)

    atexit.register(put_back)
    s, r = set_to(seconds)
    if s != 201:
        fail(f"market.queue_wait_seconds could not be set to {seconds}: {s} {str(r)[:200]}")


def fail(message):
    print(f"E2E RED: {message}")
    sys.exit(1)


def new_account():
    """A throwaway account's id and address: an `e2e-` id with an @example.com address, and nothing else ever is."""
    tenant = f"e2e-{uuid.uuid4()}"
    return tenant, f"{tenant}@example.com"


def require_consumer():
    # A command published with nobody consuming would wait in the queue and make its account after the run cleaned up.
    for queue, component in ((QUEUE, "Windlet.Accounting"), (MARKET_QUEUE, "Windlet.Market")):
        s, r = http("GET", f"{RABBIT}/api/queues/%2F/{queue}", auth="guest:guest")
        if s != 200 or not r.get("consumers"):
            fail(f"{component} is not consuming {queue} (start the testbed first): {s} {r if s != 200 else 'consumers=0'}")


def delete_by_query(query, index=INDEX, es=None):
    es = es or ES
    http("POST", f"{es}/{index}/_refresh")
    s, r = http("POST", f"{es}/{index}/_delete_by_query?refresh=true", {"query": query})
    if s == 404:
        return 0
    if s != 200 or not isinstance(r, dict):
        return None
    return r.get("deleted", 0)


def delete_partition(partition):
    return delete_by_query({"term": {"partition.keyword": partition}})


def delete_telemetry(tenant):
    """What the telemetry store keeps of the account: its nodes' latest readings (a document per node, by its tenantId), their
    devices' history (by the nodes' ids), its jobs' logs and their training lines (by its tenantId); None when any could not be deleted."""
    http("POST", f"{TELEMETRY_ES}/{TELEMETRY_INDEX}/_refresh")
    s, r = http("POST", f"{TELEMETRY_ES}/{TELEMETRY_INDEX}/_search?size=1000", {"query": {"term": {"tenantId": tenant}}, "_source": False})
    nodes = [h["_id"] for h in r["hits"]["hits"]] if s == 200 and isinstance(r, dict) else [] if s == 404 else None
    if nodes is None:
        return None
    total = 0
    for query, index in (({"term": {"tenantId": tenant}}, TELEMETRY_INDEX), ({"terms": {"nodeId": nodes}}, HISTORY_STREAM), ({"term": {"tenantId": tenant}}, LOGS_STREAM), ({"term": {"tenantId": tenant}}, TRAINING_STREAM), ({"term": {"tenantId": tenant}}, KEY_USES_STREAM)):
        if index == HISTORY_STREAM and not nodes:
            continue
        deleted = delete_by_query(query, index, TELEMETRY_ES)
        if deleted is None:
            return None
        total += deleted
    return total


def drain_telemetry():
    """Whether the telemetry's queues were read to their end within 30 s each, so nothing still queued lands after a cleanup."""
    for queue in TELEMETRY_QUEUES:
        for _ in range(30):
            try:
                s, q = http("GET", f"{RABBIT}/api/queues/%2F/{queue}", auth="guest:guest")
            except Exception:
                break
            if s != 200 or not isinstance(q, dict) or (q.get("messages") or 0) == 0:
                break
            time.sleep(1)
        else:
            return False
    return True


def delete_readings(tenant):
    """The account's telemetry (delete_telemetry), once the telemetry's queues are read to their end, so nothing still queued
    lands after it; None when it could not be deleted, or a queue was still not read after 30 s (the telemetry stopped: what it
    holds would land after the cleanup)."""
    return delete_telemetry(tenant) if drain_telemetry() else None


def delete_registration(registration_id):
    return delete_by_query({"bool": {"filter": [{"term": {"partition.keyword": PLATFORM}}, {"term": {"id.keyword": registration_id}}]}})


def delete_invitations(workspace):
    """A workspace's invitations, in the platform's partition because their person may have no account: they go by the workspace they name."""
    return delete_by_query({"bool": {"filter": [{"term": {"partition.keyword": PLATFORM}}, {"term": {"docType.keyword": "Invitation"}}, {"term": {"workspaceId.keyword": workspace}}]}})


def lane_workspaces():
    """The ids of the workspaces a lane's person owns, or was invited to by one: a workspace's id is a plain uuid, so only its people say whose it is."""
    http("POST", f"{ES}/{INDEX}/_refresh")
    s, r = http("POST", f"{ES}/{INDEX}/_search?size=500",
                {"query": {"bool": {"should": [
                    {"bool": {"filter": [{"term": {"docType.keyword": "Account"}}, {"term": {"kind.keyword": "workspace"}}, {"prefix": {"ownerId.keyword": "e2e-"}}]}},
                    {"bool": {"filter": [{"term": {"docType.keyword": "Invitation"}}, {"prefix": {"invitedBy.keyword": "e2e-"}}]}}], "minimum_should_match": 1}},
                 "_source": ["docType", "id", "workspaceId"]})
    if s == 404:
        return set()
    if s != 200 or not isinstance(r, dict):
        return None
    return {h["_source"]["id"] if h["_source"]["docType"] == "Account" else h["_source"].get("workspaceId") for h in r["hits"]["hits"]} - {None}


def market_documents(partition):
    """The account's orders and nodes in the index, as (docType, id, name); None when the index could not say."""
    http("POST", f"{ES}/{INDEX}/_refresh")
    s, r = http("POST", f"{ES}/{INDEX}/_search?size=1000",
                {"query": {"bool": {"filter": [{"term": {"partition.keyword": partition}}, {"terms": {"docType.keyword": ["Order", "Node"]}}]}},
                 "_source": ["docType", "id", "name"]})
    if s == 404:
        return []
    if s != 200 or not isinstance(r, dict):
        return None
    return [(h["_source"]["docType"], h["_source"]["id"], h["_source"].get("name")) for h in r["hits"]["hits"] if h["_source"].get("id")]


def revoke_node_key(tenant, name):
    """The node's key revoked through the API, as the person would: the market then places nothing on it. The status, or the error."""
    envelope = {"specversion": "1.0", "id": str(uuid.uuid4()), "source": "windlet-testbed", "type": "RevokeNodeKey",
                "datacontenttype": "application/json", "dataschema": f"{API}/api/best/tenants/{tenant}/commands/revoke-node-key/1.0",
                "data": {"TenantId": tenant, "Node": name}}
    try:
        s, _ = http("POST", f"{API}/api/best/tenants/{tenant}/commands", envelope,
                    headers={"Content-Type": "application/cloudevents+json", "X-Api-Key": PLATFORM_KEY})
        return s
    except Exception as e:
        return f"{type(e).__name__}"


def tombstoned(stream):
    s, _ = http("GET", f"{KURRENT}/streams/{urllib.parse.quote(stream, safe='')}/head", headers=ATOM, auth="admin:changeit")
    return s in (404, 410)


def labelled_registrations(prefix):
    """The ids of the registrations whose label starts with `prefix` (an e2e account names its own); None when the index could not say."""
    http("POST", f"{ES}/{INDEX}/_refresh")
    s, r = http("POST", f"{ES}/{INDEX}/_search?size=500",
                {"query": {"bool": {"filter": [{"term": {"partition.keyword": PLATFORM}}, {"term": {"docType.keyword": "Registration"}},
                                               {"prefix": {"agentLabel.keyword": prefix}}]}}, "_source": ["id", "agentLabel"]})
    if s == 404:
        return {}
    if s != 200 or not isinstance(r, dict):
        return None
    return {h["_source"]["id"]: h["_source"].get("agentLabel", "") for h in r["hits"]["hits"] if h["_source"].get("id")}


def sweep():
    """The e2e accounts and registrations a Synchroniser restart folded back after their run tombstoned them, with their orders' and nodes' market streams."""
    s, r = http("POST", f"{ES}/{INDEX}/_search?size=0",
                {"query": {"prefix": {"partition.keyword": "e2e-"}}, "aggs": {"p": {"terms": {"field": "partition.keyword", "size": 500}}}})
    if s == 404:
        return
    if s != 200:
        fail(f"could not list the leftover e2e accounts: {s} {r}")
    for bucket in r["aggregations"]["p"]["buckets"]:
        partition = bucket["key"]
        if tombstoned(f"WindletAccounting-ManagingAccount-{partition}"):
            # Its orders' and nodes' market streams go too, so an order its run left open ends for good (Windlet.Ui#186).
            for kind, mid, _ in market_documents(partition) or []:
                stream = f"WindletMarket-{'Ordering' if kind == 'Order' else 'Hosting'}-{mid}"
                if not tombstoned(stream):
                    http("DELETE", f"{KURRENT}/streams/{urllib.parse.quote(stream, safe='')}", headers={"ES-HardDelete": "true"}, auth="admin:changeit")
            print(f"swept {delete_partition(partition)} document(s) of {partition}, folded back after its run")
    # A lane's workspace folded back: its partition is a plain uuid and its invitations are the platform's.
    for workspace in lane_workspaces() or set():
        if tombstoned(f"WindletAccounting-ManagingAccount-{workspace}"):
            print(f"swept {delete_partition(workspace)} document(s) and {delete_invitations(workspace)} invitation(s) of workspace {workspace}, folded back after its run")
    # A node's readings that landed after its run's cleanup: its account's stream is tombstoned.
    s, r = http("POST", f"{TELEMETRY_ES}/{TELEMETRY_INDEX}/_search?size=0",
                {"query": {"prefix": {"tenantId": "e2e-"}}, "aggs": {"t": {"terms": {"field": "tenantId", "size": 500}}}})
    if s == 200 and isinstance(r, dict):
        for bucket in r["aggregations"]["t"]["buckets"]:
            if tombstoned(f"WindletAccounting-ManagingAccount-{bucket['key']}"):
                print(f"swept {delete_telemetry(bucket['key'])} telemetry document(s) of {bucket['key']}")
    # A lane's registration names its account in its label (`e2e-<uuid> ...`), since its id is a fresh uuid: it goes once its
    # own stream or its account's is tombstoned (one that landed after its run's cleanup).
    for rid, label in (labelled_registrations("e2e-") or {}).items():
        account = E2E_ACCOUNT.match(label)
        if not account:
            continue  # a label that only looks like a lane's is a person's own registration
        stream = f"WindletAccounting-Registering-{rid}"
        if not tombstoned(stream) and tombstoned(f"WindletAccounting-ManagingAccount-{account.group(0)}"):
            http("DELETE", f"{KURRENT}/streams/{urllib.parse.quote(stream, safe='')}", headers={"ES-HardDelete": "true"}, auth="admin:changeit")
        if tombstoned(stream):
            print(f"swept {delete_registration(rid)} registration document(s) of an e2e run")


def kurrent_time(entry):
    try:
        return datetime.fromisoformat(entry["updated"][:26].rstrip("Z") + "+00:00")
    except (KeyError, TypeError, ValueError):
        return None


def kurrent_now():
    # The store's own clock (its newest event), so the walk back to the run's start never compares two machines' clocks;
    # None when the store could not be read.
    try:
        s, page = http("GET", f"{KURRENT}/streams/%24all/head/backward/1", headers=ATOM, auth="admin:changeit")
    except Exception:
        return None
    if s != 200 or not isinstance(page, dict):
        return None
    entries = page.get("entries") or []
    return kurrent_time(entries[0]) if entries else datetime(1970, 1, 1, tzinfo=timezone.utc)


def end_cleanup(who, problems):
    """A cleanup that could not finish ends the run red, from atexit too, where sys.exit would be ignored."""
    if problems:
        print(f"CLEANUP RED: {who} may still stand: " + "; ".join(problems))
        sys.stdout.flush()
        os._exit(1)


class Cleanup:
    """THE RULE for one run: made before the run's first command, `run` registered with atexit once the account exists."""

    def __init__(self, tenant, walk=True):
        """walk: find the run's streams by walking $all back to its start; off, the streams it names alone go."""
        self.tenant = tenant
        self.registrations = set()
        self.named = set()
        self.walk = walk
        started = kurrent_now() if walk else None
        self.started = started - timedelta(seconds=5) if started else None

    def since_account(self):
        """The walk for a cleanup handed an account after its run (`e2e_support.py cleanup`): back to the account's first event,
        so the orders it placed go by their tenant-id too and are folded before its documents go (Windlet.Ui#186)."""
        try:
            s, page = http("GET", f"{KURRENT}/streams/WindletAccounting-ManagingAccount-{self.tenant}/0/forward/1", headers=ATOM, auth="admin:changeit")
        except Exception:
            return
        first = kurrent_time(page["entries"][-1]) if s == 200 and isinstance(page, dict) and page.get("entries") else None
        if first is not None:
            self.walk, self.started = True, first - timedelta(seconds=5)

    def stream(self, name):
        """A stream of the run's the account's name does not lead to: it goes with the account."""
        self.named.add(name)

    def registration(self, registration_id):
        """A registration the run opened: its stream and its document go with the account."""
        self.registrations.add(registration_id)

    def _run_streams(self):
        # The run's other streams, walking $all back from its head to the store's time when the run started: the account's
        # WindletAccounting streams by name, and its orders' and nodes' WindletMarket streams by their events' tenant-id
        # (Windlet.Ui#186); None when the walk could not finish.
        if self.started is None:
            return None
        streams, url = set(), f"{KURRENT}/streams/%24all/head/backward/500?embed=body"
        self.market_streams = set()
        for _ in range(200):
            try:
                s, page = http("GET", url, headers=ATOM, auth="admin:changeit")
            except Exception:
                return None
            if s != 200:
                return None
            for e in page.get("entries", []):
                sid = e.get("title", "").split("@", 1)[-1]
                if sid.startswith("WindletAccounting-") and sid.endswith(self.tenant):
                    streams.add(sid)
                if sid.startswith("WindletMarket-") and self._of_tenant(e):
                    streams.add(sid)
                    self.market_streams.add(sid)
                when = kurrent_time(e)
                if when and when < self.started:
                    return streams
            nxt = [l["uri"] for l in page.get("links", []) if l.get("relation") == "next"]
            if not nxt:
                return streams
            url = nxt[0] if "embed=" in nxt[0] else nxt[0] + "?embed=body"
        return None

    def _of_tenant(self, entry):
        try:
            meta = json.loads(entry.get("metaData") or "{}")
        except (TypeError, ValueError):
            return False
        return isinstance(meta, dict) and meta.get("tenant-id") == self.tenant

    def _folded(self, market_streams, seconds=30):
        # The market streams whose document the index does not hold yet, after waiting up to `seconds` for the Synchroniser:
        # a document deleted before it is folded would land after the cleanup.
        ids = {sid.split("-", 2)[2] for sid in market_streams}
        deadline = time.time() + seconds
        while True:
            held = market_documents(self.tenant)
            missing = ids - {mid for _, mid, _ in held} if held is not None else ids
            if not missing or time.time() >= deadline:
                return missing
            time.sleep(1)

    def run(self):
        if os.environ.get("KEEP") == "1":
            print(f"KEEP=1: {self.tenant} left standing")
            return
        end_cleanup(self.tenant, self.tidy())

    def tidy(self):
        """Everything of the run gone, each step tried on its own; what could not go, in words. A lane with several accounts calls this for each, then `end_cleanup`."""
        problems = []
        try:
            found = labelled_registrations(self.tenant)
        except Exception:
            found = None
        if found is None:
            problems.append("the index could not list the registrations labelled with the account")
        else:
            self.registrations |= set(found)
        # The account stream by name whatever the walk finds, so a walk that fails still tombstones the account; each step is
        # tried on its own, so one that fails does not leave the others undone.
        streams = {f"WindletAccounting-ManagingAccount-{self.tenant}", f"WindletAccounting-Funding-{self.tenant}"} | {f"WindletAccounting-Registering-{r}" for r in self.registrations}
        # The market's streams are named by the order's and the node's ids, which the index holds under the account.
        try:
            market = market_documents(self.tenant)
        except Exception:
            market = None
        if market is None:
            problems.append("the index could not list the account's orders and nodes, so their market streams may still stand")
        else:
            for kind, mid, name in market:
                if kind == "Node" and name:
                    # Not a failure when it does not answer: the market forgets a node whose stream is gone once it is silent.
                    print(f"revoked node {name}'s key: {revoke_node_key(self.tenant, name)}")
                streams.add(f"WindletMarket-{'Ordering' if kind == 'Order' else 'Hosting'}-{mid}")
        try:
            walked = self._run_streams() if self.walk else set()
        except Exception:
            walked = None
        if walked is None:
            problems.append("could not walk $all back to the run's start, so only the streams it named were tombstoned")
        else:
            streams |= walked
        streams |= self.named
        for sid in sorted(streams):
            try:
                s, _ = http("DELETE", f"{KURRENT}/streams/{urllib.parse.quote(sid, safe='')}", headers={"ES-HardDelete": "true"}, auth="admin:changeit")
            except Exception as e:
                s = f"{type(e).__name__}: {e}"
            # A registration id is a secret until claimed: the log names the stream's kind, not the id.
            shown = sid.rsplit("-", 5)[0] + "-<registration>" if sid.startswith("WindletAccounting-Registering-") else sid
            print(f"tombstoned {shown}: {s}")
            if s not in (204, 404, 410):
                problems.append(f"{shown} answered {s} to its tombstone")
        try:
            unfolded = self._folded(getattr(self, "market_streams", set()))
        except Exception:
            unfolded = {"(the index could not be read)"}
        if unfolded:
            problems.append(f"the Synchroniser had not folded {len(unfolded)} of the run's market streams within 30 s, so their documents may land after this cleanup: {sorted(unfolded)[:3]}")
        try:
            deleted = delete_partition(self.tenant)
        except Exception:
            deleted = None
        if deleted is None:
            problems.append(f"the index did not delete {self.tenant}'s documents")
        else:
            print(f"deleted {deleted} document(s) of {self.tenant}")
        # Last, once the telemetry's queue is read, so a reading queued before the key was revoked goes too.
        try:
            readings = delete_readings(self.tenant)
        except Exception:
            readings = None
        if readings is None:
            problems.append(f"the telemetry did not read its queues within 30 s, or its store did not delete {self.tenant}'s readings and logs")
        else:
            print(f"deleted {readings} telemetry document(s) of {self.tenant}")
        for rid in sorted(self.registrations):
            try:
                gone = delete_registration(rid)
            except Exception:
                gone = None
            if gone is None:
                problems.append("the index did not delete a registration's document")
            else:
                print(f"deleted {gone} registration document(s)")
        return problems


if __name__ == "__main__":
    # A lane in another language (scripts/fake-node.ps1) asks here before it makes its account, and hands it here once done.
    if sys.argv[1:] == ["ready"]:
        require_consumer()
        sweep()
        print("READY")
        sys.exit(0)
    if len(sys.argv) < 3 or sys.argv[1] != "cleanup" or not sys.argv[2].startswith("e2e-"):
        print("usage: e2e_support.py ready | cleanup <e2e-account> [<registration id> ...]")
        sys.exit(2)
    run = Cleanup(sys.argv[2], walk=False)  # the caller names what it made; the account stream goes by name
    run.since_account()
    for rid in sys.argv[3:]:
        run.registration(rid)
    run.run()
    print("CLEANUP GREEN")


class Docker:
    """docker on a config of the run's own, reaching the engine the person's docker reaches: a lane's logins stay out of theirs."""

    def __init__(self):
        self.config = tempfile.mkdtemp(prefix="windlet-e2e-docker-")
        engine = subprocess.run(["docker", "context", "inspect", "--format", "{{.Endpoints.docker.Host}}"], capture_output=True, text=True).stdout.strip()
        with open(os.path.join(self.config, "config.json"), "w", encoding="utf-8") as f:
            json.dump({}, f)
        self.env = {**os.environ, "DOCKER_CONFIG": self.config, **({"DOCKER_HOST": engine} if engine else {})}
        self.tags = []

    def __call__(self, *args, stdin=None):
        p = subprocess.run(["docker", *args], input=stdin, capture_output=True, text=True, env=self.env, timeout=300)
        return p.returncode, (p.stdout + p.stderr).strip()

    def tag(self, source, target):
        self.tags.append(target)
        return self("tag", source, target)

    def forget(self):
        """The run's local tags and its config, logins included, each tried on its own. Answers what could not go."""
        problems = []
        for tag in self.tags:
            try:
                self("rmi", "-f", tag)
                if self("image", "inspect", tag)[0] == 0:
                    problems.append(f"the tag {tag} still stands")
            except Exception as e:
                problems.append(f"the tag {tag} could not be removed: {e}")
        shutil.rmtree(self.config, ignore_errors=True)
        if os.path.exists(self.config):
            problems.append("the run's docker config, with its logins, still stands")
        return problems


def remove_repositories(*paths):
    """Repositories off the testbed registry's own disk (a namespace's whole folder, or one repository), then the layers nothing else uses.
    Answers what went wrong, or None."""
    for cmd in [["rm", "-rf", *[f"/var/lib/registry/docker/registry/v2/repositories/{path}" for path in paths]],
                ["registry", "garbage-collect", "--delete-untagged", "/etc/distribution/config.yml"]]:
        p = subprocess.run(["docker", "exec", REGISTRY_CONTAINER, *cmd], capture_output=True, text=True)
        if p.returncode != 0:
            return (p.stdout + p.stderr).strip()[-300:]
    return None
