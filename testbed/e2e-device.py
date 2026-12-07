"""THE AGENT'S KEY THROUGH THE API: Windlet.Api on the testbed over Windlet.Accounting and Windlet.Synchroniser, no person.

A throwaway account (`e2e-<uuid>`, an @example.com address) is opened through the API, the way a first sign-in opens it;
a key is minted for it as on the account page; an agent registers by the device flow (RFC 8628), the registration is
approved for the account, and the token endpoint hands the agent its key, beside the first, which keeps working (Windlet.Ui#133);
the tenants root finds it; the person revokes the page key by its id, ending only that key and the stream open under it; an
agent may not end another's key; past 10 keys a new one is refused, naming what to do; with it the agent opts the account's nodes into automatic upgrades (Windlet.Ui#34), read back on get-settings as set by the
account, one TenantSettingSetV1 on the account's stream and none for the same value again, a value it does not take
refused; it ends its own key. The person's acts are sent with the platform's dev credential, the one thing here that stands in for
them. Every answer comes from Accounting's store, never the API's memory. Free, seconds.

    python Windlet.Api/testbed/e2e-device.py           (KEEP=1 leaves the account standing)

THE RULE: the run cleans up after itself, whatever happens (atexit, `e2e_support.Cleanup`): the account and the
registration it opened.
"""
import atexit
import json
import subprocess
import time
import uuid

from e2e_support import API, ATOM, KURRENT, Cleanup, fail, http, new_account, require_consumer, sweep

PLATFORM_KEY = "dev-only-platform-key-windlet"
TENANT, EMAIL = new_account()
SURFACE = f"{API}/api/best/tenants/{TENANT}"
GRANT = "urn:ietf:params:oauth:grant-type:device_code"


def command(schema, kind, data, key=PLATFORM_KEY, expect=201):
    envelope = {"specversion": "1.0", "id": str(uuid.uuid4()), "source": "e2e-device", "type": kind,
                "datacontenttype": "application/json", "dataschema": f"{schema}/1.0", "data": data}
    s, r = http("POST", f"{SURFACE}/commands", envelope, headers={"X-Api-Key": key, "Content-Type": "application/cloudevents+json"})
    if s != expect:
        fail(f"{schema} answered {s}, not {expect}: {str(r)[:300]}")
    print(f"ok: {schema} answered {s}")
    return r


def command_raw(schema, kind, data, key=PLATFORM_KEY):
    envelope = {"specversion": "1.0", "id": str(uuid.uuid4()), "source": "e2e-device", "type": kind,
                "datacontenttype": "application/json", "dataschema": f"{schema}/1.0", "data": data}
    return http("POST", f"{SURFACE}/commands", envelope, headers={"X-Api-Key": key, "Content-Type": "application/cloudevents+json"})


def account_with(key):
    return http("GET", f"{SURFACE}/queries/get-account", headers={"X-Api-Key": key})


def upgrades(key):
    s, r = http("GET", f"{SURFACE}/queries/get-settings", headers={"X-Api-Key": key})
    found = [x for x in (r.get("settings", []) if s == 200 else []) if x["name"] == "node.upgrades"]
    if len(found) != 1:
        fail(f"get-settings does not hold node.upgrades: {s} {str(r)[:300]}")
    return found[0]


def account_newest():
    """The newest entry on the account's stream, its body embedded."""
    s, page = http("GET", f"{KURRENT}/streams/WindletAccounting-ManagingAccount-{TENANT}/head/backward/1?embed=body", headers=ATOM, auth="admin:changeit")
    if s != 200 or not page.get("entries"):
        fail(f"the account's stream could not be read: {s}")
    return page["entries"][0]


def poll(device_code, until, what, seconds=30):
    deadline, answer = time.time() + seconds, None
    while time.time() < deadline:
        s, answer = http("POST", f"{API}/api/best/auth/token", form={"grant_type": GRANT, "device_code": device_code, "client_id": "e2e-lane"})
        if until(s, answer):
            print(f"ok: {what}")
            return answer
        time.sleep(2.1)
    fail(f"{what}: the token endpoint said {str(answer)[:300]}")


s, _ = http("GET", f"{API}/healthz")
if s != 200:
    fail(f"the API does not answer on {API} (start the testbed first): {s}")
require_consumer()
sweep()
cleanup = Cleanup(TENANT)
atexit.register(cleanup.run)
print(f"account {TENANT}")

# 1. The account, opened as a first sign-in opens it, read back through the API from Accounting's store.
command("onboard-individual", "OnboardIndividual", {"UserId": TENANT, "Email": EMAIL})
deadline = time.time() + 20
while account_with(PLATFORM_KEY)[0] != 200:
    if time.time() > deadline:
        fail("get-account never found the account Accounting opened")
    time.sleep(0.5)
print("ok: get-account reads the account from the store")

# 2. A key minted as on the account page: in the 201 once the account opens with it.
first = command("generate-api-key", "GenerateApiKey", {"TenantId": TENANT, "Label": "e2e page key"})["answer"]["access_token"]
s, view = account_with(first)
if s != 200 or [k["label"] for k in view["keys"] if k["kind"] == "agent"] != ["e2e page key"]:
    fail(f"the page key does not open the account as its agent key: {s} {str(view)[:300]}")
print("ok: the page key opens the account")

# 3. An agent registers; the code it shows is Accounting's.
s, asked = http("POST", f"{API}/api/best/auth/device", form={"client_id": "e2e-lane", "connection": "e2e-lane", "agent_label": "e2e-lane on a second machine"})
if s != 200:
    fail(f"the device endpoint answered {s}: {str(asked)[:300]}")
device_code, user_code = asked["device_code"], asked["user_code"]
cleanup.registration(str(uuid.UUID(device_code.split(".", 1)[0])))
print("ok: the device endpoint answered a device code and a user code")
poll(device_code, lambda s, a: s == 400 and a.get("error") == "authorization_pending", "pending until approved")
s, forged = http("POST", f"{API}/api/best/auth/token", form={"grant_type": GRANT, "device_code": device_code.split(".")[0] + ".forged", "client_id": "e2e-lane"})
if s != 400 or forged.get("error") != "invalid_grant":
    fail(f"a device code without the service's signature was not refused: {s} {forged}")
print("ok: a forged device code is refused")

# 4. Approved for the account; the 201 comes once the registration has left pending.
registration_id = next(iter(cleanup.registrations))
command("approve-registration", "ApproveRegistration", {"CorrelationId": registration_id, "TenantId": TENANT, "UserCode": user_code})

# 5. The token endpoint hands the agent its key once the account opens with it, beside the page key, which keeps working.
token = poll(device_code, lambda s, a: s == 200, "the agent's key, once")
second = token["access_token"]
if json.dumps(token).count(second) != 1 or "<access_token>" not in json.dumps(token["mcp"]):
    fail("the token answer holds the key outside access_token, or its mcp block does not say where the key goes")
if token.get("tenant_id") != TENANT or token.get("name") != "e2e-lane":
    fail(f"the credential block names {token.get('tenant_id')} / {token.get('name')}")
s, view = account_with(second)
agents = {k["label"]: k for k in view["keys"] if k["kind"] == "agent"} if s == 200 else {}
if sorted(agents) != ["e2e page key", "e2e-lane on a second machine"] or any("hash" in json.dumps(k).lower() for k in agents.values()):
    fail(f"the account does not list both keys by name, and no hash: {s} {str(view)[:300]}")
if json.dumps(view).find(first) >= 0 or json.dumps(view).find(second) >= 0:
    fail("get-account read a key back")
if account_with(first)[0] != 200:
    fail("the page key stopped opening the account when an agent signed in")
print("ok: both keys open the account, each listed by name, and neither is read back")
deadline = time.time() + 30
while True:
    s, told = http("GET", f"{API}/api/best/tenants/{TENANT}/events?type=RegistrationChanged&correlationid={TENANT}", headers={"X-Api-Key": second})
    told = [e for e in (told.get("events") or [])] if s == 200 and isinstance(told, dict) else []
    if {"approved", "claimed"} <= {e["data"].get("status") for e in told if e["data"].get("agent") == "e2e-lane on a second machine"}:
        break
    if time.time() > deadline:
        fail(f"the account's stream did not tell the registration claimed as RegistrationChanged with the agent's label: {s} {str(told)[:400]}")
    time.sleep(0.5)
if any(device_code.split(".")[0] in json.dumps(e) or registration_id in json.dumps(e) or user_code in json.dumps(e) for e in told):
    fail("RegistrationChanged names the registration's id or the code the agent showed")
print("ok: the account's stream tells the registration approved and claimed, by the agent's label alone (Windlet.Ui#136)")
s, root = http("GET", f"{API}/api/best/tenants", headers={"X-Api-Key": second})
if s != 200 or root["tenants"][0]["tenant_id"] != TENANT:
    fail(f"the tenants root did not find the account by its key: {s} {str(root)[:300]}")
print("ok: the tenants root finds the account by the agent's key")
s, again = http("POST", f"{API}/api/best/auth/token", form={"grant_type": GRANT, "device_code": device_code, "client_id": "e2e-lane"})
if s != 400 or again.get("error") != "invalid_grant":
    fail(f"the device code was redeemed twice: {s} {again.get('error') if isinstance(again, dict) else ''}")  # never the answer: a 200 carries a key
print("ok: the device code is redeemed once")

# 5b. One key's end touches no other: each key holds a stream open, the person revokes the page key by its id, and only its stream ends.
streams = {name: subprocess.Popen(["curl", "-sN", "-H", f"X-Api-Key: {key}", "-H", "Accept: text/event-stream", "--max-time", "120", f"{API}/api/best/tenants/{TENANT}/events/stream"], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL) for name, key in (("page", first), ("agent", second))}
time.sleep(3)
if any(p.poll() is not None for p in streams.values()):
    fail("a stream did not stay open under its key")
command("revoke-api-key", "RevokeApiKey", {"TenantId": TENANT, "KeyId": agents["e2e-lane on a second machine"]["id"]}, key=first, expect=403)
print("ok: an agent may not end another's key")
command("revoke-api-key", "RevokeApiKey", {"TenantId": TENANT, "KeyId": agents["e2e page key"]["id"]})
if account_with(first)[0] != 401:
    fail("the revoked page key still opens the account")
if account_with(second)[0] != 200:
    fail("revoking the page key stopped the agent's")
deadline = time.time() + 60
while streams["page"].poll() is None and time.time() < deadline:
    time.sleep(1)
if streams["page"].poll() is None:
    fail("the stream open under the revoked key did not end")
if streams["agent"].poll() is not None:
    fail("the stream open under the other key ended")
streams["agent"].terminate()
print("ok: revoking one key ended it and its stream, and the other key and its stream stand")
command("revoke-api-key", "RevokeApiKey", {"TenantId": TENANT, "KeyId": agents["e2e page key"]["id"]}, expect=400)
print("ok: a key the account no longer holds is refused by KeyId")

# 5c. The bound: ten keys are the most, and the eleventh is refused in words naming what to do.
extra = [command("generate-api-key", "GenerateApiKey", {"TenantId": TENANT, "Label": f"e2e key {i}"})["answer"] for i in range(9)]
s, refused = command_raw("generate-api-key", "GenerateApiKey", {"TenantId": TENANT, "Label": "e2e one too many"})
if s != 400 or "revoke" not in str(refused).lower() or "keys" not in str(refused).lower():
    fail(f"the eleventh key was not refused naming what to do: {s} {str(refused)[:300]}")
print("ok: past 10 keys a new one is refused, saying to revoke one")
for issued in extra:
    command("revoke-api-key", "RevokeApiKey", {"TenantId": TENANT, "KeyId": issued["key_id"]})
print("ok: each of them is revoked by the id it was answered with")

# 5d. A key's use reaches get-account on the real path, the broker and the telemetry store, with no fact on the account's stream
# (Windlet.Ui#135); a key minted and never used stays unchanged.
unused = command("generate-api-key", "GenerateApiKey", {"TenantId": TENANT, "Label": "e2e unused"})["answer"]
before = account_newest()["eventNumber"]
deadline, used = time.time() + 45, None
while time.time() < deadline and not used:
    s, view = account_with(second)
    agents = {k["label"]: k for k in view["keys"] if k["kind"] == "agent"} if s == 200 else {}
    used = agents.get("e2e-lane on a second machine", {}).get("last_used_at")
    time.sleep(1)
if not used or view.get("last_use_known") is not True:
    fail(f"the key in use never showed its last use on get-account: {str(view)[:300]}")
if agents["e2e unused"]["last_used_at"] is not None:
    fail(f"a key never used reads as used: {agents['e2e unused']}")
if account_newest()["eventNumber"] != before:
    fail("using a key appended a fact to the account's stream")
print("ok: a key in use shows its last use, a key never used does not, and no fact comes of either")
# 5e. A key minted is told on the account's stream as AccountChanged, by the change's name alone (Windlet.Ui#136), so an open account
# page re-reads get-account.
minted = []
for _ in range(20):
    s, told = http("GET", f"{API}/api/best/tenants/{TENANT}/events?type=AccountChanged&limit=100", headers={"X-Api-Key": second})
    minted = [e for e in (told or {}).get("events", []) if e["data"].get("event") == "ApiKeyGenerated"] if s == 200 else []
    if minted and any(e["data"].get("event") == "ApiKeyRevoked" for e in told.get("events", [])):
        break
    time.sleep(0.5)
if not minted or any(set(e["data"]) != {"event"} for e in told.get("events", [])) or unused["key_id"] in json.dumps(told):
    fail(f"the account's stream did not tell its keys' changes as AccountChanged by name alone: {s} {str(told)[:400]}")
print("ok: the account's stream tells AccountChanged for each key minted and revoked, naming no key")
command("revoke-api-key", "RevokeApiKey", {"TenantId": TENANT, "KeyId": unused["key_id"]})

# 6. The agent opts the account's nodes into automatic upgrades (Windlet.Ui#34, Windlet.Ui#47 decision 9): one fact on the account's
# stream, its sender the account, read back on get-settings; the same value again appends nothing; a value it does not take is a 400.
held = upgrades(second)
if (held["value"], held["is_default"], held["values"]) != ("manual", True, ["manual", "automatic"]):
    fail(f"node.upgrades of a new account is not manual by default: {held}")
before = account_newest()["eventNumber"]
command("set-setting", "SetSetting", {"TenantId": TENANT, "Name": "node.upgrades", "Value": "automatic"}, key=second)
now = upgrades(second)
if (now["value"], now["is_default"], now["set_by"]) != ("automatic", False, TENANT) or not now["set_at"]:
    fail(f"get-settings does not hold node.upgrades = automatic set by the account: {now}")
fact = account_newest()
data, meta = json.loads(fact["data"]), json.loads(fact["metaData"])
if fact["eventNumber"] != before + 1 or fact["eventType"] != "TenantSettingSetV1" or (data.get("Name"), data.get("Value")) != ("node.upgrades", "automatic")         or meta.get("sender-id") != TENANT:
    fail(f"the account's stream does not end in one TenantSettingSetV1 sent by the account: {fact['eventType']} {data} {meta}")
print("ok: node.upgrades is automatic, one fact on the account's stream, the account its sender")
command("set-setting", "SetSetting", {"TenantId": TENANT, "Name": "node.upgrades", "Value": "automatic"}, key=second)
time.sleep(3)  # the 201 settles on the value already held: give Accounting the time it would take to append
if account_newest()["eventNumber"] != fact["eventNumber"]:
    fail("the same value again appended a fact")
command("set-setting", "SetSetting", {"TenantId": TENANT, "Name": "node.upgrades", "Value": "auto"}, key=second, expect=400)
print("ok: the same value appends nothing and a value node.upgrades does not take is refused")

# 7. Revoked by the agent itself, naming no key: the 201 comes once the account no longer holds it.
command("revoke-api-key", "RevokeApiKey", {"TenantId": TENANT}, key=second)
if account_with(second)[0] != 401:
    fail("the revoked key still opens the account")
print("ok: the revoked key opens nothing")

print("E2E GREEN: opened, keyed on the page, registered, approved, keyed beside it by the device flow, each revoked on its own, bounded at 10, opted into automatic upgrades, all from Accounting's store")
