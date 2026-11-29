#!/usr/bin/env bash
# Opus bitstreams from RFC 6716's own encoder (Appendix A's opus_demo), in samples/opus-rfc/: opus_demo's framing
# records each packet's final range, which the decoder has to end at (OpusVectorTests, as for RFC 8251's vectors), for
# what neither the vectors nor FFmpeg's samples reach. Committed: CI has no opus_demo build. Needs ffmpeg, curl, make
# and a C compiler.
#   celt-silence.bit: a tone, then digital zeros, CELT only (restricted-lowdelay), at a constant bitrate: frames with
#     the silence flag and bytes after it, which no test vector has (RFC 6716 4.3.1: a silent frame's remaining bits
#     count as read; a variable-rate silent frame has none left anyway).
#   celt-24k.bit: noise at 24 kbit/s stereo, CELT only: intensity stereo and folding at a low rate.
#   celt-switch.bit and .dec: stereo packets, then mono ones (from the mono stream's second, inter-coded, packet), then
#     stereo again (spliced; a packet's final range depends on its own bytes alone), and the reference decoder's output,
#     48 kHz stereo 16-bit: a mono frame after stereo predicts its energies from the louder channel's (RFC 6716
#     4.3.2.1), which no vector reaches (07 switches once, to stereo) nor libopus's encoder does at a constant rate.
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
"$demo" -e restricted-lowdelay 48000 2 64000 -cbr "$tmp/silence.pcm" "$out/celt-silence.bit" > /dev/null 2>&1
ff -f lavfi -i "anoisesrc=color=pink:amplitude=0.3:duration=1:seed=5:sample_rate=48000" -f s16le -ac 2 "$tmp/noise.pcm"
"$demo" -e restricted-lowdelay 48000 2 24000 "$tmp/noise.pcm" "$out/celt-24k.bit" > /dev/null 2>&1
# Channels of their own (anoisesrc's are one channel copied), the right louder: the louder channel's energy is not the
# left's.
ff -f lavfi -i "anoisesrc=color=pink:amplitude=0.1:duration=0.3:seed=6:sample_rate=48000" \
  -f lavfi -i "anoisesrc=color=pink:amplitude=0.4:duration=0.3:seed=7:sample_rate=48000" \
  -filter_complex "[0:a][1:a]amerge=inputs=2" -f s16le -ac 2 "$tmp/stereo.pcm"
ff -f lavfi -i "sine=frequency=500:duration=0.3:sample_rate=48000" -f s16le -ac 1 "$tmp/mono.pcm"
"$demo" -e restricted-lowdelay 48000 2 64000 "$tmp/stereo.pcm" "$tmp/stereo.bit" > /dev/null 2>&1
"$demo" -e restricted-lowdelay 48000 1 48000 "$tmp/mono.pcm" "$tmp/mono.bit" > /dev/null 2>&1
# The mono stream from its second packet: its first is intra-coded, and the rule shows only in a frame predicted from
# the stereo frames before it. opus_demo's framing: a 32-bit big-endian length and final range, then the packet.
python3 -I -c 'import struct, sys; d = open(sys.argv[1], "rb").read(); n = struct.unpack(">I", d[:4])[0]; open(sys.argv[2], "wb").write(d[8 + n:])' "$tmp/mono.bit" "$tmp/mono-inter.bit"
cat "$tmp/stereo.bit" "$tmp/mono-inter.bit" "$tmp/stereo.bit" > "$out/celt-switch.bit"
"$demo" -d 48000 2 "$out/celt-switch.bit" "$out/celt-switch.dec" > /dev/null 2>&1
ls -l "$out"
