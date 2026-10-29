"""THE SPEED TEST'S LAYER (spec#165): the one layer a node downloads from the platform's registry to measure its link when it
starts, put on a registry as the tagged image stacks/speed-test:1 that no catalogue lists.

Its bytes are made from a fixed seed, so the layer has the same digest on every registry it is put on: Registry:SpeedTest in
src/Api/appsettings.json names it once for windlet.io and the testbed alike. They are incompressible, as a model's weights
are, so no compression on the path flatters the rate. Putting it again finds it there and changes nothing.

    python Windlet.Api/testbed/speed_test_layer.py registry.windlet.io     (an administrator's admin key on standard input)

The key logs in as the platform tenant, as an administrator pushing a stack does (stacks/README.md), and is never printed.
e2e-admin.py puts it on the testbed's registry with the admin key it is given.
"""
import base64
import hashlib
import json
import sys
import urllib.error
import urllib.parse
import urllib.request

REPOSITORY = "stacks/speed-test"
TAG = "1"
SEED = b"windlet speed test 1"
SIZE = 256 << 20
EMPTY = b"{}"


def layer():
    """The layer's bytes: SIZE of them, the same every time."""
    return hashlib.shake_256(SEED).digest(SIZE)


def digest(data):
    return "sha256:" + hashlib.sha256(data).hexdigest()


def setting(data=None):
    """Registry:SpeedTest's value for the layer."""
    return f"{REPOSITORY}@{digest(data if data is not None else layer())}"


def scheme(registry):
    return "http" if registry.startswith(("localhost", "127.")) else "https"


def _send(method, url, token=None, data=None, headers=None):
    h = dict(headers or {})
    if token:
        h["Authorization"] = f"Bearer {token}"
    req = urllib.request.Request(url, data=data, method=method, headers=h)
    try:
        with urllib.request.urlopen(req, timeout=600) as r:
            return r.status, dict(r.headers), r.read()
    except urllib.error.HTTPError as e:
        return e.code, dict(e.headers), e.read()


def _token(registry, platform, key):
    """A push of the repository, from the realm the registry names in its challenge: the platform tenant and the admin key."""
    base = f"{scheme(registry)}://{registry}"
    status, headers, _ = _send("GET", f"{base}/v2/")
    challenge = headers.get("WWW-Authenticate") or headers.get("Www-Authenticate") or ""
    params = dict(part.split("=", 1) for part in challenge.removeprefix("Bearer ").split(",") if "=" in part) if challenge.startswith("Bearer ") else {}
    params = {k.strip(): v.strip().strip('"') for k, v in params.items()}
    if status != 401 or "realm" not in params:
        raise RuntimeError(f"{registry} answered /v2/ with {status} and no token challenge")
    # The testbed registry's realm is the API as Docker's VM reaches it; this machine reaches it on its own loopback.
    realm = params["realm"].replace("host.docker.internal", "localhost")
    query = urllib.parse.urlencode({"service": params.get("service", registry), "scope": f"repository:{REPOSITORY}:pull,push"})
    basic = base64.b64encode(f"{platform}:{key}".encode()).decode()
    status, _, body = _send("GET", f"{realm}?{query}", headers={"Authorization": f"Basic {basic}"})
    if status != 200:
        raise RuntimeError(f"the registry's realm refused the admin key: {status}")
    return json.loads(body)["token"]


def _blob(registry, token, data):
    base = f"{scheme(registry)}://{registry}/v2/{REPOSITORY}"
    d = digest(data)
    status, _, _ = _send("HEAD", f"{base}/blobs/{d}", token)
    if status == 200:
        return False
    status, headers, body = _send("POST", f"{base}/blobs/uploads/", token)
    if status != 202:
        raise RuntimeError(f"the upload was not opened: {status} {body[:200]!r}")
    location = urllib.parse.urljoin(f"{scheme(registry)}://{registry}", headers["Location"])
    location += ("&" if "?" in location else "?") + urllib.parse.urlencode({"digest": d})
    status, _, body = _send("PUT", location, token, data, {"Content-Type": "application/octet-stream", "Content-Length": str(len(data))})
    if status != 201:
        raise RuntimeError(f"the blob {d} was not taken: {status} {body[:200]!r}")
    return True


def put(registry, key, platform="platform-001"):
    """The layer and its tagged image on the registry. Answers the setting's value and whether anything was pushed."""
    data = layer()
    token = _token(registry, platform, key)
    pushed = _blob(registry, token, EMPTY)
    pushed = _blob(registry, token, data) or pushed
    manifest = json.dumps({
        "schemaVersion": 2,
        "mediaType": "application/vnd.oci.image.manifest.v1+json",
        "artifactType": "application/vnd.windlet.speed-test.v1",
        "config": {"mediaType": "application/vnd.oci.empty.v1+json", "digest": digest(EMPTY), "size": len(EMPTY)},
        "layers": [{"mediaType": "application/octet-stream", "digest": digest(data), "size": len(data)}],
    }, separators=(",", ":")).encode()
    status, _, body = _send("PUT", f"{scheme(registry)}://{registry}/v2/{REPOSITORY}/manifests/{TAG}", token, manifest,
                            {"Content-Type": "application/vnd.oci.image.manifest.v1+json"})
    if status != 201:
        raise RuntimeError(f"the manifest was not taken: {status} {body[:200]!r}")
    return setting(data), pushed


if __name__ == "__main__":
    if len(sys.argv) != 2:
        sys.exit("usage: speed_test_layer.py <registry host>, the admin key on standard input")
    value, pushed = put(sys.argv[1], sys.stdin.readline().strip())
    print(f"{'pushed' if pushed else 'already there'}: {REPOSITORY}:{TAG}; Registry:SpeedTest = {value}")
