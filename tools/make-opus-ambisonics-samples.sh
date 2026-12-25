#!/usr/bin/env bash
# Ambisonic Opus in RFC 8486's channel mapping family 3 (projection: the streams mixed into the ambisonic channels by
# the demixing matrix the OpusHead carries), in samples/opus-ambisonics/, from libopusenc (libopus's own Ogg encoder;
# FFmpeg's libopus encoder writes family 2 but not 3). Committed: CI has no libopusenc. make-samples.sh copies them into
# samples/ and writes their references with libopus itself (tools/opus-ambisonics-decode.py). Needs ffmpeg and
# libopusenc (Ubuntu's libopusenc0).
#   opus-proj-1.opus: first order, 4 channels (2 coupled streams).
#   opus-proj-1-stereo.opus: first order and the two non-diegetic (head-locked) channels, 6 (3 coupled streams).
#   opus-proj-2.opus: second order, 9 (4 coupled streams and an uncoupled one: the matrix's last column).
#   opus-proj-3.opus: third order, 16 (8 coupled streams), more channels than a speaker layout has.
# Each channel its own tone, so that a channel or a column out of place shows; half a second.
set -euo pipefail
cd "$(dirname "$0")/.."
out=samples/opus-ambisonics
mkdir -p "$out"
encode() { # name channels
  local tones
  tones=$(python3 -c "print('|'.join('0.15*sin(2*PI*%d*t)' % (200 + 130 * i) for i in range($2)))")
  ffmpeg -v error -f lavfi -i "aevalsrc=$tones:d=0.5:s=48000" -f f32le - |
    python3 -I tools/opus-ambisonics-encode.py "$out/$1.opus" "$2" 3 $(($2 * 24000))
}
encode opus-proj-1 4
encode opus-proj-1-stereo 6
encode opus-proj-2 9
encode opus-proj-3 16
