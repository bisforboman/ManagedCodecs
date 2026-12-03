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
#   silk-switch.bit and .dec: wideband SILK, 60 ms stereo packets at 29 kbit/s, where some frames are mid-only (below
#     29 kbit/s the RFC's encoder codes every one so, above 30 none): a side frame after mid-only ones in a packet
#     restarts the side's prediction and codes its first gain without LTP scaling. Then 20 ms mono packets
#     (-forcemono: stereo to mono at the same internal rate, the right channel through its own resampler), then stereo
#     again; and the reference decoder's output. The vectors switch channels only with other changes, and libopus's
#     encoder writes no such stereo packets at these rates.
#   silk-loss.bit and .dec: SILK with packets lost (zero-length, as opus_demo marks them): 20 ms wideband stereo, then
#     10 ms narrowband mono, then a loud tone that drops to a quiet one in wideband mono (the three packets at the drop
#     lost: the next good frame's gain is not held near the loud one's; with two, the encoder's own limit on a first
#     gain's fall keeps it within the clamp), 18 of 302 packets dropped, alone and in runs of up to four, and the
#     reference decoder's output. SILK's concealment (RFC 6716 4.4) is not normative but integer: the decoder's is the reference's, sample
#     for sample, with comfort noise, the glue into the next good frame and that frame's bandwidth expansion.
#   silk-fec.bit and .dec: libopus's SILK with in-band FEC (LBRR frames, RFC 6716 4.2.5), 20 ms mono narrowband, 20 ms
#     stereo wideband, then 60 ms mono wideband, 26 of 236 packets dropped, alone and in runs, and the reference
#     decoder's output with -inbandfec: a lost packet decoded from the next one's LBRR frames.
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
v="(0.3*sin(2*PI*(140+20*sin(2*PI*3*t))*t)+0.2*sin(2*PI*2*(140+20*sin(2*PI*3*t))*t))"
ff -f lavfi -i "aevalsrc=$v*gt(sin(2*PI*1.5*t)\,-0.3)|if(between(t\,0.25\,0.75)\,$v*gt(sin(2*PI*1.5*t)\,-0.3)\,0.25*sin(2*PI*(180+30*sin(2*PI*2*t))*t)):d=1:s=48000" \
  -f s16le -ac 2 "$tmp/speech.pcm"
"$demo" -e voip 48000 2 29000 -bandwidth WB -framesize 60 "$tmp/speech.pcm" "$tmp/silk-stereo.bit" > /dev/null 2>&1
"$demo" -e voip 48000 2 12000 -bandwidth WB -forcemono "$tmp/speech.pcm" "$tmp/silk-mono.bit" > /dev/null 2>&1
cat "$tmp/silk-stereo.bit" "$tmp/silk-mono.bit" "$tmp/silk-stereo.bit" > "$out/silk-switch.bit"
"$demo" -d 48000 2 "$out/silk-switch.bit" "$out/silk-switch.dec" > /dev/null 2>&1
"$demo" -e voip 48000 2 24000 -bandwidth WB "$tmp/speech.pcm" "$tmp/loss-stereo.bit" > /dev/null 2>&1
"$demo" -e voip 48000 1 12000 -bandwidth NB -framesize 10 "$tmp/speech.pcm" "$tmp/loss-mono.bit" > /dev/null 2>&1
ff -f lavfi -i "aevalsrc=(0.5*lt(t\,0.5)+0.003)*sin(2*PI*300*t):d=1:s=48000" -f s16le -ac 1 "$tmp/drop.pcm"
"$demo" -e voip 48000 1 16000 -bandwidth WB "$tmp/drop.pcm" "$tmp/loss-drop.bit" > /dev/null 2>&1
# The three streams, then the dropped packets' lengths and final ranges set to 0.
python3 -I -c '
import struct, sys
packets = []
for path in sys.argv[1:4]:
    d = open(path, "rb").read()
    p = 0
    while p < len(d):
        n = struct.unpack(">I", d[p:p + 4])[0]
        packets.append(d[p:p + 8 + n])
        p += 8 + n
drop = {3, 10, 11, 12, 20, 33, 34, 51, 60, 61, 62, 63, 80, 81, 95, 252 + 24, 252 + 25, 252 + 26}
with open(sys.argv[4], "wb") as f:
    for i, packet in enumerate(packets):
        f.write(struct.pack(">II", 0, 0) if i in drop else packet)
' "$tmp/loss-stereo.bit" "$tmp/loss-mono.bit" "$tmp/loss-drop.bit" "$out/silk-loss.bit"
"$demo" -d 48000 2 "$out/silk-loss.bit" "$out/silk-loss.dec" > /dev/null 2>&1
# In-band FEC: the RFC's encoder can't be asked for LBRR frames (opus_demo refuses -loss when encoding), so libopus
# writes them (-fec 1 -packet_loss 20, at 24 kbit/s: below about 20 libopus writes none), its packets moved from Ogg
# into opus_demo's framing with no final range (opus_demo checks none that is 0) and some dropped, which opus_demo's
# -inbandfec decodes from the next packet's LBRR frames, a packet behind (a run of losses: the last one from the
# packet after it, the others concealed).
ff -f lavfi -i "aevalsrc=$v*gt(sin(2*PI*1.5*t)\,-0.3):d=2:s=48000" -c:a libopus -application voip -b:a 24k -cutoff 8000 \
  -fec 1 -packet_loss 20 -f ogg "$tmp/fec-mono.ogg"
# Then stereo wideband: the voice panned to and fro (the stereo predictors move, in the quiet frames without LBRR ones
# too), and another voice on the right that comes and goes, so the side is coded, then not (mid-only), then again
# while LBRR frames are written: a side LBRR frame after mid-only ones.
g="gt(sin(2*PI*1.5*t)\,-0.3)"
n="0.004*sin(2*PI*2300*t)*sin(2*PI*370*t)"
p="sin(2*PI*0.6*t)"
w="0.6*sin(2*PI*(230+30*sin(2*PI*2*t))*t)*max(0\,sin(2*PI*1.3*t))"
ff -f lavfi -i "aevalsrc=($v*$g+$n)*(1+0.7*$p)|($v*$g+$n)*(1-0.7*$p)+$w*$g:d=2:s=48000" -c:a libopus -application voip \
  -b:a 48k -cutoff 8000 -fec 1 -packet_loss 20 -f ogg "$tmp/fec-stereo.ogg"
# Then 60 ms mono packets: a packet's LBRR frames after one another, the later coded on the earlier, or not where the
# earlier frame has none (a packet with flags 011 or 001 after a dropped one).
ff -f lavfi -i "aevalsrc=$v*gt(sin(2*PI*1.5*t)\,-0.3):d=2:s=48000" -c:a libopus -application voip -b:a 24k -cutoff 8000 \
  -frame_duration 60 -fec 1 -packet_loss 20 -f ogg "$tmp/fec-60.ogg"
python3 -I -c '
import struct, sys
# The packets dropped in each part, counted from its first.
drops = [{5, 12, 13, 20, 30, 31, 32, 45, 60, 61, 80}, {5, 12, 18, 25, 30, 31, 38, 47, 82}, {3, 8, 9, 10, 18, 21}]
packets, drop = [], set()
for path, dropped in zip(sys.argv[1:4], drops):
    d = open(path, "rb").read()
    stream, partial, p = [], b"", 0
    while p < len(d):
        segments = d[p + 26]
        lacing = d[p + 27:p + 27 + segments]
        p += 27 + segments
        for size in lacing:
            partial += d[p:p + size]
            p += size
            if size < 255:
                stream.append(partial)
                partial = b""
    drop |= {len(packets) + i for i in dropped}
    packets += stream[2:]  # after OpusHead and OpusTags
with open(sys.argv[4], "wb") as f:
    for i, packet in enumerate(packets):
        f.write(struct.pack(">II", 0 if i in drop else len(packet), 0) + (b"" if i in drop else packet))
' "$tmp/fec-mono.ogg" "$tmp/fec-stereo.ogg" "$tmp/fec-60.ogg" "$out/silk-fec.bit"
"$demo" -d 48000 2 -inbandfec "$out/silk-fec.bit" "$out/silk-fec.dec" > /dev/null 2>&1
ls -l "$out"
