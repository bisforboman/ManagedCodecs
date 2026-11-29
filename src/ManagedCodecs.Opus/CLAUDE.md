# Opus: notes for working on the Opus decoder, its samples and its checks

The repository's CLAUDE.md (process, core idea, cross-cutting gotchas) applies too. The plan, its slices and what is
left: docs/decisions/2026-11-29-opus-decoder.md (slice 1, CELT, is done).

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

## Samples and references

- RFC 8251's vectors: `samples/opus/` (`tools/opus-vectors.sh`, 74 MB, checked against the RFC's hashes; CI caches the
  directory). 01, 07 and 11 are CELT only; 02 to 06, 08 to 10 and 12 have SILK or hybrid packets (slices 2 and 3).
- `samples/opus-rfc/`: bitstreams from RFC 6716's own encoder for what the vectors lack, committed
  (`tools/make-opus-rfc-samples.sh`): silent frames at a constant bitrate (a variable-rate silent frame has no bits left
  to skip), a stereo-mono-stereo splice with an inter-coded mono frame after stereo and the reference decoder's output.
- FFmpeg samples (make-samples.sh, `opus-*`): libopus with `-application lowdelay` (CELT only) and FFmpeg's own encoder
  (`-strict -2`, CELT only). Neither writes packet padding (libopus fills a CBR frame's own bytes) nor switches a stream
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
