# Conformance notes

What each decoder and demuxer is checked against, which encoder produced the samples for each feature, and what
is not checked, feature by feature. The README's Status section has the summary and the list of what is still open.

## MJPEG

Baseline (and extended Huffman) JPEG, bit-exact against FFmpeg: 4:2:0, 4:2:2, 4:4:4, gray, restart markers, missing
DHT. 4:1:1 and 4:4:0 (cameras' layouts, which FFmpeg's encoder doesn't write) on ImageMagick's images: luma 4x1
against chroma 1x1, 1x2 against 1x1 and 2x2 against 2x1, at 322x238 so the quarter-wide chroma rounds up; FFmpeg
gives yuvj411p and yuvj440p, `PixelFormat.Yuv411P` and `Yuv440P` here. Interlaced AVI1 frames too (two JPEG fields per packet, recognized as FFmpeg does by being less than 3/4 of the
stream's height, so the decoder needs `new MjpegDecoder(video)`), woven with the first field on the odd rows, the
order FFmpeg takes for AVI, which does not tell it (`FirstFieldOnTop` gives the other; the AVI1 segment's field
byte is ignored, as by FFmpeg). Packets of one field are not decoded (FFmpeg decodes none either).

Each frame's colour properties and aspect ratio are compared with `ffprobe -show_frames` frame by frame (`name.color`,
as for H.264). T.81 leaves them open; JFIF implies BT.601 YCbCr in full range with centred chroma. FFmpeg's decoder
(6.1.1), found with patched samples where its encoder writes nothing to tell:

- Every frame is `Bt470BG` (BT.601) with `Center` chroma, gray ones too; primaries and transfer unspecified.
- YCbCr is full range, unless a "CS=ITU601" comment came (the whole comment, to a terminating zero), which FFmpeg's
  encoder writes for limited range (`mjpeg-limited-range`; FFmpeg decodes it to yuv420p, tv). Gray is unspecified
  (`gray.avi`, ImageMagick's; FFmpeg's encoder writes no gray).
- The aspect ratio is the JFIF header's Xdensity:Ydensity whatever its units (300 by 150 dots an inch gave 2:1),
  unknown with a 0 in either or without JFIF (`mjpeg-sar`, 2:1).
- Both are kept for the rest of the stream: a stream whose first image alone had the comment, or a JFIF density of
  3:2, gave tv, or 3:2, for every frame; a later JFIF replaces the ratio. `MjpegColorTests` covers these.

As for H.264, ffprobe's ratio prefers the container's (AVI's 'vprp', MP4's 'pasp'), and so does a decoder made from
the stream (`MjpegDecoder(VideoStreamInfo)`): FFmpeg's muxers write it from the same source as the JFIF density, so
`mjpeg-vprp-conflict` patches the 'vprp' (tools/avi-vprp.py; a 16:9 picture, 4:3 samples at 320x240, over JFIF's 2:1)
and its frames read 4:3. `AviDemuxer` reads 'vprp' as FFmpeg's avidec does: the picture's ratio (dwFrameAspectRatio,
Y in the low word) over the frame's (dwFrameWidthInPixels over dwFrameHeightInLines), none with a zero anywhere or a
chunk of 36 bytes or fewer (`AviDemuxerTests`; `DisplayTests` compares every AVI with ffprobe's stream).

Damaged images, as cameras and capture cards write them, decode as FFmpeg's decoder (6.1.1) decodes them, found by
measuring its output, which T.81 does not cover (src/ManagedCodecs.Mjpeg/CLAUDE.md has how):

- Bytes before the SOI marker are skipped; data that ends without an EOI marker ends there (`mjpeg-junk`).
- A scan cut short is decoded up to the MCU after which more bits were read than its data holds (the zeros past it,
  FFmpeg's "overread"), that MCU included. After the data come the 0xFF of the marker that ends it, and that marker's
  code too where a 0xFF fill byte came before it ("FF FF D9"); a lone 0xFF ending the packet is not data. A code that
  is not valid stops the scan at its block. The frame is `IsDamaged`, the rest of its scan 0 (`mjpeg-cut`,
  `-cut-eoi`, `-cut-stuffed`, `-cut-ff-eoi`, `-cut-stuffed-eoi`, each cut frame between clean ones).
- A packet of less than a quarter byte for each 8x8 block of the image (its size rounded up to whole blocks; what
  comes before SOI counts) is refused with InvalidDataException, as FFmpeg gives no frame for it (measured at gray
  322x238 and 640x480, 4:2:0 1280x720 and 1282x722, 4:4:4 1280x720). An interlaced packet whose first field is cut
  short (so no second field follows) is refused too, where FFmpeg gives none.

Checked beyond the samples by cutting frames of seven layouts (4:2:2, 4:4:4, an odd size, restart markers, the Annex K
tables, gray, noise) at 14 places each, with and without an EOI after the cut: 362 of 364 frames as FFmpeg's, and 27 of
28 frames damaged mid-scan. Where they differ:

- FFmpeg leaves what a cut scan does not reach as its frame buffer was: 0 in a buffer it has not used before, an
  earlier frame's samples in a reused one, which depends on its buffer pool. The decoder leaves 0, so the samples put
  each cut frame second, where FFmpeg's buffer is new.
- A cut ending on the 0xFF of a stuffed pair with an EOI after it, in the two layouts with the Annex K tables
  (testsrc-rst and -stdhuff; testsrc-420's, mjpeg-cut-ff-eoi, matches): what FFmpeg reads past such data.
- Damage mid-scan matches only up to the first code that is not valid: FFmpeg decodes on through some of them (its
  tables' own reading), and after an error in a scan with restart markers it starts again at some of the later ones.
  `MjpegDecoderTests` covers such a frame (damaged, the part before the damage as the undamaged frame's).
- After an interlaced packet it refuses for a cut first field, FFmpeg pairs fields across packets, so its next frame
  is not that packet's two fields; the decoder's is.

The Huffman decoder's table lookups (a whole coefficient, or a code and its length, in one lookup of 10 bits; MAXCODE
from 11 bits on) are checked against T.81's Figure F.16 read bit by bit (`HuffmanTable.Decode`) by
`HuffmanTableTests`, on the Annex K tables and on random ones, complete or not, with invalid DC sizes; the samples
mostly reach the whole-coefficient entries. Its speed: docs/notes/mjpeg-entropy-2026-11.md.

### MJPEG over HTTP

`LivePlayer` adds no decoding of its own, so it has no second oracle: `LivePlayerTests` serves testsrc-420's JPEGs from
a loopback HTTP server and compares each frame it shows with `MjpegDecoder`'s output for that JPEG (checked against
FFmpeg above), bit for bit, in every layout `MultipartReaderTests` reads (with and without `Content-Length`, LF line
ends, the boundary quirks), with damaged parts, a stream that ends, stalls or is refused (on a fake clock). No real
camera is in CI.

Real streams, by hand:

- FFmpeg 6.1 serving `-f mpjpeg -listen 1` (testsrc2, 640x480 at 25 fps, `-re`) to `mclive` under Xvfb (2026-11-10):
  100 and 120 frames shown at the stream's rate, none damaged, no reconnects, about 1 ms to decode and 1 ms to convert
  a frame; a screenshot showed testsrc2's bars in order and its frame counter. Its HTTP server sends the body as
  `Content-Type: application/octet-stream`, not multipart, so `LivePlayer` reads that type as multipart too (it refused
  it at first); its parts carry `Content-type` and `Content-length` in lower case and the boundary `ffmpeg`.
- **On Windows, in WPF** (`.github/workflows/windows.yml`, weekly and on pull requests that change the sample; the only
  job not on Linux): `tools/mjpeg-http-server.py` serving `samples/gstreamer/jpeg-422` (320x240, 5 JPEGs in a loop at
  25 fps) to `mclive-wpf --frames 100` on `windows-2025`. Each frame shown is compared with what WPF draws of the
  bitmap (a `RenderTargetBitmap`), so the order of red and blue and the rows are checked. The first run (2026-11-15):
  100 frames shown of 102 received, each drawn as decoded. With the swap of red and blue taken out it failed at the
  first frame. Nobody has looked at the window, and RTSP hasn't been run on Windows.
- **In .NET MAUI, on Android, Windows, iOS and Mac Catalyst** (`.github/workflows/maui.yml`, weekly and on pull
  requests that change the sample or Playback): the same server and JPEGs to `mclive-maui`
  (tools/ManagedCodecs.Maui.Sample), 100 frames, on an Android 14 emulator (x86_64, KVM) on `ubuntu-24.04`, on
  `windows-2025`, and on `macos-latest` as the Mac Catalyst app and in an iPhone simulator. What the platform drew of the view is
  compared with the decoded frame cell by cell (an 8 by 8 grid of mean colours, within 10 levels: the view is drawn at
  its own size, so not pixel for pixel). The first runs (2026-11-17): 100 frames shown on each, each drawn as decoded;
  on the emulator about 15 ms to decode and 54 ms to convert a 320x240 frame (Mono on an emulated phone; 0.8 and
  0.7 ms on the Windows runner). With red and blue swapped in both handlers, both failed at the first frame (cell
  (0, 0): decoded mean R 100 B 14, drawn R 14 B 103). iOS and Mac Catalyst (2026-11-17, Debug builds): 100 frames
  shown on each, each drawn as decoded; about 12 and 64 ms to decode and convert on Mac Catalyst, 75 and 262 ms in the
  simulator (Debug, not a measure of a phone). Red and blue swapped in their handler failed at the first frame. Their
  first run found that `NSUrlSession`, MAUI's `HttpClient` there, takes MJPEG's multipart stream apart (the sample
  reads it with `SocketsHttpHandler`), and that the check printed its passing line with no frame shown when the player
  gave up (it now passes only when every frame asked for was shown). Nobody has looked at any of the windows, no real
  phone has run it, and RTSP hasn't been run there.
- Not tried yet: mjpg-streamer, an ESP32-CAM, an IP camera.

### H.264 over RTP

`RtpH264Depacketizer` (RFC 6184, non-interleaved mode) is checked against FFmpeg 6.1's packetizer. make-samples.sh
records the RTP that `ffmpeg -c copy -f rtp` sends for two MP4s (tools/rtp-record.py, which fails on a missing
packet):
- `h264-main-slices`: 4 slices a picture, B pictures. STAP-A carries the parameter sets and small slices, beside
  single NAL units and FU-A.
- `h264-bench-720p`: nearly every packet is an FU-A fragment.

`RtpH264DepacketizerTests` depacketizes each and gets back the MP4's samples NAL unit for NAL unit, the SDP's
`sprop-parameter-sets` (the avcC's SPS and PPS) before the first. None is marked damaged, the IDR flags match, and
h264-main-slices decodes to the MP4's frames (MD5).

FFmpeg never sends a lost packet, a cut fragment, a sequence number's wrap, a repeated packet, padding, CSRCs or a
header extension, or the interleaved mode's types, so hand-built packets cover those.

Losses, in the 720p recording with every 37th packet dropped (50 access units): 34 units are marked damaged, and 18
keep no picture, since a 720p picture is one slice in many fragments and losing one drops the slice. Those 18 are
skipped (`HasPicture`), since the decoder refuses a unit with no slice. With `ConcealErrors` the rest decode without an
exception to 32 frames, 31 of them marked damaged until the stream's next IDR picture: the decoder conceals a lost
picture as a reference but gives no frame for it.

### H.264 over RTSP

`LiveRtspTests` runs `LivePlayer` against a loopback RTSP server in the tests that replays the recorded RTP. Its
Digest check has its own MD5, not the client's, and `RtspProtocolTests` checks Digest against RFC 2617's worked example.
- In lockstep, every frame shown is `H264Decoder`'s newest for the access units so far, with Digest (with and without
  `qop`) and Basic, and the URL's user info is never sent.
- Covered too: control URLs (relative, absolute, `*`), the final answers, SDPs it can't play, keep-alives at half the
  session's timeout, a stall and a dropped connection, lost packets, and falling behind past `MaxLag` (on a fake
  clock, decoding held by a test gate).

Real servers, by hand:

- GStreamer 1.24's RTSP server (gst-rtsp-server, tools/gst-rtsp-server.py: a live SMPTE pattern by x264, `tune=zerolatency`,
  a keyframe every 50) to `mclive` under Xvfb (2026-11-11): Digest, Basic and none at 640x480, and none at 1080p25.
  - Each showed 150 or 200 frames at the stream's 25 fps, none damaged or skipped, with no reconnects.
  - 640x480 decoded in about 3 to 4 ms a frame and converted in 1.4 ms. 1080p decoded in 13.7 ms and converted in 7.7 ms,
    on one thread.
  - A screenshot showed the SMPTE bars in order.
  - Its first runs answered DESCRIBE with 503 (its pipeline lacked an element). `LivePlayer` retried, as it should.

Nightly, `realworld.yml`'s `rtsp` job (tools/rtsp-nightly.py): mediamtx 1.21.3 serves FFmpeg's push (`-re -stream_loop -1
-c copy`) of a 10 s 720p25 libx264 clip (B pictures, an IDR picture every 2 s, so FU-A fragments), once with Basic and
once with Digest. `mcdec --live` (tools/ManagedCodecs.Cli/LiveCheck.cs) plays it with `LivePlayer` and fails unless each
of 250 frames shown is one of the clip's own (`H264Decoder` and the player's conversion, by MD5), with no lost packet,
damaged frame or reconnect. The first run, in the cloud sandbox (2026-11-11): 150 frames a method, all the clip's, about
40 units skipped while waiting for the first IDR picture after joining, 5.8 ms to decode and 1.0 ms to convert a frame.
A clip other than the one streamed fails it from the first frame.

- Not tried yet: an IP camera. live555: below, "live555MediaServer".

### JPEG over RTP

`RtpJpegDepacketizer` rebuilds each frame's JPEG from RFC 2435's packets: DQT, T.81 K.3's Huffman tables, SOF0, DRI and
SOS, around the scan the packets carry (docs/decisions/2026-11-12-live-rtsp-jpeg.md). `RtpJpegDepacketizerTests`
checks every rebuilt JPEG decodes to exactly what the JPEG that was packetized decodes to.

| Recording | Packetizer | RTP/JPEG type | Q |
|---|---|---|---|
| `testsrc-stdhuff.rtp` (make-samples.sh, from `testsrc-stdhuff.avi`) | FFmpeg 6.1, `-c copy -f rtp` | 1 (4:2:0) | 255 |
| `gstreamer/jpeg-422.rtp` | GStreamer 1.24's `rtpjpegpay` | 0 (4:2:2) | 255 |
| `gstreamer/jpeg-420-restart.rtp` | GStreamer, JPEGs with a restart marker every MCU row | 65 | 255 |
| `gstreamer/jpeg-422-restart.rtp` | GStreamer, the same in 4:2:2 | 64 | 255 |
| `gstreamer/jpeg-large.rtp` | GStreamer, 2048x64: wider than RFC 2435's header can say, which then gives 0 | 1 | 255 |

- **GStreamer's recordings are committed** (decision 2), with the JPEGs that went in: 320x240, 5 frames each, made by
  tools/gst-jpeg-record.py from Pillow's JPEGs (quality 50, standard Huffman tables), about 230 KB.
- **FFmpeg sends one table, not two.** Its quantization header's length is 64: its encoder wrote one DQT table for all
  three components. RFC 2435 allows that, and the depacketizer uses the one table for both.
- **Neither packetizer sends Q below 128 or a table length of 0.** So the recordings are rewritten:
  - Q 50 with the in-band tables taken out must give the same frames. Pillow's quality 50 is libjpeg's scaling,
    which is RFC 2435 Appendix A's, and leaves K.1's tables as they are.
  - Q 200 with the tables sent only in the first frame must give the same frames.
  - At Q 255, a length of 0 drops the frame: tables at 255 change every frame, so none are kept.
- **Unit tests:** `ScalesK1sTablesAsAppendixADoes` checks Appendix A's arithmetic at its ends (Q 1 clamps to 255, Q 99
  rounds to 1).
- **Loss:** a frame missing its first, a middle or its last packet is dropped and the others are kept.
- **Refused:** reserved types, dynamic types and reserved Q values throw `NotSupportedException`.
- **Tables:** the depacketizer's copies of T.81's tables equal `ManagedCodecs.Mjpeg`'s.
- **Over 2040 pixels** (issue #527): RFC 2435's header gives the size in 8-pixel units in a byte, so a larger frame's
  is 0, and the size comes from elsewhere:
  - GStreamer's server puts it in the SDP (`a=x-dimensions:2048,64`; `gstreamer/jpeg-large.sdp` is its answer to
    DESCRIBE, recorded by tools/gst-jpeg-record.py): its recording rebuilds to the JPEGs that went in;
  - RFC 6064's `a=framesize:26 2592-1944` is read too, for the track's payload type only, and wins over
    `a=x-dimensions`;
  - ONVIF's RTP header extension (profile 0xFFD8, or 0xFFFF where it goes on), which carries the frame's own JPEG
    marker segments: its SOF0's size wins over the SDP's. Hand-made packets: the extension added to GStreamer's,
    after padding and another segment; another profile, no SOF0, a SOF0 cut short or not marker segments give no size;
  - with no size from anywhere the frame can't be rebuilt, and the player ends with `NotSupportedException`, as before.
- **Mutation entries:** Q below 128, the reused tables, and the fragment offset check.

`LiveRtspJpegTests` plays GStreamer's recordings through `LivePlayer`:
- In lockstep, every frame shown is the JPEG that was sent, decoded and converted. One case has payload type 26 with
  no `a=rtpmap`, one has `a=rtpmap:96 JPEG/90000`.
- An incomplete frame is dropped and counted (`DamagedFrames`, `LostPackets`).
- A reserved type ends the player with `NotSupportedException`.
- GStreamer's 2048x64 recording with its server's SDP shows each frame at 2048x64, the JPEG that was sent.

`RtspProtocolTests` checks the SDP choice: the first H.264 or JPEG video track in SDP order (decision 3).

Real servers:

- **GStreamer 1.24's RTSP server, by hand** (2026-11-12): tools/gst-rtsp-server.py with `JPEG=420` and `JPEG=422`
  (`jpegenc ! rtpjpegpay`, 640x480), with Digest.
  - Each played 100 frames at 25 fps, with none damaged or lost and no reconnects.
  - Decoding took 0.7 to 0.8 ms a frame and converting 0.6 ms.
  - At 2560x1440 (2026-11-16), over 2040 pixels: 50 frames at 2560x1440, none damaged or lost, 6.0 ms to decode and
    3.8 ms to convert a frame.
- **mediamtx 1.21.3, nightly** (tools/rtsp-nightly.py, with Digest).
  - mediamtx drops every frame of FFmpeg's own JPEG push ("received wrong fragment"). The same packets with the one
    table sent as two pass, so it seems to need two tables. Its source wasn't read to confirm.
  - So the script records FFmpeg's packets for a 640x480 MJPEG clip, sends the one table as two (the decoded frames
    are the same), and publishes them itself (ANNOUNCE, SETUP, RECORD).
  - `mcdec --live` checks each frame shown against the clip's. The first run (2026-11-12) showed 100 frames, all the
    clip's, none damaged.

### RTP over UDP

`LivePlayer` asks for RTP over UDP when a server answers 461 to RTP over the RTSP connection
(docs/decisions/2026-11-14-live-rtsp-udp.md). The loopback interface loses and reorders nothing, so the test server does
it on purpose.

- **`RtpReorderBufferTests`** checks the reorder window (50 ms by arrival) on hand-made packets and times:
  - packets in order pass at once, and packets swapped within the window come out in order;
  - a gap is given up once its first held packet has waited the window, and the missing packet, coming after, is
    dropped;
  - duplicates are dropped, held or already passed on;
  - sequence numbers round the wrap.
- **`LiveRtspUdpTests`** runs `RtspTestServer` set to answer 461 to RTP over the connection, as mediamtx with UDP only
  does:
  - In lockstep, every H.264 frame shown over UDP is `H264Decoder`'s for the units so far, and every JPEG frame the
    JPEG that was sent.
  - SETUP goes twice, TCP then UDP from an even port and the next, and a punch packet reaches each server port: an RTP
    header and an empty receiver report.
  - Packets swapped, sent twice, or interleaved with packets of another SSRC or from another address (127.0.0.2) change
    no frame and lose nothing. The strangers are numbered as the next packet, so that taken in, they would push it out
    as a duplicate.
  - A packet 300 ms late drops its frame and counts as lost.
  - A stall says UDP was in use.
- **`RtspProtocolTests`** reads SETUP's `Transport` answers: `interleaved`, `server_port`, `ssrc`, `source`, and only
  the first of several transports.
- **Mutation entries:** the fallback on 461, the reorder window, and the address and SSRC filters.
- **mediamtx 1.21.3, nightly** (tools/rtsp-nightly.py), with `rtspTransports: [udp]`, FFmpeg pushing over UDP too. It
  answers our first SETUP with 461, as measured for the note. The first run (2026-11-14) showed 100 frames, all the
  clip's, with none lost or damaged and no reconnects.
- **A network that loses, repeats and reorders packets** (issue #527):
  - `LiveRtspUdpTests`, by twelve seeds: of GStreamer's 4:2:0 JPEG recording's three middle frames a quarter of the
    packets are dropped and a fifth sent twice, and every frame after the first arrives shuffled. The frames that lost
    nothing are shown as sent, the others are dropped, and `LostPackets` is exactly the packets dropped.
  - Nightly (tools/rtsp-nightly.py), tools/rtsp-lossy-relay.py between mediamtx (UDP only) and `mcdec --live`: it
    passes the RTSP connection on, rewrites each SETUP so that RTP comes through its own ports, and, by a seeded choice,
    drops, repeats or holds back (10 ms) packets for 6 s. Three runs of 400 frames:
    - a twentieth of the packets sent twice and a tenth held back: every frame the clip's, nothing lost, and the last
      receiver report's cumulative loss −68 for 68 packets sent twice, as RFC 3550's A.3 counts a duplicate;
    - 2% dropped, H.264: 23 dropped, `LostPackets` 23 and the report 23; 21 frames damaged, none of the last 265 not the
      clip's, no reconnect (`mcdec --live --lossy`: the last 75 frames must be the clip's);
    - 2% dropped, H.264 and AAC: 14 dropped, `LostPackets` 14, the two tracks' reports 12 and 2 as the relay dropped
      them; the last 75 chunks the clip's but for one loop's first.
    - The relay checks the counts: `LostPackets` against the packets it dropped, and each stream's last receiver
      report against those dropped less those sent twice.
  - By hand (2026-11-15), the same relay for the whole run, with sound: at 10% dropped and 30% dropped (with repeats
    and reordering), `LostPackets` was still exactly the packets dropped (144, and 1622 of 3956), with no reconnect. At
    30% most pictures waited for the next IDR picture (743 of 1499 skipped), and 300 frames took 64 s. The receiver
    reports then trail what was dropped by up to their 5 s.
- **`LossyNetworkTests`**, a network simulated on the test's own clock: each recording played three times over as one
  stream (`h264-main-slices`, `h264-bench-720p`, `h264-b-motion`; AAC from FFmpeg's and GStreamer's packetizers),
  through 0.5 to 3% loss, 2% repeated packets, 5% reordered within the 50 ms window and 1% delayed past it, six seeds
  each, then the reorder window, the depacketizer and the decoder as `LivePlayer` chains them:
  - The window passes packets on in order, each once, and the depacketizer counts as lost exactly what it never passed.
  - A unit not marked damaged is the clean stream's byte for byte, and a unit that came whole is not marked damaged.
  - H.264: every frame the decoder doesn't mark damaged is the clean stream's frame of that time, bit for bit, and an
    IDR picture that came whole gives a clean frame. AAC: every access unit that comes out is the clean stream's.
  - They found two bugs, which neither the twelve-seed test above (JPEG) nor the relay's runs reached. A gap inside
    a picture also marked the next, whole picture damaged (`DamagedFrames` counted too many). And a stream whose
    parameter sets come only in the SDP, whose first IDR picture lost a packet, never showed a picture: they came
    before that picture alone, which was skipped, and every later IDR picture failed for want of them.
    `LiveRtspUdpTests` checks the second through `LivePlayer`: the second pass's frames are shown.
- **Not tried yet:** a real lossy network (Wi-Fi, a WAN), a NAT between camera and viewer, and an IP camera.

### Multicast

`LivePlayer` asks for RTP to a multicast group when a server answers 461 both to RTP over the RTSP connection and to
RTP over UDP to the reader alone (docs/decisions/2026-11-16-live-rtsp-multicast.md).

- **`LiveRtspMulticastTests`** runs `RtspTestServer` set to multicast only, as mediamtx with `rtspTransports:
  [multicast]` is, sending to a group of the test's own on the loopback interface:
  - SETUP goes three times: over the connection, over UDP with the reader's ports, then `RTP/AVP;multicast`, with no
    ports of the reader's and no punch packets;
  - in lockstep, every H.264 frame shown is `H264Decoder`'s for the units so far;
  - AAC and A-law sound each from a group of its own, the chunks the decoder's for the packets in order;
  - a receiver report reaches another member of the group, on its RTCP port, about the stream's SSRC;
  - another sender to the same group and port, numbered as the next packet, changes no frame: only the SSRC the
    answer names is taken (a group's packets may come from any of the camera's addresses, so the address isn't held to
    unless the answer names a `source`);
  - an answer that names no group is retried, and `destination`, `port` and `ttl` are read as mediamtx writes them.
- **mediamtx 1.21.3, by hand** (2026-11-16), `rtspTransports: [multicast]`, FFmpeg publishing over RTMP (mediamtx
  refuses an RTSP publisher there): it answers 461 to both unicast transports, then
  `RTP/AVP;multicast;destination=224.1.0.1;port=8002-8003;ttl=127;ssrc=...`. 300 frames and 567 chunks of AAC, all the
  clip's but the first chunk and a loop's (3 allowed), none lost or damaged, no reconnect.
- **Not tried yet:** a camera's multicast, a network with IGMP snooping or more than one hop between, and IPv6 groups.

### ONVIF

`OnvifDiscovery` and `OnvifDevice` (docs/decisions/2026-11-27-live-onvif.md), from ONVIF Core 26.06, ONVIF Media 24.12, Media2 26.06,
WS-Discovery and the UsernameToken Profile 1.0.

- **`OnvifTests`** against `OnvifTestDevice`, a simulated camera written from the same specifications: a WS-Discovery
  responder (on a port of its own, or joined to 239.255.255.250:3702 on loopback) and an HTTP server answering
  GetServices, GetCapabilities, GetSystemDateAndTime, GetProfiles and GetStreamUri, in other prefixes than the
  library's, checking that each SOAP action names the body's operation:
  - two probes, one a type, each sent three times with its own message ID; a device listing only
    `dn:NetworkVideoTransmitter` is found; the answers of one device merge into one;
  - answers to another probe's message ID, answers of other types (a printer), and datagrams that aren't XML are
    ignored; a document with a DTD is not parsed;
  - the address on the host the device answered from comes first;
  - each profile's RTSP URI, encoding and size, through HTTP Digest (RFC 2617, qop=auth, checked by the device) and
    through the UsernameToken alone, with the device's clock five hours off (the device refuses a token outside five
    minutes of its own time); GetCapabilities where GetServices is a fault; a wrong password and missing credentials
    throw `UnauthorizedAccessException`; an address that doesn't answer is skipped for the next;
  - a device with Media2 alone, which gives a profile's encoder only to a request naming that type and answers in
    Media2's own shapes; Media where a device has both; a profile whose GetStreamUri is an `IncompleteConfiguration`
    fault is left out, and any other fault throws;
  - the PasswordDigest of fixed inputs, against Python's `hashlib`.
  Fifteen mutation entries break these rules (`tools/mutation/mutations.py`), each caught.
- **`OnvifNetworkTests`**, against the same simulated camera:
  - over HTTPS with its self-signed certificate pinned; without the pin, or with another certificate's, nothing is sent
    to it; with a pin, no plain HTTP address is asked, and a media service named over plain HTTP is refused;
  - over IPv6 at `::1`, and at a link-local address found through [FF02::C]:3702, whose zone the device's own URLs lack;
    `LivePlayer` plays from such an address, and the zone isn't in its requests. These need a machine with IPv6: they
    check nothing in the cloud sandbox, which has none, and fail in CI if the runner has none;
  - the zone's rules without a network.
  Six mutation entries, each caught.
- **`OnvifPtzTests`** (docs/decisions/2026-12-29-live-ptz.md, from ONVIF PTZ 26.06), against the simulated camera's PTZ
  service, whose default space is degrees a second and which refuses a request that doesn't name the generic one: moves,
  stop, presets and home with either media service, either authentication and over HTTPS; a camera that only zooms; none
  for a camera or profile that doesn't move; a stop made while the camera is slow over the move arrives after it;
  presets saved, overwritten and removed, and refused while the camera moves or for a name that is taken. Nine mutation
  entries, each caught.
- **`tools/onvif-discovery-check.py`** publishes a camera through Python's `WSDiscovery` 2.1.2 (an independent
  WS-Discovery implementation, in the 2005/04 namespaces ONVIF names) and needs `mcdec --onvif` to find it once, with
  its name, hardware, endpoint and address: with both types, and with `dn:NetworkVideoTransmitter` alone. Both passed
  (2026-11-27, the cloud sandbox, over its multicast).
- **Not tried:** a real camera (with Media or Media2, over HTTPS or IPv6, or moving one); HTTPS with a pinned certificate on Unity's
  Mono; RTP over UDP from a link-local address.

### RTSPS

`RtspSource` takes `rtsps://` URLs: RTSP over TLS, RTP interleaved inside it (docs/decisions/2026-11-15-live-rtsps.md).

- **`LiveRtspsTests`** gives `RtspTestServer` a self-signed certificate the test makes, and serves FFmpeg's recorded RTP
  inside TLS:
  - with the certificate pinned (`CertificateHash`), every unit is received and decoded, none lost or damaged;
  - without a pin (the system's validation) or with another certificate's, the player fails at once, without sending a
    request, and doesn't try again;
  - a 461 over TLS ends with the SRTP error, without a second SETUP for plain UDP;
  - rtsps' default port is 322, and the hash is read with colons or without.
- **Mutation entries:** the default port, the refusal of plain UDP over TLS, and both certificate checks.
- **mediamtx 1.21.3, nightly** (tools/rtsp-nightly.py), with `rtspEncryption: strict` and a certificate openssl makes,
  pinned by `mcdec --live --certificate-hash`, FFmpeg pushing over RTSPS. Measured for the note: it accepts RTP
  over the TLS connection, answers plain UDP with 461 and SRTP without MIKEY with 400. The first run (2026-11-15) showed
  100 frames, all the clip's, with none lost or damaged and no reconnects.
- **Not tried yet:** an IP camera's or an NVR's RTSPS, and TLS through a proxy.

### RTSP over HTTP

`RtspSource.HttpTunnel` tunnels RTSP through HTTP: a GET whose answer carries what the server sends, a POST that
carries the requests in base64, one cookie joining them (docs/decisions/2026-11-16-live-rtsp-http.md).

- **`LiveRtspHttpTests`** runs `RtspTestServer` set to take only tunnelled connections:
  - in lockstep, every H.264 frame shown through the tunnel is `H264Decoder`'s for the units so far, with Digest;
  - a GET and a POST of the stream's path, one cookie of 22 letters and digits, their content types;
  - the keep-alive comes through the POST at half the session's timeout, and no receiver report;
  - over HTTPS with a pinned certificate;
  - a GET answered 404 or 401 fails, 503 is tried again; a 461 to SETUP fails, with no UDP tried;
  - the ports (80, 443 for `rtsps://`, else the URL's) and the path with its query.
- **GStreamer 1.24's RTSP server, by hand** (2026-11-16, tools/gst-rtsp-server.py, Digest): its log shows the tunnel's
  GET and POST joined; 100 frames, none lost or damaged.
- **live555MediaServer, by hand** (2026-11-16, LIVE555 2026.11.08) on port 80: 200 frames, all the clip's, with the
  port in the URL and without. A 640x360 session held for 90 s played on, no reconnect, once the receiver reports were
  left out of the tunnel; with them live555 ended it at 65 s.
- **Not tried yet:** a camera's tunnel, and an HTTP proxy between.

### Audio over RTSP

With `RtspSource.Audio`, `LivePlayer` sets up the camera's first AAC, G.711, G.726 or Opus audio track beside the
video (docs/decisions/2026-11-15-live-rtsp-audio.md; Opus: docs/decisions/2026-11-29-opus-decoder.md, slice 4). It adds
no decoding of its own (`AacDecoder`, `PcmDecoder`, `G726Decoder`, `OpusDecoder`), so the checks are of the packets and
the player.

| Recording (make-samples.sh, `-c copy -f rtp`) | Packetizer | What it has |
|---|---|---|
| `aac-stereo-48k.rtp` | FFmpeg 6.1, RFC 3640, `mode=AAC-hbr` | AAC LC, 9 or 10 access units a packet |
| `aac-stereo-48k-single.rtp` | the same with `-max_delay 0` | one access unit a packet, as cameras send |
| `heaac-stereo-44k.rtp` | the same | HE-AAC (the FDK encoder's stream), 3 to 5 a packet |
| `wav-alaw-codes.rtp` | FFmpeg, RFC 3551 | A-law mono as the static payload type 8, no `a=rtpmap` |
| `wav-mulaw-codes.rtp` | the same | µ-law stereo as `PCMU/8000/2` |
| `aac-stereo-48k-latm.rtp` | FFmpeg, `-rtpflags latm`: RFC 6416's `MP4A-LATM`, `cpresent=0` | AAC LC, an access unit an audioMuxElement, an element a packet |
| `rtp-opus-hybrid.rtp`, `rtp-opus-silk.rtp` | FFmpeg, RFC 7587: `opus/48000/2`, `sprop-stereo=1` | an Opus packet a packet: hybrid that turns into CELT, and SILK stereo (libopus voip samples) |
| `gstreamer/aac-single.rtp` (committed, tools/gst-audio-record.py) | GStreamer 1.24's `rtpmp4gpay`, RFC 3640, `mode=AAC-hbr` | AAC LC (FFmpeg's encoder through `avenc_aac`), one access unit a packet |
| `gstreamer/aac-fragmented.rtp` | the same with `mtu=200` | every access unit over 3 to 5 packets: 163 packets for 41 |
| `gstreamer/alaw.rtp`, `gstreamer/mulaw.rtp` | GStreamer's `rtppcmapay`, `rtppcmupay` | the static payload types 8 and 0 with no `a=rtpmap`, 1024 samples a packet |

- **`RtpAudioDepacketizerTests`**:
  - The access units from FFmpeg's AAC packets are the file's packets byte for byte, and the SDP's `config=` is the
    file's AudioSpecificConfig. FFmpeg's muxer leaves the last access units of a file unsent (those waiting for a
    full packet), so the comparison is of the ones that came, from the first on.
  - The G.711 payloads are the .wav files' bytes, and decode to the same samples.
  - **Hand-made packets**, for what FFmpeg never sends (its encoder writes no access unit larger than a packet): a
    unit fragmented over three packets; one missing a fragment, missing its end, or ended early by the marker (dropped
    and counted once); `AAC-lbr`'s 6-bit sizes; headers that don't fit the packet; a first AU-Index other than 0
    (damaged); another payload type, a repeated packet, a lost one.
  - **Interleaving** (RFC 3640, 3.2.3.2; docs/decisions/2026-11-17-live-rtp-interleaving.md), which no sender at hand
    writes: a packetizer of the tests' own interleaves `aac-stereo-48k-single.rtp`'s access units as the RFC's 2.5
    shows (groups of 9, 3 a packet), and they come back in order, each at its own time, released as soon as those
    before them have come. Then a lost packet with the SDP's bound (5 units) and capped (10 s asked, 250 ms held),
    each release counted packet by packet; a sender interleaving past the cap (its late units dropped and counted);
    the timestamp's wrap; an SDP without `constantDuration` and `maxDisplacement`; a fragmented unit among interleaved
    ones; and through `LivePlayer`, interleaved sound alone as the decoder's chunks in order. The tests' packetizer
    and the depacketizer share one reading of the RFC.
  - The SDP's audio track: the static types 0 and 8, `PCMA` with a rate, `MPEG4-GENERIC` with its parameters in any
    case and order, `opus/48000/2` in any case (and refused at another clock rate), the first format that plays across
    tracks, and what doesn't play by name (`MP4A-LATM` with its config in the stream, a payload type with no
    `a=rtpmap`, `MPEG4-GENERIC` in another mode, or without a `config`).
- **`LiveRtspAudioTests`** runs `RtspTestServer` with a video and an audio recording as two tracks:
  - In lockstep, every chunk taken is the decoder's for the access units in order (AAC LC over the connection and
    over UDP, HE-AAC, A-law, µ-law over UDP, Opus hybrid and CELT over the connection and SILK over UDP), and the
    audio's SETUP is in the video's session, on channels 2 and 3 or a port pair of its own.
  - Without `Audio` there is one SETUP and no sound, even from a server that sends it.
  - The audio's SETUP refused, LATM with its config in the stream (`cpresent=1`), and a `config` the decoder refuses:
    the video plays, `Audio` is null, and
    `Error` or `SkippedAudioCodec` says why.
  - 94 frames never taken leave the newest 23 (0.49 s) and count 71 dropped.
  - A lost packet and a frame the decoder rejects are counted, and the sound goes on.
  - Opus's lost packets are concealed: before the packet after a gap, the decoder's concealment of one packet for each
    lost, five at most (a gap of six concealed as five).
  - Video that stalls while audio still comes reconnects, over the connection and over UDP.
- **Mutation entries:** no audio SETUP without `Audio`, the audio's packets not counting against a stall (both
  transports), the queue's bound, a fragmented unit ending where another starts, and Opus's concealment.
- **mediamtx 1.21.3, nightly** (tools/rtsp-nightly.py): a 640x360 H.264 clip with AAC LC sound (pink noise, FFmpeg's
  encoder without PNS), pushed by FFmpeg, served over the connection and with `rtspTransports: [udp]`.
  `mcdec --live --audio` checks each chunk taken against the clip's decoded audio. A frame's samples depend on the
  frame before it, so the first chunk taken and the first of each loop of the clip are allowed not to be the clip's.
  The first runs (2026-11-15, by hand in the cloud session): 548 and 554 chunks beside 250 frames, 2 not the clip's
  (3 allowed), none dropped or damaged, no packet lost.
- **GStreamer's packetizers** (`RtpAudioDepacketizerTests`, the recordings above): the access units that come back
  are the ones the encoder gave the packetizer, recorded beside the packets, byte for byte and with nothing lost or
  damaged, one a packet and fragmented; the AAC decoder takes them; G.711's bytes come back the same.
- **GStreamer 1.24's RTSP server, by hand** (2026-11-15, `AUDIO=... tools/gst-rtsp-server.py`, played by `mcplay`
  under Xvfb, 22 s each beside the H.264 pattern): `aac` 1005 sound frames, `aac-fragmented` 1014, `alaw` and `mulaw`
  169 packets each, none dropped or damaged, no packet lost; `latm` named by `SkippedAudioCodec` and not played. Its
  sender reports gave both tracks capture times (`mcplay`'s lip sync held 471 to 483 of about 540 pictures, 31 to
  102 ms each), and the sessions took the receiver reports.
- **AAC as LATM** (RFC 6416, issue #527; `RtpLatmTests`):
  - FFmpeg's recording gives back the MP4's access units byte for byte; the AudioSpecificConfig taken out of its
    StreamMuxConfig (`400023203fc0`: `1190`) is the MP4's, less the MP4's sync extension, which says no more.
  - `LatmConfig` reads StreamMuxConfigs built bit by bit: FFmpeg's, GStreamer's (with the backward-compatible sync
    extension), 2 and 64 access units an element, SBR signalled first, SBR and PS in the sync extension, and
    `audioMuxVersion` 1 with the config's length given. It refuses what cameras don't send (several programs or layers,
    frames of a fixed length, `audioMuxVersionA` 1, a program config element, an object type other than AAC LC).
  - The SDP: `cpresent=0` with a config plays; `cpresent` left out (1) or a config it can't read is skipped and named.
  - Hand-made packets: an element over three packets with two access units, a length of 255 and over; data after the
    access units left alone; an element missing its first, a middle or its last packet dropped (after a gap the next
    one is given only if its lengths add up to exactly its bytes, as nothing marks an element's first packet); lengths
    that run past the element; an element larger than its access units can be.
  - `LiveRtspAudioTests` plays the recording through `LivePlayer`, over the connection and over UDP.
  - **GStreamer 1.24's `rtpmp4apay`, by hand** (2026-11-15, its RTSP server with the H.264 pattern): with its default
    MTU and with `mtu=300` (each element over packets), 280 chunks each in 6 s, none dropped or damaged, no packet lost.
- **G.726** (`RtpG726Tests`): FFmpeg's packetizer on the wav-g726-itu samples' codes at each rate, as `G726-N` (each
  byte filled from its least significant bit) and as `AAL2-G726-N` (from its most significant): the SDP names the
  codec and the bits a code, the payloads joined are the file's codes in that packing, whole codes in each packet,
  and through `LivePlayer` every chunk is `G726Decoder`'s for the packets in order, over the connection and over UDP.
  Not tried: GStreamer's `rtpg726pay`, and a camera's G.726.
- **Not tried yet:** an IP camera (their G.711 and one access unit a packet are covered by GStreamer's and FFmpeg's
  packetizers only).

### RTCP receiver reports

Every RTSP session sends a receiver report a track every 5 seconds (RFC 3550, 6.4.2;
docs/decisions/2026-11-15-live-rtcp.md). No sender's RTCP is recorded, so the checks are against the RFC's definitions,
by a parser and sender reports of the tests' own.

- **`RtcpSessionTests`**, on hand-made packets:
  - A.3's counts: the packets expected from the sequence numbers, across their wrap; reordering loses nothing;
    duplicates count as received, so the loss can be negative; the fraction is of each interval's packets and never
    negative.
  - 6.4.1's interarrival jitter, within 3 timestamp units of its formula in floating point over 500 random arrivals,
    the RTP timestamp wrapping on the way; 0 for evenly spaced arrivals.
  - The last sender report's NTP time echoed (its middle 32 bits) with the time since it came, also when it came
    before the stream's first packet; not another SSRC's; truncated RTCP, another version and other packet types
    ignored.
  - A stream whose SSRC changes is counted from there.
- **`LiveRtcpTests`**, through `LivePlayer` on the test's clock:
  - Over the connection: nothing before 5 seconds, then a report on channel 1 and one on channel 3 (the audio's), each
    naming its stream's SSRC and last sequence number, no loss, and the server's sender report with 5 seconds since
    it; again 5 seconds later.
  - Over UDP: the reports reach the server's RTCP port, and a sequence number the server skipped counts as one lost.
- **Mutation entries:** the fraction's floor at 0, a sender report echoed only to its own stream, and the reports'
  sending over UDP.
- **RTCP BYE**: `RtcpSessionTests` reads which BYE is the stream's (alone, in a compound packet, among other SSRCs, with
  a reason; not another SSRC's, not before the first packet, not cut short). `LiveRtcpTests`: the video's BYE over the
  connection and over UDP makes the player connect again after 0.5 s with the test's clock short of the stall timeout;
  the sound's BYE beside a video ends nothing.
- **Not tried yet:** a camera or server that drops a reader without them. mediamtx plays with and without.

### Capture times

Over RTSP, `RgbaFrame.CaptureTime` and `AudioChunk.CaptureTime` place each picture and sound on the camera's clock, by
its RTP timestamp and the track's last sender report (docs/decisions/2026-11-15-live-rtcp.md, point 3). The sender
reports are the tests' own, so the checks are of the arithmetic and of which timestamp a frame takes.

| Recording (make-samples.sh, `-c copy -f rtp`) | What it has |
|---|---|
| `h264-b-motion.rtp` | B pictures (a pyramid): the units' RTP timestamps run 0, 4, 2, 1, 3, 8, 6, 5, 7... frames |

- **`RtcpSessionTests`**: a timestamp after and before the report's, across the timestamp's wrap, at 90 kHz and 8 kHz,
  NTP's era after 2036, null before the first report and after another SSRC's.
- **`LiveRtcpTests`**, through `LivePlayer`:
  - A picture and a sound each take their own track's report, and both are null before it (H.264 and AAC, one frame
    a packet).
  - With B pictures, the k-th frame out has the k-th smallest timestamp, though its unit has another.
  - A B picture sent twice makes the decoder give a frame more than it was given pictures: the frames after it still
    have their own times.
  - Several AAC frames in a packet: each is later than the one before by that one's length.
- **Mutation entries:** the frame's own time rather than its unit's (in `H264Decoder` and in `LivePlayer`), another
  stream's report placing nothing, and the later frames of an AAC packet.
- **mediamtx 1.21.3, by hand** (2026-11-15): its sender reports gave both tracks capture times, and `mcplay`'s lip
  sync held 968 of 976 pictures for the sound (tools/ManagedCodecs.MonoGame.Sample/README.md).
- **Not tried yet:** a camera's own sender reports. JPEG over RTSP's times have no test of their own (a JPEG frame is
  its packets' picture, with nothing reordered).

### live555MediaServer

Many cameras' RTSP servers are built on live555. `tools/live555-check.py` builds live555MediaServer (LIVE555
2026.11.08, the source from Ubuntu's archive, pinned by SHA-256) and plays its files with `mcdec --live`, as the nightly
run does mediamtx's. By hand in the cloud session (2026-11-15, and again 2026-11-17 with the end-of-file runs), not in
any workflow yet. The server streams a file once, from its start for each reader, so each clip is longer than its run
(but for the end-of-file runs); every frame shown and every chunk taken must be the clip's, with no lost packet, damaged
frame or reconnect (but the one at a file's end).

| Run | Shown | What it showed |
|---|---|---|
| `.264`, 720p25 libx264 with B pictures, RTP over the connection | 400 frames | all the clip's |
| `.264` without B pictures | 400 | all the clip's |
| `.mkv`, 640x360 H.264 and AAC LC, `--audio` | 400, 766 chunks | all the clip's, the first chunk too |
| `.264`, 640x360, held for 90 s | 2250 in 92.1 s | all the clip's, no reconnect |
| `.264` with B pictures, RTP over UDP only (461 to the connection) | 400 | all the clip's, none lost |
| `.mkv` with `--audio`, UDP only | 400, 766 chunks | all the clip's |
| `.264` held for 90 s, UDP only | 2250 in 92.1 s | all the clip's, no reconnect |
| `.264` with B pictures, Digest | 400 | all the clip's |
| `.264`, 640x360, a 6 s clip played past its end, over the connection | 200 in 8.9 s | all the clip's; BYE, 1 reconnect, longest wait 0.66 s |
| the same, UDP only | 200 in 8.9 s | the same |

- **What live555 sends:**
  - `Content-Base: rtsp://host/file/`, `a=control:*` for the session and `a=control:track1` a track, and
    `Session: <id>;timeout=65`. All were read as they are.
  - H.264 as `packetization-mode=1` with `sprop-parameter-sets`. The frame rate is the SPS's timing (libx264 writes
    it: 25 fps here); without it live555 assumes 30 fps (its source; not tried).
  - With B pictures its RTP timestamps go up by a frame in decoding order: it doesn't know the pictures' order. The
    frames' times still came out a frame apart, in order (the first 23, over the connection).
  - AAC as `MPEG4-GENERIC`, `mode=AAC-hbr`, one access unit a packet (its sink allows no more), the first real
    sender of that here.
  - Sender reports: over UDP `RgbaFrame.CaptureTime` was null for the first second and set by the 100th frame. Over
    the connection it wasn't looked at.
  - To a UDP SETUP: `destination`, `source`, `client_port` and `server_port=6972-6973`, no `ssrc`.
- **live555MediaServer has no options**, so the script patches its `main()` to read environment variables: a user and
  password (its own `ACCESS_CONTROL` code, with ours instead of fixed ones; live555 has Digest only) and
  `RTSPServer::disableStreamingRTPOverTCP()`, with which it answers 461 to RTP over the connection. The library is built
  as it is.
- **Liveness** (the first server here that drops a silent reader). live555 ends a session it has heard nothing from
  for 65 s: an RTSP request with the session's id counts, and so does an RTCP receiver report (its source, and
  measured). With `LivePlayer` changed for the measurement only, 640x360 held for 90 s, over the connection and over
  UDP alike:
  - neither keep-alives nor receiver reports: the packets stopped at 65 s, the player stalled for 5 s and reconnected
    (1 reconnect, 2250 frames in 97.8 s);
  - receiver reports only: played on, no reconnect;
  - `GET_PARAMETER` keep-alives only (every 32 s, half the timeout): played on, no reconnect.

  So live555MediaServer itself needs no receiver reports from a reader that sends keep-alives. A camera built on
  live555 that doesn't count `GET_PARAMETER` would need them; none was in reach.
- **At a file's end** live555 sends an RTCP BYE and stops, leaving the connection open. `LivePlayer` didn't read BYE
  at first: it stalled for 5 s, reconnected, and the file played again from its start (620 frames of a 500-frame clip:
  1 reconnect, all the clip's). It reads BYE since #571 (docs/decisions/2026-11-15-live-rtcp.md, Since). The
  end-of-file runs (`mcdec --live --reconnects 1`) play a 6 s clip for 200 frames and need a BYE in `Error` and no wait
  between two frames shown of 2.5 s or more:
  - with #571: `Error` "The server ended the stream (RTCP BYE).", 1 reconnect, longest wait 0.66 s (the first backoff,
    0.5 s, and a new session), over the connection and over UDP alike;
  - the same runs with `LivePlayer` from before #571: a stall (`TimeoutException`), longest wait 5.66 s, both failed.
- **Each IDR picture cost a frame not shown** with B pictures (`dropped` 8 of 408, 45 of 2295: one a 2 s GOP). Probably
  the decoder gives its held frames at once at an IDR picture, and the player shows the newest; not looked into.
  Without B pictures, none.
- **G.711:** live555MediaServer serves it only from a `.wav` (static payload types 0 and 8, no `a=rtpmap`), which has
  no video: `LivePlayer` failed with "The camera's SDP has no H.264 or JPEG video track" (2026-11-15). It plays sound
  alone with `RtspSource.Audio` since #553, not tried against live555: `mcdec --live` checks frames, of which there
  are none. Its Matroska demuxer leaves an A-law track out of the SDP. So G.711 beside video wasn't tried. (FFmpeg's .wav
  needs `-bitexact`: live555 answers 404 to one with a `LIST` chunk.)
- **Not tried:** RTSP over HTTP (which live555 offers on port 80, 8000 or 8080), RTSPS and SRTP (it has them, by
  code), H.265 and its other formats, multicast, a file the SPS of which has no timing, and a camera built on live555.
## SMPTE RDD 36

`Rdd36Decoder` (issue #461): 4:2:2 at 10 bits and 4:4:4 at 12, with alpha, progressive and interlaced, from MOV and MXF, against FFmpeg 6.1.1's decoder:
every frame's MD5 and pts, picture type, interlacing, colour and aspect ratio (`Rdd36ConformanceTests`, every
`samples/rdd36-*.mov`, `samples/mxf-rdd36-*.mxf` and mxf-prores-pcm16), and the packets as FFmpeg's demuxers give them (`Mp4ConformanceTests`,
`MxfConformanceTests`). RDD 36 fixes no
inverse transform, only its accuracy; the decoder's arithmetic is FFmpeg's C one, found by measuring its output and
qualified by Annex A of its own (docs/decisions/2026-11-15-rdd36-decoder.md). The references take `-cpuflags 0`:
FFmpeg's x64 SIMD transform gives the same samples on all of them, and parts from its C one only for coefficients no
picture has.

Every sample is made by tools/make-samples.sh from FFmpeg's own encoders; none is Apple-encoded (no such file was
found under a licence that allows it in a public repository), so the decoder has not seen an Apple encoder's frames.

| Sample | Encoder | What it isolates |
| --- | --- | --- |
| `rdd36-ks-{proxy,lt,standard,hq}` | prores_ks ('Lavc') | the four 4:2:2 profiles ('apco', 'apcs', 'apcn', 'apch'); quantization_index chosen per slice for a bit rate (1 to 68); matrices in every frame header; slices of 8, 8 and 4 |
| `rdd36-aw-{proxy,lt,standard,hq}` | prores_aw ('fmpg') | the same profiles from the other encoder, indices in a narrow band; Proxy's chroma matrix not its luma one |
| `rdd36-prores` | `prores` | FFmpeg 6.1's third name, which is prores_aw byte for byte |
| `rdd36-{ks,aw}-edges` | both | 330x250: a picture ending inside its last macroblocks (10 of 16 columns and rows), slices of 8, 8, 4 and 1 |
| `rdd36-ks-slices-{1,2,4,8}` | prores_ks | log2_desired_slice_size_in_mb 0 to 3 on a row of 15 macroblocks |
| `rdd36-ks-flat` | prores_ks | no matrix in the header: the default, 4 everywhere |
| `rdd36-ks-coarse`, `rdd36-{ks,aw}-noise` | both | quantization_index 64 throughout (long runs, small levels); noise at index 1 (levels up to about 3700) |
| `rdd36-{ks,aw}-colour` | both | colour in the frame header and 'colr'; prores_aw's transfer 0 (below) |
| `rdd36-ks-sar`, `rdd36-ks-pcm`, `rdd36-ks-720p` | prores_ks | a 'pasp' of 16:11; beside a PCM track; 1280x720 HQ (450 slices) |
| `rdd36-{ks,aw}-{tff,bff}` | both | interlaced frames, rows from two moments: two pictures a frame, top field first and bottom field first, the interlaced scan |
| `rdd36-{ks,aw}-tff-edges`, `rdd36-ks-bff-noise` | both | 330x250 interlaced: fields of 125 rows, 13 of the last macroblocks' 16; interlaced noise at index 1 (coefficients at every place of the scan) |
| `rdd36-{ks,aw}-4444`, `rdd36-{ks,aw}-4444-xq` | both | 4:4:4 without alpha at both profiles ('ap4h', 'ap4x'), to 12 bits: four blocks a chroma component in an order of their own (Figure 8), the 12-bit transform; bitstream version 0, as both encoders write it |
| `rdd36-{ks,aw}-4444-odd` | both | 331x251: an odd width and height, which 4:4:4 can have |
| `rdd36-ks-4444-bff`, `rdd36-aw-4444-tff` | both | 4:4:4 interlaced |
| `rdd36-ks-4444-noise` | prores_ks | 4:4:4 noise at index 1 |
| `rdd36-ks-4444-alpha8`, `rdd36-ks-4444-alpha16`, `rdd36-aw-4444-alpha` | both | an alpha channel of 8 and of 16 bits (prores_aw writes 16 alone), as a fourth plane: long runs, a ramp and noise |
| `rdd36-ks-4444-alpha-odd`, `rdd36-aw-4444-alpha-edges` | both | alpha at 331x251 and 330x251: values for the columns past the right edge and, as FFmpeg's encoders write and the document doesn't have it, the rows below the bottom one |
| `rdd36-ks-4444-alpha-opaque` | prores_ks | opaque alpha at 320x250: one run a slice, going on below the bottom edge |
| `rdd36-ks-4444-alpha-tff`, `rdd36-aw-4444-alpha-bff` | both | alpha of interlaced frames |
| `rdd36-rw-4444-index` | tools/rdd36-rewrite.py on `rdd36-ks-4444` | bitstream version 1, which RDD 36 asks of 4:4:4 (6.1.1); indices 20 to 224, a zero byte after each component |
| `rdd36-rw-bff` | tools/rdd36-rewrite.py on `rdd36-ks-bff` | an interlaced frame's pictures with longer headers (the second found by the first's picture_size), zero bytes, indices around 128, stuffing after the second |
| `rdd36-rw-*` (others) | tools/rdd36-rewrite.py on `rdd36-ks-standard` | what neither encoder writes: quantization_index 97 to 224 (`index`) and the reserved 0, 225, 255 (`reserved-index`, which FFmpeg takes as 1 and 224); bitstream version 1 in 4:2:2 (`version1`); 1 and 3 zero bytes after each component's data (`zero-byte`, `zero-bytes`); frame and picture headers longer than their elements (`headers`); colour in the frame header alone and an aspect_ratio_information (`header-colour`); stuffing after the picture (all of them) |

| `mxf-rdd36-tff` | prores_ks | MXF, frame-wrapped: 330x250 interlaced, separate fields in the descriptor |
| `mxf-rdd36-4444-alpha` | prores_ks | MXF: 4:4:4 with 16-bit alpha, beside 24-bit PCM |
| `mxf-rdd36-colour` | prores_aw | MXF: colour in the descriptor alone |
| `mxf-rdd36-opatom` | prores_ks | MXF, clip-wrapped (RDD 44 has frame wrapping only, FFmpeg's muxer writes it): the index table cuts the pictures |
| `mxf-prores-pcm16` | FFmpeg's | MXF: a 16:9 picture over 160x120, its pixels' 4:3 from the descriptor |

The MXF mapping is SMPTE RDD 44:2022's. What it allows and FFmpeg's muxer never writes is read from hand-made header
metadata (`MxfHeaderTests`): all six coding labels, the container's label alone, an RGBA descriptor and progressive
segmented frames. RDD 44 gives an interlaced file's height as the bottom field's, so for an odd height
`MxfDemuxer.Video.Height`, twice that, is one row short; the decoded frame has them all, its size being the frame
header's. No encoder at hand writes an odd interlaced height.

What FFmpeg's decoder refuses, and what neither encoder can be made to write, is covered by `Rdd36DecoderTests` on
frames written by the tests' own writer (`Rdd36FrameWriter`, typed from the syntax tables): a slice header longer
than its elements and set reserved bits (FFmpeg refuses both; RDD 36 says to use the sizes and ignore the bits),
odd widths and heights in 4:2:2 (FFmpeg's formats round them down) and pictures inside one block, a picture's random
quantization matrices and every quantization_index, coefficients that wrap past 16 bits, version 2 and later
(refused, 6.4), and every truncation and every byte changed of a frame (`InvalidDataException` or
`NotSupportedException`, nothing else). `Rdd36BitReaderTests` reads back every symbol of every codebook of Tables 9
to 11 and the codewords the document's rules give, `Rdd36IdctTests` checks the transform against blocks measured
from FFmpeg and runs Annex A's accuracy qualification, and the fuzz target `rdd36` takes single frames.

The fast paths against their references: `Rdd36CoefficientsTests` reads random coefficients (pictures' kinds, noise,
levels of any size), cut short and damaged ones and random bytes with the table-driven reader and with the document's
syntax, which must give the same blocks or the same refusal; `Rdd36IdctTests` has the scalar, 128-bit and AVX2
transforms give the reference's samples on random blocks and every flat one. Every sample is decoded with 4 threads too,
and every truncated and changed frame above with 3, to the same frame or the same exception, the uppermost damaged row's.
`WorkerThreadsTests` has the threads themselves (`AacDecoder`'s too) run thousands of short pieces of work, none of it left or
begun when `Run` returns, end without work and start again.

Where the frames' properties are not FFmpeg's: a frame header's colour code 0, which RDD 36 calls unknown (Tables 5
and 6) and FFmpeg shows as H.273's "reserved": the decoder takes the container's then, as for 2 (prores_aw writes 0
for SMPTE 170M's transfer, beside a 'colr' that says it: `rdd36-aw-colour`). And aspect_ratio_information gives the
frames' ratio where the container has no 'pasp' (FFmpeg ignores it; its muxer always writes a 'pasp', so no sample
shows the difference). The range is limited, as 7.5.1 says and FFmpeg reports.

Interlaced frames of an odd height, whose fields differ by a row (and by a macroblock row, or where a one-row frame has
no bottom field), are in `Rdd36DecoderTests` alone: no encoder at hand takes one.

The bit depth follows the frame's sampling: 12 bits for 4:4:4, 10 for 4:2:2. FFmpeg goes by the sample entry ('ap4h' and
'ap4x' at 12 bits, the others at 10), which says the same unless a file's entry belies its frames.

Alpha comes out at 12 bits as FFmpeg gives it, measured for every value there is (`Rdd36DecoderTests` has them all): 8 bits
with their top four repeated below, 16 bits without their last four. RDD 36's rounding (7.5.2, a "should") differs by
one at most, and 0 and the top are transparent and opaque either way.

FFmpeg's encoders differ from the document's alpha syntax (5.3.3) in two ways, and the decoder takes both: values for all
16 rows of the last slices, and no run for a slice's last value if it is the only one of its run. A run beyond the
sixteenth row, or one missing elsewhere, is refused; FFmpeg's decoder decodes those to something.

Alpha beside 4:2:2, which the document allows and neither encoder writes, is refused with `NotSupportedException`. Thumbnails are checked against FFmpeg's scaler (below), and
`MediaPlayerTests` plays RDD 36 from MOV and MXF against the decoder's own frames; both leave the alpha plane out.

## MPEG-2

`Mpeg2Decoder` against FFmpeg 6.1.1's decoder: every frame's MD5 and pts, picture type, interlacing, colour and aspect ratio
(`Mpeg2ConformanceTests`: every `samples/mpeg2-*`, and the MXF samples with MPEG-2), as the packets come, with every returned
frame overwritten, and with each field in a packet of its own; and the packets as FFmpeg's demuxers give them
(`MatroskaConformanceTests`, `MxfConformanceTests`, `Mp4ConformanceTests`). The transform is `SimpleIdct`, FFmpeg's default for MPEG-2 on x64; the
references take `-idct simple`.

| Sample | Made by | What it isolates |
| --- | --- | --- |
| `mpeg2-ipb` | FFmpeg | I, P and B pictures at 354x290, not whole macroblocks |
| `mpeg2-interlaced`, `mpeg2-bff` | FFmpeg | field prediction and field transforms in frame pictures, top and bottom field first |
| `mpeg2-422` | FFmpeg | 4:2:2, the nonlinear quantiser scale, the alternate scan, Table B.15, a 10-bit DC |
| `mpeg2-lowdelay` | FFmpeg | low_delay: each picture shown at once |
| `mpeg2-closed` | FFmpeg | closed groups; 16:9 and BT.709 in a sequence display extension |
| `mpeg2-noise` | FFmpeg | noise at a fine quantiser: long codes and escapes |
| `mpeg2-random-{420,422,444}-{frame,field,mixed}-*` | tools/mpeg2-random.py | random macroblocks: field pictures (I then P among them), 16x8 and dual prime prediction, concealment vectors, 4:4:4, every macroblock type, skipped macroblocks, several slices a row, matrices of the picture's own (the chroma's too), every DC precision, wrapped vectors |
| `mpeg2-random-*-100x40` | the same | progressive sequences |
| `mpeg2-random-420-mixed-{640x48,32x2864,101x43}` | the same | address escapes; slice_vertical_position_extension; odd planes |
| `mxf-mpeg2`, `mxf-mpeg2-b` | FFmpeg | MXF, without and with B pictures |
| `mpeg2-mp4`, `mpeg2-mov` | copies of `-ipb` and a random one | MP4 by object type 0x61; QuickTime's `m2v1` |
| `mpeg2-mov-{xdcam,hdv,d10}` | copies | QuickTime under `xdvb`, `hdv3` (open groups: 'stps') and `mx5p` (608 lines, 576 in the sample entry) |
| `mpeg2-mp4-timecode` | a copy | a timecode track that starts before the picture, and so starts the file |
| `mpeg2-mp4-timecode-fragmented` | FFmpeg's | a drop-frame timecode, its sample in the first fragment |
| `mpeg2-mp4-edit` | a cut copy | an edit list from between keyframes: discarded packets that later pictures are predicted from |
| `mpeg2-leading`, `mpeg2-leading-noedit`, `mpeg2-leading-edit` | cut copies | an open group first, as a camera or a cut starts one: B pictures shown before the I picture, in Matroska, and in MP4 without an edit list and with one that shows them |
| `mpeg2-avi`, `mpeg2-avi-lowdelay` | copies | AVI, decoding times only, with a frame's delay and without |
| `mxf-d10-pcm24`, `mxf-d10-525` | FFmpeg | D-10 in MXF: intra 4:2:2, interlaced, at 625 and 525 lines |

The code tables' check is FFmpeg's: the generator reads the decoder's own tables, so a wrong code would be written and read
alike, and FFmpeg's decoder would read something else.

Where the frames' properties are not FFmpeg's: D-10's aspect ratio is the MXF descriptor's, which FFmpeg's demuxer leaves
out (its muxer writes the shape of all 608 lines, 45:38, over a display height of 576: samples of 18:19). Without a reference, in `Mpeg2DecoderTests` on pictures written by hand: 7.4.3's saturation, which FFmpeg's decoder leaves
out, vectors out of the picture, which it ignores, what is shown after a seek or an error, and what is refused.
`SimpleIdctTests` has the transform's vector paths, added to random samples, against the scalar one, `Mpeg2PredictionTests` likewise the vector predictions, for every size and half position, and the
fuzz target `mpeg2` takes elementary streams. With `Threads`, every sample again (`MatchesFfmpegWithThreads`), and damaged streams give
the same frames and exceptions as on one thread, call by call (`WithThreadsDamagedStreamsGiveTheSame`).

Real files (2026-12-31, by hand but for the two under Real films; downloaded from archive.org, none kept here): every frame's MD5 as
FFmpeg's, with one and four threads, and after a seek to each of up to ten keyframes.

- Sony's XDCAM, an MXF and FFmpeg's MOV of it: 1440x1080 interlaced, 519 pictures, with PCM.
- HDV: JVC's GY-HD101E (720p, 312 pictures), a Canon HV30 (1440x1080, 1005), and two more at 720p (426, 1430).
- NASA's broadcast MXF from Dalet's server: 4:2:2 at 1280x720 and 59.94, its first 64 MiB, 542 pictures.
- DVD-like streams at 720x480: two progressive (605, 889) and an interlaced one (501).

The transport and program streams among them were copied into Matroska first, there being no demuxer for either. The decoder had nothing
wrong; three things around it did. A file cut before its index gave I and P pictures their decoding times (MXF demuxing, below),
and a file that opens in an open group started, for the probe and the thumbnail, at its first B picture. A third
was found by the XDCAM MOV: its timecode track starts two frames before the picture, and ffprobe counts it in the file's start and
duration, as `VideoProbe` does since (mpeg2-mp4-timecode).

Performance notes (2026-12-31; three synthetic 1920x1080 clips at 20 to 25 Mbit/s with B pictures, one of them interlaced; a cloud x64
VM, medians of three interleaved runs of mcdec's last loop): vector predictions, and a coefficient loop with the bit
reader's window in locals (as a ref struct's fields the JIT left it on the stack) and no branch on the sign, took 35 to 39% off
the time a frame: 4.1 to 5.7 ms, 1.4 to 1.7 times FFmpeg's on one thread, where it was 2.2 to 2.6 times.

## Real films

Every sample above is a test pattern encoded to isolate a feature. `tools/realworld.py` (nightly, `realworld.yml`, a job
per film) decodes real ones with `mcdec --dump` and with FFmpeg 6.1 and compares them: each frame's MD5 (`-f framemd5`)
and the audio as floats (`-f f32le`, within 2^-17). The films, pinned by SHA-256, from download.blender.org:

- Sintel's trailer: 1920x1080 H.264 High, 52 s, AAC LC from FAAC 1.26.1 (its encoder delay, signalled only by its
  name, see AAC).
- Elephants Dream, the whole film: 480x270 H.264 Main in an Apple MOV, 11 minutes, with negative composition offsets
  and the AAC configuration in a QuickTime `wave` box (see MP4 demuxing).
- Tears of Steel, the whole film: 1280x534 H.264 Main in a MOV, 12 minutes of live action, with MP3 audio (LAME,
  192 kbit/s joint stereo, QuickTime's `.mp3` entry): within 5.3e-6 of FFmpeg's, 7e-8 on average (by hand,
  2026-11-08, before the nightly run had it).
- Caminandes 2: 1920x1080 H.264 High from MainConcept, 2.5 minutes, CABAC with B pictures and explicit weights in P
  slices, four PPS, AAC LC at 48 kHz.
- Big Buck Bunny, the whole film at 320x180: H.264 Constrained Baseline muxed by FFmpeg in 2008 (Lavf52), 10
  minutes, deblocking off, AAC LC at 48 kHz.
- Big Buck Bunny, the whole film at 640x360: H.264 Constrained Baseline from Apple's encoder, 10 minutes, two slices a
  picture, deblocking off, and 640x359 in its sample entry (see H.264, The container's picture size); AAC LC at
  44.1 kHz.

And four cameras' own MJPEG from archive.org (each licence on its item's page; the files are only downloaded), where
every MJPEG sample above is FFmpeg's or ImageMagick's encoder:

- Three digital cameras' AVIs, a Canon PowerShot's among them: 320x240 at 15 and 640x480 at 30 frames a second, 31
  to 97 s, 4:2:2, with 8- and 16-bit PCM audio, decoded and compared with FFmpeg's, and probed (rate, channels).
- A Nikon Coolpix's QuickTime file: 320x240 MJPEG (`jpeg`) at 15 frames a second, 33 s, starting with a `pnot`
  preview box and no `ftyp`, which `Demuxer.Open` didn't recognise until it was added.

All four matched FFmpeg frame for frame at once (3978 frames); none uses 4:1:1 or 4:4:0, which the samples above
cover (`mjpeg-411`, `mjpeg-440`).

The first run found the three differences those sections describe; the H.264 video itself matched on all three. Of
the three films added later, two matched at once; the third's frames were FFmpeg's but for its last row, which FFmpeg
crops by the container's size.

And two HDV files, MPEG-2 from other encoders than FFmpeg's (MPEG-2, above), each in a MOV with PCM: a Canon HV30's at 1440x1080
and an animation at 1280x720.

### MXF from other writers

Every MXF sample is FFmpeg's own muxers' (or GStreamer's, which adds nothing to them). `tools/realworld.py` also reads
four files from other writers (its PACKET_FILES; a job each), compared packet by packet: `mcdec --packets` against FFmpeg's demuxer's own packets (`ffprobe -fflags
+nofillin+noparse -show_data_hash MD5`), for the video and the first sound track: the codec's name, the sound's rate
and channels, the number of packets, each one's size and MD5, and its presentation and decode times where FFmpeg
gives any; each stream's duration against the header's as ffprobe reads it (`-nofind_stream_info`'s `duration_ts`);
and each packet's keyframe flag and duration against ffprobe's default listing, where libavformat adds them (its
parsers and its intra-only rule: FFmpeg's demuxer itself gives none), wherever that listing holds the same packets
(a parser can cut a file's last partial packet otherwise). Every samples/mxf-*.mxf passes the same comparison
(`tools/realworld.py --packets`). A cloud session can download the files only where its network
settings allow archive.org's data hosts; the comparison was first run in CI, on the branch.

- Two of archive.org's `mxfburger` files (Public Domain Mark, pinned by the SHA-1 archive.org lists), a 9-second
  advertisement: MPEG-2 at 29.97 with B pictures and temporal offsets, 280 pictures, with 16-bit mono and with 24-bit
  5.1 PCM. Their first run found that `MxfDemuxer` never applied a reordered picture's offsets (Temporal offsets,
  under MXF demuxing), and that an open GOP's I picture, which the index gives no random access flag, is a keyframe
  to FFmpeg.
- The first 32 MiB of a NASA broadcast file of 2.6 GB (jsc-pao-video-collection; by HTTP range, pinned by those bytes'
  SHA-256), read as a file cut short: MPEG-2 and 24-bit PCM, 274 packets each, and seven more streams in FFmpeg's
  reading, which are not compared (what they are was not looked at).
- The first 48 MiB of another file of that collection, 12 GB whole (pinned the same way): 3840x2160 H.264 at 59.94,
  every picture a keyframe in the index, and eight mono 24-bit sound tracks, the first of which is compared (the others
  wait for #535). Its first run, before the keyframes and durations were compared, matched packet for packet.

Not compared there: the header's facts beyond the codec, the sound's format and the durations.

## SIMD and ARM64

MJPEG: AVX2 IDCT, DC-only blocks, single-lookup coefficient decoding, buffer reuse, and for machines
without AVX2 (ARM64 among them) an IDCT in cross-platform `Vector128` operations, so the code ARM64 runs is
tested on x64 too (against the scalar IDCT on random blocks, and against FFmpeg with `DOTNET_EnableAVX2=0`, a CI
step): with AVX2 off, 43 and 47% fewer instructions than the scalar IDCT on `testsrc-420.avi` and `noise-q1.avi`
(callgrind), 16 and 18% less time. CI runs every test on ARM64 too (`build-arm64`, GitHub's ubuntu-24.04-arm
runner), against references made there; the H.264 deblocking filter's transposes have a `Vector128` version
for it as well (x64 keeps SSE2's), and that job found 8-bit H.264 throwing PlatformNotSupportedException on
ARM64 before (the chroma filter called SSE2's transposes unchecked).
Decoding straight into the output frame: opt-in, `MjpegDecoder.ZeroCopy` (6% fewer instructions).

## MP4 demuxing

`VideoProbe` (ManagedCodecs.Thumbnails) is checked against ffprobe on every MP4, MOV, Matroska, AVI and MXF sample with H.264, MPEG-2, MJPEG or
RDD 36 video (make-samples.sh's name.probe.json): `format=duration` within 1.5 µs, width and height, sample aspect ratio,
rotation, average frame rate (`r_frame_rate` for RDD 36 in MXF, where ffprobe gives no average), the audio stream's rate and channels, and the start timecode. The duration is the streams' container
durations as FFmpeg reads them: MP4's edits' length, but no longer than the samples they take (JM's field-picture
files edit to the last field's pts, their samples lasting half a frame), else the shorter of 'mdhd''s and the samples'
(mp4-mdhd-duration: no edit list, the video's 'mdhd' shorter, the audio's longer), or the longer in a fragmented file
(its 'mdhd' counts only the samples in 'moov'); AVI's 'strh' length, the audio's too (avi-dropped-frame's MP3
outlasts its video, and the file lasts as long as ffprobe says), except PCM's, which has none in FFmpeg and
ends nothing (avi-mjpeg-pcm-u8's runs 0.2 s past its video; the camera AVIs' a few ms); Matroska's Segment Duration, which
FFmpeg takes as the file's own, from the earliest packet (AAC's, 21 ms before the video, at its CodecDelay), not each
stream's start plus it; without one (mkv-h264-live) ffprobe gives no duration, and the probe's, from the first packet
to the end of the last, is checked against ffprobe's packets. MXF's are the header metadata's track durations (the
material package's, ST 377-1 B.11), as FFmpeg's demuxer reads them, the sound's rescaled from edit units to samples and
rounded to the nearest (`MxfConformanceTests` compares both streams' with name.headers.json); a file cut short keeps the
header's, longer than its packets (mxf-h264-pcm-cut lasts 2 s, as ffprobe says, its packets 1.2 s); a file written to
a pipe has none (FFmpeg's muxer can't go back to write them), and ffprobe then gives no duration: the probe's, from the
first packet to the end of the last, is checked against ffprobe's packets, the sound's alone where the pipe file has
lost its index (mxf-h264-pipe-norip: ffprobe lists no video times there). H.264's size is the decoder's frame size
from the SPS, which can crop the container's.

MP3 (decoded: MP3, below) is `CodecIds.Mp3`: h264-mp3 (FFmpeg's MP4 muxer: `mp4a`, object type 0x6B) and
h264-mp3-mov (its MOV muxer: a `.mp3` sample entry, as in Tears of Steel) are compared packet by packet like the other
MP4 samples, and Mp4DemuxerTests builds object type 0x69 (MPEG-2 audio) and QuickTime's `ms\0U` entry, which FFmpeg's
muxers don't write. In Matroska, mkv-h264-mp3 (`A_MPEG/L3`). `MediaPlayer` plays it on all three (MediaPlayerTests).

The thumbnails' pixels (`RgbaImage`, ManagedCodecs.Thumbnails) are each frame converted to RGBA at its own size (the
matrix and range the frame says; none said, BT.601 and limited range, as FFmpeg's scaler takes them, but full range for
MJPEG, as FFmpeg converts its grey frames; the identity matrix as G, B and R planes, FFmpeg's `gbrp`, h264-444-gbr from
libx264rgb; the nearest chroma sample), scaled down by area and rotated.
`RgbaImageTests` checks the conversion within one level of its definition in double precision (every pixel format,
random samples and matrices), the scaling exactly against the overlap mean summed pixel by pixel, the rotation against
the turned coordinates, and the three together against FFmpeg's first frame of every sample at 3/8 of its size as shown
(make-samples.sh's name.thumb.rgba: `-vf format=rgba,scale=W:H:flags=area+accurate_rnd+full_chroma_int+full_chroma_inp`,
autorotate on; an alpha plane dropped first, thumbnails being opaque). FFmpeg comes out 0 to 3 levels below ours and at most 1 above (2 on ARM64, whose NEON code reduces
the deep samples to 8 bits rounding up more often): its fast YUV to RGB path rounds down
(green most), and its area scaler is within one level of the exact mean once its flags keep RGB from going through YUV
of its own (without them, 10 levels at colour edges). It is not the reference everywhere: from 9 to 14 bits its direct
conversion to RGBA was up to 87 levels from the definition and from its own 8-bit route, so those references reduce to
8 bits first (within 3), and at an odd width or height it leaves the fast path for one that interpolates chroma (up to
194 levels apart at an edge): those two samples, the container crops, have no FFmpeg reference, and the odd sizes are
checked against the definition only. So does 4:1:1 and 4:4:0 at any size (mjpeg-411, mjpeg-440 and mjpeg-440-2x2,
6 levels apart at the first pixel that differed), likewise checked against the definition only.
On ARM64 so does 4:2:2 at a width that is no multiple of 16 (the 330 wide RDD 36 samples), which has its FFmpeg
reference on x64 only: the fast path there is NEON code that doesn't take the width.

`VideoThumbnail.Create` is checked end to end against the same FFmpeg chain and band: at `At` zero on every sample
whose pixels are square (FFmpeg's chain scales the coded size, `Create` the size as shown; but not
rdd36-ks-4444-alpha-opaque, whose 3/8 is not quite its shape), and at times into nine
(name.atNNNN.thumb.rgba, `ffmpeg -ss <t> -i`: between keyframes, on one, a fragmented file that starts late, past an
empty edit, MJPEG, RDD 36, MPEG-2, a fade-in). Not MPEG-2 in MP4 just before an open group's I picture: FFmpeg seeks by decoding
times there and gives that I picture (mpeg2-mp4 at 0.4 s: the frame at 0.48), `Create` the frame asked for, as FFmpeg does from
Matroska. MPEG-2's 4:4:4 random streams have no reference, their colours being beyond what FFmpeg's scaler takes. FFmpeg rescales the time into the stream's time base to the nearest unit and takes the
first frame at or after that, which `Create` does too: where the time base is a frame's that is the frame nearest the
time, not the next (testsrc-420.at610, a quarter frame past 600 ms in AVI's 1/25: the frame at 600; Sintel's trailer
at 5.2208 s in 1/24, below: the frame at 5.2083). `SkipDark` is checked on
h264-fade-in (a keyframe every 0.2 s: the frame at 0.4 s is the first at 10% of white's mean luma). The PNG files are
read back by a reader the tests have from the PNG spec (chunk CRCs bit by bit, inflate, the five filters undone) and,
where ffmpeg is installed (CI), by FFmpeg's PNG decoder, to the byte. The JPEG files (`JpegTests`) are checked piece by
piece against T.81 (the forward DCT within 0.05 of A.3.3's definitional sum, Table F.1's categories, Annex K.1's
tables at quality 50, byte stuffing) and read back by the MJPEG decoder and, where ffmpeg is installed, FFmpeg's,
within PSNR floors set from libjpeg at the same quality and subsampling (which gets the same figures on the test
pictures); one file's SHA-256 is pinned, the arithmetic being integer so every runtime writes it. The fuzzer's `thumbnail` target probes and
thumbnails whole files, and `MalformedInputTests` replays every container finding through it.

On WebAssembly, `tools/wasm-check.sh` compares each video sample's probe facts and a thumbnail (160 x 160 at most,
`SkipDark`; its pixels hashed, not its PNG, whose deflated bytes are the runtime's zlib's) with the native build's,
interpreted and compiled ahead of time: all 362 agree. `tools/realworld.py` probes and thumbnails the films too: the
facts against ffprobe (duration, size, rotation, average frame rate, audio rate and channels), the thumbnail at the
size `Create` chose against FFmpeg's chain at that size and the same default time, in the same band but one level wider
below (Caminandes, BT.709 at a quarter of 1080p, reaches 4 at 44 values: FFmpeg's conversion is up to 3.26 below the
exact one there, ours within 0.97); Big Buck Bunny 640x359, an odd height, is probed but its thumbnail not compared
(FFmpeg's general path, as above).

`VideoStreamInfo`'s colour properties, aspect ratio and rotation are the container's, as FFmpeg's mov demuxer reads
them (6.1.1): the visual sample entry's 'colr' ('nclx', its full range flag clear meaning limited; QuickTime's 'nclc',
without a range; ICC profiles ignored; a later 'colr' replacing an earlier one's values; code points FFmpeg does not
name unspecified) and 'pasp' (in lowest terms; a zero unknown), and the rotation of the track's matrix ('tkhd') times
the movie's ('mvhd'), which FFmpeg multiplies too (a 90-degree 'mvhd' alone gave ffprobe's rotation 90). ffprobe's
stream shows the container's ratio and the rotation (`name.display`, `DisplayTests`; `h264-rotate-90`, `-180`, `-270`
from `-display_rotation`, which ffprobe prints as 90, -180 and -90: here 90, 180, 270); its stream colour is the
decoder's once it has decoded frames, so 'colr' is checked through the frames (`h264-colr-only`, `mjpeg-colr`).
`Mp4DemuxerTests` builds what no muxer at hand writes: 'nclc', a profile between two 'colr's, undefined code points,
boxes cut short, a zero or huge 'pasp', scaled, mirrored and 45-degree matrices. A mirrored matrix (FFmpeg's
`-display_hflip`) is 0 here, where ffprobe prints its rotation: turning such a frame without mirroring it would be
wrong too. FFmpeg's command line turns decoded frames by the rotation (the references take `-noautorotate`); the
decoders here do not.

ISO BMFF (`moov`, `trak`, `stbl` sample tables): packets, timestamps and
codec private data match FFmpeg, for video and audio tracks, fragmented files (moof) included. On every MP4 sample,
`ReadPacketInfo` is checked to be `ReadPackets`'s packets without their data, with no read of the file, and a demuxer of
one track (`MediaTypes.Video` or `Audio`) to give that track's description and packets as one of both does. AVI's
and ADTS's `ReadPacketInfo` are checked the same way on their samples: ADTS's with no read of the file, AVI's reading
only chunk headers, 8 bytes each. `Seek` is checked on every MP4, Matroska and AVI sample (MJPEG), at each keyframe's time, one
tick before and after it, between keyframes, before the first and past the last, in both streams: each stream's
packets after it are the tail of a read from the start, from the last keyframe whose pts is at or before the time
(`SeekTests`). The frame then shown at a time matches FFmpeg's accurate seek (`ffmpeg -seek_timestamp 1 -ss t -i ...
-frames:v 1`, name.seekNNNN.framemd5) between keyframes, on one, in a fragmented file that starts late, past an empty
edit, in MJPEG and in Matroska (`SeekFrameTests`). Audio is trimmed by the edit list as FFmpeg trims it: priming
skipped sample by sample, packets after the edit's end left out.

Edit lists of several edits, which FFmpeg's muxer never writes, come from rewritten samples (`tools/mp4-edit-list.py`,
in `make-samples.sh`): two audio edits, the second from inside a packet; an empty edit between two; two video edits
starting and ending inside a GOP, with B frames; a video edit that ends a second before the track; and both tracks of
a file edited. Their packets are compared with `ffprobe -show_packets` (timestamps, durations, keyframe and discard
flags, MD5), which shows the demuxer's own; `ffmpeg -c copy -f framemd5` keeps decode timestamps going forward, so
it rewrites those of the packets an edit goes back for. FFmpeg's reading, which these follow:

- Video: an edit is decoded from the keyframe before its first frame, and on to the second keyframe after its end (the
  first without composition offsets: B frames after the first keyframe can still belong to the edit); the frames
  shown outside it are discarded. The frames come out exactly as the edit says.
- Audio: a second of packets before an edit is decoded and discarded, which primes the decoder (the overlap of the
  filterbank, the noise generator's state). The first edit starts inside the packet its media time falls in (skip
  samples), a later one at the next whole packet, so up to 1023 samples late; each edit takes the whole packet its
  end falls in. Packet durations run up to the next packet's dts where that comes later, and the last one's to the
  end of the edits, longer than 1024 if need be, but not past the media's end (an edit whose duration, rounded up in
  the movie's timescale, runs past it: aac-fdk-pce-remux).
- An empty edit after a real one plays the media from its start for its duration, FFmpeg reading its media time, -1,
  as a time like any other (the spec has it as a gap).
- Where the first pts shown (of a frame not discarded), less the empty edits before the first real one, comes after 0,
  every time of the track moves back so that it is 0 (FFmpeg's `mov_fix_index`): an edit whose media time is before
  the first composition offset, which FFmpeg's muxer never writes (it sets the first offset as the media time), but
  other muxers do (Caminandes: Gran Dillama, media time 0 and a first offset of 1000; issue #252).
  `h264-edit-zero`, `h264-edit-gap` (past a discarded first frame, which doesn't count) and `h264-edit-empty-zero`.

Negative composition offsets: in the `moov`'s own `ctts` (`h264-negative-ctts`, `-movflags negative_cts_offsets`
unfragmented), FFmpeg moves every dts back by the most negative offset (of all entries but the last two), so the pts
keep their times and an edit list's end is taken in them; in fragments (`fmp4-negative-cts`), every pts forward by it.
An offset in the last two entries more negative than that puts a pts before its dts, which FFmpeg keeps for H.264
(`h264-negative-ctts-last`, packets only: FFmpeg's command line drops that frame as its pts goes back). Not matched:
for a codec without reordering (MJPEG, audio), which no encoder gives a 'ctts', FFmpeg's generic demuxing makes the dts
the pts (Mp4DemuxerTests checks the shift on such a table, not that dts).
Elephants Dream (an Apple-made MOV, offsets down to -600 of a second's 600) had its last 24 frames discarded as past
its edit's end until the first was read that way. QuickTime files (`aac-quicktime`, FFmpeg's `-f mov`) put the AAC
`esds` in a `wave` box of the sound description.

`Mp4Demuxer.StartTimecode` is compared with ffprobe's `timecode` tag on every MP4 and MOV sample (`Mp4TimecodeTests`; two have one,
mpeg2-mp4-timecode and, drop-frame and in a fragment, mpeg2-mp4-timecode-fragmented). The rest is measured by changing a file's fields:
no timecode without a base, a timescale or a frame duration, nor with drop frame at a base that isn't a multiple of 30; the base, not the frame
duration, counts the frames; an edit list doesn't move it. It differs from ffprobe where the file gives nothing a `Timecode` can say, and is null:
a negative frame number (ffprobe: -00:00:01:00) and a sample past the end of the file (ffprobe: 00:00:00:00).

Matroska's and AVI's start timecodes are text, a TIMECODE tag (mkv-timecode the file's, mkv-timecode-track the video track's, which comes first)
and the INFO list's 'ISMP' (avi-timecode). ffprobe prints the text as it is; `MatroskaDemuxer.StartTimecode` and `AviDemuxer.StartTimecode`
make a frame number of it at the video's rate, rounded, so text that is no timecode there gives null: another format, a frame past the
rate, a code that drop frame drops, or drop frame at a rate that has none. Drop frame written with '.' prints with ';'
(`TimecodeTextTests`).

## AVI audio

`AviDemuxer.AudioTracks` lists every audio stream, `Audio` being the first unless `SelectAudio` chooses others
(docs/decisions/2026-11-08-avi-audio.md, 2026-11-15-sound-tracks.md); `AviConformanceTests` compares each one's
packets, read alone, with ffprobe's (name.packets.csv: size and MD5 of every packet, pts, dts and duration where
FFmpeg gives them) and its codec private data with FFmpeg's extradata, on every AVI sample:

| Sample | What |
| --- | --- |
| avi-dropped-frame, avi-mjpeg-mp3 | MP3 as FFmpeg's muxer writes it: a frame a chunk, dwScale 1152, mono and stereo |
| avi-mjpeg-aac | AAC, a frame a chunk, its AudioSpecificConfig in the WAVEFORMATEX's extra bytes |
| avi-mjpeg-pcm | 16-bit PCM (dwSampleSize 2): a packet a chunk of 1024 samples, timed in samples; `CodecIds.PcmS16Le` |
| avi-mjpeg-pcm-u8 | 8-bit unsigned PCM at 11.025 kHz, stereo (dwSampleSize 2); `CodecIds.PcmU8` |
| avi-mjpeg-ima | 4-bit IMA ADPCM at 22.05 kHz, stereo, in 512-byte blocks: a packet a block, timed in blocks (dwScale wSamplesPerBlock); `CodecIds.AdpcmImaWav` |
| avi-mjpeg-ms-adpcm | Microsoft ADPCM at 22.05 kHz, stereo, in 512-byte blocks, timed as IMA's; `CodecIds.AdpcmMs` |
| avi-mjpeg-mp3-cbr | MP3 in the CBR layout of VirtualDub and older muxers, written by `tools/avi-mp3-cbr.py` |
| avi-mjpeg-three-audio | Three audio streams, MP3 stereo, 16-bit PCM mono and AAC, each a tone of its own: each read alone, and all three in one pass in ffprobe's file order; a seek by one before choosing the others; `PlaybackOptions.AudioTrack` plays each (`AudioPlayerTests`) |

The CBR layout (dwScale 1, dwRate the bytes a second, dwSampleSize 1) cuts its chunks anywhere in a frame:
`tools/avi-mp3-cbr.py` rewrites an FFmpeg AVI's MP3 into chunks of 417, 1000, 61, 731, 2048 and 5 bytes in turn,
without its 'idx1', and FFmpeg decodes the result to the same samples as the original. The demuxer re-splits it into
whole frames by their headers, skipping bytes that start none, as FFmpeg's parser resynchronizes
(`CbrMp3_SkipsBytesThatStartNoFrame` puts junk before a chunk's data; a mutation entry). Its frames' bytes are
FFmpeg's; their times are their sample positions (time base 1 / the sample rate), where FFmpeg's are its parser's
interpolation in a byte's time base, up to 10 ticks (1.25 ms) behind each frame's byte offset: compared within
1.5 ms. The decoded audio of the three MP3 samples is checked against FFmpeg's as the other MP3 samples are
(name.mp3.trim.f32, within 2^-17), and `MediaPlayerTests` plays the two MP3 and the AAC sample against the decoders'
own output. `PcmDecoderTests` decodes the two PCM samples exactly as FFmpeg does (name.pcm.f32, its `-f f32le`
output, compared bit for bit: (x - 128) / 128 and x / 32768) and `MediaPlayerTests` plays them; a packet's bytes after
its last whole sample frame are ignored and one shorter than a frame refused, as FFmpeg's decoder does (checked on raw
`-f s16le` input; a unit test and a mutation entry, since AVI chunks are whole frames in every sample). PCM of other
depths (24 and 32 bits, WAVE_FORMAT_EXTENSIBLE) stays `0x0001`, not decoded. `ImaAdpcmDecoderTests` decodes the IMA ADPCM sample exactly as
FFmpeg does (name.ima.f32), and hand-built blocks as FFmpeg decodes the same blocks in a WAV file: its difference
rounded once, (2 * magnitude + 1) * step / 8, up to 2 above IMA's recommended practice's shifts; a packet of several
blocks; a block cut short, which gives its whole groups of 4 bytes a channel (a mutation entry each); the channels'
turns. IMA ADPCM at 2, 3 and 5 bits (FFmpeg decodes them; its encoder writes 4) stays `0x0011`, not decoded
(docs/decisions/2026-11-10-ima-adpcm.md). After a `Seek` (in either stream) the audio starts at its last packet at or before the time asked for,
as `SeekTests` checks for every demuxer's streams.

Audio with a dwSampleSize comes in pieces of chunks, as FFmpeg's demuxer cuts them: 1024 blocks below 32 bytes a block,
one block from 32 bytes up (IMA and MS ADPCM's 1024-byte blocks, 8-channel 32-bit PCM), the whole chunk at 1 byte
(8-bit mono), each timed by all the bytes before it over dwSampleSize, rounded down (after two chunks of 1001 bytes at
2 bytes a block: 1001), and lasting its own bytes over it. FFmpeg's muxer writes PCM in chunks of 1024 samples, so no
sample shows the cutting: ffprobe did, on FFmpeg AVIs whose PCM chunks were merged into larger and odd-sized ones
(16-bit mono and stereo, 24-bit stereo, 16-bit 5.1, 8-bit mono, 32-bit 7.1, IMA and MS ADPCM), and
`AviDemuxerTests.CutsAudioChunksAsFfmpeg` checks its sizes and times on hand-built files. Not checked against FFmpeg:
format tag 0x50 (MPEG Layer I and II) with Layer III frames, Microsoft ADPCM, AC-3. H.264 in AVI: see H.264, Annex B.

## PCM in QuickTime and Matroska

`PcmDecoder` takes PCM as FFmpeg's pcm_* decoders name it (docs/decisions/2026-11-10-pcm-containers.md): unsigned
8-bit; signed 16, 24 and 32 bits, little- and big-endian; 32- and 64-bit float, both orders. FFmpeg's float output is a
formula for each ((x - 128) / 128, x / 2^15, x / 2^23 and x / 2^31; floats as they are, doubles rounded), checked bit
for bit on 20000 random values per format, and `PcmDecoderTests.ConvertsEveryFormatByTheDefinition` holds the decoder
to it on random bytes. `PcmDecoderTests.MatchesFfmpegExactly` decodes every sample with a name.pcm.f32 reference
(FFmpeg's `-f f32le`) bit for bit, and `MediaPlayerTests` plays three of them:

| Sample | What |
| --- | --- |
| mov-pcm-u8, mov-pcm-s16le, mov-pcm-s16be | QuickTime's 'raw ', 'sowt' and 'twos' (stereo) |
| mov-pcm-s24le, mov-pcm-s32be, mov-pcm-f32le, mov-pcm-f64be | 'in24', 'in32', 'fl32' and 'fl64', their byte order an 'enda' box in the 'wave' box |
| mkv-pcm-u8, mkv-pcm-s24le, mkv-pcm-s32le | A_PCM/INT/LIT at BitDepth 8 (unsigned, as FFmpeg reads it), 24 and 32 |
| mkv-pcm-s16be, mkv-pcm-s32be | A_PCM/INT/BIG at 16 and 32 |
| mkv-pcm-f32le, mkv-pcm-f64le | A_PCM/FLOAT/IEEE at 32 and 64 |
| mkv-lace-fixed | A_PCM/INT/LIT at 16, in fixed-size lacing |
| mov-pcm-alaw, mov-pcm-mulaw | G.711 A-law and μ-law (stereo), QuickTime's 'alaw' and 'ulaw' |
| wav-alaw-codes, wav-mulaw-codes | G.711 in .wav files (format tags 6 and 7), each of the 256 codes four times (μ-law in stereo) |

G.711 (`CodecIds.PcmAlaw`, `CodecIds.PcmMulaw`) expands each byte by the standard's tables, A-law on a 13-bit scale and
μ-law on a 14-bit one, shifted to 16 bits as FFmpeg's decoders give them; `wav-alaw-codes` and `wav-mulaw-codes` hold
every code, so every value is checked against FFmpeg, and `PcmDecoderTests.ExpandsG711` names the extremes (A-law ±8 to
±32256, μ-law 0 to ±32124). In Matroska FFmpeg's muxer writes them as A_MS/ACM (a WAVEFORMATEX in CodecPrivate), which
the Matroska demuxer doesn't read: such tracks keep their Codec ID, undecoded.

QuickTime's PCM has one 'stts' tick a sample frame, and FFmpeg's mov demuxer reads it by chunk, each cut in pieces of up
to 1024 frames (their bytes the frames' whatever 'stsz' says, timed by the frames before them). Its muxer writes chunks of
1024, so the samples' packets show only whole chunks: `Mp4DemuxerTests.CutsQuickTimePcmChunksAsFfmpeg` builds chunks of
1500, 1500 and 700 frames and checks the packets ffprobe gives that very file (1024 + 476 twice, then 700); a mutation
entry.

ISO MP4's `ipcm` and `fpcm` (ISO/IEC 23003-5, as FFmpeg's mp4 muxer writes PCM) take their depth and byte order from a
`pcmC` box (format_flags bit 0 little-endian, PCM_sample_size): `mp4-pcm-s16le`, `-s16be` (stereo), `-s32le`, `-f32le`
(stereo), `-f32be` and `-f64le` decode exactly. FFmpeg cuts their pieces by 'stsz''s sample size, not the codec's: its
6.1 muxer writes 24-bit samples (3 bytes in 'stsz') under a `pcmC` of 32 bits and reads them back as 32-bit samples in
3072-byte pieces. `mp4-pcm-s24le` is that file, which decodes as FFmpeg decodes it (a mutation entry).

Not from FFmpeg's muxers, so not checked against FFmpeg: QuickTime's `lpcm` (sound description version 2, its format
in flags) and 'twos' at 8 bits (signed 8-bit), which keep their entry's name, undecoded; big-endian float in Matroska
(FFmpeg's muxer refuses it, and A_PCM/FLOAT/IEEE has no order of its own); `ipcm` at 8 bits.

## .wav files

`WavDemuxer` reads RIFF WAVE files: the 'fmt ' chunk's WAVEFORMATEX named as AVI's audio (`WaveFormat`, shared: integer
PCM by wBitsPerSample, float PCM, WAVE_FORMAT_EXTENSIBLE by its sub-format's tag, IMA and Microsoft ADPCM, MP3), other chunks
skipped. `WavDemuxerTests.MatchesFfmpegPacketByPacket` compares every samples/*.wav with ffprobe's packets (size, MD5,
pts, dts, duration): FFmpeg's wav demuxer reads 4096 bytes a packet rounded down to whole blocks (nBlockAlign), timed in
samples, and MP3 by frames, as its parser cuts them. Their decoded audio is checked as the other samples' are
(name.pcm.f32, name.ima.f32, name.msadpcm.f32 exactly; name.mp3.trim.f32 within 2^-17).

| Sample | What |
| --- | --- |
| wav-pcm-u8, wav-pcm-s16 | Format tag 1: 8-bit mono (4096-byte packets), 16-bit stereo |
| wav-pcm-s24, wav-pcm-f32, wav-pcm-s16-6ch | WAVE_FORMAT_EXTENSIBLE (FFmpeg's muxer writes it above 16 bits, for float and above 2 channels): blocks of 6 and 12 bytes make packets of 4092 |
| wav-ima | IMA ADPCM, stereo, 1024-byte blocks: packets of 4, the last 1 |
| wav-ms-adpcm | Microsoft ADPCM, mono, 1024-byte blocks: packets of 4 |
| wav-mp3 | MP3 (tag 0x55), a packet a frame |

Built by hand (`WavDemuxerTests`), since FFmpeg's muxer writes neither: chunks before and after 'data', an odd-sized
one padded; a 'data' size of 0xFFFFFFFF (a recording never closed) or 0, which runs to the end of the file (as ffprobe reads it); blocks longer
than 4096 bytes, a packet each. Formats FFmpeg names otherwise keep their tag (`0x0031` for GSM 6.10), timed by
nAvgBytesPerSec, unchecked; AAC in WAV is named but no sample has it. RF64 and Wave64 are not read. AVI shares the
naming: `avi-mjpeg-pcm-s24` and `avi-mjpeg-pcm-f32` (format tags 1 and 3) decode exactly too.

Microsoft ADPCM (`MsAdpcmDecoder`, docs/decisions/2026-11-10-ms-adpcm.md): `wav-ms-adpcm` and `avi-mjpeg-ms-adpcm`
(stereo, 512-byte blocks, a loud tone beside quiet ones) decode exactly as FFmpeg (name.msadpcm.f32). FFmpeg's rules
the format lacks: the standard coefficient table whatever the file lists (a file with an altered table decodes to
FFmpeg's same samples, a unit test), a predictor index past 6 refused, and the step capped at INT_MAX / 768 (a mutation
entry). Hand-built blocks decode as FFmpeg decodes them in a WAV file: predictors 0, 1, 3 and 6, a negative step, a
step driven to the cap, a block cut short (its header's two samples and two a byte), stereo's pairing of the channels
in each byte.

G.726 (`G726Decoder`, docs/decisions/2026-11-15-g726.md) is the one decoder here not checked against FFmpeg: FFmpeg's
adpcm_g726 is a codec of its own, not the Recommendation's (on FFmpeg's own 40 kbit/s tone, 10386 of 10400 samples
differ, 7.3 dB apart). Its reference is `tools/g726-reference.py`, whose `verify` passes all 56 of the Recommendation's
test sequences (Appendix II, from the ITU-T Software Tool Library; by hand, 2026-11-16, not committed), and which writes
name.g726.f32 for every G.726 sample. `G726DecoderTests` decodes each exactly to it, at each rate:

| Sample | What it is |
|---|---|
| wav-g726-16 to wav-g726-40 | FFmpeg's encoder on a tone, as FFmpeg writes .wav files (tag 0x45, wBitsPerSample the bits a code) |
| wav-g726-itu-16 to -40 | the Recommendation's encoder on a loud sweep with quiet stretches and steps: the tone and transition detector, the poles' limits, the output's |
| wav-g726-codes-16 to -40 | random codes, as no encoder sends them: the 16-bit wraps of the predictor's sums |

Sun Microsystems' public-domain g72x code (as SoX carries it; 24, 32 and 40 kbit/s), run by hand on the three tone
files, gave `G726Decoder`'s samples, every one. FFmpeg's output is kept as name.g726.ffmpeg.f32 to show the difference;
nothing checks it. Also: RTP's packing (from each byte's least significant bit) decodes alike, packets cut anywhere
between codes give the same samples, a packet's bits after its last whole code are ignored, and the format tag in mono
at 2 to 5 bits only. Over RTSP: Audio over RTSP, above.

`Seek` starts at the packet whose samples hold the time (every packet is a keyframe), among the packets listed when
opening: the tail of a read from the start, as `IDemuxer.Seek` asks and `SeekTests` checks on every .wav sample.
FFmpeg's own wav seek starts a packet at the exact sample instead (ffprobe `-read_intervals 0.5%` on 16-bit stereo at
22.05 kHz: a packet at 11025, where a read from the start has them at 10240 and 11264), so its packets after a seek
are not a read's; the samples before the time are dropped by whoever wants it, as for the other demuxers.

## Matroska and WebM demuxing

`MatroskaConformanceTests` compares every packet of every samples/*.mkv and *.webm with FFmpeg's demuxer: pts, size,
MD5 and keyframe flag with `ffprobe -show_packets -show_data_hash MD5` (name.packets.csv), the durations the file gives
with the same under `-fflags +nofillin+noparse` (name.packets.nofillin.csv: N/A where libavformat or a parser would
fill one in), the CodecPrivate with name.packets.framemd5's extradata, and the streams' size, sample aspect ratio,
time base, rate, channels and the file's duration with `ffprobe -show_streams` (name.streams). The samples: H.264 with
B-frames and AAC (CodecDelay), the same written live (no Cues, no Duration), VP9 and Opus in WebM, MJPEG with a display
aspect ratio and a Colour element, and three that tools/mkv-rewrite.py rewrites into what FFmpeg's muxer never writes:
Xiph and EBML lacing of the AAC frames with the video in BlockGroups, and fixed-size lacing of PCM in clusters of
unknown size; and with the video's frames and CodecPrivate compressed with zlib (mkv-zlib), and AAC whose last block
has a DiscardPadding (mkv-aac-padding, whose decoded audio, `.trim.f32`, is FFmpeg's without the padding). The
rotated H.264 samples remuxed (mkv-h264-rotate-*: a Projection's ProjectionPoseRoll, as FFmpeg writes a rotation)
check `Rotation` with DisplayTests, and Opus's DiscardPadding (webm-vp9-opus's last packet) `SkipEndSamples` against
FFmpeg's skip-samples side data. MatroskaDemuxerTests builds files for the rest: header stripping, a zlib frame cut
short (its Adler-32, which .NET's inflater doesn't check, fails), Xiph sizes of 255 and over, EBML differences in two
bytes, a lace whose duration doesn't divide evenly, a negative DiscardPadding (samples at the start) and its rounding,
a Projection with a yaw or another angle (no rotation), the old AAC Codec IDs without a CodecPrivate, files broken
off, and every byte of a file changed (InvalidDataException or NotSupportedException, nothing else).
The H.264 and MJPEG samples are also decoded frame by frame against FFmpeg (H264ConformanceTests, MjpegConformanceTests:
bit-exact, threads and the async API too), and the AAC ones sample by sample (AacConformanceTests).

Where FFmpeg differs from what the file says, it is followed:

- Timestamps are moved back by the track's CodecDelay, rounded to the nearest tick (Opus's 6.5 ms to 7), so AAC's and
  Opus's first packets come at negative times; no `SkipSamples` (FFmpeg gives none for AAC in Matroska, and decodes
  every sample of it, the encoder delay included).
- A lace's duration is the DefaultDuration times its frames, in nanoseconds, then divided into ticks; each frame's share
  rounds down, the remainder to the later frames, and each frame's timestamp is the one before plus its share.
- With no DisplayWidth and DisplayHeight the sample aspect ratio is 1:1 (their defaults are the pixel size); with a
  DisplayUnit of 3 (a display aspect ratio, as FFmpeg's muxer writes) the ratio is computed the same way.
- DiscardPadding, in nanoseconds, becomes samples at the track's rate rounded to nearest: a positive one at the end of
  the block's last frame (`SkipEndSamples`), a negative one at the start of its first (`SkipSamples`).
- Every frame of a keyframe block is a keyframe, as ffprobe shows audio (libavformat marks intra-only codecs' packets;
  FFmpeg's demuxer itself marks only a lace's first frame).

What isn't compared exactly: decode times, which Matroska doesn't store. FFmpeg derives them from the presentation
times delayed by the reorder depth the H.264 SPS declares (libx264 with `-bf 2` declares 2 where 1 suffices); the
demuxer takes the fewest frames that keep each dts at or before its pts, so its dts are at or after FFmpeg's, and the
test checks that, that they never go back, and that none is after its pts. Audio frames without a duration in the
file (FFmpeg's muxer writes no DefaultDuration for AAC; libavformat fills in 1024 samples' worth, rounded down) run
to the track's next frame, which the test checks against FFmpeg's next pts; Opus's durations come from FFmpeg's
parser, which reads the packets, so they too are compared that way.

## More than two channels, downmixed to stereo (the players)

`MediaPlayer`, `AudioPlayer` and `LivePlayer` give stereo: more than two channels are downmixed as FFmpeg 6.1's `-ac 2`
does in float (docs/decisions/2026-11-17-more-than-two-channels.md). `DownmixTests` checks:

- each speaker's weights for the 22 layouts they were measured on (a tone of its own on each channel through `-ac 2`,
  least squares on the output), and FFmpeg's default layout for a count with none named (3 to 8 channels);
- the players' samples against FFmpeg's downmix of the decoded audio (name.stereo.f32, `-ac 2 -f f32le`), within 4 x
  2^-17 (AAC's own difference from FFmpeg's decoder, AacConformanceTests, over the channels a side sums):

| Sample | Layout, and where it comes from |
|---|---|
| aac-3.0, aac-4.0, aac-adts-7.1 | AAC channel configurations 3, 4 and 7, FFmpeg's encoder, a tone a channel |
| aac-mp4-3.0.mp4 | 3.0 in MP4, the priming packet left out by the edit list (decoded for its overlap, not played) |
| aac-5.1.mp4, aac-adts-5.1-id3, aac-7.1.mp4 | configurations 6 and 7 |
| aac-quad-pce, aac-adts-pce, aac-fdk-pce | a program config element: quad (FFmpeg's encoder's own for it) and 5.1 (FFmpeg's, the FDK encoder's) |
| wav-pcm-quad, wav-pcm-7.1, wav-pcm-s16-6ch | WAVEFORMATEXTENSIBLE's channel mask (quad is not the default for four channels) |
| mkv-pcm-4ch, mkv-pcm-8ch | none named (Matroska): FFmpeg's default for the count, 4.0 and 7.1 |

Not checked against a file: a multichannel frame trimmed mid-frame (a unit test: the layout is kept), the top speakers and the layouts no encoder here writes (their weights are the measured
ones, unit tests only), and more than eight channels with no layout, which FFmpeg can't downmix (none is the default
for the count): the first two play, as before.

## Several sound tracks (MP4, QuickTime, Matroska, AVI)

`Mp4Demuxer`, `MatroskaDemuxer` and `AviDemuxer` list every sound track (`AudioTracks`), with ffprobe's stream index,
language, title and default disposition, and give the one FFmpeg's command line plays until another is chosen
(docs/decisions/2026-11-15-sound-tracks.md, where what each file says and how FFmpeg reads it are measured).
`AudioTracksTests` compares the list with ffprobe's (name.audiotracks.json) and `Audio` with the stream FFmpeg's command
line maps (name.audioplayed) on every MP4, QuickTime, Matroska and AVI sample; the conformance tests compare every track's
packets with FFmpeg's, each read alone and several in one pass. The samples: mp4-audio-tracks (the second track marked
default), mov-audio-tracks (QuickTime's Macintosh language codes), mkv-audio-tracks (the first marked default, with
fewer channels) and mkv-audio-nodefault (none marked: the most channels), and avi-audio-channels (AVI marks none: a mono stream before a
stereo one, the second plays). What FFmpeg's muxers don't write is checked
by patching: Matroska without Language or FlagDefault, or with "und", and every Macintosh language code (0 to 0x3FF)
and the packed codes' top bit, each against ffprobe's answer. Channels are ffprobe's decoder's (HE-AAC's parametric
stereo reports two for a mono track) and are compared on the samples made for the choice only.

## MXF demuxing

`MxfDemuxer` (#469) finds a file's partitions (SMPTE ST 377-1 6.2, 7, 12), reads its header metadata (9, Annexes A,
B, F, G) and its index tables (11), and gives the frame-wrapped essence of the first picture and sound tracks as
packets. `MxfPartitionTests` compares every samples/*.mxf with the partition packs FFmpeg's demuxer reads
(`ffprobe -v trace -show_packets`, its "PartitionPack:" lines: ThisPartition, PreviousPartition, FooterPartition,
IndexSID and BodySID, in name.partitions.csv), and checks that the three ways of finding them (the random index pack,
the chain back from the footer by PreviousPartition, and a walk over every KLV item) agree on each. The samples, from
FFmpeg's `-f mxf` muxer (OP1a, H.264 and 24-bit PCM): a header, body and footer partition with a random index pack
(mxf-h264-pcm); 20 s, for a body partition with index table segments beside the essence (mxf-h264-index); written to
a pipe, so the header and body packs leave FooterPartition 0 (mxf-h264-pipe). tools/mxf-rewrite.py makes what FFmpeg's
muxer never writes, each against its source's reference: no random index pack (mxf-h264-pcm-norip, found back from the
footer; mxf-h264-pipe-norip, found by the walk, where FFmpeg's demuxer never reads the footer) and a 1 KiB run-in
(mxf-h264-pcm-runin). Hand-made bytes cover the rest: BER lengths (the long form for short lengths, 0x80 and more than
nine bytes refused), keys whose version byte differs (the fill item's two keys), partition packs whose essence
container batch doesn't hold together, a random index pack that lists a partition that isn't there or gives a wrong
BodySID, a PreviousPartition chain that loops, the run-in's 64 KiB limit, and a file cut inside an item's value, length
or key, or inside a partition pack (the walk ends at the last whole item).

`MxfHeaderTests` reads every sample's header metadata (the primer pack, the local sets, the strong references from the
preface to the material package's tracks, their source clips, the file package's tracks and its descriptors, and the
EssenceContainerData's stream IDs) and compares it with the streams FFmpeg's demuxer reads without decoding
(`ffprobe -nofind_stream_info`, name.headers.json): codec, width and height, progressive or not, edit rate, duration,
sample rate, channels, bits per sample, the file package's UMID, and the file's operational pattern, material package
and start timecode. The samples add ProRes 422 HQ with a 16:9 picture over 160x120 and two stereo 16-bit PCM tracks
(AES3 descriptors in a multiple descriptor) and a start timecode, DNxHR SQ, interlaced H.264 (separate fields: the
stored height is a field's) with a drop-frame timecode, and MPEG-2. FFmpeg's demuxer reports the stored height (128
for 120 coded in 16-row macroblocks: the decoder crops), so does MxfHeader; it gives no sample aspect ratio and no
field order for separate fields without decoding, so those are checked by hand-made header
metadata instead: the aspect ratio over the display rectangle (4:3 over 720x576 is 16:15; one that doesn't fit an int is
unknown, where FFmpeg takes the nearest that does), BER local lengths, a tag
the primer doesn't map, an unknown duration (-1), header metadata without a preface or a primer pack or with a
property past its set, which partition's header metadata is read (closed first), and drop-frame timecodes.

Frames take the descriptor's aspect ratio over the bitstream's, and the bitstream's where the descriptor has none, as
FFmpeg's do, measured with the descriptor's bytes patched (`MxfConformanceTests`).

The picture descriptor's colour (ST 377-1 Annex G) is compared the same way (`color_range`, `color_primaries`,
`color_transfer` and `color_space` in name.headers.json): the Color Primaries, Transfer Characteristic and Coding
Equations labels (the SMPTE registers' 04.01.01.01 labels, as ITU-T H.273's code points), and the range by the CDCI
descriptor's black and white reference levels and colour range at its component depth. mxf-h264-colour-hlg has
BT.2020, HLG and limited range in the descriptor alone, mxf-h264-colour-conflict BT.2020 and PQ in the descriptor
against BT.709 and full range in the VUI, mxf-h264-colour-full full range (0, 255, 256), and mxf-h264-422-10 (10-bit
4:2:2 intra-only H.264) limited range at 10 bits (64, 940, 897); the ProRes, DNxHR, D-10 and interlaced H.264
samples carry what FFmpeg's muxers write by default, limited range's levels and no label. `MxfDemuxer.Video` gives the descriptor's values, and decoded frames the VUI's where it speaks, else the
descriptor's, as ffprobe lists them frame by frame (name.color; `MxfConformanceTests`). The rest is hand-made:

- Labels: FFmpeg's muxer writes one label for several code points (BT.709's transfer for SMPTE 170M's, BT.601's
  equations for BT.470 BG's and SMPTE 170M's matrix, BT.470's transfer for gamma 2.2) and never most of the others.
  `MxfHeaderTests` writes every label of the three lists into a descriptor; the expectations are what FFmpeg 6.1's
  demuxer reads from a sample with the label patched in (BT.601's equations as bt470bg, BT.470's transfer as gamma
  2.2, the deprecated SMPTE 274M/296M transfer as bt709, the cinema mezzanine's primaries as smpte428). Two labels
  FFmpeg 6.1 doesn't know are read by the registers' definition: sRGB's transfer and ICtCp's equations. Labels
  without a code point (gamma 2.6, the camera logs and gamuts, ACES, P3 D60) stay unspecified.
- Range: ST 377-1 gives the levels, not a rule for telling the range by them, so the rule is FFmpeg's, measured
  the same way on 33 combinations: limited for 16, 235 and 225 scaled to the depth; full for 0 (or no black level),
  the depth's largest value and a colour range of that or one more; unspecified for anything else (8-bit levels at
  10 bits, a missing white level, colour range or depth).


`MxfConformanceTests` compares every packet of every sample's video and audio streams with FFmpeg's (`ffprobe
-show_packets -show_data_hash MD5`, name.packets.csv): file order, pts, size, MD5, keyframe flag and duration, and the
decode times with FFmpeg's MXF demuxer's own (`-fflags +nofillin+noparse`, name.packets.nofillin.csv). Video ticks are
edit units; audio ticks are samples, a packet's duration its bytes over the block alignment. Where FFmpeg differs from
what the file says, the file is followed and the test says so:

- Sound tracks (#535, docs/decisions/2026-11-15-sound-tracks.md): `MxfDemuxer.AudioTracks` lists every sound track, a
  stream each with ffprobe's index, and `SelectAudio` chooses which `ReadPackets` gives (unasked, the first alone).
  mxf-h264-mono4 has broadcast MXF's layout, four mono 24-bit tracks (each a sine of its own frequency), and
  mxf-prores-pcm16 two stereo ones: the comparison above runs for the first track alone, each track alone, all of them,
  and all named backwards, a track's packets being the same whichever others are read with it. By hand: `Audio`
  following the choice, a read under way keeping its tracks, the refusals, a seek moving the tracks not selected too;
  `MxfFollowTests` grows mxf-h264-mono4 under two of its four tracks. Not covered by a file: two tracks naming the
  same essence elements (the first is read). AVI lists its streams too (AVI, above); MP4 and Matroska still read
  their first audio stream alone (the interface's defaults, checked on a one-stream demuxer).
- The players on those tracks (`PlaybackOptions.AudioTrack`): `AudioPlayer` and `MediaPlayer` play mxf-h264-mono4's
  mono tracks in pairs, the track named as the left channel and the next as the right, sample for sample FFmpeg's
  `join` filter's stereo of the two (name.pair01.f32, name.pair23.f32); `AudioPlayerTests` also takes each track as
  the left one (the last plays on both speakers), a looped pair, mxf-prores-pcm16's second stereo track, and the
  pairing itself on hand-made packets of unequal sizes (no file has two mono tracks of different lengths).
- Keyframes: libavformat marks every packet of an intra-only codec (ProRes, DNxHR) a keyframe, while FFmpeg's muxer
  leaves their index entries without the random access flag; `MxfDemuxer` does the same for those codecs, and takes the
  index's flag for the others (H.264 and MPEG-2's first packet). D-10's MPEG-2 is I pictures only (SMPTE ST 356), and
  every packet of it is a keyframe, as libavformat's parser marks them.
- Times without an index FFmpeg reads: DNxHR's index has a constant edit unit size and no entries, and FFmpeg's demuxer
  gives its video no times (libavformat fills in 0, 1, 2, which `MxfDemuxer`'s are); a pipe-written file without a
  random index pack (mxf-h264-pipe-norip) has its index in the footer, which FFmpeg's demuxer never reaches, so it gives
  no video times at all, where `MxfDemuxer` walks to the footer and times the packets by edit unit.
- Decode times: libavformat moves MPEG-2's back a frame (its parser's reorder delay); FFmpeg's demuxer's own are the
  edit units, which `MxfDemuxer`'s are. D-10's index has a constant size and no entries, so FFmpeg's demuxer gives its
  MPEG-2 no decode times, and libavformat's start at -1; the test compares them a frame on.
- Audio duration in the header: FFmpeg rescales the track's edit units to samples, rounded to the nearest (6 frames at
  29.97 are 9609.6 samples: 9610).
- Temporal offsets (ST 377-1 11.2.3, Table 28): they lead from display order to stored order, the picture shown n-th
  being stored at n plus its offset, and apply where a delta entry has PosTableIndex -1 (the picture's, which is the
  second where a system item comes first). FFmpeg's demuxer then starts the decode times early by the largest offset,
  and so does `MxfDemuxer`. FFmpeg's muxer writes them for MPEG-2 only: mxf-mpeg2-b (two B pictures between anchors)
  has presentation times 0 3 1 2 6 4 5 and decode times from -1, as FFmpeg's. It writes H.264 unreordered
  (PosTableIndex 0, offsets 0), so those packets' pts are their dts though libx264 writes B pictures.
  `MxfConformanceTests` rewrites an H.264 sample's index to check that the offsets are applied whichever delta entry
  says reordered and not without one, and that the random access flag sets the keyframes. mxf-mpeg2-b's GOPs are open:
  the index gives their I pictures no random access flag (their first B pictures lean on the GOP before), but
  libavformat's parser marks every I picture a keyframe, and so does `MxfDemuxer` for MPEG-2, by the entry's prediction
  flags (Table 28: an I picture has neither): its keyframes are FFmpeg's, as the mxfburger files' were in the nightly
  check's logs. Not for H.264, whose keyframes FFmpeg's parser takes from the stream (IDR pictures, recovery points),
  not from the picture type: there the random access flag alone counts (`AppliesTheIndexTablesTemporalOffsetsAndFlags`).
- Clip-wrapped essence (FFmpeg's OP-Atom muxer, `-f mxf_opatom`: one track a file, the whole clip one element, though
  its essence container labels say frame wrapping): mxf-opatom-h264 is cut by the index entries' stream offsets,
  mxf-opatom-dnxhr by the index's constant edit unit size (no entries), each packet an edit unit as FFmpeg's;
  mxf-opatom-pcm's index edit unit is a sample, and FFmpeg's demuxer reads it in pieces of 1920 samples (a 25th of a
  second at 48 kHz, the only rate its muxer writes, whatever `-mxf_audio_edit_rate`; tried at 25, 24, 50 and 30000/1001),
  the last one shorter, which `MxfDemuxer` follows. `MxfIndexTests` cuts hand-made segments: entries across segments,
  a constant size with a partial edit unit left over, and stream offsets that don't start at 0, go back, or run past
  the element.
- D-10 sound (FFmpeg's `-f mxf_d10`, SMPTE ST 386): each content package's sound is an 8-channel AES3 element (ST 331
  7.1: a 4-byte header with the sample count, then a 32-bit word a channel a sample, all 8 channels whatever the
  descriptor says), which FFmpeg's demuxer gives as PCM of the descriptor's channels and bits, and so does
  `MxfDemuxer`: mxf-d10-pcm24 (625/50, 24-bit, 4 channels) and mxf-d10-525 (525/59.94, 16-bit stereo, elements of 1602
  and 1601 samples by the five-frame sequence) match FFmpeg's packets and decode as its PCM. `MxfAes3Tests` unpacks
  hand-made elements whose words set every bit around the audio (channel number, F, V, U, C, P).
- Files cut short (a recording that never closed, a partial download; a growing file is read as far as it is written
  when opened): make-samples.sh cuts copies inside an essence element, placed by the source's packet positions so that
  every machine cuts in the same place. FFmpeg's demuxer gives the element the end falls in as a last packet of the
  bytes there (flagged corrupt), and it loses the footer's index (no video times); `MxfDemuxer` gives the same packets:
  mxf-h264-pcm-cut (inside a sound element), mxf-h264-pcm-cut-video (inside a picture: FFmpeg's decoder conceals it,
  `H264Decoder` refuses it outside `ConcealErrors`, so its frames have no reference), mxf-d10-pcm24-cut (an 8-channel
  AES3 element: a sample counts where its kept channels' words are there, the words after them may be missing; checked
  by hand at cuts 8, 16 and 24 bytes into a sample as well) and mxf-opatom-pcm-cut (its one sound clip, which FFmpeg's
  demuxer still cuts into 1920-sample pieces without the index, the track's edit unit being a sample; the last piece
  keeps a partial sample's bytes), and mxf-mpeg2-b-cut (MPEG-2 with B pictures, 100 bytes into its 20th picture). FFmpeg gives the last
  one's B pictures their decoding times and its I and P pictures none; `MxfDemuxer` works the times out from the pictures' types, and they
  are the whole file's (`GivesACutFilesMpeg2PicturesTheWholeFilesTimes`), but for the last I or P picture's, which the next would give.
  Without the index, which went with the footer, the keyframes are the I pictures, which libavformat's MPEG-2 parser
  finds by their picture headers' coding type (ISO/IEC 13818-2 6.2.3) and `MxfDemuxer` reads the same way, at open,
  for each MPEG-2 picture found while no index is known; the times are the edit units, which libavformat's are too
  there (it can't place the B pictures: an I or P picture's pts is unknown). The NASA MPEG-2 file's first 32 MiB
  (MXF from other writers, above) showed it first. A clip-wrapped H.264 file cut short is one packet of the clip's bytes, as FFmpeg's
  demuxer gives it (`-fflags +noparse`: libavformat's H.264 parser then cuts it into pictures, which `ffprobe` shows by
  default); a file cut inside its header metadata is refused (`ReadsAClipCutShortAsOnePacket`). A clip-wrapped file cut
  short whose index survives (none of FFmpeg's muxers write one before the essence) is refused: no file shows what
  FFmpeg does there.
- Files still being written (`MxfDemuxer.Refresh`): FFmpeg has nothing to compare with (its demuxer reads a file as far
  as it is when opened), so `MxfFollowTests` grows samples under the demuxer, a few kilobytes at a time over the
  finished file's bytes (mxf-h264-pcm, mxf-h264-pipe, mxf-h264-index with its body partitions' index segments, and
  mxf-d10-pcm24's AES3 sound), and checks that the calls give every packet of a read of the finished file once, whole,
  with its sequence and times, and in the end the same listing and streams; that the element the writer is in waits
  until whole (a file opened cut short gives it to `ReadPackets` until the first `Refresh`); and that clip-wrapped
  essence is refused.

`PcmDecoderTests` decodes every sample's audio exactly as FFmpeg does (name.pcm.f32), and `SeekTests` seeks in every
sample. `MxfConformanceTests` decodes the H.264 samples' frames with one and four threads and compares each with
FFmpeg's (name.h264.framemd5, `-fps_mode passthrough`): FFmpeg's packets carry decode times as presentation times, which
its decoder's frames take out of order, so by default its command line drops a frame and retimes the rest; with
passthrough it keeps every frame. The file gives no frame its presentation time, and FFmpeg's frame times are its
command line's guess, so only the MD5s are compared with FFmpeg's: on 2-second samples the guess is k + D between a
guessed first time and a repeated last one, on mxf-h264-small's two 4-frame GOPs it is 0 2 3 5 6 7 7 7. `H264Decoder`
times them as an AVI's Annex B stream, the k-th frame shown at the decode time D packets later (D the SPS's reorder
depth, 2 for libx264's B pictures): k + D, which the test checks. `MediaPlayerTests` plays
mxf-h264-pcm and mxf-h264-index, frames and audio. The picture size is the sampled rectangle's (120 rows for
H.264's 128 stored), which is what the decoders give; FFmpeg's demuxer reports the stored size.
## H.264

### Raw H.264 files

`H264Demuxer` cuts a raw Annex B stream into access units as FFmpeg's parser does: a new one at an access unit
delimiter, at an SPS, PPS or SEI (or NAL unit types 14 to 18) after a picture's slices, or at a slice whose
first_mb_in_slice is 0; each from its first unit's start code, a four-byte code's zero included (as FFmpeg's packets
start, 00 00 00 01), the first from the file's start. IDR pictures, and access units with a recovery point SEI, are
keyframes. Against ffprobe's packets (h264-raw, libx264 High with B pictures at 30 fps and cropped to 100 rows;
h264-raw-baseline.264, Constrained Baseline at 24 fps): every packet's size, MD5 and keyframe flag
(`H264DemuxerTests`); FFmpeg gives them no times, ours are a tick each in decoding order. The time base is the SPS's
VUI frame rate (time_scale / 2 num_units_in_tick), else 25 as FFmpeg's raw demuxer assumes: FFmpeg's frames' time base
(framemd5's 1/30 and 1/24). The decoder numbers the frames from 0, as FFmpeg's command line does (a flag the demuxer
sets: AVI's frames come the reorder delay later, as FFmpeg's do there), and they are bit-exact with FFmpeg's in every
H.264 conformance theory. The size comes from the SPS through a reader of the demuxer's own (`SpsInfo`: size,
cropping, VUI timing), which gives the decoder's size on every MP4 and Matroska sample's SPS (312 of them). Not
covered by a sample: field pictures in a raw stream (a field a packet, as FFmpeg's parser cuts them), and a stream
without VUI timing (libx264 always writes it), which takes 25 frames a second.

FFmpeg can't seek in a raw stream (`-ss` before `-i`: "could not seek"). `H264Demuxer.Seek` starts at the last IDR
picture at or before the time, from the access units found when opening; the frame then shown at the time is FFmpeg's
`-ss` after `-i` (which decodes from the start and drops the frames before it): on an IDR picture and between two
(h264-raw at 400 and 500 ms), and in an open GOP (h264-raw-open-gop: libx264's `open-gop`, recovery points FFmpeg's
parser flags as keyframes after the first IDR picture) at 900 ms (`SeekFrameTests`). A recovery point is no place to
start: the B pictures shown before it need the GOP before, and the decoder times its frames by their place in output
order from the read's start, so the read starts at the stream's start there (`SeekTests`, which checks every raw
sample's reads after a seek; a mutation entry starts at the keyframes instead).

### Annex B (AVI)

H.264 in AVI is Annex B: NAL units behind start codes, the SPS and PPS among them, no avcC. A decoder made without
a configuration record reads that: each unit runs from a start code (0x000001) to the next, less the zero bytes before
it (a four-byte start code's first, trailing_zero_8bits). AVI gives no presentation times, only its packets' decoding
order (a frame count). As FFmpeg's, the k-th frame shown takes the time of the packet the reorder depth D later in
decoding order (k + D), past the last packet a tick more a frame: avi-h264's B pictures delay two, so its frames are
at 2, 3, 4, ... (FFmpeg's framemd5); with an avcC (MP4, Matroska) each frame keeps its own (a mutation entry). Bit-exact
with FFmpeg, every conformance theory (threads, borrowed frames and the rest), on avi-h264 (libx264 High with B
pictures, a keyframe every 12 frames) and avi-h264-baseline-mp3 (Constrained Baseline beside MP3, the second frame
dropped by FFmpeg's muxer).

Seeking: the video's keyframes come from the 'idx1' index (AVIIF_KEYFRAME), each packet's flag checked against
ffprobe's (`AviConformanceTests.VideoMatchesFfmpegPacketByPacket`). The packets' times are decoding times, and FFmpeg
shows a frame at a time up to D frames before the keyframe at or before it (its accurate seek to 960 ms in avi-h264
shows frame 22, whose time is 24, though a keyframe has decoding time 24): `Seek` starts at the last keyframe at least
16 frames (H.264's largest reorder delay) before the time, and the frame shown then is FFmpeg's (avi-h264.seek960 and
seek1000, `SeekFrameTests`; a mutation entry each for the start and the shift). A file without the index can't seek
its H.264, and a thumbnail decodes it from the start.

### Profiles and tools

Bit-exact with
FFmpeg on libx264 samples covering intra and inter prediction, all partitions, multiple
references and slices, cropping and constrained intra, with CAVLC and with CABAC (Main profile),
and B frames: every B macroblock type, spatial and temporal direct prediction, bi-prediction, B
pictures as references (with memory management operation 1); explicit and implicit weighted
prediction, so libx264's default Main profile output decodes; and High profile's 8x8 transform
with Intra 8x8 prediction, so libx264's default output decodes too, and scaling matrices (the
default ones and custom lists). Frames come out in display order.

Each frame's `VideoFrame.PictureType` is FFmpeg's `pict_type`, compared with `ffprobe -show_frames` frame by frame on
every sample FFmpeg decodes (`name.picttypes`, in the conformance tests, with threads too). FFmpeg takes the type of
the picture's first slice (`h264_frame_start`; the spec gives a picture no type of its own), so a frame of two field
pictures has its first field's type (I and P fields give I; JM's PAFF samples hold such pairs), and a picture whose
slices differ in type has its first slice's: no encoder used here mixes them, so `H264PictureTypeTests` builds such a
stream (ffprobe gives it I, I, P too). SI and SP, which FFmpeg reports too, would come from the Extended profile's
switching slices, which the decoder rejects. A concealed frame has the type of the slices that arrived.

### Interlacing

Each frame's `VideoFrame.IsInterlaced` and `IsTopFieldFirst` are FFmpeg's `interlaced_frame` and `top_field_first`,
compared with `ffprobe -show_frames` frame by frame on every sample FFmpeg decodes (`name.interlacing`, in the
conformance tests, with threads too), and `H264Decoder.FieldOrder` with the stream's `field_order`. The spec leaves
both to the application, so these are FFmpeg's rules (`h264_export_frame_props` in h264_slice.c and `parse_nal_units`
in h264_parser.c, the same in 6.1.1, which CI runs, and 8.1.3 on every sample):

- Interlaced: where the SPS has pic_struct_present_flag and the picture timing SEI came, pic_struct 1 and 2 (a field)
  are, 3 and 4 are for a field pair or an MBAFF frame and otherwise keep the previous frame's flag (soft telecine; true
  at the start and after a change of picture size), and 0 and 5 to 8 are not; a clock timestamp's ct_type 0 or 1
  (progressive, interlaced) overrides that for pic_struct up to 4. Without the SEI, a field pair or an MBAFF frame is
  interlaced, whatever its macroblock pairs are.
- Top field first: the top field's order count below the bottom's where they differ, else pic_struct 3 or 5 where the
  SEI came, else whether the frame is interlaced. FFmpeg compares a first field's order count as decoded, before
  memory_management_control_operation 5 rebases it to 0, so a frame whose first (top) field has that operation is
  bottom field first (`jm-paff-mmco5`).
- The SEI is the last one of the picture's packet; a first field's holds for its second field, where FFmpeg sets the
  frame's flags (no sample's field pictures carry one: `H264InterlacingTests` adds it to JM's, as ffprobe reads that
  stream too).
- `VideoFrame.FieldOrder` is the parser's: tt for pic_struct 3 or 5, bb for 4 or 6, progressive for any other where
  the SEI came, whatever the order counts say (libx264 writes pic_struct 3 for bottom field first frames: tt to the
  parser, `top_field_first` 0 to the decoder; `h264-mbaff-bff`); else the order counts' order, progressive where they
  are equal. A field picture right after the other field of the same frame_num gets that one's order, any other field
  unknown; a frame of two field pictures takes its second field's. ffprobe prints only the stream's, which for an MP4
  file is its first picture's: FFmpeg's stream analysis reads one packet there, so a stream that starts with a field
  picture (JM's) is unknown (a raw H.264 file, which FFmpeg reads on, gives the second field's). The frames' orders are
  checked against a build of FFmpeg's parser printing every packet's (`H264InterlacingTests`). The parser forgets the
  SEI at each packet: after a field whose second field was lost, a frame picture without an SEI of its own would get
  the field's here, and none from FFmpeg's parser.

libx264 writes pic_struct 0 and 3 and no clock timestamps, so `tools/h264-set-pic-struct.py` rewrites its SEI with every
pic_struct and some ct_type values, on MBAFF and on progressive frames (`h264-mbaff-pic-struct`, `h264-pic-struct`);
`h264-mbaff-hrd` has the HRD delays ahead of pic_struct, and the `-nosei` samples have the SEI removed. MJPEG frames
are never interlaced or top field first, as ffprobe reports for every MJPEG sample, the interlaced AVI1 ones too, and
their field order is unknown.

### Colour and aspect ratio

Each frame's `ColorRange`, `ColorPrimaries`, `ColorTransfer`, `ColorMatrix`, `ChromaLocation` and `SampleAspectRatio`
are compared with `ffprobe -show_frames`'s `color_range`, `color_primaries`, `color_transfer`, `color_space`,
`chroma_location` and `sample_aspect_ratio` frame by frame on every H.264 sample FFmpeg decodes (`name.color`, in the
conformance tests, with threads too). libx264 writes the colour description only when asked: `h264-color-bt709`
(limited range), `h264-color-bt2020-pq` (full range, PQ, chroma_sample_loc_type 2), `h264-color-hlg-sar` (SMPTE 170M,
HLG, Table E-1's 16:11) and `h264-sar-extended` (Extended_SAR 64:45), each checked with `trace_headers`; libx264's
other streams send a VUI with a 1:1 ratio and nothing else, OpenH264's a VUI without a ratio, JM's none. What no
encoder writes (reserved and undefined code points, an Extended_SAR of 0, a ratio that would show the frame as
nothing) `VideoSignalTests` covers through the SPS parser. The spec (E.2.1) gives the meaning; FFmpeg's reading
(`ff_h2645_decode_common_vui_params`, `ff_set_sar`, 6.1.1) adds:

- A VUI without chroma_loc_info means left, whatever the chroma format; without a VUI the location is unspecified.
- A code point FFmpeg does not name is unspecified (primaries above 12 but 22, transfer above 18, matrix above 14: 6.1
  has no IPT-C2 or YCgCo-R); the reserved 0 and 3 it names are kept.
- A ratio is checked against the frame (`av_image_check_sar`): one under which the shown width (or, above 1:1, height)
  rounds down to nothing is unknown.

ffprobe's `sample_aspect_ratio` for a frame is not quite the decoder's: it prints `av_guess_sample_aspect_ratio`,
which takes the container's ratio ('pasp' in MP4) where there is one, else the frame's, either in lowest terms (an
SPS patched to 128:90 under a 'pasp' of 3:2 printed 3:2; FFmpeg's decoder itself keeps 128:90). The frames here give
the container's ratio where the decoder was given one (`H264Decoder(VideoStreamInfo)`), else the SPS's in lowest
terms, so they show what ffprobe shows; `h264-pasp-conflict` ('pasp' 4:3 over a VUI of 64:45, tools/mp4-pasp.py, as
FFmpeg's muxer copies the VUI's) checks that. The container's colour ('colr') is what FFmpeg's decoder starts from:
where the VUI sends a video signal type, its range wins, where it sends a colour description, its primaries, transfer
and matrix (`h264-colr-conflict`, a BT.2020 'colr' over a BT.709 VUI, gives BT.709), and otherwise the frames take the
container's (`h264-colr-only`).

An SPS that leaves out the range or the colour description keeps what an earlier SPS sent, as FFmpeg's codec context
does (`h264_init_ps` writes the range only under video_signal_type_present_flag and the three codes only under
colour_description_present_flag), and those still win over the container's; the spec's reading would be the
container's or unspecified, the VUI describing its own coded video sequence. The chroma location and aspect ratio are
each SPS's own. No sample changes its colour between SPSs, so `VideoSignalTests.LaterSps_KeepsWhatItLeavesOut` builds
them (the owner's choice, 2026-10-31).

### The container's picture size

FFmpeg's decoder crops a frame further to the size the container gives (MP4's sample entry), where that only takes
columns and rows off the right and bottom inside the last macroblock: `init_dimensions` in h264_slice.c takes it with
no SPS cropping at the top or left, a size no larger than the SPS's visible area, and the same once each is rounded up
to a multiple of 16, and otherwise ignores it for the rest of the stream. Apple's encoder writes such files (Big Buck
Bunny at 640x360 stores 640x359; Real films). `H264Decoder(VideoStreamInfo)` does the same (the span constructor has
no container size). `tools/mp4-video-size.py` rewrites a sample entry's size: h264-container-crop (317x233 from
320x240, odd, so 4:2:0 chroma rounds up) and h264-container-crop-422-10bit (319x239) are cropped,
h264-container-crop-misaligned (320x224, another multiple of 16) and h264-container-crop-sps-top (the SPS crops the
top, `h264_metadata=crop_top=2`) are not. Probed beforehand on patched copies: 320x225 is taken, 320x224, 304x240 and
anything larger are not. Not tested: a stream whose SPS changes from one that takes it to one that doesn't, after
which neither does again.

### Interlaced video

MBAFF frames of I, P and B slices (macroblock pairs coded as frame or field
pairs, mixed in any way; skipped pairs whose kind is inferred; field macroblocks predicting
from either field of a reference frame; spatial and temporal direct prediction from
co-located pairs of either kind, and implicit weights, with field order counts), with CAVLC
and CABAC, 4x4 and 8x8 transforms, slices and the deblocking filter, so libx264's interlaced
output decodes; and progressive frames from interlaced-capable parameter sets. Field pictures
(PAFF) of I, P and B slices: each field coded as a picture of its own, paired into a frame
(the second field predicting from the first), with field reference lists, field order counts
and field marking, mixed with frame pictures from one frame to the next, and direct prediction
from a co-located field, from the frame macroblocks over a field's rows, or for a frame from
the nearer field of a frame coded as fields.
Not checked against FFmpeg there:
constrained intra prediction next to a left pair of the other kind with
one intra and one inter macroblock (libx264's output for it is not conforming: FFmpeg and JM
both reject the prediction modes it uses), and a frame macroblock over a co-located field pair
whose two fields are equally far in order count (the bottom one is taken, as in JM).
Field pictures come from JM, the ITU reference encoder: field pairs with CABAC and CAVLC, slices,
POC types 0, 1 and 2, constrained intra prediction and the 8x8 transform, B field pairs with
spatial and temporal direct prediction, and frames switching between frame and field coding
(B fields over frames and B frames over fields), MBAFF frames (all field pairs) next to field
pictures, and field pictures in 4:0:0. Weighted prediction in them is added to JM's streams
afterwards (its encoder crashes when asked to weight field pictures): `tools/h264-add-weights.py`
sets weighted_bipred_idc 2 for implicit weights, or puts a pred_weight_table with weights and
offsets of their own for each reference index in every P and B slice header; JM's decoder
decodes each rewritten stream exactly as FFmpeg does. So explicit weights in P and B fields
(CAVLC and CABAC, B over frames and fields), next to MBAFF frames, and implicit weights from
field order counts are checked too. Not reached by JM's streams: a B frame after
its co-located field pair in display order (so the bottom field is the nearer one), and a B
frame over a field pair partitioned below 16x16. Field marking that JM's streams never reach
(the second field of a frame not sliding the window, memory management operation 1 by field
PicNum) and the field B lists' list 1 swap have unit tests; a field without its pair throws
NotSupportedException. Memory management operation 5 in a field picture, which no encoder at hand
writes: `tools/h264-add-mmco5.py` puts it into the first field of a JM stream's first non-IDR I
frame and rebases the frame_num and pic_order_cnt_lsb of the slices after it. With P fields and
one reference frame the lists after that frame hold its fields alone, as the encoder had them, so
JM's decoder gives exactly the encoder's reconstruction and FFmpeg the same: `jm-paff-mmco5`
(CABAC) and `jm-paff-mmco5-cavlc` fail when the second field is not paired with frame_num 0, or
operation 5 does not unmark the references or reset the frame's frame_num. The field's own order
count, rebased to 0 (which changes no output order in these P-only streams), has a unit test. Long-term references
used by field pictures: `jm-paff-b-adaptive-temporal-ltr` codes its IDR picture as a frame marked
long-term and later pictures as fields, so the P and B field lists carry its fields after the
short-term ones (parity alternating) and temporal direct asks whether they are long-term; the
sample fails when either is broken. Field pictures marked long-term: JM's encoder crashes writing
an IDR field pair marked long-term (for the second field it writes operation 3, naming the first
field, where operation 6 belongs), so `make-jm-samples.sh` builds a copy with that one value
changed. FFmpeg (6.1.1, and its master) drops the first field's mark when the second field takes
the same LongTermFrameIdx, so its output is wrong from the second frame on; JM's decoder gives
exactly the encoder's reconstruction (the script checks it), and its frames are the reference
(`samples/jm-ref/`): `jm-paff-ltr` (B fields, CABAC), `jm-paff-ltr-cavlc` (P fields) and
`jm-paff-ltr-adaptive` (fields and frames, noisy) predict from the long-term pair throughout, and
fail when the IDR field's long_term_reference_flag or the second field's operation 6 is not
applied as the spec says. Operations 2, 3 and 4 in field pictures (by LongTermPicNum of either
parity; an index given to a field of a frame whose other field holds it; both fields above the
maximum) have unit tests. `jm-paff-ltr-temporal` adds temporal direct over the long-term fields:
there JM's encoder reconstructs three of its B frames unlike JM's decoder, which this decoder
agrees with frame for frame, so the encoder is taken to be the one wrong and its check skipped.

### OpenH264 and rewritten libx264 streams

Streams from a second encoder, OpenH264, are checked against FFmpeg too: long-term references
with reference list modification and memory management operations 1, 4 and 6, POC type 2,
non-reference P frames, slices by size, deblocking that stops at slice edges, changing and
repeated parameter sets, the base layer of an SVC stream (prefix NAL units and enhancement
slices skipped), and gaps in frame_num from dropped temporal layers. The frames inferred for
such gaps (8.2.5.2) take their places in the default reference lists and the sliding window;
no encoder names a reference by such a position, so hand-built streams test that.
Direct prediction without direct_8x8_inference_flag, which libx264 never writes, is checked
on two libx264 B streams with the flag cleared in their SPS (Main profile, where it changes
only how direct motion is derived, and FFmpeg decodes the same rewritten stream).

### 4:2:2

High 4:2:2 (8-bit) is checked on libx264's 4:2:2 output: 8x16 chroma blocks
with the 2x4 chroma DC transform (at QP_C + 3), CAVLC's and CABAC's chroma DC coding of 8
levels, chroma intra prediction over 16 rows, chroma motion with quarter-sample vertical
vectors and the chroma deblocking edges of 4:2:2 (including those that 8x8 luma transforms
skip), with CAVLC and CABAC, the 4x4 and 8x8 transforms, P and B frames, weights, constrained
intra prediction and cropping; I_PCM in 4:2:2 from hand-built streams. Interlaced 4:2:2 too:
libx264's MBAFF frames (intra prediction from 16 chroma rows of neighbours, and chroma lines
across mixed pair edges taking their own luma line's bS) and JM's field pairs, also mixed with
frame pictures and B pictures.

### 10 bits

10-bit video (High 10 and High 4:2:2 at 10 bits) is checked on libx264's output too: QP_Y from
-12 (QpBdOffset) with dequantization at QP'Y and chroma QPs below 0, Clip1 to 1023, deblocking
thresholds and weighted-prediction offsets scaled by 4, CAVLC level prefixes of 16 and more,
at QP_Y -12 on noise, P and B frames, weights, constrained intra prediction, cropping, 4:2:2
and MBAFF; I_PCM at 10 bits from hand-built streams. Motion compensation and the deblocking
filter have vector paths for 10-bit samples too (32-bit lanes for the 6-tap filter, 16-bit
ones for deblocking), each checked against its reference on random 10-bit input. So do the
bi-predicted average (16-bit lanes, exact at any depth), explicit and implicit weights and the
4x4, 8x8 and DC-only inverse transform adds (32-bit lanes, any depth), checked against their
by-the-definition references at 9 to 14 bits (`VectorWeights16_MatchReference`,
`InverseTransformAdd16_MatchesScalar`).

### 9, 12 and 14 bits

9, 12 and 14 bits (High 10 and High 4:4:4 Predictive) are checked on JM's output (libx264 writes
only 8 and 10): P and B frames with the 8x8 transform, explicit weights in P and B at 12 bits
(bi-predicted blocks too), CAVLC at 12 and 14 bits, 4:2:2 at
12 and 4:4:4 at 14, at QPs down to -6 (CAVLC's level_prefix up to 15); I_PCM from hand-built streams, and CAVLC's level_prefix of 16 and more (which only levels
past about 2048 need, and which JM never writes: it codes such macroblocks as I_PCM) from unit
tests. Frames come out as `Yuv420P9`, `Yuv422P12`, `Gray14` and the like (FFmpeg's yuv420p9le
and so on). Deblocking takes its 16-bit lanes up to 12 bits (the strong filter sums eight
samples, 8 x 4095 + 4 at most) and the scalar filter at 14. 11 and 13 bits are rejected: FFmpeg
has no pixel format for them, so nothing to check them against. Monochrome at 9 to 14 bits is
not checked (JM writes it with 8-bit chroma, which FFmpeg refuses), nor are luma and chroma
bit depths that differ (FFmpeg does not decode them; this decoder rejects them).

### 4:4:4

4:4:4 (High 4:4:4 Predictive, 8 and 10 bits) is checked on libx264's 4:4:4 output: Cb and Cr
coded as luma (Intra16x16 DC and AC, 4x4 and 8x8 blocks, CABAC contexts 460 to 1023 and the
coded_block_flag that 8x8 blocks have only in 4:4:4, Table 9-4's 4:4:4 coded_block_pattern),
predicted with the luma intra modes and the luma 6-tap filter, dequantized at their own QP'C
with their own scaling lists (12 in the PPS), and deblocked with the luma filter at QP_C on the
luma edges, with CAVLC and CABAC, P and B frames, constrained intra prediction, cropping, MBAFF
and 10 bits; I_PCM in 4:4:4 from hand-built streams. x264 before
build 151 derived the context of an 8x8 block's coded_block_flag in 4:4:4 against the spec (a
neighbour without 8x8 transforms counted as missing); FFmpeg decodes such streams by the encoder's
version, this decoder by the spec, so they come out differently.

### Separate colour planes

4:4:4 with separate_colour_plane_flag codes each colour plane as a monochrome picture of its own
(ChromaArrayType 0): its own slices (colour_plane_id), macroblocks, motion and deblocking, all as
luma. FFmpeg decodes none of it (nor muxes it), so it is the one feature checked against JM's
decoder instead (`samples/jm-ref/`, from `tools/make-jm-samples.sh`, muxed by
`tools/mux-h264.py`): CABAC with B pictures (direct prediction reads the co-located motion of
the same plane), CAVLC, scaling lists in the SPS and PPS (each plane takes its own
lists, iYCbCr being colour_plane_id, 8.5.9), 10 bits, and chroma QP offsets in the PPS, which no
plane applies (all three dequantize and deblock at QP_Y). The samples fail when a plane predicts
from another plane's references, and the scaling-list and QP-offset ones when their rule is broken.
With threads, a picture is reported done to the pictures that predict from it once all three
planes are, not row by row.

Interlaced video with separate colour planes (field pictures, MBAFF) neither JM's encoder nor its
decoder handles (both crash), so those samples are spliced: `tools/h264-splice-planes.py` joins
three 4:0:0 JM encodes of one source's planes, with the same settings and so the same slice
headers, into one stream (the SPS rewritten to separate colour planes in High 4:4:4, each slice
given its colour_plane_id). Each plane decodes as its monochrome stream did, so the reference is
FFmpeg's three monochrome decodes, stacked (the method checked first on a progressive splice,
which JM's decoder decodes to the same frames). `jm-planes-paff-cavlc` (field pictures, CAVLC, P),
`jm-planes-paff` (CABAC, B pictures, temporal direct: the co-located field is the plane's) and
`jm-planes-mbaff`. They fail when a plane's field reads the frame's fields instead of its own.
`jm-planes-mbaff-ltr` (MBAFF, B pictures, temporal direct, the IDR picture marked long-term) fails
when a plane's field is not marked as the frame's field is: temporal direct asks whether a field
macroblock's reference field is long-term. JM's encoder crashes with long-term references in field
pictures (and with implicit weights in this sample), so a unit test (ReferenceListTests) also checks
the marks of a plane's fields directly.

### Lossless

Lossless coding (qpprime_y_zero_transform_bypass_flag with QP'Y 0) is checked on libx264's
`-qp 0` output: the levels added as the residual with no scaling or transform, Intra_16x16 and
chroma DC levels put in place, and the residual of intra blocks predicted vertically or
horizontally summed along that direction first (8.5.15; over the whole macroblock for
Intra_16x16 and for chroma), in 4:2:0, 4:2:2 and 4:4:4, at 8 and 10 bits (QP_Y -12), with
CABAC and CAVLC, the 4x4 and 8x8 transforms, P and B frames and MBAFF. Deblocking treats
lossless macroblocks by their QP_Y, as JM and FFmpeg do (libx264's `-qp 0` puts every
macroblock at QP 0, so lossless next to lossy macroblocks is not checked). x264 before build 151
also predicted lossless Intra_8x8 blocks from unfiltered neighbours; FFmpeg follows it there
too, this decoder the spec.

### Monochrome

Monochrome (chroma_format_idc 0) comes out as `Gray8` to `Gray14`, one plane; it is checked on
libx264's gray output (High and High 10): no intra_chroma_pred_mode, the coded_block_pattern
without a chroma part, no chroma weights in pred_weight_table, with CABAC and CAVLC, P and B
frames, explicit weights, cropping, MBAFF, 10 bits and lossless; and on JM's field pictures
(PAFF) in 4:0:0, alone and mixed with frame pictures, with B pictures and CAVLC; at 12 and 14 bits on JM's
progressive streams with B pictures (`jm-gray-12bit`, `jm-gray-14bit`, the 14-bit one at QP -6); I_PCM from
hand-built streams. JM writes bit_depth_chroma 8 in 4:0:0 whatever the luma's depth, which no plane uses (7.4.2.1.1)
but which FFmpeg refuses, so it cannot even mux those streams: `tools/h264-chroma-depth.py` gives the SPS the luma's
depth for chroma too, FFmpeg then decodes them (JM's own decoder gives the same frames, all 10 of each), and
`H264MonochromeDepthTests` decodes them with JM's 8-bit chroma depth put back, to the same frames. FFmpeg's decoder outputs such streams as 4:2:0 with flat chroma, so the
references take its Y plane alone (`-vf extractplanes=y`, which leaves the samples as they are).

### What only JM writes, and what no encoder writes

Produced by neither libx264 nor OpenH264, but by JM, so checked against FFmpeg on its streams:
I_PCM next to coded macroblocks in I and P pictures, with CAVLC and CABAC (also decoded from
hand-built streams), cabac_init_idc 1 and 2 (JM's adaptive choice takes them in most of its
streams; two samples fix each), and a Cr QP offset other than Cb's
(second_chroma_qp_index_offset) in 4:2:0, 4:2:2 and 4:4:4; B sub-macroblock partitions smaller
than 8x8 (in every JM sample with B pictures, CAVLC and CABAC, frames and fields); and scaling
matrices as libx264 never sends them: lists in the SPS (fall-back rule A there), in both with
picture lists absent (rule B), useDefaultScalingMatrixFlag, Cb's and Cr's lists of their own,
and 4:4:4's 8x8 chroma lists (8 to 11). I_PCM's QP 0 in the deblocking filter
is not reached: an edge next to it averages 0 with the neighbour's QP, below indexA 16 (alpha 0)
for any neighbour under QP 32, and JM writes I_PCM only below about QP 16.
Produced by none of them, so not checked against FFmpeg: memory management operations 2, 3
and 5 (unit tests; JM writes 1 and OpenH264 1, 4 and 6). The scaling matrix unit tests (samples
with rewritten parameter sets) stay as a second check.

### Error concealment

`H264Decoder.ConcealErrors` (off by default). A slice whose data fails (a syntax element out of range, or the data
ending inside a macroblock) keeps the macroblocks it decoded; the failing one and the rest of the slice are marked
missing at once, so the rows below them are neither deblocked nor reported to other pictures before they are filled.
The picture's other slices are decoded, then every missing macroblock becomes an inter macroblock with no coefficients
and the slice's QP, in a slice of its own. Its motion is guessed by boundary matching (Lam, Reibman and Liu, "Recovery
of lost or erroneously received motion vectors", ICASSP 1993): the candidates are zero motion from list 0 entry 0 of the
picture's first P or B slice (an intra picture: the latest reference; none, after a damaged IDR picture, and for now an
intra second field, whose latest reference is its own frame: mid-grey, and no guess) and the motion of each 4x4 block of
an available inter neighbour (left, above, right, below; decoded, or concealed before it) along their shared edge, list
0's or else list 1's; each predicts the macroblock's luma, and the one whose outer samples differ least from the
neighbours' samples next to them is taken (the earlier on a tie, zero motion first). Missing macroblocks are filled in
address order, so the guess does not depend on threads. In MBAFF frames the edges are the frame samples next to the
macroblock (a field macroblock's own field above and below it), each owned by the macroblock that holds it, and a
neighbour of the other kind has its motion converted as motion vector prediction converts it (8.4.1.3.1: a field's
vertical vector doubled for a frame macroblock, a frame's halved towards zero for a field macroblock, which takes the
reference frame's field of its own parity). A missing pair is a frame pair: inferring field pairs from the neighbours
was worse on the test streams (progressive sources, of which one field holds half the rows), and adding the line
between the fields to a vector from the other parity changed nothing measurable. Deblocking, co-located motion and later direct
prediction then read it as any other. A lost picture (a frame_num gap; its packet missing, or its slice headers
damaged) is the frame inferred for the
gap (8.2.5.2), which then copies the latest reference once that is done, with no motion; a slice whose reference lists
cannot be built (no reference at all, or a list modification naming a lost one) is not decoded and its macroblocks are
concealed. The frame is flagged `VideoFrame.IsDamaged`, as is every picture whose reference lists hold a damaged
picture (checked once those are done: a lost picture's place shifts the lists even where no motion names it), up to the
next IDR picture. A field whose second field was lost (an unpaired field; without concealment it throws) gives its frame
once it is decoded: the missing field's rows are copies of the present field's next to them (line doubling, so spatial,
unlike the macroblocks' copies from a reference), and the missing field is reported done before the next picture starts,
so that pictures predicting from the frame do not wait for it; the frame carries its own field's timestamp. A lost
bottom field followed by the next frame's top field with the same frame_num, both non-reference, would pair them as one
frame (7.4.1.2.4 says they are a pair): that needs consecutive non-reference frames, which JM's samples do not have.
Nothing of FFmpeg's (error_resilience.c guesses motion its own way) is ported. JM codes an intra frame's second
field as P, so no sample has an intra second field to test the grey case's alternative (its first field) with.

Without concealment, a gap the SPS does not allow fails every picture up to the next IDR picture: the lost picture's
memory_management_control_operation went with it (libx264's B pyramid un-marks references that way), and the lists
after it named the wrong pictures without an error (1 or 2 wrong frames a lost picture in libx264's B samples before).
Gaps the SPS allows (OpenH264 with temporal layers dropped) decode as before.

Concealed frames match no reference, so `H264ConcealmentTests` checks the rest against the clean decode (bit-exact
with FFmpeg by the conformance tests): one packet loses the second half of its last NAL unit (CAVLC and CABAC with four
slices a picture, a B pyramid, MBAFF, 4:4:4, JM's field pictures; an IDR picture and an inter one), every frame comes
out, the unflagged ones are bit-exact, the flagged ones within a loose PSNR floor, and three threads with random delays
give the same frames and flags; lost packets likewise (an IDR picture, an inter one, a B picture other B pictures
predict from, OpenH264's long-term references, a JM field pair, and one field of a pair: reference and non-reference,
top and bottom, whose frames come out from one field). Without concealment no frame comes out wrong. The malformed-input sweep and the fuzz
target run concealing too. Measured against FFmpeg on the same damage (the last NAL unit of
every Nth packet cut to half, the damaged stream given to FFmpeg as Annex B; mean and worst PSNR of the flagged frames
against the clean decode, in dB; 2026-10-29):

| Sample, N | Zero motion | Guessed | FFmpeg |
| --- | --- | --- | --- |
| `h264-high-b.mp4`, 10 | 23.6, 18.1 | 26.3, 22.8 | 27.6, 20.2 |
| `h264-high-b.mp4`, 4 | 21.6, 16.9 | 25.6, 19.6 | 20.8, 17.1 |
| `h264-high-motion.mp4`, 10 | 27.6, 14.9 | 30.3, 17.7 | 26.2, 17.2 |
| `h264-bench-720p.mp4`, 10 | 26.3, 22.1 | 28.3, 21.7 | 29.7, 22.7 |
| `h264-bench-720p.mp4`, 4 | 23.9, 19.7 | 26.6, 21.4 | 28.5, 21.9 |
| `h264-main-slices.mp4`, 10 | 22.3, 20.1 | 37.0, 25.2 | 31.1, 27.4 |
| `h264-b-pyramid.mp4`, 6 | 20.9, 14.3 | 27.4, 21.1 | 18.9, 15.4 |
| `h264-p-refs.mp4`, 6 | 26.9, 20.5 | 27.4, 19.7 | 25.0, 19.1 |
| `h264-mbaff-p-motion.mp4`, 10 | 29.8, 27.1 | 29.2, 26.2 | 28.1, 22.9 |
| `h264-mbaff-p-motion.mp4`, 4 | 26.6, 24.3 | 26.2, 22.0 | 24.7, 22.3 |
| `h264-mbaff-b-pyramid.mp4`, 6 | 25.2, 20.0 | 26.1, 19.3 | 23.5, 18.0 |
| `h264-mbaff-b-temporal.mp4`, 6 | 25.9, 21.8 | 26.3, 22.1 | 21.3, 17.9 |
| `h264-mbaff-default.mp4`, 10 | 26.7, 21.3 | 24.8, 21.3 | 22.6, 19.7 |

In MBAFF frames (2026-10-30) the guess gains less, and loses on two streams cut in packet after packet. Cut once, one
packet at a time over the whole stream, its mean over all cuts is 1.0 to 2.4 dB above zero motion on `p-motion`,
`b-temporal` and `p`, and within 0.2 dB on `b-pyramid` and `default`. Cut in the middle, `p-motion` gains 5.4 dB in
4:2:0 and 6.1 dB in 4:2:2 on x64, less on ARM64, whose libx264 encodes these streams differently; the test takes cuts of
JM's committed streams instead (`jm-paff-mbaff` 20.1 to 24.0 dB, `jm-planes-mbaff` 23.3 to 27.5 dB, the first only
with the motion converted between field and frame macroblocks).

`H264ConcealmentTests.CutPacket_MotionGuessed` keeps one cut of each of four committed streams (OpenH264's slices, JM's
CABAC, two of JM's MBAFF) above floors that zero motion falls 3 to 13 dB below; libx264's samples, encoded on each
machine, differ between machines, so no floor rests on them. Damage that still parses is not detected and spreads unflagged: with 8 bytes flipped in one of 6
packets of each of 21 samples, 13 samples had at least one such packet (CAVLC and CABAC alike). Cut slice data was detected in every case: a conforming
CABAC slice ends inside its data (9.3.4.5 writes the stop bit last), so consuming bits past it is damage.

### Performance notes

Where the time goes after the day's speed PRs (stage timers in a scratch copy, 2026-10-24 evening, one thread,
`DOTNET_TieredCompilation=0`; shares of each picture's decoding, the timers nested so they overlap): on
`h264-bench-720p.mp4` motion compensation 29%, deblocking 22% (30% before #81 and #84), inter residuals 22% (16 of it
parsing), intra macroblocks 8%, the rest (macroblock headers, motion vector prediction and storage) about 18%; on
`h264-high-b.mp4` residual parsing 24%, deblocking 18%, intra macroblocks 18%, motion compensation 15%; on the noisy
`h264-high-motion.mp4` residual parsing 61%. Copying frames out is 1 to 4%. So the next gains are in
CABAC residual parsing for detailed content and motion compensation's memory reads at 720p (the chroma half of it
waits on its reference reads, #85), nothing above about a quarter on its own. `ConcealErrors` costs nothing measurable
on clean input: `mcdec --conceal` against without, 6 interleaved pairs each, +0.8% on one thread and +1.1% on four
on the 720p stream, -3.7% on `h264-high-b.mp4` with four, all within the pairs' spread. The libx264-default streams, furthest
behind FFmpeg (then 3.4 and 3.6 times its time, now 3.1), are mostly skipped and direct macroblocks with weighted prediction:
skipped macroblocks (their motion compensation included) take 20% there, and weighted prediction took 7%. It is now
in vectors for 8-bit samples (16-bit lanes from one list, 32-bit for two; the by-the-definition loop is the reference
`VectorWeights_MatchReference` checks), 4% by the same timers; deeper samples since in 32-bit lanes (#337, below). A perf profile of the
optimized code by function (CLAUDE.md, Timing) then ranked the rest of `h264-high-default.mp4`: the neighbouring
macroblock lookup (6%, two divisions a call; now a table made with the decoder), storing motion and re-checking the
uniform motion of direct macroblocks (4.6%, now 3%), and the deblocking filter's tC0 vector built for every edge (1%,
now a table). What is left there: CABAC residual decoding (about 11%, its engine already in locals), motion
compensation's full-sample copies (2 to 4%, one vector load and store a row: their reference reads) and pieces of 1
to 2% each. In MBAFF frames and field pictures Table 6-4's lookup (`AffNeighbor`) is 9.3% (`h264-mbaff-default`) and
7.1% (`jm-paff-b`) by perf. A table of each pair's neighbouring pairs, made with the decoder, took its division and
position arithmetic out and moved that by about a point, within the noise, and the wall clock not at all (both
against an A/A run, reverted): the cost is the number of calls, not each one. Caching each pair's neighbours'
availability instead would have to be redone when concealment fills a macroblock that pairs below it saw as missing.
Counted, the lookups are about 33 a macroblock in `h264-mbaff-default` (fewer than 8 for each luma A and B location,
the left column's and the top row's, the rest inside the macroblock or chroma, C, D and the deblocking filter's): a
cache of the current macroblock's luma A and B locations, filled on first use and keyed on its address, field flag and
slice, saved about 8 of them but cost more than it saved (the lookups' share rose from 9.6 to 11.6%, and from 7.0 to
8.4% in `jm-paff-b`; reverted). Left: the lookups' callers each asking for what they need in fewer calls.
What did move it (#177, 2026-10-28): splitting Table 6-4 into its two halves, finding the pairs around the macroblock
(A to D, their availability in the slice and whether each is a field pair) once a macroblock (`FindAffPairs`) and the
case analysis on (xN, yN) per lookup (`AffNeighbor(in AffPairs, ...)`), the static lookup kept as the reference that
`PairsFoundOnce_MatchTheLookup` compares it with: -5.4% of `h264-mbaff-default`'s instructions and -6.0% of
`jm-paff-b`'s by callgrind, -2.9% and -4.0% of their time by perf
(docs/decisions/2026-10-28-h264-neighbour-context.md). The per-lookup case analysis remains, but it is not the cost:
tried and dropped (2026-11-06), B, C and D at row -1 resolved with the pairs (both block heights) and A's rows read
from a table made with the decoder for each kind of pair (frame or field, top or bottom, left pair frame or field),
checked against the case analysis at every location of `PairsFoundOnce_MatchTheLookup`'s random pictures. Callgrind
(AOT, steady loops): with the table reads inside the lookup, +2.6% of `h264-mbaff-default`'s instructions; as a lean
fast path with the fill and the case analysis out of line, 451.2 to 452.4 M a loop there and 80.94 to 80.79 M in
`jm-paff-b`: no change. The out-of-line lookup costs about 100 instructions a call on main, half of them the call
itself (prologue, the cache check, the 12-byte return); the table path still took about 64, and the fill (6 lookups a
macroblock) ate the rest. What would move it is fewer calls (motion vector prediction's A, B, C and D in one, about 1.1
million calls in three loops of `h264-mbaff-default`, 378,000 of them `MotionNeighbor`'s), not cheaper ones.
Fewer calls did (2026-11-07): in MBAFF frames and field pictures `PredictMv` finds A, B and C (D where C is missing)
in one call, `AffMotionNeighbors`, with the pairs found once and Table 6-4's static case analysis for each location
outside the macroblock; frames and the spatial direct mode keep `MotionNeighbor`, and both read motion through one
`MotionAt`. `H264Decoder.CheckMotionNeighbors` (tests only) makes the one call compare its neighbours with the lookups
one by one, on every sample (`MatchesFfmpegWithMotionNeighborsChecked`). Callgrind (AOT, steady loops): 449.5 to 441.4
M instructions a loop of `h264-mbaff-default` (-1.8%), 80.52 to 79.24 M of `jm-paff-b` (-1.6%), and 2029.3 to 2007.1 M
of `h264-bench-720p.mp4` (-1.1%: the shared `MotionAt` compiles leaner into frames' `MotionNeighbor` too). Under the
JIT (perf, six runs each, the order alternating, normalized by the deblocking, motion compensation and CABAC residual
functions): motion prediction and the functions it inlines into fell from 5.1 to 3.75 points of
`h264-mbaff-default`'s frame and from 6.5 to 5.3 of `h264-bench-720p.mp4`'s; the whole frame by -0.3 and -0.7%,
within that ratio's noise.
CABAC's context selection next (2026-11-07): mb_skip_flag, mb_type, coded_block_pattern, ref_idx, mvd,
intra_chroma_pred_mode and coded_block_flag ask only for the left neighbour at a row that is a multiple of 4 or the
one above, about 11.7 out-of-line lookups a macroblock of `h264-mbaff-default`. `EdgeNeighbor` reads them from a
table of ten (luma and chroma left at rows 0, 4, 8 and 12, luma and chroma above), `FindAffEdges`, found once a
macroblock under `AffPairsOf`'s rule and checked against Table 6-4 in `PairsFoundOnce_MatchTheLookup`; frames keep
`Neighbor`. Filled with ten general lookups it saved only 0.23% (the fill, about 880 instructions a macroblock, took
the calls' place); filled from the pairs directly (`AffLeft` for each row, the B case once), callgrind (AOT, steady
loops) counts 442.7 to 435.8 M instructions a loop of `h264-mbaff-default` (-1.6%), 79.50 to 78.14 M of `jm-paff-b`
(-1.7%) and no change in `h264-bench-720p.mp4` (-0.04%). Under the JIT (perf, 150 loops, six runs each, the order
alternating, normalized as above) `h264-mbaff-default`'s frame took a median 1.7% less (five runs of six faster).
Spatial direct next (2026-11-07): it read A, B and C (or D) of the macroblock as a 16x16 partition for each list's
reference index, then again inside `PredictMv` for its motion vector. `SpatialDirectNeighbors` finds them once a
list for both, in MBAFF frames and field pictures with `AffMotionNeighbors` (so `CheckMotionNeighbors` checks them
too). Callgrind (AOT, steady loops): 435.8 to 426.4 M instructions a loop of `h264-mbaff-default` (-2.2%), 78.14 to
77.17 M of `jm-paff-b` (-1.2%); frames gain nothing (`h264-b-motion.mp4` -0.01%: their lookups inline). Under the JIT
(perf, 150 loops, six runs each, alternating, normalized as above) `h264-mbaff-default` took a median 2.2% less, all
six runs faster.
Intra prediction next (2026-11-07): in `h264-mbaff-intra-4x4` its lookups were small (`IntraMbNeighbors` 0.7%,
`PredictIntra4x4Mode` 0.4% of the instructions); the cost was `GatherPlane`'s left column, which found the place
(`LumaPlace`, `ChromaPlace`) of the left macroblock once a row, about 3% between them. It now finds the left pair's two
places once, and the mode prediction and A and B of `IntraMbNeighbors` read the edge table (`EdgeNeighbor`, renamed
from `CabacNeighbor`). Callgrind (AOT, steady loops): 126.2 to 122.2 M instructions a loop of `h264-mbaff-intra-4x4`
(-3.2%), the same in `h264-mbaff-intra` and `h264-422-mbaff-intra-4x4`, -0.9% in `h264-mbaff-default`, no change in
`jm-paff-b` (-0.04%) or `h264-bench-720p.mp4`. Under the JIT (perf, 150 loops, six runs each, alternating)
`h264-mbaff-intra-4x4` took a median 2.1% less, all six runs faster. Tried and dropped: C and D in the table too
(`jm-paff-b` +0.14%: every fill paid for them, and every CABAC lookup for the extra test, for about 0.3% of the intra
sample), and `EdgeNeighbor` testing for MBAFF after the table's cases rather than for frames first (`h264-bench-720p`
+0.03%: the frame path of `PredictIntra4x4Mode` compiled worse).
4:2:2 MBAFF chroma deblocking next (2026-11-08): `DeblockMbaffChroma422` took 23% of `h264-422-mbaff-intra-4x4`'s
instructions. It filtered the left edge line by line, each line with a general Table 6-4 lookup (`AffNeighbor`, any
slice) and `ChromaPlace`, and the top edge line by line too, where luma and 4:2:0 chroma filter a plain edge whenever
they can. Now, as there: the left edge between pairs of one kind is a plain vertical edge of four segments of four
lines (`FilterEdge`, as `DeblockChroma422` in frames), between pairs of different kinds line by line from `AffLeft`
with the left pair's two places found once (the 4:2:0 path finds them once too), and the top edge a plain horizontal
edge where p0 is the line above q0 at q's step. Breaking each of the three paths fails 58 to 96 of the 4:2:2 MBAFF and
field samples' tests. Callgrind (AOT, steady loops): 168.3 to 137.6 M instructions a loop of
`h264-422-mbaff-intra-4x4` (-18.2%), -16.7% in `h264-422-mbaff-default` and `h264-422-mbaff-p`, no change in 4:2:0
(`h264-mbaff-default` -0.03%, `jm-paff-b`, `h264-bench-720p.mp4`). Under the JIT (perf, 150 loops, six runs each,
alternating, normalized by CABAC residual decoding, intra reconstruction and the inverse transforms, which it leaves
alone) `h264-422-mbaff-default` took a median 11.4% less, all six runs faster.
MBAFF bS next (2026-11-08): a fresh profile of main put `MbaffStrength` (bS of one segment of a macroblock edge) at
6 to 6.6% of the interlaced samples' instructions on its own and 11 to 12% with what it calls, about 13 calls a
macroblock at about 200 instructions each: every segment tested both macroblocks for intra and for field and frame
meeting again, and chroma (4:2:0 and 4:2:2) found the top edges' bS a second time. `MbaffEdgeStrengths` now finds an
edge's four segments at once (the left edge between pairs of one kind, the top edges), what holds for the whole edge
found once, and chroma takes the luma pass's top bS. `H264Decoder.CheckMbaffStrengths` (tests only) compares each
edge with `MbaffStrength` segment by segment on every sample (`MatchesFfmpegWithMbaffStrengthsChecked`; swapping
intra's 3 and 4 fails 62 of them). Callgrind (AOT, steady loops): 378.9 to 357.3 M instructions a loop of
`h264-mbaff-default` (-5.7%), -6.8% in `h264-mbaff-p`, -6.2% in `jm-paff-b`, -4.8% in `h264-422-mbaff-default`, -2.5%
in `h264-mbaff-intra`; `h264-bench-720p.mp4` the same to 0.001% by function (its steady loops +0.04%, layout). Under
the JIT (perf, 150 loops, six runs each, alternating, normalized by CABAC, motion compensation and the edge filters)
`h264-mbaff-default` took a median 2.5% less, five runs of six faster. The left edge between pairs of different kinds
then (2026-11-08): each of its 16 lines meets a macroblock of the other kind, so its bS is 4 for intra, else 2 for
coefficients, else 1, never the motion's; the three macroblocks' intra is found once and the left pair's two
`LumaPlace`s too, and `CheckMbaffStrengths` compares every line with `MbaffStrength` (bS 3 for coefficients fails 25
of its tests and 186 MBAFF ones against FFmpeg). Callgrind (AOT, steady loops): -0.5% in `h264-mbaff-p`, -0.15 to
-0.22% in `h264-mbaff-default`, `h264-mbaff-intra` and `h264-422-mbaff-default`, nothing in field pictures (no mixed
pairs) or frames: such edges are rare in these samples; too little for the JIT's runs to resolve.
A profile after that (2026-11-08) still put `MbaffEdgeStrengths` at 3.4 to 4.8% of the interlaced samples' own
instructions, and `TopEdges` allocated an array a call, twice a macroblock (0.67% of `jm-paff-b` with the allocator).
Frames give an edge one bS when both macroblocks have one motion and no coefficients (`_uniformMb`, kept as each
macroblock is deblocked); `DeblockMbaff` now keeps it too, before its slice's early exit, and `MbaffEdgeStrengths` takes
the motion's bS once for an edge between two such macroblocks of one kind (`CheckMbaffStrengths` covers it: the frame
limit for field macroblocks fails 38 of its tests); `TopEdges` returns its one or two edges in a struct. Callgrind
(AOT, steady loops): 356.6 to 343.5 M instructions a loop of `h264-mbaff-default` (-3.7%), -3.8% in `h264-mbaff-p`,
-3.7% in `jm-paff-b`, -2.7% in `h264-422-mbaff-default`, -1.6% in `jm-paff-mbaff`, -0.3% in `h264-mbaff-intra`;
`h264-bench-720p.mp4` the same to 0.0002% over one loop. Under the JIT the gain is smaller and noisy: perf, normalized
as above, a median -0.6% on `h264-mbaff-default` (four runs of six faster) and +0.3% on `jm-paff-b` (spread +-7%);
the wall clock of 300 loops, eight runs each alternating, a median -2.4% on `h264-mbaff-default` (spread about 4%).
The other allocations in the profile, about 3% of `jm-paff-b` zeroed by the allocator, are the decoder's pictures,
made once a decoder (174 for its 10 frames, 145 for `h264-b-long-gop`'s 75): mcdec starts a decoder a loop, so short
samples count them, a stream doesn't.
The last general lookups (2026-11-08): a profile of main put Table 6-4's static case analysis (`AffNeighbor`) at 2.8%
of `h264-mbaff-default`'s time and 1.7% of `jm-paff-b`'s, most of it from two callers. `AffMotionNeighbors` looked up
A at the left edge and B and C in the row above through it, though the edge table CABAC reads (`AffEdgesOf`) holds
them: a partition's rows start at 0, 4, 8 or 12. It now reads them there, and Table 6-4 is left only C to the right of
the macroblock and D (`CheckMotionNeighbors` compares them all, as before). The deblocking filter's `TopEdges` looked
up its edge's p macroblock in any slice, finding the pairs around it first; `AffTopNeighbor` works out that one case,
(0, -1), directly, and `PairsFoundOnce_MatchTheLookup` compares it with the general lookup for both sizes and slot
parities. Callgrind (AOT, steady loops): 343.6 to 341.8 M instructions a loop of `h264-mbaff-default` (-0.5%), 62.50 to
61.76 M of `jm-paff-b` (-1.2%); frames take neither path. Under the JIT (perf, six runs each, alternating, normalized by
CABAC residual decoding, the edge filters and the motion compensation kernels) the changed functions (the two, Table
6-4's lookups, `DeblockMbaff`, the pair and edge fills) fell from 0.330 to 0.294 of the untouched ones on
`h264-mbaff-default` and from 0.237 to 0.207 on `jm-paff-b`, lower in every run: about 1.3% of either frame. The whole
frame by a median -2.0% and -0.6%, the second within the noise. What is left of the lookups out of line is intra
availability's C and D (`IntraMbNeighbors`, once an intra macroblock), D of motion prediction, and `GatherPlane`'s
places, each under half a percent of the profile.
MBAFF intra in place (2026-11-08): the next profile put intra MBAFF's scratch path (reconstruction into a scratch
block with the neighbouring samples gathered through Table 6-4, `GatherPlane` 5.2%, then `ScatterMbaff` 3.8% and
memmoves) at about 13% of `h264-mbaff-intra`. It is not needed: an MBAFF frame keeps a field macroblock's rows
interleaved, and every neighbouring sample Table 6-4 gives intra prediction is the one beside it in the picture at the
macroblock's own row stride (column -1 the left pair's line at the same picture row, whatever the two pairs' kinds;
row -1 the line one stride above, B, C and D alike), so intra macroblocks are reconstructed in place as in frames.
The evidence beyond the case analysis: 36 of the 39 MBAFF samples have intra macroblocks beside a pair of the other
kind (11 to 192 each, counted), and all decode as FFmpeg's. The scratch path stays as the reference
(`H264Decoder.MbaffIntraScratchOnly`, tests only, `MatchesFfmpegWithMbaffIntraScratchOnly`; reading its left column one
sample off fails 36 of them). Callgrind (AOT, steady loops): 103.7 to 89.3 M instructions a loop of `h264-mbaff-intra`
(-13.9%), -13.8% in `h264-mbaff-intra-4x4`, -14.8% in `h264-422-mbaff-intra-4x4`, -4.2% in `h264-mbaff-default`, -2.6%
in `h264-mbaff-p`; field pictures (already in place) and frames unchanged. Under the JIT `h264-mbaff-intra` took a median
6.1% less by perf (normalized by CABAC and the edge filters, all six runs faster) and 4.1% by the wall clock of 300
loops, eight runs each alternating.

A profile of a
720p libx264 default stream (2026-10-22) is flat: CABAC residual decoding takes 14%, deblocking 21%
in pieces of at most 2.5% (bS, transposes, the filter), nothing else over 5%. (That profile counted the JIT's
unoptimized fallback under valgrind, CLAUDE.md, Timing.) Stage timers (2026-10-24, wall clock) put deblocking at
30% of `h264-bench-720p.mp4` and 22% of `h264-high-b.mp4`, three quarters of it the edge filters; 8-bit edges are now
filtered in registers (rows loaded whole or transposed in registers, bS and tC0 spread to the lanes by shuffles, no
gather buffer), about twice as fast an edge. The 16-bit path still gathers into a buffer. The bS derivation was most
of the rest (about 250 to 290 ns a macroblock on the 720p stream, 84% of whose macroblocks have uniform motion and no
coefficients); an edge between two such macroblocks now takes one motion comparison for its four segments, which
halves that (about 140 ns). Output planes come from a
pool and are allocated without zeroing. Two earlier cuts, timed afterwards (2026-10-24) by a Stopwatch
microbenchmark of the old and new code on the decoder's array layout, scaled by calls per frame: `StoreMotion`
writing a row and an 8x8 partition at a time takes about 45 ns a call instead of 115 (about 5,600 calls a frame on
the 720p libx264 default stream: about 3.5% of its frame), and skipping the bS of edges 1 and 3 in 8x8-transform
macroblocks saves about 500 ns where it applies (about 1% there, nothing on `h264-bench-720p.mp4`). Chroma motion
compensation is about 3% of that stream's time in the filter and about twice that with the reference reads (an
in-decoder timer; 80% of its blocks are 8x8, 45% whole-sample copies): each row is now filtered across once and
reused for the row below it, behind one bounds check a block, and the copies are unchecked too, 52 to 65 ns an 8x8
block down to 35 to 40 and 8x16 (4:2:2) about 1.5 times as fast (microbenchmark), about 0.5% of the stream. Looked
at and left: prefetching a partition's chroma rows while its luma is predicted (`Sse.Prefetch0`): the chroma
calls took about 95 ns instead of 116, but a timer around all of motion compensation, the prefetches included,
showed no gain; dropping the whole-picture clears in `Begin` (skipped, direct and intra macroblocks rely on the
zeros in `_absMvd` and the motion arrays, so each path would clear its own macroblock instead, about as many
bytes), one transpose for all four vertical luma edges (`FilterEdge` already skips the transposes of edges whose
bS are all 0, which a whole-macroblock transpose would not). Frames are now deblocked a macroblock row behind
decoding (no measurable change in time, so cache locality matters little with a large L2), so that a reference's
upper rows become final while the rest is still being decoded: frame threading (`Threads`, under Decoding a file)
builds on it. MBAFF frames and field pictures are deblocked and report their progress by pair rows (32 frame rows)
the same way, a field picture's per field: with 4 threads, libx264's MBAFF samples decode 1.8 to 2.2 times as fast
as with one (1.3 to 1.4 before). A frame's second field runs alongside its first, on a decoder of its own, once its
first field has begun (which resets both fields' state): before, it waited for its first to finish, and JM's field
samples decoded slower with threads (1.2 times one thread's time with 4; now 0.79). Each picture's thread copies its
frame out too (6% faster with 4 threads). A profile of a 10 s 720p P chain with 4 threads: each picture's decoding
takes about 28% longer than with one thread, which four single-threaded decodes at once do not show (so it is the
references written on other cores, not the machine), threads wait for references' rows about a fifth of their
time, and are idle (no picture to decode) about as long. More threads than cores fill some of that: 6 threads on
4 cores were 2 to 16% faster than 4. Output frames given back with `Dispose` are pooled
(gen2 collections over 5 loops of `h264-bench-720p.mp4`: 33 down to 3). Vector 4x4 and 8x8 inverse transforms
(#42) were reverted: callgrind counted 1.4% more instructions per loop of `h264-bench-720p.mp4` with them and 0.9%
more on `h264-high-b.mp4`, and 24 interleaved runs of the builds before and after showed no difference; the 9 and
10% first reported were the VM's noise. Those instruction counts and profile shares were of the JIT's unoptimized
fallback under valgrind (CLAUDE.md, Timing); by wall clock the conclusion holds: the vector transforms are 2.5 to
2.8 times faster per block (about 20 against 50 ns for a 4x4, 100 against 280 for an 8x8), but at 503 4x4 and 22
8x8 blocks a frame of `h264-high-b.mp4`, and 4625 and 11 of `h264-bench-720p.mp4`, that is about 1.5% of a frame,
below what interleaved runs resolve.

Against FFmpeg stage by stage (2026-10-30): perf profiles of mcdec and of an FFmpeg 6.1.1 built with only its H.264
decoder and its symbols (`--disable-stripping --enable-debug=2`), one thread, 30 loops of `h264-bench-720p.mp4`, each
decoder's functions put into the same stages. mcdec took about 2.5 times FFmpeg's time; by stage, as shares of each
decoder's own decoding time (the last column is mcdec's time over FFmpeg's for that stage):

| Stage | mcdec | FFmpeg | Time ratio |
|---|---|---|---|
| Macroblock layer (CAVLC parsing, motion vector prediction and storage) | 39% | 37% | 2.6 |
| Deblocking, bS included | 18% | 19% | 2.4 |
| Luma motion compensation | 20% | 23% | 2.1 |
| Chroma motion compensation | 9% | 6% | 3.5 |
| Inverse transforms and reconstruction | 10% | 7% | 3.3 |
| Clearing (memset) | 3% | 1% | about 10 |

(FFmpeg inlines its motion vector prediction into `ff_h264_decode_mb_cavlc`, so parsing and the macroblock's motion are
one row.) The gap is general: no stage holds a large part of it. The two above the average are chroma motion
compensation (Cb and Cr each repeat the block's setup, and the filter takes two multiplies a row where FFmpeg's
`pmaddubsw` takes one) and the transforms (32-bit coefficients where FFmpeg's 8-bit path uses 16). Each partition's
reference picture was a `Picture` reference stored in an array, a write barrier each (0.7 to 0.8% by perf): it is now
a byte, an index into a table of the pictures the current picture refers to, each slice keeping its reference lists'
indices, and a macroblock's four compare as one `uint` in the bS derivation; the barrier's share fell to about 0.13%
and nothing rose in its place (two pairs of back-to-back profiles), about 0.7% of the frame. Cb and Cr of a block
now share its setup (`PredictChromaPair`: position, fractions, bounds, the choice of window; a bi-predicted block's
two components side by side in each list's scratch block), and with SSSE3 each row is filtered across by one load,
a shuffle pairing every sample with its right-hand neighbour and one multiply-add (`pmaddubsw`), as FFmpeg's does;
without SSSE3 (ARM64) the two widened multiplies stay. Chroma motion compensation and the block copies took 12.5
to 13.2% of `h264-bench-720p.mp4` afterwards against 14.5 to 15.0% (two pairs of back-to-back profiles, the filter
itself 2.9% against 3.6 to 4.1%), about 1.5 to 2% of the frame; `h264-high-b.mp4`, where chroma is under 3%, did not
move. The 8-bit 4x4 inverse transform now runs both passes in 16-bit lanes with SSE2 (two rows or
columns a vector, transposed by unpacks, the rounding as 32 added to the DC, the clip the saturating pack), as
FFmpeg's does, for coefficients under 2^11, from which every sum fits 16 bits; larger ones take the 32-bit
transform: 8.5.12 bounds a conforming 8-bit stream's values to 2^15, but JM's encoder with scaling matrices exceeds it
(`jm-planes-qm` failed with 16 bits throughout). `Dequantize` multiplies four coefficients a vector. The transforms
took 4.4 to 4.5% of `h264-bench-720p.mp4` afterwards against 5.0 to 5.25% (the 4x4 add alone about 1.0 against
2.4%), about 0.7% of the frame; on `h264-high-b.mp4` within the runs' spread. The CAVLC residual reader (`ReadResidualBlock`, 15% of
that stream) spends its time evenly (perf's annotation of the jitted code: no instruction over 4%), much of it
reloading the bit reader's position, a field of the reader, after every store; it now reads through a cursor whose
data, length and position are locals (`BitReader.Cursor`), the position written back once a block: 15.4 against
16.0% on average over five pairs of back-to-back profiles, lower in every pair, about 0.6% of the frame. A P_Skip
macroblock's motion vector prediction read neighbours A and B twice, once for the skip test of 8.4.1.1 and again in
the prediction; it now hands them over: motion vector prediction and `DecodeSkip` took 4.1 against 4.8% (five pairs,
lower in each), about 0.6% of the frame. A per-macroblock cache of the neighbours' motion, as FFmpeg's
`fill_decode_caches`, would cost more to fill than it saves where 84% of macroblocks are one partition. The
macroblock layer's header fields (mb_skip_run, mb_type, coded_block_pattern, mb_qp_delta, ref_idx, mvd) are read
one or two a method, too few for a cursor to pay; `ReadUe` and `ReadSe` were calls, their throw and long-code branch
keeping the JIT from inlining them, and are now inlined with codes of 16 or more leading zeros out of line: the
parse functions with the bit reader took 5.5 against 6.15% (five pairs, lower in each), about 0.6% of the frame. The
8-bit 8x8 inverse transform runs in 16-bit lanes too, a row a vector, for coefficients under 2^9 (one pass of the
8-point transform multiplies the largest magnitude by at most 7.375, both by 54.4; 90 to 96% of the 8x8 blocks of
`h264-high-b`, `-default` and `-p` are under it, the rest take the 32-bit transform): the transforms took 2.7 against
3.1% of `h264-high-default.mp4` (four pairs, lower in each), about 0.4% of the frame. The first version, its eight
vectors in a stack span, gained half that: the vectors belong in locals the JIT keeps in registers. Timed together
against 0.2.4 on GitHub's runners (`compare.yml`, medians of 7 interleaved runs), these eight changes took 2.7% off
the 720p sample's steady frame on x64 and 0.8% on ARM64, the other samples within about 1.5% either way: the
per-change perf shares above, added up, promised about 4.5%. A share that falls in one function is not all saved
time (part moves to the memory system or the next function), and a cloud VM's profile is not a runner's.

Tried and dropped (2026-11-06): the ctxIdxInc and nC reads of a frame macroblock's left column and top row (CABAC's
coded_block_flag, coded_block_pattern, mvd, ref_idx, mb_skip_flag and mb_type contexts; CAVLC's nC) took A and B
from two addresses found once a macroblock, instead of the generic neighbour lookup and its slice check at every
read. Debug asserts compared every read with the lookup on every sample. The parsing functions' perf share against
the rest of the frame fell in all six alternating pairs on each 720p stream, but by about 0.7% of the frame on the
libx264 default stream (CABAC) and 0.4% on `h264-bench-720p.mp4` (CAVLC): below the 1% bar set for motion vector
prediction (docs/decisions/2026-11-04-h264-motion-prediction-frames.md). Inside the macroblock these reads were
already direct, and at its edges the lookup is a table read and a compare: little is left to save.
An inter macroblock whose coded_block_pattern codes nothing now adds no residual: before, it still found its target,
ran the 16-block luma loop and worked out both chroma QPs and their scaling tables for nothing; a coded one visits only
the 8x8 quadrants coded_block_pattern marks, the lossless check and scaling table taken once a macroblock
(2026-11-06, the transform stage being furthest behind FFmpeg's time, docs/notes/h264-stages-2026-11.md). The changed
functions took 3.0 against 4.9% of `h264-bench-720p.mp4` and 2.0 against 2.9% of the 720p libx264 default stream (six
alternating pairs each, lower in every one; their callers and the transform kernels up 0.1 to 0.2 points), and callgrind
counted 2.1 and 1.3% fewer instructions a frame.
Tried and dropped (2026-11-06): 4:2:0 chroma without AC coefficients (most chroma blocks) added its four DCs to the
8x8 block at once, two rows a vector in 16-bit lanes, instead of four `AddDc` calls of four 32-bit row adds. A test
against the scalar add passed and a broken kernel failed it. Callgrind counted 1.0% fewer instructions on
`h264-bench-720p.mp4` and 0.3% on the CABAC stream, but under the JIT the chroma functions took only 0.3 and 0.1 points
less of the frame (six alternating pairs each): not worth a kernel of its own.
Tried and dropped (2026-11-08): dequantization fused into the 8-bit 4x4 transform and add (`DequantizeAdd`: the scaled
coefficients kept in registers and handed to the 16-bit transform, one call and one pass over the block where
`Dequantize` and `InverseTransformAdd` make two of each), at all four callers (inter luma, intra 4x4 and 16x16 AC,
chroma AC). A test against the two scalar steps passed, and dropping its DC restore or its rounding failed it. The
transform and add functions, the stage's real cost, were about 5.6% of `h264-bench-720p.mp4` on main (the stage
script's 8.3% also counts `DecodeInterResidual`, mostly the residual reading inlined into it): `ReconstructChroma` 2.2,
`InverseTransformAdd16` 1.0, `Dequantize` 0.7, `Transform4Lanes` 0.7, `InverseChromaDc` 0.4, `AddInterResidual` 0.35.
Under the JIT (perf, six alternating pairs, normalized by residual reading, the edge filters and motion compensation)
the changed functions took 0.8% less of the frame on that stream and 0.4% on the CABAC one: under the 1% bar
(docs/decisions/2026-11-04-h264-motion-prediction-frames.md). With this and the chroma DC add above, the stage's
remaining cost is spread over per-block calls with no larger piece left.
Tried and dropped (2026-11-06): 8-bit intra prediction by rows (Intra_4x4 and Intra_8x8 Vertical, Horizontal and DC
as one 4- or 8-byte store a row; 16x16 and chroma rows as vectors, Plane's sums four 32-bit lanes at a time; chroma DC
a 4-byte store a row), against the by-the-definition code as a reference test on random planes. Callgrind counted 15%
fewer intra instructions on `h264-high-default.mp4` (1.4% of its frame) and 11 to 16% on the 720p streams, but under
the JIT intra's share of `h264-high-default.mp4` moved from 6.09 to 6.01% (six alternating pairs): the JIT's code for
the per-sample loops was already close. The JIT build's intra time is spread out: `PredictBlock` 1.3% (the directional
modes most of what the fast paths left), `Predict8x8`'s neighbour gathering and filtering 1.3%, `PredictChromaDc` 0.9%,
`ReconstructIntraLuma` 0.9%, `PredictIntra4x4Mode` 0.6% (perf, 320x240).
Tried and dropped (2026-11-07): the runtime's default dynamic PGO decodes faster in the steady state than mcdec's
tiering off. Four interleaved rounds, 300 or 50 loops each: `h264-high-default.mp4` 0.76 to 0.89 of mcdec's time a
frame, a 720p libx264 default stream (CABAC, B) 0.83 to 0.92, `h264-bench-720p.mp4` 0.82 to 0.92 in three rounds out of four.
Tiered compilation with `TieredPGO=0` gave 0.87 to 1.04. perf of the two builds on the CABAC stream showed about 25
callees of the hot paths as functions of their own under tiering off and inlined under PGO: `CopyRows` 3.9%,
`Bilinear` 1.8%, `Cabac.Decision` 1.6%, `CabacMvd` and its `AbsMvd`, `CabacCbp`'s `LumaCond`,
`ChromaBlock.Predict`, `SpatialDirect`, `ReadResidual`, `StoreAbsMvd`, `CodedBlockFlagInc`, `MotionStrength`, `AddDc`,
`PrefetchAhead` and others, 0.4 to 1.1% each. `MethodImplOptions.AggressiveInlining` on 23 of them (all but
`MotionNeighbor`, which PGO inlines only in part) gave mcdec's profile PGO's shape, every one of them gone. But the share of the
functions it leaves alone (`Cabac.ResidualBlock`, `Cavlc.ReadResidualBlock`, `FilterMacroblock420`, the half-sample
luma kernels) rose by only 1.0, 1.1 and 2.4% of the frame on the three streams (six alternating pairs each, higher in
only 3 or 4 of the six). So inlining is about a point of PGO's 10 to 15%. The rest is in code PGO compiles
differently without inlining it: the profile's total over `Cabac.ResidualBlock`, which PGO leaves as it is, fell from 5.10
to 4.56. Tier-1 code is compiled after the classes' static constructors have run, so it also drops the
class-initialization checks and folds `static readonly` values as constants, which mcdec's tiering off cannot (docs/benchmarking.md).
Where the rest goes is an open question (#346).
Kept after all (2026-11-07, #372): on GitHub's runners, which resolve what this VM cannot, the same attributes on 24
callees (the 23 above and `WeightOne`) took the steady
frame to 0.966 to 0.983 of main's on ARM64 and 0.974 to 0.989 on x64 (a Xeon 8370C). That is `compare.yml`, five
H.264 samples, medians of 7 interleaved runs, every one of the ten lower. Against main after #358 and #370 it was
0.962 to 0.985 and 0.983 to 0.996 (an EPYC 7763), all ten lower again. The whole process went to 0.99 to 1.05: the JIT
compiles the larger methods at startup. The ARM64 runner's instruction samples (`profile.yml`, `event: instructions`) put it at
-2.5% of `h264-high-default.mp4`'s frame against PGO's -12.6%. So inlining is about a fifth of PGO's gain, and the
rest is how PGO compiles the large methods (#346). Under Native AOT (`x86-64-v3`, the merge c4faedd against its first
parent), callgrind counted 247.25 to 233.40 M instructions a steady loop of `h264-high-default.mp4` (-5.6%) and 2006.6
to 1945.3 M of `h264-bench-720p.mp4` (-3.1%). The first loop fell by as much (256.1 to 242.3 M and 2004 to 1943 M):
there is no JIT at startup to pay for the larger methods. The binary grew by 81 KB. The cloud VM's wall clock
(`tools/bench.py --base`, nine interleaved runs) spread from 0.955 to 1.051 over five samples, within its noise.
A static PGO profile for Native AOT, tried and not kept (2026-11-07, #346): a trace of the JIT build under dynamic PGO
(`DOTNET_TieredCompilation=1 DOTNET_TieredPGO=1 DOTNET_ReadyToRun=0`, `dotnet-trace` with
`Microsoft-Windows-DotNETRuntime:0x1F000080018:5`) over every MP4 sample but the two measured, two loops each, made a
133 KB `.mibc` with `dotnet-pgo create-mibc` (10.0.14, from .NET's `dotnet10-transport` feed: it is not on nuget.org),
with edge counts for the H.264 methods. ILC took it (`-p:McdecMibc=<file>`, mcdec's `MibcFile` item) and the binary
grew by 74 KB, its output the same on all 396 samples. Callgrind (x86-64-v3, loops N minus 1) counted 233.53 to
231.46 M instructions a steady loop of `h264-high-default.mp4` (-0.9%) and 1948.0 to 1956.9 M of `h264-bench-720p.mp4`
(+0.46%). The cloud VM's wall clock on eight H.264 samples, nine interleaved runs: a first round put the steady frame at
0.89 to 1.04 of the plain build's, a second at 0.94 to 1.07, and an A/A round (the plain build against a copy) at 0.96 to
1.01, so no gain it can resolve. ILC's use of the profile does not come near the JIT's 8 to 12% on GitHub's ARM64
runner; it was not timed there (`compare.yml` builds only the JIT mcdec).
PGO's lead by stage (2026-11-07, #346, 63b8611): `profile.yml` with `stages` (call chains, `DOTNET_ReadyToRun=0`,
`tools/h264-stages.py`), 500 loops of `h264-high-default.mp4`, from 8 s, on the ARM64 runner; each stage's share times
the last loop's time a frame, one run a setting:

| Stage | tiering off, µs a frame | dynamic PGO | Difference |
| --- | ---: | ---: | ---: |
| Intra prediction | 49.7 | 43.0 | -6.7 |
| Per-picture setup and clears | 8.6 | 2.7 | -5.9 |
| Inter prediction, transform and residual add | 122.8 | 119.3 | -3.5 |
| Deblocking (bS and edge filters) | 78.9 | 75.9 | -3.0 |
| Header syntax and MV prediction | 104.2 | 107.0 | +2.8 |
| Residual parsing | 77.4 | 76.8 | -0.6 |
| Output copy, NAL unescaping, other | 36.4 | 32.0 | -4.4 |
| Total | 477.8 | 457.3 | -20.5 |

Header syntax and MV prediction are taken together because PGO inlines `DecodeMotion` and `StoreMotion` into
`DecodeInterMacroblock`, so their time counts as a header's (perf sees no inlined frames). No stage holds the lead:
it is spread over every stage but residual parsing, the per-picture clears falling the most for their size (to a
third). The lead itself has shrunk since the runs above (78314df: -11.7% on this stream, -8.0% on
`h264-bench-720p.mp4`): without `stages` (ReadyToRun on, as those runs), 485.7 against 458.6 µs (-5.6%) and 3901.2
against 3744.8 µs (-4.0%), one run each. Inlining (#372), the struct copies (#380) and the static-base checks (#365)
came in between. With `stages`, the 720p stream showed no lead at all (3938.9 against 3938.0 µs), likely because
with ReadyToRun off every CoreLib method queues for tier 1 too, and its PGO code had not all arrived by the last loop
(the warm-up notes, docs/notes/jit-warmup-2026-11.md); so its stage table is left out. x64's jobs ran on three
different CPUs (EPYC 7763, 9V45 and 9V74), so their times do not compare.
PGO's warm-up, as against its steady gain (2026-11-07, #347): each hot method is compiled three times, and the tier-1
compiles queue on one background thread, busy until about frame 1,000; the per-picture methods wait late in that
queue. `AggressiveOptimization` on the slice and picture drivers was tried and dropped (4 to 6% faster on one
stream, 4% slower on two). The measurements, here and on GitHub's runners, are in docs/notes/jit-warmup-2026-11.md.

Deeper samples' kernels next (#337, 2026-11-07). Above 8 bits the bi-predicted average, the explicit and implicit
weights and the 4x4, 8x8 and DC-only inverse transform adds were the by-the-definition loops over spans. They now run
in vectors: the average as the 8-bit one's `(a | b) - ((a ^ b) >> 1)` in 16-bit lanes (exact for any 16-bit value), the
rest in 32-bit lanes (a 10-bit sample times a weight of 128 needs 18 bits; the transforms' columns as the 8-bit
fallback's, whose rows' pass now builds its vectors directly, without a stack buffer, so that it inlines). Callgrind
(AOT, x86-64-v3, loops 3 minus 1) counts 426.8 to 389.4 M instructions of `h264-10bit-b` (-8.8%), 3336 to 2893 M of
`h264-10bit-motion` (-13.3%), and 533.9 to 533.2 M of the 8-bit `h264-b-pyramid` (-0.14%). Under the JIT (perf, 150
loops, six runs each, the order alternating) `h264-10bit-b`'s decoder samples over those of functions it leaves alone
(`Cabac.ResidualBlock`, `FilterEdgeRegisters16`, `FetchWindow16`) fell by a median 3.1%, every run of the branch
below every run of the base, and the changed kernels' own samples from 0.13 to 0.033 of that set. The wall clock
(`tools/bench.py --base`, nine interleaved runs) saw -0.2 and -1.2% steady, within its noise here.

Intra prediction a row at a time (#393, 2026-11-07). On 8-bit intra-only streams `IntraPrediction` took 6.6 to 8.3% of
the JIT build's samples (`h264-main-intra`, `h264-high-intra`; 2.6% on noise at QP 4, where the residual dominates),
against the issue's 1 to 2% at 10 bits, and vertical, horizontal and DC were 85 to 90% of the 4x4 and 8x8 blocks on
clean content (about 45% on the noise). Those three modes, 4x4 and 8x8, and chroma DC now write a row at a time (one
4-, 8- or 16-byte store, the top row copied, the value repeated), 4x4 straight from the plane's neighbours without the
edge array; the other modes and blocks at the plane's first row or column keep the sample-by-sample code, which is
the reference `IntraPredictionTests` compares them with on random planes at 8, 10 and 14 bits, every mode and every
combination of neighbours. Callgrind (AOT, x86-64-v3, loops 41 minus 1) counts 1541.7 to 1386.5 M instructions of
`h264-high-intra` (-10.1%) and (loops 3 minus 1) 3887.5 to 3858.6 M of `h264-bench-720p` (-0.74%). Under the JIT the gain
is smaller, as docs/benchmarking.md warns: `h264-high-intra` by perf (400 loops, six runs each, the order alternating),
the intra functions' samples over those of functions it leaves alone (`Cabac.ResidualBlock`, the deblocking filters,
the inverse transforms) fell from a median 0.233 to 0.212, every run of the branch below every run of the base, about
a point of the frame; the whole decoder's over the same set by 0.3%, within the runs' spread. Left: the 8x8 edges'
filter (`FilteredEdges8x8`, now the largest intra function by count), plane prediction and the diagonal modes.
Then 16x16 and chroma's other modes a row at a time (#393, 2026-11-08): vertical, horizontal and 16x16 DC as rows
copied or filled, plane prediction stepped by its gradient along each row (the same integer sums), all read from refs
anchored at the corner, where each row went through `Span.CopyTo` or `Span.Fill` and each plane sample through its
equation and a bounds check; `Predict16x16Reference` and `PredictChromaReference` keep the old code, compared in
`IntraPredictionTests` as above. Callgrind (AOT, x86-64-v3, loops 2 minus 1, against main after #400): -5.2% on
`h264-intra`, -2.6% on `h264-422-intra`, -2.1% on `h264-high-intra`, -1.1% on `h264-10bit-intra`, -0.52% on
`h264-bench-720p`, -0.23% on `h264-10bit-b`. Under the JIT it is within noise: by perf (six runs each, the order
alternating, normalized as above) the intra functions with `Span.Fill` and `Memmove` fell from 0.262 to 0.249 on
`h264-intra` and 0.210 to 0.196 on `h264-high-intra`, about 0.2% of the frame.
Tried and dropped (#393, 2026-11-08): the diagonal modes faster on top of that. First as the parallel branch
`h264-intra-vectors` had them: every directional 4x4 and 8x8 sample is one of the edge's three-tap filters or two-tap
averages, so those were computed once a block and a table per mode said which each sample takes. Then, for
Diagonal_Down_Left, Diagonal_Down_Right and Vertical_Left only, whose rows are runs of those filters (row y from
k = 10 + y, 8 - y, and 9 + y / 2 or 10 + y / 2), each run computed once into a row of samples and copied a row at a
time, the 4x4 edge gathered in a helper of its own so that the commoner modes don't set up its stack space. Both
matched the reference on `IntraPredictionTests`' random planes (a single wrong table entry failed 6 of its 11 tests).
Callgrind (AOT, x86-64-v3) against main after #400, the tables: +0.7% on `h264-intra` (loops 2 minus 1), and (loops
4 minus 1) +0.35% on `h264-high-intra`, +0.45% on
`h264-main-intra`, +0.09% on `h264-high-intra-qp4` (noise, where other modes than vertical, horizontal and DC are most
4x4 blocks) and +0.06% on `h264-bench-720p`; the rows: +0.07, +0.16, -0.25 and 0.00%. The sample-by-sample code
compiles to little more than a filter a sample, which computing the filters once and copying them barely beats, and
the extra dispatch costs the common modes about as much: under a quarter of a point on intra-only noise at best.
(Before #400 the tables together with row writes for the flat modes counted -11.7% on `h264-intra`: the flat modes'
share.)
Then `Require` (the check that a mode's neighbours exist, called once a block) and chroma's mode mapping inlined, their
throws in methods of their own (#393, from #412, 2026-11-08): the JIT inlines no method that throws. By perf (300
loops, six pairs each, the order alternating, normalized by `Cabac.ResidualBlock`, the deblocking filters and the
inverse transforms) the intra functions fell by a median 12% on `h264-high-intra` and 9% on `h264-main-intra`, the
branch below the base in all twelve pairs: about half a point of an intra-only frame. Callgrind (AOT, loops 4 minus
1): -0.84%, -0.93% and, on `h264-bench-720p`, -0.08%.
Then Intra_8x8's vertical, horizontal and DC (most 8x8 blocks) without the edge array (#393, 2026-11-08): each
filters (8.3.2.2.1) only the edge it reads, straight from the plane through refs, into the first row, each row's value
or the DC sums, where `FilteredEdges8x8` cleared two 25-value arrays and filtered both edges through bounds-checked
spans every block; the directional modes, and blocks at the plane's first row or column, keep it, the reference
`IntraPredictionTests` compares the fast modes with (an off-by-one rounding fails 3 of its 19 tests). Callgrind (AOT,
loops 4 minus 1, against the commit before): -3.4% on `h264-high-intra`, -2.5% on `h264-high-default` (P and B
frames: their intra 8x8 blocks), -0.13% on `h264-high-intra-qp4` (noise, whose 8x8 blocks are more often
directional). Under the JIT the gain is larger (perf, 300 loops, six pairs each, the order alternating): the intra
functions' share fell from a median 6.1 to 3.9% of `h264-high-intra`'s samples and 4.1 to 1.9% of
`h264-high-default`'s, every run of the branch below every run of the base: about two points of the frame on both.
Looked for and not taken (2026-11-08): more of #414's kind, by perf of main's JIT build (`DOTNET_ReadyToRun=0`,
`h264-high-default`, `h264-bench-720p`, `h264-high-intra`). Five hot functions still zero a `stackalloc` a call
(`ReconstructIntraLuma`, `DecodeSubMacroblocks`, `InternalStrengths`, `TwoListStrengths`, `InverseLumaDc`), but of 16
to 64 bytes each: a few stores, not #414's two 100-byte clears and both edges filtered. The largest clear is
`ResetInter`'s `Array.Clear` of the picture's motion arrays (native `memset`, 1.2% of `h264-bench-720p`'s samples,
less on CABAC); dropping it needs every decoded and concealed macroblock to write its own entries first, since
pictures are reused and direct prediction reads a reference's co-located motion: left for a point at most.
The per-partition path (`PredictFromOne`, `PredictFromTwo`: one call to the kernels a component, without
`PartitionPlace`, `Weighting` for default bi-prediction or `PredictComponent`) then took frame macroblocks of frames
at any depth and in 4:2:2 too, not only 8-bit 4:2:0; MBAFF frames and field pictures keep `PredictPartitionGeneral`.
4:2:2's 16-row Cr block at column 8 of the scratch block needed 16 samples of slack for the 8-bit average's
whole-row reads. Callgrind (as above) counts -2.5% on `h264-10bit-b`, -2.4% on `h264-422-b`, -1.7% on
`h264-422-10bit-b` and +0.02% on `h264-b-pyramid`; the thin wrappers it goes through (`PredictLumaBlock`,
`AverageBlock`, the chroma pair) needed `AggressiveInlining`, which the AOT compiler otherwise skipped (+0.36% on the
8-bit stream before). Under the JIT (perf as above, six runs each) the partition functions' samples fell from 0.055 to
0.022 of the untouched set on `h264-10bit-b` and from 0.073 to 0.040 on `h264-422-b`, in every run: about 1 to 1.3%
of the frame, the issue's ceiling for this step.
MBAFF frames and field pictures last: the same path took them too (`PredictPairsFast`, out of line so that frames
inline only theirs), with the place of `PartitionPlace` split in two (the reference position before the waits,
the output offsets after them: computed before, they stayed live across the waits' calls and cost frames 0.08%),
the chroma field offset, and a field macroblock's reference index halved for the explicit weights. The two
functions are compiled per layout (`FrameLayout`, `PairLayout`, type arguments the JIT folds as it does
`TPixel`): with `_pairSlots` tested inside, frames counted +0.16%. Callgrind (as above, against main after #372's
inlining): -2.21% on `h264-mbaff-default`, -3.41% on `jm-paff-b`, -1.41% on `h264-422-mbaff-default`, +0.07% on
`h264-b-pyramid` and +0.05% on `h264-10bit-b` (spread over the callers, no function standing out). Under the JIT
(perf as above, six runs each; the changed set `PredictPartitionGeneral`, the fast path, `PredictComponent`,
`Weighting`, `LumaPlace`, `ChromaPlace`) the partition functions fell from 0.224 to 0.196 of the untouched set on
`h264-mbaff-default` (every branch run below every base run) and from 0.191 to 0.137 on `jm-paff-b`: about 0.6 and
1.4% of the frame.
The chroma filter's row helper (`Across`: one load, the pairing shuffle and `pmaddubsw`) was a call of its own under
the JIT, once a row of every chroma block, its vector arguments with it (2.1% of a 1080p frame by perf, by itself);
it is now inlined (`AggressiveInlining`). On the first 360 frames of the Sintel trailer at 1080p (libx264 High, B
pictures; docs/notes/h264-1080p-scaling-2026-11.md) the chroma functions (`PredictChromaPair`, `PredictChroma`,
`Across`) fell from 0.93 to 1.00 of the untouched set (`FilterMacroblock420`, `HalfHorizontal`, `HalfVertical`) to
0.74 to 0.77 (perf, six runs each, the order alternating, every branch run below every base run): from 8.5 to 6.7% of
the frame, about 1.7%.
Weighted prediction's 8-bit kernels: bi-prediction (`WeightBoth`, explicit and implicit weights) widened both
predictions to 32-bit lanes and took two 32-bit multiplies (`pmulld`) and an add for four samples, then clamped with a
minimum and a maximum. With SSE2 the two predictions' samples are now interleaved as 16-bit words, so that one
`pmaddwd` against (w0, w1) gives p0 w0 + p1 w1 for four samples, exactly (samples to 255, weights -128 to 128), and the
clip to 0..255 is the saturating packs (`packssdw`, then `packuswb`), as FFmpeg's does; blocks up to 8 wide take only a
row's first half. One-list weighting (`WeightOne`) clips with `packuswb` too. `VectorWeights_MatchReference` checks
both against the definition (a wrong shift fails it). On the same 1080p frames the weighting kernels fell from 0.27 to
0.32 of the untouched set to 0.17 to 0.19 (perf, six runs each, the order alternating, every branch run below every
base run): from about 2.6 to 1.6% of the frame.
The luma 6-tap filter across (`HalfHorizontal`, and `Center`'s first pass) loaded each row six times, at samples -2
to 3, widened every load to 16 bits (24 widenings a 16-wide row) and summed the taps there. With SSSE3 it now takes
one 16-byte load for each half of a row: shuffles pair its samples as (E, F), (G, H) and (I, J), and `pmaddubsw`
multiplies and adds each pair with (1, -5), (20, 20) and (-5, 1); no pair or sum leaves 16 bits (-2550 to 10710), so
the sums are exact. A row's second half loads from sample 3, so the furthest byte read is the one the filter already
read (sample 18). The half-sample rounding clips by `packuswb` and `Center`'s 32-bit sums by `packssdw` and
`packuswb`, instead of a minimum, a maximum and a narrowing. `FastLumaAndChroma_MatchReference` fails with a wrong tap
weight or a wrong offset for the second half. On the same 1080p frames the luma functions (`PredictLuma`,
`HalfHorizontal`, `HalfVertical`, `Center`) fell from 0.83 to 0.90 of an untouched set (`FilterMacroblock420`,
`PredictChromaPair`, `Cabac.ResidualBlock`) to 0.73 to 0.77 (perf, six runs each, the order alternating, every branch
run below every base run): from about 12.2 to 10.6% of the frame.
The chroma filter's row loop (`BilinearRows`) now takes the block's width as a type argument, so the row store is
chosen once a block rather than by a switch every row, steps its source and output down by a row instead of
multiplying, and narrows by one `packuswb` (the rounded sums are 0 to 255) where `Vector128.Narrow` took three
instructions: 15 instructions a row, about 25 before. Callgrind (Native AOT, as above) counts 19.30 against 19.66 M
instructions a frame on the first 360 frames of the 480p Sintel trailer (-1.8%). The time gained is smaller: the
chroma functions fell from 0.70 to 0.81 of the untouched set (`FilterMacroblock420`, `HalfHorizontal`,
`Cabac.ResidualBlock`) to 0.67 to 0.73 on the 1080p frames (perf, six runs each, the order alternating, lower in every
pair), about 0.5% of the frame: at 1080p chroma's time is mostly reference reads and per-block setup, not the loop.
Spatial direct's colZeroFlag (8.4.1.2.2) read each 8x8 block's co-located motion through `CoLocated`, which handles
every layout (field pictures, MBAFF, frames over field pairs) and returns the reference's Id, parity and vertical scale
as well, all of which colZeroFlag ignores. `ColZero` now reads a frame over a frame (no MBAFF, the co-located picture
not coded as fields: the macroblock at the same address, no rescaling) straight from its arrays, after the same wait
for the co-located motion; other layouts still go through `CoLocated`. Widening its vector range by one fails 144
conformance tests. On the 1080p Sintel frames spatial direct's functions (`DirectMotion`, `CoLocated`, `ColZero`) fell
from 0.23 to 0.26 of an untouched set (`FilterMacroblock420`, `HalfHorizontal`, `Cabac.ResidualBlock`,
`PredictChromaPair`) to 0.21 to 0.23 (perf, six runs each, the order alternating, every branch run below every base
run): about 3.15 to 2.75% of the frame.
Tried and dropped (2026-11-11): the luma filter's vertical passes. `HalfVertical` with its six rows sliding down
already widened (one row widened a row instead of six), and `Center`'s vertical pass by two `pmaddwd` a half, (outer,
middle) by (1, -5) and (inner, 512) by (20, 1), then the saturating packs. Bit-exact, but callgrind (Native AOT, the
480p Sintel frames) counted 19.14 against 19.23 M instructions a frame (-0.5%), and perf put `HalfVertical` and
`Center` at 0.25 to 0.27 of an untouched set against 0.26 to 0.30 on the 1080p frames, lower in five pairs of six:
about 0.3% of the frame, not worth a second loop in `HalfVertical`.
The deblocking filter's uniform-motion test (`HasUniformMotion`, for every inter macroblock without luma coefficients)
checked both lists' reference indices and motion vectors, so in P pictures it read list 1's: arrays cleared at the
picture's start and never written since, a cache miss each by the time a row is deblocked. A list whose four handles
are 0 is used by no partition (a used list always has a picture's handle, from `StoreMotion` or concealment's guess),
so it still holds the reset values and is uniform without them; the test now skips it, and the bS paths already
ignore such a list's vectors (`MotionStrength`). On `h264-bench-720p.mp4` (CAVLC, P) the function fell from 0.061 to
0.070 of an untouched set (`Cavlc.ReadResidualBlock`, `FilterMacroblock420`, `PredictLuma`, `HalfVertical`) to 0.020
to 0.025 (perf, six runs each, the order alternating, every branch run below every base run): from about 1.9 to 0.7%
of the frame. On `h264-high-default.mp4` (B, 320x240, in cache) it moved by under 0.1% of the frame.
Each picture cleared both lists' motion arrays (motion vectors, reference indices and ids, the decoder's handles) when
it began: about 1.15 MB a 720p picture with the coefficient counts and modes, list 1's 0.37 MB of it. P and I pictures
never write list 1 (only B slices do; concealment takes list 1 motion only from neighbours a B slice decoded), so the
picture that owns the arrays now notes whether a B slice wrote them since their last clear (`Picture.List1Touched`, on
the frame or colour plane its field views share), the decoder the same of its handles, and `ResetInter` clears list 1
only then. Two mutation entries break the markings. On `h264-bench-720p.mp4` the clears (libc's `memset` and
`ResetInter`) fell from 0.078 to 0.090 of an untouched set (`Cavlc.ReadResidualBlock`, `FilterMacroblock420`,
`PredictLuma`, `HalfVertical`) to 0.050 to 0.056 (perf, six runs each, the order alternating, every branch run below
every base run): about 0.9% of the frame. `h264-high-default.mp4` (I, P and B) moved within its runs' spread.
Mispredicted branches in the residual readers (2027-01-01). `Cabac.ResidualBlock` took 22.8% of a 720p libx264 default
stream's time for 13.5% of its instructions, and callgrind's branch predictor (`--branch-sim=yes`, Native AOT) gave it
28% of the frame's mispredicts, about 118,000 a frame; `Cavlc.ReadResidualBlock` 21% of `h264-bench-720p.mp4`'s, about
40,000. Counted by instruction (`--dump-instr=yes`), the coefficient signs stood out: a branch each, wrong every other
time (11% of the CABAC reader's mispredicts, 16% of the CAVLC one's), as they must be for random bits. Signs are now
masks (`Cabac.BypassSign`; the low bit of levelCode), and CAVLC writes the three trailing ones whatever their number and
takes suffixLength's step by arithmetic, from the magnitude before its sign rather than `Math.Abs` after it.
Against main (`compare.yml`, seven samples, medians of 7 interleaved runs) the steady frame came to 0.969 to 0.983 on x64
(a Xeon 6975P-C) and 0.981 to 0.993 on ARM64, `h264-high-motion.mp4`, mostly residual, to 0.919 and 0.954; all fourteen
lower. `CabacTests.ResidualBlock_ReproducesEncodedLevels` checks the CABAC reader on random blocks.
Tried and dropped with it: the significance map's decisions without branches too (`DecideEven`: the MPS or LPS choice,
the transition and the renormalization by masks), for significant_coeff_flag alone, whose outcome is mispredicted 42% of
the time, where November's branchless `Decide` (docs/notes/h264-speed-gap-2026-10.md) took every decision. On top of the
above, `compare.yml` put the steady frame of five CABAC samples at 0.983 to 0.993 on x64 (a Xeon 8573C) but 0.998 to
1.034 on ARM64, the slowest the stream with the most residual (`h264-high-motion.mp4`).

## Opus

`OpusDecoder` (ManagedCodecs.Opus), all three modes: CELT, SILK and hybrid (docs/decisions/2026-11-29-opus-decoder.md).
Conformance as RFC 6716 defines it (6): the output within `opus_compare`'s thresholds of the reference decoder's, and
the range decoder's final state after each packet equal to the encoder's.

- **RFC 8251's test vectors** (`OpusVectorTests`; samples/opus/, tools/opus-vectors.sh): all twelve. 01, 07 and 11 are
  CELT only (2.5 to 20 ms, every bandwidth, mono and stereo, packets of every code, padding); 02, 03 and 04 SILK only
  (narrowband, mediumband, wideband; 10 to 60 ms, mono and stereo); 05 and 06 hybrid (super-wideband and fullband);
  08 and 09 SILK then CELT; 10 CELT and hybrid in turn; 12 SILK and hybrid in turn. Every packet ends at the encoder's
  final range and each passes `opus_compare` (01, 07, 11: 99.9, 99.8 and 99.8%, where RFC 6716's own decoder scores
  99.8, 99.6 and 99.7). SILK is integer and its resampler the reference's, so 02 to 04 are the `.dec` reference bit
  for bit, as are vector 12's 386 SILK packets before its first hybrid one; the others within one 16-bit step of it
  (with intensity stereo's phase shift, as libopus decodes).
- **RFC 6716's encoder's bitstreams** (samples/opus-rfc/, tools/make-opus-rfc-samples.sh, committed): silent frames at a
  constant bitrate, 24 kbit/s stereo, and a stereo-mono-stereo splice with the reference decoder's output: final
  ranges, and the splice within one step. A SILK splice (60 ms stereo packets with mid-only frames, 20 ms mono ones at
  the same internal rate, stereo again), and SILK with 18 of 302 packets lost (alone and in runs, three where the level
  falls): final ranges, and the reference's output bit for bit, its concealment, comfort noise and the glue into the
  next good frame included. In-band FEC: libopus's SILK with LBRR frames (20 ms mono narrowband, 20 ms stereo
  wideband, 60 ms mono wideband), 26 of 236 packets dropped, decoded as `opus_demo -inbandfec` does (a packet behind;
  a lost packet from the next one's LBRR frames, `OpusDecoder.Recover`): the reference's output bit for bit
  (`FecMatchesTheReferenceDecoderExactly`). CELT with 26 of 502 packets lost (20 ms stereo, 10 ms mono; alone, in pairs,
  in runs of eight) and hybrid with 12 of 101, against the reference decoder with RFC 8251's decoder fixes (RFC 6716's
  lacks 8251 9's hybrid folding, so differs on lossless hybrid frames too): CELT's concealment is the reference's (the
  last pitch period through an order-24 linear prediction for four losses, then noise; noise in hybrid), float like the
  rest of CELT. Hybrid is within one step throughout; CELT outside the lost packets too, and each lost one at least
  30 dB from the reference's (measured 38 dB and up: the prediction amplifies the history's last-bit differences; the
  fading overlap before it, 0 to 3 dB) (`CeltConcealmentFollowsTheReferenceDecoder`). Mode switches without a
  redundant frame (4.5.2, not normative; the RFC's encoder writes one at almost every switch, so CELT, SILK and hybrid
  streams spliced every 100 ms): into and out of CELT at 20, 10, 5 and 2.5 ms, from SILK and from hybrid, against the
  same reference. Into CELT, from SILK's concealment, within one step; out of CELT the first 5 ms come from CELT's
  concealment, at least 40 dB from the reference's (measured 49 dB and up), the rest within one step
  (`SwitchesWithoutARedundantFrameFollowTheReferenceDecoder`).
- **libopus** (`OpusConformanceTests`): 38 samples, of libopus (lowdelay, CELT only; voip, SILK: each bandwidth, 10 to
  60 ms, stereo with mid-only frames, LBRR, a switch to CELT with a redundant frame; voip at hybrid rates, fullband and
  super-wideband, 10 and 20 ms, switching to CELT; Ogg files: mono, stereo, 120 ms packets, 5.1 and 7.1, the 5.1 one
  also in Matroska and MP4) and FFmpeg's own encoder, whole and with the pre-skip dropped, within one 16-bit step of
  libopus's output (its values are 16-bit: every difference measured 2^-16, their rounding, plus about 1e-7). The
  multichannel files show the channels in FFmpeg's order (WAVE's), each its own tone.
- **Ambisonics** (RFC 8486; `OpusConformanceTests` too): family 2 from FFmpeg's libopus encoder (`-mapping_family 2`:
  first order, first order with the non-diegetic pair, third order, 16 channels) and family 3 from libopusenc
  (projection: first order, with the pair, second and third order; committed in samples/opus-ambisonics/, as FFmpeg's
  encoder writes no family 3), each channel its own tone. The references are libopus's own float output
  (tools/opus-ambisonics-decode.py, its multistream and projection decoders through ctypes), not FFmpeg's: FFmpeg 6.1
  can't open family 3 at all, and its libopus decoding reorders 3 to 8 ambisonic channels as Vorbis's speakers (the
  6-channel sample's channels came out in 5.1's order). Every sample within 4.2e-7 of it (one 16-bit step is the
  tolerance), a third to a half of the values equal. By hand-made heads (`OpusUnitTests`): the demixing matrix's
  layout (a column a stream channel, Q15) on known weights, family 2's channels in ACN order unreordered, and channel
  counts that aren't (n + 1)² or 2 more, a mapping table or a matrix cut short, refused as malformed. Played
  (`DownmixTests`, `AudioPlayerTests`): two cardioids facing left and right, (W ± Y) / 2, the non-diegetic pair added;
  FFmpeg has no rule to check it against (its resampler refuses ambisonic layouts). Not checked: orders above third
  (up to 14 and 227 channels are taken), a file from another encoder.
- **Multistream** (`OpusUnitTests`): a self-delimited stream (RFC 6716 Appendix B) in codes 0, 1 (CBR) and 2 before a
  second, each output channel what its stream decodes to alone, a channel mapped to 255 silent; family 255 and more
  than eight channels in family 1 refused by name, malformed mapping tables and unequal or missing streams
  refused as malformed. Played (`DownmixTests`), 5.1 and 7.1 come out as FFmpeg's `-ac 2` downmixes libopus's
  output, within one 16-bit step times the downmix's weights.
- **Coverage** (`OpusUnitTests`): each sample reaches what it is named for, and the samples and vectors together every
  tool the decoder counts (SILK's bandwidths, signal types, mid-only and LBRR frames, hybrid and redundant frames among
  them); the
  packet framing and RFC 6716's malformed packets (3.4); the PVQ index as a bijection on small codebooks, and the
  codebook sizes made once (every V(N,K) that fits 32 bits) against their recurrence; the FFT against its definition;
  SILK's LPC synthesis (64-bit products, straight-line) against the RFC's macros on random input, bit for bit;
  malformed and cut packets end in `InvalidDataException`.
- **SILK's parts** (`SilkUnitTests`): the fixed-point steps against 64-bit arithmetic, the approximate divisions,
  logarithms and square root within their error, NLSF stabilization's spacings, the stability test on known filters,
  every stabilized NLSF vector a stable filter, the resampler's gain.
- **Tables** (`CeltTablesTests`): the band edges and the static allocation, extracted from the RFC's code, against its
  prose Tables 55 and 57. SILK's tables are written by `tools/opus-silk-tables.py` from the same code; the bit-exact
  vectors check them.
- **Mutations**: Matroska's codec delay, the silence flag, anti-collapse, the phase shift, dual stereo's end at the
  intensity band, a mono frame's energy prediction after stereo; SILK's side channel reset after mid-only frames, the
  side frame's coding after a skipped one, the resamplers at mono-stereo switches, LBRR frames read past, and decoded
  for FEC (read, no redundant frame read, the stereo predictors and mid-only flag, the side's own LBRR frame, an LBRR
  frame's coding), the fade into
  a redundant CELT frame and the CELT state kept after it; hybrid's missing post-filter, its redundant bytes off the
  range decoder's end, RFC 8251 9's folding, the silent CELT frame at hybrid to SILK; SILK concealment's bandwidth
  expansion, glue, comfort noise and forgotten gain clamp; CELT concealment's choice of noise or pitch, the noise's
  energy decay, the pitch period's fade and decay, the energy limit, TDAC and the loss count's reset; the switch
  without a redundant frame into CELT and out of it, its fade after 2.5 ms and in a shorter frame, each caught.
- **Playback** (`MediaPlayerTests`): Opus in Matroska plays as the decoder decodes it; AC-3 is named as skipped.
- **Not checked**: the band energy cap of RFC 8251 8 and SILK's wrap-around guards of RFC 8251 6 and 7 (no valid stream
  reaches them); more than two channels.

### Performance notes

Timed against libopus itself (Ubuntu's 1.4, `opus_decode_float` packet by packet from a small C harness, best of five
loops) rather than `ffmpeg -benchmark`, which took 0.42 to 0.50 s for a minute of Opus, SILK or CELT, where libopus's own
decoding takes 0.04 to 0.08 s: the rest is FFmpeg's. Six 60 s libopus streams (2026-12-24, a 4-core cloud VM, mcdec's last loop of 10, medians of five
interleaved runs), microseconds a 20 ms packet:

| Stream | Before | Now | libopus |
|---|---|---|---|
| CELT stereo 128 kbit/s | 139.0 | 49.1 | 26.8 |
| CELT stereo 64 kbit/s | 116.8 | 41.7 | 22.8 |
| hybrid then CELT, fullband stereo 32 kbit/s | 133.4 | 57.3 | 30.8 |
| hybrid then CELT, super-wideband mono 24 kbit/s | 68.1 | 30.6 | 16.4 |
| SILK then CELT, wideband stereo 24 kbit/s | 84.3 | 41.9 | 20.3 |
| SILK wideband mono 16 kbit/s | 23.7 | 20.2 | 12.1 |

What it took, by perf: the FFT was 33 to 43% of every CELT frame, a recursion down to single points with an O(p^2)
combine; now iterative, digit-reversed by a table and radix-2, 3, 4 and 5 butterflies, the MDCT's pre-rotation writing
straight into that order. The PVQ codebook's V(N,K) table was built per band (9%); now once. The post-filter ran its
taps with both gains 0 (most CELT frames of noise-like music); it returns as libopus does. De-emphasis decayed into
subnormals in silence (12% of the hybrid stream); 1e-30 a sample keeps it out, as libopus adds, and a stereo frame's
two channels share one loop. SILK's LPC synthesis computes SMULWB as one 64-bit product, which is exact (13% of the
SILK stream). A second round: the FFT's twiddles stored per factor in the order its butterflies read them (they were
strided reads across one table) and the MDCT's post-rotation and de-shuffle in one pass, the output the same bits;
`compare.yml` on GitHub's runners (bench.py's Opus samples, medians of 7 interleaved runs, mcdec's last loop) put CELT
at 0.942 (x64) and 0.948 (ARM64) of the time before, hybrid at 0.964 and 0.957, SILK unchanged. Tried and dropped, no
change by perf: stopping the PVQ index's conversion at its last pulse, a branchless sign there, `[SkipLocalsInit]` on
the MDCT and bounds-check-free mirror loops in it. A third: a packet's working buffers (CELT's bands, spectrum and
MDCT output, SILK's samples, the interleaved output) kept by the decoder and cleared for each use rather than
allocated, and a mode switch's fade buffers allocated only at a switch: a stereo packet allocates 7.9 kB (the frame it
returns) instead of 37 to 48 kB, and on a 4-core cloud VM (6 pairs interleaved, medians) CELT took 0.93 of the time,
hybrid 0.94 and SILK stereo 0.93, the allocator's and collector's share. A fourth: Vector128 where it is
accelerated, every lane computing the scalar expressions without fused multiply-adds, so the same bits (tests compare
the two on random input, wide values included): the FFT's radix-2, 3 and 4 butterflies two consecutive k at a time
(two complex points of a row fill a vector; radix 5 runs at q = 1, with nothing to pair), the MDCT's post-rotation
two points at a time, front and back paired so that each pair's results fill the other's odd slots; and the window's
two plain mirror loops, which run in the same direction, as copies. By perf's shares the MDCT and FFT went from about
22% of a CELT frame to 15.5%. What is left, on the 128 kbit/s stream: the PVQ index's conversion 12% (a dependent load
and an unpredictable branch a coordinate, as in libopus's), band decoding 9%, the MDCT's pre-rotation (a scatter into
the FFT's order) about 5%, radix 5 3.5%; on SILK, synthesis and the resampler's interpolation (already about 9 cycles
an output sample).

## AAC

AAC LC: channel configurations 1 to 7 and program config elements (1 to 8
channels), all window sequences and shapes, M/S, intensity, PNS, TNS. Both decoders are floating
point, so the tests compare values: they require 2^-17 (about 7.6e-6) and measure at most 4e-7 (4.8e-7 on the real
films).
Pulse data, which FFmpeg's encoder never writes, comes from a stream written by its syntax (`aac-pulse`,
`tools/make-aac-pulse.py`: one to four pulses a frame, some on zero quantized values), decoded by FFmpeg as the
reference. M/S set in a band both
channels of a pair fill with noise (which FFmpeg's encoder never writes, the FDK encoder does: aac-fdk-pns-ms) is the
spec's correlated noise, the right channel reusing the left's random vector; FFmpeg gives the right channel noise of
its own, and so does this decoder, on purpose (correlated, the sample was up to 3e-2 off).
Priming before the edit list's start is trimmed (`Packet.SkipSamples`); like FFmpeg, the
padding in the last packet is not. FAAC signals its encoder delay nowhere but in its name, "libfaac" and a version as text in its first
frame's fill element: FFmpeg then drops the first 1024 samples, and `Decode(Packet)` does too, unless the container says
what to skip (aac-faac-delay: FFmpeg's encoder name rewritten to read as FAAC's, `tools/aac-encoder-name.py`; Blender's
Sintel trailer, from FAAC 1.26.1, matches FFmpeg once it is dropped).

A program config element (channel configuration 0) comes out in FFmpeg's order. When it places every channel on a
speaker (a front centre first and front pairs from the centre outward, as the spec lists them; a side pair; back pairs
from front to back and a back centre after them, as the FDK encoder writes them and FFmpeg reads them; an LFE), FFmpeg
names the layout and outputs WAVE order:
aac-fdk-pce (the FDK encoder's 5.1, as configuration 6) and aac-pce-front (two front pairs, the outer one first).
FFmpeg's own encoder lists the front pair before the centre and codes the LFE as a side channel, and FFmpeg outputs
those layouts as listed (aac-pce-8ch, aac-adts-pce). The rule was checked against FFmpeg on all 28 layouts its encoder
writes with `-aac_pce 1` (up to 16 channels) and on the FDK encoder's PCEs for 1 to 8 channels (configuration 0 forced in a copy of
its tree; the 7.1 rear-surround and front-centre modes write one anyway); `ProgramConfigTests` holds the shapes,
and the ones no encoder at hand writes, which keep the listed order.

The IMDCT (`Imdct`: pre-twiddle, complex FFT of 512 or 64, post-twiddle and fold) runs in single precision, four floats
a vector, its twiddles computed in double and rounded once (#343, 2026-11-07). Against FFmpeg the largest difference
went from 4.2e-7 to 4.0e-7 on the samples (one sample's largest fell, the others' stayed or rose by up to half; the RMS rose by
about 30%, to 4.7e-8 at most) and from 3.6e-7 to 4.8e-7 on the five real films with AAC (Sintel's trailer, Elephants
Dream, Caminandes 2, both Big Buck Bunnies), against a bound of 7.6e-6; HE-AAC's comparisons pass as before. The tests
keep the definition in double (`InverseReference`): the float IMDCT is within 2e-6 of each block's peak of it, and
its vector loops give the scalar ones' floats to the bit. In double, two a vector, the IMDCT had taken 41% of
`aac-5.1.mp4` on the ARM64 runner and 31% on x64 (`profile.yml`, before #339 fused its bit reversal with the first
stage); a first float version took about 25% of the old time on ARM64. The float FFT fuses them too, and runs its
second stage in vectors (two groups of four, split and joined by 64-bit zips). `compare.yml`, steady frame against
#339's double version: 0.85 stereo, 0.87 5.1, 0.98 HE-AAC 5.1 and 0.99 HE-AAC v2 on ARM64; 0.90, 0.95, 0.98 and 1.00
on x64. The QMF windowing in float (HE-AAC, below) had barely moved its share; here the gain is real on both
runners, largest on ARM64.

Spectral data is read through packed tables (#341): one lookup a codeword gives its length, its values and how many
sign bits follow, one read takes all the signs, the values go straight into the quantized spectrum, and the reads go
through a 64-bit cache (`AacBitReader.Cursor`, as H.264's CAVLC one) that reads past the end as zeros, the unit's end
checked when it is committed. `SpectrumHuffmanTests` compares it with the reader by the definition (kept as
`Huffman.ReadSpectrumByDefinition`) on random bits for every codebook, truncated units and long escapes among them.
The benchmark samples (low-bitrate tones) barely reach this code; on real films' AAC it was the largest stage:
Elephants Dream's 192 kbit/s stereo spent 31% of its decode there by perf, 16% after, and decodes 21% faster (median
of 10 interleaved runs each, 1177 to 925 ms for its 11 minutes once warm; Sintel's trailer, 127 kbit/s, 14% faster).

Inverse quantization was then the largest stage (34% of Elephants Dream's decode by perf): a call a nonzero value, not
inlined, reading the static 4/3-power table (a class-initialization check each time under tiering off) and the sign
by a branch, after a branch on zero that dense spectra mispredict. `AacDecoder.InverseQuantize` does a band in one
loop without branches: the magnitude's power times the gain, the sign bit then set (negating before or after the
product gives the same bits), zero giving +0. `DequantizeTests` compares it with the definition bit for bit. About 7%
of the decode by perf after; Elephants Dream decodes 29% faster, Sintel's trailer 26% (median of 10 interleaved runs).

**Tried and dropped: a leaner spectral entry and two codewords a refill.** Spectral reading is then a quarter of a
film's AAC decode (docs/notes/aac-stages-2026-11.md has its instruction and misprediction counts). This change made
three moves at once:
- **64-bit table entries:** the bits to consume (codeword and signs), each value as a signed byte, and each value's sign
  bit as its shift from the codeword's first bit. A sign became a shift, an arithmetic shift and a negation, with no
  running count of nonzero values, since negating a zero leaves it zero.
- **One refill check for two codewords:** at most 17 bits used before it leaves 40, two codewords with their signs of
  20 bits at most each (escapes refill on their own).
- **No bounds checks:** stores and table reads went through refs, after one check that a band is whole codewords.

It was bit-exact (the films' hashes, `SpectrumHuffmanTests`). On Elephants Dream (10 interleaved runs), branch / main
was 0.996 with a 10-bit first level and 0.97 to 0.98 with a 9-bit one, which halves book 11's first level to 4 KB. By
perf (three and four runs of each build, alternating), spectral reading's samples over those of the stages it does
not touch did not fall: medians 0.824 to 0.841 at 10 bits, 0.816 to 0.829 at 9. Likely (not measured), the pace is
set by a chain of dependent work rather than by the instruction count: each codeword's table read waits on the
previous codeword's length.

## HE-AAC (spectral band replication)

Samples from the Fraunhofer FDK encoder, committed in `samples/heaac/` (`tools/make-heaac-samples.sh`): stereo at
44.1 kHz, mono at 48 kHz, a coupled low-bitrate pair at 32 kHz, 5.1, ADTS (SBR signalled only by its data), HE-AAC v2
(parametric stereo), downsampled SBR, both together, and a stream with the header's second part (the encoder writes it only with settings other than
its defaults, so a patched copy makes it: 3 limiter bands an octave, -3 dB limiter gains, no frequency interpolation,
gains smoothed over time; without it, the other samples use 2 bands, 0 dB, interpolation and no smoothing). The config's signalling, both
backward-compatible (a sync extension after the core's config) and hierarchical (object type 5 first, a unit test),
and SBR data in the fill element after each SCE and CPE (none after the LFE). Every frame of every sample is read to
its last bit (an SBR payload leaves only its padding to a whole byte; changing how one field is read breaks that on
5 of the 6 samples), with every frame class, coupling, added sinusoids and parametric stereo data occurring. The
frequency tables follow the spec's formulas; its start and stop bands match the PacketVideo decoder's precomputed
tables, and the tables derived from every header a 44.1 kHz stream can send hold together (a unit test). The FDK
encoder's headers use bs_freq_scale 2 and 3 (3 in the low-bitrate pair): scale 1, and the linear master table of 0, are
checked only for consistency.
The QMF banks (32-band analysis, 64-band synthesis) run on complex FFTs of 32 (the analysis's real input packed two
values a point; the synthesis as two DCT-IVs), in single precision between windows in double, compared on random input
with the spec's sums in double (kept in the tests as `QmfAnalysisReference` and `QmfSynthesisReference`; within 2e-6
of the slot's peak, measured 1e-7 to 3e-7), and the FFT with the DFT's. Analysis followed by synthesis with
the upper 32 bands empty, SBR's output where it adds nothing, gives the core's signal at twice the rate: unit gain
across the core's band to the window's ripple (about 1e-3; the bank is nearly, not perfectly, reconstructing), a delay
of 578 output samples, and no fractional delay (unit tests; reading samples in the wrong order, the window's odd taps
or a kernel offset by one breaks them). The kernels' cos and sin are computed without Math.Cos and Math.Sin, whose
last bits differ between .NET and WebAssembly's runtime, which the HF generator's prediction can magnify.
The vector paths (the QMF transforms, the HF generator's covariances and patch filter, the gains, noise and
sinusoids added to the high band and their smoothing over time, the parametric stereo hybrid filters, all-pass links (QMF bands and hybrid sub-subbands), transient detector's smoothing and mixing) do each lane's arithmetic in the scalar loop's
order, without fused multiply-adds, and add noise under a mask rather than as zero, so a negative zero stays: each is
compared bit for bit with its scalar loop on random input (`Fft_MatchesTheDftAndScalarExactly`,
`VectorTransforms_MatchScalarExactly`, `SbrCovariances_MatchScalar`, `SbrFilterPatch_MatchesFormula`,
`SbrApplyGains_MatchesScalar`, `SbrSmoothGains_MatchesScalar`, `PsAllPassRow_MatchesScalar`, `PsAllPassRow_Hybrid_MatchesScalar`, `PsHybridFilter_MatchesScalar`,
`PsSmoothPeaks_MatchesScalar`, `PsMixGroup_MatchesScalar`), and each speed change left every sample's output the same
to the bit, but the transforms' single precision (below), which moved it by design. Parametric stereo's (#383): the hybrid filters run four sub-subbands a lane each (their
tables laid out by tap), the detector's smoothing four parameter bands, and the hybrid sub-subbands go through the
all-pass row the QMF bands take (20 bands' unused 4 and 5 with them, zero in and zero out); its band powers stay
scalar, each a sum in subband order. By perf (six runs each, the order alternating, normalized by
the IMDCT, Huffman decoding, the covariances, the gains, dequantization and the QMF banks) parametric stereo fell 19%
on `heaacv2-stereo.mp4` (about 6% of the frame) and 27% on `heaacv2-34.mp4` (about 11%); the wall clock agreed (steady
0.934 on `heaacv2-stereo.mp4`, 5.1 HE-AAC, without parametric stereo, 0.999; ten interleaved runs).

Decoded output (`SbrConformanceTests`) against FFmpeg's (name.sbr.f32: at the SBR rate; MP4 without the 2048 samples of
encoder delay its iTunSMPB tag gives, which the demuxer reads as FFmpeg's does when there is no edit list; mono in
stereo, as FFmpeg's decoder makes it, with both channels equal; this decoder keeps a mono stream without
parametric stereo mono, one channel and an MP4 track reporting one, by the owner's choice, and the test compares that
channel with FFmpeg's left one). heaac-edit.mp4 is the 44.1 kHz sample remuxed by
FFmpeg, whose muxer writes that delay as an edit list instead, in the SBR rate's timescale: an MP4 track whose config
signals SBR reports the SBR rate, as FFmpeg's does, so the edit's samples count the decoder's output (at the core's rate
half of them would be skipped). The 5.1 sample's LFE, which has no SBR data and so
goes through the QMF banks alone, agrees to 2e-7: the banks, the 578-sample delay and the 6 time slots the high band
lags the analysis by are right. The SBR channels agree to about 1e-6 in most frames but differ by up to about 5e-3 of
the signal's peak in some: FFmpeg's single precision, not a different formula. The HF generator's prediction solves a
2x2 system per subband that is nearly singular where the subband holds one sinusoid, as the samples' test tones make
it; computing the coefficients in single precision moves this decoder's output by as much, in the same frames (the
two differences' logarithms correlate 0.86 to 0.93 over the frames), and adding a little noise to the samples' tones
shrinks both. So the test bounds the largest difference at 1e-2 of the channel's peak and the mean one at 1e-4 (the
samples measure 1e-6 to 2e-5). Mutations show what that catches: 16 of 19 (smoothing weights reversed, noise added
under a sinusoid, the previous frame's transient ignored, unsmoothed chirp factors, sinusoids' alternating sign,
the noise table's step, no limiter, no boost, frequency interpolation inverted, the sinusoid band flag, sinusoids
starting an envelope late, balances not doubled, noise floor time deltas, the limiter's band merging, the second noise
floor) fail it; not caught: epsilon 1 in the gains (it matters only in near-silent bands), the prediction's 1e-6
relaxation, and dropping a last patch of fewer than 3 subbands (no sample's band layout leaves one). The samples are
checked to use what they are named for: filtering by the HF generator, cut gains, transient envelopes, sinusoids, and
in the header sample smoothing, no interpolation and its limiter settings.

Single precision, tried for speed and dropped (2026-11-06): the QMF banks' windowing (their sample history, windows
and sums of products) in float, each sum widened to double as it is stored. Every comparison with FFmpeg still passed,
the LFE's included; only `QmfTests`' bounds of 1e-6 against the banks' sums in double failed (3.5e-8 of a value of
162). But under the JIT the windowing's share of `heaac-5.1.mp4` fell only from 11.8 to 11.2% (six alternating pairs),
and the wall clock did not move: twice the lanes did not halve the work. The windowing stays in double.

The QMF transforms in single precision (2026-11-07): the analysis bank's rotation, FFT of 32 and output, the full
synthesis bank's two DCT-IVs (each a packing, an FFT of 32 and a post-twiddle) and the downsampled bank's FFT of 64,
four floats a vector, the windowed sums narrowed as they are read and v and the subband samples widened as they are
stored (`QmfSingle`). Against FFmpeg (whose SBR is single precision too) every sample's largest and mean differences
moved in their third or fourth digit at most (`heaac-stereo-low`'s second channel the most: mean 4.8e-6 to 5.4e-6, of
a bound of 1e-4); the 5.1 sample's LFE, through the banks alone, from 2.1e-7 to 2.4e-7 (bound 1e-6). By perf on the
hosted ARM64 runner the transforms took about 30% of `heaac-5.1.mp4`'s frame in double (the FFTs 17%, the DCT-IVs'
packing and output 7.8%, the analysis output 2.9%, the rotations and the rest 1.7%). The FFT alone in float, converting at its
edges, gave only 3%; with the data kept in float from the first rotation to the last output, `compare.yml` (steady
frame against the double banks) gave 0.90 on `heaac-5.1.mp4` and 0.93 on `heaacv2-stereo.mp4` on ARM64, 0.91 and 0.93
on x64 (AAC LC, which the banks don't touch, 1.01 and 0.99); the final code, against main with #363's gains in vectors,
0.91 and 0.94 on ARM64, 0.92 and 0.95 on x64 (AAC LC 1.01 and 1.00); and against main with #382's reorder from a
source (which the float FFT keeps) and #384, 0.91 and 0.94 on ARM64, 0.93 and 0.96 on x64 (AAC LC 1.00 and 1.02).
The profile after those (2026-11-08, perf of the JIT build, `heaac-5.1.mp4`, 1000 loops, `DOTNET_ReadyToRun=0`):
the windowing's `SumOfProducts` 11.0% (7.7 points in synthesis, 3.3 in analysis), the FFTs' vector stages 9.5%, the
full synthesis bank 4.9%, its pretransform 4.6%, the IMDCT 3.9%, the HF generator's covariances 3.6%, the core's
spectral data 3.5%, and nothing else above 3.3%; `SbrChannel.MoveOn`'s and `GenerateHighBand`'s clears 1.9% together.
No function holds waste of #414's kind (H.264, above), and the two largest already had their tries (single-precision
windowing, above; slots across lanes, below): left as it is.

The QMF transforms across time slots, one slot a vector lane, tried for speed and dropped (2026-11-07, #338). By perf
the transforms take about 24% of `heaac-5.1.mp4`'s frame: the FFTs' vector stages 8.3%, their bit-reversal and first
stage (scalar, from a copy) 5.0%, the DCT-IVs' packing 3.9%, the full synthesis bank's output stage 3.3%, the
analysis bank's 2.5%, the rotations 0.8% (the windowing, apart, 9.3%). Eight slots at a time, laid out by point then
slot, every FFT stage ran in whole vectors with its twiddle broadcast and the bit reversal folded into the transpose
in (the analysis bank's FFT of 32, and the synthesis bank's two DCT-IVs side by side in 16 lanes), bit-identical to the
slot-by-slot transforms (on random input, with AVX, with 128-bit vectors only and without intrinsics). It was slower: normalized by functions it
leaves alone (the IMDCT, Huffman decoding, the covariances, the gains, dequantization; perf, six runs each, the order
alternating) the frame took a median 5.7% more, and the wall clock agreed (steady +4 and +11% on two sets of ten
interleaved runs; `heaacv2-stereo.mp4` -1 and -4%). The FFT in lanes took as long as the slot-by-slot vector stages it
replaced (8.5% each): those are already full-width from a half-span of 4, so only the reorder and first stage (5%)
went, and the 4x4 transposes in and out cost more than that. The banks' neighbours keep the slots' own layout (the
windowing and the HF generator read by slot), so the transposes stay; built from 128-bit halves loaded from memory, one
unpack a row, they are as cheap as they get. Sixteen slots at a time was slower still (its scratch outgrows L1). The
code is on the branch `heaac-qmf-lanes-experiment`.
What did go (#338, after it): the one-slot FFT's reorder and first stage in vectors. The first stage pairs points m and
m + N/2, two runs of the input, so their sums and differences take vectors and each pair is stored zipped at its
bit-reversed place, where a scalar gather through the permutation table was; the DCT-IV's packing and the analysis's
turn write a scratch the FFT reads from (`QmfFft.Transform` from a source), so its copy of the input goes. Each value is
the same sum as before (then `VectorFft_MatchesScalarExactly`, at 32 points and from a source too). By perf
(`heaac-5.1.mp4`, six runs each, the order alternating, normalized as above) `ReorderFirstStage` fell from 0.29 to 0.17
of the untouched functions' samples and the QMF banks with it, about 2% of the frame; the wall clock agreed (steady 0.973,
`heaacv2-stereo.mp4` 0.980, ten interleaved runs). The single-precision FFT (above) keeps it, four points a vector, each pair one 64-bit
lane (`Fft_MatchesTheDftAndScalarExactly`, from a source too).

Downsampled SBR (the config gives SBR the core's own rate, 44.1 kHz in the sample's sync extension) runs as for twice
that rate, its frequency tables too (the sample's band runs from QMF band 9 to 23 of the 88.2 kHz grid), and
synthesizes only the lower 32 subbands, at the core's rate: 1024 samples a frame. The FDK encoder chooses it only for
AAC ELD; a copy of the tree with its HE-AAC default changed writes it. With parametric stereo the encoder also refuses
one rate (`sbrEncoder_IsSingleRatePossible`); a copy with that check changed too writes `heaacv2-downsampled`, built
without assertions (its PS analysis fails one in `schur_div` at one rate). That analysis isn't made for it and moves
the tones (sidebands 43 Hz apart around each, as FDK's own decoder hears them too), but the stream is valid: PS on the
32-band synthesis agrees with FFmpeg to 4.2e-7 at most, 4e-8 on average. The 32-band synthesis bank is the full one's kernel at every
other n, exp(i pi/128 (k + 0.5)(4n - 255)), with every other window coefficient: after the analysis bank it gives the
signal back with a whole-sample delay of 289 and a gain of 1 within 6e-3 (`QmfTests`, which also check it against its
sums). Its kernel, a quarter of a sample off the full bank's, is no DCT-IV, so it keeps its DFT of 64 points where
the full bank now takes two DCT-IVs of 64 (each an FFT of 32; until 2026-11-07, in double, `QmfTests` compared them
with the DFT of 128 they replaced, to 1e-12 of the peak). Reading the kernel as exp(i pi/64 (k + 0.5)(2n - 127)) instead delays it a quarter of a sample more, and misses
FFmpeg's output by 2e-2 on average, 14 to 17% of the signal at 3 to 6 kHz, below the high band. The sample agrees with FFmpeg to 3e-4 at most,
6e-6 on average, with noise under its tones, as FFmpeg's single precision in the HF generator needs: without noise, the
11 kHz tone that fills much of this narrower band left 7e-5 on average, in the frames where computing the prediction
in single precision moves this decoder's output (log correlation 0.91); with a third as much, 4e-3 at most on x64 and
1e-2 against FFmpeg's ARM64 build, past the bound.

Parametric stereo (HE-AAC v2, `PsProcessor`) follows the spec's baseline decoder, and FFmpeg's for the phase
parameters: the hybrid analysis filters on the
three lowest QMF bands (six slots of look-ahead from the SBR low band), decorrelation by a fractional delay and three
all-pass links (plain delays above QMF band 23), transient ducking, mixing procedure Ra or Rb with the matrices ramped
linearly over each envelope, and the hybrid synthesis; the right channel gets a QMF synthesis bank of its own. A mono
stream with it decodes to stereo (`Channels` is 2, from the config's object type 29 or sync extension, or, signalled
only by its data, once the first access unit is decoded), and an MP4 track signalling it reports two channels, as
FFmpeg's does (the ADTS demuxer can't tell and reports one; no sample is implicitly signalled v2). The v2 sample agrees
with FFmpeg's output to 3e-4, 3e-6 on average, with left and right differing by up to 1 (the stereo image is really
made). FFmpeg's PS runs in single precision too, but nothing here magnifies it as the HF generator does, so the mean is
held to 2e-5: a decay slope of 0.06 instead of 0.05 gives 1e-4 (within the SBR bound), a link's fraction 0.36 instead
of 0.347 7e-4, no transient ducking 2e-4 (and 8e-2 at most). The cos and sin of data-dependent angles (`PsMath`, a
two-part reduction by pi/2 and a series, checked against Math on random input) and the scale factors and ICC angles
(literals, matching libxaac's float tables to 6e-8) keep the output the same on WebAssembly; the phase factors are
checked against libxaac's. 10-band parameters map to the 20 bins as band b / 2 (no sample sends 10 bands). Mixing
procedure Rb (icc_mode 3 to 5) comes from a patched FDK encoder that writes its own parameters with icc_mode + 3
(`heaacv2-rb`, tools/make-heaac-samples.sh; every frame mixed by Rb, `PsRbFrames`), and matches FFmpeg as the Ra sample
does once rho is taken as at least 0.05, as FFmpeg takes it (without, up to 0.3 off; whether the spec says so is not
checked here, its text being out of reach). The phase parameters (IPD and OPD, ps_extension 0) come from another
patched FDK encoder (`heaacv2-ipd`): its writer for them, never enabled, sends phases of its own (non-decreasing over
the bands, moving from frame to frame), once three of its bugs are fixed (it writes the IID's 10 or 20 bands where the
phases have 5 or 11, leaves the enable bit out of the extension's size, and writes the extension only under a PS
header). They are applied as FFmpeg applies them (the spec's text out of reach): each of the lowest 11 bands' OPD and
IPD smoothed over the last three envelopes (unit vectors weighted 1/4, 1/2 and 1, normalized), h11 and h21 turned by
the OPD and h12 and h22 by the OPD less the IPD, the imaginary parts ramped as the real ones, from the previous
envelope's negated in the two sub-subbands of negative frequency (FFmpeg negates the start, not the end), and the band
count kept from the last header that enabled IID (FFmpeg's; the encoder's first phases come under a header without
IID, where FFmpeg reads none, `PsTests`). The sample agrees to 5e-4, 7e-6 on average; ignoring the phases, it is off
by its whole peak (0.6), and each of those rules moves it (`tools/mutation/mutations.py`). The codebooks are the FDK
encoder's code tables, which give FFmpeg's code lengths in canonical order.

34 bands (iid_mode or icc_mode 2 or 5) come from a third patched FDK encoder (`heaacv2-34`): it analyses 20 bands and
turns modes 2 and 5 into 10, so a copy widens its band arrays, writes 34 bands for those modes and maps each envelope's
20 values up by the decoder's 20-to-34 map, its header cycling every 8 frames through IID and ICC in (20, 20), (34, 34),
(34, 20) and (20, 34) bands; `heaacv2-34-ipd` adds the phases (17 bands in 34, 11 mapped to 17 where only ICC is in 34).
They are processed as FFmpeg processes them: a frame in 34 bands when either parameter is in 34 (the other mapped up:
10 to 34 by repeating, 20 to 34 by repeating with two bands averaged, rounded towards zero, `PsTests`), the five lowest
QMF bands split by a 12-band, an 8-band (a prototype of its own) and three 4-band complex filters, 50 groups over 34
parameter bands, the all-pass decay from QMF band 5; and a switch between 20 and 34 clearing the decorrelator (its
transient detector and every delay line), moving the last matrices to the new bands (20 to 34 repeated and averaged, 34
to 20 averaged) and clearing the phases' history. Two FFmpeg behaviours only the phases show: in 34 bands the phases'
imaginary parts start negated in groups 9 to 13 (libxaac negates 9 to 11, 5e-3 off on average), and above the phase
bands FFmpeg interpolates towards whatever its per-envelope slot last held (in 20 bands after 34, bands 11 to 16's
34-band values; zeroing them was up to 0.2 off); FFmpeg starts each frame from the slot the last frame ended on, which
equals the last envelope here unless a frame without phases changes the envelope count (no sample does). Both samples
agree to 3e-4, 5e-6 on average, with FFmpeg's 48 frames in 34 bands and 4 switches (`Ps34Frames`,
`PsLayoutSwitches`). The 34-band prototypes, groups, parameter bands and the phase factors of the centre frequencies
equal libxaac's tables (Apache-2.0). Its data is read (`PsData`): every
frame of the v2 sample to the end of its extension, less than a byte of padding left (the FDK encoder sends 20 bands,
fine IID quantization, ICC in 20 bands, no IPD or OPD; reading the envelopes' IID and ICC interleaved instead of IID
first fails it on the third frame). Its codebooks are enumerated from PacketVideo's decoding trees and checked to be
complete prefix codes. Time deltas across a change between 10 and 20 bands take the previous values at the other
resolution as PacketVideo does (no sample changes resolution; the phases the same between 5 and 11 bands, the 11th
from 0), and to or from 34 bands take band b as it was, as FFmpeg does (the 34-band samples send frequency deltas across
a change); extensions other than 0 are skipped.
## MP3

`Mp3Decoder` (MPEG audio Layer III, ISO/IEC 11172-3 and 13818-3, and MPEG-2.5) against FFmpeg's `mp3float`, sample by
sample: name.mp3.f32 is every packet decoded whole (an MP4 edit list ignored) and name.mp3.trim.f32 FFmpeg's default
output (the edit list's priming, LAME's 1105 samples, skipped in MP4; the end's DiscardPadding dropped in Matroska),
within 2^-17 (`Mp3ConformanceTests`). Both work in floating point, FFmpeg in single precision with a fast DCT, this
decoder in double by the definitions (the IMDCTs' sums, Annex A's synthesis), rounded at the end: measured at most
1.55e-6 (mp3-24k), 2.4e-7 to 1.1e-6 on the others, means 2e-8 to 2.4e-7. Each sample is checked to use what it is
for, by the decoder's statistics:

| Sample | Encoder | What |
| --- | --- | --- |
| mp3-joint | LAME, VBR | mid/side, the bit reservoir |
| mp3-320k | LAME, 48 kHz | the big-value tables with the most linbits |
| mp3-stereo | LAME | left/right stereo, count1 table B |
| mp3-mono, mp3-32k | LAME | mono; MPEG-1's third rate |
| mp3-transient | LAME | short, start and stop blocks |
| mp3-22k-transient, mp3-24k, mp3-16k | LAME | MPEG-2's rates (their scalefactors, one granule a frame), short blocks |
| mkv-mp3-8k-transient, mkv-mp3-11k, mkv-mp3-12k | LAME, Matroska | MPEG-2.5's rates; short blocks at 8 kHz |
| mp3-shine | shine | a second encoder; count1 quadruples read past their granule's end |
| mp3-cut | LAME, cut with `-c copy` | main data reaching back before the stream's start |
| h264-mp3, h264-mp3-mov, mkv-h264-mp3 | LAME | MP3 beside H.264 in MP4, a MOV sample entry and Matroska |
| mkv-mp3-intensity | LAME, rewritten | intensity stereo in every frame, long and short blocks, MPEG-1's last band |
| mkv-mp3-mixed | LAME, rewritten | mixed blocks: short, and the start and stop blocks around them |

`tools/mp3-rewrite.py` writes the last two from LAME's MPEG-1 joint stereo: it sets mode_extension's intensity bit
(the bands above the right channel's last value become intensity stereo, their positions its scalefactors), or
mixed_block_flag on whole switches to short blocks whose short blocks' first scalefactors have no bits (a mixed block
codes one band of them fewer, so the rest parses as coded). At the lower rates neither works: FFmpeg isn't the oracle
for their intensity stereo (below), and a mixed block there also moves region 1's start. A mixed start block followed by
a short block that isn't mixed (no encoder writes it, nor do the ISO streams) is left out: FFmpeg's output differs from
this decoder's in the two lowest subbands there, and it isn't settled which reads the spec right.

What the specs leave to the decoder follows FFmpeg, each with a mutation entry and the sample that shows it: a
granule whose main data lies before what the stream gave is skipped by its part2_3_length and comes out silent
(mp3-cut); a count1 quadruple that reads past its granule's end is dropped (mp3-shine). Region 1 of a short block's
big values starts after three short bands, 72 lines at 8 kHz (mkv-mp3-8k-transient: 36 there fails from the first
short block).

What no encoder at hand writes is covered by `Mp3UnitTests` against the spec's equations: intensity stereo (MPEG-1's
tan(is_pos pi / 12) ratios, position 7 illegal; the lower rates' io powers, a partition's largest value illegal; the
last long and short band taking the previous band's position; each short window's own bound), mixed blocks (long
subbands below line 36, 72 at 8 kHz, aliasing reduced only between the first two), and the CRC (CRC-16/CMS's check
value). Also there: every Huffman table is a complete prefix code decoding each codeword to its value, the cosines
(`ExactMath`, the same bits on every runtime) match Math.Cos and Math.Sin, and the IMDCTs and synthesis are their
definitions; a frame cut short gives the same samples as whole where its granules' data ends before the cut.
Not decoded: free-format bitrates, Layers I and II.

### The ISO/IEC 11172-4 streams

The compliance streams' Layer III ones (l3-compl, l3-he_32khz, l3-he_44khz, l3-he_48khz, l3-hecommon, l3-si,
l3-si_block, l3-si_huff, l3-sin1k0db, l3-test45, l3-test46, M2L3_bitrate_16_all, M2L3_bitrate_22_all,
M2L3_bitrate_24_all, M2L3_compl24, M2L3_noise, remuxed into Matroska) and their 16-bit reference output were decoded
once (2026-11-08; from minimp3's repository, not committed: their licence is not known). The spec's "full accuracy"
limit is an RMS difference below 2^-15 / sqrt(12) = 8.81e-6, which against a 16-bit reference is its rounding alone:
every stream meets it, granule by granule, but l3-si_huff and l3-sin1k0db, whose reference files don't line up with
their streams (FFmpeg and this decoder agree on both within 9e-6). They found three faults, fixed with a test or sample
and a mutation entry each:

- mixed_block_flag counts in start and stop blocks too: their two lowest subbands take the normal window (2.4.2.7).
  l3-si_block missed its reference by up to 3e-3 RMS a granule (and FFmpeg by 9e-3) while they took the block's own.
- Intensity stereo's last band (long 21, short 12), which has no scalefactor, takes the band below's position at the
  lower rates only where that band is in intensity stereo too; after a band the right channel codes a value in it is
  the centre (position 0, both channels alike), as minimp3 reads it. l3-test45 and l3-test46 missed their reference by
  1e-2 RMS in some granules otherwise. MPEG-1 copies band 20's position either way, as FFmpeg does: the centre there
  was up to 1.6e-2 off FFmpeg on mkv-mp3-intensity (whose left channel has noise up into band 21 for it), and no ISO
  stream this decoder takes settles it (l3-he_mode switches between mono and stereo, which it refuses).
- A frame cut short (l3-compl's and l3-sin1k0db's last) decodes as far as its granules' data is there, as FFmpeg
  decodes it, where it was refused.

FFmpeg's decoder (6.1) misses the reference on the lower rates' intensity stereo (RMS 4e-2 on l3-test45, 3e-2 on
l3-test46) where this one meets it: it is not the oracle there, and the unit tests check the equations instead.

### Speed

The definitions (2026-11-08) took 342 µs a frame (1152 samples) of Tears of Steel's MP3 (44.1 kHz stereo, its
12 minutes remuxed to MP4), 6.3 times FFmpeg's 54 µs (its user time, one thread), two thirds of it in the synthesis'
matrixing (2048 multiply-adds a time slot) and 13.5% in the long IMDCT. Both now give the definitions' bits with fewer
operations. The synthesis computes only the 32 rows of N the others follow from: row 32 - i is row i negated, row
96 - i is row i, row 16 is zero, exactly so in `ExactMath.CosPi`, which reduces each angle symmetrically. And both run
vectors across outputs (Vector128, two doubles each, on every runtime), each lane summing over k in the
definition's order, multiply then add (no fused multiply-add). The Unity build (netstandard2.1, no
System.Runtime.Intrinsics) keeps the definitions themselves. `FastFilterbanksGiveTheDefinitionsBits` compares V, the
synthesis' sums before rounding, and the IMDCT's outputs with the definitions bit for bit on random input of every
magnitude and silence; reversing the order of either vector loop's sum fails it, where comparing the float output alone
did not notice. 84 µs a frame now (2.4 s for the film against 9.6, the output's hash unchanged), 1.5 times FFmpeg's;
what is left is spread (perf: the synthesis 18%, Huffman decoding and requantization together 38%, the IMDCT 11%).

Then the Huffman decoding and requantization (2026-11-08), each the same integers and doubles as before (the output's
hash unchanged): 82 to 55 µs a frame, FFmpeg's 54 (medians of interleaved runs). Most of it was `Math.ScaleB`, a call
into CoreLib's precompiled code, once a band and window for 2^(q / 4): `RequantizeRun` and the anonymous CoreLib
address it called took 16% of the profile, 3% after. Requantization's q lies between -390 and 45, so a table of
`ExactMath.QuarterPowerOfTwo`'s values from -512 to 63 replaces it, computed outside (`QuarterPowerTableIsExactMaths`
compares them from -1200 to 400). The rest: the requantized value's sign and each line's sign bit without a branch on
the sign (random signs mispredicted every other one), the bit reader's peek one big-endian read where four bytes are
there rather than four bounds-checked ones, and only the lines above the last coded one cleared. Under ReadyToRun off
(CoreLib jitted, as perf needs for names) `ScaleB` is jitted too and the cost doesn't show: profile with it on to see
CoreLib's share.

## ADTS (raw AAC)

Raw AAC files (ADTS, `AdtsDemuxer`) demux packet by packet as FFmpeg's
demuxer does (whole frames, header included; ID3v2 tags skipped, junk between frames skipped as FFmpeg
resynchronizes) and decode as FFmpeg decodes them; frames with a CRC (which FFmpeg's muxer never writes) from
rewritten samples. Channel configuration 0: the AudioSpecificConfig is the stream's header fields and the program config
element that starts the first frame (FFmpeg writes it there only, the FDK encoder in every tenth frame), its byte
alignment redone at its new place, byte for byte what FFmpeg's ADTS-to-MP4 filter writes (aac-adts-pce, whose element
carries a comment, and aac-fdk-pce, both remuxed); a stream whose first frame has none is refused. Frames of several
raw data blocks (up to four; FFmpeg's muxer and the FDK encoder write one, FFmpeg's demuxer refuses more) are one packet
of 1024 samples a block, decoded block after block into one frame; with CRCs, the header's comes after the positions of
the blocks but the first, and each block has its own. No encoder at hand writes them, so the tests join a sample's
frames, 1 to 4 under one header, with and without CRCs, AAC LC and HE-AAC (the SBR state runs on across blocks), and
require the same samples as the frames one by one.

Both raw demuxers (ADTS here, raw MP3 below) seek, for `AudioPlayer`'s `Loop` (docs/decisions/2026-11-11-audio-player.md):
a read starts at the frame holding the time, from the frames found when opening, its times and sequence numbers the
file's. `SeekTests` checks each sample's reads after a seek as the tail of a read from the start, and that MP3's encoder
delay (the first packet's SkipSamples) comes only with a read from the first frame; a mutation entry each. FFmpeg's
`-ss` on such files is not compared (it seeks by bitrate or its parser, not by frames). `AudioPlayerTests` plays every
.wav, raw MP3 and AAC sample: its decoders' own output, interleaved as stereo, and again on `Loop`.

## Ogg Opus

Ogg Opus files (`OggDemuxer`, RFC 3533 and 7845; docs/decisions/2026-11-29-opus-decoder.md, slice 5) demux packet by
packet as FFmpeg's demuxer does (`OggDemuxerTests` against name.packets.csv: pts, dts, duration, size and MD5, and the
skip-samples side data: the pre-skip on the first packet, the end's trim on the last), for five libopus files (mono,
stereo, 120 ms packets, 5.1, 7.1). Times count back from the first audio page's granule position, except where that
page is the stream's last: then from 0, as FFmpeg's demuxer does (the 120 ms file is one page; a mutation entry). The
decoded samples are compared with libopus's in OpusConformanceTests.

- **Built from the samples**, for what libopus's files don't have: a damaged page (its CRC no longer holds: skipped
  with its packets, the rest as before), the audio cut into pages of 100 bytes (most packets over two or more pages:
  the same packets and times), another stream multiplexed beside the Opus one (skipped), a Vorbis file (refused by name);
  seeking.
- **Chained files** (files one after another, RFC 3533 4), built from the samples: each link's packets as the file alone
  gives them (FFmpeg's on the chain are the same, each link's times restarting), times going on from where the last
  link's presentation ended, each link's first packet carrying its `OpusHead` (`Packet.NewCodecPrivate`), and the first
  packet after a seek its link's; a next link that isn't Opus refused by name. Decoded (`OpusConformanceTests.
  ChainedLinksDecodeAsEachAlone`: stereo then mono, mono then stereo, three links) within one 16-bit step of each
  link's own libopus output, in the first link's channels: what opusdec gives, which decodes each link afresh (opus-tools
  0.2's output on two chains, stereo then stereo and stereo then mono with `--force-stereo`, equals this decoder's
  within 3e-8). FFmpeg is no reference for the audio: it keeps one decoder across the links, which glitches at each
  join (by up to 0.08 there).
- **The CRC** against a bit-by-bit computation of RFC 3533's definition on random pages, and every page of a libopus
  file carrying its own.
- **Malformed input**: two Ogg files in the mutation sweep (`MalformedInputTests`), and the fuzzer's seeds.
- **Not checked**: an Ogg file from another muxer than FFmpeg's (libopus's own `opusenc` writes the same layout), a
  chained link of more channels than the first (refused: `NotSupportedException`).

## Raw MP3

Raw MP3 files (`Mp3Demuxer`) demux packet by packet as FFmpeg's demuxer does (`Mp3DemuxerTests` against
name.packets.framemd5: whole frames, header included; ID3v2 tags skipped, an ID3v1 tag after the frames no packet;
junk between frames and a truncated end built from the samples). A first frame holding a Xing, Info or VBRI tag is no
packet, and with a LAME tag (LAME's, or FFmpeg's encoder's "Lavc"/"Lavf") the stream plays gapless as in FFmpeg: the
tag's delay plus 529 are the first packet's SkipSamples, its padding less 529 the end's SkipEndSamples, by the tag's
frame count; so a 1 s tone at 44.1 kHz decodes to exactly 44,100 samples (mp3-raw-cbr, mp3-raw-vbr behind an ID3v2
title and before an ID3v1 tag; mp3-raw-22k, whose 1105 samples to skip run across two 576-sample frames;
mp3-raw-noxing, written without the tag, keeps every sample). The decoded samples are compared with FFmpeg's in
Mp3ConformanceTests (name.mp3.trim.f32); the three rules that follow FFmpeg have mutation entries. A file of Layer I or
II frames or of free-format ones is not taken (unit tests mark a sample's frames so). No encoder at hand writes a VBRI
tag (Fraunhofer's): unit tests build one.

Three more of FFmpeg's demuxer's rules, found by altering libmp3lame's files and reading ffprobe's packets (2026-11-09),
each with unit tests on frames built for it and mutation entries; the samples' packets are now compared with
ffprobe's skip-samples side data and discard flag too (name.packets.csv):
- A first frame whose header differs from the next one's in the mode, copyright, original or emphasis bits is no
  packet, nor the next while it differs from its own next; the private bit, mode extension, protection and padding
  don't count, nor differences later in the file.
- A Xing, Info or VBRI frame is no packet only when its tag counts the frames or the bytes: an Info frame with no
  fields, or a table of contents alone, is a packet.
- Padding that covers a whole packet skips all of its samples (padding 2000 over 40 frames: 319 from the second to
  last packet, 1152 from the last), where the demuxer discarded the packet: the same samples decoded, the packets now
  as FFmpeg's.

MP3 remuxed into MP4 (mp3-raw-22k-remux, object type 0x69) found a rule of FFmpeg's MP4 demuxer: the last audio
packet's duration runs to the edit's end but stops at the media's end compared with its pts as it is, without the
edit's media time taken off. FFmpeg's muxer copies the raw file's 1105-sample start into the edit, whose end, rounded
up in the movie's timescale, runs 2 samples past the media: FFmpeg's last packet lasts 578 samples, where the demuxer
gave 576. Edit lists rewritten from media times 0, 1, 20 and 1105 (`tools/mp4-edit-list.py`) all fit the rule;
aac-fdk-pce-remux, from 0, keeps its cap.
