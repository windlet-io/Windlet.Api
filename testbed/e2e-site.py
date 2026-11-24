"""THE SITE AND ITS API AS A VISITOR AND AN AGENT MEET THEM: read-only, no account, free, seconds.

The page answers its probe, says what Windlet does in its one h1 and title, with its FAQ, Playground strip, JSON-LD and a PNG to show when shared,
and shows no menu (spec#295, spec#321); robots.txt and the sitemap name each other; /docs and its three guides answer, indexed and linked from the home page (spec#322); it gives the two lines that connect an agent
(best-cli's installer, and `best login` naming the API's manifest), and serves the page an agent's device flow sends a person to; the API answers its manifest, cacheable by its ETag
(private, max-age=300, a 304 to the tag) while a URL with a query string stays no-store (spec#328). Against windlet.io
it also checks that www and http land on https://windlet.io with the path kept.

    python Windlet.Api/testbed/e2e-site.py                    (the testbed: the site :5182, the API :5180)
    WINDLET_SITE=https://windlet.io python Windlet.Api/testbed/e2e-site.py   (production, after a deploy)
"""
import html
import json
import os
import re
import sys
import urllib.request

SITE = os.environ.get("WINDLET_SITE", "http://localhost:5182").rstrip("/")
PROD = not SITE.startswith("http://localhost")
API = SITE if PROD else os.environ.get("WINDLET_API", "http://localhost:5180").rstrip("/")


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, *args, **kwargs):
        return None


def get(url, follow=True, headers=None):
    opener = urllib.request.build_opener() if follow else urllib.request.build_opener(NoRedirect)
    try:
        with opener.open(urllib.request.Request(url, headers={"User-Agent": "windlet-e2e-site", **(headers or {})}), timeout=20) as r:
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

s, h, body = get(f"{API}/.well-known/best")
manifest = json.loads(body) if s == 200 else {}
check(s == 200 and manifest.get("best", {}).get("version"), f"the API's manifest at {API}/.well-known/best ({s})")
etag, cache = h.get("ETag"), h.get("Cache-Control", "")
check(bool(etag) and cache == "private, max-age=300", f"the manifest carries an ETag and private, max-age=300 ({etag}, {cache or 'no Cache-Control'})")
if etag:
    s, h, body = get(f"{API}/.well-known/best", headers={"If-None-Match": etag})
    check(s == 304 and not body, f"the manifest answers 304 to its own ETag ({s})")
s, h, _ = get(f"{API}/.well-known/best?access_token=x")
check("no-store" in h.get("Cache-Control", "") and not h.get("ETag"), f"a manifest URL with a query string is no-store, with no ETag ({h.get('Cache-Control')}, {h.get('ETag')})")

s, _, body = get(f"{API}/api/best/public/queries/get-menu")
menu = json.loads(body) if s == 200 else {}
listed = [o["id"] for o in menu.get("offers", [])] + [f["id"] for f in menu.get("filters", [])]
check(s == 200, f"the public menu answers ({s})")
if PROD:
    check(not listed, f"the public menu lists nothing while market.own_nodes_only holds ({', '.join(listed) or 'empty'})")

s, _, page = get(f"{SITE}/")
check(s == 200, f"the home page answers 200 ({s})")
check("own GPUs.</h1>" in page and page.count("<h1") == 1, "the page says what Windlet does, in its one h1")
title = re.search(r"<title[^>]*>(.*?)</title>", page, re.S)
check(title is not None and "run AI jobs on your team" in title.group(1), f"the title says what Windlet does ({title.group(1) if title else 'no title'})")
check("What does a machine need?" in page and "Train a small GPT" in page, "the page has its FAQ and its Playground strip")
lds = [json.loads(b.split(">", 1)[1]) for b in page.split('<script type="application/ld+json"')[1:] for b in [b.split("</script>", 1)[0]]]
types = [d.get("@type") for ld in lds for d in (ld if isinstance(ld, list) else [ld])]
check({"Organization", "SoftwareApplication", "FAQPage"} <= set(types), f"the page's JSON-LD names the organisation, the application and its FAQ ({', '.join(map(str, types)) or 'none'})")
og = next((m.split('content="', 1)[1].split('"', 1)[0] for m in page.split("<meta")[1:] if 'property="og:image"' in m), "")
check(og.endswith("/assets/og.png") and 'name="twitter:card" content="summary_large_image"' in page, f"a shared link shows the page's picture ({og or 'none'})")
s, h, _ = get(f"{SITE}/assets/og.png")
check(s == 200 and h.get("Content-Type", "").startswith("image/png"), f"the picture answers as a PNG ({s} {h.get('Content-Type')})")
s, _, robots = get(f"{SITE}/robots.txt")
named = next((l.split(":", 1)[1].strip() for l in robots.splitlines() if l.startswith("Sitemap:")), "")
check(s == 200 and "Disallow: /accounts/" in robots and named.endswith("/sitemap.xml"), f"robots.txt keeps accounts out and names the sitemap ({named or 'none'})")
s, _, sitemap = get(f"{SITE}/sitemap.xml")
check(s == 200 and "<urlset" in sitemap and "/</loc>" in sitemap and "/accounts" not in sitemap, f"the sitemap lists the home page ({s})")
if PROD:
    check(named == f"{SITE}/sitemap.xml" and f"<loc>{SITE}/</loc>" in sitemap, f"robots.txt and the sitemap name {SITE}")
DOCS = {
    "/docs": "Windlet docs: your team's GPUs, run by you and your agents",
    "/docs/connect-a-machine": "Connect a GPU machine to Windlet",
    "/docs/run-a-job-from-your-agent": "Run a GPU job on your own machines from your AI agent",
    "/docs/train-a-small-gpt": "Train a small GPT from scratch on your own GPU",
}
guides_nav = re.search(r'<nav class="guides[^"]*"[^>]*>(.*?)</nav>', page, re.S)
for path, want in DOCS.items():
    s, _, doc = get(f"{SITE}{path}")
    canonical = re.search(r'<link rel="canonical" href="([^"]+)"', doc)
    head_title = re.search(r"<title[^>]*>(.*?)</title>", doc, re.S)
    described = re.search(r'<meta name="description" content="([^"]+)"', doc)
    told = html.unescape(head_title.group(1)) if head_title else ""
    check(s == 200 and doc.count("<h1") == 1 and told == want and described and canonical and canonical.group(1) == f"{SITE}{path}",
          f"{path} answers with one h1, its title, description and canonical link ({s}, {told or 'no title'}, {canonical.group(1) if canonical else 'no canonical'})")
    check(f"<loc>{SITE}{path}</loc>" in sitemap, f"the sitemap lists {SITE}{path}")
    check(guides_nav is not None and f'href="{path}"' in guides_nav.group(1), f"the home page's guides link to {path}")
s, _, doc = get(f"{SITE}/docs/connect-a-machine")
check("memory_gib" in doc and "8 GiB stay with the host" in doc and "24 GiB" not in doc and "journalctl -u windlet-node" in doc, "the machine guide says what a machine needs and where its log is")
s, _, doc = get(f"{SITE}/docs/run-a-job-from-your-agent")
check(f"best login windlet --manifest {API.split('://', 1)[1] if API.startswith('https://') else API + '/.well-known/best'}" in doc, "the agent guide gives the home page's sign-up line")
s, _, _ = get(f"{SITE}/docs/no-such-guide")
check(s == 404, f"a guide that does not exist is 404 ({s})")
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
