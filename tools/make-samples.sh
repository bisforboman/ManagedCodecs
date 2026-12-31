#!/usr/bin/env bash
# Generates the test media in samples/ and FFmpeg's reference output for each file; the conformance tests
# compare our decoders and demuxers against these. Needs ffmpeg/ffprobe (with libx264) and ImageMagick on PATH.
# Run from the repository root: tools/make-samples.sh (on Windows: Git Bash or WSL). Takes a minute or two.
# Each sample isolates something; samples/README.md says what the references are and how the tests pick samples.
set -euo pipefail

cd "$(dirname "$0")/.."
mkdir -p samples
# A previous run's copies of samples/jm-ref (below), which FFmpeg's references for every sample would fail on.
for f in samples/jm-ref/*; do rm -f "samples/${f##*/}"; done
# And of samples/opus-ambisonics (at the end), which FFmpeg can't open.
for f in samples/opus-ambisonics/*; do rm -f "samples/${f##*/}"; done
ff() { ffmpeg -hide_banner -loglevel error -y "$@"; }
magick_cmd=$(command -v magick || command -v convert)

# ---- MJPEG in AVI ----
# 4:2:0, the most common MJPEG layout; 4:2:2, common from webcams; an odd size, for partial MCUs at the edges; 4:4:4
ff -f lavfi -i testsrc2=size=320x240:rate=25 -t 2 -c:v mjpeg -pix_fmt yuvj420p -q:v 3 samples/testsrc-420.avi
ff -f lavfi -i testsrc2=size=320x240:rate=25 -t 2 -c:v mjpeg -pix_fmt yuvj422p -q:v 3 samples/testsrc-422.avi
ff -f lavfi -i testsrc2=size=321x239:rate=25 -t 1 -c:v mjpeg -pix_fmt yuvj420p -q:v 3 samples/testsrc-odd.avi
ff -f lavfi -i testsrc2=size=320x240:rate=25 -t 1 -c:v mjpeg -pix_fmt yuvj444p -q:v 3 samples/testsrc-444.avi
# Restart markers: FFmpeg writes DRI + RSTn when it encodes with slices
ff -f lavfi -i testsrc2=size=320x240:rate=25 -t 1 -c:v mjpeg -pix_fmt yuvj422p -q:v 3 -threads 4 -slices 4 samples/testsrc-rst.avi
# Annex K Huffman tables; the conformance tests also decode this one with DHT stripped
ff -f lavfi -i testsrc2=size=320x240:rate=25 -t 1 -c:v mjpeg -pix_fmt yuvj420p -q:v 3 -huffman default samples/testsrc-stdhuff.avi
# The samples' meaning (name.color): limited range, which FFmpeg's encoder marks with a "CS=ITU601" comment (and its
# decoder then gives yuv420p, tv), and a JFIF density of 2:1, the frames' aspect ratio.
ff -f lavfi -i testsrc2=size=320x240:rate=25 -t 0.2 -c:v mjpeg -pix_fmt yuv420p -strict -1 -q:v 3 samples/mjpeg-limited-range.avi
ff -f lavfi -i testsrc2=size=320x240:rate=25,setsar=2/1 -t 0.2 -c:v mjpeg -pix_fmt yuvj420p -q:v 3 samples/mjpeg-sar.avi
# The AVI's 'vprp' against the JFIF density (tools/avi-vprp.py; FFmpeg's muxer writes both from one ratio): a picture of
# 16:9, a sample ratio of 4:3 at 320x240, over JFIF's 2:1. ffprobe shows the container's, and so do the frames.
cp samples/mjpeg-sar.avi samples/mjpeg-vprp-conflict.avi
python3 tools/avi-vprp.py samples/mjpeg-vprp-conflict.avi 16 9
# Another FourCC than MJPG, as capture cards and editors write (dmb1, Matrox): the AVI demuxer maps the ones FFmpeg's
# reads as MJPEG (AviDemuxerTests lists them), here in lower case as written.
ff -i samples/mjpeg-sar.avi -c copy -tag:v dmb1 samples/mjpeg-fourcc-dmb1.avi
# Noise at the highest quality: large coefficients exercise the IDCT's full range
ff -f lavfi -i testsrc2=size=320x240:rate=25,noise=alls=60:allf=t -t 1 -c:v mjpeg -pix_fmt yuvj420p -q:v 1 samples/noise-q1.avi
# A dropped frame: with MP3 alongside, FFmpeg's muxer writes an empty '00dc' chunk after the first frame while
# interleaving the audio. FFmpeg's demuxer counts it, giving no packet for it but pts 0, 2, 3, ... after
# (AviDemuxerTests checks the gap is there). Small, under the 64 KiB a fuzzing seed may have (tools/fuzz.sh).
ff -f lavfi -i testsrc2=size=64x48:rate=25:duration=1,format=yuvj420p -f lavfi -i sine=duration=1.5 -c:v mjpeg -q:v 5 \
  -c:a libmp3lame -b:a 32k samples/avi-dropped-frame.avi
# Audio in AVI (AviDemuxer.Audio), each with ffprobe's packets as the reference (name.packets.csv): stereo MP3 as
# FFmpeg's muxer writes it (a frame a chunk, dwScale 1152), AAC (a frame a chunk, its AudioSpecificConfig in the
# WAVEFORMATEX), PCM (dwSampleSize set: timed by samples; named "0x0001", not decoded), and MP3 in the "CBR" layout of
# VirtualDub and older muxers (dwSampleSize 1, chunks cut anywhere in a frame), which tools/avi-mp3-cbr.py rewrites
# FFmpeg's into: its frames are re-split, so their bytes are FFmpeg's parser's.
ff -f lavfi -i testsrc2=size=160x120:rate=25 -f lavfi -i "aevalsrc=0.4*sin(2*PI*440*t)|0.3*sin(2*PI*660*t):s=44100:d=2" \
  -t 2 -c:v mjpeg -q:v 5 -c:a libmp3lame -b:a 96k samples/avi-mjpeg-mp3.avi
ff -f lavfi -i testsrc2=size=160x120:rate=25 -f lavfi -i "sine=frequency=440:sample_rate=48000" -t 1 -c:v mjpeg -q:v 5 \
  -c:a aac -b:a 64k samples/avi-mjpeg-aac.avi
ff -f lavfi -i testsrc2=size=160x120:rate=25 -f lavfi -i "sine=frequency=440:sample_rate=22050" -t 1 -c:v mjpeg -q:v 5 \
  -c:a pcm_s16le samples/avi-mjpeg-pcm.avi
# Several audio streams (AviDemuxer.AudioTracks, SelectAudio): MP3 stereo (a frame a chunk), 16-bit PCM mono
# (dwSampleSize set: timed by bytes) and AAC, each a tone of its own, one 'strl' after another; FFmpeg's demuxer gives
# a stream each, numbered 1 to 3 after the video.
ff -f lavfi -i testsrc2=size=160x120:rate=25 -f lavfi -i "sine=frequency=440:sample_rate=44100" \
  -f lavfi -i "sine=frequency=550:sample_rate=22050" -f lavfi -i "sine=frequency=660:sample_rate=48000" -t 1 \
  -map 0 -map 1 -map 2 -map 3 -c:v mjpeg -q:v 5 -c:a:0 libmp3lame -b:a:0 64k -c:a:1 pcm_s16le -c:a:2 aac -b:a:2 64k \
  samples/avi-mjpeg-three-audio.avi
# avi-audio-channels: a mono PCM stream before a stereo one. AVI marks no stream default, so FFmpeg's command line plays
# the one with more channels, the second (name.audioplayed), which AviDemuxer.Audio gives too.
ff -f lavfi -i testsrc2=size=160x120:rate=25 -f lavfi -i "sine=frequency=440:sample_rate=22050" \
  -f lavfi -i "sine=frequency=660:sample_rate=22050" -t 1 -map 0 -map 1 -map 2 -c:v mjpeg -q:v 5 -c:a pcm_s16le \
  -ac:a:0 1 -ac:a:1 2 samples/avi-audio-channels.avi
# 8-bit PCM, as cameras write it (PcmDecoder): unsigned, at 11.025 kHz, here in stereo for the channels' interleaving.
# The audio runs 0.2 s past the video, as cameras' often does a little: ffprobe's duration is still the video's (VideoProbe).
ff -f lavfi -i testsrc2=size=160x120:rate=25:d=1 -f lavfi -i "aevalsrc=0.4*sin(2*PI*440*t)|0.3*sin(2*PI*660*t):s=11025:d=1.2" \
  -c:v mjpeg -q:v 5 -c:a pcm_u8 samples/avi-mjpeg-pcm-u8.avi
# IMA ADPCM, as cameras write it beside MJPEG (ImaAdpcmDecoder): stereo, for the channels' turns of 4 bytes, in blocks of
# 512 bytes (FFmpeg's default is 1024), a loud tone beside a quiet one and a low one, so the step index runs from one
# end of its table to the other.
ff -f lavfi -i testsrc2=size=160x120:rate=25:d=1 \
  -f lavfi -i "aevalsrc=0.95*sin(2*PI*440*t)|0.5*sin(2*PI*3000*t)*lt(t\,0.5)+0.01*sin(2*PI*90*t):s=22050:d=1" \
  -c:v mjpeg -q:v 5 -c:a adpcm_ima_wav -block_size 512 samples/avi-mjpeg-ima.avi
# Microsoft ADPCM (MsAdpcmDecoder) the same way: stereo (a code of each channel a byte), 512-byte blocks, a loud tone
# beside a quiet one and a low one, so the step runs from its floor (16) to large values and the predictors change.
ff -f lavfi -i testsrc2=size=160x120:rate=25:d=1 \
  -f lavfi -i "aevalsrc=0.95*sin(2*PI*440*t)|0.5*sin(2*PI*3000*t)*lt(t\,0.5)+0.01*sin(2*PI*90*t):s=22050:d=1" \
  -c:v mjpeg -q:v 5 -c:a adpcm_ms -block_size 512 samples/avi-mjpeg-ms-adpcm.avi
# 24- and 32-bit and float PCM in AVI (format tags 1 and 3 by wBitsPerSample, as FFmpeg's muxer writes them; WaveFormat).
ff -f lavfi -i testsrc2=size=160x120:rate=25:d=1 -f lavfi -i "sine=frequency=440:sample_rate=22050:d=1" \
  -c:v mjpeg -q:v 5 -c:a pcm_s24le -ac 2 samples/avi-mjpeg-pcm-s24.avi
ff -f lavfi -i testsrc2=size=160x120:rate=25:d=1 -f lavfi -i "sine=frequency=440:sample_rate=22050:d=1" \
  -c:v mjpeg -q:v 5 -c:a pcm_f32le samples/avi-mjpeg-pcm-f32.avi
# .wav files (WavDemuxer), one per layout FFmpeg's muxer writes, each with its 'LIST' chunk before 'data': PCM with
# format tag 1 (8-bit mono, 16-bit stereo), WAVE_FORMAT_EXTENSIBLE (24-bit stereo, float, 16-bit 5.1, whose blocks of
# 12 bytes make packets of 4092), IMA ADPCM in 1024-byte blocks (packets of 4), Microsoft ADPCM in mono (two codes a
# byte, 1024-byte blocks: packets of 4), and MP3 (tag 0x55, cut into frames).
for spec in pcm_u8:1:8000:pcm-u8 pcm_s16le:2:44100:pcm-s16 pcm_s24le:2:48000:pcm-s24 pcm_f32le:2:44100:pcm-f32 \
  pcm_s16le:6:48000:pcm-s16-6ch adpcm_ima_wav:2:22050:ima adpcm_ms:1:11025:ms-adpcm libmp3lame:2:44100:mp3; do
  IFS=: read -r codec channels rate name <<< "$spec"
  ff -f lavfi -i "sine=frequency=440:sample_rate=$rate:d=1.3" -ac "$channels" -c:a "$codec" "samples/wav-$name.wav"
done
# G.726 in .wav files (G726Decoder; format tag 0x45, wBitsPerSample the bits a code, the codes from each byte's most
# significant bit), at 16, 24, 32 and 40 kbit/s, three ways. wav-g726-N: FFmpeg's encoder on a tone, for the files
# FFmpeg writes (its codec is not the Recommendation's: docs/decisions/2026-11-15-g726.md). wav-g726-itu-N: the
# Recommendation's encoder (tools/g726-reference.py) on a loud sweep with quiet stretches and steps, which reaches the
# tone and transition detectors, the poles' limits and the output's. wav-g726-codes-N: random codes, as no encoder sends
# them, for the 16-bit wraps of the predictor's sums.
g726_pcm=$(mktemp)
g726_codes=$(mktemp)
ff -f lavfi -i "aevalsrc='0.95*sin(2*PI*(200+1700*t)*t)*(1-0.9*lt(mod(t,0.4),0.1))+0.6*gt(mod(t,0.37),0.33)':s=8000:d=1.3" \
  -f s16le "$g726_pcm"
for bits in 2 3 4 5; do
  ff -f lavfi -i "sine=frequency=440:sample_rate=8000:d=1.3" -c:a g726 -b:a "$((8 * bits))k" "samples/wav-g726-$((8 * bits)).wav"
  python3 tools/g726-reference.py encode "$bits" be "$g726_pcm" "$g726_codes"
  ff -f g726 -code_size "$bits" -ar 8000 -i "$g726_codes" -c:a copy "samples/wav-g726-itu-$((8 * bits)).wav"
  python3 -c "import random, sys; random.seed($bits); sys.stdout.buffer.write(random.randbytes(6000))" > "$g726_codes"
  ff -f g726 -code_size "$bits" -ar 8000 -i "$g726_codes" -c:a copy "samples/wav-g726-codes-$((8 * bits)).wav"
done
rm "$g726_pcm" "$g726_codes"
# H.264 in AVI: Annex B (start codes, the SPS and PPS in the stream, no avcC), which H264Decoder reads without a
# configuration record: libx264's High with B pictures and a keyframe every 12 frames (its 'idx1' index flags them, which
# Seek starts from), and Constrained Baseline beside MP3 (FFmpeg's muxer drops its second video frame while
# interleaving the audio).
ff -f lavfi -i testsrc2=size=160x120:rate=25 -t 2 -c:v libx264 -g 12 samples/avi-h264.avi
ff -f lavfi -i testsrc2=size=176x144:rate=25 -f lavfi -i "sine=frequency=440:sample_rate=44100" -t 1 -c:v libx264 \
  -profile:v baseline -c:a libmp3lame -b:a 64k samples/avi-h264-baseline-mp3.avi
# Raw H.264 (H264Demuxer): Annex B elementary streams, cut into access units as FFmpeg's parser cuts them, timed by the
# SPS's VUI (libx264 writes it): High with B pictures at 30 fps, cropped (100 rows of 112 coded), and Constrained
# Baseline at 24 fps under the other extension.
ff -f lavfi -i testsrc2=size=176x100:rate=30 -t 1 -c:v libx264 -g 12 -f h264 samples/h264-raw.h264
ff -f lavfi -i testsrc2=size=160x120:rate=24 -t 1 -c:v libx264 -profile:v baseline -f h264 samples/h264-raw-baseline.264
# Open GOPs: after the first IDR picture, I pictures behind a recovery point SEI, which FFmpeg's parser flags as
# keyframes (packets 11, 22, 35) but H264Demuxer.Seek doesn't start at (the B pictures shown before each need the GOP
# before it), so a seek anywhere starts at the stream's start.
ff -f lavfi -i testsrc2=size=176x100:rate=30 -t 1.5 -c:v libx264 -bf 3 -x264-params open-gop=1:keyint=12:min-keyint=12:scenecut=0 \
  -f h264 samples/h264-raw-open-gop.h264
avicbr=$(mktemp --suffix=.avi)
ff -f lavfi -i testsrc2=size=160x120:rate=25 -f lavfi -i "aevalsrc=0.4*sin(2*PI*440*t)|0.3*sin(2*PI*660*t):s=44100:d=2" \
  -t 2 -c:v mjpeg -q:v 5 -c:a libmp3lame -b:a 64k "$avicbr"
python3 -I tools/avi-mp3-cbr.py "$avicbr" samples/avi-mjpeg-mp3-cbr.avi > /dev/null
rm "$avicbr"
# Grayscale (FFmpeg's MJPEG encoder has no gray output, so ImageMagick encodes the frames)
frames=$(mktemp -d)
ff -f lavfi -i testsrc2=size=322x238:rate=25 -t 1 -pix_fmt gray "$frames/f%02d.png"
"$magick_cmd" "$frames"/f*.png -colorspace Gray -type Grayscale -quality 90 "$frames/f%02d.jpg"
ff -framerate 25 -i "$frames/f%02d.jpg" -c:v copy samples/gray.avi
rm -rf "$frames"
# 4:1:1 and 4:4:0 (cameras' layouts FFmpeg's encoder doesn't write; ImageMagick encodes the frames): mjpeg-411 with
# luma 4x1 and chroma 1x1 (yuvj411p), mjpeg-440 1x2 and 1x1 (yuvj440p), mjpeg-440-2x2 the same ratio as 2x2 and 2x1.
# 322x238 so the quarter-wide chroma rounds up (81 of 80.5) and the MCUs overhang the picture.
frames=$(mktemp -d)
ff -f lavfi -i testsrc2=size=322x238:rate=25 -t 0.2 "$frames/f%02d.png"
for layout in 411:4x1,1x1,1x1 440:1x2,1x1,1x1 440-2x2:2x2,2x1,2x1; do
  mkdir "$frames/${layout%%:*}"
  for png in "$frames"/f*.png; do
    "$magick_cmd" "$png" -sampling-factor "${layout#*:}" -quality 90 "$frames/${layout%%:*}/$(basename "${png%.png}").jpg"
  done
  ff -framerate 25 -i "$frames/${layout%%:*}/f%02d.jpg" -c:v copy "samples/mjpeg-${layout%%:*}.avi"
done
rm -rf "$frames"
# Interlaced MJPEG (AVI1, as capture cards write it): each packet holds a frame's two fields as two JPEG images, each
# with an AVI1 APP0 segment, in a stream twice their height. FFmpeg's encoder refuses interlacing, so it encodes the
# fields of a top-field-first source as images of their own, and Python pairs them into packets (field bytes 1, 2)
# in an AVI of 320x240. FFmpeg's decoder weaves them, the first field on the odd rows (the order it takes for AVI,
# which does not tell); 4:2:0 and 4:2:2 fields.
for chroma in 420 422; do
  fields=$(mktemp)
  ff -f lavfi -i testsrc2=size=320x240:rate=50 -t 0.8 -vf "tinterlace=interleave_top,setfield=tff,separatefields,format=yuvj${chroma}p" \
    -c:v mjpeg -q:v 3 -f avi "$fields"
  python3 -I - "$fields" "samples/mjpeg-interlaced-$chroma.avi" <<'PY'
import struct, sys
data = open(sys.argv[1], 'rb').read()

def chunks(buf, start, end):
    i = start
    while i + 8 <= end:
        fourcc, size = buf[i:i + 4], struct.unpack_from('<I', buf, i + 4)[0]
        yield fourcc, i + 8, size
        i += 8 + size + (size & 1)

# The source's fields (one JPEG a chunk), size and rate.
movi = data.find(b'movi') + 4
end = movi - 4 + struct.unpack_from('<I', data, movi - 8)[0]
fields = [data[o:o + n] for c, o, n in chunks(data, movi, end) if c == b'00dc']
width, field_height = struct.unpack_from('<ii', data, data.find(b'strf') + 12)
scale, rate = struct.unpack_from('<II', data, data.find(b'strh') + 28)
height = 2 * field_height

def with_app0(jpeg, field):
    # APP0 'AVI1': the field byte (1 odd, 2 even) and reserved bytes, after SOI.
    return jpeg[:2] + b'\xff\xe0' + struct.pack('>H', 16) + b'AVI1' + bytes([field]) + bytes(9) + jpeg[2:]

frames = [with_app0(fields[i], 1) + with_app0(fields[i + 1], 2) for i in range(0, len(fields) - 1, 2)]

def chunk(fourcc, payload):
    return fourcc + struct.pack('<I', len(payload)) + payload + (b'\0' if len(payload) & 1 else b'')

def lst(kind, payload):
    return b'LIST' + struct.pack('<I', len(payload) + 4) + kind + payload

biggest = max(map(len, frames))
avih = struct.pack('<14I', int(1e6 * scale * 2 / rate), 0, 0, 0x10, len(frames), 0, 1, biggest, width, height, 0, 0, 0, 0)
strh = b'vidsMJPG' + struct.pack('<IHHIIIIIIIIhhhh', 0, 0, 0, 0, scale * 2, rate, 0, len(frames), biggest, 0xFFFFFFFF, 0, 0, 0, width, height)
strf = struct.pack('<IiiHH4sIiiII', 40, width, height, 1, 24, b'MJPG', width * height * 3, 0, 0, 0, 0)
hdrl = lst(b'hdrl', chunk(b'avih', avih) + lst(b'strl', chunk(b'strh', strh) + chunk(b'strf', strf)))
index, offset = b'', 4
for f in frames:
    index += b'00dc' + struct.pack('<III', 0x10, offset, len(f))
    offset += 8 + len(f) + (len(f) & 1)
body = b'AVI ' + hdrl + lst(b'movi', b''.join(chunk(b'00dc', f) for f in frames)) + chunk(b'idx1', index)
open(sys.argv[2], 'wb').write(b'RIFF' + struct.pack('<I', len(body)) + body)
PY
  rm "$fields"
done

# Damaged frames as cameras and capture cards write them, FFmpeg's decoder the oracle (src/ManagedCodecs.Mjpeg/CLAUDE.md):
# testsrc-420's frames, rewritten in Python. A frame cut short or damaged mid-scan is the second of three, between
# clean ones: FFmpeg leaves what such a scan does not reach as its frame buffer was, 0 in a buffer it has not used
# before (its second frame's) but an earlier frame's samples in a reused one, where the decoder leaves 0. mjpeg-cut:
# cut at 2/3, no EOI; mjpeg-cut-eoi: cut at 1/3, an EOI after it; mjpeg-cut-stuffed: cut after the 0xFF of a stuffed
# pair (FF 00); mjpeg-cut-ff-eoi: the same with an EOI after it (a fill byte before the marker, FF FF D9);
# mjpeg-cut-stuffed-eoi: cut after a stuffed pair, an EOI after it. mjpeg-junk: frames that decode whole,
# bytes before the SOI marker (the second) and no EOI marker (the third). (No sample of a byte damaged mid-scan: FFmpeg
# decodes on through the codes that are not valid, its tables' own reading, so it matches only up to the first such
# code; MjpegDecoderTests covers it.)
damaged=$(mktemp -d)
ff -i samples/testsrc-420.avi -frames:v 4 -c:v copy -f image2 "$damaged/f%02d.jpg"
python3 -I - "$damaged" <<'PY'
import os, sys
folder = sys.argv[1]
frames = [open(os.path.join(folder, f'f{i:02d}.jpg'), 'rb').read() for i in range(1, 5)]
def at(d, fraction):
    sos = d.find(b'\xff\xda')
    start = sos + 2 + int.from_bytes(d[sos + 2:sos + 4], 'big')
    return start + int((len(d) - 2 - start) * fraction)
def stuffed(d, fraction):
    # The 0xFF of the first stuffed pair (FF 00) from there on.
    return d.index(b'\xff\x00', at(d, fraction))
samples = {
    'mjpeg-cut': [frames[0], frames[1][:at(frames[1], 2 / 3)], frames[2]],
    'mjpeg-cut-eoi': [frames[0], frames[1][:at(frames[1], 1 / 3)] + b'\xff\xd9', frames[2]],
    'mjpeg-cut-stuffed': [frames[0], frames[1][:stuffed(frames[1], 1 / 2) + 1], frames[2]],
    'mjpeg-cut-ff-eoi': [frames[0], frames[1][:stuffed(frames[1], 1 / 2) + 1] + b'\xff\xd9', frames[2]],
    'mjpeg-cut-stuffed-eoi': [frames[0], frames[1][:stuffed(frames[1], 1 / 2) + 2] + b'\xff\xd9', frames[2]],
    'mjpeg-junk': [frames[0], b'\0\0\0\0camera' + frames[1], frames[2][:-2], frames[3]],
}
for name, packets in samples.items():
    os.makedirs(os.path.join(folder, name))
    for i, packet in enumerate(packets):
        open(os.path.join(folder, name, f'f{i + 1:02d}.jpg'), 'wb').write(packet)
PY
for name in mjpeg-cut mjpeg-cut-eoi mjpeg-cut-stuffed mjpeg-cut-ff-eoi mjpeg-cut-stuffed-eoi mjpeg-junk; do
  ff -framerate 25 -i "$damaged/$name/f%02d.jpg" -c:v copy "samples/$name.avi"
done
rm -r "$damaged"

# ---- MP4 for the demuxer ----
# The MJPEG remux is decoded end to end; H.264 with B-frames needs the edit list right, MPEG-4 Part 2 carries its
# codec private data in esds, faststart puts moov before mdat, and the delayed one starts with an empty edit.
ff -i samples/testsrc-420.avi -c copy samples/mjpeg-420.mp4
# MJPEG with a 'colr' (name.color): its primaries and transfer reach the frames, its range and matrix do not (the
# JPEG decoder's own).
ff -i samples/testsrc-420.avi -c copy -color_primaries bt709 -color_trc smpte2084 -colorspace bt709 -color_range tv \
  samples/mjpeg-colr.mp4
ff -f lavfi -i testsrc2=size=320x240:rate=25 -t 2 -c:v libx264 -bf 2 -g 12 samples/h264-bframes.mp4
ff -f lavfi -i testsrc2=size=320x240:rate=30000/1001 -t 2 -c:v libx264 -bf 0 -movflags +faststart samples/h264-faststart.mp4
ff -f lavfi -i testsrc2=size=320x240:rate=25 -t 1 -c:v mpeg4 -bf 2 samples/mpeg4-bframes.mp4
ff -f lavfi -i testsrc2=size=320x240:rate=25 -t 1 -c:v libx264 -bf 0 -output_ts_offset 0.4 samples/h264-delayed.mp4
# Several sound tracks (name.audiotracks.json, name.audioplayed; docs/decisions/2026-11-16-audio-tracks.md): the demuxer
# lists them all and gives the one FFmpeg's command line plays. mp4-audio-tracks: stereo AAC (eng) then 5.1 AAC (swe),
# the second marked default (the 'tkhd' enabled flag), so the second is played. mov-audio-tracks: QuickTime, whose
# muxer writes Macintosh language codes (eng 0, jpn 11), neither track marked: the first is enabled by the muxer.
tracks_src=(-f lavfi -i testsrc2=size=160x120:rate=25 -f lavfi -i sine=frequency=440:sample_rate=48000
  -f lavfi -i sine=frequency=660:sample_rate=48000)
ff "${tracks_src[@]}" -t 0.5 -map 0 -map 1 -map 2 -c:v libx264 -c:a aac -ac:a:0 2 -ac:a:1 6 \
  -metadata:s:a:0 language=eng -metadata:s:a:1 language=swe -disposition:a:0 0 -disposition:a:1 default \
  samples/mp4-audio-tracks.mp4
ff "${tracks_src[@]}" -t 0.5 -map 0 -map 1 -map 2 -c:v libx264 -c:a aac -ac:a:0 2 -ac:a:1 1 \
  -metadata:s:a:0 language=eng -metadata:s:a:1 language=jpn samples/mov-audio-tracks.mov
# Fragmented MP4 (moof/traf/trun) with H.264 (B frames) and AAC: an empty moov and a fragment per keyframe, with data
# offsets from an explicit base; the same with default-base-is-moof and fragments every 0.4 s; and the first fragment's
# samples in the moov's own tables, the rest in fragments. None has an edit list.
FRAG=(-f lavfi -i "testsrc2=size=320x240:rate=25,scroll=h=0.01" -f lavfi -i "sine=frequency=330:sample_rate=48000:duration=2" -t 2
  -c:v libx264 -profile:v main -pix_fmt yuv420p -bf 2 -g 12 -c:a aac -ac 2)
ff "${FRAG[@]}" -movflags frag_keyframe+empty_moov samples/fmp4-empty-moov.mp4
ff "${FRAG[@]}" -movflags frag_keyframe+empty_moov+default_base_moof -frag_duration 400000 samples/fmp4-base-moof.mp4
ff "${FRAG[@]}" -movflags frag_keyframe samples/fmp4-first-in-moov.mp4
# Version 1 track runs with negative composition offsets (-512 for the B frames).
ff "${FRAG[@]}" -movflags frag_keyframe+empty_moov+negative_cts_offsets samples/fmp4-negative-cts.mp4
# The same offsets in the moov's own 'ctts' (version 1, -512 for the B frames), unfragmented: there FFmpeg moves every dts
# back by the most negative one, where fragments move every pts forward (and its edit list is in the pts' times).
ff -f lavfi -i "testsrc2=size=320x240:rate=25" -t 2 -c:v libx264 -bf 2 -movflags negative_cts_offsets samples/h264-negative-ctts.mp4
# Its last entry made more negative than the shift (which leaves the last two entries out): that sample's pts comes
# before its dts, which FFmpeg reports as invalid and keeps for H.264 (it fills a dts in from the pts only for codecs
# without reordering).
cp samples/h264-negative-ctts.mp4 samples/h264-negative-ctts-last.mp4
python3 -I - samples/h264-negative-ctts-last.mp4 <<'PY'
import struct, sys
data = bytearray(open(sys.argv[1], 'rb').read())
at = data.find(b'ctts')
assert at > 0 and data[at + 4] == 1  # version 1: signed offsets
entries = struct.unpack_from('>I', data, at + 8)[0]
lowest = min(struct.unpack_from('>i', data, at + 16 + 8 * e)[0] for e in range(entries))
struct.pack_into('>i', data, at + 16 + 8 * (entries - 1), lowest - 2048)
open(sys.argv[1], 'wb').write(data)
PY
# No edit list (-use_editlist 0), and 'mdhd' durations that aren't the samples' sum, as an Android phone's files (#317):
# the video's shorter, the audio's longer. FFmpeg's stream duration is the shorter of the two: the video's 'mdhd', the
# audio's samples.
ff -f lavfi -i "testsrc2=size=320x240:rate=25" -f lavfi -i "sine=frequency=330:sample_rate=48000" -t 1 \
  -c:v libx264 -bf 2 -c:a aac -use_editlist 0 samples/mp4-mdhd-duration.mp4
python3 -I - samples/mp4-mdhd-duration.mp4 <<'PY'
import struct, sys
data = bytearray(open(sys.argv[1], 'rb').read())
video, audio = (i for i in range(len(data)) if data[i:i + 4] == b'mdhd')
for at, change in ((video, -700), (audio, 1500)):
    assert data[at + 4] == 0  # version 0: 32-bit duration after the times and the timescale
    struct.pack_into('>I', data, at + 20, struct.unpack_from('>I', data, at + 20)[0] + change)
open(sys.argv[1], 'wb').write(data)
PY

# ---- H.264 Constrained Baseline ----
# Intra only without the deblocking filter (at several QPs), intra with the filter and with filter offsets, P frames
# with one reference and no filter, then several references with all partition sizes, fast motion past the picture
# edges, multiple slices, an odd size (frame cropping), constrained intra prediction with a chroma QP offset, and a
# long GOP where frame_num wraps. The 720p one is for benchmarking.
B=(-c:v libx264 -profile:v baseline -pix_fmt yuv420p)
ff -f lavfi -i testsrc2=size=320x240:rate=25 -t 0.2 "${B[@]}" -g 1 -x264-params no-deblock=1 samples/h264-intra.mp4
ff -f lavfi -i testsrc2=size=320x240:rate=25,noise=alls=40:allf=t -t 0.2 "${B[@]}" -g 1 -qp 4 -x264-params no-deblock=1 samples/h264-intra-qp4.mp4
ff -f lavfi -i testsrc2=size=320x240:rate=25 -t 0.2 "${B[@]}" -g 1 -qp 51 -x264-params no-deblock=1 samples/h264-intra-qp51.mp4
ff -f lavfi -i testsrc2=size=320x240:rate=25 -t 0.2 "${B[@]}" -g 1 samples/h264-intra-deblock.mp4
ff -f lavfi -i testsrc2=size=320x240:rate=25,noise=alls=20:allf=t -t 0.2 "${B[@]}" -g 1 -qp 36 -x264-params deblock=2,-1 samples/h264-intra-deblock-offsets.mp4
ff -f lavfi -i testsrc2=size=320x240:rate=25 -t 1 "${B[@]}" -g 50 -refs 1 -x264-params no-deblock=1 samples/h264-p-ref1-nodeblock.mp4
ff -f lavfi -i testsrc2=size=320x240:rate=25 -t 2 "${B[@]}" -refs 4 -x264-params partitions=all samples/h264-p-refs.mp4
ff -f lavfi -i "testsrc2=size=320x240:rate=25,scroll=h=0.013:v=-0.021,noise=alls=12:allf=t" -t 2 "${B[@]}" -refs 3 -qp 22 -x264-params partitions=all:me=umh:merange=32 samples/h264-p-motion.mp4
ff -f lavfi -i "testsrc2=size=320x240:rate=25,scroll=h=0.01" -t 1 "${B[@]}" -refs 2 -x264-params slices=4 samples/h264-slices.mp4
ff -f lavfi -i "testsrc2=size=321x239:rate=25,scroll=v=0.02" -t 1 "${B[@]}" -refs 2 samples/h264-odd-size.mp4
ff -f lavfi -i "testsrc2=size=320x240:rate=25,scroll=h=0.02,noise=alls=10:allf=t" -t 1 "${B[@]}" -refs 2 -x264-params constrained-intra=1:chroma-qp-offset=4 samples/h264-constrained-intra.mp4
ff -f lavfi -i "testsrc2=size=176x144:rate=25,scroll=h=0.01" -t 3 "${B[@]}" -refs 4 -g 1000 samples/h264-long-gop.mp4
ff -f lavfi -i "testsrc2=size=1280x720:rate=25,scroll=h=0.005,noise=alls=6:allf=t" -t 2 "${B[@]}" -refs 3 samples/h264-bench-720p.mp4

# ---- H.264 Main profile (CABAC), without B frames ----
# The same cases with CABAC: intra only (also at QP 4 on noise, for large levels and the Exp-Golomb suffixes), P frames
# with several references and all partitions, fast motion, slices, an odd size, constrained intra prediction and a
# long GOP. Weighted prediction is off (Main turns it on by default). libx264 always writes cabac_init_idc 0.
M=(-c:v libx264 -profile:v main -pix_fmt yuv420p -bf 0 -weightp 0)
ff -f lavfi -i testsrc2=size=320x240:rate=25 -t 0.2 "${M[@]}" -g 1 samples/h264-main-intra.mp4
ff -f lavfi -i testsrc2=size=320x240:rate=25,noise=alls=40:allf=t -t 0.2 "${M[@]}" -g 1 -qp 4 samples/h264-main-intra-qp4.mp4
ff -f lavfi -i testsrc2=size=320x240:rate=25 -t 2 "${M[@]}" -refs 4 -x264-params partitions=all samples/h264-main-p-refs.mp4
ff -f lavfi -i "testsrc2=size=320x240:rate=25,scroll=h=0.013:v=-0.021,noise=alls=12:allf=t" -t 2 "${M[@]}" -refs 3 -qp 22 -x264-params partitions=all:me=umh:merange=32 samples/h264-main-p-motion.mp4
ff -f lavfi -i "testsrc2=size=320x240:rate=25,scroll=h=0.01" -t 1 "${M[@]}" -refs 2 -x264-params slices=4 samples/h264-main-slices.mp4
ff -f lavfi -i "testsrc2=size=321x239:rate=25,scroll=v=0.02" -t 1 "${M[@]}" -refs 2 samples/h264-main-odd-size.mp4
ff -f lavfi -i "testsrc2=size=320x240:rate=25,scroll=h=0.02,noise=alls=10:allf=t" -t 1 "${M[@]}" -refs 2 -x264-params constrained-intra=1:chroma-qp-offset=4 samples/h264-main-constrained-intra.mp4
ff -f lavfi -i "testsrc2=size=176x144:rate=25,scroll=h=0.01" -t 3 "${M[@]}" -refs 4 -g 1000 samples/h264-main-long-gop.mp4

# ---- H.264 B frames (Main profile) ----
# CAVLC first: B frames without direct prediction (lists, bi-prediction, reordering, B deblocking), then spatial and
# temporal direct prediction with all partitions. Weighted bi-prediction is off (libx264's default is implicit).
BM=(-c:v libx264 -profile:v main -pix_fmt yuv420p -weightp 0)
ff -f lavfi -i "testsrc2=size=320x240:rate=25,scroll=h=0.01" -t 1 "${BM[@]}" -bf 2 -refs 2 -x264-params cabac=0:direct=none:weightb=0:b-pyramid=none samples/h264-b-nodirect-cavlc.mp4
for d in spatial temporal; do
  ff -f lavfi -i "testsrc2=size=320x240:rate=25,scroll=h=0.01:v=0.005" -t 1 "${BM[@]}" -bf 3 -refs 3 -x264-params cabac=0:direct=$d:weightb=0:b-pyramid=none:partitions=all samples/h264-b-$d-cavlc.mp4
done
# The same three with CABAC.
for d in none spatial temporal; do
  ff -f lavfi -i "testsrc2=size=320x240:rate=25,scroll=h=0.01:v=0.005" -t 1 "${BM[@]}" -bf 3 -refs 3 -x264-params direct=$d:weightb=0:b-pyramid=none:partitions=all samples/h264-b-$d.mp4
done
# B pictures as references (b-pyramid, which also brings memory management operation 1), fast motion with
# noise and direct=auto, slices, an odd size and a long GOP.
ff -f lavfi -i "testsrc2=size=320x240:rate=25,scroll=h=0.012:v=-0.007" -t 2 "${BM[@]}" -bf 3 -refs 4 -x264-params weightb=0:b-pyramid=normal:partitions=all samples/h264-b-pyramid.mp4
ff -f lavfi -i "testsrc2=size=320x240:rate=25,scroll=h=0.013:v=-0.021,noise=alls=12:allf=t" -t 2 "${BM[@]}" -bf 3 -refs 3 -qp 22 -x264-params weightb=0:partitions=all:me=umh:merange=32:direct=auto samples/h264-b-motion.mp4
ff -f lavfi -i "testsrc2=size=320x240:rate=25,scroll=h=0.01" -t 1 "${BM[@]}" -bf 2 -refs 2 -x264-params weightb=0:slices=4 samples/h264-b-slices.mp4
# Direct prediction without direct_8x8_inference_flag (each 4x4 block takes its own co-located motion), which libx264
# never writes: the temporal and the motion (direct=auto: spatial and temporal slices) samples with the flag cleared
# in the SPS, which changes 9 and 37 of their frames (in libx264's spatial-only samples a still 4x4 block's corner
# block is still too, so nothing changes). In Main profile (no 8x8 transform) the flag changes only how direct
# motion is derived, not the parse, so FFmpeg decodes the same stream to its own reference; both levels are below
# 3.0, where Table A-4 would require the flag.
for d in temporal motion; do
  python3 -I - samples/h264-b-$d.mp4 samples/h264-b-no8x8inference-$d.mp4 <<'PY'
import sys
data = bytearray(open(sys.argv[1], 'rb').read())
at = data.find(b'avcC') + 4
assert data[at] == 1 and data[at + 5] & 0x1f == 1  # one SPS
length = int.from_bytes(data[at + 6:at + 8], 'big')
nal = data[at + 8:at + 8 + length]
rbsp = bytearray(nal[1:].replace(b'\x00\x00\x03', b'\x00\x00'))
assert rbsp[0] == 77 and rbsp[2] < 30  # Main profile, level below 3.0

pos = 24  # bits: profile_idc, constraint flags, level_idc
def bit():
    global pos
    pos += 1
    return (rbsp[(pos - 1) >> 3] >> (7 - ((pos - 1) & 7))) & 1
def ue():
    zeros = 0
    while bit() == 0:
        zeros += 1
    return (1 << zeros) - 1 + sum(bit() << (zeros - 1 - i) for i in range(zeros))
ue(); ue()  # seq_parameter_set_id, log2_max_frame_num_minus4
poc_type = ue()
assert poc_type == 0
ue()  # log2_max_pic_order_cnt_lsb_minus4
ue(); bit(); ue(); ue()  # max_num_ref_frames, gaps flag, width and height in macroblocks
assert bit() == 1  # frame_mbs_only_flag
assert (rbsp[pos >> 3] >> (7 - (pos & 7))) & 1 == 1
rbsp[pos >> 3] &= ~(1 << (7 - (pos & 7)) & 0xff)  # direct_8x8_inference_flag = 0

# Back to a NAL unit with emulation prevention; the length must not change (no box sizes to fix).
out = bytearray([nal[0]])
zeros = 0
for b in rbsp:
    if zeros >= 2 and b <= 3:
        out.append(3)
        zeros = 0
    out.append(b)
    zeros = zeros + 1 if b == 0 else 0
assert len(out) == length
data[at + 8:at + 8 + length] = out
open(sys.argv[2], 'wb').write(data)
PY
done
ff -f lavfi -i "testsrc2=size=321x239:rate=25,scroll=v=0.02" -t 1 "${BM[@]}" -bf 2 -refs 2 -x264-params weightb=0 samples/h264-b-odd-size.mp4
ff -f lavfi -i "testsrc2=size=176x144:rate=25,scroll=h=0.01" -t 3 "${BM[@]}" -bf 3 -refs 4 -g 1000 -x264-params weightb=0:b-pyramid=normal samples/h264-b-long-gop.mp4

# ---- H.264 weighted prediction ----
# libx264's own Main defaults (explicit weights for P frames on fades, implicit weights for B frames), with CABAC
# and with CAVLC; explicit weights alone (P frames only); implicit weights alone (no fade, -weightp 0).
F="testsrc2=size=320x240:rate=25,fade=in:0:20,fade=out:30:20"
ff -f lavfi -i "$F" -t 2 -c:v libx264 -profile:v main -pix_fmt yuv420p samples/h264-wp-default.mp4
ff -f lavfi -i "$F" -t 2 -c:v libx264 -profile:v main -pix_fmt yuv420p -x264-params cabac=0 samples/h264-wp-default-cavlc.mp4
ff -f lavfi -i "$F" -t 2 -c:v libx264 -profile:v main -pix_fmt yuv420p -bf 0 -refs 3 samples/h264-wp-p.mp4
ff -f lavfi -i "testsrc2=size=320x240:rate=25,scroll=h=0.01" -t 2 -c:v libx264 -profile:v main -pix_fmt yuv420p -weightp 0 -bf 3 samples/h264-wp-implicit.mp4

# ---- H.264 High profile (8x8 transform, Intra 8x8) ----
# Flat scaling matrices only (libx264's default). Intra only with CABAC and CAVLC (also at QP 4 on noise, for large
# 8x8 levels), P frames with all partitions (8x8 transforms next to sub-8x8 partitions, which must use 4x4), B frames
# with CABAC and CAVLC, fast motion, slices, an odd size, constrained intra prediction with a chroma QP offset, and
# libx264's stock High settings. libx264 always writes the same offset for Cb and Cr.
H=(-c:v libx264 -profile:v high -pix_fmt yuv420p)
ff -f lavfi -i testsrc2=size=320x240:rate=25 -t 0.2 "${H[@]}" -g 1 samples/h264-high-intra.mp4
ff -f lavfi -i testsrc2=size=320x240:rate=25 -t 0.2 "${H[@]}" -g 1 -x264-params cabac=0 samples/h264-high-intra-cavlc.mp4
ff -f lavfi -i testsrc2=size=320x240:rate=25,noise=alls=40:allf=t -t 0.2 "${H[@]}" -g 1 -qp 4 samples/h264-high-intra-qp4.mp4
ff -f lavfi -i testsrc2=size=320x240:rate=25,noise=alls=40:allf=t -t 0.2 "${H[@]}" -g 1 -qp 4 -x264-params cabac=0 samples/h264-high-intra-qp4-cavlc.mp4
ff -f lavfi -i "testsrc2=size=320x240:rate=25,scroll=h=0.01:v=0.005" -t 1 "${H[@]}" -bf 0 -refs 3 -x264-params partitions=all samples/h264-high-p.mp4
ff -f lavfi -i "testsrc2=size=320x240:rate=25,scroll=h=0.01:v=0.005" -t 1 "${H[@]}" -bf 0 -refs 3 -x264-params cabac=0:partitions=all samples/h264-high-p-cavlc.mp4
ff -f lavfi -i "testsrc2=size=320x240:rate=25,scroll=h=0.01:v=0.005" -t 1 "${H[@]}" -bf 3 -refs 3 -x264-params partitions=all:direct=auto samples/h264-high-b.mp4
ff -f lavfi -i "testsrc2=size=320x240:rate=25,scroll=h=0.01:v=0.005" -t 1 "${H[@]}" -bf 3 -refs 3 -x264-params cabac=0:partitions=all:direct=auto samples/h264-high-b-cavlc.mp4
ff -f lavfi -i "testsrc2=size=320x240:rate=25,scroll=h=0.013:v=-0.021,noise=alls=12:allf=t" -t 2 "${H[@]}" -bf 3 -refs 3 -qp 22 -x264-params partitions=all:me=umh:merange=32 samples/h264-high-motion.mp4
ff -f lavfi -i "testsrc2=size=320x240:rate=25,scroll=h=0.01" -t 1 "${H[@]}" -bf 2 -refs 2 -x264-params slices=4 samples/h264-high-slices.mp4
ff -f lavfi -i "testsrc2=size=321x239:rate=25,scroll=v=0.02" -t 1 "${H[@]}" -bf 2 -refs 2 samples/h264-high-odd-size.mp4
ff -f lavfi -i "testsrc2=size=320x240:rate=25,scroll=h=0.02,noise=alls=10:allf=t" -t 1 "${H[@]}" -bf 2 -refs 2 -x264-params constrained-intra=1:chroma-qp-offset=4 samples/h264-high-constrained-intra.mp4
ff -f lavfi -i "testsrc2=size=320x240:rate=25,fade=in:0:20,fade=out:30:20" -t 2 "${H[@]}" samples/h264-high-default.mp4

# ---- H.264 colour description and sample aspect ratio (the VUI) ----
# Each frame's colour properties and aspect ratio (VideoFrame.ColorRange to SampleAspectRatio; name.color): BT.709 in
# limited range; BT.2020 with PQ in full range and the chroma at the top left (chroma_sample_loc_type 2); SMPTE 170M
# with HLG and a ratio of Table E-1 (16:11, aspect_ratio_idc 4); a ratio of its own (64:45, Extended_SAR). The other
# samples send no colour description (libx264's default) or no VUI at all (JM's).
ff -f lavfi -i testsrc2=size=320x240:rate=25 -t 0.2 "${H[@]}" -color_range tv -colorspace bt709 -color_primaries bt709 \
  -color_trc bt709 samples/h264-color-bt709.mp4
ff -f lavfi -i testsrc2=size=320x240:rate=25 -t 0.2 "${H[@]}" -color_range pc -colorspace bt2020nc -color_primaries bt2020 \
  -color_trc smpte2084 -x264-params chromaloc=2 samples/h264-color-bt2020-pq.mp4
ff -f lavfi -i testsrc2=size=320x240:rate=25,setsar=16/11 -t 0.2 "${H[@]}" -colorspace smpte170m -color_primaries smpte170m \
  -color_trc arib-std-b67 samples/h264-color-hlg-sar.mp4
ff -f lavfi -i testsrc2=size=320x240:rate=25,setsar=64/45 -t 0.2 "${H[@]}" samples/h264-sar-extended.mp4
# The container's say (VideoStreamInfo, and frames where the stream says nothing; name.display for the ratio and
# rotation): a 'colr' with no colour description in the VUI (frames take the container's), one against the VUI's (the
# VUI wins), a 'pasp' of 4:3 over a VUI of 64:45 (ffprobe shows the container's; tools/mp4-pasp.py, FFmpeg's muxer
# copies the VUI's), a track matrix turning by 90, 180 and 270 degrees, and MJPEG with a 'colr' (its primaries and
# transfer, which JPEG has none of; mjpeg-colr, above).
ff -i samples/h264-high-default.mp4 -c copy -color_primaries bt709 -color_trc bt709 -colorspace bt709 -color_range tv \
  samples/h264-colr-only.mp4
ff -i samples/h264-color-bt709.mp4 -c copy -color_primaries bt2020 -color_trc smpte2084 -colorspace bt2020nc \
  -color_range pc samples/h264-colr-conflict.mp4
cp samples/h264-sar-extended.mp4 samples/h264-pasp-conflict.mp4
python3 tools/mp4-pasp.py samples/h264-pasp-conflict.mp4 4 3
for r in 90 180 270; do ff -display_rotation $r -i samples/h264-high-default.mp4 -c copy "samples/h264-rotate-$r.mp4"; done
# ---- H.264 High 4:2:2 ----
# 4:2:2 chroma (chroma_format_idc 2): 8x16 chroma blocks of eight 4x4 blocks, a 2x4 chroma DC transform at QP_C + 3,
# CAVLC's chroma DC tables for nC = -2 and CABAC's chroma DC contexts for 8 coefficients, plane and DC intra
# prediction over 16 chroma rows, chroma motion with quarter-sample vertical vectors, and chroma deblocking along 16
# rows and across four horizontal edges (with the 8x8 transform too). Intra with CABAC and CAVLC, intra at QP 4 on
# noise (large DC levels), 4x4 transforms only, P and B frames with every partition (CAVLC too), motion on noise, an
# odd size (cropping in 4:2:2 units), constrained intra with a chroma QP offset, and libx264's defaults on fades
# (explicit and implicit weights).
H2=(-c:v libx264 -profile:v high422 -pix_fmt yuv422p)
ff -f lavfi -i testsrc2=size=320x240:rate=25 -t 0.2 "${H2[@]}" -g 1 samples/h264-422-intra.mp4
ff -f lavfi -i testsrc2=size=320x240:rate=25 -t 0.2 "${H2[@]}" -g 1 -x264-params cabac=0 samples/h264-422-intra-cavlc.mp4
ff -f lavfi -i testsrc2=size=320x240:rate=25,noise=alls=40:allf=t -t 0.2 "${H2[@]}" -g 1 -qp 4 samples/h264-422-intra-qp4.mp4
ff -f lavfi -i testsrc2=size=320x240:rate=25,noise=alls=40:allf=t -t 0.2 "${H2[@]}" -g 1 -qp 4 -x264-params cabac=0 samples/h264-422-intra-qp4-cavlc.mp4
ff -f lavfi -i "testsrc2=size=320x240:rate=25,scroll=h=0.01:v=0.005" -t 1 "${H2[@]}" -bf 2 -refs 2 -x264-params 8x8dct=0 samples/h264-422-4x4.mp4
ff -f lavfi -i "testsrc2=size=320x240:rate=25,scroll=h=0.01:v=0.005" -t 1 "${H2[@]}" -bf 3 -refs 3 -x264-params partitions=all:direct=auto samples/h264-422-b.mp4
ff -f lavfi -i "testsrc2=size=320x240:rate=25,scroll=h=0.01:v=0.005" -t 1 "${H2[@]}" -bf 3 -refs 3 -x264-params cabac=0:partitions=all:direct=auto samples/h264-422-b-cavlc.mp4
ff -f lavfi -i "testsrc2=size=320x240:rate=25,scroll=h=0.013:v=-0.021,noise=alls=12:allf=t" -t 2 "${H2[@]}" -bf 3 -refs 3 -qp 22 -x264-params partitions=all:me=umh:merange=32 samples/h264-422-motion.mp4
ff -f lavfi -i "testsrc2=size=321x239:rate=25,scroll=v=0.02" -t 1 "${H2[@]}" -bf 2 -refs 2 samples/h264-422-odd-size.mp4
ff -f lavfi -i "testsrc2=size=320x240:rate=25,scroll=h=0.02,noise=alls=10:allf=t" -t 1 "${H2[@]}" -bf 2 -refs 2 -x264-params constrained-intra=1:chroma-qp-offset=4 samples/h264-422-constrained-intra.mp4
ff -f lavfi -i "testsrc2=size=320x240:rate=25,fade=in:0:20,fade=out:30:20" -t 2 "${H2[@]}" samples/h264-422-default.mp4

# ---- H.264 interlaced: MBAFF ----
# Interlaced content (two moving frames woven into one) with libx264's macroblock-adaptive frame/field coding: each
# macroblock pair is coded as a frame or a field pair, and testsrc2's still background next to its moving parts gives
# both kinds side by side and above one another (the conformance test checks every mixture occurs). CABAC with the 8x8
# transform and a 240-line picture cropped from 256 (crop units of 4 lines), CAVLC, CABAC with 4x4 blocks only, and
# slices with filter offsets on noise. -debug mb_type shows which pairs are field pairs ('=').
I=(-vf "tinterlace=interleave_top,setfield=tff" -c:v libx264 -profile:v high -pix_fmt yuv420p -flags +ildct+ilme)
ff -f lavfi -i testsrc2=size=320x240:rate=50 -t 0.4 "${I[@]}" -g 1 samples/h264-mbaff-intra.mp4
ff -f lavfi -i testsrc2=size=320x256:rate=50 -t 0.4 "${I[@]}" -g 1 -x264-params cabac=0 samples/h264-mbaff-intra-cavlc.mp4
ff -f lavfi -i testsrc2=size=320x256:rate=50 -t 0.4 "${I[@]}" -g 1 -x264-params 8x8dct=0 samples/h264-mbaff-intra-4x4.mp4
ff -f lavfi -i testsrc2=size=320x256:rate=50,noise=alls=10:allf=t -t 0.4 "${I[@]}" -g 1 -x264-params slices=4:deblock=2,-1 samples/h264-mbaff-intra-slices.mp4
# P slices: pairs skipped whole (their kind inferred from the neighbours) or only at the top (the kind sent with the
# bottom macroblock), field macroblocks predicting from either field of a reference frame, CAVLC, all partitions on
# noisy motion, and slices. libx264 writes no weighted prediction for interlaced video.
ff -f lavfi -i testsrc2=size=320x240:rate=50 -t 0.6 "${I[@]}" -bf 0 -refs 3 samples/h264-mbaff-p.mp4
ff -f lavfi -i testsrc2=size=320x256:rate=50 -t 0.6 "${I[@]}" -bf 0 -refs 3 -x264-params cabac=0 samples/h264-mbaff-p-cavlc.mp4
ff -f lavfi -i testsrc2=size=320x240:rate=50,noise=alls=8:allf=t -t 1 "${I[@]}" -bf 0 -refs 4 -x264-params partitions=all:me=umh:merange=32 samples/h264-mbaff-p-motion.mp4
ff -f lavfi -i testsrc2=size=320x256:rate=50 -t 0.6 "${I[@]}" -bf 0 -refs 2 -x264-params slices=4:8x8dct=0 samples/h264-mbaff-p-slices.mp4
# B slices: temporal and spatial direct prediction in field and frame macroblocks, with co-located pairs of the
# other kind (the conformance test checks both occur), implicit weights from field order counts, B-pyramid on noisy
# motion, slices, and libx264's stock interlaced settings.
ff -f lavfi -i testsrc2=size=320x240:rate=50 -t 1 "${I[@]}" -bf 3 -refs 3 -x264-params direct=temporal samples/h264-mbaff-b-temporal.mp4
ff -f lavfi -i testsrc2=size=320x256:rate=50 -t 1 "${I[@]}" -bf 3 -refs 3 -x264-params direct=spatial:cabac=0 samples/h264-mbaff-b-spatial-cavlc.mp4
ff -f lavfi -i testsrc2=size=320x240:rate=50,noise=alls=8:allf=t -t 2 "${I[@]}" -bf 3 -refs 4 -x264-params b-pyramid=normal:partitions=all:me=umh:direct=auto samples/h264-mbaff-b-pyramid.mp4
ff -f lavfi -i testsrc2=size=320x256:rate=50 -t 1 "${I[@]}" -bf 2 -refs 2 -x264-params slices=4:direct=temporal:cabac=0 samples/h264-mbaff-b-slices-temporal.mp4
ff -f lavfi -i testsrc2=size=320x240:rate=50,fade=in:0:40 -t 2 "${I[@]}" samples/h264-mbaff-default.mp4
# Interlaced-capable parameter sets (frame_mbs_only_flag 0) on progressive frames, with P and B frames.
ff -f lavfi -i "testsrc2=size=320x240:rate=25,scroll=h=0.01" -t 1 "${H[@]}" -bf 2 -x264-params fake-interlaced=1 samples/h264-fake-interlaced.mp4
# Interlacing as FFmpeg reports it (VideoFrame.IsInterlaced, IsTopFieldFirst; H264Decoder.FieldOrder; name.interlacing).
# Bottom field first, for which libx264 still writes pic_struct 3 (top field first) in its picture timing SEI: the
# parser's field order follows pic_struct (tt), each frame's top_field_first the field order counts (bottom first).
ff -f lavfi -i testsrc2=size=320x240:rate=50 -t 0.6 -vf "tinterlace=interleave_bottom,setfield=bff" "${I[@]:2}" -bf 2 samples/h264-mbaff-bff.mp4
# With HRD parameters (nal-hrd): the picture timing SEI starts with the CPB and DPB delays (13 bits here), read with
# the SPS's lengths before pic_struct.
ff -f lavfi -i testsrc2=size=320x240:rate=50 -t 0.6 -vf "tinterlace=interleave_bottom,setfield=bff" "${I[@]:2}" -bf 2 \
  -b:v 500k -maxrate 500k -bufsize 1000k -x264-params nal-hrd=vbr samples/h264-mbaff-hrd.mp4
# Without the SEI (pic_struct_present_flag still set), bottom and top field first: the order counts alone, bb and tt,
# and interlaced because the frames are MBAFF frames.
ff -i samples/h264-mbaff-bff.mp4 -c copy -bsf:v filter_units=remove_types=6 samples/h264-mbaff-bff-nosei.mp4
ff -i samples/h264-mbaff-p.mp4 -c copy -bsf:v filter_units=remove_types=6 samples/h264-mbaff-nosei.mp4
# Every pic_struct, and ct_type overriding it, which libx264 writes none of beyond pic_struct 0 and 3
# (tools/h264-set-pic-struct.py): on MBAFF frames, whose order counts say top field first (the first, 4, makes the
# stream bb); and on progressive frames, where pic_struct 3 and 4 keep the previous frame's flag (soft telecine) and
# equal order counts leave top_field_first to pic_struct.
picstruct=$(mktemp -d)
ff -f lavfi -i testsrc2=size=320x240:rate=50 -t 0.64 "${I[@]}" -bf 0 -f h264 "$picstruct/mbaff.264"
python3 tools/h264-set-pic-struct.py "$picstruct/mbaff.264" "$picstruct/mbaff-set.264" 4 0 1 2 3 5 6 7 8 0:1 3:0 4:2 5:1 1:0 2:1 6
ff -r 25 -i "$picstruct/mbaff-set.264" -c copy samples/h264-mbaff-pic-struct.mp4
ff -f lavfi -i testsrc2=size=320x240:rate=25 -t 0.8 "${H[@]}" -bf 0 -x264-params pic-struct=1 -f h264 "$picstruct/frames.264"
python3 tools/h264-set-pic-struct.py "$picstruct/frames.264" "$picstruct/frames-set.264" 1 3 0 3 4 2 4 5 6 0 3:1 4 7 8 3 6:1
ff -r 25 -i "$picstruct/frames-set.264" -c copy samples/h264-pic-struct.mp4
# Smaller, pic_struct 3, 0, 3: decoded after h264-pic-struct by one decoder, its first frame is interlaced again, the
# previous frame's flag starting over at a new picture size (H264InterlacingTests).
ff -f lavfi -i testsrc2=size=160x128:rate=25 -t 0.12 "${H[@]}" -bf 0 -x264-params pic-struct=1 -f h264 "$picstruct/small.264"
python3 tools/h264-set-pic-struct.py "$picstruct/small.264" "$picstruct/small-set.264" 3 0 3
ff -r 25 -i "$picstruct/small-set.264" -c copy samples/h264-pic-struct-small.mp4
rm -rf "$picstruct"
# MBAFF in 4:2:2: field and frame pairs with 16 chroma rows a macroblock, so intra prediction gathers 16 rows of
# neighbours, and chroma deblocking meets the left and upper pairs line by line as luma does (each chroma line takes
# its luma line's bS) and filters the upper edge twice under a field pair. Intra with CABAC (cropped), CAVLC and 4x4
# transforms; P frames, also with all partitions on noise; B frames with temporal and with spatial direct (CAVLC);
# slices with filter offsets; and libx264's stock interlaced settings on a fade.
I2=(-vf "tinterlace=interleave_top,setfield=tff" -c:v libx264 -profile:v high422 -pix_fmt yuv422p -flags +ildct+ilme)
ff -f lavfi -i testsrc2=size=320x240:rate=50 -t 0.4 "${I2[@]}" -g 1 samples/h264-422-mbaff-intra.mp4
ff -f lavfi -i testsrc2=size=320x256:rate=50 -t 0.4 "${I2[@]}" -g 1 -x264-params cabac=0 samples/h264-422-mbaff-intra-cavlc.mp4
ff -f lavfi -i testsrc2=size=320x256:rate=50 -t 0.4 "${I2[@]}" -g 1 -x264-params 8x8dct=0 samples/h264-422-mbaff-intra-4x4.mp4
ff -f lavfi -i testsrc2=size=320x240:rate=50 -t 0.6 "${I2[@]}" -bf 0 -refs 3 samples/h264-422-mbaff-p.mp4
ff -f lavfi -i testsrc2=size=320x240:rate=50,noise=alls=8:allf=t -t 1 "${I2[@]}" -bf 0 -refs 4 -x264-params partitions=all:me=umh:merange=32 samples/h264-422-mbaff-p-motion.mp4
ff -f lavfi -i testsrc2=size=320x240:rate=50 -t 1 "${I2[@]}" -bf 3 -refs 3 -x264-params direct=temporal samples/h264-422-mbaff-b-temporal.mp4
ff -f lavfi -i testsrc2=size=320x256:rate=50 -t 1 "${I2[@]}" -bf 3 -refs 3 -x264-params direct=spatial:cabac=0 samples/h264-422-mbaff-b-spatial-cavlc.mp4
ff -f lavfi -i testsrc2=size=320x256:rate=50,noise=alls=10:allf=t -t 1 "${I2[@]}" -bf 2 -refs 2 -x264-params slices=4:deblock=2,-1 samples/h264-422-mbaff-slices.mp4
ff -f lavfi -i testsrc2=size=320x240:rate=50,fade=in:0:40 -t 2 "${I2[@]}" samples/h264-422-mbaff-default.mp4

# ---- H.264 10-bit (High 10, High 4:2:2) ----
# 10-bit samples: QP_Y from -12 (QpBdOffset), dequantization at QP'Y, Clip1 to 1023, deblocking thresholds and
# weighted-prediction offsets scaled by 4, 16-bit output. Intra with CABAC and CAVLC; at libx264's -qp 1 (QP_Y about
# -12) on noise, for negative luma and chroma QPs and levels long enough for CAVLC's level_prefix of 16 and more; P and
# B frames with every partition (CABAC and CAVLC); motion on noise; an odd size; constrained intra with a chroma QP
# offset; libx264's defaults on fades (explicit weights with offsets, implicit weights); 4:2:2 at 10 bits; and MBAFF.
T=(-c:v libx264 -profile:v high10 -pix_fmt yuv420p10le)
ff -f lavfi -i testsrc2=size=320x240:rate=25 -t 0.2 "${T[@]}" -g 1 samples/h264-10bit-intra.mp4
ff -f lavfi -i testsrc2=size=320x240:rate=25 -t 0.2 "${T[@]}" -g 1 -x264-params cabac=0 samples/h264-10bit-intra-cavlc.mp4
ff -f lavfi -i testsrc2=size=320x240:rate=25,noise=alls=40:allf=t -t 0.2 "${T[@]}" -g 1 -qp 1 samples/h264-10bit-intra-qp1.mp4
ff -f lavfi -i testsrc2=size=320x240:rate=25,noise=alls=40:allf=t -t 0.2 "${T[@]}" -g 1 -qp 1 -x264-params cabac=0 samples/h264-10bit-intra-qp1-cavlc.mp4
ff -f lavfi -i "testsrc2=size=320x240:rate=25,scroll=h=0.01:v=0.005" -t 1 "${T[@]}" -bf 3 -refs 3 -x264-params partitions=all:direct=auto samples/h264-10bit-b.mp4
ff -f lavfi -i "testsrc2=size=320x240:rate=25,scroll=h=0.01:v=0.005" -t 1 "${T[@]}" -bf 3 -refs 3 -x264-params cabac=0:partitions=all:direct=auto samples/h264-10bit-b-cavlc.mp4
ff -f lavfi -i "testsrc2=size=320x240:rate=25,scroll=h=0.013:v=-0.021,noise=alls=12:allf=t" -t 2 "${T[@]}" -bf 3 -refs 3 -qp 34 -x264-params partitions=all:me=umh:merange=32 samples/h264-10bit-motion.mp4
ff -f lavfi -i "testsrc2=size=321x239:rate=25,scroll=v=0.02" -t 1 "${T[@]}" -bf 2 -refs 2 samples/h264-10bit-odd-size.mp4
ff -f lavfi -i "testsrc2=size=320x240:rate=25,scroll=h=0.02,noise=alls=10:allf=t" -t 1 "${T[@]}" -bf 2 -refs 2 -x264-params constrained-intra=1:chroma-qp-offset=4 samples/h264-10bit-constrained-intra.mp4
ff -f lavfi -i "testsrc2=size=320x240:rate=25,fade=in:0:20,fade=out:30:20" -t 2 "${T[@]}" samples/h264-10bit-default.mp4
T2=(-c:v libx264 -profile:v high422 -pix_fmt yuv422p10le)
ff -f lavfi -i testsrc2=size=320x240:rate=25,noise=alls=40:allf=t -t 0.2 "${T2[@]}" -g 1 -qp 1 samples/h264-422-10bit-intra-qp1.mp4
ff -f lavfi -i "testsrc2=size=320x240:rate=25,scroll=h=0.01:v=0.005" -t 1 "${T2[@]}" -bf 3 -refs 3 -x264-params partitions=all:direct=auto samples/h264-422-10bit-b.mp4
ff -f lavfi -i testsrc2=size=320x240:rate=50 -t 1 "${T[@]}" -vf "tinterlace=interleave_top,setfield=tff" -flags +ildct+ilme -bf 3 -refs 3 samples/h264-10bit-mbaff.mp4

# ---- H.264 High 4:4:4 Predictive ----
# 4:4:4 (chroma_format_idc 3): Cb and Cr coded as luma (Intra16x16 DC/AC, 4x4 and 8x8 blocks, the 8x8 blocks'
# coded_block_flag sent with CABAC, CABAC contexts 460 to 1023, Table 9-4's 4:4:4 coded_block_pattern), predicted
# with the luma intra modes and the luma 6-tap filter, and deblocked with the luma filter at their own QPs. Intra with
# CABAC and CAVLC and at QP 4 on noise; 4x4 transforms only; P and B frames with every partition (CABAC and CAVLC);
# motion on noise; an odd size (crop units of one sample); constrained intra with a chroma QP offset; libx264's
# defaults on fades; MBAFF; and 4:4:4 at 10 bits. libx264 writes no transform bypass here (that is -qp 0).
F=(-c:v libx264 -profile:v high444 -pix_fmt yuv444p)
ff -f lavfi -i testsrc2=size=320x240:rate=25 -t 0.2 "${F[@]}" -g 1 samples/h264-444-intra.mp4
ff -f lavfi -i testsrc2=size=320x240:rate=25 -t 0.2 "${F[@]}" -g 1 -x264-params cabac=0 samples/h264-444-intra-cavlc.mp4
ff -f lavfi -i testsrc2=size=320x240:rate=25,noise=alls=40:allf=t -t 0.2 "${F[@]}" -g 1 -qp 4 samples/h264-444-intra-qp4.mp4
ff -f lavfi -i testsrc2=size=320x240:rate=25,noise=alls=40:allf=t -t 0.2 "${F[@]}" -g 1 -qp 4 -x264-params cabac=0 samples/h264-444-intra-qp4-cavlc.mp4
ff -f lavfi -i "testsrc2=size=320x240:rate=25,scroll=h=0.01:v=0.005" -t 1 "${F[@]}" -bf 2 -refs 2 -x264-params 8x8dct=0 samples/h264-444-4x4.mp4
ff -f lavfi -i "testsrc2=size=320x240:rate=25,scroll=h=0.01:v=0.005" -t 1 "${F[@]}" -bf 3 -refs 3 -x264-params partitions=all:direct=auto samples/h264-444-b.mp4
ff -f lavfi -i "testsrc2=size=320x240:rate=25,scroll=h=0.01:v=0.005" -t 1 "${F[@]}" -bf 3 -refs 3 -x264-params cabac=0:partitions=all:direct=auto samples/h264-444-b-cavlc.mp4
ff -f lavfi -i "testsrc2=size=320x240:rate=25,scroll=h=0.013:v=-0.021,noise=alls=12:allf=t" -t 2 "${F[@]}" -bf 3 -refs 3 -qp 22 -x264-params partitions=all:me=umh:merange=32 samples/h264-444-motion.mp4
ff -f lavfi -i "testsrc2=size=321x239:rate=25,scroll=v=0.02" -t 1 "${F[@]}" -bf 2 -refs 2 samples/h264-444-odd-size.mp4
ff -f lavfi -i "testsrc2=size=320x240:rate=25,scroll=h=0.02,noise=alls=10:allf=t" -t 1 "${F[@]}" -bf 2 -refs 2 -x264-params constrained-intra=1:chroma-qp-offset=4 samples/h264-444-constrained-intra.mp4
# A fade in from black over the first second, a keyframe every 5 frames: VideoThumbnail's SkipDark steps keyframe by
# keyframe past the dark ones (the first at 10% of white's mean luma is at 0.4 s).
ff -f lavfi -i "testsrc2=size=320x240:rate=25,fade=in:st=0:d=1" -t 2 -c:v libx264 -bf 0 -x264-params keyint=5:min-keyint=5:scenecut=0 \
  samples/h264-fade-in.mp4
# RGB coded as 4:4:4 (libx264rgb): matrix_coefficients 0, the planes G, B and R (FFmpeg's gbrp), full range, for the
# thumbnails' conversion of the identity matrix; its frames are the decoder's 4:4:4 as any other.
ff -f lavfi -i "testsrc2=size=320x240:rate=25,scroll=h=0.02" -t 0.4 -c:v libx264rgb -pix_fmt bgr24 -bf 2 samples/h264-444-gbr.mp4
ff -f lavfi -i "testsrc2=size=320x240:rate=25,fade=in:0:20,fade=out:30:20" -t 2 "${F[@]}" samples/h264-444-default.mp4
ff -f lavfi -i testsrc2=size=320x240:rate=50 -t 1 "${F[@]}" -vf "tinterlace=interleave_top,setfield=tff" -flags +ildct+ilme -bf 3 -refs 3 samples/h264-444-mbaff.mp4
F10=(-c:v libx264 -profile:v high444 -pix_fmt yuv444p10le)
ff -f lavfi -i testsrc2=size=320x240:rate=25,noise=alls=40:allf=t -t 0.2 "${F10[@]}" -g 1 -qp 1 samples/h264-444-10bit-intra-qp1.mp4
ff -f lavfi -i "testsrc2=size=320x240:rate=25,scroll=h=0.01:v=0.005" -t 1 "${F10[@]}" -bf 3 -refs 3 -x264-params partitions=all:direct=auto samples/h264-444-10bit-b.mp4

# ---- H.264 lossless (transform bypass) ----
# libx264's -qp 0 sets qpprime_y_zero_transform_bypass_flag (profile High 4:4:4 Predictive, whatever the chroma format)
# with QP'Y 0 (QP_Y -12 at 10 bits): the levels are the residual, with no scaling or transform, and intra blocks
# predicted vertically or horizontally sum it first along that direction (over the whole macroblock for Intra_16x16
# and for chroma). 4:2:0 intra with CABAC and CAVLC, and with P and B frames; 4:2:2 intra (chroma summed over 16 rows);
# 4:4:4 intra and with B frames, CAVLC too; 4:4:4 at 10 bits; 4x4 transforms only; MBAFF. Noise keeps the levels large.
LL="testsrc2=size=320x240:rate=25,noise=alls=20:allf=t"
LM="testsrc2=size=320x240:rate=25,scroll=h=0.01:v=0.005,noise=alls=6:allf=t"
X=(-c:v libx264 -qp 0)
ff -f lavfi -i "$LL" -t 0.2 "${X[@]}" -pix_fmt yuv420p -g 1 samples/h264-lossless-intra.mp4
ff -f lavfi -i "$LL" -t 0.2 "${X[@]}" -pix_fmt yuv420p -g 1 -x264-params cabac=0 samples/h264-lossless-intra-cavlc.mp4
ff -f lavfi -i "$LM" -t 0.6 "${X[@]}" -pix_fmt yuv420p -bf 2 -refs 2 -x264-params partitions=all samples/h264-lossless-b.mp4
ff -f lavfi -i "$LL" -t 0.2 "${X[@]}" -pix_fmt yuv422p -g 1 samples/h264-lossless-422-intra.mp4
ff -f lavfi -i "$LL" -t 0.2 "${X[@]}" -pix_fmt yuv444p -g 1 samples/h264-lossless-444-intra.mp4
ff -f lavfi -i "$LM" -t 0.6 "${X[@]}" -pix_fmt yuv444p -bf 2 -refs 2 -x264-params partitions=all samples/h264-lossless-444-b.mp4
ff -f lavfi -i "$LM" -t 0.6 "${X[@]}" -pix_fmt yuv444p -bf 2 -refs 2 -x264-params cabac=0:partitions=all samples/h264-lossless-444-b-cavlc.mp4
ff -f lavfi -i "$LM" -t 0.6 "${X[@]}" -pix_fmt yuv444p10le -bf 2 -refs 2 samples/h264-lossless-444-10bit.mp4
ff -f lavfi -i "$LL" -t 0.2 "${X[@]}" -pix_fmt yuv420p -g 1 -x264-params 8x8dct=0 samples/h264-lossless-4x4.mp4
ff -f lavfi -i "testsrc2=size=320x240:rate=50,noise=alls=10:allf=t" -t 0.4 "${X[@]}" -pix_fmt yuv420p -vf "tinterlace=interleave_top,setfield=tff" -flags +ildct+ilme -bf 2 samples/h264-lossless-mbaff.mp4

# ---- H.264 monochrome (4:0:0) ----
# libx264's gray input gives chroma_format_idc 0 (High, High 10): no chroma planes, no intra_chroma_pred_mode, the
# coded_block_pattern without a chroma part (Table 9-4's 4:0:0 column, CABAC's chroma bins absent), no chroma weights
# in pred_weight_table. Intra with CABAC and CAVLC; B frames, CAVLC too; motion; fades with explicit weights in P
# (weightp=2); odd size; 10 bits intra and with B frames; MBAFF; lossless. FFmpeg's decoder outputs gray as 4:2:0 with
# flat chroma, so their references take its Y plane alone (below).
G=(-c:v libx264 -profile:v high -pix_fmt gray)
ff -f lavfi -i testsrc2=size=320x240:rate=25 -t 0.2 "${G[@]}" -g 1 samples/h264-gray-intra.mp4
ff -f lavfi -i testsrc2=size=320x240:rate=25 -t 0.2 "${G[@]}" -g 1 -x264-params cabac=0 samples/h264-gray-intra-cavlc.mp4
ff -f lavfi -i "testsrc2=size=320x240:rate=25,scroll=h=0.01:v=0.005" -t 1 "${G[@]}" -bf 3 -refs 3 -x264-params partitions=all:direct=auto samples/h264-gray-b.mp4
ff -f lavfi -i "testsrc2=size=320x240:rate=25,scroll=h=0.01:v=0.005" -t 1 "${G[@]}" -bf 3 -refs 3 -x264-params cabac=0:partitions=all:direct=auto samples/h264-gray-b-cavlc.mp4
ff -f lavfi -i "testsrc2=size=320x240:rate=25,scroll=h=0.013:v=-0.021,noise=alls=12:allf=t" -t 2 "${G[@]}" -bf 3 -refs 3 -qp 22 -x264-params partitions=all:me=umh:merange=32 samples/h264-gray-motion.mp4
ff -f lavfi -i "testsrc2=size=320x240:rate=25,fade=in:0:20,fade=out:30:20" -t 2 "${G[@]}" -refs 3 -x264-params weightp=2 samples/h264-gray-weighted.mp4
ff -f lavfi -i "testsrc2=size=321x239:rate=25,scroll=v=0.02" -t 1 "${G[@]}" -bf 2 -refs 2 samples/h264-gray-odd-size.mp4
ff -f lavfi -i testsrc2=size=320x240:rate=50 -t 1 "${G[@]}" -vf "tinterlace=interleave_top,setfield=tff" -flags +ildct+ilme -bf 3 -refs 3 samples/h264-gray-mbaff.mp4
G10=(-c:v libx264 -profile:v high10 -pix_fmt gray10le)
ff -f lavfi -i testsrc2=size=320x240:rate=25,noise=alls=40:allf=t -t 0.2 "${G10[@]}" -g 1 -qp 1 samples/h264-gray-10bit-intra-qp1.mp4
ff -f lavfi -i "testsrc2=size=320x240:rate=25,fade=in:0:20" -t 1 "${G10[@]}" -bf 3 -refs 3 -x264-params partitions=all:direct=auto:weightp=2 samples/h264-gray-10bit-b.mp4
ff -f lavfi -i "$LM" -t 0.6 "${X[@]}" -pix_fmt gray -bf 2 -refs 2 -x264-params partitions=all samples/h264-gray-lossless.mp4

# ---- H.264 scaling matrices (High profile) ----
# libx264 writes them in the PPS only, so absent lists fall back by rule A (Table 7-2). cqm=jvt sends no lists at all:
# every list is the default one. The custom files give each list its own values (libx264 reads one chroma list per
# intra and inter, so Cr's list is absent and falls back to Cb's); with CABAC and CAVLC, with large weights at a low
# QP for wide products, and without the 8x8 transform, where the PPS has 6 lists instead of 8. (This libx264 fails to
# parse cqm8iy and cqm8py, hence the files.) SPS lists, fall-back rule B, useDefaultScalingMatrixFlag and a Cr list
# of its own never come from libx264; H264ScalingMatrixTests covers them. In 4:4:4 libx264 also sends 8x8 lists for Cb
# (Cr's again fall back to Cb's): 12 lists in the PPS, with CABAC and CAVLC.
cqm=$(mktemp -d)
list() { printf '%s =\n' "$1"; seq -s, "$2" "$3" "$4"; }
{ list INTRA4X4_LUMA 6 3 51; list INTRA4X4_CHROMAU 9 2 39; list INTER4X4_LUMA 12 2 42; list INTER4X4_CHROMAU 30 -1 15
  list INTRA8X8_LUMA 8 2 134; list INTER8X8_LUMA 70 -1 7; } > "$cqm/custom.cfg"
{ list INTRA4X4_LUMA 255 -1 240; list INTRA4X4_CHROMAU 240 1 255; list INTER4X4_LUMA 200 3 245; list INTER4X4_CHROMAU 250 -2 220
  list INTRA8X8_LUMA 255 -2 129; list INTER8X8_LUMA 128 2 254; } > "$cqm/large.cfg"
{ cat "$cqm/custom.cfg"; list INTRA8X8_CHROMA 100 1 163; list INTER8X8_CHROMA 20 3 209; } > "$cqm/custom444.cfg"
S="testsrc2=size=320x240:rate=25,scroll=h=0.01:v=0.005"
ff -f lavfi -i "$S" -t 1 "${H[@]}" -bf 2 -refs 2 -x264-params cqm=jvt samples/h264-cqm-jvt.mp4
ff -f lavfi -i "$S" -t 1 "${H[@]}" -bf 2 -refs 2 -x264-params "cqmfile=$cqm/custom.cfg:partitions=all" samples/h264-cqm-custom.mp4
ff -f lavfi -i "$S" -t 1 "${H[@]}" -bf 2 -refs 2 -x264-params "cqmfile=$cqm/custom.cfg:partitions=all:cabac=0" samples/h264-cqm-custom-cavlc.mp4
ff -f lavfi -i "$S,noise=alls=40:allf=t" -t 0.4 "${H[@]}" -bf 2 -qp 4 -x264-params "cqmfile=$cqm/large.cfg" samples/h264-cqm-large.mp4
ff -f lavfi -i "$S" -t 1 "${H[@]}" -bf 2 -refs 2 -x264-params "cqmfile=$cqm/custom.cfg:8x8dct=0" samples/h264-cqm-no8x8.mp4
ff -f lavfi -i "$S" -t 1 "${F[@]}" -bf 2 -refs 2 -x264-params "cqmfile=$cqm/custom444.cfg:partitions=all" samples/h264-444-cqm.mp4
ff -f lavfi -i "$S" -t 1 "${F[@]}" -bf 2 -refs 2 -x264-params "cqmfile=$cqm/custom444.cfg:partitions=all:cabac=0" samples/h264-444-cqm-cavlc.mp4
rm -rf "$cqm"

# ---- AAC LC ----
# Each aimed at one tool; the conformance test checks the tool really occurs. PNS is off except in the PNS samples.
ff -f lavfi -i "sine=frequency=440:sample_rate=44100:duration=1" -c:a aac -b:a 96k -aac_pns 0 samples/aac-mono-44k.mp4
ff -f lavfi -i "aevalsrc=0.4*sin(2*PI*440*t)+0.1*sin(2*PI*3000*t)|0.4*sin(2*PI*440*t+0.3)+0.08*sin(2*PI*5200*t):s=48000:d=2" -c:a aac -b:a 48k -aac_pns 0 samples/aac-stereo-48k.mp4
# The same AAC in a QuickTime file (-f mov), whose sound description holds the 'esds' in a 'wave' box; named .mp4 so
# the MP4 references and tests take it.
ff -i samples/aac-stereo-48k.mp4 -c copy -f mov samples/aac-quicktime.mp4
# PCM in QuickTime files (PcmDecoder; named .mp4 like the one above), one per sample entry FFmpeg's muxer writes:
# 'raw ' (unsigned 8-bit), 'sowt' and 'twos' (16-bit little- and big-endian, the latter in stereo), and 'in24', 'in32',
# 'fl32' and 'fl64', whose byte order is an 'enda' box in the 'wave' box (1: little-endian), both orders between them.
for spec in u8:raw:1 s16le:sowt:1 s16be:twos:2 s24le:in24:2 s32be:in32:1 f32le:fl32:2 f64be:fl64:1; do
  IFS=: read -r fmt entry channels <<< "$spec"
  ff -f lavfi -i testsrc2=size=160x120:rate=25:d=1 -f lavfi -i "sine=frequency=440:sample_rate=22050:d=1" \
    -c:v mjpeg -q:v 5 -c:a "pcm_$fmt" -ac "$channels" -f mov "samples/mov-pcm-$fmt.mp4"
done
# G.711 (PcmDecoder): A-law and μ-law in QuickTime ('alaw', 'ulaw', a byte a sample), and in .wav files (format tags
# 6 and 7) holding every one of the 256 codes four times over (mono A-law, stereo μ-law), so that FFmpeg's output
# checks each code's value.
for spec in alaw:alaw:1 mulaw:ulaw:2; do
  IFS=: read -r fmt entry channels <<< "$spec"
  ff -f lavfi -i testsrc2=size=160x120:rate=25:d=1 -f lavfi -i "sine=frequency=440:sample_rate=8000:d=1" \
    -c:v mjpeg -q:v 5 -c:a "pcm_$fmt" -ac "$channels" -f mov "samples/mov-pcm-$fmt.mp4"
  codes=$(mktemp)
  python3 -c "import sys; sys.stdout.buffer.write(bytes(range(256)) * 4)" > "$codes"
  ff -f "$fmt" -ar 8000 -ac "$channels" -i "$codes" -c:a copy "samples/wav-$fmt-codes.wav"
  rm "$codes"
done
# PCM in ISO MP4 files (ISO/IEC 23003-5; FFmpeg's mp4 muxer): 'ipcm' and 'fpcm', depth and byte order in a 'pcmC' box.
# FFmpeg 6.1 writes 24-bit samples under a 'pcmC' of 32 bits and reads them back so, 'stsz''s 3 bytes a piece:
# mp4-pcm-s24le holds Mp4Demuxer to that (pieces by 'stsz').
for spec in s16le:1 s16be:2 s24le:1 s32le:1 f32le:2 f32be:1 f64le:1; do
  IFS=: read -r fmt channels <<< "$spec"
  ff -f lavfi -i testsrc2=size=160x120:rate=25:d=1 -f lavfi -i "sine=frequency=440:sample_rate=22050:d=1" \
    -c:v mjpeg -q:v 5 -c:a "pcm_$fmt" -ac "$channels" "samples/mp4-pcm-$fmt.mp4"
done
ff -f lavfi -i "aevalsrc=0.5*sin(2*PI*300*t)*sin(2*PI*2*t)+0.05*sin(2*PI*1700*t):s=8000:d=2" -c:a aac -b:a 16k -aac_pns 0 samples/aac-mono-8k.mp4
ff -f lavfi -i "aevalsrc=0.5*sin(2*PI*600*t+4*sin(2*PI*3*t))|0.3*sin(2*PI*900*t):s=22050:d=2" -c:a aac -b:a 40k -aac_pns 0 samples/aac-stereo-22k.mp4
ff -f lavfi -i "aevalsrc=0.6*sin(2*PI*440*t)*gt(mod(t\,0.1)\,0.05)+0.5*lt(mod(t\,0.25)\,0.0005):s=44100:d=2" -c:a aac -b:a 128k -aac_pns 0 samples/aac-transients.mp4
ff -f lavfi -i "aevalsrc=0.7*(random(0)-0.5)*exp(-60*mod(t\,0.17))+0.2*sin(2*PI*2500*t):s=44100:d=2" -c:a aac -b:a 128k -aac_pns 0 samples/aac-tns.mp4
ff -f lavfi -i "aevalsrc=0.3*sin(2*PI*220*t)|0.3*sin(2*PI*330*t)|0.3*sin(2*PI*440*t)|0.3*sin(2*PI*55*t)|0.3*sin(2*PI*660*t)|0.3*sin(2*PI*880*t):s=48000:d=1:c=5.1" -c:a aac -b:a 256k -aac_pns 0 samples/aac-5.1.mp4
# Eight channels: FFmpeg writes 7.1 as channel configuration 7, and 7.1(wide) with a program config element
eight="0.2*sin(2*PI*147*t)|0.2*sin(2*PI*257*t)|0.2*sin(2*PI*367*t)|0.2*sin(2*PI*477*t)|0.2*sin(2*PI*587*t)|0.2*sin(2*PI*697*t)|0.2*sin(2*PI*807*t)|0.2*sin(2*PI*917*t)"
ff -f lavfi -i "aevalsrc=$eight:s=48000:d=1:c=7.1" -c:a aac -b:a 320k -aac_pns 0 samples/aac-7.1.mp4
ff -f lavfi -i "aevalsrc=$eight:s=48000:d=1:c=7.1(wide)" -c:a aac -b:a 320k -aac_pns 0 samples/aac-pce-8ch.mp4
# A program config element with two front pairs (6.0(front): FL FR FLC FRC SL SR), the inner listed first: FFmpeg
# outputs them in WAVE order, outer pair first, not as listed (the only one of its encoder's layouts it reorders).
ff -f lavfi -i "aevalsrc=0.2*sin(2*PI*147*t)|0.2*sin(2*PI*257*t)|0.2*sin(2*PI*367*t)|0.2*sin(2*PI*477*t)|0.2*sin(2*PI*587*t)|0.2*sin(2*PI*697*t):s=48000:d=1:c=6.0(front)" -c:a aac -b:a 256k -aac_pns 0 -aac_pce 1 samples/aac-pce-front.mp4
ff -f lavfi -i "anoisesrc=color=pink:amplitude=0.3:sample_rate=44100:duration=2:seed=1,highpass=f=4000" -c:a aac -b:a 48k samples/aac-pns.mp4
ff -f lavfi -i "anoisesrc=color=pink:amplitude=0.3:sample_rate=44100:duration=2:seed=1,highpass=f=4000[a];anoisesrc=color=pink:amplitude=0.3:sample_rate=44100:duration=2:seed=2,highpass=f=4000[b];[a][b]amerge=inputs=2" -c:a aac -b:a 64k samples/aac-pns-stereo.mp4
ff -f lavfi -i "testsrc2=size=320x240:rate=25,scroll=h=0.01" -f lavfi -i "sine=frequency=330:sample_rate=48000:duration=1" -t 1 -c:v libx264 -profile:v baseline -pix_fmt yuv420p -refs 2 -c:a aac -ac 2 -aac_pns 0 samples/h264-with-audio.mp4
# MP3 audio, demuxed and not decoded (CodecIds.Mp3, MediaPlayer.SkippedAudioCodec): MP4's mp4a with object type 0x6B,
# and QuickTime's '.mp3' sample entry (FFmpeg's MOV muxer, as in Tears of Steel), named .mp4 for the packet references.
for f in mp4:h264-mp3.mp4 mov:h264-mp3-mov.mp4; do
  ff -f lavfi -i testsrc2=size=160x120:rate=25 -f lavfi -i sine=frequency=440:sample_rate=44100 -t 1 -c:v libx264 \
    -c:a libmp3lame -b:a 64k -f "${f%%:*}" "samples/${f##*:}"
done
# MP3 decoded (Mp3Decoder), each sample for a tool, which Mp3ConformanceTests checks it uses (the decoder's statistics).
# Tones (one sine a channel and a high one), pink noise and clicks (short blocks at each onset); LAME unless named.
mp3tones="aevalsrc=0.3*sin(2*PI*440*t)+0.2*sin(2*PI*3300*t)|0.3*sin(2*PI*550*t)+0.1*sin(2*PI*7000*t):d=1"
mp3clicks="aevalsrc=0.6*sin(2*PI*1000*t)*lt(mod(t\,0.25)\,0.004)+0.05*sin(2*PI*300*t)|0.5*sin(2*PI*1500*t)*lt(mod(t+0.1\,0.25)\,0.004)+0.05*sin(2*PI*200*t):d=1"
mp3noise="anoisesrc=color=pink:amplitude=0.4:duration=1:seed=3"
# Mid/side stereo (LAME takes it for noise, not for the tones) and the bit reservoir (VBR).
ff -f lavfi -i "$mp3noise:sample_rate=44100" -ac 2 -c:a libmp3lame -q:a 2 samples/mp3-joint.mp4
# 320 kbit/s at 48 kHz: the big-value tables with the most linbits.
ff -f lavfi -i "$mp3noise:sample_rate=48000" -ac 2 -c:a libmp3lame -b:a 320k samples/mp3-320k.mp4
# Left/right stereo (joint stereo off), and count1 table B.
ff -f lavfi -i "$mp3tones:s=44100" -c:a libmp3lame -b:a 128k -joint_stereo 0 samples/mp3-stereo.mp4
# Mono; 32 kHz, MPEG-1's third rate.
ff -f lavfi -i "$mp3noise:sample_rate=44100" -ac 1 -c:a libmp3lame -b:a 96k samples/mp3-mono.mp4
ff -f lavfi -i "$mp3tones:s=32000" -c:a libmp3lame -b:a 64k samples/mp3-32k.mp4
# Short, start and stop blocks.
ff -f lavfi -i "$mp3clicks:s=44100" -c:a libmp3lame -b:a 128k samples/mp3-transient.mp4
# MPEG-2's rates (one granule a frame, its own scalefactors), with short blocks at 22.05 kHz.
ff -f lavfi -i "$mp3clicks:s=22050" -c:a libmp3lame -b:a 64k samples/mp3-22k-transient.mp4
ff -f lavfi -i "$mp3tones:s=24000" -c:a libmp3lame -b:a 64k samples/mp3-24k.mp4
ff -f lavfi -i "$mp3tones:s=16000" -c:a libmp3lame -b:a 48k samples/mp3-16k.mp4
# MPEG-2.5's rates, in Matroska (FFmpeg's MP4 muxer refuses them), with short blocks at 8 kHz, whose big values' region
# 1 starts at line 72.
ff -f lavfi -i "$mp3clicks:s=8000" -c:a libmp3lame -b:a 24k samples/mkv-mp3-8k-transient.mkv
ff -f lavfi -i "$mp3tones:s=11025" -c:a libmp3lame -b:a 32k samples/mkv-mp3-11k.mkv
ff -f lavfi -i "$mp3tones:s=12000" -c:a libmp3lame -b:a 32k samples/mkv-mp3-12k.mkv
# A second encoder (shine, fixed point): its count1 quadruples read past the granule's end, which FFmpeg drops.
ff -f lavfi -i "$mp3tones:s=44100" -c:a libshine -b:a 128k samples/mp3-shine.mp4
# A stream cut out of a longer one (from 0.5 s, packets copied): its first frames' main data starts before the file
# does, and their granules come out silent, as FFmpeg's.
ff -ss 0.5 -i samples/mp3-joint.mp4 -c copy samples/mp3-cut.mp4
# Raw MP3 files (Mp3Demuxer), gapless by their LAME tag as FFmpeg plays them: LAME's Info tag (CBR); a Xing tag (VBR)
# behind an ID3v2 title and before an ID3v1 tag; no tag (-write_xing 0: nothing trimmed); 22.05 kHz, whose 576-sample
# frames the 1105 samples to skip run across.
ff -f lavfi -i "$mp3tones:s=44100" -c:a libmp3lame -b:a 128k samples/mp3-raw-cbr.mp3
ff -f lavfi -i "$mp3noise:sample_rate=44100" -ac 2 -c:a libmp3lame -q:a 2 -metadata title=ManagedCodecs -write_id3v1 1 samples/mp3-raw-vbr.mp3
ff -f lavfi -i "$mp3tones:s=44100" -c:a libmp3lame -b:a 128k -write_xing 0 samples/mp3-raw-noxing.mp3
ff -f lavfi -i "$mp3tones:s=22050" -c:a libmp3lame -b:a 64k samples/mp3-raw-22k.mp3
# The 22.05 kHz file remuxed into MP4 (object type 0x69): FFmpeg's muxer copies the demuxer's 1105-sample start into
# the edit list, whose end, rounded up in the movie's timescale, runs 2 samples past the media; FFmpeg lets the last
# packet's duration run to it, as an edit from a later media time may (Containers CLAUDE.md).
ff -i samples/mp3-raw-22k.mp3 -c copy samples/mp3-raw-22k-remux.mp4
# Opus, CELT only (OpusDecoder, slice 1 of docs/decisions/2026-11-29-opus-decoder.md), each for what it isolates;
# OpusConformanceTests checks that each reaches its tool (the decoder's statistics). libopus with -application
# lowdelay codes every frame in CELT; FFmpeg's own encoder (-strict -2) is CELT only, a second encoder.
opustones="aevalsrc=0.3*sin(2*PI*440*t)+0.2*sin(2*PI*3300*t)|0.3*sin(2*PI*550*t)+0.1*sin(2*PI*9000*t):d=1:s=48000"
opusnoise="anoisesrc=color=pink:amplitude=0.3:duration=1:seed=5:sample_rate=48000"
opusclicks="aevalsrc=0.7*sin(2*PI*1000*t)*lt(mod(t\,0.2)\,0.003)+0.05*sin(2*PI*300*t)|0.6*sin(2*PI*1700*t)*lt(mod(t+0.07\,0.2)\,0.003):d=1:s=48000"
celt() { ff -f lavfi -i "$1" "${@:3}" -c:a libopus -application lowdelay "samples/$2"; }
# Stereo, 20 ms frames, fullband (LM 3, 21 bands), mid-side and intensity stereo as the encoder chooses.
celt "$opusnoise" opus-celt-stereo.webm -ac 2 -b:a 96k
# Mono.
celt "$opustones" opus-celt-mono.webm -ac 1 -b:a 48k
# The four frame sizes CELT has: 10, 5 and 2.5 ms (LM 2, 1, 0) beside the 20 ms above.
for ms in 10 5 2.5; do celt "$opustones" "opus-celt-${ms/./_}ms.webm" -ac 2 -b:a 96k -frame_duration "$ms"; done
# Packets of several frames: 40 and 60 ms, two and three 20 ms frames a packet (codes 1 to 3).
for ms in 40 60; do celt "$opusnoise" "opus-celt-${ms}ms.webm" -ac 2 -b:a 64k -frame_duration "$ms"; done
# CELT's narrower bandwidths: narrowband (13 bands), wideband (17), super-wideband (19).
for spec in 4000:nb 8000:wb 12000:swb; do celt "$opusnoise" "opus-celt-${spec##*:}.webm" -ac 2 -b:a 48k -cutoff "${spec%%:*}"; done
# Transients: short blocks, time-frequency changes and anti-collapse.
celt "$opusclicks" opus-celt-transient.webm -ac 2 -b:a 64k
# A low rate: intensity stereo over most bands, folding, bands left without pulses.
celt "$opusnoise" opus-celt-24k.webm -ac 2 -b:a 24k
# A high rate: large pulse counts, split bands (PVQ above the codebook sizes).
celt "$opusnoise" opus-celt-256k.webm -ac 2 -b:a 256k
# Constant bitrate: every packet the same size (libopus fills each frame's bytes; packet padding comes from the test
# vectors: OpusVectorTests).
celt "$opustones" opus-celt-cbr.webm -ac 2 -b:a 64k -vbr off
# A tone, then digital silence to the end: frames with the silence flag (3-byte packets: libopus sets it for frames of
# zeros only), after the energy falls.
ff -f lavfi -i "aevalsrc=0.4*sin(2*PI*660*t)*lt(t\,0.3):d=1:s=48000" -ac 2 -c:a libopus -application lowdelay -b:a 64k \
  samples/opus-celt-silence.webm
# In MP4 (the Opus sample entry and its dOps box, the pre-skip in an edit list).
celt "$opusnoise" opus-celt.mp4 -ac 2 -b:a 96k
# FFmpeg's own encoder, stereo and mono, in Matroska and MP4.
ff -f lavfi -i "$opusnoise" -ac 2 -c:a opus -strict -2 -b:a 96k samples/opus-ffmpeg-stereo.mkv
ff -f lavfi -i "$opustones" -ac 1 -c:a opus -strict -2 -b:a 48k samples/opus-ffmpeg-mono.mp4
# Opus's SILK mode (slice 2): libopus with -application voip at speech rates, a voiced signal (harmonics of a gliding
# pitch, gated: voiced, unvoiced and inactive frames). -cutoff picks the bandwidth, so the internal rate.
opusspeech="aevalsrc=(0.3*sin(2*PI*(140+20*sin(2*PI*3*t))*t)+0.2*sin(2*PI*2*(140+20*sin(2*PI*3*t))*t)+0.1*sin(2*PI*3*(140+20*sin(2*PI*3*t))*t))*gt(sin(2*PI*1.5*t)\,-0.3)|(0.25*sin(2*PI*(180+30*sin(2*PI*2*t))*t)+0.15*sin(2*PI*3*(180+30*sin(2*PI*2*t))*t))*gt(sin(2*PI*1.1*t)\,-0.2):d=2:s=48000"
silk() { ff -f lavfi -i "$opusspeech" "${@:2}" -c:a libopus -application voip "samples/$1"; }
# Narrowband and mediumband (8 and 12 kHz, LPC order 10), mono: libopus codes a stereo input in mono at these rates.
silk opus-silk-nb.webm -ac 2 -b:a 12k -cutoff 4000
silk opus-silk-mb.webm -ac 2 -b:a 12k -cutoff 6000
# Wideband stereo (16 kHz, order 16): mid-side prediction, mid-only frames where the side is silent.
silk opus-silk-wb-stereo.webm -ac 2 -b:a 20k -cutoff 8000
# 10 ms frames (two subframes), and 40 and 60 ms packets (two and three SILK frames in one range-coded frame).
for ms in 10 40 60; do silk "opus-silk-${ms}ms.webm" -ac 1 -b:a 12k -cutoff 8000 -frame_duration "$ms"; done
# In-band FEC: LBRR frames in each packet (read past without loss).
silk opus-silk-fec.webm -ac 1 -b:a 24k -cutoff 8000 -fec 1 -packet_loss 20
# SILK, then CELT as the rate allows: a switch with a redundant CELT frame (RFC 6716 4.5.1).
silk opus-silk-to-celt.webm -ac 2 -b:a 28k -cutoff 8000
# Hybrid (slice 3): SILK below 8 kHz and CELT above, the first 20 or so packets, then CELT as libopus judges the signal
# music (a switch from hybrid). Fullband stereo, super-wideband mono, and 10 ms frames.
hybrid() { ff -f lavfi -i "$opusspeech" "${@:2}" -c:a libopus -application voip "samples/$1"; }
hybrid opus-hybrid-fb.webm -ac 2 -b:a 24k
hybrid opus-hybrid-swb.webm -ac 1 -b:a 24k -cutoff 12000
hybrid opus-hybrid-10ms.webm -ac 2 -b:a 32k -frame_duration 10
# Ogg Opus files (.opus, RFC 7845; slice 5), libopus's: stereo and mono; 5.1 and 7.1 (channel mapping family 1: several
# Opus streams a packet, the first ones self-delimited; each channel its own tone, to tell them apart); and 120 ms
# packets (code 3, six frames). OggDemuxerTests compares their packets with FFmpeg's (.packets.csv: times, sizes,
# hashes, the pre-skip and the end's trim).
opussix="aevalsrc=0.3*sin(2*PI*300*t)|0.3*sin(2*PI*500*t)|0.3*sin(2*PI*700*t)|0.2*sin(2*PI*90*t)|0.3*sin(2*PI*1100*t)|0.3*sin(2*PI*1300*t):d=1:s=48000"
opuseight="aevalsrc=0.3*sin(2*PI*300*t)|0.3*sin(2*PI*500*t)|0.3*sin(2*PI*700*t)|0.2*sin(2*PI*90*t)|0.3*sin(2*PI*1100*t)|0.3*sin(2*PI*1300*t)|0.3*sin(2*PI*1700*t)|0.3*sin(2*PI*1900*t):d=1:s=48000"
ff -f lavfi -i "$opusnoise" -ac 2 -c:a libopus -b:a 64k samples/opus-ogg-stereo.opus
ff -f lavfi -i "$opustones" -ac 1 -c:a libopus -b:a 32k samples/opus-ogg-mono.opus
ff -f lavfi -i "$opussix" -af "channelmap=channel_layout=5.1" -c:a libopus -b:a 192k samples/opus-ogg-5_1.opus
ff -f lavfi -i "$opuseight" -af "channelmap=channel_layout=7.1" -c:a libopus -b:a 256k samples/opus-ogg-7_1.opus
ff -f lavfi -i "$opusnoise" -ac 2 -c:a libopus -b:a 64k -frame_duration 120 samples/opus-ogg-120ms.opus
# The 5.1 stream remuxed into Matroska (its CodecPrivate the OpusHead with the mapping table) and MP4 ('dOps', its
# fields big-endian), for the decoder's mapping from either.
ff -i samples/opus-ogg-5_1.opus -c copy samples/opus-mkv-5_1.mkv
ff -i samples/opus-ogg-5_1.opus -c copy samples/opus-mp4-5_1.mp4
# Ambisonics (RFC 8486), channel mapping family 2: the ambisonic channels coded as family 1's are, in ACN order, each its
# own tone. First order (4 channels, one stream each), first order with the two non-diegetic (head-locked) channels (6:
# a coupled stream for those two), and third order (16, more than a speaker layout has). Their references come from
# libopus itself (below, at the end): FFmpeg's libopus decoding reorders 3 to 8 channels as Vorbis's speakers whatever
# the family, which an ambisonic stream's ACN order isn't. Family 3 (projection) is in samples/opus-ambisonics/.
ambisonic() { python3 -c "print('|'.join('0.15*sin(2*PI*%d*t)' % (200 + 130 * i) for i in range($1)))"; }
ff -f lavfi -i "aevalsrc=$(ambisonic 4):d=0.5:s=48000" -c:a libopus -mapping_family 2 -b:a 128k samples/opus-ambi-1.opus
ff -f lavfi -i "aevalsrc=$(ambisonic 6):d=0.5:s=48000" -c:a libopus -mapping_family 2 -b:a 160k samples/opus-ambi-1-stereo.opus
ff -f lavfi -i "aevalsrc=$(ambisonic 16):d=0.5:s=48000" -c:a libopus -mapping_family 2 -b:a 384k samples/opus-ambi-3.opus
# RFC 8251's test vectors and RFC 6716's opus_compare, in samples/opus/ (downloaded once).
tools/opus-vectors.sh
# Intensity stereo and mixed blocks, which neither encoder writes: LAME's MPEG-1 joint stereo (gated tones and clicks,
# for short blocks), as raw frames without a tag, rewritten by tools/mp3-rewrite.py, in Matroska. Intensity stereo in
# every frame (the bands above the right channel's last value, long and short blocks), with noise in the left channel
# so that the last band holds values where the band below it is coded (band 21 takes band 20's position in MPEG-1, as
# FFmpeg's); mixed_block_flag on whole switches to short blocks (start, short and stop blocks, where the short blocks'
# first scalefactors have no bits: without the noise, which leaves none).
mp3gated='0.4*sin(2*PI*440*t)*gt(mod(t\,0.3)\,0.15)+0.4*lt(mod(t\,0.25)\,0.002)*(random(0)-0.5)'
mp3tmp=$(mktemp -d)
for tool in intensity:'+0.05*(random(1)-0.5)' mixed:; do
  ff -f lavfi -i "aevalsrc=$mp3gated+0.1*sin(2*PI*3000*t)${tool#*:}|$mp3gated+0.1*sin(2*PI*3000*t+0.2):s=44100:d=2" \
    -c:a libmp3lame -b:a 128k -write_xing 0 -id3v2_version 0 -f mp3 "$mp3tmp/joint.mp3"
  python3 -I tools/mp3-rewrite.py "$mp3tmp/joint.mp3" "$mp3tmp/${tool%%:*}.mp3" "${tool%%:*}" > /dev/null
  ff -i "$mp3tmp/${tool%%:*}.mp3" -c copy "samples/mkv-mp3-${tool%%:*}.mkv"
done
rm -r "$mp3tmp"
# Raw AAC in ADTS frames (the ADTS demuxer): stereo at 44.1 kHz, and 5.1 behind an ID3v2 tag (which the demuxer skips).
ff -f lavfi -i "aevalsrc=0.4*sin(2*PI*440*t)|0.3*sin(2*PI*660*t):s=44100:d=1" -c:a aac -b:a 96k -aac_pns 0 -f adts samples/aac-adts.aac
# Pulse data, which no encoder at hand writes (FFmpeg's never does): a stream written by its syntax, every frame one
# mono element of codebook 1 with one to four pulses, some on zero values (tools/make-aac-pulse.py).
python3 -I tools/make-aac-pulse.py samples/aac-pulse.aac
# The same, its encoder name (in the first frame's fill element) rewritten to read as FAAC's, where FFmpeg's decoder
# looks for it: it then skips FAAC's encoder delay, 1024 samples, which FAAC signals nowhere else (Sintel's trailer).
cp samples/aac-adts.aac samples/aac-faac-delay.aac && python3 -I tools/aac-encoder-name.py samples/aac-faac-delay.aac > /dev/null
ff -f lavfi -i "aevalsrc=0.3*sin(2*PI*220*t)|0.3*sin(2*PI*330*t)|0.3*sin(2*PI*440*t)|0.3*sin(2*PI*55*t)|0.3*sin(2*PI*660*t)|0.3*sin(2*PI*880*t):s=48000:d=1:c=5.1" -c:a aac -b:a 256k -aac_pns 0 -f adts -write_id3v2 1 -metadata title=ManagedCodecs samples/aac-adts-5.1-id3.aac
# Channel configuration 0 in ADTS: the 5.1 channels in a program config element, which FFmpeg writes at the start of the
# first frame only.
ff -f lavfi -i "aevalsrc=0.3*sin(2*PI*220*t)|0.3*sin(2*PI*330*t)|0.3*sin(2*PI*440*t)|0.3*sin(2*PI*55*t)|0.3*sin(2*PI*660*t)|0.3*sin(2*PI*880*t):s=48000:d=1:c=5.1" -c:a aac -b:a 256k -aac_pns 0 -aac_pce 1 -f adts samples/aac-adts-pce.aac
# The same remuxed (FFmpeg's ADTS-to-MP4 filter copies the element into the AudioSpecificConfig, its comment, FFmpeg's
# name, after the realigned bits): the config the ADTS demuxer builds must equal it.
ff -i samples/aac-adts-pce.aac -c copy samples/aac-adts-pce-remux.mp4
# More than two channels downmixed to stereo as FFmpeg's -ac 2 does (the players, docs/decisions/2026-11-17-more-than-two-
# channels.md), a tone of its own on each channel so a wrong weight shows: AAC channel configurations 3 (3.0), 4 (4.0,
# a back centre) and 7 (7.1), and quad, which FFmpeg's encoder writes as a program config element (a front and a back
# pair). In WAV, WAVEFORMATEXTENSIBLE's mask names the layout: quad (not FFmpeg's default for four channels, 4.0) and
# 7.1. Matroska names none: four and eight channels of PCM are FFmpeg's default layouts for the count (4.0, 7.1).
tones() { python3 -c "import sys; print('|'.join(f'0.2*sin(2*PI*{110 * (i + 1)}*t)' for i in range(int(sys.argv[1]))))" "$1"; }
for spec in 3.0:3:aac-3.0.aac 4.0:4:aac-4.0.aac 7.1:8:aac-adts-7.1.aac quad:4:aac-quad-pce.aac; do
  IFS=: read -r layout channels name <<< "$spec"
  ff -f lavfi -i "aevalsrc=$(tones "$channels"):s=48000:d=1:c=$layout" -c:a aac -b:a 256k -aac_pns 0 -f adts "samples/$name"
done
# The same 3.0 in MP4, whose edit list leaves out the priming packet, which the players decode for its overlap and drop
# (3.0 is not the default for three channels, 2.1).
ff -f lavfi -i "aevalsrc=$(tones 3):s=48000:d=1:c=3.0" -c:a aac -b:a 256k -aac_pns 0 samples/aac-mp4-3.0.mp4
for spec in quad:4:wav-pcm-quad.wav 7.1:8:wav-pcm-7.1.wav; do
  IFS=: read -r layout channels name <<< "$spec"
  ff -f lavfi -i "aevalsrc=$(tones "$channels"):s=48000:d=1:c=$layout" -c:a pcm_f32le "samples/$name"
done
for channels in 4 8; do
  ff -f lavfi -i "aevalsrc=$(tones "$channels"):s=48000:d=1" -c:a pcm_f32le "samples/mkv-pcm-${channels}ch.mkv"
done
# An edit list that trims more than FFmpeg's muxer writes (it only cuts the 1024 samples of priming): media time 2500,
# so two whole packets and part of a third come before the start, and 335 ms, which ends mid-packet and leaves whole
# packets after the end (335 ms is 14773.5 samples, so the end also shows how the movie timescale is rounded).
ff -f lavfi -i "sine=frequency=440:sample_rate=44100:duration=1" -c:a aac -b:a 96k -aac_pns 0 samples/aac-edit-trim.mp4
python3 -I - samples/aac-edit-trim.mp4 <<'PY'
import struct, sys
data = bytearray(open(sys.argv[1], 'rb').read())
at = data.find(b'elst')
assert at > 0 and data[at + 4] == 0 and struct.unpack_from('>I', data, at + 8)[0] == 1  # version 0, one entry
struct.pack_into('>Ii', data, at + 12, 335, 2500)  # segment_duration (movie timescale 1000), media_time
open(sys.argv[1], 'wb').write(data)
PY

# Edit lists of several edits, which FFmpeg's muxer never writes (tools/mp4-edit-list.py rewrites them; durations in
# the movie timescale, 1000, media times in the track's). Audio: a second edit from 1.5 s, inside a packet (FFmpeg starts
# it at the next packet, after a second of packets decoded and not shown); and an empty edit between two, which FFmpeg
# reads as media time -1 (it plays the media's start again). Video, B frames and a keyframe every 12 frames: a second
# edit starting and ending inside a GOP (decoded from the keyframe before, and on to the second keyframe after its end),
# and a single edit that ends a second before the track. Both tracks of a file at once.
ff -f lavfi -i "aevalsrc=0.4*sin(2*PI*440*t)+0.1*sin(2*PI*3000*t)|0.4*sin(2*PI*440*t+0.3):s=48000:d=2" -c:a aac -b:a 48k -aac_pns 0 samples/aac-edits.mp4
cp samples/aac-edits.mp4 samples/aac-edits-empty.mp4
python3 -I tools/mp4-edit-list.py samples/aac-edits.mp4 0 510:1024,310:72000
python3 -I tools/mp4-edit-list.py samples/aac-edits-empty.mp4 0 500:1024,200:-1,300:72704
ff -f lavfi -i testsrc2=size=320x240:rate=25 -t 2 -c:v libx264 -bf 2 -g 12 samples/h264-edits.mp4
cp samples/h264-edits.mp4 samples/h264-edit-end.mp4
for e in zero gap empty-zero; do cp samples/h264-edits.mp4 samples/h264-edit-$e.mp4; done
python3 -I tools/mp4-edit-list.py samples/h264-edits.mp4 0 200:1024,240:9216
python3 -I tools/mp4-edit-list.py samples/h264-edit-end.mp4 0 1000:1024
# Edits whose shown frames start after the edit's start, which FFmpeg's muxer never writes (it sets media time to the first
# composition offset): FFmpeg then moves every timestamp of the track back so that the smallest pts of a frame shown
# (discarded ones don't count), less any empty edits, is 0 (mov_fix_index). Media time 0 with the first pts at 1024;
# 1280, past the first frame (discarded), the next shown at 1536; and an empty edit before a media time of 0.
python3 -I tools/mp4-edit-list.py samples/h264-edit-zero.mp4 0 2000:0
python3 -I tools/mp4-edit-list.py samples/h264-edit-gap.mp4 0 1500:1280
python3 -I tools/mp4-edit-list.py samples/h264-edit-empty-zero.mp4 0 200:-1,2000:0
ff -f lavfi -i "testsrc2=size=320x240:rate=25" -f lavfi -i "sine=frequency=330:sample_rate=48000:duration=2" -t 2 -c:v libx264 -bf 2 -g 12 -c:a aac -ac 2 -aac_pns 0 samples/h264-audio-edits.mp4
python3 -I tools/mp4-edit-list.py samples/h264-audio-edits.mp4 0 400:1024,400:15360
python3 -I tools/mp4-edit-list.py samples/h264-audio-edits.mp4 1 400:1024,400:48500
# The container's picture size smaller than the stream's (an Apple-encoded film stores 640x359 for 640x360), which
# FFmpeg's decoder takes as more cropping (init_dimensions): 317x233 from 320x240 (odd, so chroma rounds up), and in
# 4:2:2 at 10 bits; not taken where it rounds up to another multiple of 16 (320x224), nor where the SPS crops the top.
ff -f lavfi -i "testsrc2=size=320x240:rate=25,scroll=v=0.02" -t 1 "${H[@]}" -bf 2 samples/h264-container-crop.mp4
python3 -I tools/mp4-video-size.py samples/h264-container-crop.mp4 317 233
ff -f lavfi -i "testsrc2=size=320x240:rate=25,scroll=v=0.02" -t 1 -c:v libx264 -profile:v high422 -pix_fmt yuv422p10le -bf 2 samples/h264-container-crop-422-10bit.mp4
python3 -I tools/mp4-video-size.py samples/h264-container-crop-422-10bit.mp4 319 239
ff -f lavfi -i "testsrc2=size=320x240:rate=25,scroll=v=0.02" -t 1 "${H[@]}" -bf 2 samples/h264-container-crop-misaligned.mp4
python3 -I tools/mp4-video-size.py samples/h264-container-crop-misaligned.mp4 320 224
ff -f lavfi -i "testsrc2=size=320x240:rate=25,scroll=v=0.02" -t 1 "${H[@]}" -bf 2 -bsf:v h264_metadata=crop_top=2 samples/h264-container-crop-sps-top.mp4
python3 -I tools/mp4-video-size.py samples/h264-container-crop-sps-top.mp4 320 237

# ---- H.264 from OpenH264 ----
# Committed in samples/openh264/ (CI has no OpenH264): long-term references and the list modification and memory
# management operations that come with them, POC type 2, non-reference P frames, slices by size, changing and repeated
# parameter sets, and an SVC stream's base layer. tools/make-openh264-samples.sh says how each was made.
cp samples/openh264/*.mp4 samples/

# ---- H.264 from JM ----
# Committed in samples/jm/ (CI has no JM): field pictures (PAFF), alone and mixed with frame pictures.
# tools/make-jm-samples.sh says how each was made.
cp samples/jm/*.mp4 samples/

# ---- HE-AAC from the FDK AAC encoder ----
# Committed in samples/heaac/ (CI has no fdk-aac with SBR): spectral band replication, signalled in the config and only
# by its data (ADTS), mono to 5.1, coupled pairs, and parametric stereo; and an AAC LC stream with a program config
# element as the spec lists one. tools/make-heaac-samples.sh says how each was
# made.
cp samples/heaac/* samples/
# HE-AAC remuxed by FFmpeg, whose muxer writes the encoder delay as an edit list in the SBR rate's timescale (the FDK
# front end writes an iTunSMPB tag instead): the edit's samples are the decoder's output samples, not the core's.
ff -i samples/heaac-stereo-44k.mp4 -c copy samples/heaac-edit.mp4
# The FDK encoder's 5.1 in a program config element, as the spec lists it, remuxed: FFmpeg's ADTS-to-MP4 filter copies
# the element into the AudioSpecificConfig.
ff -i samples/aac-fdk-pce.aac -c copy samples/aac-fdk-pce-remux.mp4

# ---- Matroska and WebM for the demuxer ----
# FFmpeg's muxer writes SimpleBlocks only, never lacing, and gives AAC no DefaultDuration (its durations then run to the
# next block); tools/mkv-rewrite.py rewrites its files into the rest.
# H.264 with B-frames (no decode times in Matroska) and AAC, whose CodecDelay moves the audio's timestamps back; Cues.
ff -f lavfi -i testsrc2=size=160x120:rate=25 -f lavfi -i sine=frequency=440:sample_rate=48000 -t 2 -c:v libx264 -bf 3 \
  -g 12 -c:a aac -b:a 64k samples/mkv-h264-aac.mkv
# Several sound tracks (as mp4-audio-tracks): mkv-audio-tracks has a stereo track marked default (eng, "Main") before a
# 5.1 one (swe, "Commentary"), so the first is played though it has fewer channels; mkv-audio-nodefault marks neither,
# so the one with more channels, the second, is played.
ff "${tracks_src[@]}" -t 0.5 -map 0 -map 1 -map 2 -c:v libx264 -c:a aac -ac:a:0 2 -ac:a:1 6 \
  -metadata:s:a:0 language=eng -metadata:s:a:0 title=Main -metadata:s:a:1 language=swe -metadata:s:a:1 title=Commentary \
  -disposition:a:0 default -disposition:a:1 0 samples/mkv-audio-tracks.mkv
ff "${tracks_src[@]}" -t 0.5 -map 0 -map 1 -map 2 -c:v libx264 -c:a aac -ac:a:0 2 -ac:a:1 6 -disposition:a:0 0 \
  -disposition:a:1 0 samples/mkv-audio-nodefault.mkv
# Written as live: no Cues and no Duration.
ff -f lavfi -i testsrc2=size=160x120:rate=25 -f lavfi -i sine=frequency=440:sample_rate=48000 -t 1 -c:v libx264 -bf 2 \
  -g 12 -c:a aac -b:a 64k -live 1 samples/mkv-h264-live.mkv
# WebM: VP9 and Opus, codecs kept by their Codec IDs (V_VP9, A_OPUS); Opus's CodecDelay is 6.5 ms.
ff -f lavfi -i testsrc2=size=160x120:rate=25 -f lavfi -i sine=frequency=440:sample_rate=48000 -t 1 -c:v libvpx-vp9 -g 10 \
  -deadline realtime -c:a libopus samples/webm-vp9-opus.webm
# MP3 (A_MPEG/L3, CodecIds.Mp3), demuxed and not decoded.
ff -f lavfi -i testsrc2=size=160x120:rate=25 -f lavfi -i sine=frequency=440:sample_rate=44100 -t 1 -c:v libx264 \
  -c:a libmp3lame -b:a 64k samples/mkv-h264-mp3.mkv
# Opus beside H.264 (A_OPUS), which MediaPlayer plays.
ff -f lavfi -i testsrc2=size=160x120:rate=25 -f lavfi -i sine=frequency=440:sample_rate=48000 -t 1 -c:v libx264 \
  -c:a libopus samples/mkv-h264-opus.mkv
# AC-3 beside H.264 (A_AC3): audio the playback doesn't decode, which MediaPlayer.SkippedAudioCodec names. (Not FLAC:
# FFmpeg cuts its CodecPrivate down to the STREAMINFO block, which MatroskaConformanceTests would then compare.)
ff -f lavfi -i testsrc2=size=160x120:rate=25 -f lavfi -i sine=frequency=440:sample_rate=48000 -t 1 -c:v libx264 \
  -c:a ac3 samples/mkv-h264-ac3.mkv
# MJPEG (V_MJPEG) with a sample aspect ratio of 4:3, written as DisplayWidth and DisplayHeight, and the BT.709 colour
# description in a Colour element.
ff -f lavfi -i testsrc2=size=160x120:rate=25,setsar=4/3 -t 0.4 -c:v mjpeg -pix_fmt yuvj420p -q:v 5 -color_primaries bt709 \
  -color_trc bt709 -colorspace bt709 samples/mkv-mjpeg-sar.mkv
# Lacing (Xiph and EBML) of the AAC frames, and the video in BlockGroups (BlockDuration, ReferenceBlock); fixed-size
# lacing needs frames of one size: PCM, in clusters of unknown size, as a live stream writes them.
python3 tools/mkv-rewrite.py samples/mkv-h264-aac.mkv samples/mkv-lace-xiph.mkv --lace xiph --block-groups
python3 tools/mkv-rewrite.py samples/mkv-h264-aac.mkv samples/mkv-lace-ebml.mkv --lace ebml --block-groups
pcm=$(mktemp --suffix=.mkv)
ff -f lavfi -i testsrc2=size=160x120:rate=25 -f lavfi -i sine=frequency=440:sample_rate=44100 -t 1 -c:v libx264 -bf 2 \
  -g 12 -c:a pcm_s16le "$pcm"
python3 tools/mkv-rewrite.py "$pcm" samples/mkv-lace-fixed.mkv --lace fixed --unknown-size
rm "$pcm"
# PCM's other Codec IDs by BitDepth (PcmDecoder; 16-bit little-endian is mkv-lace-fixed above): A_PCM/INT/LIT at 8 bits
# (unsigned), 24 and 32; A_PCM/INT/BIG at 16 and 32 (in stereo); A_PCM/FLOAT/IEEE at 32 and 64 (FFmpeg's muxer writes no
# big-endian float).
for spec in u8:1 s24le:2 s32le:1 s16be:2 s32be:2 f32le:1 f64le:2; do
  IFS=: read -r fmt channels <<< "$spec"
  ff -f lavfi -i testsrc2=size=160x120:rate=25:d=1 -f lavfi -i "sine=frequency=440:sample_rate=32000:d=1" \
    -c:v mjpeg -q:v 5 -c:a "pcm_$fmt" -ac "$channels" "samples/mkv-pcm-$fmt.mkv"
done
# The video's frames and CodecPrivate compressed with zlib (ContentCompAlgo 0), as mkvmerge's --compression writes them.
python3 tools/mkv-rewrite.py samples/mkv-h264-aac.mkv samples/mkv-zlib.mkv --zlib
# AAC whose last block has a DiscardPadding of 10 ms (480 samples at 48 kHz), which FFmpeg's decoder drops from its end.
python3 tools/mkv-rewrite.py samples/mkv-h264-aac.mkv samples/mkv-aac-padding.mkv --discard-padding 10000000
# A display rotation, which FFmpeg's muxer writes as a Projection's ProjectionPoseRoll (90, 180 and -90 degrees).
for r in 90 180 270; do ff -i "samples/h264-rotate-$r.mp4" -c copy "samples/mkv-h264-rotate-$r.mkv"; done

# ---- MXF for the demuxer (its partitions so far) ----
# name.partitions.csv: the partition packs FFmpeg's demuxer reads (ffprobe -v trace, every packet read), one a line as
# ThisPartition,PreviousPartition,FooterPartition,IndexSID,BodySID, by offset. FFmpeg's muxer writes OP1a, frame-wrapped.
# mxf-h264-pcm: H.264 and 24-bit PCM (48 kHz, the only rate it writes), a header, a body and a footer partition and a
# random index pack. mxf-h264-index: 20 s, long enough for a body partition with index table segments beside the
# essence (IndexSID and BodySID both set). mxf-h264-pipe: written to a pipe, so the header and body packs leave
# FooterPartition 0 (ST 377-1 7.2.2).
mxf_src=(-f lavfi -i testsrc2=s=160x120:r=25 -f lavfi -i sine=sample_rate=48000)
ff "${mxf_src[@]}" -t 2 -c:v libx264 -pix_fmt yuv420p -c:a pcm_s24le samples/mxf-h264-pcm.mxf
ff "${mxf_src[@]}" -t 20 -c:v libx264 -pix_fmt yuv420p -g 25 -c:a pcm_s24le samples/mxf-h264-index.mxf
ff "${mxf_src[@]}" -t 2 -c:v libx264 -pix_fmt yuv420p -c:a pcm_s24le -f mxf - > samples/mxf-h264-pipe.mxf
for f in samples/mxf-h264-pcm.mxf samples/mxf-h264-index.mxf samples/mxf-h264-pipe.mxf; do
  ffprobe -v trace -show_packets "$f" 2>&1 >/dev/null \
    | sed -n 's/.*PartitionPack: ThisPartition = 0x\([0-9A-F]*\), PreviousPartition = 0x\([0-9A-F]*\), FooterPartition = 0x\([0-9A-F]*\), IndexSID = \([0-9]*\), BodySID = \([0-9]*\).*/\1 \2 \3 \4 \5/p' \
    | while read -r this prev footer isid bsid; do echo "$((16#$this)),$((16#$prev)),$((16#$footer)),$isid,$bsid"; done \
    | sort -t, -k1,1n -u > "${f%.mxf}.partitions.csv"
done
# What FFmpeg's muxer never writes (tools/mxf-rewrite.py), each against its source's partitions (FFmpeg's demuxer does
# not read the footer of a pipe-written file without a random index pack): no random index pack, so the partitions
# come back from the footer by PreviousPartition (mxf-h264-pcm-norip) or, with no FooterPartition to start from, by
# walking the file (mxf-h264-pipe-norip); and a 1 KiB run-in before the header partition (mxf-h264-pcm-runin).
python3 -I tools/mxf-rewrite.py samples/mxf-h264-pcm.mxf samples/mxf-h264-pcm-norip.mxf --strip-rip
python3 -I tools/mxf-rewrite.py samples/mxf-h264-pipe.mxf samples/mxf-h264-pipe-norip.mxf --strip-rip
python3 -I tools/mxf-rewrite.py samples/mxf-h264-pcm.mxf samples/mxf-h264-pcm-runin.mxf --run-in 1024
cp samples/mxf-h264-pcm.partitions.csv samples/mxf-h264-pcm-norip.partitions.csv
cp samples/mxf-h264-pipe.partitions.csv samples/mxf-h264-pipe-norip.partitions.csv
cp samples/mxf-h264-pcm.partitions.csv samples/mxf-h264-pcm-runin.partitions.csv
# The header metadata's descriptors, for MxfHeader: ProRes 422 HQ (10-bit 4:2:2, CDCI) with a 16:9 picture over
# 160x120 (sample aspect 4:3), two stereo 16-bit PCM tracks (AES3 descriptors in a multiple descriptor) and a start
# timecode; DNxHR SQ (VC-3, at its smallest size) with 24-bit PCM; interlaced H.264 (High 4:2:2 10-bit, FrameLayout
# separate fields, so the stored height is a field's) at 29.97 with a drop-frame timecode; and MPEG-2, a coding label
# of another family. Of these the ProRes one's frames are decoded (below, with samples/rdd36-*) and the H.264's.
ff "${mxf_src[@]}" -f lavfi -i sine=sample_rate=48000:frequency=660 -t 1 -map 0 -map 1 -map 2 -c:v prores_ks -profile:v 3 \
  -pix_fmt yuv422p10le -aspect 16:9 -c:a pcm_s16le -ac 2 -timecode 01:00:00:00 samples/mxf-prores-pcm16.mxf
ff -f lavfi -i testsrc2=s=256x144:r=25 -f lavfi -i sine=sample_rate=48000 -t 1 -c:v dnxhd -profile:v dnxhr_sq \
  -pix_fmt yuv422p -c:a pcm_s24le samples/mxf-dnxhr-pcm24.mxf
ff -f lavfi -i testsrc2=s=160x120:r=30000/1001 -t 1 -c:v libx264 -pix_fmt yuv422p10le -flags +ildct+ilme -x264opts tff=1 \
  -timecode '01:00:00;02' samples/mxf-h264-interlaced.mxf
ff -f lavfi -i testsrc2=s=160x120:r=25 -t 1 -c:v mpeg2video samples/mxf-mpeg2.mxf
# mxf-mpeg2-b: MPEG-2 with B pictures, the one codec FFmpeg's MXF muxer writes temporal offsets for (the picture's
# delta entry, the second, has PosTableIndex -1): presentation times out of stored order, decode times from -1.
ff -f lavfi -i testsrc2=s=160x120:r=25 -t 1 -c:v mpeg2video -bf 2 -g 6 samples/mxf-mpeg2-b.mxf
# mxf-h264-small: 8 frames of 64x48 H.264 (two GOPs) and 16-bit PCM, about 50 KB: the fuzzer's seed (it takes whole
# files under 64 KiB, tools/ManagedCodecs.Fuzz), the other MXF samples being larger.
ff -f lavfi -i testsrc2=s=64x48:r=25 -f lavfi -i sine=sample_rate=48000 -t 0.32 -c:v libx264 -pix_fmt yuv420p -g 4 \
  -c:a pcm_s16le samples/mxf-h264-small.mxf
# mxf-h264-mono4: broadcast MXF's layout, a mono sound track a channel (four here, 24-bit, each a sine of its own
# frequency so that no two tracks' packets are alike), for MxfDemuxer's AudioTracks and SelectAudio: FFmpeg's demuxer
# gives a stream a track, and each frame's four sound elements follow its picture. (mxf-prores-pcm16 has two stereo
# tracks.)
ff -f lavfi -i testsrc2=s=160x120:r=25 -f lavfi -i sine=sample_rate=48000:frequency=440 \
  -f lavfi -i sine=sample_rate=48000:frequency=550 -f lavfi -i sine=sample_rate=48000:frequency=660 \
  -f lavfi -i sine=sample_rate=48000:frequency=880 -t 1 -map 0 -map 1 -map 2 -map 3 -map 4 -c:v libx264 -pix_fmt yuv420p \
  -g 5 -c:a pcm_s24le samples/mxf-h264-mono4.mxf
# The picture descriptor's colour (ST 377-1 Annex G: the Color Primaries, Transfer Characteristic and Coding Equations
# labels, and the range by the black and white reference levels), which FFmpeg's muxer writes from -color_primaries,
# -color_trc, -colorspace and -color_range; remuxed from raw H.264 so that the descriptor and the VUI can differ.
# mxf-h264-colour-hlg: BT.2020, HLG, limited range in the descriptor alone (the VUI says nothing: the frames take the
# descriptor's). mxf-h264-colour-conflict: BT.2020, PQ, limited in the descriptor against BT.709, full range in the VUI
# (the frames take the VUI's). mxf-h264-colour-full: full range by the levels (0, 255, 256), SMPTE 170M primaries, and
# a transfer and matrix FFmpeg's muxer writes as BT.709's and BT.601's labels (bt709 and bt470bg read back).
# mxf-h264-422-10: 10-bit 4:2:2 intra-only H.264 (High 4:2:2 Intra, the issue's "AVC-Intra-like" file), whose limited
# range is 64, 940 and 897 at its component depth of 10.
mxfcolour=$(mktemp -d)
ff -f lavfi -i testsrc2=s=160x120:r=25 -t 0.4 -c:v libx264 -pix_fmt yuv420p "$mxfcolour/plain.h264"
ff -f lavfi -i testsrc2=s=160x120:r=25 -t 0.4 -c:v libx264 -pix_fmt yuv420p -color_primaries bt709 -color_trc bt709 \
  -colorspace bt709 -color_range pc "$mxfcolour/bt709.h264"
ff -r 25 -i "$mxfcolour/plain.h264" -c copy -color_primaries bt2020 -color_trc arib-std-b67 -colorspace bt2020nc \
  -color_range tv samples/mxf-h264-colour-hlg.mxf
ff -r 25 -i "$mxfcolour/bt709.h264" -c copy -color_primaries bt2020 -color_trc smpte2084 -colorspace bt2020nc \
  -color_range tv samples/mxf-h264-colour-conflict.mxf
ff -r 25 -i "$mxfcolour/plain.h264" -c copy -color_primaries smpte170m -color_trc smpte170m -colorspace smpte170m \
  -color_range pc samples/mxf-h264-colour-full.mxf
rm -r "$mxfcolour"
ff -f lavfi -i testsrc2=s=160x120:r=25 -t 0.4 -c:v libx264 -pix_fmt yuv422p10le -profile:v high422 -x264-params keyint=1 \
  -color_primaries bt709 -color_trc bt709 -colorspace bt709 -color_range tv samples/mxf-h264-422-10.mxf
# SMPTE RDD 36 in MXF (RDD 44), for Rdd36Decoder; what MXF adds to samples/rdd36-*.mov: mxf-rdd36-tff: interlaced and
# ending inside a macroblock both ways, the size the descriptor's sampled one. mxf-rdd36-4444-alpha: 4:4:4 with 16-bit
# alpha, 24-bit PCM between the pictures. mxf-rdd36-colour: primaries, transfer and matrix that only the
# descriptor gives (the muxer gets them, the frame headers say unspecified). mxf-rdd36-opatom: clip-wrapped (RDD 44 has frame wrapping only,
# FFmpeg's muxer writes it all the same), the pictures cut by the index table.
ff -f lavfi -i testsrc2=s=330x250:r=50 -t 0.2 -vf "tinterlace=interleave_top,setfield=tff,format=yuv422p10le" \
  -flags +ildct -c:v prores_ks -profile:v 2 samples/mxf-rdd36-tff.mxf
ff -f lavfi -i "testsrc2=s=320x240:r=25,format=yuva444p10le,geq=lum='lum(X,Y)':cb='cb(X,Y)':cr='cr(X,Y)':a='mod(X*3+Y*5+N*7,1024)'" \
  -f lavfi -i sine=sample_rate=48000 -t 0.2 -c:v prores_ks -profile:v 4 -alpha_bits 16 -c:a pcm_s24le samples/mxf-rdd36-4444-alpha.mxf
ff -f lavfi -i testsrc2=s=320x240:r=25 -t 0.12 -pix_fmt yuv422p10le -c:v prores_aw -profile:v 2 -color_primaries smpte170m \
  -color_trc smpte170m -colorspace smpte170m samples/mxf-rdd36-colour.mxf
ff -f lavfi -i testsrc2=s=320x240:r=25 -t 0.2 -pix_fmt yuv422p10le -c:v prores_ks -profile:v 3 -f mxf_opatom samples/mxf-rdd36-opatom.mxf
# Clip-wrapped essence, from FFmpeg's OP-Atom muxer (-f mxf_opatom, ST 390: one track a file, the whole clip one
# essence element, though its essence container labels say frame wrapping): H.264 found by the index entries' stream
# offsets, DNxHR SQ by the index's constant EditUnitByteCount (no entries), and 24-bit PCM (48 kHz mono, all it writes)
# whose index edit unit is a sample, which FFmpeg's demuxer reads in pieces of 1920 samples.
ff -f lavfi -i testsrc2=s=160x120:r=25 -t 1 -c:v libx264 -pix_fmt yuv420p -g 10 -f mxf_opatom samples/mxf-opatom-h264.mxf
ff -f lavfi -i testsrc2=s=256x144:r=25 -t 0.4 -c:v dnxhd -profile:v dnxhr_sq -pix_fmt yuv422p -f mxf_opatom \
  samples/mxf-opatom-dnxhr.mxf
ff -f lavfi -i sine=sample_rate=48000 -t 0.5 -c:a pcm_s24le -f mxf_opatom samples/mxf-opatom-pcm.mxf
# D-10 (MPEG-2 IMX, -f mxf_d10, SMPTE ST 386): the content package's sound item is an 8-channel AES3 element (ST 331
# 7.1), whatever the descriptor's channel count, which FFmpeg's demuxer gives as PCM. mxf-d10-pcm24: 625/50 at 50 Mb/s,
# 24-bit, 4 channels, 1920 samples a frame; mxf-d10-525: 525/59.94 at 30 Mb/s (a whole number of bytes a frame, which
# the muxer needs), 16-bit stereo, the element's sample count 1602 and 1601 by its five-frame sequence.
ff -f lavfi -i testsrc2=s=720x608:r=25 -f lavfi -i sine=sample_rate=48000 -t 0.2 -c:v mpeg2video -pix_fmt yuv422p -g 1 \
  -b:v 50M -minrate 50M -maxrate 50M -bufsize 2000000 -rc_init_occupancy 2000000 -flags +ildct+ilme -top 1 \
  -c:a pcm_s24le -ac 4 -f mxf_d10 samples/mxf-d10-pcm24.mxf
ff -f lavfi -i testsrc2=s=720x512:r=30000/1001 -f lavfi -i sine=sample_rate=48000 -t 0.2 -c:v mpeg2video -pix_fmt yuv422p \
  -g 1 -b:v 30M -minrate 30M -maxrate 30M -bufsize 1001000 -rc_init_occupancy 1001000 -flags +ildct+ilme -top 0 \
  -c:a pcm_s16le -ac 2 -f mxf_d10 samples/mxf-d10-525.mxf
# Files cut short (a recording that never closed, a partial download; a growing file read while it is written is the
# same): each copy ends inside an essence element, found by the source's packet positions (ffprobe's pos, an element's
# key), so that the cut falls in the same place on every machine. FFmpeg's demuxer gives that element's bytes as the
# last packet (flagged corrupt), and loses the footer's index: no video times. mxf-h264-pcm-cut ends 1000 bytes into
# the 30th audio element; mxf-h264-pcm-cut-video 100 bytes into the 40th picture; mxf-d10-pcm24-cut 1000 bytes into the
# third 8-channel AES3 element (20 of them key and length), inside a sample whose four kept channels are there;
# mxf-opatom-pcm-cut halfway into its one clip, which FFmpeg's demuxer still cuts into 1920-sample pieces.
mxf_cut() { # source, copy, stream index, packet number (from 1), bytes past that packet's key
  local pos
  pos=$(ffprobe -v error -show_entries packet=stream_index,pos -of csv=p=0 "$1" | awk -F, -v s="$3" '$1 == s {print $2}' | sed -n "$4p")
  head -c $((pos + $5)) "$1" > "$2"
}
mxf_cut samples/mxf-h264-pcm.mxf samples/mxf-h264-pcm-cut.mxf 1 30 1000
mxf_cut samples/mxf-h264-pcm.mxf samples/mxf-h264-pcm-cut-video.mxf 0 40 100
mxf_cut samples/mxf-d10-pcm24.mxf samples/mxf-d10-pcm24-cut.mxf 1 3 1000
mxf_cut samples/mxf-opatom-pcm.mxf samples/mxf-opatom-pcm-cut.mxf 0 1 40000
# MPEG-2 video (mpeg2-*.mkv; src/ManagedCodecs.Mpeg2/CLAUDE.md). What FFmpeg's encoder writes, one thread so that every
# machine has the same slices:
# - mpeg2-ipb: I, P and B pictures at a size that isn't whole macroblocks (354x290), B pictures before the first I in later groups.
# - mpeg2-interlaced and -bff: field-based prediction and transforms in frame pictures, either field first.
# - mpeg2-422: 4:2:2 with the nonlinear quantiser scale, the alternate scan, Table B.15 and a 10-bit DC.
# - mpeg2-lowdelay: low_delay, so every picture is shown at once.
# - mpeg2-closed: closed groups, 16:9 and a sequence display extension with BT.709's colours.
# - mpeg2-noise: long codes and escapes, from noise at a fine quantiser.
mpeg2() { local out=$1; shift; ff "$@" -t 1 -c:v mpeg2video -threads 1 "${mpeg2_options[@]}" "samples/$out.mkv"; }
mpeg2_src=(-f lavfi -i testsrc2=s=354x290:r=25)
mpeg2_options=(-bf 2 -g 12 -q:v 4); mpeg2 mpeg2-ipb "${mpeg2_src[@]}"
mpeg2_options=(-bf 2 -g 12 -q:v 3 -flags +ilme+ildct -vf setfield=tff); mpeg2 mpeg2-interlaced "${mpeg2_src[@]}"
mpeg2_options=(-bf 2 -g 12 -q:v 3 -flags +ilme+ildct -vf setfield=bff); mpeg2 mpeg2-bff "${mpeg2_src[@]}"
mpeg2_options=(-bf 1 -g 9 -q:v 2 -pix_fmt yuv422p -flags +ilme+ildct -alternate_scan 1 -intra_vlc 1 -non_linear_quant 1 -qmax 28 -dc 10)
mpeg2 mpeg2-422 "${mpeg2_src[@]}"
mpeg2_options=(-bf 0 -g 12 -q:v 5 -flags +low_delay); mpeg2 mpeg2-lowdelay "${mpeg2_src[@]}"
mpeg2_options=(-bf 2 -g 6 -flags +cgop -sc_threshold 1000000000 -q:v 6 -aspect 16:9 -color_primaries bt709 -color_trc bt709 \
  -colorspace bt709 -seq_disp_ext always)
mpeg2 mpeg2-closed "${mpeg2_src[@]}"
mpeg2_options=(-bf 2 -g 12 -q:v 2); mpeg2 mpeg2-noise -f lavfi -i "testsrc2=s=176x144:r=25,noise=alls=60:allf=t:all_seed=1"
# mpeg2-random-*: random macroblocks (tools/mpeg2-random.py) with every syntax element the document allows, most of which
# FFmpeg's encoder never writes: field pictures, 16x8 and dual prime prediction, concealment vectors, 4:4:4. By chroma
# format, frames or fields or both, and size: 640x48 needs address escapes (over 33 macroblocks skipped), 32x2864
# slice_vertical_position_extension, 101x43 has odd planes. genpts: the raw stream has no timestamps, Matroska needs them.
for s in 1:420:frame:96x64 2:420:field:96x64 3:420:mixed:354x290 4:422:frame:96x64 5:422:field:96x64 6:422:mixed:354x290 \
  7:444:frame:96x64 8:444:field:96x64 9:444:mixed:354x290 10:420:mixed:640x48 11:420:mixed:32x2864 12:420:mixed:101x43 \
  13:422:frame:100x40:--progressive 14:444:frame:100x40:--progressive 15:420:frame:100x40:--progressive; do
  IFS=: read -r seed chroma structure size flags <<< "$s"
  skip=0.2; [ "$size" = 640x48 ] && skip=0.97
  python3 -I tools/mpeg2-random.py samples/mpeg2-random.tmp --seed "$seed" --chroma "$chroma" --structure "$structure" \
    --size "$size" --skip "$skip" --aspect 3 --display 88x60 $flags
  ff -fflags +genpts -f mpegvideo -i samples/mpeg2-random.tmp -c copy "samples/mpeg2-random-$chroma-$structure-$size.mkv"
  rm samples/mpeg2-random.tmp
done
# mpeg2-leading: mpeg2-ipb from its second group on, as a camera or a cut starts a recording: the first I picture's B
# pictures are shown before it, and the stream starts at the I picture (ffprobe's start_time).
ff -i samples/mpeg2-ipb.mkv -c copy -f mpeg2video samples/mpeg2-leading.tmp
python3 -I -c 'import sys; d = open(sys.argv[1], "rb").read(); open(sys.argv[1], "wb").write(d[d.index(b"\0\0\1\xb3", 4):])' samples/mpeg2-leading.tmp
ff -fflags +genpts -f mpegvideo -i samples/mpeg2-leading.tmp -c copy samples/mpeg2-leading.mkv
rm samples/mpeg2-leading.tmp
# MPEG-2 in MP4, MOV and AVI, stream copies of the above, so that only the container differs:
# - mpeg2-mp4: 'mp4v' with object type 0x61, B pictures. mpeg2-mov: QuickTime's 'm2v1', field pictures among them.
# - mpeg2-mov-xdcam, -hdv and -d10: the names cameras' files have (xdvb, hdv3, mx5p), D-10's 4:2:2 stream in the last.
# - mpeg2-avi: 'mpg2' and decoding times only, with B pictures; mpeg2-avi-lowdelay: the same without a delay.
ff -i samples/mpeg2-ipb.mkv -c copy samples/mpeg2-mp4.mp4
ff -i samples/mpeg2-random-420-mixed-354x290.mkv -c copy samples/mpeg2-mov.mov
ff -i samples/mpeg2-closed.mkv -c copy -tag:v xdvb samples/mpeg2-mov-xdcam.mov
ff -i samples/mpeg2-interlaced.mkv -c copy -tag:v hdv3 samples/mpeg2-mov-hdv.mov
ff -i samples/mxf-d10-pcm24.mxf -map 0:v:0 -c copy -tag:v mx5p -write_tmcd 0 samples/mpeg2-mov-d10.mov
# - mpeg2-mp4-timecode: a timecode track that starts 200 ms before the picture, as in an XDCAM recording's MOV.
ff -itsoffset 0.2 -i samples/mpeg2-ipb.mkv -c copy -timecode 01:00:00:00 samples/mpeg2-mp4-timecode.mp4
# - mpeg2-mp4-timecode-fragmented: a drop-frame timecode (29.97), its one sample in the first fragment.
ff -f lavfi -i testsrc2=size=160x120:rate=30000/1001:duration=1 -c:v mpeg2video -b:v 1M -g 12 -bf 2 -timecode '01:09:59;29' \
  -movflags frag_keyframe+empty_moov samples/mpeg2-mp4-timecode-fragmented.mp4
# - mkv-timecode, mkv-timecode-track and avi-timecode: the start timecode as text: Matroska's TIMECODE tag of the file and of the
#   video track (which FFmpeg writes only when told to), AVI's 'ISMP' (drop frame; Matroska's milliseconds don't hold 29.97's times).
ff -f lavfi -i testsrc2=size=160x120:rate=25:duration=0.5 -c:v mjpeg -timecode 01:09:59:24 samples/mkv-timecode.mkv
ff -f lavfi -i testsrc2=size=160x120:rate=25:duration=0.5 -c:v mjpeg -metadata:s:v timecode=01:09:59:24 samples/mkv-timecode-track.mkv
ff -f lavfi -i testsrc2=size=160x120:rate=30000/1001:duration=0.5 -c:v mjpeg -timecode '01:09:59;29' samples/avi-timecode.avi
# - mpeg2-mp4-edit: cut between keyframes: an edit list, the pictures before it decoded and not shown.
ff -ss 0.7 -i samples/mpeg2-mp4.mp4 -c copy samples/mpeg2-mp4-edit.mp4
# - mpeg2-leading-noedit: mpeg2-leading's order without an edit list, which would say where the stream starts.
ff -i samples/mpeg2-leading.mkv -c copy -use_editlist 0 samples/mpeg2-leading-noedit.mp4
# - mpeg2-leading-edit: with one that shows the first B pictures too, as HDV cameras' MOVs have: the stream starts at them.
ff -i samples/mpeg2-leading.mkv -c copy samples/mpeg2-leading-edit.mp4
python3 -I tools/mp4-edit-list.py samples/mpeg2-leading-edit.mp4 0 520:0
ff -i samples/mpeg2-ipb.mkv -c copy samples/mpeg2-avi.avi
ff -i samples/mpeg2-lowdelay.mkv -c copy samples/mpeg2-avi-lowdelay.avi
# mxf-mpeg2-b-cut: mxf-mpeg2-b ends 100 bytes into its 20th picture, so its index (in the footer) is gone: the keyframes
# are the I pictures, which libavformat's parser finds in the picture headers and MxfDemuxer reads the same way.
mxf_cut samples/mxf-mpeg2-b.mxf samples/mxf-mpeg2-b-cut.mxf 0 20 100
# name.headers.json: the streams as FFmpeg's demuxer reads them from the header metadata, nothing decoded
# (ffprobe -nofind_stream_info: with probing, the size and aspect ratio are the decoder's), and the file's operational
# pattern, material package and start timecode.
for f in samples/mxf-*.mxf; do
  ffprobe -v error -nofind_stream_info -of json -show_entries \
    stream=index,codec_name,codec_type,width,height,field_order,time_base,duration_ts,sample_rate,channels,bits_per_sample,color_range,color_space,color_transfer,color_primaries:stream_tags=file_package_umid:format_tags=operational_pattern_ul,material_package_umid,timecode \
    "$f" > "${f%.mxf}.headers.json"
done
# MxfDemuxer's packets: name.packets.csv as ffprobe lists them (keyframe flags from libavformat's parsers, durations it
# fills in), and name.packets.nofillin.csv as FFmpeg's MXF demuxer itself gives them (decode times are its own there;
# libavformat moves MPEG-2's back a frame).
for f in samples/mxf-*.mxf; do
  ffprobe -v error -show_packets -show_data_hash MD5 -show_entries packet=stream_index,pts,dts,duration,size,flags,data_hash \
    -of csv=p=0 "$f" > "${f%.mxf}.packets.csv"
  ffprobe -v error -fflags +nofillin+noparse -show_packets -show_entries packet=stream_index,pts,dts,duration,size,flags \
    -of csv=p=0 "$f" > "${f%.mxf}.packets.nofillin.csv"
  # name.h264.framemd5: the H.264 frames, every one (-fps_mode passthrough: FFmpeg's MXF packets carry decode times as
  # presentation times, and its command line would drop a frame and retime the rest otherwise).
  if [ "$(ffprobe -v error -select_streams v:0 -show_entries stream=codec_name -of csv=p=0 "$f")" = h264 ]; then
    ff -idct simple -noautorotate -i "$f" -fps_mode passthrough -map 0:v -f framemd5 "${f%.mxf}.h264.framemd5"
    # name.color: each decoded frame's colour as ffprobe lists it (the VUI's, else the descriptor's), as for MP4.
    ffprobe -v error -select_streams v:0 -of compact=p=0 \
      -show_entries frame=color_range,color_space,color_primaries,color_transfer,chroma_location,sample_aspect_ratio "$f" \
      > "${f%.mxf}.color"
  fi
  # name.pcm.f32: the first audio stream decoded, for PcmDecoder on MXF's little-endian PCM.
  if [ -n "$(ffprobe -v error -select_streams a:0 -show_entries stream=index -of csv=p=0 "$f")" ]; then
    ff -i "$f" -map 0:a:0 -f f32le "${f%.mxf}.pcm.f32"
  fi
done
# name.pairNM.f32: two mono sound tracks as FFmpeg joins them into stereo (the first left, the second right), for the
# players' folding of MXF's mono track a channel (PlaybackOptions.AudioTrack): mxf-h264-mono4's first pair and second.
ff -i samples/mxf-h264-mono4.mxf -filter_complex '[0:a:0][0:a:1]join=inputs=2:channel_layout=stereo' -f f32le \
  samples/mxf-h264-mono4.pair01.f32
ff -i samples/mxf-h264-mono4.mxf -filter_complex '[0:a:2][0:a:3]join=inputs=2:channel_layout=stereo' -f f32le \
  samples/mxf-h264-mono4.pair23.f32
# mxf-h264-pcm-cut-video's last picture is cut short: FFmpeg's decoder conceals it, H264Decoder refuses it (outside
# ConcealErrors, whose own tests cover concealment), so its frames have no reference; its packets do.
rm -f samples/mxf-h264-pcm-cut-video.h264.framemd5 samples/mxf-h264-pcm-cut-video.color

# ---- SMPTE RDD 36 in MOV ----
# For Rdd36Decoder (issue #461): 4:2:2 and 4:4:4 (with alpha too), progressive and interlaced, from FFmpeg's two encoders. No Apple-encoded file is here
# (none found under a licence that allows it in a public repository; docs/conformance.md says so). What neither
# encoder writes (a quantization_index above 128, stuffing, zero bytes after a component's data, bitstream version 1
# in 4:2:2, a frame header's aspect ratio) is covered by hand-made frames in Rdd36DecoderTests.
R=(-f lavfi -i testsrc2=size=320x240:rate=25 -t 0.4 -pix_fmt yuv422p10le)
# The four 4:2:2 profiles (sample entries 'apco', 'apcs', 'apcn', 'apch') from prores_ks (Kostya Shishkov's; its
# frames say 'Lavc'), which picks each slice's quantization_index for a bit rate (1 to 68 here), and from prores_aw
# (Anatoliy Wasserman's; 'fmpg'), which keeps it in a narrow band; both write their quantization matrices into every
# frame header, prores_aw's Proxy a chroma matrix that is not the luma one. 20 macroblocks a row: slices of 8, 8 and 4.
profile=0
for name in proxy lt standard hq; do
  ff "${R[@]}" -c:v prores_ks -profile:v $profile "samples/rdd36-ks-$name.mov"
  ff "${R[@]}" -c:v prores_aw -profile:v $profile "samples/rdd36-aw-$name.mov"
  profile=$((profile + 1))
done
# FFmpeg 6.1's encoder named "prores" is prores_aw under its other name (the same bytes here); kept in case a later
# FFmpeg's differs.
ff "${R[@]}" -c:v prores -profile:v 2 samples/rdd36-prores.mov
# A picture that ends inside its last macroblocks, 330x250: 10 of 16 luma columns (5 of 8 chroma) and 10 of 16 rows
# are the picture's, the rest the encoder's padding, which the decoder discards. 21 macroblocks: slices of 8, 8, 4, 1.
# (Neither encoder takes an odd width or height: FFmpeg's 4:2:2 formats round both down.)
ff -f lavfi -i testsrc2=size=330x250:rate=25 -t 0.2 -pix_fmt yuv422p10le -c:v prores_ks -profile:v 2 samples/rdd36-ks-edges.mov
ff -f lavfi -i testsrc2=size=330x250:rate=25 -t 0.2 -pix_fmt yuv422p10le -c:v prores_aw -profile:v 2 samples/rdd36-aw-edges.mov
# log2_desired_slice_size_in_mb 0 to 3 (prores_ks's -mbs_per_slice; 8 is its default) in a row of 15 macroblocks:
# slices of 1; of 2 and a last of 1; of 4, 2 and 1; of 8, 4, 2 and 1.
for mbs in 1 2 4 8; do
  ff -f lavfi -i testsrc2=size=240x144:rate=25 -t 0.2 -pix_fmt yuv422p10le -c:v prores_ks -profile:v 2 -mbs_per_slice $mbs \
    "samples/rdd36-ks-slices-$mbs.mov"
done
# No quantization matrix in the frame header (load_luma_quantization_matrix and load_chroma_quantization_matrix 0):
# the default matrix, 4 everywhere.
ff "${R[@]}" -c:v prores_ks -profile:v 2 -quant_mat default samples/rdd36-ks-flat.mov
# The coarsest prores_ks goes (-qscale:v 64, its maximum: quantization_index 64 in every slice), small levels and
# long runs; and noise at its finest (quantization_index 1), levels up to about 3700 and next to no runs.
ff "${R[@]}" -c:v prores_ks -profile:v 0 -qscale:v 64 samples/rdd36-ks-coarse.mov
ff -f lavfi -i "testsrc2=size=320x240:rate=25,noise=alls=60:allf=t" -t 0.2 -pix_fmt yuv422p10le -c:v prores_ks -profile:v 3 \
  -qscale:v 1 samples/rdd36-ks-noise.mov
ff -f lavfi -i "testsrc2=size=320x240:rate=25,noise=alls=60:allf=t" -t 0.2 -pix_fmt yuv422p10le -c:v prores_aw -profile:v 3 \
  samples/rdd36-aw-noise.mov
# Colour: the encoders take it from the frames (setparams), not from -color_primaries, and write it into the frame
# header and the sample entry's 'colr'. prores_ks: BT.2020 with PQ (9, 16, 9). prores_aw: BT.601 525, whose transfer
# (6) it writes as 0, unknown in RDD 36, beside a 'colr' that says 6: the decoder takes the container's there, where
# FFmpeg's shows the frame's 0 as "reserved" (Rdd36ConformanceTests).
ff -f lavfi -i testsrc2=size=320x240:rate=25 -t 0.2 \
  -vf "setparams=color_primaries=bt2020:color_trc=smpte2084:colorspace=bt2020nc,format=yuv422p10le" -c:v prores_ks -profile:v 2 \
  samples/rdd36-ks-colour.mov
ff -f lavfi -i testsrc2=size=320x240:rate=25 -t 0.2 \
  -vf "setparams=color_primaries=smpte170m:color_trc=smpte170m:colorspace=smpte170m,format=yuv422p10le" -c:v prores_aw -profile:v 2 \
  samples/rdd36-aw-colour.mov
# A 'pasp' that is not 1:1 (the frame header's aspect_ratio_information stays 0 with both encoders).
ff -f lavfi -i testsrc2=size=320x240:rate=25,setsar=16/11 -t 0.2 -pix_fmt yuv422p10le -c:v prores_ks -profile:v 1 samples/rdd36-ks-sar.mov
# Beside a sound track (16-bit PCM, 'sowt'), as cameras and editors write it: the video is the first of two tracks.
ff -f lavfi -i testsrc2=size=320x240:rate=25 -f lavfi -i sine=frequency=440:sample_rate=48000 -t 0.4 -pix_fmt yuv422p10le \
  -c:v prores_ks -profile:v 2 -c:a pcm_s16le samples/rdd36-ks-pcm.mov
# A picture of a size in use, 1280x720 HQ: 80 macroblocks a row, 45 rows, 450 slices a frame.
ff -f lavfi -i testsrc2=size=1280x720:rate=25 -t 0.08 -pix_fmt yuv422p10le -c:v prores_ks -profile:v 3 samples/rdd36-ks-720p.mov
# Interlaced (-flags +ildct, and frames marked by setfield: interlace_mode follows the field order): two pictures a
# frame, the field that is first in time first, blocks in the interlaced scan. The rows come from two moments
# (tinterlace weaves pairs of a 50 Hz source), top field first and bottom field first, from both encoders; 330x250,
# fields of 125 rows, 13 of the last macroblocks' 16; and noise at quantization_index 1, coefficients at every place
# of the scan.
for e in ks aw; do
  for order in top:tff bottom:bff; do
    ff -f lavfi -i testsrc2=size=320x240:rate=50 -t 0.4 -vf "tinterlace=interleave_${order%:*},setfield=${order#*:},format=yuv422p10le" \
      -flags +ildct -c:v prores_$e -profile:v 2 "samples/rdd36-$e-${order#*:}.mov"
  done
  ff -f lavfi -i testsrc2=size=330x250:rate=50 -t 0.2 -vf "tinterlace=interleave_top,setfield=tff,format=yuv422p10le" \
    -flags +ildct -c:v prores_$e -profile:v 2 "samples/rdd36-$e-tff-edges.mov"
done
ff -f lavfi -i "testsrc2=size=320x240:rate=50,noise=alls=60:allf=t" -t 0.2 -vf "tinterlace=interleave_bottom,setfield=bff,format=yuv422p10le" \
  -flags +ildct -c:v prores_ks -profile:v 3 -qscale:v 1 samples/rdd36-ks-bff-noise.mov

# 4:4:4 without alpha, which FFmpeg decodes to 12 bits (by the sample entry, 'ap4h' or 'ap4x'; the encoders take 10-bit
# frames): four blocks of each chroma component a macroblock, in an order that is not luma's (RDD 36, Figure 8), and an
# inverse transform of its own. Both encoders at both profiles; a picture of odd width and height, 331x251, which 4:4:4
# can have; interlaced, both field orders; noise at quantization_index 1; and one rewritten to indices around 128 and to
# bitstream_version 1, which RDD 36 asks of 4:4:4 (6.1.1) and neither encoder writes (they say 0).
F=(-f lavfi -i testsrc2=size=320x240:rate=25 -t 0.2 -pix_fmt yuv444p10le)
for e in ks aw; do
  ff "${F[@]}" -c:v prores_$e -profile:v 4 "samples/rdd36-$e-4444.mov"
  ff "${F[@]}" -c:v prores_$e -profile:v 5 "samples/rdd36-$e-4444-xq.mov"
  ff -f lavfi -i testsrc2=size=331x251:rate=25 -t 0.12 -pix_fmt yuv444p10le -c:v prores_$e -profile:v 4 "samples/rdd36-$e-4444-odd.mov"
done
ff -f lavfi -i testsrc2=size=320x240:rate=50 -t 0.2 -vf "tinterlace=interleave_bottom,setfield=bff,format=yuv444p10le" \
  -flags +ildct -c:v prores_ks -profile:v 4 samples/rdd36-ks-4444-bff.mov
ff -f lavfi -i testsrc2=size=320x240:rate=50 -t 0.2 -vf "tinterlace=interleave_top,setfield=tff,format=yuv444p10le" \
  -flags +ildct -c:v prores_aw -profile:v 4 samples/rdd36-aw-4444-tff.mov
ff -f lavfi -i "testsrc2=size=320x240:rate=25,noise=alls=60:allf=t" -t 0.12 -pix_fmt yuv444p10le -c:v prores_ks -profile:v 5 \
  -qscale:v 1 samples/rdd36-ks-4444-noise.mov
python3 -I tools/rdd36-rewrite.py samples/rdd36-ks-4444.mov samples/rdd36-rw-4444-index.mov --quantization-index 129,160,224,128,20 --zero-bytes 1 --version 1
# 4:4:4 with an alpha channel, which FFmpeg decodes to a fourth 12-bit plane (yuva444p12): coded losslessly beside the
# colour, as runs of equal values. The alpha has a third each of moving bars (long runs, 0 and opaque), a ramp (small
# differences) and noise (runs of one, any difference). prores_ks codes 8 bits an alpha value or 16 (-alpha_bits),
# prores_aw 16 (and it takes no odd width with alpha: 330x251, not 331). There the slices have values for the columns past
# the right edge and for all 16 rows of the last slices, below the bottom edge too (RDD 36 has none there); interlaced,
# each field has its own rows. The encoders leave out a slice's last run if it is of one value (some patched
# builds do not). The opaque one is what most files with alpha are: a single run a slice, on past the bottom edge.
alpha() { # size, rate, frames in seconds, filters after the alpha, then the encoder's options and the file
  ff -f lavfi -i "testsrc2=size=$1:rate=$2,format=yuva444p10le,geq=lum='lum(X,Y)':cb='cb(X,Y)':cr='cr(X,Y)':a='if(lt(X,W/3),1023*lt(mod(X+8*N,64),40),if(lt(X,2*W/3),mod(X*2+Y*3+5*N,1024),mod(X*7919+Y*104729+N*31337+X*Y*613,1024)))'" \
    -t "$3" -vf "$4" "${@:5}"
}
alpha 320x240 25 0.2 null -c:v prores_ks -profile:v 4 -alpha_bits 8 samples/rdd36-ks-4444-alpha8.mov
alpha 320x240 25 0.2 null -c:v prores_ks -profile:v 5 -alpha_bits 16 samples/rdd36-ks-4444-alpha16.mov
alpha 320x240 25 0.2 null -c:v prores_aw -profile:v 4 samples/rdd36-aw-4444-alpha.mov
alpha 331x251 25 0.12 null -c:v prores_ks -profile:v 4 -alpha_bits 16 samples/rdd36-ks-4444-alpha-odd.mov
alpha 330x251 25 0.12 null -c:v prores_aw -profile:v 4 samples/rdd36-aw-4444-alpha-edges.mov
alpha 320x240 50 0.2 tinterlace=interleave_top,setfield=tff -flags +ildct -c:v prores_ks -profile:v 4 -alpha_bits 8 samples/rdd36-ks-4444-alpha-tff.mov
alpha 320x240 50 0.2 tinterlace=interleave_bottom,setfield=bff -flags +ildct -c:v prores_aw -profile:v 4 samples/rdd36-aw-4444-alpha-bff.mov
ff -f lavfi -i testsrc2=size=320x250:rate=25 -t 0.12 -pix_fmt yuva444p10le -c:v prores_ks -profile:v 4 samples/rdd36-ks-4444-alpha-opaque.mov

# What FFmpeg's encoders never write, by rewriting rdd36-ks-standard's frames (tools/rdd36-rewrite.py: each slice's
# coefficients scaled to another quantization_index, towards zero, the bytes saved becoming stuffing after the picture,
# which the encoders don't write either), so that FFmpeg's decoder is the reference for it:
# - quantization_index above 128, where qScale grows by 4 an index, to 224 (qScale 512), beside 97 and 128;
# - the reserved indices: 0 (which FFmpeg takes as 1) and 225 and 255 (as 224);
# - bitstream_version 1 on a 4:2:2 stream without alpha, which that version allows;
# - zero bytes after each component's coefficients, 1 and 3 (the most), as older encoders left them;
# - a frame header and a picture header with bytes after their syntax elements (5 and 3), found by their sizes;
# - colour in the frame header alone (BT.709 primaries, HLG, BT.2020's matrix), the sample entry without a 'colr',
#   and aspect_ratio_information 2 beside a 'pasp' of 1:1, which stands.
rw() { python3 -I tools/rdd36-rewrite.py samples/rdd36-ks-standard.mov "samples/rdd36-rw-$1.mov" "${@:2}"; }
rw index --quantization-index 129,160,200,224,128,97
rw reserved-index --quantization-index 0,225,255
rw version1 --version 1
rw zero-byte --quantization-index 20 --zero-bytes 1
rw zero-bytes --quantization-index 20 --zero-bytes 3
rw headers --quantization-index 20 --extra 5,3
rw header-colour --colour 1,18,9 --aspect 2
# An interlaced frame's two pictures with headers longer than their elements (the second found by the first's
# picture_size), zero bytes, indices around 128, and stuffing after the second.
python3 -I tools/rdd36-rewrite.py samples/rdd36-ks-bff.mov samples/rdd36-rw-bff.mov --quantization-index 20,140,60 --extra 5,3 --zero-bytes 1

# ---- FFmpeg's references ----
# name.framemd5: decoded frames. name.packets.csv: demuxed packets as ffprobe lists them (the demuxer's own timestamps,
# flags with discard, MD5 of the data); name.packets.framemd5 for the codec private data (and the ADTS packets).
# name.f32: decoded audio, edit list ignored (every packet, whole; not where the edits leave out packets or repeat
# them: aac-edit-trim and the samples with several edits). name.trim.f32: decoded audio as
# FFmpeg gives it by default, trimmed by the edit list. -idct simple: FFmpeg's C IDCT for JPEG, the arithmetic the MJPEG
# decoder follows; its default picks by CPU, the same results on x64 (SSE2) but not on ARM64 (NEON rounds otherwise).
# -noautorotate: FFmpeg's command line turns frames by a track's rotation (h264-rotate-*), which decoders do not.
for f in samples/*.avi samples/*.mp4 samples/*.mkv samples/*.h264 samples/*.264; do ff -idct simple -noautorotate -i "$f" -f framemd5 "${f%.*}.framemd5"; done
# Monochrome H.264 (by the name): FFmpeg decodes it to 4:2:0 with flat chroma, so the references take its Y plane
# alone, as it is (extractplanes; -pix_fmt gray would rescale a limited-range stream's samples to full range).
for f in samples/*gray*.mp4; do ff -noautorotate -i "$f" -vf extractplanes=y -f framemd5 "${f%.*}.framemd5"; done
# h264-negative-ctts-last is for the demuxer alone: FFmpeg drops the frame whose pts goes back, which the decoder,
# outputting by picture order, keeps.
rm samples/h264-negative-ctts-last.framemd5
# name.picttypes: each decoded video frame's pict_type as ffprobe lists them, in output order (I, P or B; i and p for SI
# and SP; a frame of two field pictures takes its first field's), for VideoFrame.PictureType. The first field alone:
# side data (x264's SEI) follows it on the first frame.
for f in samples/*.avi samples/*.mp4; do
  t=$(ffprobe -v error -select_streams v:0 -show_entries frame=pict_type -of csv=p=0 "$f" | cut -d, -f1)
  if [ -n "$t" ]; then echo "$t" > "${f%.*}.picttypes"; fi
done
# name.interlacing: each decoded video frame's interlaced_frame and top_field_first as ffprobe lists them ("frame,1,1"),
# in output order, and the stream's field_order ("stream,tt"), for VideoFrame.IsInterlaced, IsTopFieldFirst and
# H264Decoder.FieldOrder.
for f in samples/*.avi samples/*.mp4; do
  t=$(ffprobe -v error -select_streams v:0 -show_entries stream=field_order:frame=interlaced_frame,top_field_first -of csv "$f" \
    | cut -d, -f1-3)
  if [ -n "$t" ]; then echo "$t" > "${f%.*}.interlacing"; fi
done
# name.display: the video stream's sample aspect ratio and rotation as ffprobe lists them (MP4 and AVI) ("sample_aspect_ratio=4:3",
# "rotation=-90"; the ratio the container's where it has one, else the decoder's), for VideoStreamInfo.SampleAspectRatio
# and Rotation.
for f in samples/*.mp4 samples/*.avi samples/*.mkv; do
  t=$(ffprobe -v error -select_streams v:0 -of default=nw=1 -show_entries stream=sample_aspect_ratio:stream_side_data=rotation "$f")
  if [ -n "$t" ]; then echo "$t" > "${f%.*}.display"; fi
done
# name.probe.json: the file's duration and its streams' facts as ffprobe reports them, for VideoProbe (Thumbnails) and the start timecodes.
for f in samples/*.mp4 samples/*.mov samples/*.avi samples/*.mkv samples/*.mxf samples/*.h264 samples/*.264; do
  ffprobe -v error -of json -show_entries format=duration,start_time:stream=index,codec_type,codec_name,width,height,sample_aspect_ratio,r_frame_rate,avg_frame_rate,sample_rate,channels,duration:stream_side_data=rotation:stream_tags=timecode:format_tags=timecode \
    "$f" > "${f%.*}.probe.json"
done
# name.thumb.rgba: the first video frame as FFmpeg's scaler turns it into a thumbnail (RGBA, 3/8 of the size as shown,
# by area), for the Thumbnails package's conversion, scaling and rotation: autorotate on (not -noautorotate as above),
# converted to RGB at full size first and scaled after (format=rgba before scale, the order RgbaImage follows), only
# where the video is H.264, MPEG-2, MJPEG or RDD 36 (not the separate colour planes, jm-planes*, which FFmpeg doesn't decode;
# MXF only with RDD 36). An alpha plane is left out (yuva444p12le to yuv444p), as thumbnails are opaque.
# - The scaler's flags: without accurate_rnd and full chroma, swscale takes RGB through 4:2:0 YUV of its own to scale
#   it, which put it up to 10 levels from the exact area mean at colour edges; with them, 1.
# - Deeper than 8 bits, FFmpeg first reduces the samples to 8 (the same chroma format): its direct conversion from 9 to
#   14 bits to RGBA was up to 87 levels from the definition (and from its own 8-bit route), the 8-bit route within 3.
# - Not an odd width or height (the container crops): there swscale leaves its fast path, which takes the nearest
#   chroma sample as RgbaConverter does, for its general one, which interpolates chroma (up to 194 levels apart at a
#   colour edge). RgbaImageTests checks odd sizes against the definition instead, and 4:1:1 and 4:4:0 (mjpeg-411,
#   mjpeg-440*), which take the general path at any size (6 levels from ours at the first pixel that differed).
# - On ARM64, not 4:2:2 at a width that isn't a multiple of 16 (the 330 wide RDD 36 samples): FFmpeg's nearest-chroma
#   path for 4:2:2 is vector code only, NEON's doesn't take that width, and its C code interpolates (on x64,
#   -cpuflags 0 gives the same pixels as ARM64). x64's reference stays.
for f in samples/*.mp4 samples/*.mov samples/*.avi samples/*.mkv samples/*.mxf; do
  # mpeg2-random-444*: colours no picture has, where swscale's 4:4:4 path overflows (255 levels off; 0.5 for real colours).
  case $f in samples/jm-planes* | samples/mpeg2-random-444*) continue ;; esac
  IFS=, read -r codec width height pix <<< \
    "$(ffprobe -v error -select_streams v:0 -of csv=p=0 -show_entries stream=codec_name,width,height,pix_fmt "$f")"
  case $codec:$f in h264:*.mxf | mjpeg:*.mxf | mpeg2video:*.mxf) continue ;; h264:* | mjpeg:* | prores:* | mpeg2video:*) ;; *) continue ;; esac
  if (( width % 2 || height % 2 )); then continue; fi
  case $(uname -m):$pix in aarch64:yuv*422p* | arm64:yuv*422p*) if (( width % 16 )); then continue; fi ;; esac
  case $pix in yuvj411p | yuvj440p) continue ;; esac
  case $pix in yuv4[24][024]p[0-9]*) eight="format=${pix:0:7}," ;; gray[0-9]*) eight="format=gray," ;; yuva444p*) eight="format=yuv444p," ;; *) eight="" ;; esac
  ff -idct simple -i "$f" -map 0:v:0 -frames:v 1 \
    -vf "${eight}format=rgba,scale=max(1\\,trunc(iw*3/8)):max(1\\,trunc(ih*3/8)):flags=area+accurate_rnd+full_chroma_int+full_chroma_inp,format=rgba" \
    -f rawvideo "${f%.*}.thumb.rgba"
done
# name.atNNNN.thumb.rgba: as name.thumb.rgba, the first frame shown at NNNN ms from the file's start (ffmpeg's -ss
# before -i, counted from the start time as ThumbnailOptions.At is), for VideoThumbnail.Create: between keyframes, on
# one, in a fragmented file that starts late, past an empty edit, MJPEG, RDD 36, MPEG-2 (B pictures, open groups, one that opens the file), in the fade-in, and in Matroska (whose audio
# starts before the video, at AAC's CodecDelay). Not MPEG-2 just before an open group's I picture (mpeg2-mp4 at 400): in MP4
# FFmpeg seeks by decoding times, so it starts at that picture and gives it, two frames late (in Matroska it doesn't). testsrc-420.avi:610 is a
# quarter frame past 600 in a 1/25 time base: FFmpeg rescales -ss to the nearest unit, so the frame at 600 ms.
for s in h264-bframes.mp4:1200 h264-bframes.mp4:960 fmp4-base-moof.mp4:200 h264-edit-gap.mp4:500 testsrc-420.avi:600 \
  testsrc-420.avi:610 h264-fade-in.mp4:400 mkv-h264-aac.mkv:1200 rdd36-ks-hq.mov:200 \
  mpeg2-mp4.mp4:600 mpeg2-mov-hdv.mov:600 mpeg2-leading.mkv:240 mpeg2-leading-noedit.mp4:240 mpeg2-leading-edit.mp4:240 mpeg2-mp4-timecode.mp4:400; do
  f=samples/${s%%:*}; ms=${s##*:}
  case $f in *rdd36*) eight="format=yuv422p," ;; *) eight="" ;; esac # through 8 bits, as above
  ff -ss "$(printf '%d.%03d' $((ms / 1000)) $((ms % 1000)))" -idct simple -i "$f" -map 0:v:0 -frames:v 1 \
    -vf "${eight}format=rgba,scale=max(1\\,trunc(iw*3/8)):max(1\\,trunc(ih*3/8)):flags=area+accurate_rnd+full_chroma_int+full_chroma_inp,format=rgba" \
    -f rawvideo "${f%.*}.at$ms.thumb.rgba"
done
# name.color: each decoded video frame's colour properties and sample aspect ratio as ffprobe lists them, one a line in
# output order ("color_range=tv|color_space=bt709|..."), for VideoFrame.ColorRange, ColorPrimaries, ColorTransfer,
# ColorMatrix, ChromaLocation and SampleAspectRatio.
for f in samples/*.avi samples/*.mp4; do
  t=$(ffprobe -v error -select_streams v:0 -of compact=p=0 \
    -show_entries frame=color_range,color_space,color_primaries,color_transfer,chroma_location,sample_aspect_ratio "$f")
  if [ -n "$t" ]; then echo "$t" > "${f%.*}.color"; fi
done
# The same for the RDD 36 samples (samples/rdd36-*.mov, and the MXF ones): frames, picture types, interlacing, colour and aspect ratio as
# FFmpeg's decoder gives them, and below the packets as its MOV demuxer does. -cpuflags 0: FFmpeg's C inverse transform,
# the arithmetic Rdd36Idct follows. Its x64 SIMD one gives the same samples for these streams (measured; the two part
# only for coefficients beyond the range a picture gives), and CI's ARM64 runner makes its own references.
for f in samples/rdd36-*.mov samples/mxf-rdd36-*.mxf samples/mxf-prores-pcm16.mxf; do
  ff -cpuflags 0 -noautorotate -i "$f" -map 0:v:0 -f framemd5 "${f%.*}.framemd5"
  ffprobe -v error -select_streams v:0 -show_entries frame=pict_type -of csv=p=0 "$f" | cut -d, -f1 > "${f%.*}.picttypes"
  ffprobe -v error -select_streams v:0 -show_entries stream=field_order:frame=interlaced_frame,top_field_first -of csv "$f" \
    | cut -d, -f1-3 > "${f%.*}.interlacing"
  ffprobe -v error -select_streams v:0 -of compact=p=0 \
    -show_entries frame=color_range,color_space,color_primaries,color_transfer,chroma_location,sample_aspect_ratio "$f" > "${f%.*}.color"
done
# The same for the MPEG-2 samples, in every container: -idct simple is FFmpeg's default for MPEG-2 on x64, and ManagedCodecs's.
# -copyts: the random streams' first frame is shown at 40 ms, not 0.
for f in samples/mpeg2-*.{mkv,mp4,mov,avi} samples/mxf-mpeg2.mxf samples/mxf-mpeg2-b.mxf samples/mxf-d10-pcm24.mxf samples/mxf-d10-525.mxf; do
  ff -copyts -idct simple -i "$f" -map 0:v:0 -f framemd5 "${f%.*}.framemd5"
  ffprobe -v error -select_streams v:0 -show_entries frame=pict_type -of csv=p=0 "$f" | cut -d, -f1 > "${f%.*}.picttypes"
  ffprobe -v error -select_streams v:0 -show_entries stream=field_order:frame=interlaced_frame,top_field_first -of csv "$f" \
    | cut -d, -f1-3 > "${f%.*}.interlacing"
  ffprobe -v error -select_streams v:0 -of compact=p=0 \
    -show_entries frame=color_range,color_space,color_primaries,color_transfer,chroma_location,sample_aspect_ratio "$f" > "${f%.*}.color"
done
# name.audiotracks.json: a file's sound tracks as ffprobe lists them (channels, language, title, default disposition), and
# name.audioplayed the one FFmpeg's command line plays (its stream index), for IDemuxer.AudioTracks and Audio.
for f in samples/*.mp4 samples/*.mov samples/*.mkv samples/*.webm samples/*.avi; do
  ffprobe -v error -select_streams a -show_entries stream=index,channels:stream_tags=language,title:stream_disposition=default \
    -of json "$f" > "${f%.*}.audiotracks.json"
  ffmpeg -nostdin -hide_banner -i "$f" -t 0.01 -f null - 2>&1 | sed -n 's/^ *Stream #0:\([0-9]*\) -> #0:[0-9]* (.* -> pcm_.*/\1/p' \
    > "${f%.*}.audioplayed"
done
# -map 0:v? -map 0:a?: every video and audio stream, so that a file with several audio streams (avi-mjpeg-three-audio)
# has each one's extradata, at its own index (ffmpeg keeps one of a kind unasked).
for f in samples/*.mp4 samples/*.mov samples/*.mkv samples/*.webm samples/*.avi samples/*.h264 samples/*.264; do
  ff -copyts -i "$f" -map 0:v? -map 0:a? -c copy -f framemd5 "${f%.*}.packets.framemd5"
  ffprobe -v error -show_packets -show_data_hash MD5 -show_entries packet=stream_index,pts,dts,duration,size,flags,data_hash \
    -of csv=p=0 "$f" > "${f%.*}.packets.csv"
done
# name.packets.nofillin.csv: the same as Matroska's demuxer gives them, without what libavformat fills in (durations
# from the codec's frame size, decode times derived from presentation times) or its parsers read from the packets
# (Opus's durations): N/A where the file says nothing.
for f in samples/*.mkv samples/*.webm; do
  ffprobe -v error -fflags +nofillin+noparse -show_packets -show_entries packet=stream_index,pts,dts,duration,size,flags -of csv=p=0 "$f" \
    > "${f%.*}.packets.nofillin.csv"
done
# name.streams: a Matroska file's streams as ffprobe lists them (codec, size, aspect ratio, rate, channels) and the
# file's duration, for MatroskaDemuxer's stream descriptions.
for f in samples/*.mkv samples/*.webm; do
  ffprobe -v error -of default=nw=1 -show_entries format=duration:stream=index,codec_type,width,height,sample_aspect_ratio,sample_rate,channels,color_range,color_primaries,color_transfer,color_space,time_base \
    "$f" > "${f%.*}.streams"
done
# name.seekNNNN.framemd5: the first video frame FFmpeg's accurate seek gives at NNNN ms, for IDemuxer.Seek (-ss before
# -i: from the keyframe at or before the time, the frames shown before it dropped; -seek_timestamp 1: the time is the
# packets' own, not counted from the file's start time). Between keyframes, on one, in a fragmented file that starts
# late, in a file with an empty edit, in MJPEG, in Matroska (SimpleBlocks; BlockGroups and laced audio), and in H.264 in
# AVI (by its 'idx1' index's keyframes: on one and between two).
for s in h264-bframes.mp4:1200 h264-bframes.mp4:960 h264-bframes.mp4:1000 fmp4-base-moof.mp4:1200 \
  h264-edit-gap.mp4:1000 testsrc-420.avi:600 mkv-h264-aac.mkv:1200 mkv-lace-xiph.mkv:1000 avi-h264.avi:960 \
  avi-h264.avi:1000; do
  f=samples/${s%%:*}; ms=${s##*:}
  ff -seek_timestamp 1 -ss "$(printf '%d.%03d' $((ms / 1000)) $((ms % 1000)))" -idct simple -noautorotate -i "$f" -map 0:v:0 \
    -frames:v 1 -f framemd5 "${f%.*}.seek$ms.framemd5"
done
# The same for raw H.264, where FFmpeg can't seek (-ss before -i fails): its -ss after -i decodes from the start and
# drops the frames before the time, the frame H264Demuxer.Seek's read shows there. On an IDR picture, between two, and
# in an open GOP between recovery points.
for s in h264-raw.h264:400 h264-raw.h264:500 h264-raw-open-gop.h264:900; do
  f=samples/${s%%:*}; ms=${s##*:}
  ff -i "$f" -ss "$(printf '%d.%03d' $((ms / 1000)) $((ms % 1000)))" -map 0:v:0 -frames:v 1 -f framemd5 "${f%.*}.seek$ms.framemd5"
done
# Raw AAC: packets as FFmpeg's demuxer gives them (whole ADTS frames), and every decoded sample (no edit list).
for f in samples/*.aac; do
  ff -copyts -i "$f" -c copy -f framemd5 "${f%.aac}.packets.framemd5"
  [[ $f == samples/heaac-* || $f == *faac* ]] || ff -i "$f" -f f32le "${f%.aac}.f32"  # HE-AAC: below
done
# H.264 streams FFmpeg does not decode (separate colour planes), from JM, committed with references from JM's own
# decoder (tools/make-jm-samples.sh): copied after FFmpeg's references, which would fail on them.
cp samples/jm-ref/* samples/
for f in samples/aac-*.mp4 samples/h264-with-audio.mp4 samples/h264-audio-edits.mp4 samples/fmp4-*.mp4; do
  [[ $f == samples/aac-edit-trim.mp4 || $f == *edits* ]] || ff -ignore_editlist 1 -i "$f" -map 0:a:0 -f f32le "${f%.mp4}.f32"
  ff -i "$f" -map 0:a:0 -f f32le "${f%.mp4}.trim.f32"
done
# AAC in Matroska: every decoded sample, as FFmpeg gives them (its CodecDelay moves the timestamps but trims nothing).
for f in samples/mkv-h264-aac.mkv samples/mkv-h264-live.mkv samples/mkv-lace-xiph.mkv samples/mkv-lace-ebml.mkv; do
  ff -i "$f" -map 0:a:0 -f f32le "${f%.mkv}.f32"
done
# Its DiscardPadding: name.trim.f32, decoded audio as FFmpeg gives it by default, without the padding.
ff -i samples/mkv-aac-padding.mkv -map 0:a:0 -f f32le samples/mkv-aac-padding.trim.f32
# HE-AAC: name.sbr.f32, decoded audio as FFmpeg gives it by default: at the SBR rate, without the encoder delay an MP4
# file's iTunSMPB tag gives (ADTS has none), and in stereo for a mono stream (FFmpeg's decoder assumes parametric
# stereo could come).
for f in samples/heaac-*.mp4 samples/heaacv2-*.mp4 samples/heaac-*.aac; do ff -i "$f" -f f32le "${f%.*}.sbr.f32"; done
# A stream naming FAAC: name.delay.f32, decoded audio as FFmpeg gives it, without FAAC's encoder delay.
for f in samples/*faac*.aac; do ff -i "$f" -f f32le "${f%.*}.delay.f32"; done
# More than two channels: name.stereo.f32, decoded audio as FFmpeg's -ac 2 downmixes it to stereo in float, by default
# (what the players give).
for f in samples/aac-5.1.mp4 samples/aac-7.1.mp4 samples/aac-adts-5.1-id3.aac samples/aac-adts-pce.aac samples/aac-fdk-pce.aac \
  samples/aac-3.0.aac samples/aac-mp4-3.0.mp4 samples/aac-4.0.aac samples/aac-adts-7.1.aac samples/aac-quad-pce.aac samples/wav-pcm-s16-6ch.wav samples/wav-pcm-quad.wav samples/wav-pcm-7.1.wav \
  samples/mkv-pcm-4ch.mkv samples/mkv-pcm-8ch.mkv; do
  ff -i "$f" -map 0:a:0 -ac 2 -f f32le "${f%.*}.stereo.f32"
done
# Opus 5.1 and 7.1 the same, decoded by libopus (FFmpeg's default Opus decoder is its own).
for f in samples/opus-ogg-5_1.opus samples/opus-ogg-7_1.opus; do
  ff -c:a libopus -i "$f" -map 0:a:0 -ac 2 -f f32le "${f%.*}.stereo.f32"
done
# Opus: name.opus.f32, every packet decoded whole by libopus (the reference implementation; no pre-skip dropped, MP4's
# edit list ignored), and name.opus.trim.f32, as FFmpeg gives it by default (the pre-skip dropped).
for f in samples/*.mp4 samples/*.mkv samples/*.webm samples/*.opus; do
  [ "$(ffprobe -v error -select_streams a:0 -show_entries stream=codec_name -of csv=p=0 "$f")" = opus ] || continue
  whole=(-flags2 +skip_manual)
  [[ $f == *.mp4 ]] && whole+=(-ignore_editlist 1)
  ff "${whole[@]}" -c:a libopus -i "$f" -map 0:a:0 -f f32le "${f%.*}.opus.f32"
  ff -c:a libopus -i "$f" -map 0:a:0 -f f32le "${f%.*}.opus.trim.f32"
done
# MP3: name.mp3.f32, every packet decoded whole (MP4: the edit list ignored), and name.mp3.trim.f32, as FFmpeg gives it
# by default (MP4: the edit list's priming skipped; Matroska: the end's DiscardPadding dropped; a raw .mp3: its LAME
# tag's delay and padding; AVI: every frame, in either layout). Raw .mp3 files' packets too, as FFmpeg's demuxer gives
# them (name.packets.framemd5). Suffixes of their own, since AacConformanceTests decodes every name.f32.
for f in samples/*.mp4 samples/*.mkv samples/*.mp3 samples/*.avi samples/*.wav; do
  [ "$(ffprobe -v error -select_streams a:0 -show_entries stream=codec_name -of csv=p=0 "$f")" = mp3 ] || continue
  [[ $f == *.mp4 ]] && ff -ignore_editlist 1 -i "$f" -map 0:a:0 -f f32le "${f%.*}.mp3.f32"
  ff -i "$f" -map 0:a:0 -f f32le "${f%.*}.mp3.trim.f32"
done
# PCM, IMA and Microsoft ADPCM: name.pcm.f32, name.ima.f32 and name.msadpcm.f32, the decoded audio as FFmpeg gives it
# (PcmDecoder's, ImaAdpcmDecoder's and MsAdpcmDecoder's values exactly), for the formats they decode.
for f in samples/*.avi samples/*.mp4 samples/*.mkv samples/*.wav; do
  case "$(ffprobe -v error -select_streams a:0 -show_entries stream=codec_name -of csv=p=0 "$f")" in
    pcm_u8 | pcm_s16le | pcm_s16be | pcm_s24le | pcm_s24be | pcm_s32le | pcm_s32be | pcm_f32le | pcm_f32be | pcm_f64le | pcm_f64be \
      | pcm_alaw | pcm_mulaw)
      ff -i "$f" -map 0:a:0 -f f32le "${f%.*}.pcm.f32" ;;
    adpcm_ima_wav) ff -i "$f" -map 0:a:0 -f f32le "${f%.*}.ima.f32" ;;
    adpcm_ms) ff -i "$f" -map 0:a:0 -f f32le "${f%.*}.msadpcm.f32" ;;
    adpcm_g726)
      # G.726: name.g726.f32 is the reference decoder's output (tools/g726-reference.py, G726Decoder's values exactly),
      # name.g726.ffmpeg.f32 FFmpeg's, which is not exact to the Recommendation and only close (G726DecoderTests).
      g726_codes=$(mktemp)
      ff -i "$f" -map 0:a:0 -c:a copy -f g726 "$g726_codes"
      python3 tools/g726-reference.py decode "$(($(ffprobe -v error -select_streams a:0 -show_entries stream=bit_rate -of csv=p=0 "$f") / 8000))" \
        be "$g726_codes" "${f%.*}.g726.f32"
      rm "$g726_codes"
      ff -i "$f" -map 0:a:0 -f f32le "${f%.*}.g726.ffmpeg.f32" ;;
  esac
done
# .wav files: packets as FFmpeg's wav demuxer gives them (name.packets.csv).
for f in samples/*.wav; do
  ffprobe -v error -show_packets -show_data_hash MD5 -show_entries packet=stream_index,pts,dts,duration,size,flags,data_hash \
    -of csv=p=0 "$f" > "${f%.wav}.packets.csv"
done
# Ogg Opus: packets as FFmpeg's demuxer gives them, with their skip-samples side data (the pre-skip and the end's trim).
for f in samples/*.opus; do
  ffprobe -v error -show_packets -show_data_hash MD5 -show_entries packet=stream_index,pts,dts,duration,size,flags,data_hash \
    -of csv=p=0 "$f" > "${f%.opus}.packets.csv"
done
# Raw MP3: packets as FFmpeg's demuxer gives them, and in .packets.csv with their skip-samples side data (the gapless
# trim at both ends).
for f in samples/*.mp3; do
  ff -copyts -i "$f" -c copy -f framemd5 "${f%.mp3}.packets.framemd5"
  ffprobe -v error -show_packets -show_data_hash MD5 -show_entries packet=stream_index,pts,dts,duration,size,flags,data_hash \
    -of csv=p=0 "$f" > "${f%.mp3}.packets.csv"
done

# name.audioframes.csv: the decoded audio frames as ffprobe lists them, by default (the edit list applied): FFmpeg's
# time base for the stream on the first line, then each frame's pts in it and its sample count; for AudioFrame.Pts. AAC
# only (not h264-mp3*).
for f in samples/*.mp4 samples/*.aac; do
  IFS=, read -r codec tb <<< "$(ffprobe -v error -select_streams a:0 -show_entries stream=codec_name,time_base -of csv=p=0 "$f")"
  if [ "$codec" = aac ]; then
    { echo "$tb"; ffprobe -v error -select_streams a:0 -show_entries frame=pts,nb_samples -of csv=p=0 "$f"; } > "${f%.*}.audioframes.csv"
  fi
done

# name.rtp and name.sdp: FFmpeg's RTP packetizer (RFC 6184, packetization-mode 1) on an H.264 sample, the packets
# recorded as sent (tools/rtp-record.py: a 16-bit length, then the packet; it fails on a missing packet), for
# RtpH264DepacketizerTests: depacketized, they must give back the MP4's samples NAL unit for NAL unit. h264-main-slices
# puts the parameter sets and small slices into STAP-A and sends single NAL units; h264-bench-720p cuts most slices into
# FU-A. The MP4's avcC goes to the SDP as sprop-parameter-sets (docs/decisions/2026-11-10-live-rtsp-h264.md).
# h264-b-motion has B pictures, sent in decoding order with their presentation times as RTP timestamps, which so don't
# rise from packet to packet: for LiveRtcpTests, where each frame shown must take its own picture's timestamp
# (docs/decisions/2026-11-15-live-rtcp.md, point 3).
port=5040
for f in samples/h264-main-slices.mp4 samples/h264-bench-720p.mp4 samples/h264-b-motion.mp4; do
  python3 tools/rtp-record.py "$port" "${f%.mp4}.rtp" &
  recorder=$!
  sleep 0.5
  ffmpeg -nostdin -hide_banner -loglevel error -y -i "$f" -an -c:v copy -f rtp -sdp_file "${f%.mp4}.sdp" "rtp://127.0.0.1:$port"
  wait "$recorder"
  port=$((port + 2))
done

# testsrc-stdhuff.rtp: FFmpeg's RFC 2435 packetizer on that AVI's JPEGs as they are (-c copy: RFC 2435 needs T.81's
# standard Huffman tables, which -huffman default wrote), type 1 (4:2:0) with Q 255 and the tables in every frame, for
# RtpJpegDepacketizerTests: each JPEG rebuilt from RTP must decode to what the AVI's decodes to. The other types come
# from GStreamer, committed in samples/gstreamer/ (tools/gst-jpeg-record.py; docs/decisions/2026-11-12-live-rtsp-jpeg.md).
python3 tools/rtp-record.py "$port" samples/testsrc-stdhuff.rtp &
recorder=$!
sleep 0.5
ffmpeg -nostdin -hide_banner -loglevel error -y -i samples/testsrc-stdhuff.avi -an -c:v copy -f rtp -sdp_file samples/testsrc-stdhuff.sdp "rtp://127.0.0.1:$port"
wait "$recorder"
port=$((port + 2))

# Audio over RTP, for RtpAudioDepacketizerTests and LiveRtspAudioTests (docs/decisions/2026-11-15-live-rtsp-audio.md):
# FFmpeg's RFC 3640 packetizer (MPEG4-GENERIC, mode AAC-hbr, the AudioSpecificConfig as the SDP's config=) on an AAC LC
# and an HE-AAC sample as they are, which puts several access units into a packet, and with -max_delay 0 one a packet
# (-single), as cameras send; and its RFC 3551 one on the G.711 .wav files: A-law mono as the static payload type 8
# with no a=rtpmap, μ-law stereo as "PCMU/8000/2". FFmpeg's encoder never writes an access unit larger than a packet,
# so fragments are hand-made in the tests.
# rtp-opus-*: its RFC 7587 one ("opus/48000/2", a packet an Opus packet) on three Opus samples: hybrid that turns into
# CELT, SILK stereo, and SILK with in-band FEC (LBRR frames, for a lost packet recovered from the next), for
# LiveRtspAudioTests.
# -latm: the AAC LC sample as LATM (RFC 6416's MP4A-LATM, -rtpflags latm: an access unit an audioMuxElement, one a
# packet, the StreamMuxConfig as the SDP's config=), for RtpLatmTests. Not the HE-AAC one: FFmpeg writes that config
# from the stream's rate and channels alone (AAC LC at 44.1 kHz for a 22.05 kHz core with SBR).
for spec in aac-stereo-48k.mp4:aac-stereo-48k: "aac-stereo-48k.mp4:aac-stereo-48k-single:-max_delay 0" heaac-stereo-44k.mp4:heaac-stereo-44k: \
  "aac-stereo-48k.mp4:aac-stereo-48k-latm:-rtpflags latm" \
  wav-alaw-codes.wav:wav-alaw-codes: wav-mulaw-codes.wav:wav-mulaw-codes: \
  opus-hybrid-fb.webm:rtp-opus-hybrid: opus-silk-wb-stereo.webm:rtp-opus-silk: opus-silk-fec.webm:rtp-opus-fec:; do
  IFS=: read -r input name options <<< "$spec"
  python3 tools/rtp-record.py "$port" "samples/$name.rtp" &
  recorder=$!
  sleep 0.5
  # shellcheck disable=SC2086
  ffmpeg -nostdin -hide_banner -loglevel error -y -i "samples/$input" -vn -c:a copy $options -f rtp -sdp_file "samples/$name.sdp" "rtp://127.0.0.1:$port"
  wait "$recorder"
  port=$((port + 2))
done

# G.726 over RTP (RFC 3551, 4.5.4; docs/decisions/2026-11-15-g726.md), for RtpG726Tests and LiveRtspAudioTests: FFmpeg's
# packetizer on the wav-g726-itu samples' codes at each rate, as they are ("AAL2-G726-32/8000": from each byte's most
# significant bit, rtp-aal2-g726-N) and repacked from the least significant ("G726-32/8000", rtp-g726-N), on a dynamic
# payload type; a packet holds up to 1024 bytes of whole codes.
g726_codes=$(mktemp)
g726_le=$(mktemp)
for bits in 2 3 4 5; do
  ff -i "samples/wav-g726-itu-$((8 * bits)).wav" -c:a copy -f g726 "$g726_codes"
  python3 tools/g726-reference.py repack "$bits" be "$g726_codes" "$g726_le"
  for spec in "g726:$g726_codes:rtp-aal2-g726" "g726le:$g726_le:rtp-g726"; do
    IFS=: read -r format input name <<< "$spec"
    name="samples/$name-$((8 * bits))"
    python3 tools/rtp-record.py "$port" "$name.rtp" &
    recorder=$!
    sleep 0.5
    ffmpeg -nostdin -hide_banner -loglevel error -y -f "$format" -code_size "$bits" -ar 8000 -i "$input" -c:a copy -f rtp -sdp_file "$name.sdp" "rtp://127.0.0.1:$port"
    wait "$recorder"
    port=$((port + 2))
  done
done
rm "$g726_codes" "$g726_le"

# Ambisonic Opus: family 3 from libopusenc (committed: tools/make-opus-ambisonics-samples.sh), copied after FFmpeg's
# references, which fail on it (FFmpeg 6.1 implements no mapping type 3); and the references of both families from
# libopus itself, through its multistream and projection decoders (name.opus.f32 and name.opus.trim.f32, full float).
cp samples/opus-ambisonics/*.opus samples/
for f in samples/opus-ambi-*.opus samples/opus-proj-*.opus; do python3 -I tools/opus-ambisonics-decode.py "$f"; done

echo "Samples and references written to samples/."
