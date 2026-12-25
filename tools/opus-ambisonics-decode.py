#!/usr/bin/env python3
"""Decodes an Ogg Opus file with libopus itself (its multistream decoder, or for channel mapping family 3 its
projection decoder, RFC 8486), through ctypes: the reference for the ambisonic samples, which FFmpeg's libopus wrapper
can't open in family 3. Writes name.opus.f32 (every packet whole, as `-flags2 +skip_manual` does) and name.opus.trim.f32
(the pre-skip dropped and the last page's granule position cutting the end, as FFmpeg does by default), interleaved
32-bit floats in the decoder's channel order (ACN for ambisonics). The OpusHead's output gain is applied, as FFmpeg's
libopus decoding applies it. Needs libopus (Ubuntu's libopus0, which ffmpeg depends on); no compiler.

  tools/opus-ambisonics-decode.py samples/name.opus
"""

import ctypes
import ctypes.util
import struct
import sys
from array import array


def ogg_packets(data):
    """The first logical stream's packets and its last granule position (RFC 3533)."""
    packets, pending, serial, last_granule, at = [], b"", None, -1, 0
    while at + 27 <= len(data):
        if data[at:at + 4] != b"OggS":
            raise SystemExit("not an Ogg page at %d" % at)
        granule, page_serial = struct.unpack_from("<qI", data, at + 6)
        segments = data[at + 26]
        lacing = data[at + 27:at + 27 + segments]
        body = at + 27 + segments
        if serial is None:
            serial = page_serial
        if page_serial == serial:
            offset = body
            for lace in lacing:
                pending += data[offset:offset + lace]
                offset += lace
                if lace < 255:
                    packets.append(pending)
                    pending = b""
            if granule >= 0:
                last_granule = granule
        at = body + sum(lacing)
    return packets, last_granule


def main(path):
    data = open(path, "rb").read()
    packets, last_granule = ogg_packets(data)
    head = packets[0]
    if head[:8] != b"OpusHead":
        raise SystemExit("no OpusHead")
    channels, pre_skip, gain, family = head[9], struct.unpack_from("<H", head, 10)[0], struct.unpack_from("<h", head, 16)[0], head[18]
    streams, coupled = (head[19], head[20]) if family != 0 else (1, 1 if channels == 2 else 0)
    lib = ctypes.CDLL(ctypes.util.find_library("opus") or "libopus.so.0")
    error = ctypes.c_int()
    if family == 3:
        matrix = head[21:21 + 2 * channels * (streams + coupled)]
        lib.opus_projection_decoder_create.restype = ctypes.c_void_p
        decoder = lib.opus_projection_decoder_create(48000, channels, streams, coupled, matrix, len(matrix), ctypes.byref(error))
        decode = lib.opus_projection_decode_float
    else:
        mapping = head[21:21 + channels] if family != 0 else bytes(range(channels))
        lib.opus_multistream_decoder_create.restype = ctypes.c_void_p
        decoder = lib.opus_multistream_decoder_create(48000, channels, streams, coupled, mapping, ctypes.byref(error))
        decode = lib.opus_multistream_decode_float
    if not decoder or error.value != 0:
        raise SystemExit("libopus refused the header: %d" % error.value)
    decode.argtypes = [ctypes.c_void_p, ctypes.c_char_p, ctypes.c_int, ctypes.c_void_p, ctypes.c_int, ctypes.c_int]

    scale = 10 ** (gain / (20.0 * 256))
    pcm = (ctypes.c_float * (5760 * channels))()
    whole = array("f")
    for packet in packets[2:]:
        count = decode(decoder, packet, len(packet), pcm, 5760, 0)
        if count < 0:
            raise SystemExit("libopus failed on a packet: %d" % count)
        whole.extend(pcm[i] * scale if gain else pcm[i] for i in range(count * channels))

    stem = path[:-len(".opus")]
    with open(stem + ".opus.f32", "wb") as f:
        whole.tofile(f)
    end = min(len(whole) // channels, last_granule) if last_granule >= 0 else len(whole) // channels
    with open(stem + ".opus.trim.f32", "wb") as f:
        whole[pre_skip * channels:end * channels].tofile(f)


if __name__ == "__main__":
    main(sys.argv[1])
