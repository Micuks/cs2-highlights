#!/usr/bin/env bash
# Bundle derived statistics only. Network downloads are an explicit, separate step.
set -euo pipefail
cd "$(dirname "$0")"/..
input=.cache/pro/verified
if (( $# > 0 )); then input=$1; fi
mkdir -p .cache/pro dist
stage="$(mktemp -d .cache/pro/package.XXXXXXXX)"
trap 'rm -rf -- "$stage"' EXIT
folder="$stage/pro-heat-v1"
dotnet run --project tools/pro -c Release -p:NuGetAudit=false -- tools/pro/sources.json "$input" "$folder"
cp tools/pro/SOURCES.md "$folder/"
cp tools/pro/Apache-2.0.txt "$folder/"
python3 - "$folder" "$stage/ProHeat.zip" <<'PY'
from pathlib import Path
from zipfile import ZipFile, ZipInfo, ZIP_DEFLATED, ZIP_STORED
import hashlib,json,sys

root, output = map(Path,sys.argv[1:])
catalog = json.loads((root/"catalog.json").read_bytes())
snapshot = json.loads(Path("tools/pro/ranked.json").read_bytes())
assert set(snapshot) == {"faceit","edition"}
catalog.update(snapshot)
(root/"catalog.json").write_text(json.dumps(catalog, separators=(",",":")), encoding="utf-8")
files = {"catalog.json","sources.json","SOURCES.md","Apache-2.0.txt"}
for p in catalog["players"]:
    for m in p["matches"]:
        files.add(m["blob"]+".br")
with ZipFile(output, "x") as z:
    for filename in sorted(files):
        b = (root/filename).read_bytes()
        if filename.endswith(".br") and hashlib.sha256(b).hexdigest().upper() != filename[:-3]:
            sys.exit("Digest mismatch")
        info = ZipInfo(root.name+"/"+filename)
        info.external_attr = 0o100644 << 16
        info.compress_type = ZIP_STORED if filename.endswith(".br") else ZIP_DEFLATED
        z.writestr(info,b)
with ZipFile(output) as z:
    if len(z.namelist()) != len(files) or z.testzip() is not None:
        sys.exit("Archive failed verification")
PY
dotnet run --project tools/pro -c Release --no-build -- --verify "$folder"
mv "$stage/ProHeat.zip" dist/ProHeat.zip
sha256sum dist/ProHeat.zip
