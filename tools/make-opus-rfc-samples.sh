#!/usr/bin/env bash
# Opus bitstreams from RFC 6716's own encoder (Appendix A's opus_demo), in samples/opus-rfc/: opus_demo's framing
# records each packet's final range, which the decoder has to end at (OpusVectorTests, as for RFC 8251's vectors), for
# what neither the vectors nor FFmpeg's samples reach. Committed: CI has no opus_demo build. Needs ffmpeg, curl, make
# and a C compiler.
#   celt-silence.bit: a tone, then digital zeros, CELT only (restricted-lowdelay): frames with the silence flag,
#     which no test vector has (RFC 6716 4.3.1: a silent frame's remaining bits count as read).
#   celt-24k.bit: noise at 24 kbit/s stereo, CELT only: intensity stereo and folding at a low rate.
set -euo pipefail
cd "$(dirname "$0")/.."
out=samples/opus-rfc
mkdir -p "$out"
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
curl -fsSL --retry 3 -o "$tmp/rfc6716.txt" https://www.rfc-editor.org/rfc/rfc6716.txt
grep '^\ \ \ ###' "$tmp/rfc6716.txt" | sed -e 's/...###//' | base64 --decode | tar -xzf - -C "$tmp"
make -C "$tmp/opus-rfc6716" -j4 opus_demo > /dev/null
demo="$tmp/opus-rfc6716/opus_demo"
ff() { ffmpeg -hide_banner -loglevel error -y "$@"; }
ff -f lavfi -i "aevalsrc=0.4*sin(2*PI*660*t)*lt(t\,0.3)|0.3*sin(2*PI*440*t)*lt(t\,0.3):d=1:s=48000" -f s16le -ac 2 "$tmp/silence.pcm"
"$demo" -e restricted-lowdelay 48000 2 64000 "$tmp/silence.pcm" "$out/celt-silence.bit" > /dev/null 2>&1
ff -f lavfi -i "anoisesrc=color=pink:amplitude=0.3:duration=1:seed=5:sample_rate=48000" -f s16le -ac 2 "$tmp/noise.pcm"
"$demo" -e restricted-lowdelay 48000 2 24000 "$tmp/noise.pcm" "$out/celt-24k.bit" > /dev/null 2>&1
ls -l "$out"
