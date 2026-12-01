"""A CANDIDATE IMAGE AGAINST THE IMAGE CONTRACT, ON A CARD, BEFORE ITS DIGEST IS PINNED (spec#356).

For each catalogue entry named, read from this checkout's src/Api/stacks.json, the candidate the catalogue would pin: it runs the
entry's image as a node runs an order (no network, a read-only root, /tmp and /work as scratch, uid 65534, every card, the
inputs read-only under /input, /output its own) on the Docker the environment names, and holds what it does to the contract
the entry names (src/Api/Contract/<version>/, what get-contract serves):
- a template ends with exit 0; every line it prints that starts with windlet-training/1 is one JSON object the training line's
  schema takes, and a template that names measures prints each at least once;
- a template that declares resume leaves its resume_file in /output, and an order of it continued from that output, its resume
  args added with {dir} as /input/orders/<id>, ends with exit 0 and charts again;
- a server, given an output of this run that holds the file it loads (as /input/orders/<id>/, its {file} that file's path), answers
  POST /v1/chat/completions on its port with a reply the chat response's schema takes, and a conversation whose last message is not
  the user's with a 400 and error.message.
An input with an example is downloaded and checked by its size and SHA-256; one without is given with --input.

Docker is the host's own, or another's by DOCKER_HOST, such as a rented GPU machine's: DOCKER_HOST=ssh://root@<ip>, the key in the
ssh agent. The images are pulled with this Docker's own login: an administrator's for the Playground's namespace. Its containers
and volumes, named wic-<run>-, are removed after; the images stay. Minutes to tens of minutes, the run's own time on the card; the
machine is whoever rents it's to give back.

    DOCKER_HOST=ssh://root@<ip> python Windlet.Api/testbed/e2e-image-contract.py planted-bugs fine-tune adapter-chat --set planted-bugs:--steps=10 --resume-set planted-bugs:--steps=20 --set fine-tune:--steps=20
"""
import argparse
import hashlib
import json
import os
import re
import subprocess
import sys
import tempfile
import time
import urllib.request
import uuid
from pathlib import Path

from jsonschema import Draft202012Validator

ROOT = Path(__file__).resolve().parent.parent
LINE = "windlet-training/1 "
LINE_MOST = 4096
CHAT_PATH = "/v1/chat/completions"
CLIENT = "curlimages/curl:8.17.0"
HELPER = "busybox:1.37"

failures = []


def check(ok, what):
    print(("ok: " if ok else "FAIL: ") + what, flush=True)
    if not ok:
        failures.append(what)
    return ok


def docker(*args, stdin=None, timeout=None, check_exit=True):
    r = subprocess.run(["docker", *args], input=stdin, capture_output=True, timeout=timeout)
    if check_exit and r.returncode != 0:
        raise SystemExit(f"docker {' '.join(args[:3])} failed ({r.returncode}): {r.stderr.decode(errors='replace')[-600:]}")
    return r


def schema(version, name):
    path = ROOT / "src" / "Api" / "Contract" / version / f"{name}.schema.json"
    if not path.is_file():
        raise SystemExit(f"contract {version} has no {name}.schema.json at {path}")
    return Draft202012Validator(json.loads(path.read_text(encoding="utf-8")))


def parse_sets(given):
    sets = {}
    for item in given:
        name, _, rest = item.partition(":")
        flag, eq, value = rest.partition("=")
        if not name or not flag.startswith("-") or not eq:
            raise SystemExit(f"--set {item}: say <entry>:<flag>=<value>, such as planted-bugs:--steps=10")
        sets.setdefault(name, []).append((flag, value))
    return sets


def parse_inputs(given):
    inputs = {}
    for item in given:
        name, _, rest = item.partition(":")
        target, eq, local = rest.partition("=")
        if not name or not target.startswith("/input/") or not eq or not Path(local).is_file():
            raise SystemExit(f"--input {item}: say <entry>:/input/<path>=<a local file>")
        inputs.setdefault(name, []).append((target, Path(local)))
    return inputs


def args_of(entry, changes):
    args = list(entry["args"])
    for flag, value in changes:
        if flag not in args or args.index(flag) + 1 >= len(args):
            raise SystemExit(f"{entry['name']}: its args set no {flag} to change")
        args[args.index(flag) + 1] = value
    return args


class Run:
    def __init__(self, gpus):
        self.id = uuid.uuid4().hex[:8]
        self.gpus = [] if gpus == "none" else ["--gpus", gpus]
        self.volumes = []
        self.containers = []

    def volume(self, role):
        name = f"wic-{self.id}-{role}"
        docker("volume", "create", name)
        self.volumes.append(name)
        return name

    def helper(self, *mounts_and_command, stdin=None):
        mounts = []
        command = list(mounts_and_command)
        while command and command[0] == "-v":
            mounts += command[:2]
            command = command[2:]
        return docker("run", "--rm", *(["-i"] if stdin is not None else []), *mounts, HELPER, *command, stdin=stdin)

    def writable(self, volume):
        self.helper("-v", f"{volume}:/data", "chown", "65534:65534", "/data")

    def put_files(self, volume, files):
        folder = Path(tempfile.mkdtemp(prefix="wic-"))
        for target, local in files:
            path = folder / target.removeprefix("/input/")
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(local.read_bytes())
        name = f"wic-{self.id}-put-{uuid.uuid4().hex[:6]}"
        docker("create", "--name", name, "-v", f"{volume}:/data", HELPER, "true")
        try:
            docker("cp", os.path.join(str(folder), "."), f"{name}:/data")
        finally:
            docker("rm", "-f", name, check_exit=False)
        self.helper("-v", f"{volume}:/data", "chmod", "-R", "a+rX", "/data")

    def copy(self, source, target, under):
        self.helper("-v", f"{source}:/from:ro", "-v", f"{target}:/to", "sh", "-c", f"mkdir -p '/to/{under}' && cp -a /from/. '/to/{under}/' && chmod -R a+rX /to")

    def files(self, volume):
        out = self.helper("-v", f"{volume}:/data:ro", "find", "/data", "-type", "f").stdout.decode().split()
        return sorted(p.removeprefix("/data/") for p in out)

    def container(self, role):
        name = f"wic-{self.id}-{role}"
        self.containers.append(name)
        return name

    def boxed(self, name, inputs, output, image, args, detach=False):
        box = ["--name", name, "--network", "none", "--read-only", "--tmpfs", "/tmp", "--tmpfs", "/work:uid=65534,gid=65534",
               "--user", "65534:65534", *self.gpus, "-e", "HOME=/work", "-v", f"{inputs}:/input:ro", "-v", f"{output}:/output"]
        return ["run", "-d", *box, image, *args] if detach else ["run", *box, image, *args]

    def clean(self):
        for c in self.containers:
            docker("rm", "-f", c, check_exit=False)
        for v in self.volumes:
            docker("volume", "rm", "-f", v, check_exit=False)


def example_files(entry, args, given):
    files = list(given.get(entry["name"], []))
    named = {t for t, _ in files}
    for a in entry.get("arguments") or []:
        if a.get("type") != "input":
            continue
        a = a | {"default": args[args.index(a["flag"]) + 1]}
        if a["default"] in named:
            continue
        example = a.get("example")
        if not example:
            raise SystemExit(f"{entry['name']}: its input {a['flag']} has no example; give one with --input {entry['name']}:{a['default']}=<file>")
        data = urllib.request.urlopen(urllib.request.Request(example["url"], headers={"User-Agent": "windlet-e2e-image-contract"}), timeout=300).read()
        if len(data) != example["bytes"] or hashlib.sha256(data).hexdigest() != example["sha256"]:
            raise SystemExit(f"{entry['name']}: the example at {example['url']} is not the one its entry pins by size and SHA-256")
        path = Path(tempfile.mkdtemp(prefix="wic-ex-")) / Path(a["default"]).name
        path.write_bytes(data)
        files.append((a["default"], path))
    return files


def training_lines(entry, text, validator):
    lines = [l for l in text.splitlines() if l.startswith(LINE)]
    names = set()
    bad = []
    for l in lines:
        try:
            body = json.loads(l[len(LINE):])
        except json.JSONDecodeError:
            bad.append(l[:120])
            continue
        if len(l) > LINE_MOST or list(validator.iter_errors(body)):
            bad.append(l[:120])
            continue
        names |= {k for k, v in body.items() if k != "step" and isinstance(v, (int, float)) and not isinstance(v, bool)}
    check(not bad, f"{entry['name']}: every training line is one object the training line's schema takes" + (f" (not: {bad[:3]})" if bad else ""))
    return lines, names


def run_template(run, entry, args, input_volume, role, timeout):
    output = run.volume(f"{role}-out")
    run.writable(output)
    name = run.container(role)
    started = time.time()
    try:
        r = docker(*run.boxed(name, input_volume, output, entry["image"], args), timeout=timeout, check_exit=False)
    except subprocess.TimeoutExpired:
        return None, f"still running at its deadline, {timeout} s", output, time.time() - started
    text = r.stdout.decode(errors="replace") + r.stderr.decode(errors="replace")
    return r.returncode, text, output, time.time() - started


def template(run, entry, changes, resume_changes, given, validator, outputs):
    args = args_of(entry, changes)
    files = example_files(entry, args, given)
    inputs = run.volume(f"{entry['name']}-in")
    if files:
        run.put_files(inputs, files)
    code, text, output, seconds = run_template(run, entry, args, inputs, entry["name"], entry["deadline_seconds"])
    if not check(code == 0, f"{entry['name']}: ends with exit 0 in {seconds:.0f} s"):
        print("\n".join(text.splitlines()[-25:]))
        return
    lines, names = training_lines(entry, text, validator)
    measures = [m["name"] for m in entry.get("measures") or []]
    if measures:
        check(bool(lines), f"{entry['name']}: prints training lines ({len(lines)})")
        check(set(measures) <= names, f"{entry['name']}: prints every measure it names, {measures}" + (f" (never {sorted(set(measures) - names)})" if not set(measures) <= names else ""))
    written = run.files(output)
    outputs.append((entry["name"], output, written))
    print(f"   {entry['name']} wrote {written}")
    resume = entry.get("resume")
    if not resume:
        return
    if not check(entry["resume_file"] in [Path(w).name for w in written], f"{entry['name']}: leaves its resume_file {entry['resume_file']} in /output"):
        return
    order = str(uuid.uuid4())
    again = run.volume(f"{entry['name']}-resume-in")
    if files:
        run.put_files(again, files)
    run.copy(output, again, f"orders/{order}")
    resumed = args_of({"name": entry["name"], "args": args}, resume_changes) + [a.replace("{dir}", f"/input/orders/{order}") for a in resume]
    code, text, _, seconds = run_template(run, entry, resumed, again, f"{entry['name']}-resume", entry["deadline_seconds"])
    if check(code == 0, f"{entry['name']}: continued from its output ends with exit 0 in {seconds:.0f} s"):
        lines, _ = training_lines(entry, text, validator)
        if measures:
            check(bool(lines), f"{entry['name']}: continued, it charts again ({len(lines)} lines)")
    else:
        print("\n".join(text.splitlines()[-25:]))


def chat(run, server, body, port):
    data = json.dumps(body).encode()
    r = docker("run", "--rm", "-i", "--network", f"container:{server}", CLIENT, "-s", "-m", "300", "-o", "-", "-w", "\n%{http_code}",
               "-H", "Content-Type: application/json", "--data-binary", "@-", f"http://127.0.0.1:{port}{CHAT_PATH}", stdin=data, check_exit=False)
    text = r.stdout.decode(errors="replace")
    body_text, _, code = text.rpartition("\n")
    return int(code) if code.isdigit() else 0, body_text


def server(run, entry, outputs, response):
    found = next(((name, out, files) for name, out, files in outputs if any(Path(f).name == entry["loads"] for f in files)), None)
    if not check(found is not None, f"{entry['name']}: an output of this run holds {entry['loads']}, its file to load"):
        return
    trained, output, files = found
    order = str(uuid.uuid4())
    inputs = run.volume(f"{entry['name']}-in")
    run.copy(output, inputs, f"orders/{order}")
    path = next(f for f in files if Path(f).name == entry["loads"])
    args = [a.replace("{file}", f"/input/orders/{order}/{path}") for a in entry["args"]]
    out = run.volume(f"{entry['name']}-out")
    run.writable(out)
    name = run.container(entry["name"])
    docker(*run.boxed(name, inputs, out, entry["image"], args, detach=True))
    started = time.time()
    hello = {"messages": [{"role": "user", "content": "Hello"}], "max_tokens": 16, "temperature": 0}
    code, text = 0, ""
    while time.time() - started < min(entry["deadline_seconds"], 900):
        state = docker("inspect", "-f", "{{.State.Running}}", name, check_exit=False).stdout.decode().strip()
        if state != "true":
            break
        code, text = chat(run, name, hello, entry["port"])
        if code:
            break
        time.sleep(3)
    if not check(code == 200, f"{entry['name']}: loads {trained}'s {entry['loads']} and answers POST {CHAT_PATH} on {entry['port']} with 200, {time.time() - started:.0f} s after it started"):
        print("\n".join(docker("logs", "--tail", "25", name, check_exit=False).stdout.decode(errors="replace").splitlines()))
        print(text[:400])
        return
    try:
        answer = json.loads(text)
    except json.JSONDecodeError:
        answer = None
    errors = [] if answer is None else list(response.iter_errors(answer))
    check(answer is not None and not errors and "choices" in answer and isinstance(answer["choices"][0]["message"]["content"], str),
          f"{entry['name']}: its reply is one the chat response's schema takes, choices[0].message.content text: {text[:160]}")
    code, text = chat(run, name, {"messages": [{"role": "assistant", "content": "Hello"}]}, entry["port"])
    try:
        refusal = json.loads(text)
    except json.JSONDecodeError:
        refusal = None
    check(code == 400 and refusal is not None and not list(response.iter_errors(refusal)) and isinstance((refusal.get("error") or {}).get("message"), str),
          f"{entry['name']}: a conversation whose last message is not the user's is answered 400 with error.message: {code} {text[:160]}")


def main():
    sys.stdout.reconfigure(encoding="utf-8", errors="replace")
    parser = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    parser.add_argument("entries", nargs="+", help="templates and servers of this checkout's catalogue; a server takes the output of a template named before it")
    parser.add_argument("--set", action="append", default=[], help="<entry>:<flag>=<value>, a smaller run than the entry's defaults, such as planted-bugs:--steps=10")
    parser.add_argument("--resume-set", action="append", default=[], help="<entry>:<flag>=<value>, what a run continued from the first changes, such as planted-bugs:--steps=20; every template that declares resume needs one, since a continued run must go past where it stopped")
    parser.add_argument("--gpus", default="all", help="the cards the image is given, as docker run --gpus takes them; none tries the lane's own steps on a machine without a card, with images that run on a CPU")
    parser.add_argument("--input", action="append", default=[], help="<entry>:/input/<path>=<local file>, for an input with no example")
    parsed = parser.parse_args()
    catalogue = json.loads((ROOT / "src" / "Api" / "stacks.json").read_text(encoding="utf-8"))
    templates = {t["name"]: t for t in catalogue["templates"]}
    servers = {s["name"]: s for s in catalogue["servers"]}
    unknown = [n for n in parsed.entries if n not in templates and n not in servers]
    if unknown:
        raise SystemExit(f"no template or server of the catalogue is named {', '.join(unknown)}")
    sets, resume_sets, given = parse_sets(parsed.set), parse_sets(parsed.resume_set), parse_inputs(parsed.input)
    unsaid = [n for n in parsed.entries if n in templates and templates[n].get("resume") and n not in resume_sets]
    if unsaid:
        raise SystemExit(f"{', '.join(unsaid)} declare resume: say with --resume-set what the continued run changes, such as {unsaid[0]}:--steps=<more>")
    print(f"docker: {docker('info', '-f', '{{.Name}} {{.ServerVersion}}').stdout.decode().strip()}")
    for image in [HELPER, CLIENT]:
        docker("pull", "-q", image)
    run = Run(parsed.gpus)
    outputs = []
    try:
        for name in parsed.entries:
            entry = templates.get(name) or servers[name]
            if not check(bool(entry.get("contract")), f"{name}: names the contract it meets"):
                continue
            started = time.time()
            docker("pull", "-q", entry["image"], timeout=3600)
            digest = docker("image", "inspect", "-f", "{{index .RepoDigests 0}}", entry["image"], check_exit=False).stdout.decode().strip()
            print(f"== {name}: {entry['image']} pulled in {time.time() - started:.0f} s ({digest or 'no digest'})", flush=True)
            if name in templates:
                template(run, entry, sets.get(name, []), resume_sets.get(name, []), given, schema(entry["contract"], "training-line"), outputs)
            else:
                server(run, entry, outputs, schema(entry["contract"], "chat-response"))
    finally:
        run.clean()
    if failures:
        print(f"\nE2E RED: {len(failures)} of the contract not met: " + "; ".join(failures))
        sys.exit(1)
    print(f"\nE2E GREEN: {', '.join(parsed.entries)} meet the image contract on {docker('info', '-f', '{{.Name}}').stdout.decode().strip()}: pin them")


if __name__ == "__main__":
    main()
