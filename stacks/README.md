# Stacks

A stack is a ready image with an open model and its runner baked in (Windlet.Ui#53). A renter's agent finds it with
`get-stacks`, orders it with `run-job` by the image the catalogue pins, gives it the prompts as `Args`, and reads the
answers from the job's logs. A stack's runner answers a batch and ends, on no network and no port; an image that serves a model
behind an address is the recipe `serve-a-model`, an order with `Port`.

| Folder | What it is |
|---|---|
| `runner/run.py` | The runner every llama.cpp stack shares, Python's standard library alone. It starts `llama-server` on the container's own loopback and answers each prompt in turn (`Args`, or `--file` of lines). It prints one JSON line per answer, then a summary line, and exits 0 when every prompt was answered. `--help` says the options. |
| `<stack>/Dockerfile` | One stack. The runtime is pinned by digest and the weights by URL at a fixed revision with `ADD --checksum`, so the build fails rather than bake in weights that are not the ones reviewed. The weights are the last layers, split by `llama-gguf-split` into shards of at most 1 GB, one layer each: a node downloads a stack's layers side by side, one connection each, so a shard is what a slow connection holds up, never the whole file (Windlet.Ui#60). `STACK_MODEL` names the first shard, from which llama.cpp loads the rest. |

## The rules a stack keeps

- **Weights a renter may use.** Weights under Apache-2.0 or MIT only, so the person may use the answers commercially.
  The catalogue states the licence, and a test holds it.
- **The box it runs in.** Everything is readable by `nobody` (the node runs every job as uid 65534), nothing is written
  outside `/tmp`, and nothing is fetched at run time. Its folders are made 755 before anything is copied into them
  with `--chmod`, which would make them 444 too. Try it as the node runs it before pushing:
  `docker run --rm --network none --read-only --tmpfs /tmp --user 65534:65534 --gpus all <image> "a prompt"`.
- **Machine-readable output.** Standard output is JSON lines alone; the server's own log goes to `/tmp` and is shown only
  when the model fails to load.
- **Built on a runtime the nodes keep.** Its last stage is `FROM` a runtime `src/Api/stacks.json` lists, exactly that
  runtime's `from`. Every node pulls that runtime when it starts and keeps it, so a node downloads only the stack's own
  layers, and an account's image built the same way pulls as fast (`get-runtimes` says so to anyone). A new runtime is
  copied to `registry.windlet.io/stacks/<name>` by the same digest (`crane copy`, with an administrator's push) and listed
  there first. A test holds every stack's Dockerfile to it.
- **The runtime fits the cards.** It is built for CUDA 12.8 or newer, so Blackwell cards (sm_120) run it as older ones do.

## Building, proving and listing one

1. **Build** from this folder: `docker build -f <stack>/Dockerfile -t <stack>:local .`
2. **Prove it on a real card** before anything lists it.
   - Push it to your own account's namespace (`get-registry`) and order it on the size it names, as a renter would.
   - Every prompt must be answered, the summary line read, and the job end `finished` with exit 0.
   - The load time and the tokens per second go in the catalogue's `measured`.
3. **Push it to the stacks namespace** as an administrator: `docker login registry.windlet.io --username platform-001
   --password-stdin`, with your agent's admin key piped in from where it is saved. Then tag the image
   `registry.windlet.io/stacks/<stack>:<tag>` and push it. A tag pushed again moves, and the registry deletes untagged
   images every Sunday, so give each build its own tag and keep the listed one tagged.
4. **List it.** The digest the push prints goes in `src/Api/stacks.json` as
   `registry.windlet.io/stacks/<stack>@sha256:<digest>`. The same image pushed to another repository of the registry keeps
   its digest, so the digest proved in step 2 is the one listed. The catalogue's test refuses a stack that is not pinned
   by digest in `stacks/`, a size the menu does not sell, or another licence.
