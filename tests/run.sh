#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")"/..
dir=$(mktemp -d)
trap 'rm -rf "$dir"' EXIT
ffmpeg -v error -f lavfi -i testsrc2=size=192x108:rate=60 -t 28 -threads 2 -c:v libx264 -preset veryfast -bf 0 -g 60 -sc_threshold 0 -bsf:v h264_metadata=aud=insert -f h264 "$dir/in.h264"
dotnet build tests -c Release -p:NuGetAudit=false -o "$dir/testbin"
# Exercise real start/stop and mux with a synthetic stream in place of WGC.
export HL_VIDEO="$dir/in.h264"
cat > "$dir/testbin/ffmpeg.exe" <<'SH'
#!/bin/sh
case "$*" in
    *gfxcapture=*) exec ffmpeg -v error -re -r 60 -i "$HL_VIDEO" -c:v copy -f h264 pipe:1 ;;
    *) exec ffmpeg "$@" ;;
esac
SH
chmod +x "$dir/testbin/ffmpeg.exe"
dotnet "$dir/testbin/Tests.dll" "$dir/in.h264" "$dir/out.h264"
ffmpeg -v error -xerror -r 60 -i "$dir/out.h264" -f null -
ffmpeg -v error -xerror -i "$dir/out.h264.mp4" -f null -
ffprobe -v error -show_entries stream=codec_name,nb_frames,duration -of compact "$dir/out.h264.mp4"
test "$(ffprobe -v error -select_streams v -show_entries stream=nb_frames -of csv=p=0 "$dir/out.h264.mp4")" = 1109
dotnet build tests/audio -c Release -o "$dir/audio"
cc -shared -fPIC -pthread -o "$dir/audio/libMockAudio.so" tests/audio/mock-audio.c
dotnet "$dir/audio/GameAudioTest.dll"
dotnet build tests/library -c Release -p:NuGetAudit=false -o "$dir/library"
mkdir -p "$dir/movies"
base="$dir/movies/2024-01-03 12-00-00-000_de_dust2_4K_2R"
cp "$dir/out.h264.mp4" "$base.mp4"
printf '%s\n' '{"version":1,"map":"de_dust2","fps":60,"totalFrames":1109,"rounds":[{"round":1,"kills":4,"startFrame":0,"frames":613,"killFrames":[]},{"round":3,"kills":3,"startFrame":613,"frames":496,"killFrames":[924,952,960]}]}' >"$base.json"
dotnet "$dir/library/TestLibrary.dll" "$dir/movies" "$(command -v ffmpeg)"
