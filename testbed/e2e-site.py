"""THE SITE AND ITS API AS A VISITOR AND AN AGENT MEET THEM: read-only, no account, free, seconds.

The page answers its probe, says what Windlet is and shows no menu or price (spec#295), gives the two lines that connect an agent
(best-cli's installer, and `best login` naming the API's manifest), and serves the page an agent's device flow sends a person to; the API answers its manifest. Against windlet.io
it also checks that www and http land on https://windlet.io with the path kept.

    python Windlet.Api/testbed/e2e-site.py                    (the testbed: the site :5182, the API :5180)
    WINDLET_SITE=https://windlet.io python Windlet.Api/testbed/e2e-site.py   (production, after a deploy)
"""
import json
import os
import sys
import urllib.request

SITE = os.environ.get("WINDLET_SITE", "http://localhost:5182").rstrip("/")
PROD = not SITE.startswith("http://localhost")
API = SITE if PROD else os.environ.get("WINDLET_API", "http://localhost:5180").rstrip("/")


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, *args, **kwargs):
        return None


def get(url, follow=True):
    opener = urllib.request.build_opener() if follow else urllib.request.build_opener(NoRedirect)
    try:
        with opener.open(urllib.request.Request(url, headers={"User-Agent": "windlet-e2e-site"}), timeout=20) as r:
            return r.status, r.headers, r.read().decode(errors="replace")
    except urllib.error.HTTPError as e:
        return e.code, e.headers, e.read().decode(errors="replace")


failures = []


def check(ok, what):
    print(("ok: " if ok else "RED: ") + what)
    if not ok:
        failures.append(what)


s, _, _ = get(f"{SITE}/healthz")
check(s == 200, f"{SITE}/healthz answers 200 ({s})")

s, _, body = get(f"{API}/.well-known/best")
manifest = json.loads(body) if s == 200 else {}
check(s == 200 and manifest.get("best", {}).get("version"), f"the API's manifest at {API}/.well-known/best ({s})")

s, _, body = get(f"{API}/api/best/public/queries/get-menu")
menu = json.loads(body) if s == 200 else {}
listed = [o["id"] for o in menu.get("offers", [])] + [f["id"] for f in menu.get("filters", [])]
check(s == 200, f"the public menu answers ({s})")
if PROD:
    check(not listed, f"the public menu lists nothing while market.own_nodes_only holds ({', '.join(listed) or 'empty'})")

s, _, page = get(f"{SITE}/")
check(s == 200, f"the home page answers 200 ({s})")
check("shared with people you know" in page, "the page says what Windlet is")
shown = [n for n in listed if f">{n}<" in page]
check(not shown and 'id="menu"' not in page, "the page shows no menu" + (f" (shows {', '.join(shown)})" if shown else ""))
check("raw.githubusercontent.com/behavioralstate/best-cli/main/install.sh | sh" in page, "the page gives best-cli's installer")
manifest = API.split("://", 1)[1] if API.startswith("https://") else f"{API}/.well-known/best"
check(f"best login windlet --manifest {manifest}" in page, f"the sign-up line names {manifest}")

s, _, _ = get(f"{SITE}/activate")
check(s == 200, f"the device flow's page {SITE}/activate answers 200 ({s})")

if PROD:
    host = SITE.split("://", 1)[1]
    s, h, _ = get(f"https://www.{host}/.well-known/best", follow=False)
    check(s in (301, 308) and h.get("Location") == f"{SITE}/.well-known/best", f"www lands on {SITE} with the path ({s} {h.get('Location')})")
    s, h, _ = get(f"http://{host}/", follow=False)
    check(s in (301, 308) and (h.get("Location") or "").startswith(f"https://{host}"), f"http lands on https ({s} {h.get('Location')})")

print("E2E GREEN: the site and its API" if not failures else f"E2E RED: {len(failures)} check(s) failed")
sys.exit(1 if failures else 0)
