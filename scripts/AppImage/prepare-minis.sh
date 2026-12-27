#!/usr/bin/env bash
# Use Unity's platform filter to omit the hardware backend only in this CI editor.
# Keep the MIDI layouts, editor UI and all player targets, including Linux.
set -euo pipefail
package=Packages/jp.keijiro.minis
revision=$(jq -er '.dependencies["jp.keijiro.minis"].hash' Packages/packages-lock.json)
[[ "$revision" =~ ^[0-9a-f]{40}$ ]]
tmp=$(mktemp -d)
trap 'rm -rf -- "$tmp"' EXIT
git init --quiet --bare "$tmp"
git -C "$tmp" fetch --depth=1 https://github.com/polson/Minis.git "$revision"
mkdir "$package"
git -C "$tmp" archive "$revision" "$package" | tar -x
assembly=$package/Backend/Minis.Backend.asmdef
jq -e '
    select(.name == "Minis.Backend" and
           (.includePlatforms | index("Editor") != null and index("LinuxStandalone64") != null))
    | .includePlatforms -= ["Editor"]
' "$assembly" > "$tmp/backend.json"
mv "$tmp/backend.json" "$assembly"
