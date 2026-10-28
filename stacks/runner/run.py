"""A stack's runner: llama-server on the container's own loopback, one JSON line per answer on standard output.

The job has no network and no inbound port, so the server listens on 127.0.0.1 inside the container and nothing outside
reaches it. Its own log goes to /tmp, the one writable place, and is shown only when it fails to start.
"""

import argparse
import json
import os
import subprocess
import sys
import time
import urllib.error
import urllib.request

MODEL = os.environ.get("STACK_MODEL", "/models/model.gguf")
NAME = os.environ.get("STACK_NAME", "stack")
SERVER = os.environ.get("STACK_SERVER", "/app/llama-server")
PORT = 8080
BASE = f"http://127.0.0.1:{PORT}"
SERVER_LOG = "/tmp/llama-server.log"


def emit(line):
    print(json.dumps(line, ensure_ascii=False), flush=True)


def arguments(argv):
    parser = argparse.ArgumentParser(
        prog=NAME,
        description="Answers each prompt with the stack's model and prints one JSON line per answer, then a summary line.",
    )
    parser.add_argument("prompts", nargs="*", help="The prompts, one argument each.")
    parser.add_argument("--file", help="A file of prompts: one per line, plain text or a JSON object with prompt and optionally system.")
    parser.add_argument("--system", default="You are a careful senior software engineer. Answer with working code and a short explanation.")
    parser.add_argument("--max-tokens", type=int, default=1024, help="The most tokens an answer may take (default 1024).")
    parser.add_argument("--temperature", type=float, default=0.2, help="Sampling temperature (default 0.2; 0 is deterministic).")
    parser.add_argument("--context", type=int, default=8192, help="The context window in tokens, prompt and answer together (default 8192).")
    return parser.parse_args(argv)


def prompts_of(args):
    asked = [{"prompt": p} for p in args.prompts]
    if args.file:
        with open(args.file, encoding="utf-8") as lines:
            for line in lines:
                line = line.strip()
                if not line:
                    continue
                if line.startswith("{"):
                    item = json.loads(line)
                    asked.append({"prompt": item["prompt"], "system": item.get("system")})
                else:
                    asked.append({"prompt": line})
    return asked


def get(path, timeout=5):
    with urllib.request.urlopen(BASE + path, timeout=timeout) as response:
        return response.status, response.read()


def post(path, body, timeout):
    request = urllib.request.Request(BASE + path, data=json.dumps(body).encode(), headers={"Content-Type": "application/json"})
    with urllib.request.urlopen(request, timeout=timeout) as response:
        return json.loads(response.read())


def tail(path, lines=40):
    try:
        with open(path, encoding="utf-8", errors="replace") as log:
            return "".join(log.readlines()[-lines:])
    except OSError:
        return ""


def start(context):
    log = open(SERVER_LOG, "w")
    server = subprocess.Popen(
        [SERVER, "-m", MODEL, "--host", "127.0.0.1", "--port", str(PORT), "-ngl", "999", "-c", str(context), "--parallel", "1"],
        stdout=log,
        stderr=subprocess.STDOUT,
    )
    began = time.time()
    while time.time() - began < 600:
        if server.poll() is not None:
            raise RuntimeError(f"llama-server exited with {server.returncode} while loading the model")
        try:
            status, _ = get("/health")
            if status == 200:
                return server, time.time() - began
        except (urllib.error.URLError, ConnectionError, TimeoutError):
            pass
        time.sleep(0.5)
    server.kill()
    raise RuntimeError("the model did not load within 600 seconds")


def answer(item, args):
    messages = [{"role": "system", "content": item.get("system") or args.system}, {"role": "user", "content": item["prompt"]}]
    began = time.time()
    reply = post("/v1/chat/completions", {"messages": messages, "max_tokens": args.max_tokens, "temperature": args.temperature}, timeout=1800)
    seconds = time.time() - began
    choice = reply["choices"][0]
    usage = reply.get("usage", {})
    timings = reply.get("timings", {})
    tokens = usage.get("completion_tokens", timings.get("predicted_n", 0))
    return {
        "answer": choice["message"]["content"],
        "finish_reason": choice.get("finish_reason"),
        "prompt_tokens": usage.get("prompt_tokens", timings.get("prompt_n")),
        "tokens": tokens,
        "tokens_per_second": round(timings.get("predicted_per_second") or (tokens / seconds if seconds else 0), 1),
        "seconds": round(seconds, 2),
    }


def device_memory():
    try:
        out = subprocess.run(
            ["nvidia-smi", "--query-gpu=memory.used,memory.total", "--format=csv,noheader,nounits"],
            capture_output=True, text=True, timeout=10,
        ).stdout.strip().splitlines()[0]
        used, total = (int(x) for x in out.split(","))
        return {"device_memory_used_mib": used, "device_memory_total_mib": total}
    except (OSError, ValueError, IndexError, subprocess.SubprocessError):
        return {}


def main(argv):
    args = arguments(argv)
    asked = prompts_of(args)
    if not asked:
        emit({"error": "no prompt: give each prompt as an argument, or --file <path>", "stack": NAME})
        return 2
    try:
        server, load_seconds = start(args.context)
    except RuntimeError as failure:
        emit({"error": str(failure), "stack": NAME})
        print(tail(SERVER_LOG), file=sys.stderr, flush=True)
        return 1
    answered, tokens, seconds = 0, 0, 0.0
    try:
        for index, item in enumerate(asked, 1):
            try:
                result = answer(item, args)
            except (urllib.error.URLError, TimeoutError, KeyError, ValueError) as failure:
                emit({"index": index, "prompt": item["prompt"], "error": str(failure)})
                continue
            answered += 1
            tokens += result["tokens"] or 0
            seconds += result["seconds"]
            emit({"index": index, "prompt": item["prompt"], **result})
        memory = device_memory()
    finally:
        server.terminate()
        try:
            server.wait(timeout=20)
        except subprocess.TimeoutExpired:
            server.kill()
    emit({"summary": {
        "stack": NAME,
        "prompts": len(asked),
        "answered": answered,
        "load_seconds": round(load_seconds, 1),
        "tokens": tokens,
        "tokens_per_second": round(tokens / seconds, 1) if seconds else 0,
        **memory,
    }})
    return 0 if answered == len(asked) else 1


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
