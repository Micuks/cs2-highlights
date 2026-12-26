#!/usr/bin/env bash
# Cross-publish a framework-dependent Windows build. No local state, media or FFmpeg.
set -euo pipefail
cd "$(dirname "$0")"/..
mkdir -p dist
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
out="$work/CS2Highlights"
publish_app() {
    dotnet publish "$1" --artifacts-path "$work/build" -c Release -r win-x64 --self-contained false -o "$2" \
        -p:DebugType=None -p:DebugSymbols=false -p:ContinuousIntegrationBuild=true
}
publish_app src "$out"
publish_app player "$out/player"
publish_app notch "$out/notch"
for script in tools/{Get-FFmpeg.ps1,Install.ps1,Disable.ps1,Enable.cmd,Disable.cmd,PlayerShortcut.ps1}; do
    sed 's/\r$//;s/$/\r/' "$script" > "$out/${script##*/}"
done
test -s "$out/CsHighlights.exe"
test -s "$out/player/HighlightsPlayer.exe"
test -s "$out/notch/HighlightsNotch.exe"
# A cached diagnostic build may embed an absolute CodeView path even without a sidecar.
for assembly in "$out/CsHighlights.dll" "$out/player/HighlightsPlayer.dll" "$out/notch/HighlightsNotch.dll"; do
    if LC_ALL=C grep -aFqi '.pdb' "$assembly"; then
        echo "Unexpected debug reference in ${assembly##*/}" >&2
        exit 1
    fi
done
cp USAGE.md "$out/"
(cd "$work"; zip -q -X -r CS2Highlights-win-x64.zip CS2Highlights)
mv "$work/CS2Highlights-win-x64.zip" dist/
(cd dist; sha256sum CS2Highlights-win-x64.zip)
