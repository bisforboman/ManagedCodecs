# An MPEG-2 video decoder (2026-12-31)

The owner's choice of what to build next (2026-12-31), and so are the four decisions below marked as such.

## What it is for

MPEG-2 is the video of D-10 (IMX) and XDCAM in MXF, of HDV and XDCAM EX in QuickTime, of DVDs and of much archived
broadcast. The containers here already read it by name and had no decoder for it.

## Decisions

- **Scope (the owner's):** the containers that are read already, MXF, Matroska, MP4/MOV and AVI. Program and transport
  streams (`.mpg`, `.vob`, `.ts`) would be demuxers of their own, a later issue.
- **MPEG-1 video is refused by name (the owner's)**, with `NotSupportedException`: it has a coefficient escape, a mismatch
  control and D pictures of its own. It can be added to the same decoder without changing its API.
- **Package (the owner's):** `ManagedCodecs.Mpeg2` with `Mpeg2Decoder`, and `CodecIds.Mpeg2`.
- **Patents (the owner's decision, on what is below):** built, with a note in the README.
  - Via LA, which ran the MPEG-2 patent pool, says "Currently, patents are only active in Malaysia", and its list of January
    1, 2026 names two there: MY 163465-A and MY 177139-A (General Video, LLC). All others on the list are marked expired, the
    last of the United States' on February 13, 2018 (www.via-la.com, read 2026-12-31).
  - Not found: what those two cover and when they expire. A pool's list isn't every patent there may be. This is a record
    of what was read and decided, not a legal opinion or a clearance.
- **Every non-scalable tool of ITU-T H.262**, not one profile's: frame and field pictures, every prediction (frame, field,
  16x8, dual prime), 4:2:0, 4:2:2 and 4:4:4, every macroblock type. The scalable extensions are refused.
- **The inverse transform is `SimpleIdct`**, moved from the MJPEG decoder to Core. H.262 qualifies a transform's accuracy
  (Annex A) and leaves the arithmetic open; FFmpeg's default for MPEG-2 is the one it uses for MJPEG. Measured on 4:2:0 with B
  pictures, interlaced 4:2:0 and intra 4:2:2: its default, `-idct simple` and `-cpuflags 0` give the same frames.
- **Frames are copies.** A picture is decoded into planes of whole macroblocks that the decoder keeps, and its shown part copied
  into the frame returned (as the H.264 decoder does): the caller may write to or dispose of a frame at once.
- **Damage isn't concealed.** A damaged picture throws. A B picture is lost alone; after any other, nothing is shown up to
  the next I picture. FFmpeg conceals instead, so for damaged streams there is no reference to be exact with.
- **B pictures without their earlier reference** (after a seek into an open group) are left out, and so are P pictures before
  the first I picture. FFmpeg does the same after a seek, by its own rules; that isn't compared.

## Where the document and FFmpeg differ

- **Saturation (7.4.3).** H.262 saturates a dequantised coefficient to [-2048, 2047]; FFmpeg's decoder doesn't. The decoder
  follows the document. An encoder that transforms a picture gives no such value; a stream that has one has no reference here
  (`Mpeg2DecoderTests.CoefficientsAreSaturated`).
- **Vectors out of the picture** are forbidden (7.6.3.8). FFmpeg leaves such a macroblock's prediction out; the decoder goes on
  with the edge's samples, so that a damaged stream reads nothing else.
- **Coefficients no picture gives:** with dozens of near-largest coefficients in a block FFmpeg's scalar and vector
  transforms differ from each other (measured with the first version of the generator below), so nothing is exact with both.

## The samples

FFmpeg's encoder never writes field pictures, 16x8 or dual prime prediction, concealment vectors or 4:4:4, and there was no
other encoder at hand. `tools/mpeg2-random.py` writes valid streams of random macroblocks with all of them, and FFmpeg's
decoder says what they decode to. 903 such streams (every chroma format, frames, fields and both, six sizes) matched when
the decoder was written; fifteen are samples.

The code tables were generated from the text of the ITU's own PDF of H.262 (02/2000) and are checked to be complete and
prefix-free there. The current edition (02/2012) asks for a login; the corrigenda and amendments between them were read.

## Left

- MP4, MOV and AVI (their names for MPEG-2), then thumbnails and `MediaPlayer`.
- Speed: this is the scalar decoder, written to be read. Vector prediction first.
- Files from real broadcast equipment: none was at hand.
