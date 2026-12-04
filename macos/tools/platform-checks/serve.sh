#!/bin/sh
# Serves the platform check page for SakerTests/WebPlatformChecksTests on 127.0.0.1:8765, with media made by ffmpeg.
#   tools/platform-checks/serve.sh            (then, in another terminal)
#   TEST_RUNNER_SAKER_PLATFORM=1 xcodebuild test -project Saker.xcodeproj -scheme Saker -destination 'platform=macOS' \
#       -only-testing:SakerTests/WebPlatformChecksTests
set -eu
here=$(cd "$(dirname "$0")" && pwd)
site=$(mktemp -d)
trap 'rm -rf "$site"' EXIT
cp -R "$here/site/." "$site/"
mkdir -p "$site/media"
f() { ffmpeg -hide_banner -loglevel error -y "$@"; }
video="-f lavfi -i testsrc2=size=320x240:rate=25"
tone="-f lavfi -i sine=frequency=440:sample_rate=48000"
cd "$site/media"
f $video $tone -t 3 -c:v libx264 -pix_fmt yuv420p -profile:v high -c:a aac -b:a 96k h264.mp4
f $video $tone -t 3 -c:v libvpx-vp9 -b:v 300k -c:a libopus vp9.webm
f $tone -t 3 -c:a aac aac.m4a
f $tone -t 3 -c:a libopus opus.webm
f -i h264.mp4 -c copy -movflags frag_keyframe+empty_moov+default_base_moof h264-frag.mp4
f -i vp9.webm -c copy vp9-mse.webm
echo "Serving $site on http://127.0.0.1:8765/platform.html"
python3 "$here/rangeserve.py" "$site" 8765
