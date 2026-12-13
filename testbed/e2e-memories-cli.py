"""A WORKSPACE'S MEMORIES WITH best-cli, AS AN OUTSIDER: Windlet.Api on the testbed over Accounting, Windlet.Memorising and the Synchroniser.

A throwaway person signs in with `best login` by the device flow and opens a workspace. Their agent finds the recipe for remembering
what it learnt, records memories of an issue on the workspace's route, reads them back with recall-memories by issue, tag and kind,
corrects one with Supersedes, is told what it cannot record (content over 4,000 characters, a MemoryId used for other words), forgets
the correction so the memory it corrected is live again, and hears each change as MemoryChanged with `best events`, never its content.
Its own account's route takes and reads no memory (Windlet.Ui#277).

Everything the person's agent does goes through `best`. What stands in for what no outsider does: the platform's dev credential opens the
account and approves its sign-in (a browser, on windlet.io). Free, under a minute.

    python Windlet.Api/testbed/e2e-memories-cli.py           (KEEP=1 leaves it all standing)

`WINDLET_BEST` names the best-cli to run, by default `best` on the PATH: it must know `--tenant`.

THE RULE: the run cleans up after itself, whatever happens (atexit, `e2e_support.Cleanup`: the account's and the workspace's streams,
the issue's memories stream among them, and their documents; the run's credential file).
"""
import atexit
import json
import os
import shutil
import subprocess
import tempfile
import time
import urllib.parse
import uuid

from e2e_support import API, PLATFORM_KEY, RABBIT, Cleanup, end_cleanup, fail, http, new_account, require_consumer, sweep

BEST = os.environ.get("WINDLET_BEST", "best")
MEMORISING_QUEUE = "sbq-windlet-memorising"
# Windlet.Memorising's key for a workspace's memories of an issue: UUID v5 in its commands' namespace (crates/memorising/src/commands.rs).
COMMANDS_NAMESPACE = uuid.UUID("b8bfc711-ee0b-4151-a4fd-26a749825f7b")
ISSUE = "https://git.example.org/acme/robot/issues/7"
OTHER_ISSUE = "https://github.com/acme/arm/issues/3"
home = tempfile.mkdtemp(prefix="windlet-e2e-best-")
credentials = os.path.join(home, "credentials.json")
cleanups = {}


def clean_up():
    if os.environ.get("KEEP") == "1":
        print(f"KEEP=1: {list(cleanups)} left standing; the credential file is {credentials}")
        return
    problems = []
    for cleanup in cleanups.values():
        problems += cleanup.tidy()
    shutil.rmtree(home, ignore_errors=True)
    if os.path.exists(home):
        problems.append("the run's credential file still stands")
    end_cleanup("a workspace's memories", problems)


atexit.register(clean_up)


def eventually(what, probe, seconds=30):
    deadline = time.time() + seconds
    while True:
        value = probe()
        if value:
            return value
        if time.time() > deadline:
            fail(f"{what} did not hold within {seconds}s")
        time.sleep(0.5)


def platform(tenant, schema, kind, data):
    """What stands in for the person's browser, and for what opens an account."""
    envelope = {"specversion": "1.0", "id": str(uuid.uuid4()), "source": "e2e-memories-cli", "type": kind,
                "datacontenttype": "application/json", "dataschema": f"{schema}/1.0", "data": data}
    s, r = http("POST", f"{API}/api/best/tenants/{tenant}/commands", envelope, headers={"X-Api-Key": PLATFORM_KEY, "Content-Type": "application/cloudevents+json"})
    if s != 201:
        fail(f"{schema} answered {s}: {str(r)[:300]}")
    return r


def best(*args, tenant=None, stdin=None):
    command = [BEST, "--json", *(["--tenant", tenant] if tenant else []), *args]
    p = subprocess.run(command, input=stdin, capture_output=True, text=True, encoding="utf-8", timeout=120,
                       env={**os.environ, "BEST_MCP_CREDENTIALS_FILE": credentials})
    return p.returncode, p.stdout, p.stderr


def holds(args, tenant=None):
    code, out, err = best(*args, tenant=tenant)
    if code != 0:
        fail(f"best {' '.join(args)}{f' on {tenant}' if tenant else ''} exited {code}: {err.strip()[:400]}")
    return json.loads(out) if out.strip() else None


def ask(query, tenant=None, **params):
    return holds(["query", "e2e-memories", query, *[x for k, v in params.items() for x in ("--param", f"{k}={v}")]], tenant)


def send(schema, data, tenant=None):
    return holds(["send", "e2e-memories", schema, "--data", json.dumps(data), "--yes"], tenant)


def recalled(tenant, **params):
    return [(m["memory_id"], m["status"]) for m in ask("recall-memories", tenant, **params)["memories"]]


def remember(workspace, memory_id, content, kind="reasoning", tags=("testing",), issue=ISSUE, supersedes=None):
    data = {"MemoryId": memory_id, "Project": "windlet", "Issue": issue, "Kind": kind, "Content": content, "Tags": list(tags),
            "Change": ["https://git.dotquant.io/Amarcode-Studios/Windlet.Memorising/commit/0123456789abcdef0123456789abcdef01234567"]}
    if supersedes:
        data["Supersedes"] = supersedes
    send("remember", data, workspace)


s, _ = http("GET", f"{API}/healthz")
if s != 200:
    fail(f"the API does not answer on {API} (start the testbed first): {s}")
if "--tenant" not in subprocess.run([BEST, "query", "--help"], capture_output=True, text=True).stdout:
    fail(f"{BEST} does not know --tenant: install a newer best-cli, or name one with WINDLET_BEST")
require_consumer()
s, q = http("GET", f"{RABBIT}/api/queues/%2F/{MEMORISING_QUEUE}", auth="guest:guest")
if s != 200 or not q.get("consumers"):
    fail(f"Windlet.Memorising is not consuming {MEMORISING_QUEUE} (restart-component.ps1 memorising): {s}")
sweep()

PERSON, EMAIL = new_account()
cleanups[PERSON] = Cleanup(PERSON, walk=False)
platform(PERSON, "onboard-individual", "OnboardIndividual", {"UserId": PERSON, "Email": EMAIL})
eventually(f"{PERSON} opened", lambda: http("GET", f"{API}/api/best/tenants/{PERSON}/queries/get-account", headers={"X-Api-Key": PLATFORM_KEY})[0] == 200)
s, asked = http("POST", f"{API}/api/best/auth/device", form={"client_id": "best-cli", "connection": "e2e-memories", "agent_label": f"{PERSON} memories lane"})
if s != 200:
    fail(f"the device endpoint answered {s}: {str(asked)[:300]}")
cleanups[PERSON].registration(str(uuid.UUID(asked["device_code"].split(".", 1)[0])))
platform(PERSON, "approve-registration", "ApproveRegistration", {"CorrelationId": str(uuid.UUID(asked["device_code"].split(".", 1)[0])), "TenantId": PERSON, "UserCode": asked["user_code"]})
code, out, err = best("login", "e2e-memories", "--manifest", API, "--device-code", "-", stdin=asked["device_code"])
if code != 0:
    fail(f"best login exited {code}: {err.strip()[:400]}")
print("ok: signed in with best login")

workspace = send("create-workspace", {"TenantId": PERSON, "Name": "Acme Robotics"})["correlationId"]
cleanups[workspace] = Cleanup(workspace, walk=False)
cleanups[workspace].stream(f"WindletAccounting-Collaborating-{workspace}")
for issue in (ISSUE, OTHER_ISSUE):
    key = uuid.uuid5(COMMANDS_NAMESPACE, "memorising\n" + workspace.lower() + "\n" + issue.lower())
    cleanups[workspace].stream(f"WindletMemorising-Memorising-{key}")
eventually("the workspace opened", lambda: ask("get-account", workspace).get("kind") == "workspace")
print(f"ok: workspace {workspace} opened")

# 1. Found from the surface: the recipe, its commands on the workspace's route and not on the person's own.
recipes = {w["id"].rsplit(".", 1)[-1] for w in holds(["workflows", "e2e-memories"], workspace)["workflows"]}
if "remember-what-you-learnt" not in recipes:
    fail(f"the workspace's route does not offer remember-what-you-learnt: {sorted(recipes)}")
recipe = holds(["workflows", "e2e-memories", "io.windlet.workflows.remember-what-you-learnt"], workspace)
if not all(f'"{name}' in json.dumps(recipe) or f"/{name}/" in json.dumps(recipe) for name in ("recall-memories", "remember", "forget")):
    fail(f"the recipe does not lead with recall-memories and remember: {str(recipe)[:400]}")
code, out, err = best("send", "e2e-memories", "remember", "--data", json.dumps({"MemoryId": str(uuid.uuid4()), "Project": "windlet", "Issue": ISSUE, "Kind": "lesson", "Content": "x"}), "--yes")
if code == 0:
    fail("the person's own account's route took a memory")
code, out, err = best("query", "e2e-memories", "recall-memories")
if code == 0 or "workspace's route" not in out + err:
    fail(f"recall-memories on the person's own route exited {code}: {(out + err).strip()[:300]}")
print("ok: the recipe is on the workspace's route, and the person's own route takes and reads no memory")

# 2. Remembered and recalled, by issue, tag and kind, oldest first.
first, second, lesson = str(uuid.uuid4()), str(uuid.uuid4()), str(uuid.uuid4())
remember(workspace, first, "Kept the parser pure: the clock is passed in, so tests fix it.")
remember(workspace, lesson, "Read the provider's terms before selling its service.", kind="lesson", tags=("terms", "testing"), issue=OTHER_ISSUE)
eventually("both memories recalled", lambda: recalled(workspace) == [(first, "live"), (lesson, "live")])
memory = ask("recall-memories", workspace, issue=ISSUE)["memories"][0]
if (memory["content"], memory["tags"], memory["kind"], memory["author"]["id"], memory["author"]["kind"]) != ("Kept the parser pure: the clock is passed in, so tests fix it.", ["testing"], "reasoning", PERSON, "agent"):
    fail(f"recall-memories by issue reads {memory}")
if recalled(workspace, tag="terms") != [(lesson, "live")] or recalled(workspace, kind="reasoning") != [(first, "live")]:
    fail("recall-memories by tag or kind reads otherwise")
page = ask("recall-memories", workspace, limit=1)
if [m["memory_id"] for m in page["memories"]] != [first] or not page["next"] or [m["memory_id"] for m in ask("recall-memories", workspace, limit=1, after=page["next"])["memories"]] != [lesson]:
    fail(f"recall-memories pages otherwise: {page}")
if ask("list-memory-projects", workspace)["projects"] != [{"project": "windlet", "memories": 2, "live": 2}]:
    fail(f"list-memory-projects reads {ask('list-memory-projects', workspace)}")
if "list-memory-projects" not in json.dumps(recipe):
    fail("the recipe does not name list-memory-projects before remember")
code, out, err = best("send", "e2e-memories", "remember", "--tenant", workspace, "--data", json.dumps({"MemoryId": str(uuid.uuid4()), "Project": "windlet", "Issue": ISSUE, "Kind": "lesson", "Content": "x", "Change": ["0123456789abcdef0123456789abcdef01234567"]}), "--yes")
if code == 0 or "Change" not in out + err:
    fail(f"a bare SHA in Change was taken, or refused without naming the field ({code}): {(out + err).strip()[:300]}")
print("ok: remembered on the workspace's route and recalled by issue, tag and kind, a page at a time, with its author; its projects listed, and a bare SHA refused")

# 3. Corrected by a new memory, refused what it cannot take, and a correction forgotten brings back what it corrected.
remember(workspace, second, "Corrected: the clock is a parameter of the handler, not of the parser.", supersedes=first)
eventually("the correction supersedes", lambda: recalled(workspace, issue=ISSUE) == [(second, "live")])
remember(workspace, first, "Other words under a MemoryId already used.")
remember(workspace, str(uuid.uuid4()), "x" * 4001, kind="lesson")
refusals = eventually("both refusals told back", lambda: (r := ask("recall-memories", workspace, status="refused")["memories"]) and len(r) == 2 and r)
if sorted(m["field"] for m in refusals) != ["Content", "MemoryId"] or any(m["content"] for m in refusals):
    fail(f"the refusals read {refusals}")
send("forget", {"Issue": ISSUE, "MemoryId": second, "Reason": "The correction was wrong after all."}, workspace)
eventually("the corrected memory live again", lambda: recalled(workspace, issue=ISSUE) == [(first, "live")])
if (dict(recalled(workspace, status="all", issue=ISSUE)).get(second)) != "forgotten":
    fail("the forgotten memory does not read forgotten")
gone = [m for m in ask("recall-memories", workspace, status="forgotten", issue=ISSUE)["memories"] if m["memory_id"] == second]
if not gone or gone[0]["content"] is not None or not gone[0]["reason"]:
    fail(f"a forgotten memory keeps why it went and serves no content: {gone}")
print("ok: a correction supersedes, what cannot be recorded is told back by its field, and a forgotten correction brings the memory back without its content")

# 4. Each change heard on the workspace's stream, never its content.
def told():
    seen = (holds(["events", "e2e-memories", "--type", "MemoryChanged", "--limit", "100"], workspace) or {}).get("events", [])
    return seen if {"MemoryRemembered", "MemoryRefused", "MemoryForgotten"} <= {e["data"].get("event") for e in seen} else None
seen = eventually("MemoryChanged told", told)
if any("parser" in json.dumps(e) or "terms before" in json.dumps(e) for e in seen):
    fail(f"MemoryChanged carries content: {str(seen)[:400]}")
print(f"ok: {len(seen)} MemoryChanged told on the workspace's stream, ids and status only")
print("E2E GREEN")
