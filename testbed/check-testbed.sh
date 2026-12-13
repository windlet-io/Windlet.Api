#!/usr/bin/env bash
# check-testbed.ps1 for Linux and macOS: one screen of the local testbed's health, whatever started it.
set -uo pipefail
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
logs="$here/logs"

port_open() { (exec 3<>"/dev/tcp/127.0.0.1/$1") 2>/dev/null; }
state() { if port_open "$1"; then echo up; else echo DOWN; fi; }

for row in "Elasticsearch 9200" "Telemetry ES 5188" "Registry 5187" "Storage 5189" "KurrentDB 2113" "RabbitMQ 5672" "synchroniser 5185" "api 5180" "ui 5182"; do
    name="${row% *}"; port="${row##* }"
    printf '%-14s :%-5s %s\n' "$name" "$port" "$(state "$port")"
done

if queues="$(curl -sf -u guest:guest http://localhost:15672/api/queues)"; then
    for q in sbq-windlet-accounting sbq-windlet-market sbq-windlet-memorising windlet-telemetry; do
        jq -e --arg q "$q" 'any(.[]; .name == $q)' <<<"$queues" >/dev/null || echo "$q is not declared: its component has not started"
    done
    jq -r '.[] | select((.name | startswith("sbq-windlet")) or .name == "windlet-telemetry") | select(.name | endswith("-dlq") | not)
        | "\(.name) \(.consumers) \(.messages)"' <<<"$queues" |
        while read -r name consumers messages; do
            printf '%-28s consumers=%s messages=%s  %s\n' "$name" "$consumers" "$messages" "$( ((consumers == 1)) && echo ok || echo CHECK)"
        done
else
    echo "RabbitMQ management not reachable"
fi

if m="$(curl -sf --max-time 5 http://localhost:5180/.well-known/best)"; then
    jq -r '"BEST manifest: spec \(.best.version), services: \(.best.services | keys_unsorted | join(", "))"' <<<"$m"
else
    echo "API manifest not answering"
fi
if curl -sf -o /dev/null --max-time 5 http://localhost:5182/healthz; then echo 'site /healthz 200'; else echo 'site not answering'; fi
if n="$(curl -sf --max-time 5 http://localhost:9200/windlet-platform-dev/_count)"; then
    echo "windlet-platform-dev: $(jq -r .count <<<"$n") document(s)"
else
    echo 'windlet-platform-dev: not created yet (the Synchroniser makes it on its first fold)'
fi
if p="$(curl -sf --max-time 5 http://localhost:5188/windlet-telemetry-dev/_doc/pulse)"; then
    jq -r '"windlet-telemetry-dev pulse: \(._source.pulseAt), caught up: \(._source.caughtUp)"' <<<"$p"
else
    echo 'windlet-telemetry-dev: no pulse yet (Windlet.Telemetry writes it on start)'
fi
if s="$(curl -sf --max-time 5 'http://localhost:5188/_data_stream/windlet-*')"; then
    if [[ "$(jq '.data_streams | length' <<<"$s")" == 0 ]]; then
        echo 'windlet-readings-history, windlet-logs, windlet-key-uses: not made yet (Windlet.Telemetry makes each on its first write)'
    else
        jq -r '.data_streams[] | "\(.name): \(.status), kept by \(.ilm_policy)"' <<<"$s"
    fi
else
    echo 'the telemetry store on :5188 is not answering'
fi
if [[ -f "$logs/market-pm.log" ]]; then echo "market-pm: $(tail -n 1 "$logs/market-pm.log")"; else echo 'market-pm: no log (not started)'; fi
