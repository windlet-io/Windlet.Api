"""THE AGENT'S KEY THROUGH THE API: Windlet.Api on the testbed over Windlet.Accounting and Windlet.Synchroniser, no person.

A throwaway account (`e2e-<uuid>`, an @example.com address) is opened through the API, the way a first sign-in opens it;
a key is minted for it as on the account page; an agent registers by the device flow (RFC 8628), the registration is
approved for the account, and the token endpoint hands the agent its key, which replaces the first; the tenants root finds
it; it is revoked. The person's acts are sent with the platform's dev credential, the one thing here that stands in for
them. Every answer comes from Accounting's store, never the API's memory. Free, seconds.

    python Windlet.Api/testbed/e2e-device.py           (KEEP=1 leaves the account standing)

THE RULE: the run cleans up after itself, whatever happens (atexit, `e2e_support.Cleanup`): the account and the
registration it opened.
"""
import atexit
import json
import time
import uuid

from e2e_support import API, Cleanup, fail, http, new_account, require_consumer, sweep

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


def account_with(key):
    return http("GET", f"{SURFACE}/queries/get-account", headers={"X-Api-Key": key})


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
    fail(f"the page key does not open the account as its one agent key: {s} {str(view)[:300]}")
print("ok: the page key opens the account")

# 3. An agent registers; the code it shows is Accounting's.
s, asked = http("POST", f"{API}/api/best/auth/device", form={"client_id": "e2e-lane", "connection": "e2e-lane", "agent_label": f"{TENANT} device lane"})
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

# 5. The token endpoint hands the agent its key once the account opens with it: one key per account, so the page key goes.
token = poll(device_code, lambda s, a: s == 200, "the agent's key, once")
second = token["access_token"]
if json.dumps(token).count(second) != 1 or "<access_token>" not in json.dumps(token["mcp"]):
    fail("the token answer holds the key outside access_token, or its mcp block does not say where the key goes")
if token.get("tenant_id") != TENANT or token.get("name") != "e2e-lane":
    fail(f"the credential block names {token.get('tenant_id')} / {token.get('name')}")
s, view = account_with(second)
if s != 200 or [k["label"] for k in view["keys"] if k["kind"] == "agent"] != ["e2e-lane"]:
    fail(f"the agent's key does not open the account under the connection's name: {s} {str(view)[:300]}")
if account_with(first)[0] != 401:
    fail("the page key still opens the account after the agent's replaced it")
print("ok: the agent's key replaced the page key")
s, root = http("GET", f"{API}/api/best/tenants", headers={"X-Api-Key": second})
if s != 200 or root["tenants"][0]["tenant_id"] != TENANT:
    fail(f"the tenants root did not find the account by its key: {s} {str(root)[:300]}")
print("ok: the tenants root finds the account by the agent's key")
s, again = http("POST", f"{API}/api/best/auth/token", form={"grant_type": GRANT, "device_code": device_code, "client_id": "e2e-lane"})
if s != 400 or again.get("error") != "invalid_grant":
    fail(f"the device code was redeemed twice: {s} {again.get('error') if isinstance(again, dict) else ''}")  # never the answer: a 200 carries a key
print("ok: the device code is redeemed once")

# 6. Revoked by the agent itself: the 201 comes once the account holds no key.
command("revoke-api-key", "RevokeApiKey", {"TenantId": TENANT}, key=second)
if account_with(second)[0] != 401:
    fail("the revoked key still opens the account")
print("ok: the revoked key opens nothing")

print("E2E GREEN: opened, keyed on the page, registered, approved, keyed by the device flow and revoked, all from Accounting's store")
