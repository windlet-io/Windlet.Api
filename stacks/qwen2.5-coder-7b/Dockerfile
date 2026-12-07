# syntax=docker/dockerfile:1.7
# The weights, split by llama.cpp's own tool into shards of at most 1 GB: each shard is a layer of its own, so a node
# downloads them side by side, one connection each, instead of the whole file on one (Windlet.Ui#60).
FROM ghcr.io/ggml-org/llama.cpp:full@sha256:846ee6837e29060357252abcc084b1c51e7f8f8f9081acebfd5ba50a461566b9 AS weights

ADD --checksum=sha256:509287f78cb4d4cf6b3843734733b914b2c158e43e22a7f4bf5e963800894d3c \
    https://huggingface.co/Qwen/Qwen2.5-Coder-7B-Instruct-GGUF/resolve/13fb94bfda8c8cf22497dc57b78f391a9acb426a/qwen2.5-coder-7b-instruct-q4_k_m.gguf \
    /in/model.gguf

RUN mkdir /out && /app/llama-gguf-split --split --split-max-size 1G /in/model.gguf /out/model

FROM ghcr.io/ggml-org/llama.cpp:server-cuda@sha256:ae676f2ecfdeb66db48b7c32f1f013c62cdbc3e380b1f6e8b425c981dd34ac99

# The folders first: COPY and ADD --chmod would make them 444 too, and no one but root could enter them.
RUN apt-get update \
 && apt-get install -y --no-install-recommends python3 \
 && rm -rf /var/lib/apt/lists/* \
 && mkdir -m 755 /stack /models

COPY --chmod=444 runner/run.py /stack/run.py

# One COPY a shard, so one layer a shard; a split into another number of shards fails the build here.
COPY --from=weights --chmod=444 /out/model-00001-of-00005.gguf /models/
COPY --from=weights --chmod=444 /out/model-00002-of-00005.gguf /models/
COPY --from=weights --chmod=444 /out/model-00003-of-00005.gguf /models/
COPY --from=weights --chmod=444 /out/model-00004-of-00005.gguf /models/
COPY --from=weights --chmod=444 /out/model-00005-of-00005.gguf /models/

ENV STACK_NAME=qwen2.5-coder-7b \
    STACK_MODEL=/models/model-00001-of-00005.gguf \
    HOME=/tmp \
    PYTHONDONTWRITEBYTECODE=1 \
    PYTHONUNBUFFERED=1

LABEL org.opencontainers.image.title="qwen2.5-coder-7b" \
      org.opencontainers.image.description="Windlet stack: Qwen2.5-Coder-7B-Instruct (Q4_K_M) on llama.cpp's CUDA server, prompts in, one JSON line per answer out" \
      org.opencontainers.image.licenses="Apache-2.0" \
      org.opencontainers.image.source="https://github.com/Amarcode-Studios/Windlet.Api"

ENTRYPOINT ["python3", "/stack/run.py"]
