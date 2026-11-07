#!/usr/bin/env bash
# no-floors.ps1 for Linux and macOS: each size's node floor still at its default set to 0 on the local testbed (spec#287), through
# set-platform-setting as the testbed's administrator, since the lanes' nodes say no image room and measure no link.
set -euo pipefail
here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
key="${WINDLET_PLATFORM_KEY:-$(jq -r .PlatformApiKey "$here/../src/Api/appsettings.Development.json")}"
lane=http://localhost:5180/api/best/tenants/platform-001
as_admin=(-H "X-Api-Key: $key" -H "X-On-Behalf-Of: admin:e2e-admin-testbed")
curl -sf "${as_admin[@]}" "$lane/queries/get-platform-settings" |
    jq -r '.settings[] | select((.name | test("^size\\.[^.]+\\.(image_room_bytes|download_bytes_per_second)$")) and .is_default and .value != 0) | .name' |
    while read -r name; do
        jq -nc --arg id "$(uuidgen 2>/dev/null || cat /proc/sys/kernel/random/uuid)" --arg name "$name"             '{specversion: "1.0", id: $id, source: "no-floors", type: "SetPlatformSetting", datacontenttype: "application/json",
              dataschema: "set-platform-setting/1.0", data: {Name: $name, Value: "0"}}' |
            curl -sf -o /dev/null "${as_admin[@]}" -H 'Content-Type: application/cloudevents+json' --data-binary @- "$lane/commands"
        echo "no floor on the testbed: $name = 0"
    done
