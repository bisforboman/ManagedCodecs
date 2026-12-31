# MPEG-2: notes for working on the MPEG-2 video decoder and its samples

The repository's CLAUDE.md (process, core idea, cross-cutting gotchas) applies too. The decisions, patents among them, are in
docs/decisions/2026-12-31-mpeg2-decoder.md. Written from ITU-T H.262 (02/2000, with its corrigenda and amendments:
https://www.itu.int/rec/T-REC-H.262); FFmpeg is the oracle for output only, its source isn't read. Don't commit ITU PDFs.

## Where things are

- `Mpeg2Decoder`: start codes, the order of frames, what is left out, errors. `Mpeg2SliceDecoder`: macroblocks and motion
  (`.Blocks`: coefficients). `Mpeg2Codes`: Annex B's code tables as text, which `Mpeg2Vlc` makes lookup tables of.
- The transform is Core's `SimpleIdct` (MJPEG's too): `Put` for intra blocks, `Add` for the others.
- Nothing in a used frame is cleared: `Mpeg2SliceDecoder` refuses a picture with a gap, or it would show an older one.

## Gotchas

- FFmpeg's encoder writes frame pictures only, with frame and field prediction: no field pictures, 16x8, dual prime,
  concealment vectors or 4:4:4. `tools/mpeg2-random.py` does (`--list` counts what a stream has). To check a change widely,
  run it over some hundred seeds and compare with `ffmpeg -idct simple`; the samples are fifteen of them.
- The generator keeps a block's coefficients to a sum of 2800: past that FFmpeg's C and SIMD transforms differ from
  each other, so a mismatch there says nothing. And it never passes 12 bits, where FFmpeg doesn't saturate as 7.4.3 says.
- A raw `.m2v` has no timestamps: `ffmpeg -fflags +genpts` to put it in Matroska. The first frame is then at 40 ms, so the
  references take `-copyts`.
- FFmpeg's encoder ignores `-top` (6.1); `-vf setfield=tff` makes its stream top field first. `-non_linear_quant 1` needs
  `-qmax 28`.
- libavformat gives a Matroska stream without a CodecPrivate the headers its parser finds in the first packet as extradata:
  FFmpeg's encoder-made samples have none in the file, the stream-copied random ones do.
- FFmpeg's demuxers join the two fields of a frame into one packet. The decoder takes them apart too
  (`Mpeg2ConformanceTests.MatchesFfmpegWithAPacketAPicture`), and pairs them by temporal_reference: after an error in one
  field the other must not pair up with the next frame's.
- A P frame's second field is predicted from this frame's first field for the opposite parity (7.6.2.1), a B frame's never.
- A keyframe can be an I field and a P field (7.6.2.1: predicted from the frame before, too). The random streams' are, so
  after a seek to one the decoder throws; an encoder that means it as an entry point predicts from the I field alone.
- AVI has decoding times only (`VideoStreamInfo.HasDecodingTimesOnly`): `Show` then gives a frame the time of the picture it
  is shown with. FFmpeg's muxer writes MPEG-2 at two ticks a frame there, with an empty chunk between the pictures.
- FFmpeg's MOV muxer gives a D-10 stream a timecode track of its own unless told `-write_tmcd 0`.
- D-10 from FFmpeg's muxer: the stream says square samples, the descriptor 45:38 (all 608 lines' shape) over a displayed
  576, so samples of 18:19. FFmpeg's demuxer shows the stream's; here the
  container's wins, as for the other codecs.
