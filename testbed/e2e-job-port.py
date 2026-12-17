"""AN ORDER THAT ANSWERS ON A PORT (Windlet.Ui#104): through the API, Windlet.Market, Windlet.Synchroniser, Windlet.Telemetry, market-pm and Windlet.Gateway.

A throwaway account is onboarded and keyed through the bus, and a node of its own that offers no port is brought up, which this lane
plays with its key. run-job refuses a Port a job cannot bind, a Port with no DiskBytes, an Endpoint of the caller's and an id in capitals,
each naming the field. An order with a port is left queued by market-pm on that node, and ends unplaced once the platform's queue wait (market.queue_wait_seconds, set to 60 s for the run) is over, with nothing
billed. A second node holds a tunnel to the real gateway (the lane speaks its yamux itself, as Windlet.Node does) at the address the
readings' answer names, and says JobPort: get-nodes says it gives one, the next order with a port is placed on it alone, and the
JobPlaced it hears carries the port and never the address. JobStarted, then JobListening told by the node: the account hears the endpoint
on its stream and reads it on get-orders. A caller then reaches the job through the gateway: the answer streams, and the key never
reaches the node. No key, another account's key and a revoked key are refused, and the address stops when the order ends. What the door
and the engine do is the node's, on its fakes in its own gate; this lane proves neither. Free, about two minutes.

    python Windlet.Api/testbed/e2e-job-port.py           (KEEP=1 leaves the account standing)
    CONTRACT=3 python Windlet.Api/testbed/e2e-job-port.py   (the nodes speak contract 3 and the tunnel is windlet-node member's, Windlet.Ui#284)

THE RULE: the run cleans up after itself, whatever happens (atexit): the account, its nodes and its orders (`e2e_support.Cleanup`)
"""
import atexit
import datetime
import hashlib
import http.client
import json
import os
import socket
import struct
import threading
import time
import urllib.parse
import uuid

from e2e_support import API, ES, INDEX, MARKET_QUEUE, QUEUE, RABBIT, Cleanup, fail, http as call, new_account, queue_wait, require_consumer, sweep

GATEWAY = ("127.0.0.1", 5194)
CONTRACT = int(os.environ.get("CONTRACT", "2"))
TUNNEL = "windlet-node-member-tunnel" if CONTRACT >= 3 else "windlet-tunnel"
DOMAIN = "localhost:5194"
EXPIRES_IN = 60
KEY_BOUND = 2

DATA, WINDOW, PING, GO_AWAY = 0, 1, 2, 3
SYN, ACK, FIN, RST = 1, 2, 4, 8

last_ms = 0


def stamp():
    global last_ms
    last_ms = max(int(time.time() * 1000), last_ms + 1)
    return time.strftime("%Y-%m-%dT%H:%M:%S", time.gmtime(last_ms // 1000)) + f".{last_ms % 1000:03d}Z"


def publish(kind, schema, data, source="accounting", queue=QUEUE):
    envelope = {"Id": str(uuid.uuid4()), "Time": stamp(), "Type": kind, "Source": source, "DataSchema": schema, "DataContentType": "application/json", "Data": data}
    s, r = call("POST", f"{RABBIT}/api/exchanges/%2F/amq.default/publish",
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


def search(tenant, *terms):
    call("POST", f"{ES}/{INDEX}/_refresh")
    s, r = call("POST", f"{ES}/{INDEX}/_search?size=1", {"query": {"bool": {"filter": [{"term": {"partition.keyword": tenant}}, *terms]}}})
    hits = r["hits"]["hits"] if s == 200 else []
    return hits[0]["_source"] if hits else None


def account_key_is(tenant, key_hash):
    s = call("GET", f"{ES}/{INDEX}/_doc/{urllib.parse.quote(tenant + ':' + tenant, safe='')}")
    return s[0] == 200 and key_hash in (s[1]["_source"].get("keyHashes") or [])


def new_key(tenant):
    key = uuid.uuid4().hex + uuid.uuid4().hex
    key_hash = hashlib.sha256(key.encode()).hexdigest()
    publish("GenerateApiKey", "generate-api-key/1.0", {"TenantId": tenant, "Hash": key_hash})
    eventually(f"{tenant} keyed", lambda: account_key_is(tenant, key_hash))
    return key


def keyed_account():
    tenant, email = new_account()
    atexit.register(Cleanup(tenant).run)
    publish("OnboardIndividual", "onboard-individual/1.0", {"UserId": tenant, "Email": email})
    return tenant, new_key(tenant)


def send(tenant, schema, kind, data, key):
    envelope = {"specversion": "1.0", "id": str(uuid.uuid4()), "source": "e2e-job-port", "type": kind,
                "datacontenttype": "application/json", "dataschema": f"{schema}/1.0", "data": data}
    return call("POST", f"{API}/api/best/tenants/{tenant}/commands", envelope, headers={"X-Api-Key": key, "Content-Type": "application/cloudevents+json"})


def command(tenant, schema, kind, data, key):
    s, r = send(tenant, schema, kind, data, key)
    if s != 201:
        fail(f"{schema} answered {s}: {str(r)[:400]}")
    return r


def query(tenant, path, key):
    return call("GET", f"{API}/api/best/tenants/{tenant}/queries/{path}", headers={"X-Api-Key": key})


def keyed_node(tenant, name):
    key = uuid.uuid4().hex + uuid.uuid4().hex
    key_hash = hashlib.sha256(key.encode()).hexdigest()
    publish("RegisterNode", "register-node/1.0", {"TenantId": tenant, "Name": name, "KeyHash": key_hash}, source="market", queue=MARKET_QUEUE)
    node = eventually(f"node {name} keyed", lambda: (d := search(tenant, {"term": {"docType.keyword": "Node"}}, {"term": {"name.keyword": name}})) and d.get("keyHash") == key_hash and d)
    return node["id"], key


def readings(tenant, name, key, port):
    device = {"id": "GPU-e2e-0", "vendor": "nvidia", "name": "NVIDIA A100 80GB PCIe", "memory": {"total_bytes": 80 << 30, "free_bytes": 80 << 30},
              "compute": [{"api": "cuda", "version": "13.0"}], "slicing": "none", "isolation": "user-namespace", "availability": {"state": "free"}}
    said = {"TenantId": tenant, "Node": name, "Driver": "580.95", "Contract": CONTRACT, "Devices": [device], "HostMemoryBytes": 200 << 30, "FreeDiskBytes": 500 << 30, "JobNetwork": True}
    if port:
        said["JobPort"] = True
    return command(tenant, "report-readings", "ReportReadings", said, key)


def up(tenant, name, node_id, key, port):
    answered = readings(tenant, name, key, port)
    eventually(f"{name} up (is market-pm running?)", lambda: (d := search(tenant, {"term": {"id.keyword": node_id}})) and d.get("state") == "up")
    return answered


def fact(kind, order, name, data=None):
    return {"specversion": "1.0", "id": str(uuid.uuid4()), "source": f"windlet-node/{name}", "type": kind,
            "time": datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"), "datacontenttype": "application/json",
            "correlationid": order, "data": {"job": order, "order": order, **(data or {})}}


def order_doc(tenant, order):
    return search(tenant, {"term": {"docType.keyword": "Order"}}, {"term": {"id.keyword": order}})


def order_read(tenant, order, key):
    s, r = query(tenant, "get-orders", key)
    return next((o for o in r["orders"] if o["order"] == order), None) if s == 200 else None


def told(tenant, kind, order, key):
    s, r = call("GET", f"{API}/api/best/tenants/{tenant}/events?type={kind}&correlationid={order}", headers={"X-Api-Key": key})
    return (r.get("events") or [None])[0] if s == 200 and isinstance(r, dict) else None


def refused(tenant, key, field, order=None, **fields):
    data = {"CorrelationId": order or str(uuid.uuid4()), "TenantId": tenant, "Model": "NVIDIA A100 80GB PCIe", "Image": "ollama/ollama", "DeadlineSeconds": 600, **fields}
    s, r = send(tenant, "run-job", "RunJob", data, key)
    if s != 400 or field not in json.dumps(r):
        fail(f"run-job with {fields} answered {s}, not a refusal naming {field}: {str(r)[:400]}")
    print(f"ok: {fields} refused, naming {field}")


class Tunnel:
    """The node's end of the tunnel: the gateway opens a yamux stream per request, its first line the order, then the caller's HTTP/1.1."""

    def __init__(self, key):
        self.seen = []
        self.running = set()
        self.streams = {}
        self.lock = threading.Lock()
        self.socket = socket.create_connection(GATEWAY, timeout=30)
        self.socket.sendall(f"GET / HTTP/1.1\r\nHost: tunnel.{DOMAIN}\r\nX-Api-Key: {key}\r\nConnection: upgrade\r\nUpgrade: {TUNNEL}\r\n\r\n".encode())
        head = b""
        while not head.endswith(b"\r\n\r\n"):
            byte = self.socket.recv(1)
            if not byte:
                break
            head += byte
        if not head.startswith(b"HTTP/1.1 101"):
            fail(f"the gateway did not open the tunnel: {head[:200]}")
        if f"upgrade: {TUNNEL}\r\n" not in head.decode(errors="replace").lower():
            fail(f"the gateway answered another name than {TUNNEL}: {head[:200]}")
        self.socket.settimeout(None)
        threading.Thread(target=self.read, daemon=True).start()

    def frame(self, kind, flags, stream, length, payload=b""):
        with self.lock:
            self.socket.sendall(struct.pack(">BBHII", 0, kind, flags, stream, length) + payload)

    def exactly(self, count):
        read = b""
        while len(read) < count:
            part = self.socket.recv(count - len(read))
            if not part:
                raise ConnectionError
            read += part
        return read

    def read(self):
        try:
            while True:
                _, kind, flags, stream, length = struct.unpack(">BBHII", self.exactly(12))
                if kind == PING:
                    if flags & SYN:
                        self.frame(PING, ACK, 0, length)
                    continue
                if kind == GO_AWAY:
                    return
                if flags & SYN:
                    self.frame(WINDOW, ACK, stream, 0)
                    self.streams[stream] = b""
                if kind == DATA and length:
                    self.streams[stream] = self.streams.get(stream, b"") + self.exactly(length)
                    self.frame(WINDOW, 0, stream, length)
                    if b"\r\n\r\n" in self.streams[stream]:
                        threading.Thread(target=self.answer, args=(stream, self.streams.pop(stream)), daemon=True).start()
        except (ConnectionError, OSError):
            pass

    def answer(self, stream, asked):
        order, _, request = asked.partition(b"\n")
        order = order.decode()
        self.seen.append((order, request.decode(errors="replace")))
        if order not in self.running:
            self.frame(WINDOW, RST, stream, 0)
            return
        self.write(stream, b"HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nTransfer-Encoding: chunked\r\n\r\n")
        for word in (b"one ", b"two ", b"three"):
            self.write(stream, b"%x\r\n%s\r\n" % (len(word), word))
            time.sleep(0.5)
        self.write(stream, b"0\r\n\r\n")
        self.frame(WINDOW, FIN, stream, 0)

    def write(self, stream, payload):
        self.frame(DATA, 0, stream, len(payload), payload)

    def close(self):
        self.socket.close()


def caller(order, key, bearer=False):
    """A renter's request to the order's address: the status, and each part of the answer with when it came."""
    connection = http.client.HTTPConnection(*GATEWAY, timeout=30)
    headers = {"Host": f"{order}.{DOMAIN}"}
    if key:
        headers.update({"Authorization": f"Bearer {key}"} if bearer else {"X-Api-Key": key})
    connection.request("GET", "/api/ask", headers=headers)
    answer = connection.getresponse()
    parts = []
    while part := answer.read1(1024):
        parts.append((part, time.time()))
    connection.close()
    return answer.status, parts


require_consumer()
sweep()
try:
    socket.create_connection(GATEWAY, timeout=3).close()
except OSError:
    fail("nothing listens on 5194: start the testbed's gateway (testbed/restart-component.ps1 gateway)")

owner, owner_key = keyed_account()
s, menu = query(owner, "get-menu", owner_key)
if s != 200 or "job_port" not in menu or not menu["job_port"].get("relay_gib_per_order"):
    fail(f"get-menu does not say what Port gives: {s} {str(menu)[:400]}")
disk = min(20 << 30, menu.get("max_disk_bytes") or 20 << 30)

closed_id, closed_key = keyed_node(owner, "e2e-port-none")
up(owner, "e2e-port-none", closed_id, closed_key, False)
# The market marks the node up before the telemetry index serves the card its readings report, which run-job's Model is checked against.
eventually("the node's card in get-menu's own_models", lambda: any(m.get("model") == "NVIDIA A100 80GB PCIe" for m in (query(owner, "get-menu", owner_key)[1] or {}).get("own_models", [])))
print("ok: a node up that offers a network and no port")

refused(owner, owner_key, "Port", Port=80, DiskBytes=disk)
refused(owner, owner_key, "Port", Port=65536, DiskBytes=disk)
refused(owner, owner_key, "DiskBytes", Port=8080)
refused(owner, owner_key, "Endpoint", Port=8080, DiskBytes=disk, Endpoint="https://elsewhere.example")
refused(owner, owner_key, "CorrelationId", order=str(uuid.uuid4()).upper(), Port=8080, DiskBytes=disk)

queue_wait(EXPIRES_IN, "e2e-job-port")
unplaced = str(uuid.uuid4())
command(owner, "run-job", "RunJob", {"CorrelationId": unplaced, "TenantId": owner, "Model": "NVIDIA A100 80GB PCIe", "Image": "ollama/ollama", "DeadlineSeconds": EXPIRES_IN, "Port": 11434, "DiskBytes": disk}, owner_key)
ended = eventually("the order nothing can take ending once its queue wait is over", lambda: (o := order_read(owner, unplaced, owner_key)) and o["phase"] == "ended" and o, seconds=EXPIRES_IN + 60)
s, usage = query(owner, "get-usage", owner_key)
if ended["outcome"] != "failed" or ended.get("started_at") or s != 200 or unplaced in json.dumps(usage):
    fail(f"an order nothing could take did not end unstarted, with nothing on the account's usage: {ended} {str(usage)[:300]}")
if (order_doc(owner, unplaced) or {}).get("nodeId") or told(owner, "JobPlaced", unplaced, closed_key):
    fail("an order with a port was placed on a node that offers none")
print("ok: an order with a port, on a market with no such node, ended unplaced at no charge and was never placed")

open_id, open_key = keyed_node(owner, "e2e-port-open")
answered = readings(owner, "e2e-port-open", open_key, False)
if (answered.get("answer") or {}).get("tunnel") != f"http://tunnel.{DOMAIN}":
    fail(f"the readings' answer does not name the tunnel: {str(answered)[:400]}")
tunnel = Tunnel(open_key)
atexit.register(tunnel.close)
print("ok: the readings' answer names the tunnel, and the gateway let the node's key hold it")
up(owner, "e2e-port-open", open_id, open_key, True)
eventually("get-nodes saying e2e-port-open gives it", lambda: any(n["name"] == "e2e-port-open" and n.get("job_port") for n in query(owner, "get-nodes", owner_key)[1].get("nodes", [])))
print("ok: get-nodes says the second node offers ports")

order = str(uuid.uuid4())
command(owner, "run-job", "RunJob", {"CorrelationId": order, "TenantId": owner, "Model": "NVIDIA A100 80GB PCIe", "Image": "ollama/ollama", "DeadlineSeconds": 600, "Port": 11434, "DiskBytes": disk}, owner_key)
placed_on = eventually("market-pm placing the order with a port", lambda: (d := order_doc(owner, order)) and d.get("nodeId"))
if placed_on != open_id:
    fail("an order with a port went to the node that offers none")
placed = eventually("the node told JobPlaced", lambda: told(owner, "JobPlaced", order, open_key))
if placed.get("data", {}).get("port") != 11434 or "localhost:5194" in json.dumps(placed):
    fail(f"the node should hear the port and never the address: {str(placed)[:400]}")
print("ok: the order placed on the node that offers ports; its node heard the port and not the address")

command(owner, "report-facts", "ReportFacts", {"TenantId": owner, "Node": "e2e-port-open", "Facts": [fact("JobStarted", order, "e2e-port-open")]}, open_key)
eventually("the order running", lambda: (o := order_read(owner, order, owner_key)) and o["phase"] == "running")
if order_read(owner, order, owner_key)["endpoint"] is not None:
    fail("get-orders gives an address before the job answers")
endpoint = f"http://{order}.{DOMAIN}"
tunnel.running.add(order)
command(owner, "report-facts", "ReportFacts", {"TenantId": owner, "Node": "e2e-port-open", "Facts": [fact("JobListening", order, "e2e-port-open", {"port": 11434})]}, open_key)
listening = eventually("the account told JobListening", lambda: told(owner, "JobListening", order, owner_key))
if listening.get("data", {}).get("endpoint") != endpoint:
    fail(f"the stream does not carry the endpoint: {str(listening)[:400]}")
eventually("get-orders giving the endpoint", lambda: order_read(owner, order, owner_key)["endpoint"] == endpoint)
print("ok: the account read the address off its stream and get-orders")

status, parts = caller(order, owner_key)
if status != 200 or b"".join(p for p, _ in parts) != b"one two three":
    fail(f"the job's answer did not come through the gateway: {status} {parts}")
if parts[-1][1] - parts[0][1] < 0.5:
    fail(f"the answer came all at once, not as the job wrote it: {parts}")
_, request = tunnel.seen[-1]
if owner_key in request or "x-api-key" in request.lower() or "authorization" in request.lower():
    fail("the caller's key reached the node")
print(f"ok: a streamed answer in {len(parts)} parts through the gateway, and the key never reached the node")

status, parts = caller(order, owner_key, bearer=True)
if status != 200 or b"".join(p for p, _ in parts) != b"one two three":
    fail(f"the key as a bearer token was not let through: {status}")
print("ok: the key as Authorization: Bearer too")

status, _ = caller(order, None)
if status != 401:
    fail(f"no key answered {status}")
print("ok: no key is refused")

other, other_key = keyed_account()
status, _ = caller(order, other_key)
if status != 404:
    fail(f"another account's key answered {status}")
status, _ = caller(str(uuid.uuid4()), owner_key)
if status != 404:
    fail(f"an order that does not exist answered {status}")
print("ok: another account's key reads the same as an order that does not exist")

status, _ = caller("not-an-order-at-all", owner_key)
if status != 404:
    fail(f"a label that is no order answered {status}: a query's own refusal would answer a stranger 503")

publish("RevokeApiKey", "revoke-api-key/1.0", {"TenantId": owner, "KeyId": hashlib.sha256(hashlib.sha256(owner_key.encode()).hexdigest().encode()).hexdigest()[:16]})
eventually("the revoked key refused, within the gateway's bound", lambda: caller(order, owner_key)[0] == 404, seconds=30)
print("ok: a revoked key stops")
owner_key = new_key(owner)
eventually("the account's new key let through", lambda: caller(order, owner_key)[0] == 200)

command(owner, "report-facts", "ReportFacts", {"TenantId": owner, "Node": "e2e-port-open", "Facts": [fact("JobFinished", order, "e2e-port-open", {"exit_code": 0})]}, open_key)
eventually("the order ended", lambda: (o := order_read(owner, order, owner_key)) and o["phase"] == "ended")
if order_read(owner, order, owner_key)["endpoint"] is not None:
    fail("get-orders still gives the address of an order that ended")
eventually("the address stopped, within the gateway's bound", lambda: caller(order, owner_key)[0] == 404, seconds=30)
print("ok: the address stops when the order ends")
print("E2E JOB PORT GREEN")
