#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")"/..
(cd history/Audio && sha256sum --check SHA256SUMS)
dotnet publish history -c Release -r win-x64 --self-contained false \
  -p:NuGetAudit=false -p:DebugType=None -p:DebugSymbols=false -o dist/history
bash tools/PackageAnalyzer.sh
bash tools/heat/build.sh
for track in history/Audio/{Pulse,Breakline,Switchblade,Orbit,Nightshift,Rift}.wav; do cmp "$track" "dist/$track"; done
cp tools/EnableHistory.ps1 tools/ImportHistory.ps1 tools/ImportHeatHistory.ps1 tools/DisableHistory.ps1 dist/
cd dist
# Keep playback caches, personal metadata and the private music session out of the package.
zip -q -X -FS History.zip history/HighlightsHistory.{exe,dll,runtimeconfig.json,deps.json} \
  history/analyzer/{csda.exe,spatial.exe,LICENSE.md,THIRD-PARTY.txt} \
  history/Audio/{Pulse,Breakline,Switchblade,Orbit,Nightshift,Rift}.wav history/perfect_sync.py EnableHistory.ps1 ImportHistory.ps1 ImportHeatHistory.ps1 DisableHistory.ps1
sha256sum History.zip history/HighlightsHistory.dll history/Audio/{Pulse,Breakline,Switchblade,Orbit,Nightshift,Rift}.wav
