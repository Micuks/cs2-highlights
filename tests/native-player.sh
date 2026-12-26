#!/usr/bin/env bash
# Build a Windows player with a silent, synthetic replay and three older matches.
# The off-screen --sample check reads only the packaged fixture directory.
set -eu
cd "$(dirname "$0")"/..
dotnet publish player -c Release -r win-x64 --self-contained false -p:NuGetAudit=false -o dist/player
if grep -Eiq 'WebView2|Chromium|Electron' dist/player/HighlightsPlayer.deps.json; then
    echo "Unexpected browser dependency" >&2
    exit 1
fi
mkdir -p .cache/native-sample
base=".cache/native-sample/2024-01-04 12-00-00-000_de_dust2_4K_3R"
ffmpeg -y -v error -f lavfi -i testsrc2=size=480x270:rate=60 -f lavfi -i anullsrc=r=48000:cl=stereo \
    -t 12 -c:v libx264 -preset veryfast -threads 2 -crf 28 -bf 0 -g 60 -sc_threshold 0 -c:a aac -movflags +faststart "$base.mp4"
cat > "$base.json" <<'JSON'
{"version":1,"map":"de_dust2","fps":60,"totalFrames":720,"rounds":[
 {"round":1,"kills":4,"startFrame":0,"frames":240,"killFrames":[26,63,122,180]},
 {"round":3,"kills":3,"startFrame":240,"frames":180,"killFrames":[286,330,366]},
 {"round":5,"kills":3,"startFrame":420,"frames":300,"killFrames":[489,560,639]}]}
JSON

# Preserve Dust II as the newest match. Reuse its one-second keyframes to
# produce distinct previews without encoding more video or audio.
mirage=".cache/native-sample/2024-01-03 12-00-00-000_de_mirage_5K_2R"
inferno=".cache/native-sample/2024-01-02 12-00-00-000_de_inferno_3K_1R"
legacy=".cache/native-sample/2024-01-01 12-00-00-000_de_nuke_4K_1R"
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
