#!/usr/bin/env python3
"""Encodes interleaved 32-bit float PCM at 48 kHz from stdin into an Ogg Opus file with libopusenc (libopus's own Ogg
encoder), in the channel mapping family given: 3 is RFC 8486's projection (ambisonics through a demixing matrix in the
OpusHead), which FFmpeg's libopus encoder can't write. Through ctypes: needs libopusenc (Ubuntu's libopusenc0), no
compiler. tools/make-opus-ambisonics-samples.sh runs it.

  ... | tools/opus-ambisonics-encode.py out.opus <channels> <family> <bit rate>
"""

import ctypes
import ctypes.util
import sys
from array import array


def main(out, channels, family, bitrate):
    lib = ctypes.CDLL(ctypes.util.find_library("opusenc") or "libopusenc.so.0")
    lib.ope_comments_create.restype = ctypes.c_void_p
    lib.ope_encoder_create_file.restype = ctypes.c_void_p
    lib.ope_encoder_create_file.argtypes = [ctypes.c_char_p, ctypes.c_void_p, ctypes.c_int, ctypes.c_int, ctypes.c_int, ctypes.POINTER(ctypes.c_int)]
    lib.ope_encoder_ctl.argtypes = [ctypes.c_void_p, ctypes.c_int, ctypes.c_int]
    lib.ope_encoder_write_float.argtypes = [ctypes.c_void_p, ctypes.c_void_p, ctypes.c_int]
    lib.ope_encoder_drain.argtypes = [ctypes.c_void_p]
    lib.ope_encoder_destroy.argtypes = [ctypes.c_void_p]
    pcm = array("f")
    pcm.frombytes(sys.stdin.buffer.read())
    error = ctypes.c_int()
    encoder = lib.ope_encoder_create_file(out.encode(), lib.ope_comments_create(), 48000, channels, family, ctypes.byref(error))
    if not encoder:
        raise SystemExit("libopusenc refused: %d" % error.value)
    if lib.ope_encoder_ctl(encoder, 4002, bitrate) != 0:  # OPUS_SET_BITRATE
        raise SystemExit("libopusenc refused the bit rate")
    buffer = (ctypes.c_float * len(pcm)).from_buffer(pcm)
    lib.ope_encoder_write_float(encoder, buffer, len(pcm) // channels)
    lib.ope_encoder_drain(encoder)
    lib.ope_encoder_destroy(encoder)


if __name__ == "__main__":
    main(sys.argv[1], int(sys.argv[2]), int(sys.argv[3]), int(sys.argv[4]))
