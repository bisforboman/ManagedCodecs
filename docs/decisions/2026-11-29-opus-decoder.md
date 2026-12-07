# An Opus decoder (2026-11-29)

A design, decided before any code. Issue #527 lists Opus among what live cameras need and the library
doesn't do: `LivePlayer.SkippedAudioCodec` names an Opus track and plays the video without it. Opus is also WebM's
usual audio (YouTube's), WebRTC's, and Matroska's for new files. The owner chose it next (2026-11-28), and the four
decisions below (2026-11-29).

## Decided (the owner, 2026-11-29)

1. **The specification is RFC 6716's prose and its Appendix A code together.** RFC 6716 makes its reference source
   normative, ahead of its prose wherever they differ (section 6). That code is BSD-licensed and part of the standard,
   not FFmpeg's LGPL code. So the decoder is written from the prose, and the Appendix A code is read as the RFC's own
   text where the prose is unclear or gives way to it. Not ported line by line. README's License section names it, as it
   names the cross-checked tables of other decoders. RFC 8251's updates (its corrections to the reference decoder) apply.
2. **Checked against libopus and the official test vectors**, not FFmpeg's native decoder. Opus conformance is not
   bit-exact: a decoder's output MUST be within the thresholds of RFC 6716's `opus_compare` (section 6) against the
   reference decoder's.
   - Every sample is compared with libopus's output (`ffmpeg -c:a libopus` as the decoder, which is the reference
     implementation), by `opus_compare`'s measure.
   - RFC 8251's twelve test vectors (`opus_testvectors-rfc8251.tar.gz`, 74 MB, from opus-codec.org, which this
     environment now reaches) are decoded and compared with their `.dec` references, the RFC's own conformance test.
     Too large to commit: make-samples.sh downloads them, with a checksum, as it builds other references.
   - FFmpeg's native decoder is not the oracle: it is not the reference and differs from libopus.
3. **CELT first.** Opus has three modes: SILK (speech, up to 16 kHz), CELT (music, fullband) and hybrid (SILK below
   8 kHz, CELT above). CELT is what WebM files and higher-bitrate WebRTC carry, it is smaller than SILK, and its range
   decoder and the packet framing are what both halves share.
4. **Containers: WebM, Matroska, MP4 and RTP; Ogg later.** Matroska already passes Opus packets through (`A_OPUS`,
   with its CodecPrivate `OpusHead`); MP4's `Opus` sample entry and `dOps` box and RTP's payload format (RFC 7587) are
   small. An Ogg demuxer (`.opus` files, RFC 7845) is a slice of its own.

## Also settled (conventions, not asked)

- **A package of its own, `ManagedCodecs.Opus`** (`OpusDecoder : IAudioDecoder`), as AAC and MP3 are: an empty
  `PackageValidationBaselineVersion` until a release ships it, its ID in release.yml's pack and push lists, nuget.org's
  trusted publishing to accept it, the meta-package and the Unity build to include it. `CodecIds.Opus` in Core.
- **Output:** 32-bit float at 48 kHz, as libopus decodes (the decoder's rate does not depend on the encoded bandwidth),
  one or two channels; the pre-skip from `OpusHead` (or `dOps`) dropped as AAC's priming is, by the container's edit list
  or codec delay.
- **Floating point,** as libopus's float build, which the test vectors' `.dec` references come from. Where a fast path
  (the MDCT's FFT, vector PVQ) is added later, a by-the-definition reference stays, compared on random input (CLAUDE.md,
  Core idea).
- **`opus_compare`** is built from RFC 6716's Appendix A by make-samples.sh (its C source, compiled with the system's
  compiler), so the comparison is the RFC's own and not a reimplementation.

## Slices, one pull request each

1. **Framing, the range decoder and CELT.** The TOC byte and the four packet codes (RFC 6716 3.1 to 3.2), the range
   decoder (4.1), and CELT's decoding (4.3): band energies, time-frequency resolution, bit allocation, PVQ, anti-collapse,
   the inverse MDCT, the pitch post-filter and de-emphasis, mono and stereo (intensity and mid-side), 2.5 to 20 ms frames.
   - Containers: Matroska and WebM (already demuxed), MP4's `dOps`.
   - Packets of another mode throw `NotSupportedException`, so a SILK or hybrid stream fails by name.
   - Samples: libopus with `-application lowdelay` (CELT only) and FFmpeg's own Opus encoder (CELT only), mono and
     stereo, the frame sizes and bandwidths, transients (short blocks), silence. make-samples.sh comments say what each
     isolates.
   - Checks: test vectors 01, 07 and 11 (CELT only), every sample against libopus.
2. **SILK.** Narrowband, mediumband and wideband (4.2): LPC and NLSF decoding, long-term prediction, stereo
   prediction, LBRR frames, 10 to 60 ms. Test vectors 02, 03, 04 and 12.
3. **Hybrid, mode transitions and the rest of the vectors.** SILK below and CELT above, redundant CELT frames at mode
   switches (4.5), the normative transitions; packet loss concealment (non-normative, kept simple, the CELT and SILK
   decoders' own). All twelve test vectors pass.
4. **RTP (RFC 7587)** in `LivePlayer`: `opus/48000/2` in the SDP, one packet a payload, the sound beside the video as
   AAC and G.711 are. `SkippedAudioCodec` no longer names Opus.
5. **Ogg (RFC 7845)** and multichannel: an `OggDemuxer` for `.opus` files (pages, granule positions, pre-skip, chained
   streams refused; read since, below), and channel mapping family 1 (more than two channels, several Opus streams in one packet) for Ogg
   and Matroska, downmixed by the players as other multichannel sound is.

## Risks

- **Precision.** `opus_compare`'s thresholds leave room, but CELT's energy and allocation decisions are integer and
  exact: a rounding difference there changes the bits read and derails a frame. The prose's integer steps are written as
  the RFC's code computes them.
- **What encoders never write.** libopus and FFmpeg's encoder may never use some CELT options (a band's tf_change
  pattern, some anti-collapse cases, 2.5 ms frames from libopus by default). The test vectors were made to cover the
  decoder, and a statistics counter in the decoder (as AAC's `Statistics`) shows which paths each sample reaches.
- **Size.** CELT and the framing are the larger half of the reference decoder's code: slice 1 is the largest.

## Outcome of slice 1 (2026-11-29)

**Done: CELT.** Framing, the range decoder and CELT, written from RFC 6716's prose with its code read as the RFC's text.

- **What it was checked against:**
  - RFC 8251's CELT vectors (01, 07, 11): every packet's final range equal to the encoder's, `opus_compare` passed at
    99.8 to 99.9%, and every sample within one 16-bit step of the reference output (over 99.9% equal).
  - 20 samples within one 16-bit step of libopus's output.
  - RFC 6716's encoder's own bitstreams, for what the vectors and samples lack: silent frames, and a stereo-to-mono
    switch (docs/conformance.md, Opus).
- **The inverse MDCT's rotations are exact** (`ExactMath`), not the RFC code's small-angle step. libopus computes them
  exactly too.
- **exp2 and cos** are computed in additions, multiplications and divisions alone (`OpusMath`), so that WebAssembly gives
  the same bits as .NET.
- **Containers:** Matroska's `A_OPUS` and MP4's `Opus` entry are `CodecIds.Opus`. Matroska's codec delay is dropped at
  the start, as libavformat does.
- **Not yet in the players:** `MediaPlayer` and `LivePlayer` still skip Opus. A stream that switches to SILK would fail
  in them until slice 3.

## Outcome of slice 2 (2026-11-30)

**Done: SILK.** Narrowband, mediumband and wideband, 10 to 60 ms, mono and mid-side stereo, written from RFC 6716 4.2
with its code read as the RFC's text. The owner decided two things first (2026-11-30):

- **The resampler is the reference's**, written from RFC 6716's code (silk/resampler*.c, with RFC 8251 5's buffer
  correction): RFC 6716 4.2.9 leaves resampling to the implementation, but with the reference's, SILK's output is the
  reference decoder's bit for bit. Every ratio to 48 kHz takes the same path (2x all-pass upsampling, then a 12-phase
  FIR), so only that path is written. README's License section says so.
- **SILK whole, then hybrid**: this slice is SILK in every bandwidth and frame size; hybrid stays slice 3.

What came of it:

- **Bit-exact.** SILK is integer in the reference's float build too: vectors 02, 03 and 04 decode to their `.dec`
  references sample for sample, and vector 12's SILK packets before its first hybrid one (three bandwidths in turn).
  Every packet of 02 to 04 and 08 and 09 ends at the encoder's final range.
- **Mode switches** are here, as far as they need no SILK concealment: the redundant CELT frames (4.5.1) in both
  directions, CELT's state kept after a SILK-to-CELT redundant frame, and SILK reset after CELT. Vectors 08 and 09
  (SILK, then CELT) pass. A switch without a redundant frame fades from a concealment (4.5.2, not normative): CELT's
  fading overlap, or silence where SILK's concealment would be.
- **Not yet:** SILK's packet loss concealment and comfort noise (a lost packet after SILK is silence; without loss they
  change nothing, so the vectors don't see them), LBRR frames used for a lost packet (read past), hybrid. RFC 8251's
  SILK guards against wrapping (6, 7) are in, but no valid stream reaches them.
- **Tables** come from the RFC's code by `tools/opus-silk-tables.py`; the bit-exact vectors check every one a stream
  reaches.

## Outcome of slice 3 (2026-12-01)

**Done: hybrid, concealment, and the players.**

- **Hybrid** (RFC 6716 4.5): SILK at 16 kHz, then CELT from band 17 on the same range decoder, no pitch post-filter;
  the redundancy flag and length (4.5.1), the redundant bytes taken off the decoder's end before CELT's raw bits; the
  silent CELT frame that fades CELT out at a switch from hybrid to SILK; RFC 8251 9's hybrid folding. All twelve RFC
  8251 vectors pass: every final range, `opus_compare`, and within one 16-bit step of the reference output.
- **Concealment** (4.4, not normative): SILK's is the reference's (silk/PLC.c and CNG.c: pitch repetition from the last
  good frame, a noise of its own excitation, comfort noise, the glue into the next good frame and that frame's
  bandwidth expansion), integer like the rest of SILK, so a SILK stream with lost packets from RFC 6716's encoder
  decodes to the reference decoder's output bit for bit. CELT's stays the fading overlap of slice 1, not the
  reference's pitch-based concealment: a lossy CELT or hybrid stream differs from the reference there, which
  conformance allows. A lost frame is concealed by the last frame's mode; a switch without a redundant frame fades
  from that concealment.
- **Players:** `MediaPlayer` and `AudioPlayer` play Opus of one or two channels (Playback depends on the Opus package
  now); `SkippedAudioCodec` names what still isn't decoded (AC-3, Vorbis). `LivePlayer` waited for slice 4 (RTP).
- **Not yet:** LBRR frames used to recover a lost packet (in-band FEC needs the next packet before the lost one is
  played: a player's job, with a packet's delay), CELT's pitch-based concealment.

## Outcome of slice 4 (2026-12-01)

**Done: Opus over RTP in `LivePlayer`** (RFC 7587). The SDP's `opus/48000/2` (any case; refused at another clock
rate) is an Opus track: a packet's payload is one Opus packet, as G.711's is its samples, so the depacketizer is
G.711's. The decoder is always two channels at 48 kHz, whatever the `stereo` and `sprop-stereo` hints say (RFC 7587 7:
they are hints; the packets say what each frame codes). `SkippedAudioCodec` no longer names Opus.

One thing beyond the other codecs: **lost packets are concealed.** A gap in the sequence numbers puts an empty packet
before the next one for each packet lost, at most five (100 ms of 20 ms packets), which the decoder conceals (slice 3);
a longer outage is a gap, as for the other codecs. The concealed chunks have no capture time (no packet places them).

Checked with FFmpeg's RFC 7587 packetizer on two libopus samples (hybrid that turns into CELT, and SILK stereo),
through the loopback RTSP server over the connection and over UDP: every chunk the decoder's. A run with nine packets
lost, alone and in runs of two and six, gives the decoder's concealment in their place.

## Outcome of slice 5 (2026-12-02)

**Done: Ogg and multichannel.** With it, the plan's five slices are done.

- **`OggDemuxer`** (Containers, public; `Demuxer.Open` knows it by "OggS"): RFC 3533's pages, their CRCs checked (a
  damaged page is skipped with its packets, as FFmpeg resynchronizes), packets put back together across pages; RFC
  7845's Opus mapping: the OpusHead as the stream's CodecPrivate, the OpusTags read past. Its packets are FFmpeg's:
  times counted back from the first audio page's granule position (from 0 where that page is the stream's last, as
  FFmpeg's demuxer does), the pre-skip as the first packet's skip samples, the last page's granule position trimming
  the last packet. Streams multiplexed beside the Opus one are skipped; a chained file (another stream after the first
  has ended) is refused by name, as the plan said.
- **Multichannel** (RFC 7845 5.1.1, channel mapping family 1, up to eight channels): a packet holds a stream's packet
  each, all but the last self-delimited (RFC 6716 Appendix B), each decoded by a stream decoder of its own
  (`OpusStreamDecoder`, split out of `OpusDecoder`); a coupled stream gives two channels. The output channels come in
  WAVE's order with their speakers named (Vorbis's order reordered, as FFmpeg's libopus decoding orders them), so the
  players downmix them as other multichannel sound. Families 2 and 3 (ambisonics) and 255 are refused by name (2 and 3 read since, below). The
  final range of a multistream packet is every stream's XORed, as libopus's.
- **Players:** `MediaPlayer` and `AudioPlayer` play Opus of up to eight channels, `.opus` files among them.
- **Checked:** five libopus Ogg files' packets against FFmpeg's; their samples, and the 5.1 stream remuxed into
  Matroska and MP4, within one 16-bit step of libopus's; 5.1 and 7.1 played as FFmpeg's `-ac 2` downmixes libopus's
  output; the self-delimited framings by hand-made packets; mutated Ogg files keep the malformed-input contract.
- **Not done:** ambisonics, chained Ogg files, LBRR frames used for a lost packet (all three done after, below).

## In-band FEC (2026-12-03)

- **`OpusDecoder.Recover(nextPacket)`** decodes the packet lost before `nextPacket` from it, as the reference's
  `decode_fec` does: each of its frames' SILK part from the LBRR frames (RFC 6716 4.2.5; the stereo predictors, the
  mid-only flag and the side's coding by the LBRR flags, dec_API.c's FLAG_DECODE_LBRR), no redundant CELT frame read,
  CELT's part concealed, as long as `nextPacket`. The caller decodes `nextPacket` itself after: the decoder keeps no
  packet, so the delay is the player's choice.
- **LivePlayer** already holds the packet after a gap when it conceals the gap: the last lost packet is recovered from
  it, the others concealed, at no added delay.
- **Checked:** RFC 6716's encoder writes no LBRR frames on request (opus_demo refuses `-loss` when encoding), so
  libopus's are moved into opus_demo's framing with packets dropped, and opus_demo `-inbandfec` decodes them: the
  output is the reference's bit for bit, mono and stereo. LivePlayer's recovery over a libopus FEC recording.

## CELT's concealment (2026-12-03)

- **The reference's** (celt_decode_lost, not normative), in place of slice 1's fading overlap: for the first four losses
  in a row, the history's pitch (searched over the whole 2048-sample history at half the rate) and an order-24 linear
  prediction of its last 1024 samples; the last period of the excitation repeated, decaying as the last two did (and
  by 0.8 a loss after the first), through the predictor, no louder than the history; the history moved on, its
  overlap folded (TDAC) and pre-filtered as a decoded frame's. From the fifth loss, and always in hybrid (CELT's bands
  from 17), noise at the last energies, falling 1.5 dB at the first loss and 0.5 after, the background's from the
  fifth. Written as the reference's float build adds and multiplies (`CeltPitch`): a pitch one sample off changes the
  whole frame.
- **Checked** against the reference decoder with RFC 8251's decoder fixes applied (tools/make-opus-rfc-samples.sh
  patches them in: RFC 6716's decoder lacks section 9's hybrid folding, so it differs from this one on lossless hybrid
  frames too). Hybrid with lost packets is within one 16-bit step throughout. CELT is outside the lost packets; inside,
  38 dB and up from the reference (the fading overlap: 0 to 3 dB): the history differs from the reference's in the last
  bit, as CELT's float output does, and the order-24 prediction of a tone, nearly singular, amplifies that.

## Mode switches without a redundant frame (2026-12-04)

The fade at a switch without a redundant frame (4.5.2, not normative: the new frame's first 2.5 ms are the old mode's
concealment, then it fades in) was written in slice 3 and left unchecked: it starts from a concealment, and CELT's
wasn't the reference's. With it now, a splice of CELT, SILK and hybrid streams (RFC 6716's encoder writes a redundant
frame at almost every switch) is checked against the reference decoder in every direction and at every CELT frame
size; no change to the decoder was needed.

## Chained Ogg files (2026-12-06)

A chained Ogg file is files one after another (RFC 3533 4: each link a stream of its own, with its own headers,
serial number and granule positions), as streams and concatenated recordings write them.

- **As opusdec plays it**: one stream, each link decoded afresh with its own `OpusHead` (its pre-skip dropped, its end
  trimmed, its gain and mapping), in the first link's channels: a mono link after a stereo one in both, a stereo one
  after a mono one mixed down, as libopus's decoders of that many channels give them. A link of more channels than the
  first (or a multichannel one after another of other channels) is refused by name. FFmpeg differs: it keeps one
  decoder across the links (so the join glitches, by up to 0.08 on the samples) and restarts each link's times.
- **`OggDemuxer`** gives each link's packets as the file alone would (FFmpeg's), their times going on from where the
  last link's presentation ended (its trimmed end less its pre-skip), and each link's first packet carries the link's
  `OpusHead` in `Packet.NewCodecPrivate`, a Core addition (public: in the next minor version), as FFmpeg's new-extradata
  side data would. So does the first packet any read of a chained file gives, after a seek too, for a decoder that has
  decoded another link. `OpusDecoder.Decode(Packet)` starts afresh on it; the players need nothing more.
- **Checked:** the packets against each file's own (which match FFmpeg's), the times, the heads, a seek into either
  link; the decoded audio against each link's libopus output within one 16-bit step; opusdec's output on two chains
  equals this decoder's within 3e-8.

## Ambisonics (2026-12-07)

RFC 8486's two channel mapping families for ambisonics, as libopus decodes them:

- **Family 2:** the ambisonic channels coded as family 1's are, by the same mapping table, and given out as they come in
  ACN order (SN3D, AmbiX), not reordered to speakers. There are (n + 1)² channels for an order n up to 14, or 2 more
  for a non-diegetic (head-locked) stereo pair after them. Other counts are malformed.
- **Family 3 (projection):** the OpusHead carries a demixing matrix in place of the table, one Q15 weight for each output
  channel of each stream channel (the coupled streams' two, then the uncoupled ones), a column at a time. Each output
  channel is the weighted sum, added in the stream channels' order as libopus's projection decoder adds them.
- **The frames say they are ambisonic** (`AudioFrame.Ambisonic`, internal) and name no speakers. The public API is
  unchanged: a caller who needs to know reads the OpusHead's family.
- **Players** decode them to stereo with a pair of coincident cardioids facing left and right: left = (W + Y) / 2,
  right = (W − Y) / 2, and the non-diegetic pair added as it is. A sound from the left is all in the left channel, one
  from ahead half in each. FFmpeg has no rule for this (its resampler refuses ambisonic layouts), so the rule is ours.
  A binaural decode would be the better listen, and remains open.
- **References:** FFmpeg isn't one here. It can't open family 3, and its libopus decoding reorders 3 to 8 ambisonic
  channels as if they were Vorbis's speakers. libopus itself, through ctypes (tools/opus-ambisonics-decode.py), decodes
  family 2 from FFmpeg's encoder and family 3 from libopusenc (committed:
  tools/make-opus-ambisonics-samples.sh). Every sample is within 4.2e-7 of it.
