"""THE VERDA ADAPTER BY HAND (Windlet.Ui#30, slice 2): Windlet.Fleet's host on the testbed's store and broker, with the owner's Verda
credential, renting real machines through its queue. PAID, so it runs only with PAID=1 and on the owner's word: it takes the
cheapest GPU type to be had now, up to MAX_PER_HOUR, for three machines of some minutes each, billed in steps of ten, which at the
prices of 2026-11-03 is one to two euros. It took eight minutes that day; waiting for a machine to be had can make it half an hour.

    PAID=1 python Windlet.Api/testbed/e2e-fleet-rent.py

The credential is a file of two labelled lines, client-id and client-secret, of the Verda project the machines are to be in, at
WINDLET_VERDA_CREDENTIALS (the workspace's verda-credentials.key by default). It reaches the host's environment and Verda and is
never printed. The machines are found by the testbed's own prefix, windlet-testbed-m-, so nothing else in the project is touched.

What it proves, each through the real queue, store and provider:
- a type with no capacity anywhere is refused as `no-capacity`, and leaves no script;
- a rent becomes MachineRentingV1 and a running machine that ran the startup script, which is in neither the event nor the log;
- a reconcile leaves a machine the store holds;
- a release becomes MachineReleasedV1 and takes the machine, its disk and its script;
- a create that timed out, played by the lane making the machine itself: its rent adopts it and rents no second;
- a machine no rent recorded: a reconcile leaves it inside its grace and takes all of it, with no fact, past it.

A step the market would not let it prove (every type up to MAX_PER_HOUR to be had, so none to be refused) is named after LANE GREEN.

THE RULE: the run cleans up after itself, whatever happens (atexit, and a terminate or a closed console turned into an exit): every
machine, disk and script under the prefix, then the streams and queues it made. What could not be removed is printed as NOT
REMOVED, to remove by hand. A run killed outright cannot: the next run sweeps what it left before it starts.
"""
import atexit
import base64
import json
import os
import re
import secrets
import signal
import socket
import subprocess
import sys
import tempfile
import time
import urllib.error
import urllib.request
import uuid

HERE = os.path.dirname(os.path.abspath(__file__))
WORKSPACE = os.path.abspath(os.path.join(HERE, "..", ".."))
HOST_DIR = os.path.join(WORKSPACE, "Windlet.Fleet", "src", "Host")
CREDENTIALS = os.environ.get("WINDLET_VERDA_CREDENTIALS", os.path.join(WORKSPACE, "verda-credentials.key"))
SSH_KEY = os.path.expanduser(os.environ.get("WINDLET_VERDA_SSH_IDENTITY", "~/.ssh/id_xml"))
SSH_KEY_NAME = os.environ.get("WINDLET_VERDA_SSH_KEY_NAME", "synion-worker-session")
API = "https://api.verda.com/v1"
RABBIT = "http://localhost:15672/api"
KURRENT = "http://localhost:2113"
QUEUE = "sbq-windlet-fleet"
PREFIX = "windlet-testbed-m-"
TENANT = "fleet-001"
IMAGES = ["24.04.cuda13.0.docker", "24.04.cuda12.9-v100.docker", "26.04.cuda13.1.docker"]
MAX_PER_HOUR = float(os.environ.get("MAX_PER_HOUR", "3.0"))
DISK_BYTES = 100 << 30
CLAIM_PORT = 48999  # under the system's dynamic range, where any connection may be handed it

rabbit_auth = "Basic " + base64.b64encode(b"guest:guest").decode()
store_auth = "Basic " + base64.b64encode(b"admin:changeit").decode()
started = time.time()
log_path = os.path.join(tempfile.gettempdir(), f"e2e-fleet-rent-{os.getpid()}.log")
known_hosts = os.path.join(tempfile.gettempdir(), f"e2e-fleet-rent-{os.getpid()}.hosts")
streams = []
not_proven = []
host = None
log = None
marker = secrets.token_hex(12)


def say(text):
    print(f"[{int(time.time() - started):5d}s] {text}", flush=True)


def fail(text):
    say("FAILED: " + text)
    if os.path.exists(log_path):
        for line in [l for l in host_log().splitlines() if l.startswith(("warn:", "fail:", "crit:")) or " warn: " in l or " fail: " in l][-8:]:
            say("  host: " + line[:300])
    sys.exit(1)


def credential():
    labels = {}
    with open(CREDENTIALS, encoding="utf-8-sig") as f:
        for line in f:
            m = re.match(r"^([A-Za-z_ \-]{2,30})\s*[:=]\s*(.+)$", line.strip())
            if m:
                labels[m.group(1).strip().lower()] = m.group(2).strip().strip("\"'")
    return labels["client-id"], labels["client-secret"]


client_id, client_secret = credential()
token_value, token_until = None, 0


def verda(method, path, body=None):
    """Answers (status, parsed or text). The body and the token never reach a print. A token refused is made again once, as the host does: a sweep on a dead token would delete nothing."""
    global token_value, token_until
    for _ in range(2):
        if time.time() >= token_until:
            token_value, token_until = None, 0
            status, answer = raw(method="POST", path="/oauth2/token", body={"grant_type": "client_credentials", "client_id": client_id, "client_secret": client_secret})
            if status >= 300:
                raise RuntimeError(f"a token was refused: HTTP {status}")
            token_value, token_until = answer["access_token"], time.time() + answer["expires_in"] - 60
        status, answer = raw(method, path, body)
        if status != 401:
            break
        token_until = 0
    return status, answer


def rows(path):
    """A list Verda answers, or an exception a sweep tries again: an error's body is not a list of nothing."""
    status, answer = verda("GET", path)
    if status >= 300 or not isinstance(answer, list):
        raise RuntimeError(f"reading {path.split('?')[0]}: HTTP {status}")
    return answer


def raw(method, path, body=None):
    headers = {"Content-Type": "application/json", "Accept": "application/json", "User-Agent": "windlet-e2e-fleet-rent"}
    if token_value:
        headers["Authorization"] = "Bearer " + token_value
    request = urllib.request.Request(API + path, data=None if body is None else json.dumps(body).encode(), headers=headers, method=method)
    try:
        with urllib.request.urlopen(request, timeout=60) as r:
            text = r.read().decode()
            status = r.status
    except urllib.error.HTTPError as e:
        text = e.read().decode()
        status = e.code
    try:
        return status, json.loads(text) if text else None
    except ValueError:
        return status, text


def ours(name=None):
    """What Verda holds under the prefix, or under one machine's name."""
    def mine(n):
        return n and (n.startswith(name) if name else n.startswith(PREFIX))
    instances = [i for i in rows("/instances") if mine(i.get("hostname")) and i.get("status") not in ("deleting", "discontinued", "notfound")]
    volumes = [v for v in rows("/volumes") if mine(v.get("name")) and v.get("status") not in ("deleted", "deleting", "canceled", "canceling")]
    scripts = [s for s in rows("/scripts?pageSize=100") if mine(s.get("name"))]
    return instances, volumes, scripts


def counts(name=None):
    instances, volumes, scripts = ours(name)
    return len(instances), len(volumes), len(scripts)


def rabbit(path, data=None, method=None):
    request = urllib.request.Request(RABBIT + "/" + path, data=None if data is None else json.dumps(data).encode(), method=method,
                                     headers={"Authorization": rabbit_auth, "Content-Type": "application/json"})
    with urllib.request.urlopen(request, timeout=15) as r:
        body = r.read()
    return json.loads(body) if body else None


def send(kind, schema, data):
    """A command on the fleet's queue, as the edge puts it there. Answers its id."""
    message = str(uuid.uuid4())
    routed = rabbit("exchanges/%2F/amq.default/publish", {"properties": {}, "routing_key": QUEUE, "payload_encoding": "string", "payload": json.dumps({
        "Id": message, "Time": time.strftime("%Y-%m-%dT%H:%M:%S.000Z", time.gmtime()), "Type": kind, "Source": "fleet",
        "DataSchema": schema + "/1.0", "DataContentType": "application/json", "Data": dict(data, TenantId=TENANT)})})["routed"]
    if not routed:
        fail(f"{kind} was not routed")
    return message


def stream_of(machine):
    stream = f"WindletFleet-Renting-{machine}"
    if stream not in streams:
        streams.append(stream)
    return stream


def rent(machine, machine_type, script):
    stream_of(machine)
    return send("RentMachine", "rent-machine", {"CorrelationId": machine, "Order": str(uuid.uuid4()), "Provider": "verda", "MachineType": machine_type, "DiskBytes": DISK_BYTES, "StartupScript": script})


def release(machine):
    return send("ReleaseMachine", "release-machine", {"CorrelationId": machine, "Reason": "idle"})


def reconcile(grace):
    return send("ReconcileMachines", "reconcile-machines", {"CorrelationId": str(uuid.uuid4()), "GraceSeconds": grace})


def host_log():
    with open(log_path, encoding="utf-8", errors="replace") as f:
        return f.read()


def handled(message, seconds=240):
    for _ in range(seconds):
        text = host_log()
        if f"queue: {message}" in text and f"Processed message from '{QUEUE}' queue: {message}" in text:
            return
        if f"Failed to process message from '{QUEUE}' queue: {message}" in text:
            fail(f"message {message} was dead-lettered")
        if host.poll() is not None:
            fail("the host stopped")
        time.sleep(1)
    fail(f"message {message} was not handled")


def facts(machine):
    request = urllib.request.Request(f"{KURRENT}/streams/{stream_of(machine)}?embed=body", headers={"Authorization": store_auth, "Accept": "application/vnd.eventstore.atom+json"})
    try:
        with urllib.request.urlopen(request, timeout=15) as r:
            entries = json.loads(r.read())["entries"]
    except urllib.error.HTTPError as e:
        if e.code == 404:
            return []
        raise
    return [(entry["eventType"], json.loads(entry["data"])) for entry in reversed(entries)]


def until(what, check, seconds, every=10):
    limit = time.time() + seconds
    while time.time() < limit:
        answer = check()
        if answer:
            return answer
        time.sleep(every)
    fail(f"{what}: not within {seconds}s")


def released_by_asking(machine, seconds=420):
    """As market-pm does: the release is sent again while the machine is still held."""
    limit = time.time() + seconds
    while time.time() < limit:
        handled(release(machine))
        if any(kind == "MachineReleasedV1" for kind, _ in facts(machine)):
            return [data for kind, data in facts(machine) if kind == "MachineReleasedV1"][0]
        say("  still held: what could not go is in the host's log, so the release comes again")
        time.sleep(30)
    fail(f"machine {machine}: not released within {seconds}s")


def gone(name, seconds=420):
    until(f"{name}: all of it gone", lambda: counts(name) == (0, 0, 0), seconds, 15)


def to_be_had():
    """The cheapest type to be had now, re-read each time: the only one at a location may just have been taken, or just released and not back yet."""
    types = {t["instance_type"]: t for t in verda("GET", "/instance-types?currency=eur")[1] if t["gpu"].get("number_of_gpus", 0) > 0}
    images = {n: next((i for i in IMAGES if i in t["supported_os"]), None) for n, t in types.items()}
    availability = {row["location_code"]: row["availabilities"] for row in verda("GET", "/instance-availability?is_spot=false")[1]}
    offers = sorted((float(types[n]["price_per_hour"]), n, location, images[n]) for location, names in availability.items() for n in names if n in types and images[n])
    # Up to the cap too: a type none has now may come to be had between this read and its rent.
    unavailable = sorted((float(types[n]["price_per_hour"]), n) for n in types if images[n] and float(types[n]["price_per_hour"]) <= MAX_PER_HOUR and all(n not in names for names in availability.values()))
    return [o for o in offers if o[0] <= MAX_PER_HOUR], unavailable


def made_by_hand(name, key):
    """What a create that timed out leaves: Verda acted, and the fleet never heard. Answers the machine."""
    status, script = verda("POST", "/scripts", {"name": name + "-script", "script": "#!/bin/sh\necho " + marker + " > /root/windlet-fleet-lane\n"})
    if status >= 300:
        fail(f"making a script by hand: HTTP {status}")

    def create():
        offers, _ = to_be_had()
        for _price, machine_type, location, image in offers:
            status, _ = verda("POST", "/instances", {"instance_type": machine_type, "image": image, "hostname": name, "description": "Windlet fleet lane", "location_code": location,
                                                     "startup_script_id": script if isinstance(script, str) else script["id"], "ssh_key_ids": [key],
                                                     "os_volume": {"name": name + "-os", "size": DISK_BYTES >> 30}, "is_spot": False})
            if status < 300:
                return True
            if status != 503:
                fail(f"making a machine by hand: HTTP {status}")
        return False

    until("a machine to be had", create, 900, 30)
    return until(f"{name} listed", lambda: next((i for i in ours(name)[0]), None), 120, 5)


def ran_the_script(address):
    ssh = ["ssh", "-i", SSH_KEY, "-o", "StrictHostKeyChecking=no", "-o", f"UserKnownHostsFile={known_hosts}", "-o", "ConnectTimeout=10", "-o", "BatchMode=yes", f"root@{address}", "cat /root/windlet-fleet-lane"]
    try:
        answer = subprocess.run(ssh, capture_output=True, text=True, timeout=60)
    except subprocess.TimeoutExpired:  # its message names the machine's address: it is only another look that failed
        return False
    return answer.returncode == 0 and marker in answer.stdout


def sweep():
    """Every machine, disk and script under the prefix, tried until they are gone. Answers what is left."""
    limit = time.time() + 600
    left = None
    clear_once = False
    while time.time() < limit:
        try:
            instances, volumes, scripts = ours()
            left = (len(instances), len(volumes), len(scripts))
            if left == (0, 0, 0):
                # Read twice: a create in flight when the run ended may yet show.
                if clear_once:
                    break
                clear_once = True
                time.sleep(30)
                continue
            clear_once = False
            for i in instances:
                verda("PUT", "/instances", {"action": "delete", "id": i["id"], "volume_ids": [i["os_volume_id"]] if i.get("os_volume_id") else [], "delete_permanently": True})
            for v in volumes:
                if not v.get("instance_id") and v.get("status") != "ordered":
                    verda("PUT", "/volumes", {"action": "delete", "id": v["id"], "is_permanent": True})
            if not instances:
                for s in scripts:
                    verda("DELETE", f"/scripts/{s['id']}")
        except Exception as e:  # every step is tried again: a paid machine must not outlive a blip
            say(f"cleanup: {type(e).__name__}, trying again")
            # What a failed read did not see is not known to be clear.
            left = None
            clear_once = False
        time.sleep(15)
    return left


def cleanup():
    # A second signal must not abandon a sweep part-way.
    for signal_name in ("SIGINT", "SIGTERM", "SIGBREAK", "SIGHUP"):
        if hasattr(signal, signal_name):
            signal.signal(getattr(signal, signal_name), signal.SIG_IGN)
    if host is not None and host.poll() is None:
        host.terminate()
        try:
            host.wait(timeout=20)
        except subprocess.TimeoutExpired:
            host.kill()
    if log is not None:
        log.close()
    left = sweep()
    if left != (0, 0, 0):
        say(f"NOT REMOVED, remove by hand: machines, disks, scripts under {PREFIX}: {left}")
    for stream in streams:
        request = urllib.request.Request(f"{KURRENT}/streams/{stream}", method="DELETE", headers={"Authorization": store_auth, "ES-HardDelete": "true"})
        try:
            urllib.request.urlopen(request, timeout=15)
        except (urllib.error.URLError, OSError):
            pass
    for path in (f"queues/%2F/{QUEUE}", f"queues/%2F/{QUEUE}-dlq", f"exchanges/%2F/dlx-{QUEUE}"):
        try:
            rabbit(path, method="DELETE")
        except (urllib.error.URLError, OSError):
            pass
    for path in (log_path, known_hosts):
        if os.path.exists(path):
            os.remove(path)
    say("cleaned up")


if os.environ.get("PAID") != "1":
    fail(f"this lane rents real machines: PAID=1 runs it, up to {MAX_PER_HOUR} an hour for about half an hour")

# Before anything is swept. A port held for the run's whole life is one run's claim, and the system lets it go however the run ends.
claim = socket.socket()
try:
    claim.bind(("127.0.0.1", CLAIM_PORT))
except OSError:
    fail(f"port {CLAIM_PORT} is held, by another run of this lane or something else: it runs alone")
# Another host on the queue is the testbed's fleet, whose machines these would be.
try:
    if rabbit(f"queues/%2F/{QUEUE}").get("consumers", 0) > 0:
        fail(f"another host is consuming {QUEUE}: this lane runs alone")
except urllib.error.HTTPError as e:
    if e.code != 404:
        raise
for signal_name in ("SIGTERM", "SIGBREAK", "SIGHUP"):
    if hasattr(signal, signal_name):
        signal.signal(getattr(signal, signal_name), lambda *_: sys.exit(1))
atexit.register(cleanup)
if counts() != (0, 0, 0):
    say(f"an earlier run left {counts()} machines, disks, scripts under {PREFIX}: sweeping them")
    if sweep() != (0, 0, 0):
        fail("what an earlier run left would not go")
key = next((k["id"] for k in verda("GET", "/ssh-keys")[1] if k["name"] == SSH_KEY_NAME), None)
if not key:
    fail(f"no key {SSH_KEY_NAME} in this Verda project")

offers, not_to_be_had = to_be_had()
if not offers:
    fail(f"nothing to be had at {MAX_PER_HOUR} an hour or less")
price, machine_type, location, _ = offers[0]
say(f"renting {machine_type} at {location}, {price} EUR an hour; balance {verda('GET', '/balance')[1]['amount']:.2f}")

subprocess.run(["dotnet", "build", HOST_DIR, "-c", "Release", "-v", "q", "--nologo"], check=True, stdout=subprocess.DEVNULL)
# Pinned: the environment wins over the Development settings, and what this lane finds and cleans up must be what the host makes.
env = {k: v for k, v in os.environ.items() if k not in ("EVENTSTORE_LINK", "BUS_LINK", "OTEL_EXPORTER_OTLP_ENDPOINT", "VERDA_BASE_URL", "VERDA_IMAGES")}
env.update(DOTNET_ENVIRONMENT="Development", MACHINE_NAME_PREFIX=PREFIX, QUEUE_NAME=QUEUE, EVENT_CATEGORY="WindletFleet",
           VERDA_CLIENT_ID=client_id, VERDA_CLIENT_SECRET=client_secret, VERDA_SSH_KEY_ID=key)
log = open(log_path, "w", encoding="utf-8")
host = subprocess.Popen(["dotnet", os.path.join("bin", "Release", "net10.0", "Host.dll")], cwd=HOST_DIR, env=env, stdout=log, stderr=subprocess.STDOUT)


def consuming():
    try:
        return rabbit(f"queues/%2F/{QUEUE}").get("consumers", 0) > 0
    except urllib.error.HTTPError:
        return False


until("the host consuming", consuming, 90, 2)
if "Providers on this host: verda" not in host_log():
    fail("the host did not take the credential")
say("the host is consuming, with the provider")
startup_script = "#!/bin/sh\necho " + marker + " > /root/windlet-fleet-lane\n"

if not not_to_be_had:
    not_proven.append("no-capacity: every type up to the cap is to be had")
else:
    machine = str(uuid.uuid4())
    handled(rent(machine, not_to_be_had[0][1], startup_script))
    kinds = facts(machine)
    if [k for k, _ in kinds] == ["MachineRentRefusedV1"] and kinds[0][1]["Reason"] == "no-capacity":
        if counts(PREFIX + machine) != (0, 0, 0):
            fail("a refused rent left something at Verda")
        say(f"PASS a type with no capacity anywhere ({not_to_be_had[0][1]}) is refused no-capacity, nothing left")
    elif kinds and kinds[0][0] == "MachineRentingV1":
        say("  that type came to be had meanwhile: released")
        not_proven.append("no-capacity: the type came to be had")
        released_by_asking(machine)
    else:
        fail(f"an unavailable type read {[(k, d.get('Reason')) for k, d in kinds]}")

machine = str(uuid.uuid4())
name = PREFIX + machine
handled(rent(machine, machine_type, startup_script))
kinds = facts(machine)
if [k for k, _ in kinds] != ["MachineRentingV1"]:
    fail(f"the rent read {[(k, d.get('Reason')) for k, d in kinds]}")
renting = kinds[0][1]
say(f"PASS MachineRentingV1: {renting['MachineType']} at {renting['Location']}, {renting['PricePerHour']} {renting['Currency']} an hour, {renting['DiskBytes'] >> 30} GiB")
if marker in json.dumps(renting) or marker in host_log():
    fail("the startup script reached an event or the log")
say("PASS the script is in neither the event nor the host's log")


def running():
    found = ours(name)[0]
    return found[0] if found and found[0].get("status") == "running" and found[0].get("ip") else None


address = until("the machine running", running, 1200, 15)["ip"]
say("PASS the machine is running")
until("the startup script's mark on the machine", lambda: ran_the_script(address), 420, 15)
say("PASS the machine ran the startup script")

handled(reconcile(0))
if counts(name)[0] != 1 or len(facts(machine)) != 1:
    fail("a reconcile touched a machine the store holds")
say("PASS a reconcile with no grace leaves a machine the store holds")

released = released_by_asking(machine)
say(f"PASS MachineReleasedV1, reason {released['Reason']}")
gone(name)
say("PASS the machine, its disk and its script are gone")

machine = str(uuid.uuid4())
name = PREFIX + machine
made = made_by_hand(name, key)
handled(rent(machine, made["instance_type"], startup_script))
kinds = facts(machine)
if [k for k, _ in kinds] != ["MachineRentingV1"] or kinds[0][1]["ProviderMachineId"] != made["id"] or counts(name)[0] != 1:
    fail("a timed-out create was not adopted")
say("PASS a rent adopts the machine a timed-out create made, and rents no second")
released_by_asking(machine)
gone(name)
say("PASS released at once: nothing of it is left")

machine = str(uuid.uuid4())
name = PREFIX + machine
made_by_hand(name, key)
handled(reconcile(3600))
if counts(name)[0] != 1:
    fail("a reconcile took a machine inside its grace")
say("PASS a machine no rent recorded is left inside the grace")


def reconciled():
    handled(reconcile(0))
    return counts(name) == (0, 0, 0)


until("a reconcile past the grace taking all of it", reconciled, 480, 20)
if facts(machine):
    fail("a machine no rent recorded left a fact")
say("PASS past the grace it goes, all of it, with no fact")

if marker in host_log():
    fail("the startup script reached the host's log")
errors = [line[:220] for line in host_log().splitlines() if "fail:" in line]
say(f"PASS the script never reached the log; host errors: {len(errors)}")
for line in errors[:6]:
    say("  " + line)
say("LANE GREEN" + (f", NOT PROVEN by this run: {'; '.join(not_proven)}" if not_proven else ""))
