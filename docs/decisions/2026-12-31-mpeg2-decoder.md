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

## MP4, MOV and AVI

- **Names.** `Mpeg2Names` has the four-character codes that ffprobe (6.1.1) gives as `mpeg2video` for one MPEG-2 stream put
  under each, in MOV and in AVI (some 600 were tried, and the answers were the same in both). Left out are those that by
  their name say MPEG-1 (`m1v `, `m1v1`, `mp1v`, `mpg1`, `PIM1` and AVI's 0x10000001): FFmpeg finds the MPEG-2 in them by
  looking at the stream, which the demuxers here don't. In MP4 the object types 0x60 to 0x65 say it.
- **Times in AVI.** The chunks have decoding times only. A frame takes the time of the picture it is shown with: a B
  picture its own, an I or P picture the next one's, and the last an interval more, one frame after the packets' own, as
  FFmpeg's frames are. The decoder knows by an internal property of `VideoStreamInfo`; the packets keep the file's times.
- **Partial sync samples.** QuickTime's 'stps' lists the I pictures of open groups, which 'stss' leaves out: with HDV's groups
  that is all but the first. They are keyframes for `Mp4Demuxer`, as for FFmpeg, whatever the codec.
- **D-10 in QuickTime** has 576 lines in the sample entry and 608 in the stream. The frames have the stream's, as FFmpeg's
  do; `VideoStreamInfo.Height` is the sample entry's.

## The samples

FFmpeg's encoder never writes field pictures, 16x8 or dual prime prediction, concealment vectors or 4:4:4, and there was no
other encoder at hand. `tools/mpeg2-random.py` writes valid streams of random macroblocks with all of them, and FFmpeg's
decoder says what they decode to. 903 such streams (every chroma format, frames, fields and both, six sizes) matched when
the decoder was written; fifteen are samples.

The code tables were generated from the text of the ITU's own PDF of H.262 (02/2000) and are checked to be complete and
prefix-free there. The current edition (02/2012) asks for a login; the corrigenda and amendments between them were read.

## Threads

`Mpeg2Decoder.Threads` (the owner's choice: the name, default and rules of `Rdd36Decoder`'s) decodes a picture's slices at once.
A slice lies in one row of macroblocks, starts its predictors anew (6.1.2, 7.2.1, 7.6.3.4) and is predicted from pictures already
whole, so any order gives the same samples. The slices are gathered until the picture's end; what one thread checks as it goes, that each
starts where the one before it ended, is checked afterwards in their order, so that a damaged picture throws what it does on one
thread. Decoding whole pictures at once, as H.264's threads do, would add delay and wait for references; it was not tried.

## Left

- Field pictures from a real encoder. Files from cameras and a broadcast server matched afterwards (docs/conformance.md, MPEG-2).
