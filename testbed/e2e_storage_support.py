"""The testbed's object store, as two lanes need it: a request signed with the credential, for a lane's own setup and sweep, never a renter's."""
import datetime
import hashlib
import hmac
import json
import os
import urllib.error
import urllib.parse
import urllib.request
import xml.etree.ElementTree as ET

from e2e_support import fail

SRC = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "src", "Api", "appsettings.Development.json")
with open(SRC, encoding="utf-8") as f:
    STORAGE = json.load(f)["Storage"]
ENDPOINT = os.environ.get("WINDLET_STORAGE", STORAGE["Endpoint"]).rstrip("/")
BUCKET = STORAGE["Bucket"]
ACCESS = STORAGE["AccessKey"]
SECRET = STORAGE["SecretKey"]
REGION = STORAGE.get("Region", "us-east-1")
HOST = urllib.parse.urlparse(ENDPOINT).netloc


def _hmac(key, text):
    return hmac.new(key, text.encode(), hashlib.sha256).digest()


def _quote(value):
    return urllib.parse.quote(value, safe="-_.~")


def s3(method, path, query=None, body=b"", extra=None):
    """A request to the store signed with the credential, as the API's own adapter signs: for the lane's own setup and sweep, never a renter's."""
    query = dict(query or {})
    now = datetime.datetime.now(datetime.timezone.utc)
    amz = now.strftime("%Y%m%dT%H%M%SZ")
    date = amz[:8]
    payload = hashlib.sha256(body).hexdigest()
    headers = {"host": HOST, "x-amz-content-sha256": payload, "x-amz-date": amz, **(extra or {})}
    signed = sorted(headers)
    canonical_query = "&".join(f"{_quote(k)}={_quote(v)}" for k, v in sorted(query.items()))
    canonical = "\n".join([method, urllib.parse.quote(path, safe="/-_.~"), canonical_query,
                           "".join(f"{k}:{headers[k].strip()}\n" for k in signed), ";".join(signed), payload])
    scope = f"{date}/{REGION}/s3/aws4_request"
    to_sign = "\n".join(["AWS4-HMAC-SHA256", amz, scope, hashlib.sha256(canonical.encode()).hexdigest()])
    key = _hmac(_hmac(_hmac(_hmac(("AWS4" + SECRET).encode(), date), REGION), "s3"), "aws4_request")
    signature = hmac.new(key, to_sign.encode(), hashlib.sha256).hexdigest()
    headers["Authorization"] = f"AWS4-HMAC-SHA256 Credential={ACCESS}/{scope}, SignedHeaders={';'.join(signed)}, Signature={signature}"
    url = f"{ENDPOINT}{path}" + (f"?{canonical_query}" if canonical_query else "")
    return raw(method, url, body or None, {k: v for k, v in headers.items() if k != "host"})


def raw(method, url, body=None, headers=None):
    request = urllib.request.Request(url, data=body, method=method, headers=headers or {})
    try:
        with urllib.request.urlopen(request, timeout=60) as r:
            return r.status, r.read(), r.headers
    except urllib.error.HTTPError as e:
        return e.code, e.read(), e.headers


def ensure_bucket():
    s, body, _ = s3("PUT", f"/{BUCKET}")
    if s not in (200, 409):
        fail(f"the store refused the bucket {BUCKET}: {s} {body[:200]!r}")


def sweep_prefix(tenant):
    """Everything under the account's prefix and the unfinished uploads off the bucket. Answers what went wrong, or None."""
    if os.environ.get("KEEP") == "1":
        return None
    try:
        for prefix in (f"{tenant}/", "_uploads/"):
            while True:
                s, body, _ = s3("GET", f"/{BUCKET}/", {"list-type": "2", "prefix": prefix})
                if s != 200:
                    return f"the bucket did not list {prefix}: {s}"
                keys = [e.text for e in ET.fromstring(body).iter() if e.tag.endswith("Key")]
                if not keys:
                    break
                for key in keys:
                    s, _, _ = s3("DELETE", f"/{BUCKET}/{key}")
                    if s not in (200, 204):
                        return f"the bucket did not delete {key}: {s}"
    except Exception as e:
        return f"the bucket could not be swept: {e}"
    return None
