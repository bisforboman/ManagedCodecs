# Opus: notes for working on the Opus decoder, its samples and its checks

The repository's CLAUDE.md (process, core idea, cross-cutting gotchas) applies too. The plan, its slices and what is
left: docs/decisions/2026-11-29-opus-decoder.md (all five done: CELT, SILK, hybrid, RTP, Ogg and multichannel).

## The specification is the RFC's code too

RFC 6716 makes its Appendix A source normative, ahead of its prose wherever they differ (6, Conformance): read it as
the RFC's text where the prose is unclear, but write from the prose, not by porting (the owner's decision). Extract it
with Appendix A.1's one-liner (`tools/opus-vectors.sh` does, for `opus_compare`); `make opus_demo` in the extracted tree
builds the reference decoder and encoder, a float build, whose internals can be traced. RFC 8251's corrections apply
(padding parsing, the band energy cap, intensity stereo's phase shift kept, as libopus does).

## What decides bits and what decides only values

CELT's integer steps (the range decoder, the allocation, the split angles' `bitexact_cos` and `bitexact_log2tan`, PVQ)
decide which bits are read: a mistake there changes the final range of the frame, which the test vectors and
`samples/opus-rfc/` give for every packet (`OpusVectorTests.FinalRangesMatchTheEncoders`). The float steps (energies,
spreading, folding, the MDCT, the post-filter, de-emphasis) decide only values: `opus_compare` is too loose to see a
small mistake there, so `MatchesTheReferenceDecoderWithinOneStep` compares the vectors' output with the reference
decoder's `.dec` within one 16-bit step (over 99.9% of samples equal).

## SILK is bit-exact

SILK (4.2) is integer fixed point, in the reference's float build too, and its resampler is the reference's: its output
is the reference decoder's sample for sample (`SilkMatchesTheReferenceDecoderExactly`), its concealment's too. Write
each step as the RFC's code computes it, with the reference's macro names (`SilkMath`): a rounding the prose leaves
open (SMULWB's truncation, RSHIFT_ROUND, the approximate divisions and logarithms) decides the samples, and a
plausible-looking saturation the code doesn't have is a mismatch too. The tables come from the code:
`tools/opus-silk-tables.py <the extracted opus-rfc6716 directory>` writes `SilkTables.cs`.

## Samples and references

- RFC 8251's vectors: `samples/opus/` (`tools/opus-vectors.sh`, 74 MB, checked against the RFC's hashes; CI caches the
  directory). 01, 07 and 11 are CELT only; 02, 03 and 04 SILK only; 05 and 06 hybrid; 08 and 09 SILK then CELT; 10
  CELT and hybrid; 12 SILK and hybrid (its first 386 packets SILK, which a test checks bit for bit).
- `samples/opus-rfc/`: bitstreams from RFC 6716's own encoder for what the vectors lack, committed
  (`tools/make-opus-rfc-samples.sh`): silent frames at a constant bitrate (a variable-rate silent frame has no bits left
  to skip), a stereo-mono-stereo splice with an inter-coded mono frame after stereo and the reference decoder's output,
  a SILK splice (mid-only frames inside 60 ms stereo packets, then mono at the same internal rate), and SILK with lost
  packets (zero-length in opus_demo's framing, which its decoder conceals: the loss reference); and libopus's SILK
  with LBRR frames moved into opus_demo's framing, packets dropped, which `opus_demo -d -inbandfec` decodes a packet
  behind, a lost one from the next one's LBRR frames (`silk-fec`: the RFC's encoder can't be asked for LBRR frames,
  as it refuses `-loss` when encoding; opus_demo checks no final range that is 0, nor does
  `FinalRangesMatchTheEncoders`); CELT and hybrid with lost packets (`celt-loss`, `hybrid-loss`) and mode switches
  without redundant frames (`mode-switch`: streams of each mode spliced, as the RFC's encoder writes a redundant frame
  at almost every switch), decoded by the reference with RFC 8251's decoder fixes patched in (the script does).
- FFmpeg samples (make-samples.sh, `opus-*`): libopus with `-application lowdelay` (CELT only), libopus with
  `-application voip` at speech rates (`opus-silk-*`: SILK, `-cutoff` choosing the bandwidth; `opus-hybrid-*` at 24 to
  32 kbit/s: hybrid for about 20 packets, then CELT as it judges the signal music) and FFmpeg's own encoder
  (`-strict -2`, CELT only). libopus codes a stereo input in mono below about 16 kbit/s, writes LBRR frames only above
  about 20 kbit/s with `-fec 1 -packet_loss` set, and switches a wideband voip stream to CELT at 28 kbit/s (with a
  redundant frame). Neither writes packet padding (libopus fills a CBR frame's own bytes) nor switches a stream
  from stereo to mono at a constant rate; libopus sets the silence flag only for frames of digital zeros.
- References: `name.opus.f32` (every packet whole, `-flags2 +skip_manual`, MP4 with `-ignore_editlist 1`) and
  `name.opus.trim.f32` (the pre-skip dropped), decoded by libopus. Ubuntu's libopus 1.4 through FFmpeg 6.1 gives 16-bit
  values (every one a multiple of 1/32768): the tolerance is one 16-bit step, and differences of 2^-16 are its rounding.

## Gotchas (each cost time once)

- RFC 6716's opus_demo lacks RFC 8251's decoder fixes: on hybrid frames it differs from this decoder by hundreds of
  steps where band 18 folds (section 9), lossless too, though every final range matches. A hybrid reference needs the
  fixes patched in (make-opus-rfc-samples.sh's `opus-rfc8251` copy); the older references come from the unpatched one,
  which reaches no difference there.
- CELT's concealment can't be bit-exact: its order-24 predictor of a tone is nearly singular, so the history's
  last-bit float differences grow into tens of steps in a concealed frame. A test holds concealed frames to a
  signal-to-noise ratio; a pitch off by a sample or a missing step costs tens of dB.

- The reference's silk_sum_sqr_shift breaks out of its first loop without advancing past the pair that overflowed,
  so the second loop counts that pair again: written as it is, for the concealment's energies to match.
- At 24 kbit/s RFC 6716's encoder codes every 60 ms stereo frame mid-only, at 30 none: the SILK splice is at 29, where
  some are, so that a side frame follows a skipped one.
- FFmpeg's default Opus decoder is its own, not libopus: references take `-c:a libopus` before the input (the
  `.opus.f32` loop and the 5.1 and 7.1 `.stereo.f32` downmixes do).
- Ambisonics: FFmpeg isn't the reference. Its libopus decoding reorders 3 to 8 channels as Vorbis's speakers in
  every family (6-channel family 2 came out in 5.1's order), and it can't open family 3 (ffprobe fails too). libopus
  itself is the reference, through ctypes (`tools/opus-ambisonics-decode.py`). Family 3 samples come from libopusenc
  (`tools/make-opus-ambisonics-samples.sh`; `opusenc` 0.2 has no option for it), committed in
  `samples/opus-ambisonics/` and copied into `samples/` last.
- Multichannel output is in WAVE's order, as FFmpeg's libopus decoding reorders RFC 7845's Vorbis order: a 3-channel
  mapping's centre comes last, not second (a test of a silent centre once looked at the wrong channel).
- Matroska's Opus `CodecDelay` is dropped at the start by libavformat at the stream, not in packet side data:
  `ffprobe -show_packets` shows no skip on the first packet, but FFmpeg's decoded output starts after it. The demuxer
  gives it as the first packet's `SkipSamples` (MatroskaConformanceTests expects it there for Opus).
- Timing against libopus: `ffmpeg -benchmark -c:a libopus` takes about 0.45 s for a minute of Opus in any mode, nearly
  all of it FFmpeg's own (libopus decodes it in 0.04 to 0.08 s): time `opus_decode_float` directly (libopus.so.0 is there without its headers; declare the
  three functions in a small C harness) on packets taken out of the Ogg pages (docs/conformance.md, Opus, Performance
  notes).
- `tools/mutation/mutate.py` restores the sources with `git checkout` but leaves the last mutated build: rebuild before
  `dotnet test --no-build`, or a test fails against code that is no longer there.
