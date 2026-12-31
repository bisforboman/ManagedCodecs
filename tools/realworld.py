#!/usr/bin/env python3
"""Decodes real public films (Blender's open movies, CC-BY: real H.264 and AAC from real encoders, where every sample
in samples/ is a test pattern, and cameras' own MJPEG from archive.org) with mcdec and with FFmpeg, and fails unless every video frame is identical and the
audio is within 2^-17, the conformance tests' tolerance. It also probes each film and makes its thumbnail
(ManagedCodecs.Thumbnails, mcdec --thumbnail) and fails unless the facts are ffprobe's and the thumbnail is within
the tests' band of FFmpeg's scaler at the same size and time. The films are pinned by SHA-256 and cached in
samples/realworld/ (gitignored).

MXF files from writers other than FFmpeg (PACKET_FILES, issue #469) carry codecs this library mostly only names, so
they are compared packet by packet instead (mcdec --packets against ffprobe): the streams' facts, and every packet's
size, MD5 and times. A large one is read by an HTTP range, its first megabytes, as a file cut short.

Usage (from the repository root, after a Release build of tools/ManagedCodecs.Cli):
  tools/realworld.py [name ...] [--report realworld.md]
  tools/realworld.py --list
"""

import argparse
import fractions
import hashlib
import json
import os
import subprocess
import sys
import time
import urllib.error
import urllib.request
import zipfile

import numpy as np

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
CACHE = os.path.join(ROOT, "samples", "realworld")
MCDEC = os.path.join(ROOT, "tools", "ManagedCodecs.Cli", "bin", "Release", "net10.0", "mcdec.dll")
TOLERANCE = 2.0 ** -17
# The thumbnail's band: the tests' (tests/ManagedCodecs.Tests/Thumbnails/RgbaImageTests.cs, x64), FFmpeg's fast YUV to
# RGB path 0 to 3 levels below ours and its area scaler at most 1 above, but one level wider below. Caminandes (BT.709,
# 1920x1080 to 480x270) reaches 4 at 44 of its 388800 values, the same frame: against the exact conversion and average,
# ours is within 0.97 and FFmpeg's up to 3.26 below (2.94 at full size), so the rounded gap reaches 4.
FFMPEG_BELOW = 4
FFMPEG_ABOVE = 1
SCALE = "area+accurate_rnd+full_chroma_int+full_chroma_inp"

# name: (url, sha256, what it is). Add a line (download once, `sha256sum` it) and a matrix entry in realworld.yml. A
# film served in a .zip is extracted (the archive's one file); its SHA-256 is the film's, not the archive's.
FILMS = {
    "sintel_trailer-1080p.mp4": (
        "https://download.blender.org/durian/trailer/sintel_trailer-1080p.mp4",
        "34bbd52a4b89fdf63c8ace50b268da26653a59508288100cd3c23de276db7931",
        "Sintel's trailer: 1920x1080 H.264 High, 52 s, stereo AAC LC from FAAC 1.26.1"),
    "elephantsdream-480-h264-st-aac.mov": (
        "https://download.blender.org/ED/elephantsdream-480-h264-st-aac.mov",
        "a7dbacae5fa2bc345dbd7b10588575f3e2bba36012e9a93df5346467053b0634",
        "Elephants Dream, the whole film: 480x270 H.264 Main in an Apple MOV, 11 minutes, stereo AAC (in a 'wave' box), negative composition offsets"),
    "tears_of_steel_720p.mov": (
        "https://download.blender.org/demo/movies/ToS/tears_of_steel_720p.mov",
        "efa9062d9cdb7a338e40ad530dfdf234806743f29ae6a1a136b97ece4e588e8f",
        "Tears of Steel, the whole film: 1280x534 H.264 Main in a MOV, 12 minutes, live action, MP3 audio (LAME, 192 kbit/s joint stereo)"),
    "caminandes_gran_dillama.mp4": (
        "https://download.blender.org/demo/movies/caminandes_gran_dillama.mp4.zip",
        "468e6743c674689a728726bbe4bb4b2a65bd8702a89f021af26a8bb4d450eebd",
        "Caminandes 2: 1920x1080 H.264 High from MainConcept, 2.5 minutes, CABAC, B pictures, explicit weights in P slices, four PPS, stereo AAC LC at 48 kHz"),
    "BigBuckBunny_640x360.m4v": (
        "https://download.blender.org/peach/bigbuckbunny_movies/BigBuckBunny_640x360.m4v.zip",
        "738e2f999860553d056dd79c952f58f63cbb73892a57c72342ce9e5330d9d2d7",
        "Big Buck Bunny, the whole film: 640x360 H.264 Constrained Baseline from Apple, 10 minutes, two slices a picture, deblocking off, 640x359 in its sample entry (FFmpeg crops to it), stereo AAC LC at 44.1 kHz first"),
    "BigBuckBunny_320x180.mp4": (
        "https://download.blender.org/peach/bigbuckbunny_movies/BigBuckBunny_320x180.mp4.zip",
        "f78f39603e6774907f2faafabf26a667f4a6fc31769ec304a8a8f7c62d280508",
        "Big Buck Bunny, the whole film: 320x180 H.264 Constrained Baseline muxed by FFmpeg in 2008 (Lavf52), 10 minutes, deblocking off, stereo AAC LC at 48 kHz"),
    # Cameras' own MJPEG, not FFmpeg's: the films above are all H.264. Each item's licence is on its archive.org page;
    # the files are only downloaded here, never redistributed.
    "lucy_loop_mjpeg.avi": (
        "https://archive.org/download/MarcCanterLucyLoop/JUly4_003.avi",
        "9e2b696601ba5396e5cdb7a760facbdcac07eb95bfd00b24ff913e0a0cf37e8c",
        "A digital camera's AVI (CC BY-SA 2.5): 320x240 MJPEG 4:2:2 at 15 frames a second, 97 s, 8-bit PCM audio at 11 kHz"),
    "spinning_skull_mjpeg.avi": (
        "https://archive.org/download/Flickr-5946839923/The_Deadly_Spinning_Skull-5946839923.avi",
        "d259c2ad9cbf0270a4e3bac6a97dbea29604ee1b35b94fc1471981a841e54b57",
        "A digital camera's AVI (CC BY 2.0): 640x480 MJPEG 4:2:2 at 30 frames a second, 37 s, 8-bit PCM audio at 11 kHz"),
    "canon_mvi_5143_mjpeg.avi": (
        "https://archive.org/download/Flickr-3688286227/mvi_5143.avi-3688286227.avi",
        "923231c3e2436ee36921d77c84bd96b5f83d35b88f4968dd53339684bb608b51",
        "A Canon PowerShot's MVI AVI (CC BY-NC-ND 2.0): 640x480 MJPEG 4:2:2 at 30 frames a second, 31 s, 16-bit PCM audio"),
    "nikon_dscn0520_mjpeg.mov": (
        "https://archive.org/download/CassandraDuganOurLazyCats/DSCN0520.MOV",
        "9705257be90dc1ad8b185609b90575f54d7a57a379567c1d97f1a419f7b07f57",
        "A Nikon Coolpix's QuickTime file (CC BY-NC-SA 2.0): 320x240 MJPEG 4:2:2 ('jpeg') at 15 frames a second, 33 s, no audio, a 'pnot' preview box first"),
    # MPEG-2 not from FFmpeg's encoder (docs/conformance.md, MPEG-2).
    "canon_hv30_hdv_1080p.mov": (
        "https://archive.org/download/testHD1080p_archive/haight_sanfrancisco24fps1080p.mov",
        "e9cb7cec302a40f1038c1708f67d94aa2b11c51ff1116873ed3c9d708a737669",
        "A Canon HV30's HDV in a MOV (CC BY-NC-SA 3.0): 1440x1080 MPEG-2 ('hdv6') at 23.976, 42 s, open groups, stereo 16-bit PCM"),
    "copying_is_not_theft_hdv_720p.mov": (
        "https://archive.org/download/CopyingIsNotTheft-ScratchTrack1280X720Hdv/Copying_Is_Not_Theft_720HDV.mov",
        "ffbca27d3e08244dbbd2a4c523f6cdb57a9e3bf97c0d02aa2b6c4e23ad200b0a",
        "Nina Paley's animation as HDV in a MOV (CC BY-SA 3.0): 1280x720 MPEG-2 ('hdv4') at 23.976, 60 s, mono 16-bit PCM"),
}

# name: (url, pin, bytes, what it is). MXF files not written by FFmpeg, compared packet by packet (compare_packets).
# The pin is "sha1:..." (archive.org lists each file's SHA-1) or a SHA-256; bytes is None for the whole file, else how
# many of its first bytes are read (an HTTP range: the file is then one cut short, and the pin is those bytes').
# The files are only downloaded here, never redistributed.
PACKET_FILES = {
    "hamburger_16bit_mono.mxf": (
        "https://archive.org/download/mxfburger/hamburger_16bit_mono.mxf",
        "sha1:e1ac0324cc72801d95dfe2b8c4edbd8c07a69d1d", None,
        "A drive-in cinema advertisement (Public Domain Mark), 9 s, mono 16-bit sound"),
    "hamburger_24bit_5.1.mxf": (
        "https://archive.org/download/mxfburger/hamburger_24bit_5.1.mxf",
        "sha1:c527eef437565004b1073deb2934e979d30be57d", None,
        "The same advertisement with 5.1 24-bit sound"),
    "nasa_russian_eva_44.mxf": (
        "https://archive.org/download/Russian-EVA-44-VR-Lab-Animation_613184.mxf/Russian-EVA-44-VR-Lab-Animation_613184.mxf",
        "9aa9bba1fbb7fcb55f4b7f897634f204629c436153e54f9f232741127a2c21b1", 32 << 20,
        "NASA's broadcast file (jsc-pao-video-collection, a US government work), its first 32 MiB of 2.6 GB"),
    "nasa_crew7_4k_h264.mxf": (
        "https://archive.org/download/jsc-pao-video-collection/jsc2023m000150_Meet_Andreas_Mogensen_Crew-7_Pilot_3_Minute.mxf",
        "1867848bfb3884db3cb40c4453d0072cf00927216193a87b5f2c4bfdc3c79977", 48 << 20,
        "NASA's broadcast master of the same collection, its first 48 MiB of 12 GB: 3840x2160 H.264 at 59.94, eight mono 24-bit sound tracks"),
}


def fail(message):
    print(f"::error::{message}" if os.environ.get("GITHUB_ACTIONS") else message, file=sys.stderr)
    sys.exit(1)


def sha256(path):
    digest = hashlib.sha256()
    with open(path, "rb") as f:
        while chunk := f.read(1 << 20):
            digest.update(chunk)
    return digest.hexdigest()


def digest_of(path, algorithm):
    digest = hashlib.new(algorithm)
    with open(path, "rb") as f:
        while chunk := f.read(1 << 20):
            digest.update(chunk)
    return digest.hexdigest()


def fetch(name):
    if name in PACKET_FILES:
        url, pinned, limit, _ = PACKET_FILES[name]
    else:
        (url, pinned, _), limit = FILMS[name], None
    path = os.path.join(CACHE, name)
    if not os.path.exists(path):
        os.makedirs(CACHE, exist_ok=True)
        headers = {"User-Agent": "ManagedCodecs real-world check"}
        if limit:
            headers["Range"] = f"bytes=0-{limit - 1}"
        request = urllib.request.Request(url, headers=headers)
        for attempt in range(1, 5):
            print(f"downloading {url}" + (f" (try {attempt})" if attempt > 1 else ""), flush=True)
            try:
                with urllib.request.urlopen(request, timeout=60) as response, open(path + ".part", "wb") as out:
                    left = limit
                    while (left is None or left > 0) and (chunk := response.read(min(1 << 20, left or 1 << 20))):
                        out.write(chunk)
                        left = None if left is None else left - len(chunk)
                if url.endswith(".zip"):
                    with zipfile.ZipFile(path + ".part") as archive, archive.open(archive.namelist()[0]) as film, \
                            open(path + ".film", "wb") as out:
                        while chunk := film.read(1 << 20):
                            out.write(chunk)
                    os.replace(path + ".film", path)
                    os.remove(path + ".part")
                else:
                    os.replace(path + ".part", path)
                break
            except (urllib.error.URLError, OSError, zipfile.BadZipFile) as e:
                if attempt == 4:
                    fail(f"{name}: download failed: {e}")
                time.sleep(10 * attempt)
    algorithm, _, expected = pinned.rpartition(":")
    actual = digest_of(path, algorithm or "sha256")
    if not pinned:
        # Not pinned yet (a file no session could download): the log gives the digest to pin.
        print(f"{name}: not pinned; {os.path.getsize(path)} bytes, SHA-256 {actual}", flush=True)
    elif actual != expected:
        os.remove(path)
        fail(f"{name}: {algorithm or 'sha256'} {actual}, expected {expected}")
    return path


def ffmpeg(*args):
    result = subprocess.run(["ffmpeg", "-v", "error", "-nostdin", *args], capture_output=True, check=False)
    if result.returncode != 0:
        fail(f"ffmpeg {' '.join(args)} failed:\n{result.stderr.decode(errors='replace')}")
    return result.stdout


def compare_thumbnail(path, work):
    """The probe and thumbnail cell of a film's line, and whether they matched."""
    raw = os.path.join(work, "thumbnail.rgba")
    run = subprocess.run(["dotnet", MCDEC, "--thumbnail", path, raw], capture_output=True, text=True, check=False)
    if run.returncode != 0:
        return f"mcdec --thumbnail failed: {run.stderr.strip().splitlines()[-1] if run.stderr.strip() else run.returncode}", False
    # "thumbnail WxH at T, probe D WxH rotation R fps F audio RATE CHANNELS timecode TC", times in ticks (100 ns).
    words = run.stdout.split()
    width, height = map(int, words[1].split("x"))
    duration = int(words[5]) / 1e7
    coded = tuple(map(int, words[6].split("x")))
    rotation, fps, rate, channels = int(words[8]), float(words[10]), int(words[12]), int(words[13])
    timecode = words[15]

    probe = json.loads(ffprobe(path))
    video = next(s for s in probe["streams"] if s["codec_type"] == "video")
    audio = next((s for s in probe["streams"] if s["codec_type"] == "audio"), None)
    num, den = map(int, video["avg_frame_rate"].split("/"))
    side = next((d for d in video.get("side_data_list", []) if "rotation" in d), {})
    problems = []
    if abs(duration - float(probe["format"]["duration"])) > 1.5e-6:
        problems.append(f"duration {duration} against ffprobe's {probe['format']['duration']}")
    if coded != (video["width"], video["height"]):
        problems.append(f"size {coded} against ffprobe's {video['width']}x{video['height']}")
    if rotation != int(side.get("rotation", 0)) % 360:
        problems.append(f"rotation {rotation} against ffprobe's {side.get('rotation', 0)}")
    if den and abs(fps - num / den) > 1e-6:
        problems.append(f"{fps} frames a second against ffprobe's average {video['avg_frame_rate']}")
    if audio and (rate, channels) != (int(audio["sample_rate"]), audio["channels"]):
        problems.append(f"audio {rate} Hz {channels} channels against ffprobe's {audio['sample_rate']} {audio['channels']}")
    if any(name in probe["format"]["format_name"] for name in ("mov", "mxf")):  # Matroska's and AVI's aren't read
        theirs = video.get("tags", {}).get("timecode") or probe["format"].get("tags", {}).get("timecode", "none")
        if timecode != theirs:
            problems.append(f"timecode {timecode} against ffprobe's {theirs}")
    if problems:
        return "probe: " + "; ".join(problems), False

    if coded[0] % 2 or coded[1] % 2:
        # FFmpeg's scaler leaves its fast path at an odd size and interpolates chroma (make-samples.sh, thumb.rgba).
        return f"probe as ffprobe; thumbnail {width}x{height} not compared (odd size {coded[0]}x{coded[1]})", True

    # The time VideoThumbnail takes by default: 10% in, at most 10 s, from the file's start (ffmpeg -ss counts so too).
    at = min(round(duration * 1e7) // 10, 10 * 10**7) / 1e7
    theirs = np.frombuffer(ffmpeg("-ss", f"{at:.7f}", "-i", path, "-map", "0:v:0", "-frames:v", "1", "-vf",
                                  f"format=rgba,scale={width}:{height}:flags={SCALE},format=rgba", "-f", "rawvideo", "-"), dtype=np.uint8)
    ours = np.fromfile(raw, dtype=np.uint8)
    os.remove(raw)
    if len(ours) != len(theirs):
        return f"thumbnail {len(ours)} bytes, FFmpeg's {len(theirs)}", False
    below = ours.astype(np.int16) - theirs.astype(np.int16)
    if below.max() > FFMPEG_BELOW or below.min() < -FFMPEG_ABOVE:
        return f"thumbnail {width}x{height} at {at} s: FFmpeg {int(below.max())} below to {int(-below.min())} above ours", False
    return f"probe as ffprobe; thumbnail {width}x{height} at {at} s within the band", True


def ffprobe(path):
    entries = ("format=duration,start_time,format_name:stream=codec_type,width,height,avg_frame_rate,sample_rate,channels"
               ":stream_side_data=rotation:stream_tags=timecode:format_tags=timecode")
    result = subprocess.run(["ffprobe", "-v", "error", "-of", "json", "-show_entries", entries, path],
                            capture_output=True, check=False)
    if result.returncode != 0:
        fail(f"ffprobe {path} failed:\n{result.stderr.decode(errors='replace')}")
    return result.stdout


def compare(name, work):
    """A report line, and whether the film matched."""
    path = fetch(name)
    prefix = os.path.join(work, name)
    run = subprocess.run(["dotnet", MCDEC, "--dump", path, prefix], capture_output=True, text=True, check=False)
    if run.returncode != 0:
        return f"| `{name}` | mcdec failed | {run.stderr.strip().splitlines()[-1] if run.stderr.strip() else run.returncode} | | |", False
    print(run.stdout.strip(), flush=True)

    ok = True
    video = "no video decoder"
    if os.path.exists(prefix + ".video.md5"):
        ours = open(prefix + ".video.md5", encoding="ascii").read().split()
        lines = ffmpeg("-i", path, "-map", "0:v:0", "-fps_mode", "passthrough", "-f", "framemd5", "-").decode().splitlines()
        theirs = [line.split(",")[5].strip() for line in lines if line and not line.startswith("#")]
        first = next((i for i, (a, b) in enumerate(zip(ours, theirs)) if a != b), None)
        if first is None and len(ours) == len(theirs):
            video = f"{len(ours)} frames identical"
        else:
            ok = False
            video = f"ours {len(ours)} frames, FFmpeg's {len(theirs)}" + (f", first different: frame {first}" if first is not None else "")

    audio = "no audio decoder"
    if os.path.exists(prefix + ".audio.f32"):
        ours = np.fromfile(prefix + ".audio.f32", dtype="<f4")
        theirs = np.frombuffer(ffmpeg("-i", path, "-map", "0:a:0", "-f", "f32le", "-"), dtype="<f4")
        common = min(len(ours), len(theirs))
        largest = float(np.abs(ours[:common] - theirs[:common]).max()) if common else 0.0
        if len(ours) == len(theirs) and largest <= TOLERANCE:
            audio = f"{len(ours)} values within {largest:.2g}"
        else:
            ok = False
            audio = f"ours {len(ours)} values, FFmpeg's {len(theirs)}; largest difference {largest:.3g}"
        os.remove(prefix + ".audio.f32")

    thumbnail, thumbnail_ok = compare_thumbnail(path, work)
    ok &= thumbnail_ok
    return f"| `{name}` | {'match' if ok else '**differs**'} | {video} | {audio} | {thumbnail} |", ok


def ffprobe_packets(path):
    """ffprobe's streams (as the header says, nothing decoded) and packets as FFmpeg's demuxer itself gives them."""
    def run(*args):
        result = subprocess.run(["ffprobe", "-v", "error", *args, path], capture_output=True, text=True, check=False)
        # A file cut short ends in an error after its last packet; what was printed until then still counts.
        if result.returncode != 0 and not result.stdout:
            fail(f"ffprobe {path} failed:\n{result.stderr}")
        return result.stdout

    streams = json.loads(run("-nofind_stream_info", "-of", "json", "-show_entries",
                             "stream=index,codec_type,codec_name,sample_rate,channels,time_base,duration_ts"))["streams"]
    # +nofillin+noparse: without what libavformat fills in or its parsers cut (src/ManagedCodecs.Containers/CLAUDE.md).
    packets = []
    for line in run("-fflags", "+nofillin+noparse", "-show_packets", "-show_data_hash", "MD5", "-show_entries",
                    "packet=stream_index,pts,dts,size,data_hash", "-of", "csv=p=0").splitlines():
        fields = line.split(",")
        if len(fields) >= 5 and fields[0].isdigit():
            number = lambda text: None if text == "N/A" else int(text)
            packets.append((int(fields[0]), number(fields[1]), number(fields[2]), int(fields[3]), fields[4].removeprefix("MD5:")))
    # By default: the keyframe flags and durations libavformat adds (its parsers' and its intra-only rule; the
    # demuxer itself gives none), as make-samples.sh's .packets.csv has them for MxfConformanceTests.
    parsed = []
    for line in run("-show_packets", "-show_data_hash", "MD5", "-show_entries",
                    "packet=stream_index,duration,size,flags,data_hash", "-of", "csv=p=0").splitlines():
        fields = line.split(",")
        if len(fields) >= 5 and fields[0].isdigit():
            parsed.append((int(fields[0]), None if fields[1] == "N/A" else int(fields[1]), int(fields[2]),
                           fields[3].startswith("K"), fields[4].removeprefix("MD5:")))
    return streams, packets, parsed


def compare_packets(path):
    """
    What differs between mcdec's packets of the video and first audio stream and FFmpeg's demuxer's, as a list of
    problems (empty: they match), and a summary. Compared: the codec's name, the audio's rate and channels, the number
    of packets, each one's size and MD5, and its pts and dts where FFmpeg's demuxer gives one (it gives none where it
    reads no index: MxfConformanceTests), as times, each side's ticks by its own time base. A file cut short ends in a
    partial packet, which both give. Each stream's duration against the header's as ffprobe reads it (duration_ts,
    where it gives one), and each packet's keyframe flag and duration against ffprobe's default listing, where
    libavformat adds them, wherever that listing holds the same packets (its parsers can cut a partial one).
    """
    run = subprocess.run(["dotnet", MCDEC, "--packets", path], capture_output=True, text=True, check=False)
    if run.returncode != 0:
        return [f"mcdec --packets failed: {run.stderr.strip().splitlines()[-1] if run.stderr.strip() else run.returncode}"], ""
    ours_streams = {}
    ours = {}
    for line in run.stdout.splitlines():
        if line.startswith("stream "):
            _, index, kind, codec, *facts, base, duration = line.split()
            ours_streams[kind] = (int(index), codec, facts, fractions.Fraction(base), int(duration))
            ours[int(index)] = []
        elif line:
            index, pts, dts, duration, size, flag, md5 = line.split(",")
            ours[int(index)].append((int(pts), int(dts), int(size), md5, flag == "K", int(duration)))

    streams, packets, parsed = ffprobe_packets(path)
    problems = []
    summary = []
    for kind in ("video", "audio"):
        theirs_stream = next((s for s in streams if s["codec_type"] == kind), None)
        if kind not in ours_streams:
            if theirs_stream is not None:
                problems.append(f"no {kind} stream, FFmpeg has {theirs_stream['codec_name']}")
            continue
        index, codec, facts, base, own_duration = ours_streams[kind]
        if theirs_stream is None:
            problems.append(f"{kind} stream {codec}, FFmpeg has none")
            continue
        if {"rdd36": "prores", "mpeg2": "mpeg2video"}.get(codec.lower(), codec.lower()) != theirs_stream["codec_name"]:
            problems.append(f"{kind} codec {codec}, FFmpeg's {theirs_stream['codec_name']}")
        if kind == "audio" and facts != [theirs_stream["sample_rate"], str(theirs_stream["channels"])]:
            problems.append(f"audio {' '.join(facts)}, FFmpeg's {theirs_stream['sample_rate']} {theirs_stream['channels']}")
        their_base = fractions.Fraction(theirs_stream["time_base"])
        if "duration_ts" in theirs_stream and own_duration * base != theirs_stream["duration_ts"] * their_base:
            problems.append(f"{kind} lasts {own_duration} x {base}, FFmpeg's {theirs_stream['duration_ts']} x {their_base}")
        theirs = [p[1:] for p in packets if p[0] == theirs_stream["index"]]
        mine = ours[index]
        timed = 0
        if len(mine) != len(theirs):
            problems.append(f"{kind}: {len(mine)} packets, FFmpeg's {len(theirs)}")
        for i, ((pts, dts, size, md5, _, _), (their_pts, their_dts, their_size, their_md5)) in enumerate(zip(mine, theirs)):
            if (size, md5) != (their_size, their_md5):
                problems.append(f"{kind} packet {i}: {size} bytes {md5}, FFmpeg's {their_size} bytes {their_md5}")
                break
            wrong = [f"{what} {own} x {base}, FFmpeg's {their} x {their_base}"
                     for what, own, their in (("pts", pts, their_pts), ("dts", dts, their_dts))
                     if their is not None and own * base != their * their_base]
            if wrong:
                problems.append(f"{kind} packet {i}: {'; '.join(wrong)}")
                # The times around it, for the log: ours, then FFmpeg's demuxer's.
                for j in range(max(0, i - 2), min(len(mine), len(theirs), i + 14)):
                    print(f"  {kind} packet {j}: pts {mine[j][0]} dts {mine[j][1]}; FFmpeg's pts {theirs[j][0]} dts {theirs[j][1]}", flush=True)
                break
            timed += their_pts is not None

        # Keyframes and durations, where the default listing holds the same packets.
        flagged = [p[1:] for p in parsed if p[0] == theirs_stream["index"]]
        flags = "keyframes and durations not compared (FFmpeg's parsers cut the packets otherwise)"
        if [(p[2], p[3]) for p in mine] == [(p[1], p[3]) for p in flagged]:
            keyframes = sum(p[4] for p in mine)
            flags = f"{keyframes} keyframes and the durations as FFmpeg's"
            for i, ((_, _, _, _, key, duration), (their_duration, _, their_key, _)) in enumerate(zip(mine, flagged)):
                if key != their_key or (their_duration is not None and duration * base != their_duration * their_base):
                    problems.append(f"{kind} packet {i}: keyframe {key}, duration {duration}; FFmpeg's {their_key}, {their_duration}")
                    flags = "keyframes or durations differ"
                    break
        summary.append(f"{kind} {codec}: {len(mine)} packets ({timed} with FFmpeg's times; {flags})")
    others = len(streams) - sum(1 for kind in ("video", "audio") if any(s["codec_type"] == kind for s in streams))
    if others:
        summary.append(f"{others} more streams in FFmpeg's reading, not compared")
    return problems, "; ".join(summary)


def compare_packet_file(name):
    """A report line for a PACKET_FILES entry, and whether it matched."""
    problems, summary = compare_packets(fetch(name))
    print(f"{name}: {summary}", flush=True)
    for problem in problems:
        print(f"{name}: {problem}", flush=True)
    return f"| `{name}` | {'match' if not problems else '**differs**'} | {summary} | {'; '.join(problems)} |", not problems


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("names", nargs="*", help="films to check (default: all)")
    parser.add_argument("--list", action="store_true")
    parser.add_argument("--work", default=os.path.join(CACHE, "work"))
    parser.add_argument("--report", help="Markdown table to write")
    parser.add_argument("--packets", metavar="FILE", action="append",
                        help="compare a local file's packets with ffprobe's instead (to try the comparison on samples/*.mxf)")
    args = parser.parse_args()
    if args.list:
        for name, (url, _, what) in FILMS.items():
            print(f"{name}: {what} ({url})")
        for name, (url, _, _, what) in PACKET_FILES.items():
            print(f"{name}: {what} ({url})")
        return
    if args.packets:
        failed = False
        for path in args.packets:
            problems, summary = compare_packets(path)
            print(f"{os.path.basename(path)}: {summary}" + "".join(f"\n  {p}" for p in problems))
            failed |= bool(problems)
        sys.exit(1 if failed else 0)

    names = args.names or [*FILMS, *PACKET_FILES]
    unknown = [n for n in names if n not in FILMS and n not in PACKET_FILES]
    if unknown:
        fail(f"unknown films: {', '.join(unknown)} (--list shows them)")
    os.makedirs(args.work, exist_ok=True)
    lines = []
    all_ok = True
    films = [n for n in names if n in FILMS]
    if films:
        lines += ["| Film | Result | Video | Audio | Probe and thumbnail |", "| --- | --- | --- | --- | --- |"]
    for name in films:
        line, ok = compare(name, args.work)
        lines.append(line)
        all_ok &= ok
    packet_files = [n for n in names if n in PACKET_FILES]
    if packet_files:
        lines += ["" if films else None, "| File | Result | Packets | Differences |", "| --- | --- | --- | --- |"]
    for name in packet_files:
        line, ok = compare_packet_file(name)
        lines.append(line)
        all_ok &= ok
    report = "\n".join(line for line in lines if line is not None) + "\n"
    print(report)
    if args.report:
        with open(args.report, "w", encoding="utf-8") as out:
            out.write(report)
    if not all_ok:
        fail("some films differ from FFmpeg (table above)")


if __name__ == "__main__":
    main()
