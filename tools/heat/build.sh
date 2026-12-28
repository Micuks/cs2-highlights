#!/usr/bin/env bash
# Keep the stock CLI for fallback. Build the single-player sampler against the
# same parser in a temporary copy. The shared module cache stays untouched.
set -euo pipefail
cd "$(dirname "$0")/../.."
base="$PWD/tools/heat"
entry=main.go
case "${1:-windows}" in
    windows|win-x64) GOOS=windows; target="$PWD/dist/history/analyzer/spatial.exe";;
    linux|linux-x64) GOOS=linux; target="$PWD/.cache/heat/spatial";;
    reference) GOOS=linux; entry=reference.go; target="$PWD/.cache/pro/parse-reference";;
    *) exit 2;;
esac
mkdir -p "$(dirname "$target")"
export GOTOOLCHAIN=go1.27.0 GOOS GOARCH=amd64 CGO_ENABLED=0 GOWORK=off
module=github.com/akiver/cs-demo-analyzer@v1.16.2
src=$(go mod download -json "$module" | python3 -c '
import json,sys
m=json.load(sys.stdin)
if m.get("Sum")!="h1:hhmzB8iqzS3koxJRkt5DvSjylS8TZ9VpA71jhN9wv/g=": sys.exit("Unexpected analyzer revision")
print(m["Dir"])')
stage=$(mktemp -d)
trap 'rm -rf "$stage"' EXIT
cp -R "$src"/{pkg,internal,go.mod,go.sum} "$stage/"
chmod -R u+w "$stage"
cd "$stage"
python3 - "$entry" <<'PY'
import pathlib, hashlib
import sys
path=pathlib.Path("pkg/api/player_position_sample.go").resolve()
s=path.read_bytes()
if hashlib.sha256(s).hexdigest()!="0bbd85c05edaa4afc327e5168d52c6c5177c54115af3537d4660dd33416795ac":
    raise SystemExit("Unexpected position sampler revision")
s=s.decode().replace("(tick - originTick) / analyzer.ticksPerSecond","(tick - originTick) * 8 / analyzer.ticksPerSecond")
reference = sys.argv[1] == "reference.go"
test = "HeatSelected(player.SteamID64)" if reference else "player.SteamID64 == HeatOwner"
field = "HeatSelected func(uint64)bool" if reference else "HeatOwner uint64"
s=s.replace("if player.IsAlive() {",f"if {test} && player.IsConnected && !player.IsControllingBot() && player.IsAlive() {{")
path.write_text(s+"\nvar "+field+"\n")
PY
go build -mod=readonly -buildvcs=false -trimpath -ldflags='-s -w' -o "$target" "$base/collect.go" "$base/$entry"
sha256sum "$target"
