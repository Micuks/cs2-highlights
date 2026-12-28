#!/usr/bin/env bash
# Build the CLI as the main module so its pinned demoinfocs replacement applies.
set -euo pipefail
cd "$(dirname "$0")"/..
case "${1:-windows}" in
    windows|win-x64) GOOS=windows; out="$PWD/dist/history/analyzer"; binary=csda.exe ;;
    linux|linux-x64) GOOS=linux; out="$PWD/dist/replay-linux/analyzer"; binary=csda ;;
    *) echo 'Usage: PackageAnalyzer.sh [windows|linux]' >&2; exit 2 ;;
esac
mkdir -p "$out"
export GOTOOLCHAIN=go1.27.0 GOOS GOARCH=amd64 CGO_ENABLED=0 GOWORK=off
module=github.com/akiver/cs-demo-analyzer@v1.16.2
src=$(go mod download -json "$module" | python3 -c '
import json, sys
m = json.load(sys.stdin)
if m.get("Sum") != "h1:hhmzB8iqzS3koxJRkt5DvSjylS8TZ9VpA71jhN9wv/g=":
    sys.exit("unexpected analyzer source")
print(m["Dir"])')
cd "$src"
go build -mod=readonly -buildvcs=false -trimpath -ldflags='-s -w' -o "$out/$binary" ./cmd/cli
install -m 0644 LICENSE.md "$out/LICENSE.md"
{
    printf '%s\n\nGo %s\n' "$module" "$(go env GOVERSION)"
    cat "$(go env GOROOT)/LICENSE"
    go list -mod=readonly -deps -f '{{with .Module}}{{if not .Main}}{{.Dir}}{{end}}{{end}}' ./cmd/cli |
    LC_ALL=C sort -u | while read -r dep; do
        [[ -n "$dep" ]] || continue
        printf '\n\n%s\n' "${dep#*pkg/mod/}"
        if [[ -f "$dep/LICENSE.md" ]]; then cat "$dep/LICENSE.md"; else cat "$dep/LICENSE"; fi
    done
} >"$out/THIRD-PARTY.txt"
sha256sum "$out/$binary"
