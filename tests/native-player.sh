#!/usr/bin/env bash
# Build a Windows player with a silent, synthetic replay and three older matches.
# The off-screen --sample check reads only the packaged fixture directory.
set -eu
cd "$(dirname "$0")"/..
dotnet publish player -c Release -r win-x64 --self-contained false -p:NuGetAudit=false \
    -p:DebugType=None -p:DebugSymbols=false -o dist/player
if grep -Eiq 'WebView2|Chromium|Electron' dist/player/HighlightsPlayer.deps.json; then
    echo "Unexpected browser dependency" >&2
    exit 1
fi
# Keep old fixtures separate so an upgrade cannot mix two movie lists.
if [ -e .cache/native-sample ]; then
    mv .cache/native-sample "$(mktemp -d .cache/previous-native.XXXXXXXX)/fixture"
fi
mkdir -p .cache/native-sample
base=".cache/native-sample/2026-12-26 21-25-04-733_de_dust2_4K_3R"
ffmpeg -y -v error -f lavfi -i testsrc2=size=480x270:rate=60 -f lavfi -i anullsrc=r=48000:cl=stereo \
    -t 12 -c:v libx264 -preset veryfast -threads 2 -crf 28 -bf 0 -g 60 -sc_threshold 0 -c:a aac -movflags +faststart "$base.mp4"
cat > "$base.json" <<'JSON'
{"version":1,"map":"de_dust2","fps":60,"totalFrames":720,"rounds":[
 {"round":10,"kills":4,"startFrame":0,"frames":240,"killFrames":[26,63,122,180]},
 {"round":17,"kills":3,"startFrame":240,"frames":180,"killFrames":[286,330,366]},
 {"round":18,"kills":3,"startFrame":420,"frames":300,"killFrames":[489,560,639]}]}
JSON

# Preserve Dust II as the newest match. Reuse its one-second keyframes to
# produce distinct previews without encoding more video or audio.
mirage=".cache/native-sample/2026-12-25 19-14-33-240_de_mirage_5K_2R"
inferno=".cache/native-sample/2026-12-24 23-40-02-115_de_inferno_3K_1R"
legacy=".cache/native-sample/2026-12-22 18-07-59-012_de_nuke_4K_1R"
ffmpeg -y -v error -i "$base.mp4" \
    -ss 1  -t 6 -c copy "$mirage.mp4" \
    -ss 7  -t 3 -c copy "$inferno.mp4" \
    -ss 10 -t 2 -c copy "$legacy.mp4"
cat > "$mirage.json" <<'JSON'
{"version":1,"map":"de_mirage","fps":60,"totalFrames":360,"rounds":[
 {"round":4,"kills":5,"startFrame":0,"frames":180,"killFrames":[20,53,81,124,150]},
 {"round":12,"kills":3,"startFrame":180,"frames":180,"killFrames":[205,246,303]}]}
JSON
cat > "$inferno.json" <<'JSON'
{"version":1,"map":"de_inferno","fps":60,"totalFrames":180,"rounds":[
 {"round":9,"kills":3,"startFrame":0,"frames":180,"killFrames":[30,78,129]}]}
JSON
# Nuke deliberately has no index, exercising whole-movie playback.
test ! -e "$legacy.json"
sha256sum dist/player/*.{exe,dll,json}

# Mirror the same names in a second collection to catch cross-library selection bugs.
gallery=".cache/native-sample/集锦"
mkdir -p "$gallery/封面"
for film in "$base" "$mirage" "$inferno"; do
    file="${film##*/}"
    cp "$film.json" "$gallery/$file.json"
    cp "$film.mp4" "$gallery/$file.mp4"
    ffmpeg -y -v error -ss 0.5 -i "$film.mp4" -frames:v 1 -threads 1 -q:v 4 "$gallery/封面/$file.jpg"
done
file="${base##*/}"
ffmpeg -v error -y -i "$base.mp4" -t 11 -c copy "$gallery/$file.mp4"
sed 's/"totalFrames":720/"totalFrames":660/;s/"frames":300/"frames":240/' "$base.json" >"$gallery/$file.json"

mkdir -p "$gallery/节奏版"
cp "$gallery/$file.mp4" "$gallery/$file.json" "$gallery/节奏版/"
