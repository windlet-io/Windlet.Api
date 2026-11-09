"""A WORKSPACE'S PEOPLE THROUGH THE BUS: Windlet.Accounting and Windlet.Synchroniser on the testbed, no API, no person.

Two throwaway accounts open a workspace by commands published straight onto `sbq-windlet-accounting`, with the ids the edge
would write: an invitation answered each way, a hand-over, a removal, a departure and a close, each step read back from the
documents the Synchroniser projects into `windlet-platform-dev`, in the partitions the API's gates will read. Free, seconds.

    python Windlet.Api/testbed/e2e-workspaces.py           (KEEP=1 leaves it all standing)

THE RULE: the run cleans up after itself, whatever happens (atexit, `e2e_support.Cleanup`, the invitations by their workspace).
"""
import atexit
import json
import os
import time
import urllib.parse
import uuid

from e2e_support import ES, INDEX, PLATFORM, QUEUE, RABBIT, Cleanup, delete_invitations, end_cleanup, fail, http, new_account, require_consumer, sweep

OWNER, OWNER_EMAIL = new_account()
MARIA, MARIA_EMAIL = new_account()
WORKSPACE = str(uuid.uuid4())
last_ms = 0


def stamp():
    # A command stamped at or before the last change reads as a replay, so every step is stamped strictly later, to the millisecond.
    global last_ms
    last_ms = max(int(time.time() * 1000), last_ms + 1)
    return time.strftime("%Y-%m-%dT%H:%M:%S", time.gmtime(last_ms // 1000)) + f".{last_ms % 1000:03d}Z"


def publish(kind, schema, data):
    envelope = {"Id": str(uuid.uuid4()), "Time": stamp(),
                "Type": kind, "Source": "accounting", "DataSchema": f"{schema}/1.0", "DataContentType": "application/json", "Data": data}
    s, r = http("POST", f"{RABBIT}/api/exchanges/%2F/amq.default/publish",
                {"properties": {}, "routing_key": QUEUE, "payload": json.dumps(envelope), "payload_encoding": "string"}, auth="guest:guest")
    if s != 200 or not r.get("routed"):
        fail(f"{kind} was not routed to {QUEUE}: {s} {r}")
    print(f"published {kind}")


def people(kind, schema, tenant=WORKSPACE, **fields):
    publish(kind, schema, {"CorrelationId": WORKSPACE, "TenantId": tenant, **fields})


def read(partition, doc_id):
    s, r = http("GET", f"{ES}/{INDEX}/_doc/{urllib.parse.quote(partition + ':' + doc_id, safe='')}")
    return r["_source"] if s == 200 else None


def holds(what, partition, doc_id, until, seconds=20):
    """Waits for the document to read so; `until` takes the document, or None once it is gone."""
    deadline = time.time() + seconds
    doc = None
    while time.time() < deadline:
        doc = read(partition, doc_id)
        if until(doc):
            print(f"ok: {what}")
            return doc
        time.sleep(0.5)
    fail(f"{what}: {partition}:{doc_id} reads {json.dumps(doc)[:400] if doc else 'nothing'}")


def member(person):
    return WORKSPACE, f"member:{person}"


def membership(person):
    return person, f"membership:{WORKSPACE}"


def role(expected):
    return lambda d: d is not None and d.get("role") == expected


def gone(d):
    return d is None


def invite(email, by=OWNER, by_email=OWNER_EMAIL):
    invitation = str(uuid.uuid4())
    people("InviteMember", "invite-member", InvitationId=invitation, Email=email.upper(), InvitedBy=by, InvitedByEmail=by_email)
    holds("an invitation waits in the platform's partition, its email lower case", PLATFORM, invitation,
          lambda d: d is not None and d.get("docType") == "Invitation" and d.get("status") == "pending" and d.get("email") == email and d.get("workspaceId") == WORKSPACE)
    return invitation


def status(expected):
    return lambda d: d is not None and d.get("status") == expected


require_consumer()
sweep()
cleanups = [Cleanup(OWNER), Cleanup(MARIA), Cleanup(WORKSPACE)]


def clean_up():
    if os.environ.get("KEEP") == "1":
        print(f"KEEP=1: workspace {WORKSPACE} and its people left standing")
        return
    problems = [problem for cleanup in cleanups for problem in cleanup.tidy()]
    try:
        deleted = delete_invitations(WORKSPACE)
    except Exception:
        deleted = None
    if deleted is None:
        problems.append("the index did not delete its invitations")
    end_cleanup(WORKSPACE, problems)


atexit.register(clean_up)
print(f"workspace {WORKSPACE}, owner {OWNER}, member {MARIA}")

publish("OnboardIndividual", "onboard-individual", {"UserId": OWNER, "Email": OWNER_EMAIL})
publish("OnboardIndividual", "onboard-individual", {"UserId": MARIA, "Email": MARIA_EMAIL})
holds("two people, each with an account", MARIA, MARIA, lambda d: d is not None and d.get("kind") == "individual")

people("CreateWorkspace", "create-workspace", OWNER, Name="e2e workspace", OwnerEmail=OWNER_EMAIL)
holds("the workspace is an account of its own, in its own partition, named with its owner", WORKSPACE, WORKSPACE,
      lambda d: d is not None and d.get("docType") == "Account" and d.get("kind") == "workspace" and d.get("name") == "e2e workspace" and d.get("ownerId") == OWNER)
holds("its owner is a member, what the gates read", *member(OWNER), role("owner"))
holds("and their list holds it", *membership(OWNER), lambda d: role("owner")(d) and d.get("name") == "e2e workspace")
if read(OWNER, OWNER).get("kind") != "individual":
    fail("the owner's own account changed")

declined = invite(MARIA_EMAIL)
people("DeclineInvitation", "decline-invitation", MARIA, InvitationId=declined, MemberEmail=MARIA_EMAIL)
holds("a declined invitation reads so", PLATFORM, declined, status("declined"))

cancelled = invite(MARIA_EMAIL)
people("CancelInvitation", "cancel-invitation", InvitationId=cancelled, CancelledBy=OWNER)
holds("a withdrawn invitation reads so", PLATFORM, cancelled, status("cancelled"))
if read(*member(MARIA)) is not None:
    fail("an invitation answered no made a member")

accepted = invite(MARIA_EMAIL)
people("AcceptInvitation", "accept-invitation", MARIA, InvitationId=accepted, MemberId=MARIA, MemberEmail=MARIA_EMAIL)
holds("joining makes a member, what the gates read", *member(MARIA), lambda d: role("member")(d) and d.get("email") == MARIA_EMAIL)
holds("and their list holds it", *membership(MARIA), role("member"))
holds("the invitation reads accepted", PLATFORM, accepted, status("accepted"))

people("SetMemberRole", "set-member-role", MemberId=MARIA, RoleId="admin", SetBy=OWNER)
holds("a member made admin, what the gates read", *member(MARIA), role("admin"))
holds("and their list holds it", *membership(MARIA), role("admin"))
people("SetMemberRole", "set-member-role", MemberId=MARIA, RoleId="member", SetBy=OWNER)
holds("and back", *member(MARIA), role("member"))
holds("and their list holds that", *membership(MARIA), role("member"))

people("HandOverWorkspace", "hand-over-workspace", NewOwnerId=MARIA, HandedBy=OWNER)
holds("a hand-over: the account names its new owner", WORKSPACE, WORKSPACE, lambda d: d is not None and d.get("ownerId") == MARIA)
for person, expected in ((MARIA, "owner"), (OWNER, "member")):
    holds(f"a hand-over: the {expected}'s role in the workspace", *member(person), role(expected))
    holds(f"a hand-over: the {expected}'s role in their list", *membership(person), role(expected))

people("RemoveMember", "remove-member", MemberId=OWNER, RemovedBy=MARIA)
holds("a removed member is gone from the workspace", *member(OWNER), gone)
holds("and from their list", *membership(OWNER), gone)

# Who is out invites nobody: the workspace's people only change on a member's word, so their invitation is a no-op with no document.
refused = str(uuid.uuid4())
people("InviteMember", "invite-member", InvitationId=refused, Email=new_account()[1], InvitedBy=OWNER, InvitedByEmail=OWNER_EMAIL)

back = invite(OWNER_EMAIL, MARIA, MARIA_EMAIL)
if read(PLATFORM, refused) is not None:
    fail("a person no longer in the workspace invited someone")
people("AcceptInvitation", "accept-invitation", OWNER, InvitationId=back, MemberId=OWNER, MemberEmail=OWNER_EMAIL)
holds("the removed person comes back on a new invitation", *member(OWNER), role("member"))
people("LeaveWorkspace", "leave-workspace", MemberId=OWNER)
holds("a member who leaves is gone from the workspace", *member(OWNER), gone)
holds("and from their list", *membership(OWNER), gone)

waiting = invite(OWNER_EMAIL, MARIA, MARIA_EMAIL)
people("CloseWorkspace", "close-workspace", ClosedBy=MARIA, Reason="e2e run")
holds("a close: nobody is in", *member(MARIA), gone)
holds("a close: nobody's list holds it", *membership(MARIA), gone)
holds("a close: the invitation still waiting reads closed", PLATFORM, waiting, status("closed"))
holds("a close: its account is closed", WORKSPACE, WORKSPACE, lambda d: d is not None and d.get("closedAt"))
if read(PLATFORM, accepted).get("status") != "accepted":
    fail("a close changed an invitation already answered")

print("E2E GREEN: a workspace's people through the bus, each step read back from the projection")
