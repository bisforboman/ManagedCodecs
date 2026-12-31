# Samples

Test media is generated locally with FFmpeg and is not committed (see `.gitignore`), except the H.264 streams in
`openh264/`: OpenH264's encoder writes what libx264 never does (long-term references, POC type 2, SVC), and CI has
no OpenH264, so those few small files are committed and `tools/make-samples.sh` copies them here and writes their
references like any other sample's. `tools/make-openh264-samples.sh <openh264 tree>` makes them again. The same
goes for `jm/`: field pictures (PAFF), also next to MBAFF frames, in 4:0:0 and weighted afterwards by
`tools/h264-add-weights.py`, 9-, 12- and 14-bit video, I_PCM, cabac_init_idc 1 and 2, chroma QP offsets of their own and scaling lists in the SPS and PPS from JM's encoder, made again by `tools/make-jm-samples.sh <JM tree>`. `jm-ref/` holds JM streams FFmpeg cannot decode or even mux
(separate colour planes), muxed by `tools/mux-h264.py`, each with its references already made: the frames from JM's
own decoder (ldecod), or for the interlaced ones (`jm-planes-*`, three 4:0:0 streams spliced by
`tools/h264-splice-planes.py`) FFmpeg's decodes of the three monochrome streams, stacked, and the packets as ffprobe lists them; `tools/make-samples.sh` copies them here last. These are
the only references not from FFmpeg. `gstreamer/` holds JPEG over RTP recordings by GStreamer's packetizer (types 0,
64 and 65, which FFmpeg's never sends, and a frame 2048 pixels wide, its size in the SDP beside it) beside the JPEGs
that went in, made by `tools/gst-jpeg-record.py`, and audio
over RTP recordings by GStreamer's packetizers (one AAC access unit a packet, access units over several packets,
A-law and µ-law) beside what went in (`.frames`) and an SDP, made by `tools/gst-audio-record.py`; the tests read
them where they are. And for `heaac/`: HE-AAC (spectral band
replication, parametric stereo, and the header's second part from a patched copy; and AAC LC: noise in M/S bands, and
a 5.1 stream with a program config element, from another patched copy) from the Fraunhofer FDK encoder, made
again by `tools/make-heaac-samples.sh <fdk-aac tree>`. `opus-rfc/` holds Opus bitstreams from RFC 6716's own encoder (silent frames, a stereo-to-mono splice with the reference
decoder's output), made again by `tools/make-opus-rfc-samples.sh`; `opus-ambisonics/` holds ambisonic Opus in RFC 8486's family 3 (projection) from libopusenc, which neither FFmpeg
writes nor reads, made again by `tools/make-opus-ambisonics-samples.sh`; `tools/make-samples.sh` copies them here last
and writes their references (and family 2's) with libopus itself (`tools/opus-ambisonics-decode.py`).
`opus/`, not committed, holds RFC 8251's test
vectors and `opus_compare`, which `tools/opus-vectors.sh` fetches and builds. From the repository root:

```
tools/make-samples.sh
```

It needs ffmpeg and ffprobe (with libx264) and ImageMagick on PATH, takes about 15 seconds, and is what CI runs.
Each sample isolates something (the script's comments say what), and next to each one it writes FFmpeg's
references:

- `name.framemd5`: MD5 of every decoded frame, for MJPEG and H.264, which must be bit-exact.
- `name.picttypes` (`ffprobe -show_frames`, `pict_type`): every decoded video frame's picture type (I, P, B), in output
  order, for `VideoFrame.PictureType`.
- `name.interlacing` (`ffprobe -show_frames -show_streams`, `interlaced_frame`, `top_field_first`, `field_order`): every
  decoded video frame's interlacing flags, in output order, and the stream's field order, for `VideoFrame.IsInterlaced`,
  `IsTopFieldFirst` and `H264Decoder.FieldOrder`.
- `name.color` (`ffprobe -show_frames`, `color_range`, `color_primaries`, `color_transfer`, `color_space`,
  `chroma_location`, `sample_aspect_ratio`): every decoded video frame's colour properties and sample aspect ratio, in
  output order, for `VideoFrame.ColorRange`, `ColorPrimaries`, `ColorTransfer`, `ColorMatrix`, `ChromaLocation` and
  `SampleAspectRatio` (checked for H.264 and MJPEG).
- `name.display` (`ffprobe -show_streams`, `sample_aspect_ratio` and the display matrix's `rotation`): an MP4 video
  stream's aspect ratio (the container's where it has one) and rotation, for `VideoStreamInfo.SampleAspectRatio` and
  `Rotation`.
- `name.packets.csv` (`ffprobe -show_packets -show_data_hash MD5`): every demuxed MP4 packet with the demuxer's own
  timestamps, its keyframe and discard flags and the MD5 of its data. `name.packets.framemd5` (with `-copyts`) for the
  codec private data, and for raw AAC (`.aac`, ADTS) the packets.
- `name.packets.csv`, `name.packets.framemd5` for Matroska and WebM too, and `name.packets.nofillin.csv` (the same
  with `-fflags +nofillin+noparse`): the durations the file itself gives, N/A where FFmpeg would fill one in.
  `name.streams` (`ffprobe -show_streams`): a Matroska file's streams (size, aspect ratio, rate, channels, time base)
  and its duration.
- `name.partitions.csv` (`ffprobe -v trace -show_packets`, its "PartitionPack:" lines): an MXF file's partition packs as
  FFmpeg's demuxer reads them, one a line as ThisPartition, PreviousPartition, FooterPartition, IndexSID, BodySID, by
  offset. The samples tools/mxf-rewrite.py makes take their source's (the partitions don't move).
- `name.packets.csv`, `name.packets.nofillin.csv` and `name.pcm.f32` for MXF too (`MxfConformanceTests`, `PcmDecoderTests`),
  and `name.h264.framemd5`: an MXF file's H.264 frames, every one (`-fps_mode passthrough`).
- `name.headers.json` (`ffprobe -nofind_stream_info -of json`): an MXF file's streams as FFmpeg's demuxer reads them from
  the header metadata, nothing decoded, and its operational pattern, material package and start timecode.
- `name.rtp` and `name.sdp` (`ffmpeg -c copy -f rtp -sdp_file`, recorded by tools/rtp-record.py): FFmpeg's RTP for an
  H.264 MP4, each packet as a 16-bit big-endian length then the packet, and its SDP (`sprop-parameter-sets` from the
  avcC). `h264-main-slices` and `h264-bench-720p` only (`RtpH264DepacketizerTests`).
- `name.f32`: decoded AAC as 32-bit floats, edit list ignored so it holds 1024 samples for every packet (raw AAC
  has no edit list); AAC is compared by value, within a tolerance.
- `name.trim.f32`: the same as FFmpeg decodes it by default, trimmed by the edit list (`aac-edit-trim` has an edit
  list that cuts more than priming, and only this reference, since its packets after the edit are not demuxed).

The decoder tests pick their samples by content, not by name: the MJPEG test decodes every sample whose demuxed
codec is MJPEG, and the H.264 test every MP4 whose avcC says Baseline (66), Main (77), High (100), High 10 (110) or High 4:2:2 profile (122). It
compares timestamps from the first frame's, because framemd5 moves them to start at 0 (`h264-delayed` starts at
0.4 s). The other MP4 (`mpeg4-bframes`, MPEG-4 Part 2) only feeds the demuxer tests, so its `.framemd5` is unused.

`-f framemd5` hashes FFmpeg's decoded frames in their native layout (yuvj420p, yuvj422p),
which is the same tightly packed layout `VideoFrame.WritePacked` produces.

Real camera files are the best test once the synthetic ones pass: they often omit the
Huffman tables (DHT) and use restart markers.

`rdd36-*.mov` (SMPTE RDD 36 in MOV) come from FFmpeg's prores_ks and prores_aw encoders, and `rdd36-rw-*.mov` from
`tools/rdd36-rewrite.py` on one of them, for what the encoders never write (docs/conformance.md, SMPTE RDD 36);
`mxf-rdd36-*.mxf` are the same encoders' in MXF.

`mpeg2-*` come from FFmpeg's MPEG-2 encoder (those in MP4, MOV and AVI are copies of the Matroska ones), and `mpeg2-random-*.mkv` from `tools/mpeg2-random.py`, for what it never writes
(docs/conformance.md, MPEG-2).
