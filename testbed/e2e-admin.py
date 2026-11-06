"""THE ADMIN LANE THROUGH THE API (spec#129): an administrator's agent keyed by the admin device flow, over Windlet.Accounting
and Windlet.Synchroniser, no person.

An agent registers at the admin device endpoint; the registration is approved for the testbed's administrator
(`e2e-admin-testbed`); the token endpoint hands the agent its admin
key, which opens the admin lane on the platform tenant's route and no account's; the agent cannot approve an agent, sets the
platform's registry quota (spec#148), pushes to the registry's stacks namespace and to no account's (spec#154), and revokes
its own key. It also puts the speed test's layer on the testbed's registry (spec#165), which nodes download when they
start; it stays, as the testbed's own, and putting it again changes nothing. The administrator's approval is sent with the platform's dev credential, the one thing here that
stands in for them. Every answer comes from Accounting's store, never the API's memory. Free, seconds.

    python Windlet.Api/testbed/e2e-admin.py           (KEEP=1 leaves the registration standing)

THE RULE: the run cleans up after itself, whatever happens (atexit): the testbed administrator's key is revoked, and the
admin registration's stream is tombstoned and its document deleted, the registry quota is set back to the value the run
found, and the stack the run pushed is removed from the registry with its layers. The administrator's own stream stays, keyless: it is
the testbed's one administrator, the same every run, and a tombstoned stream could never be written again.
"""
import atexit
import json
import os
import sys
import time
import urllib.parse
import uuid

import speed_test_layer
from e2e_support import API, ATOM, ES, INDEX, KURRENT, PLATFORM, PLATFORM_KEY, REGISTRY, Docker, fail, http, remove_repositories, require_consumer, tombstoned

ADMIN = "e2e-admin-testbed"
LANE = f"{API}/api/best/tenants/{PLATFORM}"
GRANT = "urn:ietf:params:oauth:grant-type:device_code"
QUOTA = "registry.quota_bytes"
STACK = f"stacks/e2e-admin-{uuid.uuid4().hex[:12]}"
docker = Docker()
SETTINGS = f"WindletAccounting-ConfiguringPlatform-{PLATFORM}"
registrations = set()
restore = {}


def command(schema, kind, data, key=PLATFORM_KEY, expect=201, surface=LANE):
    envelope = {"specversion": "1.0", "id": str(uuid.uuid4()), "source": "e2e-admin", "type": kind,
                "datacontenttype": "application/json", "dataschema": f"{schema}/1.0", "data": data}
    s, r = http("POST", f"{surface}/commands", envelope, headers={"X-Api-Key": key, "Content-Type": "application/cloudevents+json"})
    if s != expect:
        fail(f"{schema} answered {s}, not {expect}: {str(r)[:300]}")
    print(f"ok: {schema} answered {s}")
    return r


def poll(device_code, until, what, seconds=30):
    deadline, answer = time.time() + seconds, None
    while time.time() < deadline:
        s, answer = http("POST", f"{API}/api/best/auth/token", form={"grant_type": GRANT, "device_code": device_code, "client_id": "e2e-lane"})
        if until(s, answer):
            print(f"ok: {what}")
            return answer
        time.sleep(2.1)
    fail(f"{what}: the token endpoint said {str(answer)[:300]}")


def delete_admin_registration(rid):
    http("POST", f"{ES}/{INDEX}/_refresh")
    s, r = http("POST", f"{ES}/{INDEX}/_delete_by_query?refresh=true",
                {"query": {"bool": {"filter": [{"term": {"partition.keyword": PLATFORM}}, {"term": {"docType.keyword": "AdminRegistration"}}, {"term": {"id.keyword": rid}}]}}})
    return r.get("deleted", 0) if s == 200 and isinstance(r, dict) else 0 if s == 404 else None


def sweep():
    """The lane's admin registrations a Synchroniser restart folded back after their run tombstoned them (their label names the lane)."""
    http("POST", f"{ES}/{INDEX}/_refresh")
    s, r = http("POST", f"{ES}/{INDEX}/_search?size=500",
                {"query": {"bool": {"filter": [{"term": {"partition.keyword": PLATFORM}}, {"term": {"docType.keyword": "AdminRegistration"}},
                                               {"prefix": {"agentLabel.keyword": "e2e-admin lane"}}]}}, "_source": ["id"]})
    if s not in (200, 404):
        fail(f"could not list the leftover admin registrations: {s} {r}")
    for hit in (r["hits"]["hits"] if s == 200 else []):
        rid = hit["_source"].get("id")
        if rid and tombstoned(f"WindletAccounting-AdminRegistering-{rid}"):
            print(f"swept {delete_admin_registration(rid)} admin registration document(s) of an e2e run")


def quota(key):
    s, r = http("GET", f"{LANE}/queries/get-platform-settings", headers={"X-Api-Key": key})
    found = [x for x in (r or {}).get("settings", []) if x.get("name") == QUOTA] if s == 200 else []
    if len(found) != 1:
        fail(f"get-platform-settings does not hold {QUOTA}: {s} {str(r)[:300]}")
    return found[0]


def settings_newest():
    """The newest entry on the platform's settings stream (its body embedded), None while it has none."""
    s, page = http("GET", f"{KURRENT}/streams/{SETTINGS}/head/backward/1?embed=body", headers=ATOM, auth="admin:changeit")
    if s == 404:
        return None
    if s != 200 or not page.get("entries"):
        fail(f"the platform's settings stream could not be read: {s}")
    return page["entries"][0]


def settings_head():
    """The newest event number on the platform's settings stream, -1 while it has none."""
    newest = settings_newest()
    return -1 if newest is None else newest["eventNumber"]


def revokes_told(key):
    """The admin feed's newest AdminKeyRevoked events of this administrator, by id."""
    s, r = http("GET", f"{LANE}/events?type=AdminKeyRevoked&limit=50", headers={"X-Api-Key": key})
    if s != 200:
        fail(f"the admin feed answered {s}: {str(r)[:300]}")
    return {e["id"]: e for e in r["events"] if e.get("data", {}).get("admin") == ADMIN}


def settings_told(key):
    """The admin feed's newest PlatformSettingSet events, by id."""
    s, r = http("GET", f"{LANE}/events?type=PlatformSettingSet&limit=50", headers={"X-Api-Key": key})
    if s != 200:
        fail(f"the admin feed's settings could not be read: {s} {str(r)[:300]}")
    return {e["id"]: e for e in r.get("events", [])}


def cleanup():
    if os.environ.get("KEEP") == "1":
        print("KEEP=1: the admin registration left standing")
        return
    problems = []
    # The registry quota as the run found it (a default stays its value), sent for the testbed's administrator.
    if "value" in restore:
        envelope = {"specversion": "1.0", "id": str(uuid.uuid4()), "source": "e2e-admin", "type": "SetPlatformSetting", "datacontenttype": "application/json",
                    "dataschema": "set-platform-setting/1.0", "data": {"Name": QUOTA, "Value": str(restore["value"])}}
        try:
            s, _ = http("POST", f"{LANE}/commands", envelope, headers={"X-Api-Key": PLATFORM_KEY, "Content-Type": "application/cloudevents+json",
                                                                    "X-On-Behalf-Of": f"admin:{ADMIN}"})
        except Exception as e:
            s = type(e).__name__
        print(f"set {QUOTA} back to {restore['value']}: {s}")
        if s != 201:
            problems.append(f"set-platform-setting answered {s} to the restore")
    # The administrator's key, whoever holds it: the platform may revoke anybody's, and a keyless one is unchanged.
    envelope = {"specversion": "1.0", "id": str(uuid.uuid4()), "source": "e2e-admin", "type": "RevokeAdminKey",
                "datacontenttype": "application/json", "dataschema": "revoke-admin-key/1.0", "data": {"CorrelationId": ADMIN, "AdminId": ADMIN}}
    try:
        s, _ = http("POST", f"{LANE}/commands", envelope, headers={"X-Api-Key": PLATFORM_KEY, "Content-Type": "application/cloudevents+json"})
    except Exception as e:
        s = type(e).__name__
    print(f"revoked {ADMIN}'s admin key: {s}")
    if s != 201:
        problems.append(f"revoke-admin-key answered {s}")
    for rid in sorted(registrations):
        stream = f"WindletAccounting-AdminRegistering-{rid}"
        try:
            s, _ = http("DELETE", f"{KURRENT}/streams/{urllib.parse.quote(stream, safe='')}", headers={"ES-HardDelete": "true"}, auth="admin:changeit")
        except Exception as e:
            s = type(e).__name__
        # A registration id is a secret until claimed: the log names the stream's kind, not the id.
        print(f"tombstoned WindletAccounting-AdminRegistering-<registration>: {s}")
        if s not in (204, 404, 410):
            problems.append(f"an admin registration's stream answered {s} to its tombstone")
        gone = delete_admin_registration(rid)
        print(f"deleted {gone} admin registration document(s)")
        if gone is None:
            problems.append("the index did not delete an admin registration's document")
    # The stack this run pushed, off the registry's disk, and the run's docker config with its login.
    problems += docker.forget()
    problem = remove_repositories(STACK)
    print(f"removed {STACK} from the registry: {problem or 'ok'}")
    if problem:
        problems.append(f"the registry's cleanup failed: {problem}")
    if problems:
        print("CLEANUP RED: " + "; ".join(problems))
        sys.stdout.flush()
        os._exit(1)


s, _ = http("GET", f"{API}/healthz")
if s != 200:
    fail(f"the API does not answer on {API} (start the testbed first): {s}")
require_consumer()
sweep()
atexit.register(cleanup)

# 1. The admin manifest names the admin lane and its device flow.
s, manifest = http("GET", f"{API}/.well-known/best/admin")
if s != 200 or not manifest["best"]["authentication"]["deviceAuthorizationUrl"].endswith("/api/best/admin/auth/device"):
    fail(f"the admin manifest does not name the admin device flow: {s} {str(manifest)[:300]}")
print("ok: the admin manifest names the admin device flow")

# 2. An administrator's agent registers; the code it shows is Accounting's, and the link is the admin site's.
s, asked = http("POST", f"{API}/api/best/admin/auth/device", form={"client_id": "e2e-lane", "agent_label": f"e2e-admin lane {uuid.uuid4()}"})
if s != 200:
    fail(f"the admin device endpoint answered {s}: {str(asked)[:300]}")
device_code, user_code = asked["device_code"], asked["user_code"]
registration_id = str(uuid.UUID(device_code.split(".", 1)[0]))
registrations.add(registration_id)
print(f"ok: the admin device endpoint answered a device code and a user code, to approve at {asked['verification_uri']}")
poll(device_code, lambda s, a: s == 400 and a.get("error") == "authorization_pending", "pending until approved")

# 3. Approved for the testbed administrator; the 201 comes once the registration has left pending.
command("approve-admin-registration", "ApproveAdminRegistration", {"CorrelationId": registration_id, "AdminId": ADMIN, "UserCode": user_code})

# 4. The token endpoint hands the agent its admin key once the administrator opens with it.
token = poll(device_code, lambda s, a: s == 200, "the admin key, once")
key = token["access_token"]
if json.dumps(token).count(key) != 1 or "<access_token>" not in json.dumps(token["mcp"]):
    fail("the token answer holds the key outside access_token, or its mcp block does not say where the key goes")
if token.get("tenant_id") != PLATFORM or token.get("admin_id") != ADMIN or not token.get("manifest", "").endswith("/.well-known/best/admin"):
    fail(f"the admin credential block names {token.get('tenant_id')} / {token.get('admin_id')} / {token.get('manifest')}")
s, again = http("POST", f"{API}/api/best/auth/token", form={"grant_type": GRANT, "device_code": device_code, "client_id": "e2e-lane"})
if s != 400 or again.get("error") != "invalid_grant":
    fail(f"the admin device code was redeemed twice: {s} {again.get('error') if isinstance(again, dict) else ''}")  # never the answer: a 200 carries a key
print("ok: the admin device code is redeemed once")

# 5. The key opens the admin lane as this administrator, offers the agent only what an agent may send, and opens no account.
s, admins = http("GET", f"{LANE}/queries/get-administrators", headers={"X-Api-Key": key})
me = [a for a in (admins or {}).get("administrators", []) if a.get("self")] if s == 200 else []
if s != 200 or [a["adminId"] for a in me] != [ADMIN] or key in str(admins):
    fail(f"get-administrators did not name the key's administrator as self: {s} {str(admins)[:300]}")
print("ok: the admin key opens the admin lane as its administrator")
s, catalogue = http("GET", f"{LANE}/commands", headers={"X-Api-Key": key})
if s != 200 or sorted(c["schema"] for c in catalogue["commands"]) != ["close-node", "grant-cash", "onboard-node", "open-node", "refund-cash", "retire-node", "revoke-admin-key", "set-account-price", "set-account-setting", "set-offers", "set-platform-setting", "submit-support-reply"]:
    fail(f"the agent's catalogue is not revoke-admin-key, set-platform-setting, set-offers, set-account-price, set-account-setting, grant-cash, refund-cash, submit-support-reply and the fleet's commands: {s} {str(catalogue)[:300]}")
print("ok: the agent's catalogue is revoke-admin-key, set-platform-setting, set-offers, set-account-price, set-account-setting, grant-cash and the fleet's commands, never an approval")
s, _ = http("GET", f"{API}/api/best/tenants/e2e-{uuid.uuid4()}/queries/get-account", headers={"X-Api-Key": key})
if s != 401:
    fail(f"the admin key opened an account's route: {s}")
print("ok: the admin key opens no account's route")
s, _ = http("GET", f"{LANE}/events?limit=1", headers={"X-Api-Key": key})
if s != 200:
    fail(f"the admin key does not read the admin feed's newest events: {s}")
print("ok: the admin key reads the admin feed on its lane")
s, _ = http("GET", f"{API}/api/best/tenants/admin-001/events", headers={"X-Api-Key": PLATFORM_KEY})
if s != 403:
    fail(f"the admin feed's id opened as an account's route to the platform's credential, which opens every account's: {s}")
print("ok: the admin feed's id is no account's route")
command("approve-admin-registration", "ApproveAdminRegistration", {"CorrelationId": registration_id, "UserCode": user_code}, key=key, expect=403)

# 6. The agent sets the registry quota (spec#148): read back as set by its administrator, told on the admin feed, one fact on
# the platform's settings stream, none for the same value again, a value out of bounds refused; the run's value restored after.
held = quota(key)
restore["value"] = held["value"]
value = held["value"] + 2**30 if held["value"] + 2**30 <= held["maximum"] else held["value"] - 2**30
before, told = settings_head(), settings_told(key)
command("set-platform-setting", "SetPlatformSetting", {"Name": QUOTA, "Value": str(value)}, key=key)
now = quota(key)
if now["value"] != value or now["is_default"] or now["set_by"] != ADMIN or not now["set_by_self"] or not now["set_at"]:
    fail(f"get-platform-settings does not hold {value} set by {ADMIN}: {now}")
print(f"ok: get-platform-settings holds {QUOTA} = {value}, set by the key's administrator")
after = settings_head()
if after != before + 1:
    fail(f"the platform's settings stream went from {before} to {after}, not one fact on")
fact = settings_newest()
data, meta = json.loads(fact["data"]), json.loads(fact["metaData"])
if (meta.get("sender-id"), meta.get("sender-kind")) != (ADMIN, "admin") or "AdminId" in data:
    fail(f"the fact does not name its administrator as its sender in its metadata alone (spec#149): {data} {meta}")
new = [e for i, e in settings_told(key).items() if i not in told]
if [(e["data"].get("name"), e["data"].get("value"), e["data"].get("set_by")) for e in new] != [(QUOTA, str(value), ADMIN)]:
    fail(f"the admin feed did not tell this run's setting once: {str(new)[:300]}")
print("ok: one fact on the platform's settings stream, its administrator the sender in its metadata, told on the admin feed")
command("set-platform-setting", "SetPlatformSetting", {"Name": QUOTA, "Value": value}, key=key)
time.sleep(3)  # the 201 settles on the value already held: give Accounting the time it would take to append
if settings_head() != after:
    fail("the same value again appended a fact")
print("ok: the same value again appends nothing")
command("set-platform-setting", "SetPlatformSetting", {"Name": QUOTA, "Value": str(held["maximum"] + 1)}, key=key, expect=400)
if quota(key)["value"] != value:
    fail("a value out of bounds changed the setting")

# 6b. The admin key pushes the platform's stacks (spec#154): logged in as the platform, granted stacks/ and no account's namespace.
code, out = docker("pull", "-q", "busybox:1.36")
if code != 0:
    fail(f"could not pull busybox: {out}")
code, out = docker("login", REGISTRY, "--username", PLATFORM, "--password-stdin", stdin=key)
if code != 0:
    fail(f"the admin key's login to the registry was refused: {out}")
stack = f"{REGISTRY}/{STACK}:1"
docker.tag("busybox:1.36", stack)
code, out = docker("push", stack)
if code != 0:
    fail(f"the admin key could not push to {STACK}: {out}")
print(f"ok: the admin key pushed {STACK}")
# 6c. The speed test's layer (spec#165), put by the admin key as an administrator puts it on registry.windlet.io.
try:
    layer, pushed = speed_test_layer.put(REGISTRY, key, PLATFORM)
except RuntimeError as e:
    fail(f"the speed test's layer could not be put on the registry: {e}")
print(f"ok: {'put' if pushed else 'found'} the speed test's layer, {layer}")
accounts = f"{REGISTRY}/{uuid.uuid4()}/planted:1"
docker.tag("busybox:1.36", accounts)
code, out = docker("push", accounts)
if code == 0:
    fail("the admin key pushed into an account's namespace")
print("ok: and nothing into an account's namespace")

# 7. Revoked by the agent itself: the 201 comes once the administrator no longer holds it.
told_before = revokes_told(key)
command("revoke-admin-key", "RevokeAdminKey", {}, key=key)
s, _ = http("GET", f"{LANE}/queries/get-administrators", headers={"X-Api-Key": key})
if s != 401:
    fail(f"the revoked admin key still opens the admin lane: {s}")
print("ok: the revoked admin key opens nothing")

# 8. Forgotten by the platform: a second agent keyed for the administrator, its key ended by naming the administrator.
s, asked = http("POST", f"{API}/api/best/admin/auth/device", form={"client_id": "e2e-lane", "agent_label": f"e2e-admin lane {uuid.uuid4()}"})
if s != 200:
    fail(f"the admin device endpoint answered {s} to a second agent: {str(asked)[:300]}")
second = str(uuid.UUID(asked["device_code"].split(".", 1)[0]))
registrations.add(second)
command("approve-admin-registration", "ApproveAdminRegistration", {"CorrelationId": second, "AdminId": ADMIN, "UserCode": asked["user_code"]})
key = poll(asked["device_code"], lambda s, a: s == 200, "a second admin key")["access_token"]
deadline, told = time.time() + 30, {}
while not told and time.time() < deadline:
    told = {i: e for i, e in revokes_told(key).items() if i not in told_before}
    time.sleep(0 if told else 1)
if not told or any(e.get("data") != {"admin": ADMIN} for e in told.values()):
    fail(f"the admin feed did not tell this run's revoke, with the administrator's id alone: {str(told)[:300]}")
print("ok: the admin feed told the revoke")
command("forget-apikey", "ForgetApiKey", {"User": f"{uuid.uuid4()}@example.test"}, expect=400)
command("forget-apikey", "ForgetApiKey", {"User": ADMIN})
s, _ = http("GET", f"{LANE}/queries/get-administrators", headers={"X-Api-Key": key})
if s != 401:
    fail(f"the forgotten admin key still opens the admin lane: {s}")
print("ok: the forgotten admin key opens nothing")

print("E2E GREEN: registered at the admin device flow, approved, keyed, held to the admin lane, set the registry quota, pushed a stack, revoked and forgotten, all from Accounting's store")
