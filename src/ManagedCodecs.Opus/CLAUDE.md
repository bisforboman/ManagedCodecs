# Opus: notes for working on the Opus decoder, its samples and its checks

The repository's CLAUDE.md (process, core idea, cross-cutting gotchas) applies too. The plan, its slices and what is
left: docs/decisions/2026-11-29-opus-decoder.md (slices 1, CELT, and 2, SILK, are done).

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
is the reference decoder's sample for sample (`SilkVectorsMatchTheReferenceDecoderExactly`). Write each step as the
RFC's code computes it, with the reference's macro names (`SilkMath`): a rounding the prose leaves open (SMULWB's
truncation, RSHIFT_ROUND, the approximate divisions and logarithms) decides the samples, and a plausible-looking
saturation the code doesn't have is a mismatch too. The tables come from the code: `tools/opus-silk-tables.py <the
extracted opus-rfc6716 directory>` writes `SilkTables.cs`.

## Samples and references

- RFC 8251's vectors: `samples/opus/` (`tools/opus-vectors.sh`, 74 MB, checked against the RFC's hashes; CI caches the
  directory). 01, 07 and 11 are CELT only; 02, 03 and 04 SILK only; 08 and 09 SILK then CELT; 05, 06, 10 and 12 have
  hybrid packets (slice 3; 12 starts with 386 SILK packets, which a test decodes).
- `samples/opus-rfc/`: bitstreams from RFC 6716's own encoder for what the vectors lack, committed
  (`tools/make-opus-rfc-samples.sh`): silent frames at a constant bitrate (a variable-rate silent frame has no bits left
  to skip), a stereo-mono-stereo splice with an inter-coded mono frame after stereo and the reference decoder's output.
- FFmpeg samples (make-samples.sh, `opus-*`): libopus with `-application lowdelay` (CELT only), libopus with
  `-application voip` at speech rates (`opus-silk-*`: SILK, `-cutoff` choosing the bandwidth) and FFmpeg's own encoder
  (`-strict -2`, CELT only). libopus codes a stereo input in mono below about 16 kbit/s, writes LBRR frames only above
  about 20 kbit/s with `-fec 1 -packet_loss` set, and switches a wideband voip stream to CELT at 28 kbit/s (with a
  redundant frame). Neither writes packet padding (libopus fills a CBR frame's own bytes) nor switches a stream
  from stereo to mono at a constant rate; libopus sets the silence flag only for frames of digital zeros.
- References: `name.opus.f32` (every packet whole, `-flags2 +skip_manual`, MP4 with `-ignore_editlist 1`) and
  `name.opus.trim.f32` (the pre-skip dropped), decoded by libopus. Ubuntu's libopus 1.4 through FFmpeg 6.1 gives 16-bit
  values (every one a multiple of 1/32768): the tolerance is one 16-bit step, and differences of 2^-16 are its rounding.

## Gotchas (each cost time once)

- Matroska's Opus `CodecDelay` is dropped at the start by libavformat at the stream, not in packet side data:
  `ffprobe -show_packets` shows no skip on the first packet, but FFmpeg's decoded output starts after it. The demuxer
  gives it as the first packet's `SkipSamples` (MatroskaConformanceTests expects it there for Opus).
- `tools/mutation/mutate.py` restores the sources with `git checkout` but leaves the last mutated build: rebuild before
  `dotnet test --no-build`, or a test fails against code that is no longer there.
