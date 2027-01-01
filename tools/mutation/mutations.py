# The mutations tools/mutation/mutate.py makes: each breaks one guard on purpose ("find" must occur exactly once in
# "file"; "replace" takes its place), and at least one test that "tests" selects (a dotnet test filter; theory rows by
# DisplayName~, CLAUDE.md) must then fail. A mutation that survives is a guard no test covers: strengthen the tests,
# never drop the mutation. "repeat": the tests run up to that many times until one fails, for guards whose breaking
# shows only under the tests' random delays. Add one for every new guard of that kind: a frame threading wait, or
# code that reproduces something FFmpeg does unlike the spec or that only some streams reach.

DELAYED_THREADS = "DisplayName~MatchesFfmpegWithDelayedThreads"

MUTATIONS = [
    # ---- Frame threading: a picture reads only what an earlier one has reported final (src/ManagedCodecs.H264/CLAUDE.md, Frame threading).
    # Not listed, because breaking them alone fails no test: the co-located motion waits (PictureDecoder.Direct.cs,
    # CoLocated and ColZero), which the motion compensation waits before them cover in practice, and ListsDamaged's
    # wait for each picture in the lists
    # (H264Decoder.cs), which the motion compensation waits cover too: a picture reads its references' bottom rows,
    # final only once the reference is done and its Damaged set.

    # A second field starts after its first field's Begin, which resets both fields' state.
    dict(file="src/ManagedCodecs.H264/H264Decoder.cs",
         find="job.FirstField?.Begun.Task.GetAwaiter().GetResult();", replace="_ = job.FirstField;",
         tests=DELAYED_THREADS, repeat=3),
    # A row is final one row after it is deblocked (the next row's top edge filters its bottom).
    dict(file="src/ManagedCodecs.H264/PictureDecoder.Deblock.cs",
         find="Math.Max(0, _deblockedRows - 1)", replace="_deblockedRows",
         tests=DELAYED_THREADS, repeat=3),
    # Motion compensation waits for the lowest reference row it reads; with the delays, a check after each wait
    # (PictureDecoder.CheckRowsFinal) throws if that row is not final, so a short wait fails whenever a picture catches
    # up with its reference, not only when the rows it read early change afterwards. (Its + 3, for the 6-tap filter's rows below, is
    # not mutated: a row is reported final only once the macroblock row below it is deblocked, by which time the three
    # rows below are final too, so dropping it changes no frame.)
    dict(file="src/ManagedCodecs.H264/PictureDecoder.Inter.cs",
         find="reference.WaitForRow(lumaY + (mvY >> 2) + h + 3);", replace="reference.WaitForRow(lumaY + (mvY >> 2));",
         tests=DELAYED_THREADS, repeat=3),
    # The same wait in the path for one-reference partitions (PredictFromOne).
    dict(file="src/ManagedCodecs.H264/PictureDecoder.Inter.cs",
         find="int lowestRow = lumaY + (mvY >> 2) + h + 3;", replace="int lowestRow = lumaY + (mvY >> 2);",
         tests=DELAYED_THREADS, repeat=3),
    # And in the path for bi-predicted partitions (PredictFromTwo), for each of the two references. Fewer pictures
    # catch up with their list-0 reference there (B pictures' lists reach back further): before the check, breaking
    # that wait survived 10 runs once, and now fails several samples on the first.
    dict(file="src/ManagedCodecs.H264/PictureDecoder.Inter.cs",
         find="int lowestRow0 = lumaY + (mvY0 >> 2) + h + 3;", replace="int lowestRow0 = lumaY + (mvY0 >> 2);",
         tests=DELAYED_THREADS, repeat=3),
    dict(file="src/ManagedCodecs.H264/PictureDecoder.Inter.cs",
         find="int lowestRow1 = lumaY + (mvY1 >> 2) + h + 3;", replace="int lowestRow1 = lumaY + (mvY1 >> 2);",
         tests=DELAYED_THREADS, repeat=3),
    # A field reading a frame coded as a frame: its row y is the frame's row 2y + parity.
    dict(file="src/ManagedCodecs.H264/Picture.cs",
         find=": frame._finalLumaRows > (2 * row) + Parity ||", replace=": frame._finalLumaRows > row ||",
         tests=DELAYED_THREADS, repeat=3),
    # A frame reading a frame coded as fields: its row y is row y / 2 of both fields.
    dict(file="src/ManagedCodecs.H264/Picture.cs",
         find=" && Volatile.Read(ref frame._fieldFinalRows[1]) > row / 2)", replace=")",
         tests=DELAYED_THREADS, repeat=3),
    # Concealment of a missing picture copies the latest reference once it is done.
    dict(file="src/ManagedCodecs.H264/H264Decoder.cs",
         find="latest.WaitForRow(int.MaxValue);", replace="",
         tests="FullyQualifiedName~H264ConcealmentTests", repeat=3),

    # ---- ONVIF discovery and stream URIs (docs/decisions/2026-11-27-live-onvif.md), the rules only some answers reach.
    # Only ProbeMatches that answer this client's probes count (RelatesTo), not another client's.
    dict(file="src/ManagedCodecs.Playback/OnvifDiscovery.cs",
         find="relatesTo is null || !ids.Contains(relatesTo) || ", replace="",
         tests="FullyQualifiedName~OnvifTests.IgnoresAnswersToAnotherProbe"),
    # Only devices of ONVIF's types, not a printer answering a probe it should have ignored.
    dict(file="src/ManagedCodecs.Playback/OnvifDiscovery.cs",
         find='if (!types.Contains(OnvifSoap.Device + "Device") && !types.Contains(OnvifSoap.NetworkWsdl + "NetworkVideoTransmitter"))',
         replace="if (types.Count < 0)",
         tests="FullyQualifiedName~OnvifTests.IgnoresAnswersOfOtherDeviceTypes"),
    # A probe of its own for dn:NetworkVideoTransmitter, which older cameras list without tds:Device.
    dict(file="src/ManagedCodecs.Playback/OnvifDiscovery.cs",
         find='            (Id: "urn:uuid:" + Guid.NewGuid().ToString(), Namespace: OnvifSoap.NetworkWsdl, Type: "NetworkVideoTransmitter"),\n',
         replace="",
         tests="FullyQualifiedName~OnvifTests.ProbesForEachTypeSeparatelyAndRepeatsEachProbeWithItsOwnId"),
    # Each probe repeated (SOAP over UDP's Appendix I).
    dict(file="src/ManagedCodecs.Playback/OnvifDiscovery.cs",
         find="private const int Repeats = 2;", replace="private const int Repeats = 0;",
         tests="FullyQualifiedName~OnvifTests.ProbesForEachTypeSeparatelyAndRepeatsEachProbeWithItsOwnId"),
    # One device however many answers it sends.
    dict(file="src/ManagedCodecs.Playback/OnvifDiscovery.cs",
         find="int index = _devices.FindIndex(d => d.Key == key);", replace="int index = -1;",
         tests="FullyQualifiedName~OnvifTests.MergesTheAnswersOfOneDevice"),
    # The address on the host the device answered from first.
    dict(file="src/ManagedCodecs.Playback/OnvifDiscovery.cs",
         find="d.Addresses.OrderBy(a => SameHost(a, d.From) ? 0 : 1)", replace="d.Addresses.OrderBy(a => 0)",
         tests="FullyQualifiedName~OnvifTests.ListsTheAddressItAnsweredFromFirst"),
    # The UsernameToken for a device that refuses HTTP authentication (ONVIF Core 5.9.1, legacy devices).
    dict(file="src/ManagedCodecs.Playback/Onvif/OnvifClient.cs",
         find="if (!_useToken && _credential is not null && Refused(status, content))",
         replace="if (!_useToken && _credential is null && Refused(status, content))",
         tests="FullyQualifiedName~OnvifTests.UsesTheUsernameTokenWhereTheDeviceTakesNothingElse"),
    # The token dated by the device's clock, which a camera without NTP needs.
    dict(file="src/ManagedCodecs.Playback/Onvif/OnvifClient.cs",
         find="DateTime.UtcNow + _clockOffset.Value", replace="DateTime.UtcNow",
         tests="FullyQualifiedName~OnvifTests.DatesTheUsernameTokenByTheDevicesClock"),
    # GetCapabilities where GetServices is a fault (older devices).
    dict(file="src/ManagedCodecs.Playback/OnvifDevice.cs",
         find='"http://www.onvif.org/ver10/device/wsdl/GetCapabilities"', replace='"http://www.onvif.org/ver10/device/wsdl/GetCapabilitiesX"',
         tests="FullyQualifiedName~OnvifTests.FindsTheMediaServiceByGetCapabilitiesOnOlderDevices"),
    # Media2 (ver20) on a camera without Media, which gives a profile's encoder only to a request that names its type;
    # Media where a camera has both.
    dict(file="src/ManagedCodecs.Playback/OnvifDevice.cs",
         find='if (Service(services, OnvifSoap.Media2) is { } media2)', replace='if (Service(services, OnvifSoap.Schema) is { } media2)',
         tests="FullyQualifiedName~OnvifTests.GetsTheStreamsOfADeviceWithMedia2Alone"),
    dict(file="src/ManagedCodecs.Playback/OnvifDevice.cs",
         find='new XElement(ns + "GetProfiles", new XElement(ns + "Type", "VideoEncoder"))', replace='new XElement(ns + "GetProfiles")',
         tests="FullyQualifiedName~OnvifTests.GetsTheStreamsOfADeviceWithMedia2Alone"),
    dict(file="src/ManagedCodecs.Playback/OnvifDevice.cs",
         find='if (Service(services, OnvifSoap.Media) is { } media)', replace='if (Service(services, OnvifSoap.Media2) is null && Service(services, OnvifSoap.Media) is { } media)',
         tests="FullyQualifiedName~OnvifTests.AsksMediaWhereTheDeviceHasBothServices"),
    # A profile not set up for streaming is left out; any other fault for a profile throws.
    dict(file="src/ManagedCodecs.Playback/OnvifDevice.cs",
         find='if (OnvifSoap.HasFaultCode(e.Fault, "IncompleteConfiguration"))', replace="if (e.Fault is null)",
         tests="FullyQualifiedName~OnvifTests.LeavesOutAProfileThatIsNotSetUpForStreaming"),
    dict(file="src/ManagedCodecs.Playback/OnvifDevice.cs",
         find='if (OnvifSoap.HasFaultCode(e.Fault, "IncompleteConfiguration"))', replace="if (e.Fault is not null)",
         tests="FullyQualifiedName~OnvifTests.ThrowsOnAnotherFaultForAProfilesStream"),
    # HTTPS with a pinned certificate: that certificate only, and nothing over plain HTTP.
    dict(file="src/ManagedCodecs.Playback/Onvif/OnvifClient.cs",
         find="RtspConnection.Accepts(certificate, errors, pinned)", replace="true",
         tests="FullyQualifiedName~OnvifNetworkTests.RefusesACertificateItWasNotGiven"),
    dict(file="src/ManagedCodecs.Playback/OnvifDevice.cs",
         find="if (pinned is not null && address.Scheme != Uri.UriSchemeHttps)", replace="if (false)",
         tests="FullyQualifiedName~OnvifNetworkTests.AsksNoPlainHttpAddressWithAPinnedCertificate"),
    dict(file="src/ManagedCodecs.Playback/OnvifDevice.cs",
         find="if (pinned is not null && service.Scheme != Uri.UriSchemeHttps)", replace="if (false)",
         tests="FullyQualifiedName~OnvifNetworkTests.RefusesAMediaServiceOverPlainHttpWithAPinnedCertificate"),
    # IPv6's zones, on machines without IPv6 too: only link-local addresses get one, and it isn't sent.
    dict(file="src/ManagedCodecs.Playback/Rtsp/IPv6Zone.cs",
         find="if (zone == 0 || Host(uri) is not { IsIPv6LinkLocal: true, ScopeId: 0 } address)", replace="if (zone == 0 || Host(uri) is not { ScopeId: 0 } address)",
         tests="FullyQualifiedName~OnvifNetworkTests.GivesALinkLocalAddressItsZone"),
    dict(file="src/ManagedCodecs.Playback/Rtsp/RtspConnection.cs",
         find="(zone < 0 ? host : host.Substring(0, zone))", replace="host",
         tests="FullyQualifiedName~OnvifNetworkTests.ConnectsWithTheZoneAndSendsItNowhere"),
    dict(file="src/ManagedCodecs.Playback/OnvifDiscovery.cs",
         find="else if (IPv6Zone.Of(known[same]) == 0)", replace="else if (false)",
         tests="FullyQualifiedName~OnvifNetworkTests.KeepsTheLinkLocalAddressThatHasItsZone"),
    # PTZ (docs/decisions/2026-12-29-live-ptz.md): the generic spaces named, calls in the order made, and no answer not
    # taken for a camera that doesn't move.
    dict(file="src/ManagedCodecs.Playback/OnvifPtz.cs",
         find="            await previous.ConfigureAwait(false);", replace="            await Task.CompletedTask.ConfigureAwait(false);",
         tests="FullyQualifiedName~OnvifPtzTests.AStopNeverOvertakesTheMoveBeforeIt"),
    dict(file="src/ManagedCodecs.Playback/OnvifPtz.cs",
         find='                new XAttribute("y", Number(tilt)),\n                new XAttribute("space", PanTiltSpace)', replace='                new XAttribute("y", Number(tilt))',
         tests="FullyQualifiedName~OnvifPtzTests.MovesStopsAndGoesToPresetsAndHome"),
    dict(file="src/ManagedCodecs.Playback/OnvifPtz.cs",
         find="if (!_hasPresets)", replace="if (false)",
         tests="FullyQualifiedName~OnvifPtzTests.LeavesOutWhatTheCameraCannotMove"),
    dict(file="src/ManagedCodecs.Playback/OnvifPtz.cs",
         find="if (!(speed >= -1 && speed <= 1))", replace="if (speed < -1 || speed > 1)",
         tests="FullyQualifiedName~OnvifPtzTests.RefusesSpeedsAndTimeoutsOutOfRange"),
    dict(file="src/ManagedCodecs.Playback/OnvifDevice.cs",
         find='new XElement(ns + "Type", "PTZ")', replace='new XElement(ns + "Type", "VideoEncoder")',
         tests="FullyQualifiedName~OnvifPtzTests.MovesStopsAndGoesToPresetsAndHome"),
    dict(file="src/ManagedCodecs.Playback/OnvifDevice.cs",
         find="if (canPanTilt || canZoom)", replace="if (true)",
         tests="FullyQualifiedName~OnvifPtzTests.GivesNoneForACameraThatDoesNotMove"),
    # A camera's words may say nothing, so the error gives the fault's innermost code.
    dict(file="src/ManagedCodecs.Playback/Onvif/OnvifSoap.cs",
         find='.LastOrDefault(e => e.Name.LocalName == "Value")', replace='.FirstOrDefault(e => e.Name.LocalName == "Value")',
         tests="FullyQualifiedName~OnvifPtzTests.SaysWhyACameraRefusesToSaveAPreset"),
    # Overwriting a preset names it: without its token the camera would make a new one. And a saved preset needs a token.
    dict(file="src/ManagedCodecs.Playback/OnvifPtz.cs",
         find='CallAsync("SetPreset", cancellationToken, new XElement(OnvifSoap.Ptz + "PresetToken", preset.Token))', replace='CallAsync("SetPreset", cancellationToken)',
         tests="FullyQualifiedName~OnvifPtzTests.SavesOverwritesAndRemovesPresets"),
    dict(file="src/ManagedCodecs.Playback/OnvifPtz.cs",
         find='OnvifSoap.Children(answer, "PresetToken").FirstOrDefault()?.Value is { Length: > 0 } token', replace='(OnvifSoap.Children(answer, "PresetToken").FirstOrDefault()?.Value ?? "") is { } token',
         tests="FullyQualifiedName~OnvifPtzTests.ASavedPresetNeedsItsToken"),
    # Answers from the network are parsed without DTDs (no entity expansion).
    dict(file="src/ManagedCodecs.Playback/Onvif/OnvifSoap.cs",
         find="DtdProcessing = DtdProcessing.Prohibit,", replace="DtdProcessing = DtdProcessing.Parse,",
         tests="FullyQualifiedName~OnvifTests.RefusesDocumentsWithADocumentTypeDeclaration"),

    # ---- Opus (docs/decisions/2026-11-29-opus-decoder.md): rules only some streams reach, and what FFmpeg does.
    # Matroska's CodecDelay dropped at an Opus stream's start, as libavformat does (FFmpeg's trimmed output).
    dict(file="src/ManagedCodecs.Containers/Matroska/MatroskaDemuxer.cs",
         find="                    skipStart += PaddingSamples(track.CodecDelay, 48000);\n", replace="",
         tests="FullyQualifiedName~OpusConformanceTests.MatchesLibopusTrimmed&DisplayName~opus-celt-stereo"),
    # A silent frame reads nothing more (RFC 6716 4.3.1): its bits all count as read, which the next frame's noise seed
    # (the final range) shows; RFC 6716's encoder's bitstream has silent frames (samples/opus-rfc/).
    dict(file="src/ManagedCodecs.Opus/CeltDecoder.cs",
         find="            dec.SkipToEnd();\n", replace="",
         tests="FullyQualifiedName~OpusVectorTests.FinalRangesMatchTheEncoders&DisplayName~celt-silence"),
    # Anti-collapse (4.3.5): transient frames' empty short blocks filled.
    dict(file="src/ManagedCodecs.Opus/CeltDecoder.cs",
         find="            AntiCollapse(x, collapseMasks, lm, c2, n, start, end, pulses, _rng);\n", replace="",
         tests="FullyQualifiedName~OpusConformanceTests.MatchesLibopus&DisplayName~opus-celt-transient"),
    # Intensity stereo's 180-degree phase shift (RFC 8251 10 lets it go; libopus applies it, and the samples' references
    # with it).
    dict(file="src/ManagedCodecs.Opus/CeltBands.cs",
         find="                    y[j] = -y[j];\n", replace="",
         tests="FullyQualifiedName~OpusVectorTests.MatchesTheReferenceDecoderWithinOneStep"),
    # Dual stereo ends at the intensity band: the folding source becomes the channels' mean.
    dict(file="src/ManagedCodecs.Opus/CeltBands.cs",
         find="                    norm[j] = 0.5f * (norm[j] + norm2[j]);\n", replace="",
         tests="FullyQualifiedName~OpusVectorTests.MatchesTheReferenceDecoderWithinOneStep"),
    # A mono frame after stereo predicts its energies from the louder channel's (no vector switches that way: the RFC
    # encoder's splice, samples/opus-rfc/celt-switch).
    dict(file="src/ManagedCodecs.Opus/CeltDecoder.cs",
         find="                _oldBandE[i] = Math.Max(_oldBandE[i], _oldBandE[Bands + i]);\n", replace="",
         tests="FullyQualifiedName~OpusVectorTests.MatchesTheReferenceDecoderWithinOneStep&DisplayName~celt-switch"),
    # Opus multichannel (RFC 7845 5.1.1): the mapping's channels in WAVE's order, as FFmpeg's libopus decoding gives them.
    dict(file="src/ManagedCodecs.Opus/OpusDecoder.cs",
         find="_sources[c] = vorbis[family == 1 ? VorbisToWave[channels - 1][c] : c];", replace="_sources[c] = vorbis[c];",
         tests="FullyQualifiedName~OpusConformanceTests.MatchesLibopus&DisplayName~opus-ogg-5_1"),
    # Ambisonics (RFC 8486): family 3's demixing matrix is stored a column (a stream channel) at a time ...
    dict(file="src/ManagedCodecs.Opus/OpusDecoder.cs",
         find="float weight = matrix[(k * Channels) + c];", replace="float weight = matrix[(c * _inputs.Length) + k];",
         tests="FullyQualifiedName~OpusConformanceTests.MatchesLibopus&DisplayName~opus-proj-1-stereo"),
    # ... and family 2's channels keep their ACN order, not reordered as family 1's speakers are ...
    dict(file="src/ManagedCodecs.Opus/OpusDecoder.cs",
         find="_sources[c] = vorbis[family == 1 ? VorbisToWave[channels - 1][c] : c];",
         replace="_sources[c] = vorbis[channels <= 8 ? VorbisToWave[channels - 1][c] : c];",
         tests="FullyQualifiedName~OpusConformanceTests.MatchesLibopus&DisplayName~opus-ambi-1-stereo"),
    # ... and the players add the non-diegetic pair to their stereo.
    dict(file="src/ManagedCodecs.Playback/Downmix.cs",
         find="                samples[2 * i] += left[i];\n", replace="",
         tests="FullyQualifiedName~DownmixTests.DecodesAmbisonicsAsTwoCardioids"),
    # A self-delimited CBR packet's one size is every frame's (RFC 6716 Appendix B).
    dict(file="src/ManagedCodecs.Opus/OpusPacket.cs",
         find="            if (cbr)\n            {\n                for (int i = 0; i < count - 1; i++)\n                {\n                    frames[i] = (0, size);\n",
         replace="            if (cbr)\n            {\n                for (int i = 0; i < count - 1; i++)\n                {\n",
         tests="FullyQualifiedName~OpusUnitTests.DecodesSelfDelimitedStreams"),
    # Ogg: a page whose CRC is wrong is skipped with its packets ...
    dict(file="src/ManagedCodecs.Containers/Ogg/OggDemuxer.cs",
         find="            if (Crc(page) != BinaryPrimitives.ReadUInt32LittleEndian(page[22..]))\n",
         replace="            if (false)\n",
         tests="FullyQualifiedName~OggDemuxerTests.ADamagedPageIsSkippedWithItsPackets"),
    # ... a stream of one page starts at 0, not counted back from its (trimmed) end, as FFmpeg's demuxer does ...
    dict(file="src/ManagedCodecs.Containers/Ogg/OggDemuxer.cs",
         find="link.FirstGranule = (flags & 4) != 0 ? link.Audio.Count == 0 ? 0 : link.Audio.Sum(a => (long)a.Samples) : granule;",
         replace="link.FirstGranule = granule;",
         tests="FullyQualifiedName~OggDemuxerTests.MatchesFfmpegPacketByPacket&DisplayName~opus-ogg-120ms"),
    # ... and the last page's granule position trims the last packet.
    dict(file="src/ManagedCodecs.Containers/Ogg/OggDemuxer.cs",
         find="                skipEnd = (int)Math.Min(samples, time + samples - link.LastGranule);\n", replace="",
         tests="FullyQualifiedName~OggDemuxerTests.MatchesFfmpegPacketByPacket"),
    # A chained Ogg file: each link's times go on from where the last one's presentation ended ...
    dict(file="src/ManagedCodecs.Containers/Ogg/OggDemuxer.cs",
         find="            long pts = offset + time - preSkip;\n", replace="            long pts = time - preSkip;\n",
         tests="FullyQualifiedName~OggDemuxerTests.AChainedFileGivesEachLinkAfterTheLast"),
    # ... which is the trimmed end, not the last packet's whole ...
    dict(file="src/ManagedCodecs.Containers/Ogg/OggDemuxer.cs",
         find="            time += samples - skipEnd;\n", replace="            time += samples;\n",
         tests="FullyQualifiedName~OggDemuxerTests.AChainedFileGivesEachLinkAfterTheLast"),
    # ... the first packet a read gives after a seek carries its link's OpusHead ...
    dict(file="src/ManagedCodecs.Containers/Ogg/OggDemuxer.cs",
         find="return i == _start && _chained && info.NewCodecPrivate.IsEmpty ?", replace="return false ?",
         tests="FullyQualifiedName~OggDemuxerTests.ASeekInAChainedFileStartsWithItsLinksHead"),
    # ... and the decoder starts afresh on it, as opusdec decodes each link (a stream of its own).
    dict(file="src/ManagedCodecs.Opus/OpusDecoder.cs",
         find="            Configure(packet.NewCodecPrivate.Span, Channels, Channels);\n", replace="",
         tests="FullyQualifiedName~OpusConformanceTests.ChainedLinksDecodeAsEachAlone"),
    # SILK's side channel starts its prediction anew after mid-only frames (dec_API.c; the RFC encoder's splice).
    dict(file="src/ManagedCodecs.Opus/SilkDecoder.cs",
         find="            channels[1].ResetPrediction();\n", replace="",
         tests="FullyQualifiedName~OpusVectorTests.SilkMatchesTheReferenceDecoderExactly&DisplayName~silk-switch"),
    # A side frame after a skipped one codes its first gain on its own, without LTP scaling.
    dict(file="src/ManagedCodecs.Opus/SilkDecoder.cs",
         find="? SilkChannelDecoder.CodeIndependentlyNoLtpScaling", replace="? SilkChannelDecoder.CodeConditionally",
         tests="FullyQualifiedName~OpusVectorTests.SilkMatchesTheReferenceDecoderExactly&DisplayName~silk-switch"),
    # Stereo after mono: the side channel's resampler starts where the mid's is ...
    dict(file="src/ManagedCodecs.Opus/SilkDecoder.cs",
         find="            channels[1].Resampler = channels[0].Resampler.Clone();\n", replace="",
         tests="FullyQualifiedName~OpusVectorTests.SilkMatchesTheReferenceDecoderExactly&DisplayName~silk-switch"),
    # ... and mono just after stereo resamples the right channel through its own resampler.
    dict(file="src/ManagedCodecs.Opus/SilkDecoder.cs",
         find="            if (stereoToMono)\n", replace="            if (false)\n",
         tests="FullyQualifiedName~OpusVectorTests.SilkMatchesTheReferenceDecoderExactly&DisplayName~silk-switch"),
    # LBRR frames are read past in a normal decode (libopus's in-band FEC).
    dict(file="src/ManagedCodecs.Opus/SilkDecoder.cs",
         find="                channels[n].SkipLbrrFrame(ref dec, i, condCoding);\n", replace="",
         tests="FullyQualifiedName~OpusConformanceTests.MatchesLibopus&DisplayName~opus-silk-fec"),
    # SILK to CELT with a redundant frame: SILK's last 2.5 ms fade into the redundant CELT frame (RFC 6716 4.5.1.4).
    dict(file="src/ManagedCodecs.Opus/OpusStreamDecoder.cs",
         find="            SmoothFade(pcm[(ch * (n - Short))..], redundant.AsSpan(ch * Short), pcm[(ch * (n - Short))..], Short, ch);\n",
         replace="",
         tests="FullyQualifiedName~OpusConformanceTests.MatchesLibopus&DisplayName~opus-silk-to-celt"),
    # ... and the CELT frame after it continues from the redundant frame's state, not reset.
    dict(file="src/ManagedCodecs.Opus/OpusStreamDecoder.cs",
         find="            if (_prevMode is { } last && mode != last && !_prevRedundancy)\n",
         replace="            if (_prevMode is { } last && mode != last)\n",
         tests="FullyQualifiedName~OpusConformanceTests.MatchesLibopus&DisplayName~opus-silk-to-celt"),
    # Hybrid (RFC 6716 4.5): no pitch post-filter in a frame starting at band 17, so its bits are not read.
    dict(file="src/ManagedCodecs.Opus/CeltDecoder.cs",
         find="        if (start == 0 && tell + 16 <= totalBits)\n", replace="        if (tell + 16 <= totalBits)\n",
         tests="FullyQualifiedName~OpusVectorTests.FinalRangesMatchTheEncoders&DisplayName~testvector05"),
    # A hybrid frame's redundant bytes come off the range decoder's end, so CELT's raw bits come from before them.
    dict(file="src/ManagedCodecs.Opus/OpusStreamDecoder.cs",
         find="                dec.Shrink(redundancyBytes);\n", replace="",
         tests="FullyQualifiedName~OpusVectorTests.FinalRangesMatchTheEncoders"),
    # RFC 8251 9's hybrid folding: the second band folds from the first, though narrower.
    dict(file="src/ManagedCodecs.Opus/CeltBands.cs",
         find=" || i == start + 1) && (updateLowband", replace=") && (updateLowband",
         tests="FullyQualifiedName~OpusVectorTests.MatchesTheReferenceDecoderWithinOneStep"),
    # Hybrid to SILK: CELT's upper band fades out through a silent frame (vector 12 switches so).
    dict(file="src/ManagedCodecs.Opus/OpusStreamDecoder.cs",
         find="            _celt.Decode([0xFF, 0xFF], streamChannels, end, Short, pcm[..(Short * ch)]);\n", replace="",
         tests="FullyQualifiedName~OpusVectorTests.MatchesTheReferenceDecoderWithinOneStep&DisplayName~testvector12"),
    # LivePlayer conceals lost Opus packets with the decoder, before the packet after the gap (RFC 6716 4.4).
    dict(file="src/ManagedCodecs.Playback/LivePlayer.cs",
         find="                    _audioUnits.Enqueue(new QueuedAudio(last ? frames[0] : [], decoder, rtcp, times[0].Timestamp, last ? Recovered : Concealed));\n", replace="",
         tests="FullyQualifiedName~LiveRtspAudioTests.ConcealsLostOpusPackets"),
    # ... the last lost packet recovered from the next packet's in-band FEC (rtp-opus-fec's LBRR frames).
    dict(file="src/ManagedCodecs.Playback/LivePlayer.cs",
         find="last ? Recovered : Concealed", replace="Concealed",
         tests="FullyQualifiedName~LiveRtspAudioTests.ConcealsLostOpusPackets&DisplayName~rtp-opus-fec"),
    # In-band FEC (opus_demo -inbandfec on libopus's LBRR frames, samples/opus-rfc/silk-fec): the LBRR frames read, not
    # skipped ...
    dict(file="src/ManagedCodecs.Opus/SilkDecoder.cs",
         find="skipLbrr: !lbrr", replace="skipLbrr: true",
         tests="FullyQualifiedName~OpusVectorTests.FecMatchesTheReferenceDecoderExactly"),
    # ... no redundant CELT frame read in a frame recovered ...
    dict(file="src/ManagedCodecs.Opus/OpusStreamDecoder.cs",
         find="if (!fec && mode != OpusMode.Celt && dec.Tell + 17", replace="if (mode != OpusMode.Celt && dec.Tell + 17",
         tests="FullyQualifiedName~OpusVectorTests.FecMatchesTheReferenceDecoderExactly"),
    # ... stereo: the predictors kept where the mid has no LBRR frame, the mid-only flag read where the side has none ...
    dict(file="src/ManagedCodecs.Opus/SilkDecoder.cs",
         find="(lost || (lbrr && !channels[0].LbrrFlags[frame]))", replace="lost",
         tests="FullyQualifiedName~OpusVectorTests.FecMatchesTheReferenceDecoderExactly"),
    dict(file="src/ManagedCodecs.Opus/SilkDecoder.cs",
         find="lbrr ? !channels[1].LbrrFlags[frame] : !channels[1].VadFlags[frame]", replace="!channels[1].VadFlags[frame]",
         tests="FullyQualifiedName~OpusVectorTests.FecMatchesTheReferenceDecoderExactly"),
    # ... the side decoded from its own LBRR frame after mid-only frames ...
    dict(file="src/ManagedCodecs.Opus/SilkDecoder.cs",
         find="!_prevDecodeOnlyMiddle || (streamChannels == 2 && lbrr && channels[1].LbrrFlags[channels[1].FramesDecoded])",
         replace="!_prevDecodeOnlyMiddle",
         tests="FullyQualifiedName~OpusVectorTests.FecMatchesTheReferenceDecoderExactly"),
    # ... and a channel's LBRR frame without one before it in the packet coded independently.
    dict(file="src/ManagedCodecs.Opus/SilkDecoder.cs",
         find="channels[n].LbrrFlags[frameIndex - 1] ? SilkChannelDecoder.CodeConditionally : SilkChannelDecoder.CodeIndependently",
         replace="SilkChannelDecoder.CodeConditionally",
         tests="FullyQualifiedName~OpusVectorTests.FecMatchesTheReferenceDecoderExactly"),
    # SILK's concealment, which the reference computes in integers (the RFC encoder's lossy stream, samples/opus-rfc/):
    # the first good frame's bandwidth expansion after a loss ...
    dict(file="src/ManagedCodecs.Opus/SilkChannelDecoder.cs",
         find="            SilkLpc.BandwidthExpand(_predCoefQ12[0].AsSpan(0, _lpcOrder), BweAfterLossQ16);\n", replace="",
         tests="FullyQualifiedName~OpusVectorTests.SilkMatchesTheReferenceDecoderExactly&DisplayName~silk-loss"),
    # ... its fade in from the concealed frames' energy ...
    dict(file="src/ManagedCodecs.Opus/SilkChannelDecoder.cs",
         find="        GlueFrames(output[..FrameLength]);\n", replace="",
         tests="FullyQualifiedName~OpusVectorTests.SilkMatchesTheReferenceDecoderExactly&DisplayName~silk-loss"),
    # ... comfort noise added to concealed frames ...
    dict(file="src/ManagedCodecs.Opus/SilkChannelDecoder.cs",
         find="            frame[i] = (short)Sat16(frame[i] + RshiftRound(sumQ6, 6));\n", replace="",
         tests="FullyQualifiedName~OpusVectorTests.SilkMatchesTheReferenceDecoderExactly&DisplayName~silk-loss"),
    # ... and the gain clamp forgotten after a loss.
    dict(file="src/ManagedCodecs.Opus/SilkDecoder.cs",
         find="                channels[n].ForgetGain();\n", replace="",
         tests="FullyQualifiedName~OpusVectorTests.SilkMatchesTheReferenceDecoderExactly&DisplayName~silk-loss"),

    # CELT's concealment, the reference's (samples/opus-rfc/celt-loss and hybrid-loss): noise from the fifth loss in a
    # row, and in hybrid ...
    dict(file="src/ManagedCodecs.Opus/CeltDecoder.cs",
         find="if (_lossCount >= 5 || start != 0)", replace="if (start != 0)",
         tests="FullyQualifiedName~OpusVectorTests.CeltConcealmentFollowsTheReferenceDecoder"),
    dict(file="src/ManagedCodecs.Opus/CeltDecoder.cs",
         find="if (_lossCount >= 5 || start != 0)", replace="if (_lossCount >= 5)",
         tests="FullyQualifiedName~OpusVectorTests.MatchesTheReferenceDecoderWithinOneStep&DisplayName~hybrid-loss"),
    # ... the noise's energies falling 1.5 dB at the first loss, then 0.5 ...
    dict(file="src/ManagedCodecs.Opus/CeltDecoder.cs",
         find="float decay = _lossCount == 0 ? 1.5f : .5f;", replace="float decay = .5f;",
         tests="FullyQualifiedName~OpusVectorTests.MatchesTheReferenceDecoderWithinOneStep&DisplayName~hybrid-loss"),
    # ... the pitch period faded after the first loss ...
    dict(file="src/ManagedCodecs.Opus/CeltDecoder.cs",
         find="            fade = .8f;\n", replace="",
         tests="FullyQualifiedName~OpusVectorTests.CeltConcealmentFollowsTheReferenceDecoder"),
    # ... decaying as the history's last two periods did ...
    dict(file="src/ManagedCodecs.Opus/CeltDecoder.cs",
         find="                    decay *= decay;\n", replace="",
         tests="FullyQualifiedName~OpusVectorTests.CeltConcealmentFollowsTheReferenceDecoder"),
    # ... no louder than the history ...
    dict(file="src/ManagedCodecs.Opus/CeltDecoder.cs",
         find="                else if (s1 < s2)", replace="                else if (false)",
         tests="FullyQualifiedName~OpusVectorTests.CeltConcealmentFollowsTheReferenceDecoder"),
    # ... the overlap folded for the next frame (TDAC) ...
    dict(file="src/ManagedCodecs.Opus/CeltDecoder.cs",
         find="                outMem[at + MaxPeriod + i] = window[Overlap - i - 1] * tmp;\n", replace="",
         tests="FullyQualifiedName~OpusVectorTests.CeltConcealmentFollowsTheReferenceDecoder"),
    # ... and a decoded frame ends a run of losses.
    dict(file="src/ManagedCodecs.Opus/CeltDecoder.cs",
         find="        _lossCount = 0;\n        if (dec.Tell", replace="        if (dec.Tell",
         tests="FullyQualifiedName~OpusVectorTests.CeltConcealmentFollowsTheReferenceDecoder"),

    # A mode switch without a redundant frame (samples/opus-rfc/mode-switch): into CELT ...
    dict(file="src/ManagedCodecs.Opus/OpusStreamDecoder.cs",
         find="((mode == OpusMode.Celt && prev != OpusMode.Celt && !_prevRedundancy) || (mode != OpusMode.Celt && prev == OpusMode.Celt))",
         replace="(mode != OpusMode.Celt && prev == OpusMode.Celt)",
         tests="FullyQualifiedName~OpusVectorTests.SwitchesWithoutARedundantFrameFollowTheReferenceDecoder"),
    # ... and out of it, fading in from the old mode's concealment ...
    dict(file="src/ManagedCodecs.Opus/OpusStreamDecoder.cs",
         find="((mode == OpusMode.Celt && prev != OpusMode.Celt && !_prevRedundancy) || (mode != OpusMode.Celt && prev == OpusMode.Celt))",
         replace="(mode == OpusMode.Celt && prev != OpusMode.Celt && !_prevRedundancy)",
         tests="FullyQualifiedName~OpusVectorTests.SwitchesWithoutARedundantFrameFollowTheReferenceDecoder"),
    # ... after its first 2.5 ms ...
    dict(file="src/ManagedCodecs.Opus/OpusStreamDecoder.cs",
         find="        if (n >= 2 * Short)\n        {\n            concealed[..(ch * Short)].CopyTo(pcm);",
         replace="        if (false)\n        {\n            concealed[..(ch * Short)].CopyTo(pcm);",
         tests="FullyQualifiedName~OpusVectorTests.SwitchesWithoutARedundantFrameFollowTheReferenceDecoder"),
    # ... or from its start in a frame shorter than 5 ms.
    dict(file="src/ManagedCodecs.Opus/OpusStreamDecoder.cs",
         find="            SmoothFade(concealed, pcm, pcm, Short, ch);\n", replace="",
         tests="FullyQualifiedName~OpusVectorTests.SwitchesWithoutARedundantFrameFollowTheReferenceDecoder"),

    # ---- H.264
    # A picture's list 1 motion arrays, and the decoder's list 1 handles, are cleared only after a B slice wrote them
    # (Picture.List1Touched, PictureDecoder.ResetInter): without the marking, a B picture decoded into arrays a P
    # picture reused keeps stale list 1 motion and references.
    dict(file="src/ManagedCodecs.H264/PictureDecoder.cs",
         find="            Picture.Whole.List1Touched = true;\n", replace="",
         tests="FullyQualifiedName~H264ConformanceTests.MatchesFfmpegFrameByFrame&DisplayName~h264-high-default"),
    dict(file="src/ManagedCodecs.H264/PictureDecoder.cs",
         find="            Picture.Whole.List1Touched = true;\n            _handles1Touched = true;\n",
         replace="            Picture.Whole.List1Touched = true;\n",
         tests="FullyQualifiedName~H264ConformanceTests.MatchesFfmpegFrameByFrame&DisplayName~h264-high-default"),
    # A frame of two field pictures takes its first field's picture type, as FFmpeg does (h264_frame_start), not its
    # second's: JM's PAFF samples pair an I field with a P one.
    dict(file="src/ManagedCodecs.H264/H264Decoder.cs",
         find="PictureType = _firstField.PictureType, Interlacing", replace="PictureType = ToPictureType(header.Type), Interlacing",
         tests="FullyQualifiedName~H264ConformanceTests.MatchesFfmpegFrameByFrame&DisplayName~jm-paff.mp4"),
    # Interlacing (VideoFrame.IsInterlaced, IsTopFieldFirst, FieldOrder; H264Decoder.FieldOrder), FFmpeg's rules
    # (h264_export_frame_props, h264_parser.c), each reached by some streams only.
    # The picture timing SEI of a first field's packet holds until its second field, where the frame's flags are set.
    dict(file="src/ManagedCodecs.H264/H264Decoder.cs",
         find="        if (_firstField is null)\n        {\n            _timing = null;\n        }",
         replace="        _timing = null;",
         tests="FullyQualifiedName~H264InterlacingTests.FirstFieldsSei"),
    # A first field's order count is compared as decoded, before memory_management_control_operation 5 rebased it.
    dict(file="src/ManagedCodecs.H264/H264Decoder.cs",
         find="int decodedPoc = header.BottomField ? _order.DecodedFields.Bottom : _order.DecodedFields.Top;",
         replace="int decodedPoc = header.BottomField ? _order.Fields.Bottom : _order.Fields.Top;",
         tests="FullyQualifiedName~H264ConformanceTests.MatchesFfmpegFrameByFrame&DisplayName~jm-paff-mmco5"),
    # The stream's field order is its first picture's, not the first known one (a field pair's second field's).
    dict(file="src/ManagedCodecs.H264/H264Decoder.cs",
         find="if (!_started)", replace="if (!_started || order != FieldOrder.Unknown)",
         tests="FullyQualifiedName~H264ConformanceTests.MatchesFfmpegFrameByFrame&DisplayName~jm-paff.mp4"),
    # The previous frame's flag starts over at a new picture size.
    dict(file="src/ManagedCodecs.H264/H264Decoder.cs",
         find="            _decoders.Clear();\n            _previousInterlaced = true;", replace="            _decoders.Clear();",
         tests="FullyQualifiedName~H264InterlacingTests.PreviousFlag"),
    # Without the SEI, an MBAFF frame is interlaced (as a field pair is).
    dict(file="src/ManagedCodecs.H264/H264Decoder.cs",
         find="header.FieldPic || sps.MbAdaptiveFrameField, _previousInterlaced", replace="header.FieldPic, _previousInterlaced",
         tests="FullyQualifiedName~H264ConformanceTests.MatchesFfmpegFrameByFrame&DisplayName~nosei"),
    # pic_struct 3 and 4 on a progressive frame keep the previous frame's flag (soft telecine).
    dict(file="src/ManagedCodecs.H264/Interlacing.cs",
         find="3 or 4 => fieldOrMbaff || previousInterlaced,", replace="3 or 4 => fieldOrMbaff,",
         tests="FullyQualifiedName~H264ConformanceTests.MatchesFfmpegFrameByFrame&DisplayName~h264-pic-struct"),
    # A clock timestamp's ct_type 0 or 1 overrides pic_struct, only up to pic_struct 4.
    dict(file="src/ManagedCodecs.H264/Interlacing.cs",
         find="if ((t.CtTypes & 3) != 0 && t.PicStruct <= 4)", replace="if ((t.CtTypes & 3) != 0 && t.PicStruct < 0)",
         tests="FullyQualifiedName~H264ConformanceTests.MatchesFfmpegFrameByFrame&DisplayName~pic-struct"),
    dict(file="src/ManagedCodecs.H264/Interlacing.cs",
         find="if ((t.CtTypes & 3) != 0 && t.PicStruct <= 4)", replace="if ((t.CtTypes & 3) != 0)",
         tests="FullyQualifiedName~H264ConformanceTests.MatchesFfmpegFrameByFrame&DisplayName~pic-struct"),
    # With equal order counts, pic_struct 3 and 5 say top field first.
    dict(file="src/ManagedCodecs.H264/Interlacing.cs",
         find="u.PicStruct is 3 or 5", replace="u.PicStruct is 3",
         tests="FullyQualifiedName~H264ConformanceTests.MatchesFfmpegFrameByFrame&DisplayName~h264-pic-struct"),
    # The parser's field order follows pic_struct, not the order counts, where the SEI is there.
    dict(file="src/ManagedCodecs.H264/Interlacing.cs",
         find="        if (timing is { } t)\n        {\n            return t.PicStruct switch",
         replace="        if (timing is { } t && t.PicStruct < 0)\n        {\n            return t.PicStruct switch",
         tests="FullyQualifiedName~H264ConformanceTests.MatchesFfmpegFrameByFrame&DisplayName~h264-mbaff-bff.mp4"),
    # The picture timing SEI starts with the HRD delays where the SPS has HRD parameters.
    dict(file="src/ManagedCodecs.H264/Interlacing.cs",
         find="if (layout.HasDelays)", replace="if (false)",
         tests="FullyQualifiedName~H264ConformanceTests.MatchesFfmpegFrameByFrame&DisplayName~hrd"),
    # Concealment guesses a missing macroblock's motion from its neighbours (boundary matching), not zero motion.
    dict(file="src/ManagedCodecs.H264/PictureDecoder.Conceal.cs",
         find="        if (count == 1)\n        {\n            return candidates[0];\n        }\n\n        var (origin",
         replace="        if (count >= 1)\n        {\n            return candidates[0];\n        }\n\n        var (origin",
         tests="FullyQualifiedName~CutPacket_MotionGuessed"),
    # The same in MBAFF frames, whose neighbours' motion is converted between field and frame macroblocks.
    dict(file="src/ManagedCodecs.H264/PictureDecoder.Conceal.cs",
         find="        if (count == 1)\n        {\n            return candidates[0];\n        }\n\n        var plane",
         replace="        if (count >= 1)\n        {\n            return candidates[0];\n        }\n\n        var plane",
         tests="FullyQualifiedName~CutPacket_MotionGuessed&DisplayName~mbaff"),
    # MBAFF: frame-to-field vertical motion halves with truncation towards zero.
    dict(file="src/ManagedCodecs.H264/PictureDecoder.Direct.cs",
         find="VerticalScale.FrameToField => col.MvY / 2,", replace="VerticalScale.FrameToField => col.MvY >> 1,",
         tests="FullyQualifiedName~H264ConformanceTests.MatchesFfmpeg&DisplayName~mbaff"),
    # The container's picture size as more cropping, as FFmpeg's decoder takes it (init_dimensions): applied; not where
    # the SPS crops the top; not where it rounds up to another multiple of 16.
    dict(file="src/ManagedCodecs.H264/H264Decoder.cs",
         find="            return (_containerWidth, _containerHeight);", replace="            return (sps.Width, sps.Height);",
         tests="DisplayName~h264-container-crop"),
    dict(file="src/ManagedCodecs.H264/H264Decoder.cs",
         find="&& sps.Crop.Top == 0 && sps.Crop.Left == 0", replace="&& sps.Crop.Left == 0",
         tests="DisplayName~h264-container-crop"),
    dict(file="src/ManagedCodecs.H264/H264Decoder.cs",
         find="&& RoundUp16(containerHeight) == RoundUp16(sps.Height)", replace="",
         tests="DisplayName~h264-container-crop"),
    # Long-term field pictures (reference: JM's decoder; FFmpeg breaks the second): an IDR field marked long-term by
    # long_term_reference_flag; a field taking a LongTermFrameIdx keeps it on the other field of its own frame.
    dict(file="src/ManagedCodecs.H264/ReferenceList.cs",
         find="                MarkFieldLongTerm(field, 0);", replace="                field.IsShortTermReference = true;",
         tests="DisplayName~jm-paff-ltr"),
    dict(file="src/ManagedCodecs.H264/ReferenceList.cs",
         find="if (holder is not null && !(holder == keep && !holder.IsLongTermReference))", replace="if (holder is not null)",
         tests="DisplayName~jm-paff-ltr"),
    # The second field of a frame whose first field is long-term does not slide the window either (a unit test).
    dict(file="src/ManagedCodecs.H264/ReferenceList.cs",
         find="else if (!(secondField && frame.Field(1 - header.Parity).IsReference))",
         replace="else if (!(secondField && frame.Field(1 - header.Parity).IsShortTermReference))",
         tests="FullyQualifiedName~ReferenceListTests"),
    # Memory management operation 5 in a field picture: the field's order count rebased to 0 (a unit test), and its
    # second field paired with frame_num 0.
    dict(file="src/ManagedCodecs.H264/PictureOrder.cs",
         find="int field = mmco5 ? 0 : decoded;", replace="int field = decoded;",
         tests="FullyQualifiedName~PictureOrderTests"),
    dict(file="src/ManagedCodecs.H264/H264Decoder.cs",
         find="&& FrameNumAfter(first.Header) == header.FrameNum", replace="&& first.Header.FrameNum == header.FrameNum",
         tests="DisplayName~paff-mmco5"),
    # A non-IDR picture activating an SPS of another size or format (against 7.4.1.2.1): the references, of the old
    # format, are dropped rather than read as the new one's (the fuzzing finding casts 16-bit planes to 8-bit).
    dict(file="src/ManagedCodecs.H264/H264Decoder.cs",
         find="else if (_references.Any(p => !FitsFormat(p, sps)))", replace="else if (false)",
         tests="DisplayName~sps-format-change-without-idr"),

    # ---- AVI (as FFmpeg reads it)
    # An empty video chunk (a dropped frame) gives no packet but takes its tick.
    dict(file="src/ManagedCodecs.Containers/Avi/AviDemuxer.cs",
         find="if (isVideoChunk && size == 0)\n                {\n                    frame++;\n                }\n                else ",
         replace="", tests="FullyQualifiedName~Avi|DisplayName~avi-dropped-frame"),
    # Audio with a dwSampleSize below 32 comes in pieces of 1024 blocks, from 32 up one block a packet...
    dict(file="src/ManagedCodecs.Containers/Avi/AviDemuxer.cs",
         find="blockSize < 32 ? 1024 * blockSize : blockSize", replace="size",
         tests="FullyQualifiedName~AviDemuxerTests"),
    # ... each timed by all the bytes before it, not by the pieces' durations summed.
    dict(file="src/ManagedCodecs.Containers/Avi/AviDemuxer.cs",
         find="long pts = state.Bytes / blockSize;", replace="long pts = state.Position; state.Position += length / blockSize;",
         tests="FullyQualifiedName~AviDemuxerTests"),

    # ---- Several sound tracks in MP4 and Matroska (docs/decisions/2026-11-15-sound-tracks.md): FFmpeg's choice and reading, measured
    # The track FFmpeg's command line plays: the default flag before the channels ...
    dict(file="src/ManagedCodecs.Containers/DefaultAudioTrack.cs",
         find="a.IsDefault != b.IsDefault ? a.IsDefault : a.Channels > b.Channels", replace="a.Channels > b.Channels",
         tests="FullyQualifiedName~AudioTracksTests"),
    # ... and the channels between equals (mkv-audio-nodefault).
    dict(file="src/ManagedCodecs.Containers/DefaultAudioTrack.cs",
         find="a.IsDefault != b.IsDefault ? a.IsDefault : a.Channels > b.Channels", replace="a.IsDefault && !b.IsDefault",
         tests="FullyQualifiedName~AudioTracksTests"),
    # AVI marks no stream default: the most channels plays (avi-audio-channels), not the first.
    dict(file="src/ManagedCodecs.Containers/Avi/AviDemuxer.cs",
         find="int played = DefaultAudioTrack.Of(AudioTracks);", replace="int played = AudioTracks.Count > 0 ? 0 : -1;",
         tests="FullyQualifiedName~AudioTracksTests"),
    # Matroska's missing Language and FlagDefault are the specification's defaults, and "und" is no language to ffprobe.
    dict(file="src/ManagedCodecs.Containers/Matroska/MatroskaDemuxer.cs",
         find='public string Language { get; set; } = "eng";', replace='public string Language { get; set; } = "und";',
         tests="FullyQualifiedName~AudioTracksTests"),
    dict(file="src/ManagedCodecs.Containers/Matroska/MatroskaDemuxer.cs",
         find="public bool FlagDefault { get; set; } = true;", replace="public bool FlagDefault { get; set; }",
         tests="FullyQualifiedName~AudioTracksTests"),
    dict(file="src/ManagedCodecs.Containers/Matroska/MatroskaDemuxer.cs",
         find='Language = audio.Language == "und" ? null : audio.Language,', replace="Language = audio.Language,",
         tests="FullyQualifiedName~AudioTracksTests"),
    # An audio track it can't read is left out only while another can be read.
    dict(file="src/ManagedCodecs.Containers/Matroska/MatroskaDemuxer.cs",
         find="if (track.Unsupported is null || audio.TrueForAll(t => t.Unsupported is not null))", replace="if (true)",
         tests="FullyQualifiedName~MatroskaDemuxerTests"),
    # MP4's language: FFmpeg's Macintosh codes, 0x7FFF none, and the packed letters' top bit ignored.
    dict(file="src/ManagedCodecs.Containers/Mp4/Mp4Demuxer.cs",
         find="0x7FFF => null,", replace="0x7FFF => \"und\",",
         tests="FullyQualifiedName~AudioTracksTests"),
    dict(file="src/ManagedCodecs.Containers/Mp4/Mp4Demuxer.cs",
         find="letters[0] = (char)(((c >> 10) & 31) + 0x60);", replace="letters[0] = (char)((c >> 10) + 0x60);",
         tests="FullyQualifiedName~AudioTracksTests"),
    # A track chosen after a seek starts at the time sought.
    dict(file="src/ManagedCodecs.Containers/Mp4/Mp4Demuxer.cs",
         find="_audioStarts[i] = _audioTables[i].KeyframeAtOrBefore(", replace="_audioStarts[i] = 0 * _audioTables[i].KeyframeAtOrBefore(",
         tests="FullyQualifiedName~AudioTracksTests"),
    dict(file="src/ManagedCodecs.Containers/Matroska/MatroskaDemuxer.cs",
         find="for (int slot = 0; slot < _tracks.Length; slot++)", replace="for (int slot = 0; slot < 2; slot++)",
         tests="FullyQualifiedName~AudioTracksTests"),
    # ---- MXF partitions (SMPTE ST 377-1): rules only some files reach
    # A key's byte 8 (the registry version) is ignored: earlier encoders wrote the fill item's with version 1 (6.3.3).
    dict(file="src/ManagedCodecs.Containers/Mxf/Klv.cs",
         find="key[..7].SequenceEqual(label[..7]) && key[8..label.Length].SequenceEqual(label[8..])",
         replace="key[..label.Length].SequenceEqual(label)",
         tests="FullyQualifiedName~MxfPartitionTests"),
    # A run-in is under 64 KiB (6.6): the header partition is searched for no further.
    dict(file="src/ManagedCodecs.Containers/Mxf/MxfPartitions.cs",
         find="new byte[Klv.MaxRunIn - 1 + Klv.KeyLength]", replace="new byte[(2 * Klv.MaxRunIn) + Klv.KeyLength]",
         tests="FullyQualifiedName~MxfPartitionTests"),
    # A random index pack is taken only if each partition it lists has its BodySID ...
    dict(file="src/ManagedCodecs.Containers/Mxf/MxfPartitions.cs",
         find="if (partition.BodySid != bodySid)", replace="if (false)",
         tests="FullyQualifiedName~MxfPartitionTests"),
    # ... and without one, the partitions come back from the footer by PreviousPartition (mxf-h264-pcm-norip).
    dict(file="src/ManagedCodecs.Containers/Mxf/MxfPartitions.cs",
         find="if (TryFromFooter(stream, runIn, header, out partitions))", replace="if (false)",
         tests="FullyQualifiedName~MxfPartitionTests"),
    # ---- MXF demuxer (packets as FFmpeg's)
    # A stream lasts its header's track duration, as ffprobe's, longer than the packets in a file cut short
    # (mxf-h264-pcm-cut) ...
    dict(file="src/ManagedCodecs.Containers/Mxf/MxfDemuxer.cs",
         find="Duration = video.Duration ?? 0,", replace="Duration = 0,",
         tests="FullyQualifiedName~MxfConformanceTests|FullyQualifiedName~VideoProbeTests"),
    # ... the sound's rescaled from edit units to samples rounded to the nearest, as FFmpeg does (6 frames at 29.97
    # are 9609.6 samples: 9610, mxf-d10-525), not truncated.
    dict(file="src/ManagedCodecs.Containers/Mxf/MxfDemuxer.cs",
         find="((2 * units * rate * audio.EditRate.Denominator) + audio.EditRate.Numerator) / (2L * audio.EditRate.Numerator)",
         replace="units * rate * audio.EditRate.Denominator / audio.EditRate.Numerator",
         tests="FullyQualifiedName~MxfConformanceTests"),
    # An intra-only codec's packets are all keyframes, whatever the index says (FFmpeg's muxer leaves ProRes without
    # the random access flag: mxf-prores-pcm16).
    dict(file="src/ManagedCodecs.Containers/Mxf/MxfDemuxer.cs",
         find="bool keyframe = intra || (entry", replace="bool keyframe = (entry",
         tests="FullyQualifiedName~MxfConformanceTests"),
    # RDD 44's container label names the codec where the coding label doesn't: no sample lacks the latter.
    dict(file="src/ManagedCodecs.Containers/Mxf/MxfLabels.cs",
         find="0x1C => CodecIds.Rdd36,", replace="0x1C => null,",
         tests="FullyQualifiedName~MxfHeaderTests"),
    # The descriptor's aspect ratio reaches the stream, and so the frames (mxf-prores-pcm16: 16:9 over 160x120).
    dict(file="src/ManagedCodecs.Containers/Mxf/MxfDemuxer.cs",
         find="SampleAspectRatio = video.SampleAspectRatio,", replace="",
         tests="FullyQualifiedName~MxfConformanceTests|FullyQualifiedName~Rdd36ConformanceTests"),
    # An MPEG-2 I picture is a keyframe without the random access flag (an open GOP's), as libavformat's parser marks
    # it (mxf-mpeg2-b) ...
    dict(file="src/ManagedCodecs.Containers/Mxf/MxfDemuxer.cs",
         find="|| (mpeg2 && (f.Flags & MxfIndex.Predicted) == 0)", replace="",
         tests="FullyQualifiedName~MxfConformanceTests"),
    # ... MPEG-2's only: an H.264 entry's flags don't make a keyframe of it (AppliesTheIndexTablesTemporalOffsetsAndFlags).
    # Without an index (a file cut before its footer's), an MPEG-2 picture is a keyframe where its picture header says
    # I, as libavformat's parser reads it (mxf-mpeg2-b-cut) ...
    dict(file="src/ManagedCodecs.Containers/Mxf/MxfDemuxer.cs",
         find=": unit == 0 || _codingTypes.GetValueOrDefault(unit) == 1);", replace=": unit == 0);",
         tests="FullyQualifiedName~MxfConformanceTests"),
    # ... I alone (picture coding type 1), not P (2) or B (3).
    dict(file="src/ManagedCodecs.Containers/Mxf/MxfDemuxer.cs",
         find="_codingTypes.GetValueOrDefault(unit) == 1", replace="_codingTypes.GetValueOrDefault(unit) != 0",
         tests="FullyQualifiedName~MxfConformanceTests"),
    # ... and its pictures are shown when the index would say: a B picture at once, an I or P picture with the next one.
    dict(file="src/ManagedCodecs.Containers/Mxf/MxfDemuxer.cs",
         find="(type == 3 ? unit : next) - 1", replace="unit - 1",
         tests="FullyQualifiedName~MxfConformanceTests"),
    # Pictures shown before the first keyframe don't start a Matroska stream, nor an MP4 one without an edit list
    # (mpeg2-leading, mpeg2-leading-noedit) ...
    dict(file="src/ManagedCodecs.Thumbnails/VideoProbe.cs",
         find="bool leading = keyframeStarts && isVideo", replace="bool leading = false && isVideo",
         tests="FullyQualifiedName~VideoProbeTests|FullyQualifiedName~VideoThumbnailTests"),
    # A timecode track before the picture starts the file (mpeg2-mp4-timecode) ...
    dict(file="src/ManagedCodecs.Thumbnails/VideoProbe.cs",
         find="demuxer is Mp4Demuxer { TimecodeTracks: var timecodes } ? timecodes : []", replace="Array.Empty<(Rational, long, long)>()",
         tests="FullyQualifiedName~VideoProbeTests|FullyQualifiedName~VideoThumbnailTests"),
    # ... also where its sample is in a fragment (mpeg2-mp4-timecode-fragmented) ...
    dict(file="src/ManagedCodecs.Containers/Mp4/Mp4Demuxer.cs",
         find="[video, .. audios, .. timecodes]", replace="[video, .. audios]",
         tests="FullyQualifiedName~VideoProbeTests|FullyQualifiedName~Mp4TimecodeTests"),
    # An MXF file's start timecode is among the probe's facts too.
    dict(file="src/ManagedCodecs.Thumbnails/VideoProbe.cs",
         find="MxfDemuxer mxf => mxf.StartTimecode", replace="MxfDemuxer => null",
         tests="FullyQualifiedName~VideoProbeTests"),
    # Matroska's tag of the video track before the file's, and none of another track; a code drop frame drops is no timecode.
    dict(file="src/ManagedCodecs.Containers/Matroska/MatroskaDemuxer.cs",
         find=".Concat(walk.Timecodes.Where(t => t.TrackUid == 0))", replace=".Concat(walk.Timecodes)",
         tests="FullyQualifiedName~MatroskaDemuxerTests"),
    dict(file="src/ManagedCodecs.Containers/Matroska/MatroskaDemuxer.cs",
         find="walk.Timecodes.Where(t => t.TrackUid == video.Uid && t.TrackUid != 0).Concat(", replace="Enumerable.Empty<(ulong TrackUid, string Text)>().Concat(",
         tests="FullyQualifiedName~MatroskaDemuxerTests"),
    dict(file="src/ManagedCodecs.Containers/TimecodeText.cs",
         find=" || (minutes % 10 != 0 && seconds == 0 && frames < drop)", replace="",
         tests="FullyQualifiedName~TimecodeTextTests"),
    # Of several, the video's own gives the start timecode; not one without a rate, or with drop frame at a rate that has none.
    dict(file="src/ManagedCodecs.Containers/Mp4/Mp4Demuxer.cs",
         find="timecodes.OrderBy(t => t.TrackId != videoTimecode)", replace="timecodes",
         tests="FullyQualifiedName~Mp4TimecodeTests"),
    dict(file="src/ManagedCodecs.Containers/Mp4/Mp4Demuxer.cs",
         find=" || (dropFrame && timecodeBase % 30 != 0)", replace="",
         tests="FullyQualifiedName~Mp4TimecodeTests"),
    dict(file="src/ManagedCodecs.Containers/Mp4/Mp4Demuxer.cs",
         find="return frame < 0 ? null : new Timecode", replace="return new Timecode",
         tests="FullyQualifiedName~Mp4TimecodeTests"),
    # ... but one that is malformed doesn't keep the file from opening.
    dict(file="src/ManagedCodecs.Containers/Mp4/Mp4Demuxer.cs",
         find="if (e is not (InvalidDataException or NotSupportedException or OverflowException or EndOfStreamException))", replace="if (e is not OutOfMemoryException)",
         tests="FullyQualifiedName~VideoProbeTests"),
    # With an edit list, pictures before the first keyframe do start it (mpeg2-leading-edit).
    dict(file="src/ManagedCodecs.Thumbnails/VideoProbe.cs",
         find="or Mp4Demuxer { VideoHasEditList: false }", replace="or Mp4Demuxer",
         tests="FullyQualifiedName~VideoProbeTests|FullyQualifiedName~VideoThumbnailTests"),
    dict(file="src/ManagedCodecs.Containers/Mxf/MxfDemuxer.cs",
         find="(mpeg2 && (f.Flags & MxfIndex.Predicted) == 0)", replace="((f.Flags & MxfIndex.Predicted) == 0)",
         tests="FullyQualifiedName~MxfConformanceTests"),
    # The temporal offsets apply only where the index says an element is reordered (11.2.3, PosTableIndex -1) ...
    dict(file="src/ManagedCodecs.Containers/Mxf/MxfDemuxer.cs",
         find="index is { HasReorderedElement: true })", replace="index is not null)",
         tests="FullyQualifiedName~MxfConformanceTests"),
    # ... whichever element it is: the picture's delta entry is rarely the first (mxf-mpeg2-b: a system item first).
    dict(file="src/ManagedCodecs.Containers/Mxf/MxfIndex.cs",
         find="for (uint i = 0; i < deltaCount; i++)", replace="for (uint i = 0; i < Math.Min(deltaCount, 1); i++)",
         tests="FullyQualifiedName~MxfConformanceTests"),
    # They lead from display order to stored order: the picture shown n-th is stored at n + TemporalOffset[n] ...
    dict(file="src/ManagedCodecs.Containers/Mxf/MxfDemuxer.cs",
         find="shown[n + displayed.TemporalOffset] = n;", replace="shown[n] = n + displayed.TemporalOffset;",
         tests="FullyQualifiedName~MxfConformanceTests"),
    # ... and decode times start early by the largest (FFmpeg's demuxer: -1 for MPEG-2's B pictures).
    dict(file="src/ManagedCodecs.Containers/Mxf/MxfDemuxer.cs",
         find="Dts = unit - delay, Pts = pts", replace="Dts = unit, Pts = pts",
         tests="FullyQualifiedName~MxfConformanceTests"),
    # Each stream starts at its own keyframe at or before the time (the audio's every packet): every sound track,
    # those not selected too (SelectAudio after the Seek reads them from there).
    dict(file="src/ManagedCodecs.Containers/Mxf/MxfDemuxer.cs",
         find="sound.Start = Start(sound.Index, Rescale(pts, timeBase, sound.Info!.TimeBase));", replace="",
         tests="FullyQualifiedName~MxfConformanceTests|DisplayName~mxf"),
    # The range by the descriptor's reference levels is FFmpeg's reading, not a rule of ST 377-1: full range takes a
    # missing black level for 0, a colour range of the largest value or one more ...
    dict(file="src/ManagedCodecs.Containers/Mxf/MxfHeader.cs",
         find="(black ?? 0) == 0 && white == largest && (range == largest || range == largest + 1)",
         replace="black == 0 && white == largest && (range == largest || range == largest + 1)",
         tests="FullyQualifiedName~MxfHeaderTests"),
    dict(file="src/ManagedCodecs.Containers/Mxf/MxfHeader.cs",
         find="(black ?? 0) == 0 && white == largest && (range == largest || range == largest + 1)",
         replace="(black ?? 0) == 0 && white == largest && range == largest + 1",
         tests="FullyQualifiedName~MxfHeaderTests"),
    # ... and limited range the levels at the component depth, colour range included (16, 235 and 225 at 8 bits).
    dict(file="src/ManagedCodecs.Containers/Mxf/MxfHeader.cs",
         find="white == 235u << (depth - 8) && range == (14u << (depth - 4)) + 1", replace="white == 235u << (depth - 8)",
         tests="FullyQualifiedName~MxfHeaderTests"),
    # BT.601's coding equations are BT.470 BG's matrix to FFmpeg, and BT.470's transfer gamma 2.2.
    dict(file="src/ManagedCodecs.Containers/Mxf/MxfLabels.cs",
         find="0x01 => ColorMatrix.Bt470BG,", replace="0x01 => ColorMatrix.Smpte170M,",
         tests="FullyQualifiedName~MxfHeaderTests"),
    dict(file="src/ManagedCodecs.Containers/Mxf/MxfLabels.cs",
         find="0x01 => ColorTransfer.Gamma22,", replace="0x01 => ColorTransfer.Gamma28,",
         tests="FullyQualifiedName~MxfHeaderTests"),
    # Clip-wrapped sound comes in pieces of a 25th of a second, FFmpeg's reading (mxf-opatom-pcm: 1920 samples).
    dict(file="src/ManagedCodecs.Containers/Mxf/MxfDemuxer.cs",
         find="audio.AudioSamplingRate.Numerator / 25)", replace="audio.AudioSamplingRate.Numerator / 50)",
         tests="FullyQualifiedName~MxfConformanceTests"),
    # Clip-wrapped pictures are cut by the index entries' stream offsets (mxf-opatom-h264) ...
    dict(file="src/ManagedCodecs.Containers/Mxf/MxfIndex.cs",
         find="long end = i + 1 < offsets.Count ? offsets[i + 1] : size;", replace="long end = size;",
         tests="FullyQualifiedName~MxfConformanceTests|FullyQualifiedName~MxfIndexTests"),
    # ... or by the constant edit unit size where the index has no entries (mxf-opatom-dnxhr).
    dict(file="src/ManagedCodecs.Containers/Mxf/MxfIndex.cs",
         find="else if (EditUnitByteCount > 0)", replace="else if (false)",
         tests="FullyQualifiedName~MxfConformanceTests|FullyQualifiedName~MxfIndexTests"),
    # Only a track's single element is clip-wrapped: frame-wrapped elements stay whole (every OP1a sample).
    dict(file="src/ManagedCodecs.Containers/Mxf/MxfDemuxer.cs",
         find="""                if (at >= 0)
                {
                    return;
                }
""", replace="",
         tests="FullyQualifiedName~MxfConformanceTests"),
    # D-10's sound is an 8-channel AES3 element (SMPTE ST 331 7.1: a CP sound item, element type 10h), given as PCM
    # (mxf-d10-pcm24, mxf-d10-525) ...
    dict(file="src/ManagedCodecs.Containers/Mxf/MxfDemuxer.cs",
         find="=> (trackNumber >> 24) == 0x06 && ((trackNumber >> 8) & 0xFF) == 0x10;", replace="=> false;",
         tests="FullyQualifiedName~MxfConformanceTests"),
    # ... its 16-bit samples the audio's top 16 bits (mxf-d10-525) ...
    dict(file="src/ManagedCodecs.Containers/Mxf/MxfDemuxer.cs",
         find="if (bytes == 3)", replace="if (true)",
         tests="FullyQualifiedName~MxfConformanceTests|FullyQualifiedName~MxfAes3Tests"),
    # ... and each element's sample count from its header's two little-endian bytes (1920 is 0x0780). D-10's pictures
    # are all keyframes (I pictures only, SMPTE ST 356), its index having no entries.
    dict(file="src/ManagedCodecs.Containers/Mxf/MxfDemuxer.cs",
         find=' || MxfLabels.IsD10Container(track.EssenceContainer ?? []);', replace=';',
         tests="FullyQualifiedName~MxfConformanceTests"),
    dict(file="src/ManagedCodecs.Containers/Mxf/MxfDemuxer.cs",
         find="int count = header[1] | (header[2] << 8);", replace="int count = header[1];",
         tests="FullyQualifiedName~MxfConformanceTests"),
    # ---- MXF header metadata (SMPTE ST 377-1 9, Annexes B, F, G)
    # One fill item may come between the partition pack and the primer pack (9.1), as FFmpeg's muxer writes.
    dict(file="src/ManagedCodecs.Containers/Mxf/MxfHeaderMetadata.cs",
         find="if (Klv.IsFill(key))", replace="if (false)",
         tests="FullyQualifiedName~MxfHeaderTests"),
    # An open header's metadata gives way to a closed partition's (6.2.3; the unit test, since FFmpeg's files close it).
    dict(file="src/ManagedCodecs.Containers/Mxf/MxfHeader.cs",
         find="if (partition.IsClosed && partition.HeaderByteCount > 0)", replace="if (false)",
         tests="FullyQualifiedName~MxfHeaderTests"),
    # A multiple descriptor's sub-descriptor is the one whose LinkedTrackID names the track (mxf-prores-pcm16).
    dict(file="src/ManagedCodecs.Containers/Mxf/MxfHeader.cs",
         find=".FirstOrDefault(d => d.UInt32(MxfLabels.LinkedTrackId) == trackId)", replace=".FirstOrDefault()",
         tests="FullyQualifiedName~MxfHeaderTests"),
    # Separate fields store a field: the frame is twice as tall (G.2.1; mxf-h264-interlaced).
    dict(file="src/ManagedCodecs.Containers/Mxf/MxfHeader.cs",
         find="int fields = layout == 1 ? 2 : 1;", replace="int fields = 1;",
         tests="FullyQualifiedName~MxfHeaderTests"),
    # A duration of -1 is unknown (a pipe-written file's open header: mxf-h264-pipe).
    dict(file="src/ManagedCodecs.Containers/Mxf/MxfHeader.cs",
         find="is { } d and >= 0 ? d : null", replace="is { } d ? d : null",
         tests="FullyQualifiedName~MxfHeaderTests"),
    # A file cut short: the essence element the end falls in is the last packet, its bytes as far as they go (FFmpeg's
    # demuxer; mxf-h264-pcm-cut, mxf-h264-pcm-cut-video).
    dict(file="src/ManagedCodecs.Containers/Mxf/MxfDemuxer.cs",
         find="if (!partial || !Klv.Matches(key, EssenceElementPrefix) || length <= valueStart)", replace="if (true)",
         tests="DisplayName~mxf-h264-pcm-cut"),
    # RTSPS (docs/decisions/2026-11-15-live-rtsps.md): rtsps' default port 322, no plain UDP over TLS, and the
    # certificate check, pinned or the system's.
    dict(file="src/ManagedCodecs.Playback/RtspSource.cs",
         find=": HttpTunnel ? (Secure ? 443 : 80) : Secure ? 322 : 554;", replace=": HttpTunnel ? (Secure ? 443 : 80) : 554;",
         tests="FullyQualifiedName~LiveRtspsTests"),
    dict(file="src/ManagedCodecs.Playback/LivePlayer.cs",
         find="if (setup.Status == 461 && source.Secure)", replace="if (false)",
         tests="FullyQualifiedName~LiveRtspsTests"),
    # ---- A stream with sound only (docs/decisions/2026-11-16-live-audio-only.md), which no camera recording has: refused
    # unless RtspSource.Audio asks for sound ...
    dict(file="src/ManagedCodecs.Playback/LivePlayer.cs",
         find="if (!source.Audio)", replace="if (false)",
         tests="FullyQualifiedName~LiveRtspAudioOnlyTests.FailsWithoutAudioSayingSo"),
    # ... the sound's packets make the player Playing ...
    dict(file="src/ManagedCodecs.Playback/LivePlayer.cs",
         find="            SetState(LiveState.Playing);\n            packets(packet);", replace="            packets(packet);",
         tests="FullyQualifiedName~LiveRtspAudioOnlyTests.PlaysTheSoundAsTheDecoderDecodesIt"),
    dict(file="src/ManagedCodecs.Playback/Rtsp/RtspConnection.cs",
         find="return sha.ComputeHash(certificate.GetRawCertData()).AsSpan().SequenceEqual(pinned);", replace="return true;",
         tests="FullyQualifiedName~LiveRtspsTests"),
    dict(file="src/ManagedCodecs.Playback/Rtsp/RtspConnection.cs",
         find="return errors == SslPolicyErrors.None;", replace="return true;",
         tests="FullyQualifiedName~LiveRtspsTests"),
    # Following a file as it is written (Refresh): the element the writer is in waits until whole.
    dict(file="src/ManagedCodecs.Containers/Mxf/MxfDemuxer.cs",
         find="if (!partial || !Klv.Matches(key, EssenceElementPrefix) || length <= valueStart)",
         replace="if (!Klv.Matches(key, EssenceElementPrefix) || length <= valueStart)",
         tests="FullyQualifiedName~MxfFollowTests"),
    # A cut 8-channel AES3 element keeps a sample whose kept channels' words are there (mxf-d10-pcm24-cut).
    dict(file="src/ManagedCodecs.Containers/Mxf/MxfDemuxer.cs",
         find="(size - header.Length + ((8 - channels) * 4)) / (8 * 4)", replace="(size - header.Length) / (8 * 4)",
         tests="DisplayName~mxf-d10-pcm24-cut"),
    # Only an MXF file's mono tracks play as left and right: elsewhere two mono tracks may be two languages (#535).
    dict(file="src/ManagedCodecs.Playback/AudioPipeline.cs",
         find="var right = options.PairMonoTracks && demuxer is MxfDemuxer && track.Channels == 1", replace="var right = options.PairMonoTracks && track.Channels == 1",
         tests="FullyQualifiedName~AudioPlayerTests"),
    # A packet to discard (an edit list's priming) is decoded by the players, for AAC's overlap, and gives nothing.
    dict(file="src/ManagedCodecs.Playback/AudioPipeline.cs",
         find="if (!left && packet.StreamIndex != audio.Right?.StreamIndex)\n",
         replace="if ((!left && packet.StreamIndex != audio.Right?.StreamIndex) || packet.Discard)\n",
         tests="DisplayName~h264-audio-edits"),
    # ---- More than two channels downmixed as FFmpeg's -ac 2 (docs/decisions/2026-11-17-more-than-two-channels.md): the
    # centre at -3 dB ...
    dict(file="src/ManagedCodecs.Playback/Downmix.cs",
         find="2 => (Root, Root),", replace="2 => (1, 1),",
         tests="FullyQualifiedName~DownmixTests"),
    # ... a count with no layout named as FFmpeg's default for it (Matroska's PCM) ...
    dict(file="src/ManagedCodecs.Playback/Downmix.cs",
         find="            mask = Defaults[channels - 3];\n", replace="            return null;\n",
         tests="DisplayName~mkv-pcm-4ch"),
    # ... AAC's layout from its channel configuration (3.0, which isn't the default for three channels) or its program
    # config element (quad, which isn't the default for four) ...
    dict(file="src/ManagedCodecs.Aac/AacDecoder.cs",
         find="_channelMask = _config.Pce?.ChannelMask() ?? ChannelMask(_config.ChannelConfiguration);",
         replace="_channelMask = _config.Pce is null ? ChannelMask(_config.ChannelConfiguration) : 0;",
         tests="DisplayName~aac-quad-pce"),
    dict(file="src/ManagedCodecs.Aac/AacDecoder.cs",
         find="_channelMask = _config.Pce?.ChannelMask() ?? ChannelMask(_config.ChannelConfiguration);",
         replace="_channelMask = _config.Pce?.ChannelMask() ?? 0;",
         tests="DisplayName~aac-3.0"),
    # ... WAVEFORMATEXTENSIBLE's mask (quad) ...
    dict(file="src/ManagedCodecs.Containers/WaveFormat.cs",
         find="            mask = BinaryPrimitives.ReadUInt32LittleEndian(codecPrivate.Span[2..]);\n", replace="",
         tests="DisplayName~wav-pcm-quad"),
    # ... and the layout kept on a frame the priming or the end's padding trims (no multichannel sample is trimmed
    # mid-frame: a unit test).
    dict(file="src/ManagedCodecs.Core/AudioFrame.cs",
         find="new AudioFrame(SampleRate, Channels, count) { ChannelMask = ChannelMask, Ambisonic = Ambisonic, };",
         replace="new AudioFrame(SampleRate, Channels, count) { Ambisonic = Ambisonic, };",
         tests="FullyQualifiedName~DownmixTests.ATrimmedFrameKeepsItsLayout"),
    # ... and that its channels are ambisonic (players decode them to stereo, not as speakers).
    dict(file="src/ManagedCodecs.Core/AudioFrame.cs",
         find="new AudioFrame(SampleRate, Channels, count) { ChannelMask = ChannelMask, Ambisonic = Ambisonic, };",
         replace="new AudioFrame(SampleRate, Channels, count) { ChannelMask = ChannelMask, };",
         tests="FullyQualifiedName~DownmixTests.DecodesAmbisonicsAsTwoCardioids"),
    # PairMonoTracks false plays an MXF file's mono track alone (as players before 0.18.0 did).
    dict(file="src/ManagedCodecs.Playback/AudioPipeline.cs",
         find="var right = options.PairMonoTracks && demuxer", replace="var right = demuxer",
         tests="FullyQualifiedName~AudioPlayerTests"),
    # A clip of sound the file ends in keeps its last bytes, not whole samples only (mxf-opatom-pcm-cut).
    dict(file="src/ManagedCodecs.Containers/Mxf/MxfDemuxer.cs",
         find="long whole = at == _cut ? element.Size :", replace="long whole =",
         tests="DisplayName~mxf-opatom-pcm-cut"),
    # Without the footer's index, a sound clip whose edit unit is a sample is still cut into pieces (mxf-opatom-pcm-cut).
    dict(file="src/ManagedCodecs.Containers/Mxf/MxfDemuxer.cs",
         find="else if (audio.EditRate == (audio.AudioSamplingRate.Numerator, audio.AudioSamplingRate.Denominator))", replace="else if (false)",
         tests="DisplayName~mxf-opatom-pcm-cut"),
    # Drop-frame timecodes skip codes each minute but the tenth (mxf-h264-interlaced's 01:00:00;02).
    dict(file="src/ManagedCodecs.Core/Timecode.cs",
         find="frames += (9L * drop * tens) + (rest > drop ? drop * ((rest - drop) / perMinute) : 0);", replace="",
         tests="FullyQualifiedName~MxfHeaderTests"),

    # ---- Raw H.264: a seek starts at an IDR picture, not at the recovery points FFmpeg's parser also flags as keyframes
    # (an open GOP's pictures shown before one need the GOP before; h264-raw-open-gop).
    dict(file="src/ManagedCodecs.Containers/H264/H264Demuxer.cs",
         find="if (_units[i].Idr)", replace="if (_units[i].Keyframe)",
         tests="DisplayName~h264-raw-open-gop"),

    # ---- MP4 (as FFmpeg reads it)
    # Negative composition offsets in 'ctts': FFmpeg leaves the last two entries out of the shift.
    dict(file="src/ManagedCodecs.Containers/Mp4/Mp4Demuxer.cs",
         find="if (e + 2 < entries && offset < 0 && runLength > 0)", replace="if (offset < 0 && runLength > 0)",
         tests="FullyQualifiedName~Mp4"),
    # ... every dts moves back by the largest of them, and pts keep their times.
    dict(file="src/ManagedCodecs.Containers/Mp4/Mp4Demuxer.cs",
         find="ptsOffsets[i] = checked(ptsOffsets[i] + dtsShift);", replace="",
         tests="FullyQualifiedName~Mp4"),
    # FFmpeg's mov_fix_index: the first pts shown, less leading empty edits, moves to 0 (discarded samples don't count).
    dict(file="src/ManagedCodecs.Containers/Mp4/Mp4Demuxer.cs",
         find="samples.Dts[i] -= late;", replace="",
         tests="FullyQualifiedName~Mp4"),
    dict(file="src/ManagedCodecs.Containers/Mp4/Mp4Demuxer.cs",
         find="if ((samples.Flags[i] & SampleTable.Discard) == 0)", replace="if (true)",
         tests="FullyQualifiedName~Mp4"),
    dict(file="src/ManagedCodecs.Containers/Mp4/Mp4Demuxer.cs",
         find="firstShown - edits[0].Start;", replace="firstShown;",
         tests="FullyQualifiedName~Mp4"),
    # QuickTime audio: the esds inside a 'wave' box.
    dict(file="src/ManagedCodecs.Containers/Mp4/Mp4Demuxer.cs",
         find="|| (FindChild(children, Box.Wave, out var wave) && FindChild(wave, Box.Esds, out esds))", replace="",
         tests="FullyQualifiedName~Mp4|FullyQualifiedName~Aac"),

    # Seeking starts at the last keyframe whose pts is at or before the time: a frame shown at a keyframe's own time
    # decodes from that keyframe, not the one before (FFmpeg's -ss reaches it the same way).
    dict(file="src/ManagedCodecs.Containers/Mp4/Mp4Demuxer.cs",
         find="if (Sizes[i] != 0 && IsKeyframe(i) && Pts(i) <= pts)", replace="if (Sizes[i] != 0 && IsKeyframe(i) && Pts(i) < pts)",
         tests="FullyQualifiedName~SeekTests"),
    # The other stream starts at the same instant, not at its beginning (seeking by the audio, the video's start).
    dict(file="src/ManagedCodecs.Containers/Mp4/Mp4Demuxer.cs",
         find="_videoStart = Video is { } v ? _video.KeyframeAtOrBefore(Timestamps.Rescale(pts, timeBase, v.TimeBase)) : 0;",
         replace="_videoStart = Video is { } v && timeBase == v.TimeBase ? _video.KeyframeAtOrBefore(pts) : 0;",
         tests="FullyQualifiedName~SeekTests"),

    # ---- Matroska (as FFmpeg reads it)
    # The track's CodecDelay moves its timestamps back (AAC's and Opus's first packets at negative times) ...
    dict(file="src/ManagedCodecs.Containers/Matroska/MatroskaDemuxer.cs",
         find="long pts = checked(clusterTime + relative - track.CodecDelayTicks);", replace="long pts = checked(clusterTime + relative);",
         tests="FullyQualifiedName~Matroska"),
    # ... rounded to the nearest tick (Opus's 6.5 ms to 7).
    dict(file="src/ManagedCodecs.Containers/Matroska/MatroskaDemuxer.cs",
         find="track.CodecDelayTicks = (track.CodecDelay + (TimestampScale / 2)) / TimestampScale;",
         replace="track.CodecDelayTicks = track.CodecDelay / TimestampScale;",
         tests="FullyQualifiedName~Matroska"),
    # A lace's frames share its duration out, the remainder to the later ones.
    dict(file="src/ManagedCodecs.Containers/Matroska/MatroskaDemuxer.cs",
         find="long share = (duration * (f + 1) / frames) - (duration * f / frames);", replace="long share = duration / frames;",
         tests="FullyQualifiedName~Matroska"),
    # A lace's duration is the DefaultDuration times its frames, in nanoseconds before the division into ticks.
    dict(file="src/ManagedCodecs.Containers/Matroska/MatroskaDemuxer.cs",
         find=": track.DefaultDuration > 0 ? checked(track.DefaultDuration * frames) / TimestampScale",
         replace=": track.DefaultDuration > 0 ? checked(track.DefaultDuration / TimestampScale * frames)",
         tests="FullyQualifiedName~Matroska"),
    # An unknown-size Cluster ends at the next top-level element.
    dict(file="src/ManagedCodecs.Containers/Matroska/MatroskaDemuxer.cs",
         find="if (unknownSize && Ebml.IsTopLevel(id))", replace="if (false)",
         tests="FullyQualifiedName~Matroska"),
    # A BlockGroup with a ReferenceBlock is no keyframe.
    dict(file="src/ManagedCodecs.Containers/Matroska/MatroskaDemuxer.cs",
         find="AddBlock(blockStart, blockSize, clusterTime, keyframe: !referenced, duration, discardPadding);",
         replace="AddBlock(blockStart, blockSize, clusterTime, keyframe: true, duration, discardPadding);",
         tests="FullyQualifiedName~Matroska"),
    # Without DisplayWidth and DisplayHeight the ratio is 1:1 (they default to the pixel size), as FFmpeg reads it.
    dict(file="src/ManagedCodecs.Containers/Matroska/MatroskaDemuxer.cs",
         find="long displayWidth = track.DisplayWidth > 0 ? track.DisplayWidth : track.Width;", replace="long displayWidth = track.DisplayWidth;",
         tests="FullyQualifiedName~Matroska"),
    # Seeking starts at the last keyframe whose pts is at or before the time.
    dict(file="src/ManagedCodecs.Containers/Matroska/MatroskaDemuxer.cs",
         find="if (entry.Slot == slot && entry.Keyframe && entry.Pts <= pts)", replace="if (entry.Slot == slot && entry.Keyframe && entry.Pts < pts)",
         tests="FullyQualifiedName~SeekTests"),

    # DiscardPadding: positive at the end of the block's last frame, negative at the start of its first ...
    dict(file="src/ManagedCodecs.Containers/Matroska/MatroskaDemuxer.cs",
         find="int skipEnd = f == frames - 1 && padding > 0 ? padding : 0;", replace="int skipEnd = 0;",
         tests="FullyQualifiedName~Matroska|DisplayName~mkv-aac-padding"),
    # ... in samples rounded to nearest, as FFmpeg's av_rescale_q.
    dict(file="src/ManagedCodecs.Containers/Matroska/MatroskaDemuxer.cs",
         find="long samples = ((magnitude * sampleRate) + 500_000_000) / 1_000_000_000;", replace="long samples = magnitude * sampleRate / 1_000_000_000;",
         tests="FullyQualifiedName~Matroska"),
    # The AAC decoder drops the end's samples.
    dict(file="src/ManagedCodecs.Aac/AacDecoder.cs",
         find="var output = frame.Drop(dropped, packet.Discard ? 0 : packet.SkipEndSamples);", replace="var output = frame.Drop(dropped, 0);",
         tests="DisplayName~mkv-aac-padding"),
    # A zlib frame's Adler-32 is checked (a frame cut short inflates without an error otherwise).
    dict(file="src/ManagedCodecs.Containers/Matroska/MatroskaDemuxer.cs",
         find="if (zlib.Length < 6 || BinaryPrimitives.ReadUInt32BigEndian(zlib.AsSpan(zlib.Length - 4)) != ((b << 16) | a))", replace="if (zlib.Length < 6)",
         tests="FullyQualifiedName~MatroskaDemuxerTests"),
    # The Projection's roll is the rotation, -90 as 270.
    dict(file="src/ManagedCodecs.Containers/Matroska/MatroskaDemuxer.cs",
         find="return (((int)roll % 360) + 360) % 360;", replace="return (int)roll;",
         tests="FullyQualifiedName~Matroska|DisplayName~mkv-h264-rotate"),

    # A stream's duration as FFmpeg gives it (VideoProbe's against ffprobe's): an edit lasts no longer than the samples it
    # takes (JM's field-picture files) ...
    dict(file="src/ManagedCodecs.Containers/Mp4/Mp4Demuxer.cs",
         find="return Math.Min(edited, total);", replace="return edited;",
         tests="FullyQualifiedName~VideoProbeTests"),
    # ... and a fragmented file's samples outlast its 'mdhd'.
    dict(file="src/ManagedCodecs.Containers/Mp4/Mp4Demuxer.cs",
         find="return Math.Max(MediaDuration, total);", replace="return MediaDuration;",
         tests="FullyQualifiedName~VideoProbeTests"),
    # ... and without an edit list, the shorter of 'mdhd' and the samples (mp4-mdhd-duration: the video's 'mdhd', the
    # audio's samples).
    dict(file="src/ManagedCodecs.Containers/Mp4/Mp4Demuxer.cs",
         find="? Math.Min(MediaDuration, total) :", replace="? MediaDuration :",
         tests="FullyQualifiedName~VideoProbeTests"),
    dict(file="src/ManagedCodecs.Containers/Mp4/Mp4Demuxer.cs",
         find="? Math.Min(MediaDuration, total) :", replace="? total :",
         tests="FullyQualifiedName~VideoProbeTests"),
    # ... and a Matroska file's is its Segment's Duration from the earliest packet, not each stream's start plus it.
    dict(file="src/ManagedCodecs.Thumbnails/VideoProbe.cs",
         find="bool segmentDuration = demuxer is MatroskaDemuxer;", replace="bool segmentDuration = false;",
         tests="FullyQualifiedName~VideoProbeTests"),
    # ... and a stream starts past the samples its first packet skips (h264-mp3*: MP3's encoder delay, 1105 samples into
    # a packet the edit list starts inside).
    dict(file="src/ManagedCodecs.Thumbnails/VideoProbe.cs",
         find="Math.Min(s.Start, packet.Pts + skip)", replace="Math.Min(s.Start, packet.Pts)",
         tests="FullyQualifiedName~VideoProbeTests"),
    # ... and in AVI a stream without a duration (PCM, by dwSampleSize) ends nothing: avi-mjpeg-pcm-u8's audio runs past
    # its video, and ffprobe's duration is the video's (the camera AVIs in realworld.py too).
    dict(file="src/ManagedCodecs.Thumbnails/VideoProbe.cs",
         find="bool durationsOnly = demuxer is AviDemuxer;", replace="bool durationsOnly = false;",
         tests="DisplayName~avi-mjpeg-pcm-u8"),
    # The probe's H.264 frame size is the SPS's visible area or the container's crop of it, as the decoder's frames.
    dict(file="src/ManagedCodecs.H264/H264Decoder.cs",
         find="return TakesContainerSize(sps, stream.Width, stream.Height) ? (stream.Width, stream.Height) : (sps.Width, sps.Height);",
         replace="return (stream.Width, stream.Height);",
         tests="FullyQualifiedName~VideoProbeTests"),

    # ---- AAC
    # A FAAC stream's encoder delay, which FFmpeg skips (its name in a fill element).
    dict(file="src/ManagedCodecs.Aac/AacDecoder.cs",
         find="private const int FaacDelay = 1024;", replace="private const int FaacDelay = 0;",
         tests="FullyQualifiedName~AacConformanceTests"),
    # A frame's pts moves by the samples dropped from its start, counted at the output rate (with SBR twice the core's).
    dict(file="src/ManagedCodecs.Aac/AacDecoder.cs",
         find="long denominator = (long)SampleRate * timeBase.Numerator;", replace="long denominator = (long)_config.SampleRate * timeBase.Numerator;",
         tests="FullyQualifiedName~FramePtsMatchFfmpeg"),
    dict(file="src/ManagedCodecs.Aac/AacDecoder.cs",
         find="output.Pts = packet.Pts + SamplesToTime(dropped);", replace="output.Pts = packet.Pts;",
         tests="FullyQualifiedName~FramePtsMatchFfmpeg"),
    # Parametric stereo's mixing procedure Rb, which only the patched-FDK heaacv2-rb sample sends, and its rho taken as at
    # least 0.05, as FFmpeg takes it.
    dict(file="src/ManagedCodecs.Aac/Sbr/PsProcessor.cs",
         find="bool rb = hasData && data.EnableIcc ? data.IccMode >= 3 : _lastRb;", replace="bool rb = false;",
         tests="DisplayName~heaacv2-rb"),
    dict(file="src/ManagedCodecs.Aac/Sbr/PsProcessor.cs",
         find="rho = Math.Max(rho, 0.05);", replace="rho = Math.Max(rho, -1);",
         tests="DisplayName~heaacv2-rb"),
    # Parametric stereo's phase parameters (IPD, OPD), which only the patched-FDK heaacv2-ipd sample sends, applied as
    # FFmpeg applies them: the frame's enable_ipdopd, smoothed over envelopes, and in the two sub-subbands of negative
    # frequency the previous envelope's imaginary parts negated at the start only.
    dict(file="src/ManagedCodecs.Aac/Sbr/PsProcessor.cs",
         find="bool phases = hasData ? data.EnableIpdOpd : _lastIpdOpd;", replace="bool phases = false;",
         tests="DisplayName~heaacv2-ipd"),
    dict(file="src/ManagedCodecs.Aac/Sbr/PsProcessor.cs",
         find="_ipdHistory[bin] = ipd & 63;", replace="_ipdHistory[bin] = 0;",
         tests="DisplayName~heaacv2-ipd"),
    dict(file="src/ManagedCodecs.Aac/Sbr/PsProcessor.cs",
         find="negated: (0, 1));", replace="negated: (-1, -1));",
         tests="DisplayName~heaacv2-ipd"),
    dict(file="src/ManagedCodecs.Aac/Sbr/PsProcessor.cs",
         find="var dg = new Matrix((hIm[bin] - g0.M11) / length,", replace="var dg = new Matrix(((sign * hIm[bin]) - g0.M11) / length,",
         tests="DisplayName~heaacv2-ipd"),
    # Parametric stereo in 34 bands, which only the patched-FDK heaacv2-34 and heaacv2-34-ipd samples send, as FFmpeg
    # processes it: 34 bands when either IID or ICC is in 34, a switch clearing the decorrelator and moving the matrices,
    # its 8-band filter's prototype of its own, the decay's cutoff at QMF band 5, the phases' imaginary parts negated in
    # groups 9 to 13 and taken from the stale envelope slots above the phase bands, and the phase history cleared.
    dict(file="src/ManagedCodecs.Aac/Sbr/PsProcessor.cs",
         find="_is34 = (data.EnableIid && data.IidBands == 34) || (data.EnableIcc && data.IccBands == 34);",
         replace="_is34 = (data.EnableIid && data.IidBands == 34) && (data.EnableIcc && data.IccBands == 34);",
         tests="DisplayName~heaacv2-34"),
    dict(file="src/ManagedCodecs.Aac/Sbr/PsProcessor.cs",
         find="Filters(Prototype8Fine, 8)", replace="Filters(Prototype8, 8)",
         tests="DisplayName~heaacv2-34"),
    dict(file="src/ManagedCodecs.Aac/Sbr/PsProcessor.cs",
         find="decayCutoff: 5,", replace="decayCutoff: 3,",
         tests="DisplayName~heaacv2-34"),
    dict(file="src/ManagedCodecs.Aac/Sbr/PsProcessor.cs",
         find="negated: (9, 13));", replace="negated: (9, 11));",
         tests="DisplayName~heaacv2-34-ipd"),
    dict(file="src/ManagedCodecs.Aac/Sbr/PsProcessor.cs",
         find="hIm[(m * MaxBins) + bin] = _imSlots[m][e + 1][bin];", replace="hIm[(m * MaxBins) + bin] = 0;",
         tests="DisplayName~heaacv2-34-ipd"),
    dict(file="src/ManagedCodecs.Aac/Sbr/PsProcessor.cs",
         find="            MapValues(_previousH[m], to34);\n", replace="",
         tests="DisplayName~heaacv2-34"),
    dict(file="src/ManagedCodecs.Aac/Sbr/PsProcessor.cs",
         find="            MapValues(_previousHIm[m], to34);\n", replace="",
         tests="DisplayName~heaacv2-34-ipd"),
    dict(file="src/ManagedCodecs.Aac/Sbr/PsProcessor.cs",
         find="        Array.Clear(_ipdHistory);\n", replace="",
         tests="DisplayName~heaacv2-34-ipd"),
    dict(file="src/ManagedCodecs.Aac/Sbr/PsProcessor.cs",
         find="        Array.Clear(_energy);\n", replace="",
         tests="FullyQualifiedName~SwitchStartsTheDecorrelatorOver"),
    dict(file="src/ManagedCodecs.Aac/Sbr/PsProcessor.cs",
         find="        m[1] = (p[0] + p[1]) / 2;", replace="        m[1] = p[0];",
         tests="FullyQualifiedName~ParameterMapsMatchFfmpeg"),
    dict(file="src/ManagedCodecs.Aac/Sbr/PsProcessor.cs",
         find="            values[1] = (p[0] + p[1]) / 2;", replace="            values[1] = p[0];",
         tests="FullyQualifiedName~MatrixValueMapsMatchFfmpeg"),
    # The phase parameters' band count kept from the last header that enabled IID, as FFmpeg keeps it (heaacv2-ipd's
    # first phases come under a header without IID; its output there stays within the SBR bound, so a parsing test).
    dict(file="src/ManagedCodecs.Aac/Sbr/PsData.cs",
         find="PhaseBands = EnableIid ? PhaseBandCounts[IidMode % 3] : PhaseBands;", replace="PhaseBands = PhaseBandCounts[IidMode % 3];",
         tests="FullyQualifiedName~PhaseBandsFollowTheLastHeaderWithIid"),
    # A frame without envelopes under a coarse header, keeping fine IID indices from before (two fuzzing findings, which
    # indexed past the coarse scale factors): rejected, as FFmpeg rejects it.
    dict(file="src/ManagedCodecs.Aac/Sbr/PsProcessor.cs",
         find="if (hasData && data.EnableIid && _lastIid.AsSpan(0, layout.Bins).ContainsAnyExceptInRange(data.FineIid ? -15 : -7, data.FineIid ? 15 : 7))",
         replace="if (false)",
         tests="DisplayName~ps-fine-iid-kept-by-coarse-header"),
    # A pulse on a zero quantized value goes negative (4.6.3.3: x_quant > 0 adds the amplitude, else subtracts it); only
    # the hand-built aac-pulse sample (tools/make-aac-pulse.py) has pulse data.
    dict(file="src/ManagedCodecs.Aac/AacDecoder.cs",
         find="q[k] += q[k] > 0 ? stream.PulseAmplitude[i] : -stream.PulseAmplitude[i];",
         replace="q[k] += q[k] >= 0 ? stream.PulseAmplitude[i] : -stream.PulseAmplitude[i];",
         tests="DisplayName~aac-pulse"),
    # Channel configuration 7 as FFmpeg's 7.1, not the spec's outside front pair.
    dict(file="src/ManagedCodecs.Aac/AacDecoder.cs",
         find="7 => [1, 2, 0, 7, 5, 6, 3, 4],", replace="7 => [1, 2, 0, 7, 3, 4, 5, 6],",
         tests="FullyQualifiedName~AacConformanceTests"),

    # ---- H.264 transforms
    # The 16-bit 4x4 transform takes only coefficients under 2^11, whose sums fit 16 bits; JM's encoder with scaling
    # matrices writes larger ones (jm-planes-qm), which go to the 32-bit transform.
    dict(file="src/ManagedCodecs.H264/Transform.cs",
         find="(magnitudes & Vector128.Create(~2047))", replace="(magnitudes & Vector128.Create(int.MinValue))",
         tests="DisplayName~jm-planes-qm"),
    # The 16-bit 8x8 transform takes only coefficients under 2^9, whose sums fit 16 bits (the random test's larger
    # ones overflow without it).
    dict(file="src/ManagedCodecs.H264/Transform.cs",
         find="(magnitudes & Vector128.Create(~511))", replace="(magnitudes & Vector128.Create(int.MinValue))",
         tests="FullyQualifiedName~TransformTests"),

    # run_before's codes longer than 3 bits (runs of 7 to 14, only with more than 6 zeros left) come from their
    # leading zeros, not the table.
    dict(file="src/ManagedCodecs.H264/Cavlc.cs",
         find="return zeros + 4;", replace="return zeros + 3;",
         tests="FullyQualifiedName~H264"),
    # suffixLength grows above its threshold and no further than 6, by arithmetic (Cavlc.ReadResidualBlock).
    dict(file="src/ManagedCodecs.H264/Cavlc.cs",
         find="(3 << (suffixLength - 1)) - magnitude)", replace="(3 << (suffixLength - 1)) - 1 - magnitude)",
         tests="FullyQualifiedName~H264"),
    dict(file="src/ManagedCodecs.H264/Cavlc.cs",
         find="if (suffixLength < 6)", replace="if (suffixLength < 7)",
         tests="FullyQualifiedName~H264"),
    # CABAC's signs without branches (Cabac.BypassSign): a bin of 1 is a negative level and takes the range off the value.
    dict(file="src/ManagedCodecs.H264/Cabac.cs",
         find="(scaledRange & below)", replace="scaledRange",
         tests="FullyQualifiedName~CabacTests"),
    dict(file="src/ManagedCodecs.H264/Cabac.cs",
         find="int negative = ~(int)below;", replace="int negative = (int)below;",
         tests="FullyQualifiedName~CabacTests"),

    # The VUI's signal as FFmpeg reads it (H.264 E.2.1; the frames' colour properties). A VUI without chroma_loc_info
    # means left, whatever the chroma format: libx264's and OpenH264's streams (h264-color-*, name.color).
    dict(file="src/ManagedCodecs.H264/ParameterSets.cs",
         find="var location = ChromaLocation.Left;", replace="var location = ChromaLocation.Unspecified;",
         tests="FullyQualifiedName~VideoSignalTests.EmptyVui|DisplayName~h264-color-bt709"),
    # FFmpeg's av_image_check_sar: a ratio that shows the frame as nothing wide (or high) is unknown; no encoder writes one.
    dict(file="src/ManagedCodecs.H264/VideoSignal.cs",
         find="return shown > 0 ? ratio : new(0, 1);", replace="return ratio;",
         tests="FullyQualifiedName~VideoSignalTests"),
    # Matrix coefficients FFmpeg 6.1 does not name (15 and up, IPT-C2 and YCgCo-R among them) are unspecified to it.
    dict(file="src/ManagedCodecs.Core/ColorCodes.cs",
         find="value is >= 0 and <= 14 ? (ColorMatrix)value", replace="value is >= 0 and <= 255 ? (ColorMatrix)value",
         tests="FullyQualifiedName~VideoSignalTests"),
    # The container's colour and ratio as FFmpeg gives frames them: the VUI's range wins over 'colr' where it sends one
    # (h264-colr-conflict), the container's ratio over the VUI's (h264-pasp-conflict, ffprobe's
    # av_guess_sample_aspect_ratio), and an 'nclx' without its range flag means limited (h264-colr-only).
    dict(file="src/ManagedCodecs.H264/VideoSignal.cs",
         find="frame.ColorRange = RangeSent || stream is null ? Range : stream.ColorRange;", replace="frame.ColorRange = stream is null ? Range : stream.ColorRange;",
         tests="DisplayName~h264-colr-conflict"),
    dict(file="src/ManagedCodecs.H264/VideoSignal.cs",
         find="stream is { SampleAspectRatio.Numerator: > 0 } ? stream.SampleAspectRatio : ", replace="",
         tests="DisplayName~h264-pasp-conflict"),
    dict(file="src/ManagedCodecs.Containers/Mp4/Mp4Demuxer.cs",
         find="? ColorRange.Full : ColorRange.Limited) : Color.Range;", replace="? ColorRange.Full : ColorRange.Unspecified) : Color.Range;",
         tests="FullyQualifiedName~Mp4DemuxerTests|DisplayName~h264-colr-only"),
    # FFmpeg's codec context keeps the range and colour description an SPS leaves out (h264_init_ps).
    dict(file="src/ManagedCodecs.H264/VideoSignal.cs",
         find="var signal = RangeSent ? this : this with { Range = previous.Range, RangeSent = previous.RangeSent };", replace="var signal = this;",
         tests="FullyQualifiedName~VideoSignalTests"),
    dict(file="src/ManagedCodecs.H264/VideoSignal.cs",
         find="if (ColourSent)\n        {\n            return signal;", replace="if (true)\n        {\n            return signal;",
         tests="FullyQualifiedName~VideoSignalTests"),
    # The decoder's signal reaches each frame (and the conformance tests compare it with name.color).
    dict(file="src/ManagedCodecs.H264/H264Decoder.cs",
         find="_signal = sps.Signal.After(_signal);", replace="",
         tests="DisplayName~h264-color-bt2020-pq"),
    # ---- SMPTE RDD 36 (src/ManagedCodecs.Rdd36/CLAUDE.md). RDD 36 qualifies an inverse transform's accuracy rather than
    # fixing its arithmetic; the decoder's follows FFmpeg's, found by measuring it (docs/decisions/2026-11-15-rdd36-decoder.md).
    # W3 is 19265, not the 19266 the definition rounds to (a measured block tells them apart).
    dict(file="src/ManagedCodecs.Rdd36/Rdd36Idct.cs",
         find="private const int W3 = 19265;", replace="private const int W3 = 19266;",
         tests="FullyQualifiedName~Rdd36"),
    # The rows' rounding constant (2^14), which the first sample of many blocks depends on.
    dict(file="src/ManagedCodecs.Rdd36/Rdd36Idct.cs",
         find="int a0 = (W4 * x0) + (1 << (RowShift - 1));", replace="int a0 = W4 * x0;",
         tests="FullyQualifiedName~Rdd36"),
    # The clamp: 4 to 1019, the levels between BT.601's timing references (7.5.1 allows either clamp).
    dict(file="src/ManagedCodecs.Rdd36/Rdd36Idct.cs",
         find="private const int MinSample = 4;", replace="private const int MinSample = 0;",
         tests="FullyQualifiedName~Rdd36"),
    dict(file="src/ManagedCodecs.Rdd36/Rdd36Idct.cs",
         find="private const int MaxSample = 1019;", replace="private const int MaxSample = 1023;",
         tests="FullyQualifiedName~Rdd36"),
    # The shortcuts give what the full transform gives: a row with only its first coefficient, a block with only its
    # first row, and a row of zeros (whose stack memory is not zero by itself).
    dict(file="src/ManagedCodecs.Rdd36/Rdd36Idct.cs",
         find="rows.Slice(at, 8).Fill((x0 + 1) >> 1);", replace="rows.Slice(at, 8).Fill(x0 >> 1);",
         tests="FullyQualifiedName~Rdd36"),
    dict(file="src/ManagedCodecs.Rdd36/Rdd36Idct.cs",
         find="ushort sample = Clamp(((rows[u] + 8) >> 4) + Bias);", replace="ushort sample = Clamp((rows[u] >> 4) + Bias);",
         tests="FullyQualifiedName~Rdd36"),
    dict(file="src/ManagedCodecs.Rdd36/Rdd36Idct.cs",
         find="rows.Slice(at, 8).Clear();", replace="",
         tests="FullyQualifiedName~Rdd36"),
    # Coefficients wrap to 16 bits, where no picture's reach (FFmpeg's C and SIMD transforms disagree beyond).
    dict(file="src/ManagedCodecs.Rdd36/Rdd36Coefficients.cs",
         find="unchecked((short)(level * scale))", replace="(short)Math.Clamp(level * scale, short.MinValue, short.MaxValue)",
         tests="FullyQualifiedName~Rdd36DecoderTests"),
    # The reserved quantization_index values as FFmpeg takes them: 0 as 1, above 224 as 224 (rdd36-rw-reserved-index).
    dict(file="src/ManagedCodecs.Rdd36/Rdd36SliceDecoder.cs",
         find="int index = Math.Clamp(quantizationIndex, 1, 224);", replace="int index = quantizationIndex;",
         tests="FullyQualifiedName~Rdd36"),
    # Interlaced frames: a field's blocks by the interlaced scan (Figure 5), the bottom field in the odd rows, the second
    # picture where the first's picture_size ends, and the odd row of an odd height the top field's (no encoder takes one).
    dict(file="src/ManagedCodecs.Rdd36/Rdd36SliceDecoder.cs",
         find="header.InterlaceMode == 0 ? Rdd36Tables.ProgressiveScan : Rdd36Tables.InterlacedScan", replace="Rdd36Tables.ProgressiveScan",
         tests="FullyQualifiedName~Rdd36"),
    dict(file="src/ManagedCodecs.Rdd36/Rdd36Decoder.cs",
         find="bool topFirst = header.InterlaceMode == 1;", replace="bool topFirst = interlaced;",
         tests="FullyQualifiedName~Rdd36"),
    dict(file="src/ManagedCodecs.Rdd36/Rdd36Decoder.cs",
         find="int topHeight = (header.Height + 1) / 2;", replace="int topHeight = header.Height / 2;",
         tests="FullyQualifiedName~Rdd36DecoderTests"),
    # 4:4:4: the 12-bit transform's own arithmetic (W4 one less than 2^15; a row with only its first coefficient, which
    # that W4 makes a rule and no shortcut; the mid-range level added in 16 bits; the clamp), and a frame's sampling
    # taken from chroma_format in version 0 too, as FFmpeg's encoders write it.
    dict(file="src/ManagedCodecs.Rdd36/Rdd36Idct12.cs",
         find="private const int W4 = 32767;", replace="private const int W4 = 32768;",
         tests="FullyQualifiedName~Rdd36"),
    dict(file="src/ManagedCodecs.Rdd36/Rdd36Idct12.cs",
         find="if ((x1 | x2 | x3 | x4 | x5 | x6 | x7) == 0)", replace="if (false)",
         tests="FullyQualifiedName~Rdd36"),
    dict(file="src/ManagedCodecs.Rdd36/Rdd36Idct12.cs",
         find="private const int RowRounding = 2;", replace="private const int RowRounding = 1;",
         tests="FullyQualifiedName~Rdd36"),
    dict(file="src/ManagedCodecs.Rdd36/Rdd36Idct12.cs",
         find="unchecked((short)(y0 + RowBias)) + RowRounding", replace="unchecked((short)(y0 + RowBias + RowRounding))",
         tests="FullyQualifiedName~Rdd36"),
    dict(file="src/ManagedCodecs.Rdd36/Rdd36Idct12.cs",
         find="private const int MaxSample = 4091;", replace="private const int MaxSample = 4095;",
         tests="FullyQualifiedName~Rdd36"),
    dict(file="src/ManagedCodecs.Rdd36/Rdd36SliceDecoder.cs",
         find="int chromaWidth = is444 ? header.Width : (header.Width + 1) / 2;", replace="int chromaWidth = (header.Width + 1) / 2;",
         tests="FullyQualifiedName~Rdd36"),
    dict(file="src/ManagedCodecs.Rdd36/Rdd36Decoder.cs",
         find="if (header.AlphaChannelType != 0 && header.ChromaFormat != 3)", replace="if ((header.AlphaChannelType != 0 && header.ChromaFormat != 3) || (header.ChromaFormat == 3 && header.BitstreamVersion == 0))",
         tests="FullyQualifiedName~Rdd36"),
    # Alpha: to 12 bits as FFmpeg takes it (8 bits repeated, 16 cut), values for the columns past the right edge but none
    # for the rows below the bottom one (7.5.3), differences modulo the alpha's size, and a run past the end refused.
    dict(file="src/ManagedCodecs.Rdd36/Rdd36SliceDecoder.cs",
         find="(alpha << 4) | (alpha >> 4)", replace="alpha << 4",
         tests="FullyQualifiedName~Rdd36"),
    dict(file="src/ManagedCodecs.Rdd36/Rdd36SliceDecoder.cs",
         find=": alpha >> 4);", replace=": Math.Min((alpha + 8) >> 4, 4095));",
         tests="FullyQualifiedName~Rdd36"),
    dict(file="src/ManagedCodecs.Rdd36/Rdd36SliceDecoder.cs",
         find="int rows = Math.Min(16, height - y);\n        int alpha", replace="int rows = 16;\n        int alpha",
         tests="FullyQualifiedName~Rdd36"),
    dict(file="src/ManagedCodecs.Rdd36/Rdd36SliceDecoder.cs",
         find="alpha &= mask;", replace="",
         tests="FullyQualifiedName~Rdd36"),
    dict(file="src/ManagedCodecs.Rdd36/Rdd36SliceDecoder.cs",
         find="        if (run > (16 - rows) * sliceWidth)\n", replace="        if (false)\n",
         tests="FullyQualifiedName~Rdd36"),
    # FFmpeg's encoders code alpha for all 16 rows of the last slices and leave out a last run of one.
    dict(file="src/ManagedCodecs.Rdd36/Rdd36SliceDecoder.cs",
         find="run > (16 - rows) * sliceWidth", replace="run != 0",
         tests="FullyQualifiedName~Rdd36"),
    dict(file="src/ManagedCodecs.Rdd36/Rdd36SliceDecoder.cs",
         find="reader.OnlyPaddingLeft ? 1 : reader", replace="reader",
         tests="FullyQualifiedName~Rdd36"),
    dict(file="src/ManagedCodecs.Rdd36/Rdd36SliceDecoder.cs",
         find="if (row == rows - 1 && column == sliceWidth - 1)", replace="if (true)",
         tests="FullyQualifiedName~Rdd36"),
    # Single values are stored without a Fill, but not past the right edge; a window from nine bytes only where they all
    # are, and from the data's last eight, or fewer, after that.
    dict(file="src/ManagedCodecs.Rdd36/Rdd36SliceDecoder.cs",
         find="run == 1 && column < line.Length", replace="run == 1",
         tests="FullyQualifiedName~Rdd36"),
    dict(file="src/ManagedCodecs.Rdd36/Rdd36BitReader.cs",
         find="if (left > 64)", replace="if (left >= 64)",
         tests="FullyQualifiedName~Rdd36BitReaderTests"),
    dict(file="src/ManagedCodecs.Rdd36/Rdd36BitReader.cs",
         find="left == 0 ? 0 : _last", replace="_last",
         tests="FullyQualifiedName~Rdd36BitReaderTests"),
    # Rules of the document only some streams reach: a DC difference negated after a negative one (Table 9's text),
    # the end of a component's data with up to 31 zero bits left (rdd36-rw-zero-bytes), colour codes 0 and 2 both
    # unknown (the container's then; rdd36-aw-colour), and the limited range of 7.5.1.
    dict(file="src/ManagedCodecs.Rdd36/Rdd36Coefficients.cs",
         find="            if (previousDifference < 0)", replace="            if (false)",
         tests="FullyQualifiedName~Rdd36"),
    dict(file="src/ManagedCodecs.Rdd36/Rdd36BitReader.cs",
         find="_lengthInBits - _position <= 31", replace="_lengthInBits - _position <= 7",
         tests="FullyQualifiedName~Rdd36"),
    dict(file="src/ManagedCodecs.Rdd36/Rdd36Decoder.cs",
         find="private static bool Specified(int code) => code is not (0 or 2);", replace="private static bool Specified(int code) => code != 2;",
         tests="FullyQualifiedName~Rdd36"),
    dict(file="src/ManagedCodecs.Rdd36/Rdd36Decoder.cs",
         find="frame.ColorRange = ColorRange.Limited;", replace="frame.ColorRange = _stream?.ColorRange ?? ColorRange.Unspecified;",
         tests="FullyQualifiedName~Rdd36"),
    # Speed: what the fast coefficient reader must get right that few streams show (the first DC coefficient is no
    # difference; a difference's sign turns with the one before it; codes longer than the tables' index), the
    # vector transforms' two rules for 12 bits, a frame's own matrices, and a thread's exception thrown as itself.
    dict(file="src/ManagedCodecs.Rdd36/Rdd36Coefficients.cs",
         find="previousDifference = block == 0 ? 3 : difference;", replace="previousDifference = difference;",
         tests="FullyQualifiedName~Rdd36CoefficientsTests"),
    dict(file="src/ManagedCodecs.Rdd36/Rdd36Coefficients.cs",
         find="-(symbol & 1) ^ (previousDifference >> 31)", replace="-(symbol & 1)",
         tests="FullyQualifiedName~Rdd36CoefficientsTests"),
    dict(file="src/ManagedCodecs.Rdd36/Rdd36Coefficients.cs",
         find="levelBook = Levels.Offset(levelSymbol);\n            }", replace="levelBook = 0;\n            }",
         tests="FullyQualifiedName~Rdd36CoefficientsTests"),
    dict(file="src/ManagedCodecs.Rdd36/Rdd36IdctVector.cs",
         find="x0 = ((x0 + Vector256.Create(T.RowBias)) << 16) >> 16;", replace="x0 += Vector256.Create(T.RowBias);",
         tests="FullyQualifiedName~Rdd36IdctTests"),
    dict(file="src/ManagedCodecs.Rdd36/Rdd36IdctVector.cs",
         find="x0 = ((x0 + Vector128.Create(T.RowBias)) << 16) >> 16;", replace="x0 += Vector128.Create(T.RowBias);",
         tests="FullyQualifiedName~Rdd36IdctTests"),
    dict(file="src/ManagedCodecs.Rdd36/Rdd36Idct12.cs",
         find="HasFlatRows => true;", replace="HasFlatRows => false;",
         tests="FullyQualifiedName~Rdd36IdctTests"),
    dict(file="src/ManagedCodecs.Rdd36/Rdd36SliceDecoder.cs",
         find="public void Start() => _lastScale = 0;", replace="public void Start()\n    {\n    }",
         tests="FullyQualifiedName~Rdd36"),
    dict(file="src/ManagedCodecs.Rdd36/Rdd36Decoder.cs",
         find="failed?.Throw();", replace="",
         tests="FullyQualifiedName~Rdd36DecoderTests"),
    dict(file="src/ManagedCodecs.Rdd36/Rdd36Decoder.cs",
         find="if (row < failedRow)", replace="if (failed is null)",
         tests="FullyQualifiedName~Rdd36DecoderTests.ThrowsTheUppermost", repeat=5),
    # WorkerThreads.Run waits for the threads at work, and lets none begin afterwards.
    dict(file="src/ManagedCodecs.Core/WorkerThreads.cs",
         find="_allDone.Wait();", replace="",
         tests="FullyQualifiedName~WorkerThreadsTests.ReturnsWhenNoCallIsLeft", repeat=5),
    dict(file="src/ManagedCodecs.Core/WorkerThreads.cs",
         find="_stop = false;", replace="",
         tests="FullyQualifiedName~WorkerThreadsTests"),
    dict(file="src/ManagedCodecs.Rdd36/Rdd36Decoder.cs",
         find="_rowThreads?.Stop();", replace="",
         tests="FullyQualifiedName~Rdd36DecoderTests"),
    dict(file="src/ManagedCodecs.Core/WorkerThreads.cs",
         find="            _toStart = 0;\n            _work = null;\n", replace="",
         tests="FullyQualifiedName~WorkerThreadsTests.ReturnsWhenNoCallIsLeft", repeat=5),
    # A thread looks out for work only after a short wait, and AacDecoder's, which has no Flush, end soon.
    dict(file="src/ManagedCodecs.Core/WorkerThreads.cs",
         find="            if (soon)\n", replace="            if (_spin > 0)\n",
         tests="FullyQualifiedName~WorkerThreadsTests"),
    dict(file="src/ManagedCodecs.Core/WorkerThreads.cs",
         find="soon = Stopwatch.GetTimestamp() - idleSince < 2 * _spin;", replace="",
         tests="FullyQualifiedName~WorkerThreadsTests"),
    dict(file="src/ManagedCodecs.Aac/AacDecoder.cs",
         find='"AAC channels", TimeSpan.FromSeconds(0.2)', replace='"AAC channels", TimeSpan.FromSeconds(2)',
         tests="FullyQualifiedName~ThreadsEndSoonAfterTheLastFrame"),
    dict(file="src/ManagedCodecs.Aac/AacDecoder.cs",
         find="Math.Min(Math.Min(_threads, _config.Channels), Environment.ProcessorCount) - 1", replace="_threads - 1",
         tests="FullyQualifiedName~ThreadsEndSoonAfterTheLastFrame"),
    # ---- MJPEG
    # FFmpeg takes an image of less than 3/4 of the stream's height (integer division) as a field.
    dict(file="src/ManagedCodecs.Mjpeg/MjpegDecoder.cs",
         find="height < _streamHeight * 3 / 4", replace="height <= _streamHeight * 3 / 4",
         tests="FullyQualifiedName~Mjpeg"),
    # FFmpeg's colour properties for JPEG (T.81 leaves them open): a gray image's range is unspecified, not full
    # (gray.avi, ImageMagick's), and its encoder's "CS=ITU601" comment means limited range (mjpeg-limited-range.avi).
    dict(file="src/ManagedCodecs.Mjpeg/MjpegDecoder.cs",
         find="frame.Format == PixelFormat.Gray8 ? _stream?.ColorRange ?? ColorRange.Unspecified : ", replace="",
         tests="FullyQualifiedName~Mjpeg"),
    dict(file="src/ManagedCodecs.Mjpeg/MjpegDecoder.cs",
         find="_limitedRange = true;", replace="_limitedRange = false;",
         tests="FullyQualifiedName~Mjpeg"),
    # MJPEG frames take the container's aspect ratio where it has one, over the JFIF density, as ffprobe shows FFmpeg's
    # frames (mjpeg-vprp-conflict: AVI's 'vprp' 4:3 over JFIF's 2:1).
    dict(file="src/ManagedCodecs.Mjpeg/MjpegDecoder.cs",
         find="frame.SampleAspectRatio = _stream is { SampleAspectRatio.Numerator: > 0 } ? _stream.SampleAspectRatio : _aspectRatio;",
         replace="frame.SampleAspectRatio = _aspectRatio;",
         tests="DisplayName~mjpeg-vprp-conflict"),
    # MJPEG frames take the container's primaries and transfer, which JPEG has none of (mjpeg-colr).
    dict(file="src/ManagedCodecs.Mjpeg/MjpegDecoder.cs",
         find="frame.ColorPrimaries = _stream?.ColorPrimaries ?? ColorPrimaries.Unspecified;", replace="frame.ColorPrimaries = ColorPrimaries.Unspecified;",
         tests="DisplayName~mjpeg-colr"),
    # Damaged images as FFmpeg's decoder decodes them (src/ManagedCodecs.Mjpeg/CLAUDE.md, measured against it): a cut
    # scan stops after the MCU that read past the data, which is still decoded (mjpeg-cut*) ...
    dict(file="src/ManagedCodecs.Mjpeg/MjpegDecoder.cs",
         find="ClearScanFrom(frame, scan, mcusX, mcusY, mcu + 1, 0);", replace="ClearScanFrom(frame, scan, mcusX, mcusY, mcu, 0);",
         tests="DisplayName~mjpeg-cut"),
    # ... the frame marked damaged ...
    dict(file="src/ManagedCodecs.Mjpeg/MjpegDecoder.cs",
         find="frame.Damaged = true;\n        for (int mcu = firstMcu;", replace="for (int mcu = firstMcu;",
         tests="FullyQualifiedName~MjpegDecoderTests"),
    # ... a code that is not valid stops it too, the frame given, not refused ...
    dict(file="src/ManagedCodecs.Mjpeg/MjpegDecoder.cs",
         find="ClearScanFrom(frame, scan, mcusX, mcusY, mcu, blockInMcu);\n                return;", replace="throw;",
         tests="FullyQualifiedName~MjpegDecoderTests"),
    # ... the 0xFF of the marker after the data is read as data (mjpeg-cut-eoi), and with a fill byte before the
    # marker, the marker's code after it (mjpeg-cut-ff-eoi) ...
    dict(file="src/ManagedCodecs.Mjpeg/JpegBitReader.cs",
         find="        if (marker.IsEmpty)\n        {\n            return [];", replace="        if (marker.Length >= 0)\n        {\n            return [];",
         tests="DisplayName~mjpeg-cut-eoi"),
    dict(file="src/ManagedCodecs.Mjpeg/JpegBitReader.cs",
         find="return fill >= 2 && fill < marker.Length ? marker.Slice(fill - 1, 2) : marker[..1];", replace="return marker[..1];",
         tests="DisplayName~mjpeg-cut-ff-eoi"),
    # ... a lone 0xFF ending the packet is not data but fill (mjpeg-cut-stuffed) ...
    dict(file="src/ManagedCodecs.Mjpeg/JpegBitReader.cs",
         find="                        b = 0;\n                        _dataBits -= 8;\n", replace="",
         tests="DisplayName~mjpeg-cut-stuffed"),
    # ... in a DC table, a symbol with a run's high bits whose code and bits fit in a combined entry is still an invalid
    # size (no encoder writes one: HuffmanTableTests' random tables) ...
    dict(file="src/ManagedCodecs.Mjpeg/HuffmanTable.cs",
         find="consumed == 0 ? DecodeLong(buffer) : 0xFF;", replace="consumed == 0 ? DecodeLong(buffer) : 0x0B;",
         tests="FullyQualifiedName~HuffmanTableTests"),
    # ... bytes before the SOI marker are skipped, a missing EOI emulated (mjpeg-junk) ...
    dict(file="src/ManagedCodecs.Mjpeg/JpegMarkerReader.cs",
         find="int soi = data.IndexOf([(byte)0xFF, JpegMarker.Soi]);", replace="int soi = data.StartsWith([(byte)0xFF, JpegMarker.Soi]) ? 0 : -1;",
         tests="DisplayName~mjpeg-junk"),
    dict(file="src/ManagedCodecs.Mjpeg/JpegMarkerReader.cs",
         find="segments.Add(new(JpegMarker.Eoi, data.Length, 0));", replace="if (data.Length >= 0) { throw new InvalidDataException(\"Missing EOI marker.\"); }",
         tests="DisplayName~mjpeg-junk"),
    # ... and a packet of less than a quarter byte an 8x8 block is refused (no stream reaches it whole).
    dict(file="src/ManagedCodecs.Mjpeg/MjpegDecoder.cs",
         find="if ((long)packetLength * 4 < blocks)", replace="if ((long)packetLength * 4 < 0)",
         tests="FullyQualifiedName~MjpegDecoderTests"),
    # A component no scan reached is 0, not the last frame's samples (no sample is non-interleaved).
    dict(file="src/ManagedCodecs.Mjpeg/MjpegDecoder.cs",
         find="                frame.Buffers[i].AsSpan().Clear();\n", replace="",
         tests="FullyQualifiedName~MjpegDecoderTests"),
    # ---- Thumbnails: the RGB conversion's defaults, FFmpeg's scaler's rather than the spec's (which leaves them open):
    # a matrix not said (or one the scaler doesn't know) is BT.601, a range not said limited, except MJPEG's, full as
    # FFmpeg converts its grey frames (gray.avi).
    dict(file="src/ManagedCodecs.Thumbnails/RgbaImage.cs",
         find="        _ => (0.299, 0.114),\n    };", replace="        _ => (0.2126, 0.0722),\n    };",
         tests="FullyQualifiedName~RgbaImageTests"),
    dict(file="src/ManagedCodecs.Thumbnails/RgbaImage.cs",
         find="bool full = saidRange == ColorRange.Full ||", replace="bool full = saidRange != ColorRange.Limited ||",
         tests="FullyQualifiedName~RgbaImageTests"),
    dict(file="src/ManagedCodecs.Thumbnails/RgbaImage.cs",
         find=" || (saidRange == ColorRange.Unspecified && codec == CodecIds.Mjpeg)", replace="",
         tests="DisplayName~gray.avi"),
    # The identity matrix (H.273's 0): G, B and R planes, as FFmpeg's gbrp (h264-444-gbr, libx264rgb's).
    dict(file="src/ManagedCodecs.Thumbnails/RgbaImage.cs",
         find="bool identity = said == ColorMatrix.Identity &&", replace="bool identity = false &&",
         tests="DisplayName~h264-444-gbr"),
    # A JPEG's header is read before it is decoded, so a large image inside a small AVI is refused before its planes are
    # made (VideoThumbnail; the frame's own size is checked only after decoding).
    dict(file="src/ManagedCodecs.Thumbnails/VideoThumbnail.cs",
         find='CheckSize(image.Width, image.Height, _options, "A JPEG image in the video declares");', replace="",
         tests="FullyQualifiedName~VideoThumbnailTests"),
    # The same for an RDD 36 frame's header; and an RDD 36 picture damaged beyond decoding, or whose header can't be read,
    # gives way to the next, as an MJPEG one does.
    dict(file="src/ManagedCodecs.Thumbnails/VideoThumbnail.cs",
         find='CheckSize(width, height, _options, "An RDD 36 frame in the video declares");', replace="",
         tests="FullyQualifiedName~VideoThumbnailTests"),
    dict(file="src/ManagedCodecs.Thumbnails/VideoThumbnail.cs",
         find="if (_video.Codec == CodecIds.H264)\n", replace="if (_video.Codec != CodecIds.Mjpeg)\n",
         tests="FullyQualifiedName~VideoThumbnailTests"),
    # VideoThumbnail takes ThumbnailOptions.At in the stream's time base to the nearest unit, as FFmpeg rescales -ss
    # (testsrc-420's 1/25: 610 ms is the frame at 600; realworld.py's Sintel trailer, 1/24).
    dict(file="src/ManagedCodecs.Thumbnails/VideoThumbnail.cs",
         find="_target = (long)Math.Round(seconds * video.TimeBase.Denominator / video.TimeBase.Numerator, MidpointRounding.AwayFromZero);",
         replace="_target = (long)Math.Ceiling(seconds * video.TimeBase.Denominator / video.TimeBase.Numerator);",
         tests="DisplayName~testsrc-420.at610"),
    # YuvToRgba's path for 9 to 12-bit samples adds in 32 bits, which 14-bit samples pass.
    dict(file="src/ManagedCodecs.Playback/YuvToRgba.cs",
         find="DeepestInWords = 12;", replace="DeepestInWords = 14;",
         tests="FullyQualifiedName~YuvToRgbaTests"),
    # MediaPlayer.TakeFrame takes a frame as due from half the interval before its time: a game ticking at the video's
    # rate sums a clock that falls a rounding error short of some frames, which a due-at-its-exact-time rule shows late
    # and then drops (the Godot sample's first run, issue #352).
    dict(file="src/ManagedCodecs.Playback/MediaPlayer.cs",
         find="if (_next.Time - _next.Lead > position)", replace="if (_next.Time > position)",
         tests="DisplayName~ClockAtTheFrameRate"),
    # ---- LivePlayer (docs/decisions/2026-11-10-live-mjpeg-over-http.md): the newest frame wins, both while waiting to be
    # decoded and while waiting to be taken ...
    dict(file="src/ManagedCodecs.Playback/LivePlayer.cs",
         find="if (Interlocked.Exchange(ref _pending, received) is not null)",
         replace="if (Interlocked.CompareExchange(ref _pending, received, null) is not null)",
         tests="FullyQualifiedName~LivePlayerTests.ShowsTheNewestFrame"),
    dict(file="src/ManagedCodecs.Playback/LivePlayer.cs",
         find="if (Interlocked.Exchange(ref _latest, rgba) is { } old)",
         replace="if (Interlocked.CompareExchange(ref _latest, rgba, null) is { } old)",
         tests="FullyQualifiedName~LivePlayerTests.DropsFramesNotTakenBeforeANewerOne"),
    # ... 401, 403 and 404 are final, not retried ...
    dict(file="src/ManagedCodecs.Playback/LivePlayer.cs",
         find="if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound)",
         replace="if (response.StatusCode is HttpStatusCode.Unauthorized)",
         tests="FullyQualifiedName~LivePlayerTests.GivesUpOnAnswersARetryWontChange"),
    # ... a stall counts from the last part, not from the connection ...
    dict(file="src/ManagedCodecs.Playback/LivePlayer.cs",
         find="                Touch();\n                Interlocked.Increment(ref _receivedCount);",
         replace="                Interlocked.Increment(ref _receivedCount);",
         tests="FullyQualifiedName~LivePlayerTests.ConnectsAgainWhenTheStreamStalls"),
    # ... the wait between connections doubles up to 10 s, and starts again at 0.5 s once a connection played a frame.
    dict(file="src/ManagedCodecs.Playback/LivePlayer.cs",
         find="backoff = backoff + backoff < MaxBackoff ? backoff + backoff : MaxBackoff;",
         replace="backoff = backoff + backoff;",
         tests="FullyQualifiedName~LivePlayerTests.WaitsLongerAfterEachRefusal"),
    dict(file="src/ManagedCodecs.Playback/LivePlayer.cs",
         find="                backoff = FirstBackoff;\n            }",
         replace="            }",
         tests="FullyQualifiedName~LivePlayerTests.StartsTheWaitAgainOnceAFramePlays"),
    # ... and a body sent as application/octet-stream is read as multipart, as FFmpeg's HTTP server sends -f mpjpeg.
    dict(file="src/ManagedCodecs.Playback/LivePlayer.cs",
         find="                && !media.Equals(\"application/octet-stream\", StringComparison.OrdinalIgnoreCase))",
         replace="                && true)",
         tests="DisplayName~application/octet-stream"),
    # ---- RTP H.264 (RtpH264Depacketizer, docs/decisions/2026-11-10-live-rtsp-h264.md): what FFmpeg's packetizer never
    # sends. A new timestamp ends a unit whose marker packet was lost ...
    dict(file="src/ManagedCodecs.Playback/RtpH264Depacketizer.cs",
         find="if (_inUnit && header.Timestamp != _timestamp)", replace="if (false)",
         tests="FullyQualifiedName~RtpH264DepacketizerTests.EndsAUnitAtANewTimestampWhenItsMarkerWasLost"),
    # ... a gap damages the next unit too (it may have held its start) ...
    dict(file="src/ManagedCodecs.Playback/RtpH264Depacketizer.cs",
         find="            _damaged = _gapBeforeNext;\n", replace="            _damaged = false;\n",
         tests="FullyQualifiedName~RtpH264DepacketizerTests.AGapBetweenUnitsDamagesOnlyTheNextOne"),
    # ... fragments whose start was lost are dropped, not glued to nothing ...
    dict(file="src/ManagedCodecs.Playback/RtpH264Depacketizer.cs",
         find="            _damaged = true; // its start was lost: the rest of it is no use\n            return;\n",
         replace="            _damaged = true; // its start was lost: the rest of it is no use\n",
         tests="FullyQualifiedName~RtpH264DepacketizerTests.IgnoresFragmentsWhoseStartWasLost"),
    # ... and a packet from before the expected one (repeated) is skipped, the sequence number compared modulo 2^16.
    dict(file="src/ManagedCodecs.Playback/RtpH264Depacketizer.cs",
         find="if (gap >= 0x8000)", replace="if (gap < 0)",
         tests="FullyQualifiedName~RtpH264DepacketizerTests.IgnoresARepeatedPacket"),
    # ---- LivePlayer over RTSP (docs/decisions/2026-11-10-live-rtsp-h264.md): past MaxLag, skip to the next IDR picture ...
    dict(file="src/ManagedCodecs.Playback/LivePlayer.cs",
         find="else if (waitForIdr || _clock.Elapsed - _origin - queued.Time > maxLag)", replace="else if (waitForIdr)",
         tests="FullyQualifiedName~LiveRtspTests.SkipsToTheNextIdrPictureWhenDecodingFallsBehind"),
    # ... pass over a unit whose slices were all lost, rather than feed the decoder what it refuses ...
    dict(file="src/ManagedCodecs.Playback/LivePlayer.cs",
         find="                    if (!unit.HasPicture)\n                    {\n                        continue;\n                    }\n",
         replace="",
         tests="FullyQualifiedName~LiveRtspTests.ConcealsLostPacketsAndCountsThem"),
    # ... 403, 404 and 454 are final as 401 is ...
    dict(file="src/ManagedCodecs.Playback/LivePlayer.cs",
         find="if (response.Status is 401 or 403 or 404 or 454)", replace="if (response.Status is 401)",
         tests="FullyQualifiedName~LiveRtspTests.GivesUpOnAnswersARetryWontChange"),
    # ... and the session is kept alive at half its timeout.
    dict(file="src/ManagedCodecs.Playback/LivePlayer.cs",
         find="TimeSpan.FromTicks(timeout.Ticks / 2)", replace="timeout",
         tests="FullyQualifiedName~LiveRtspTests.KeepsTheSessionAliveAtHalfItsTimeout"),
    # RTSP over HTTP (issue #527): no receiver reports through the tunnel, as live555 ended a tunnelled session at
    # 65 s for them (docs/decisions/2026-11-16-live-rtsp-http.md) ...
    dict(file="src/ManagedCodecs.Playback/LivePlayer.cs",
         find="                if (!source.HttpTunnel)\n                {\n                    senders.Add(",
         replace="                if (true)\n                {\n                    senders.Add(",
         tests="FullyQualifiedName~LiveRtspHttpTests.KeepsTheSessionByKeepAlivesAndSendsNoReceiverReports"),
    # ... and a 461 inside the tunnel is final: UDP beside it is what the tunnel is there to avoid.
    dict(file="src/ManagedCodecs.Playback/LivePlayer.cs",
         find="if (setup.Status == 461 && source.HttpTunnel)", replace="if (false)",
         tests="FullyQualifiedName~LiveRtspHttpTests.DoesNotFallBackToUdpBesideTheTunnel"),
    # ---- JPEG over RTP (RFC 2435; docs/decisions/2026-11-12-live-rtsp-jpeg.md), rules neither FFmpeg's nor GStreamer's
    # packetizer reaches (both send Q 255 with the tables in every frame): Q below 128 scales K.1's tables by
    # Appendix A ...
    dict(file="src/ManagedCodecs.Playback/RtpJpegDepacketizer.cs",
         find="int scale = factor < 50 ? 5000 / factor : 200 - (factor * 2);", replace="int scale = 100;",
         tests="FullyQualifiedName~RtpJpegDepacketizerTests.ScalesK1sTablesAsAppendixADoes"),
    # ... tables sent once for a Q from 128 to 254 serve its later frames, which send a length of 0 ...
    dict(file="src/ManagedCodecs.Playback/RtpJpegDepacketizer.cs",
         find="                    if (q < 255)\n", replace="                    if (false)\n",
         tests="FullyQualifiedName~RtpJpegDepacketizerTests.ReusesTablesSentOnceForTheSameQ"),
    # ... and a fragment that doesn't continue the scan (one before it was lost) drops the frame. FFmpeg's one table
    # for both components (a length of 64) its recording does reach.
    dict(file="src/ManagedCodecs.Playback/RtpJpegDepacketizer.cs",
         find="if (_damaged || offset != _scan.Length || ", replace="if (_damaged || ",
         tests="FullyQualifiedName~RtpJpegDepacketizerTests.DropsAFrameMissingAPacketAndKeepsTheOthers"),
    # Over 2040 pixels (issue #527), sizes only ONVIF's header extension and RFC 6064's a=framesize give (no sender in
    # reach writes either): the extension's SOF0 wins over the SDP's size ...
    dict(file="src/ManagedCodecs.Playback/RtpJpegDepacketizer.cs",
         find="(width, height) = _extensionWidth > 0 ? (_extensionWidth, _extensionHeight) : (_sdpWidth, _sdpHeight);",
         replace="(width, height) = (_sdpWidth, _sdpHeight);",
         tests="FullyQualifiedName~RtpJpegDepacketizerTests.TakesALargeFramesSizeFromOnvifsHeaderExtension"),
    # ... and a=framesize for the track's payload type wins over GStreamer's a=x-dimensions.
    dict(file="src/ManagedCodecs.Playback/Rtsp/Sdp.cs",
         find="m.FrameSize.TryGetValue(type, out var size) && size.Width > 0 ? size : m.Size", replace="m.Size",
         tests="FullyQualifiedName~RtpJpegDepacketizerTests.ReadsAJpegTracksSizeFromTheSdp"),
    # ---- RTP over UDP (docs/decisions/2026-11-14-live-rtsp-udp.md), which the loopback interface never loses or
    # reorders: a 461 to RTP over the RTSP connection means SETUP again for UDP ...
    dict(file="src/ManagedCodecs.Playback/LivePlayer.cs",
         find="            if (setup.Status == 461)\n            {\n                udp = RtpUdpPorts.Bind",
         replace="            if (false)\n            {\n                udp = RtpUdpPorts.Bind",
         tests="FullyQualifiedName~LiveRtspUdpTests.FallsBackToUdpAndShowsEachFrameAsTheDecoderDecodesIt"),
    # ... a packet ahead of the expected one waits the window for it ...
    dict(file="src/ManagedCodecs.Playback/Rtsp/RtpReorderBuffer.cs",
         find="OldestArrival() + _window <= now)", replace="true)",
         tests="FullyQualifiedName~RtpReorderBufferTests.PutsPacketsBackInOrderWithinTheWindow"),
    # ... and only the server's packets count: its address ...
    dict(file="src/ManagedCodecs.Playback/LivePlayer.cs",
         find="if ((server is not null && !Plain(from.Address).Equals(server)) || ", replace="if (",
         tests="FullyQualifiedName~LiveRtspUdpTests.PutsPacketsBackInOrderAndIgnoresDuplicatesAndStrangers"),
    # ... and the SSRC SETUP's answer gave.
    dict(file="src/ManagedCodecs.Playback/LivePlayer.cs",
         find=" || (ssrc is { } expected && (packet.Length < 12 || Ssrc(packet) != expected)))", replace=")",
         tests="FullyQualifiedName~LiveRtspUdpTests.PutsPacketsBackInOrderAndIgnoresDuplicatesAndStrangers"),
    # Multicast (issue #527): after a 461 to UDP as well, SETUP asks for a group ...
    dict(file="src/ManagedCodecs.Playback/LivePlayer.cs",
         find="                    multicast = true;\n", replace="                    throw new IOException(\"461\");\n",
         tests="FullyQualifiedName~LiveRtspMulticastTests.JoinsTheGroupAndShowsEachFrameAsTheDecoderDecodesIt"),
    # ... whose packets may come from any of the camera's addresses (mediamtx's from the machine's, not the RTSP
    # connection's): the SSRC alone tells its stream, unless the answer names a source.
    dict(file="src/ManagedCodecs.Playback/LivePlayer.cs",
         find="transport.Source is { } source ? IPv6Zone.Add(Plain(source), ScopeOf(rtsp.RemoteEndPoint.Address)) : multicast ? null : Plain(rtsp.RemoteEndPoint.Address)",
         replace="transport.Source is { } source ? Plain(source) : Plain(rtsp.RemoteEndPoint.Address)",
         tests="FullyQualifiedName~LiveRtspMulticastTests"),
    # ---- RTCP receiver reports (docs/decisions/2026-11-15-live-rtcp.md), which no recording carries: duplicates
    # outnumbering losses in an interval give a fraction of 0, not a negative one read as a large one ...
    dict(file="src/ManagedCodecs.Playback/Rtsp/RtcpSession.cs",
         find="expectedInterval <= 0 || lostInterval <= 0 ? 0", replace="expectedInterval <= 0 ? 0",
         tests="FullyQualifiedName~RtcpSessionTests.CountsDuplicatesAsReceivedSoThatLossCanBeNegative"),
    # ... a sender report is echoed only while the stream is from the SSRC that sent it ...
    dict(file="src/ManagedCodecs.Playback/Rtsp/RtcpSession.cs",
         find="_senderReportArrival is not null && _senderReportSource == _source;", replace="_senderReportArrival is not null;",
         tests="FullyQualifiedName~RtcpSessionTests.StartsAgainWhenTheStreamsSsrcChanges"),
    # ... and over UDP the reports go from the RTCP port to the server's.
    dict(file="src/ManagedCodecs.Playback/LivePlayer.cs",
         find="senders.Add((rtcp, Sender(udp, serverRtcp)));", replace="",
         tests="FullyQualifiedName~LiveRtcpTests.ReportsOverUdpFromTheRtcpPortWithWhatWasLost"),
    # ---- RFC 3640's interleaved AAC (docs/decisions/2026-11-17-live-rtp-interleaving.md), which no sender at hand writes:
    # a missing unit is given up on once a later one is past the bound ...
    dict(file="src/ManagedCodecs.Playback/RtpAudioDepacketizer.cs",
         find="if (earliest != _next && _newest - _next <= _bound)", replace="if (earliest != _next)",
         tests="FullyQualifiedName~RtpAudioDepacketizerTests.GivesUpOnALostPacketsAccessUnitsOnceTheBoundIsPassed"),
    # ... the bound is capped at a quarter of a second ...
    dict(file="src/ManagedCodecs.Playback/RtpAudioDepacketizer.cs",
         find="_bound = track.MaxDisplacement > 0 ? Math.Min(track.MaxDisplacement, cap) : cap;", replace="_bound = track.MaxDisplacement > 0 ? track.MaxDisplacement : cap;",
         tests="FullyQualifiedName~RtpAudioDepacketizerTests.GivesUpOnALostPacketsAccessUnitsOnceTheBoundIsPassed"),
    # ... at the start the first unit due is the earliest held once the bound has passed ...
    dict(file="src/ManagedCodecs.Playback/RtpAudioDepacketizer.cs",
         find="            if (_newest - _held.Keys.First() <= _bound)\n            {\n                return;\n            }\n", replace="",
         tests="FullyQualifiedName~RtpAudioDepacketizerTests.PlacesAFragmentedAccessUnitAmongInterleavedOnes"),
    # ... the deltas turn it on where the SDP gave no maxDisplacement ...
    dict(file="src/ManagedCodecs.Playback/RtpAudioDepacketizer.cs",
         find="_interleaved |= i > 0 && index > 0;", replace="",
         tests="FullyQualifiedName~RtpAudioDepacketizerTests.DeinterleavesWhatAnSdpWithoutTheParametersAnnounces"),
    # ... a unit that comes after it was given up on is dropped and counted ...
    dict(file="src/ManagedCodecs.Playback/RtpAudioDepacketizer.cs",
         find="                Damage(); // too late: given up on, or given already\n", replace="",
         tests="FullyQualifiedName~RtpAudioDepacketizerTests.DropsAnAccessUnitThatComesAfterItWasGivenUpOn"),
    # ... and a first AU-Index other than 0 damages its packet.
    dict(file="src/ManagedCodecs.Playback/RtpAudioDepacketizer.cs",
         find="            if (i == 0 && index != 0)\n            {\n                Damage(); // an AU-Index other than 0: not an AAC mode's (variable durations aren't AAC's)\n                return;\n            }\n", replace="",
         tests="FullyQualifiedName~RtpAudioDepacketizerTests.CountsAPacketWithAnAuIndexOtherThanZeroAsDamaged"),
    # ---- RTCP BYE (docs/decisions/2026-11-15-live-rtcp.md, Since): only the stream's BYE ends it ...
    dict(file="src/ManagedCodecs.Playback/Rtsp/RtcpSession.cs",
         find="goodbye |= BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(4 + (4 * i))) == _source;", replace="goodbye = true;",
         tests="FullyQualifiedName~RtcpSessionTests.SaysWhenTheSenderSaysGoodbyeForTheStream"),
    # ... and ends the session at once, over the connection ...
    dict(file="src/ManagedCodecs.Playback/LivePlayer.cs",
         find="                if (rtcp.Report(message.Data, _clock.Elapsed))\n                {\n                    goodbye();\n                }", replace="                rtcp.Report(message.Data, _clock.Elapsed);",
         tests="FullyQualifiedName~LiveRtcpTests.ConnectsAgainAtOnceWhenTheServerSaysGoodbye"),
    # ... and over UDP.
    dict(file="src/ManagedCodecs.Playback/LivePlayer.cs",
         find="Observe(ReadReportsAsync(udp, server, rtcp, Goodbye(connection, cancel)));", replace="Observe(ReadReportsAsync(udp, server, rtcp, null));",
         tests="FullyQualifiedName~LiveRtcpTests.ConnectsAgainAtOnceWhenTheServerSaysGoodbye"),
    # ---- A lossy network (LossyNetworkTests, issue #527): a gap inside a unit ended by its own marker damages only it ...
    dict(file="src/ManagedCodecs.Playback/RtpH264Depacketizer.cs",
         find="            _gapBeforeNext = false;\n            completed.Add(Complete(damaged: false));", replace="            completed.Add(Complete(damaged: false));",
         tests="FullyQualifiedName~RtpH264DepacketizerTests.AGapInsideAUnitDamagesOnlyThatUnit"),
    # ... the SDP's parameter sets come before every IDR picture, or one that lost a packet leaves none to decode by ...
    dict(file="src/ManagedCodecs.Playback/RtpH264Depacketizer.cs",
         find="var put = _first || (_keyframe && !_inBand && !_ownParameterSets) ? _parameterSets : [];", replace="var put = _first ? _parameterSets : [];",
         tests="FullyQualifiedName~LiveRtspUdpTests.PlaysOnWhenTheFirstIdrPictureLostAPacket"),
    # ... until the stream sends its own, which may be newer than the SDP's.
    dict(file="src/ManagedCodecs.Playback/RtpH264Depacketizer.cs",
         find="var put = _first || (_keyframe && !_inBand && !_ownParameterSets) ? _parameterSets : [];", replace="var put = _first || _keyframe ? _parameterSets : [];",
         tests="FullyQualifiedName~RtpH264DepacketizerTests.PutsTheSdpsParameterSetsBeforeTheFirstUnitAndEachIdrPicture"),
    # ---- Capture times (docs/decisions/2026-11-15-live-rtcp.md, point 3), which need B pictures to tell a frame from
    # its unit: the live decoder's frames keep their own packets' times, not FFmpeg's for a stream with none ...
    dict(file="src/ManagedCodecs.H264/H264Decoder.cs",
         find="if (_lengthSize == 0 && !PacketTimes)", replace="if (_lengthSize == 0)",
         tests="FullyQualifiedName~LiveRtcpTests.GivesEachFrameItsOwnPicturesTimeWhenBPicturesComeOutOfOrder"),
    # ... and the frame shown takes its own, not that of the unit whose decoding put it out ...
    dict(file="src/ManagedCodecs.Playback/LivePlayer.cs",
         find="queued.Rtcp.CaptureTime((uint)frame.Pts)", replace="queued.Rtcp.CaptureTime(unit.Timestamp)",
         tests="FullyQualifiedName~LiveRtcpTests.GivesEachFrameItsOwnPicturesTimeWhenBPicturesComeOutOfOrder"),
    # ... another stream's sender report places nothing ...
    dict(file="src/ManagedCodecs.Playback/Rtsp/RtcpSession.cs",
         find="if (_senderReportArrival is null || (_any && _senderReportSource != _source))", replace="if (_senderReportArrival is null)",
         tests="FullyQualifiedName~RtcpSessionTests.PlacesAnRtpTimestampOnTheCamerasClock"),
    # ... and an AAC packet's later frames come after its first.
    dict(file="src/ManagedCodecs.Playback/LivePlayer.cs",
         find="queued.Rtcp.CaptureTime(queued.Timestamp)?.AddTicks(sincePacket)", replace="queued.Rtcp.CaptureTime(queued.Timestamp)",
         tests="FullyQualifiedName~LiveRtcpTests.PlacesAnAacPacketsLaterFramesByTheLengthOfThoseBeforeThem"),
    # ---- Audio over RTSP (docs/decisions/2026-11-15-live-rtsp-audio.md): no second SETUP unless RtspSource.Audio asks ...
    dict(file="src/ManagedCodecs.Playback/LivePlayer.cs",
         find="if (track is not null && source.Audio && sdp.Audio is { } audioTrack)",
         replace="if (track is not null && sdp.Audio is { } audioTrack)",
         tests="FullyQualifiedName~LiveRtspAudioTests.SetsUpNoAudioUnlessAskedTo"),
    # ... the audio's packets don't count against a stall, on the RTSP connection ...
    dict(file="src/ManagedCodecs.Playback/LivePlayer.cs",
         find="                audio.Handle(message.Data);", replace="                Touch();\n                audio.Handle(message.Data);",
         tests="DisplayName~ConnectsAgainWhenTheVideoStallsThoughAudioStillComes"),
    # ... or over UDP ...
    dict(file="src/ManagedCodecs.Playback/LivePlayer.cs",
         find="                    if (watched)\n", replace="                    if (true)\n",
         tests="DisplayName~ConnectsAgainWhenTheVideoStallsThoughAudioStillComes"),
    # ... half a second of decoded audio waits at most, the oldest going first ...
    dict(file="src/ManagedCodecs.Playback/LivePlayer.cs",
         find="while (_audio.Count > 0 && _audioQueuedTicks + ticks > AudioQueue.Ticks)", replace="while (false)",
         tests="FullyQualifiedName~LiveRtspAudioTests.DropsTheOldestAudioPastHalfASecond"),
    # ... and a fragmented AAC access unit (which FFmpeg never sends) ends, dropped, where another one's packets start.
    dict(file="src/ManagedCodecs.Playback/RtpAudioDepacketizer.cs",
         find="if (_fragmentSize >= 0 && (header.Timestamp != _fragmentTimestamp || size != _fragmentSize))", replace="if (false)",
         tests="FullyQualifiedName~RtpAudioDepacketizerTests.DropsAFragmentedAccessUnitWhenAnotherStartsBeforeItsEnd"),
    # AAC as LATM (RFC 6416, issue #527), rules only hand-made packets reach (FFmpeg's packetizer sends an element a
    # packet): after a gap, an element is given only if its lengths add up to exactly its bytes, as nothing marks an
    # element's first packet ...
    dict(file="src/ManagedCodecs.Playback/RtpAudioDepacketizer.cs",
         find="if (!whole || (suspect && at != element.Length))", replace="if (!whole)",
         tests="FullyQualifiedName~RtpLatmTests.DropsAnElementMissingAPacket"),
    # ... and an element larger than its access units can be is dropped rather than grown without bound.
    dict(file="src/ManagedCodecs.Playback/RtpAudioDepacketizer.cs",
         find="if (_fragment.Length + payload.Length > _latmSubFrames * (MaxAccessUnit + 256))", replace="if (false)",
         tests="FullyQualifiedName~RtpLatmTests.DropsAnElementLargerThanItsAccessUnitsCanBe"),
    # MJPEG over HTTP: the first delimiter line names the boundary, whatever the header said (cameras get it wrong).
    dict(file="src/ManagedCodecs.Playback/MultipartReader.cs",
         find="            if (_first)\n", replace="            if (_boundary is null)\n",
         tests="FullyQualifiedName~MultipartReaderTests.TakesTheBoundaryFromTheFirstDelimiter"),
    # ---- QuickTime PCM with one tick a sample: each chunk in pieces of up to 1024 frames, as FFmpeg's mov demuxer cuts
    # them (FFmpeg's muxer writes chunks of 1024, so only a hand-built file shows it).
    dict(file="src/ManagedCodecs.Containers/Mp4/Mp4Demuxer.cs",
         find="int piece = (int)Math.Min(1024, left);", replace="int piece = (int)left;",
         tests="FullyQualifiedName~CutsQuickTimePcmChunksAsFfmpeg"),
    # ---- .wav files: packets of 4096 bytes rounded down to whole blocks, as FFmpeg's wav demuxer reads them ...
    dict(file="src/ManagedCodecs.Containers/Wav/WavDemuxer.cs",
         find="int size = block <= PacketBytes ? PacketBytes / block * block : block;", replace="int size = PacketBytes;",
         tests="FullyQualifiedName~WavDemuxerTests"),
    # ... and a 'data' chunk sized 0 runs to the end of the file (checked with ffprobe on a hand-built file).
    dict(file="src/ManagedCodecs.Containers/Wav/WavDemuxer.cs",
         find="long end = size == 0 || start + size", replace="long end = start + size",
         tests="FullyQualifiedName~SkipsOtherChunksAndBoundsTheData"),
    # ... but ISO's 'ipcm' and 'fpcm' in pieces of 'stsz''s samples, as FFmpeg sizes them (mp4-pcm-s24le, whose 'pcmC'
    # says 32 bits over 3-byte samples).
    dict(file="src/ManagedCodecs.Containers/Mp4/Mp4Demuxer.cs",
         find="int frameBytes = _isoPcm && _stsz.Length >= 12", replace="int frameBytes = false && _stsz.Length >= 12",
         tests="DisplayName~mp4-pcm-s24le"),
    # ---- Raw AAC and MP3 seek (docs/decisions/2026-11-11-audio-player.md): a read starts at the frame a Seek found.
    dict(file="src/ManagedCodecs.Containers/Adts/AdtsDemuxer.cs",
         find="if (i >= _start)", replace="if (true)",
         tests="FullyQualifiedName~SeekTests"),
    dict(file="src/ManagedCodecs.Containers/Mp3/Mp3Demuxer.cs",
         find="if (sequence < _start)", replace="if (false)",
         tests="FullyQualifiedName~SeekTests"),
    # ---- PCM: bytes after a packet's last whole sample frame are ignored, as FFmpeg's decoder ignores them (no spec).
    dict(file="src/ManagedCodecs.Core/PcmDecoder.cs",
         find="if (packet.Length > 0 && packet.Length < frameBytes)", replace="if (packet.Length % frameBytes != 0)",
         tests="FullyQualifiedName~PcmDecoderTests"),
    # ---- IMA ADPCM: the difference rounded once, as FFmpeg's decoder does, not by IMA's recommended practice's shifts
    # (up to 2 lower; docs/decisions/2026-11-10-ima-adpcm.md) ...
    dict(file="src/ManagedCodecs.Core/ImaAdpcmDecoder.cs",
         find="int difference = (((2 * (nibble & 7)) + 1) * step) >> 3;",
         replace="int difference = (step >> 3) + ((nibble & 4) != 0 ? step : 0) + ((nibble & 2) != 0 ? step >> 1 : 0) + ((nibble & 1) != 0 ? step >> 2 : 0);",
         tests="FullyQualifiedName~ImaAdpcmDecoderTests"),
    # ... and a block cut short gives its whole groups of 4 bytes a channel, the rest ignored, as FFmpeg's (no spec).
    dict(file="src/ManagedCodecs.Core/ImaAdpcmDecoder.cs",
         find="if (bytes < headers)", replace="if (bytes < headers || (bytes - headers) % headers != 0)",
         tests="FullyQualifiedName~ImaAdpcmDecoderTests"),
    # ---- Microsoft ADPCM: the step capped at int.MaxValue / 768, as FFmpeg caps it (the format has no cap; without one
    # a run of the largest codes overflows it; docs/decisions/2026-11-10-ms-adpcm.md).
    dict(file="src/ManagedCodecs.Core/MsAdpcmDecoder.cs",
         find="delta[c] = Math.Clamp((Adaptation[nibble] * delta[c]) >> 8, 16, MaxDelta);",
         replace="delta[c] = Math.Max((Adaptation[nibble] * delta[c]) >> 8, 16);",
         tests="FullyQualifiedName~MsAdpcmDecoderTests"),
    # G.726 (docs/decisions/2026-11-15-g726.md), checked against the Recommendation, not FFmpeg: the reconstructed
    # signal wraps in 16 bits, as the Recommendation's sums do, which only random codes reach ...
    dict(file="src/ManagedCodecs.Core/G726Decoder.cs",
         find="int sr = (short)(se + signedDq);", replace="int sr = se + signedDq;",
         tests="DisplayName~wav-g726-codes"),
    # ... and the output is limited to the uniform PCM interface's 14 bits, which a loud input overshoots.
    dict(file="src/ManagedCodecs.Core/G726Decoder.cs",
         find="Math.Clamp(DecodeCode(code), -8192, 8191) / 8192f", replace="DecodeCode(code) / 8192f",
         tests="DisplayName~wav-g726-itu"),
    # ---- MP3: where the decoder does what FFmpeg's does and the spec leaves open, or what only some streams reach.
    # A frame whose main data starts before the reservoir does (a stream cut from a longer one): its granules are
    # skipped, silent, by their lengths until the data is there (mp3-cut).
    dict(file="src/ManagedCodecs.Mp3/Mp3Decoder.cs",
         find="while (firstGranule < header.Granules && bits < mainDataBegin * 8)", replace="while (false)",
         tests="DisplayName~mp3-cut"),
    # A count1 quadruple that reads past its granule's end is dropped (shine's streams).
    dict(file="src/ManagedCodecs.Mp3/Spectrum.cs",
         find="                    i -= 4;\n                    r.Position = lastPosition;\n", replace="",
         tests="DisplayName~mp3-shine"),
    # Region 1 of a short block's big values starts after three short bands: line 72 at 8 kHz, not 36.
    dict(file="src/ManagedCodecs.Mp3/Granule.cs",
         find="Region1Start = BlockType == 2 ? 3 * Mp3Tables.ShortBands[rateIndex][3] : longBands[8];",
         replace="Region1Start = BlockType == 2 ? 36 : longBands[8];",
         tests="DisplayName~mkv-mp3-8k-transient"),
    # A raw MP3 file's info frame (Xing, Info, VBRI) is no packet, as in FFmpeg's demuxer.
    dict(file="src/ManagedCodecs.Containers/Mp3/Mp3Demuxer.cs",
         find="                pos += first.FrameLength;\n", replace="",
         tests="FullyQualifiedName~Mp3DemuxerTests"),
    # Gapless as FFmpeg: the LAME tag's delay and padding each count the decoder's 529 samples too.
    dict(file="src/ManagedCodecs.Containers/Mp3/Mp3Demuxer.cs",
         find="_startSkip = delay + DecoderDelay;", replace="_startSkip = delay;",
         tests="DisplayName~mp3-raw-cbr"),
    dict(file="src/ManagedCodecs.Containers/Mp3/Mp3Demuxer.cs",
         find="- tag.Padding + DecoderDelay;", replace="- tag.Padding;",
         tests="DisplayName~mp3-raw-cbr"),
    # A first frame unlike the next one is no packet, by the mode, copyright, original and emphasis only.
    dict(file="src/ManagedCodecs.Containers/Mp3/Mp3Demuxer.cs",
         find="&& TryReadHeader(_stream, pos + frame.FrameLength, out var next) && !frame.SameStream(next))",
         replace="&& TryReadHeader(_stream, pos + frame.FrameLength, out var next) && false)",
         tests="FullyQualifiedName~Mp3DemuxerTests"),
    dict(file="src/ManagedCodecs.Containers/Mp3/MpegAudioHeader.cs",
         find="private const uint StreamMask = 0xFFFE0CCF;", replace="private const uint StreamMask = 0xFFFE0C0F;",
         tests="FullyQualifiedName~Mp3DemuxerTests"),
    dict(file="src/ManagedCodecs.Containers/Mp3/MpegAudioHeader.cs",
         find="private const uint StreamMask = 0xFFFE0CCF;", replace="private const uint StreamMask = 0xFFFE0FFF;",
         tests="FullyQualifiedName~Mp3DemuxerTests"),
    # A tag frame is no packet only when it counts the frames or the bytes (Xing and Info; VBRI).
    dict(file="src/ManagedCodecs.Containers/Mp3/Mp3Demuxer.cs",
         find="if ((frames ?? 0) == 0 && bytes == 0)", replace="if (false)",
         tests="FullyQualifiedName~Mp3DemuxerTests"),
    dict(file="src/ManagedCodecs.Containers/Mp3/Mp3Demuxer.cs",
         find="return vbriFrames != 0 || ReadUInt32(span[(36 + 10)..]) != 0 ? (vbriFrames, null, 0) : null;",
         replace="return (vbriFrames, null, 0);",
         tests="FullyQualifiedName~Mp3DemuxerTests"),
    # A packet the padding covers whole skips all its samples, not a discarded packet.
    dict(file="src/ManagedCodecs.Containers/Mp3/Mp3Demuxer.cs",
         find="SkipEndSamples = (int)cut,", replace="SkipEndSamples = cut == _samplesPerFrame ? 0 : (int)cut,",
         tests="FullyQualifiedName~Mp3DemuxerTests"),
    # MP4: the last audio packet runs to the edit's end, but not past the media's end compared with its pts as it is
    # (an edit from a later media time, mp3-raw-22k-remux, runs past the last sample; aac-fdk-pce-remux, from 0, doesn't).
    dict(file="src/ManagedCodecs.Containers/Mp4/Mp4Demuxer.cs",
         find="until = Math.Min(until, media.Dts[^1] + media.Durations[^1] - samples.Pts(i));", replace="until = Math.Min(until, samples.Durations[i]);",
         tests="DisplayName~mp3-raw-22k-remux|DisplayName~aac-fdk-pce-remux"),
    dict(file="src/ManagedCodecs.Containers/Mp4/Mp4Demuxer.cs",
         find="until = Math.Min(until, media.Dts[^1] + media.Durations[^1] - samples.Pts(i));", replace="",
         tests="DisplayName~mp3-raw-22k-remux|DisplayName~aac-fdk-pce-remux"),
    # mixed_block_flag gives a start or stop block's lowest subbands the normal window (l3-si_block; mkv-mp3-mixed).
    dict(file="src/ManagedCodecs.Mp3/Hybrid.cs",
         find="LongWindows[g.ShortBlocks || sb < mixedSubbands ? 0 : g.BlockType]", replace="LongWindows[g.ShortBlocks ? 0 : g.BlockType]",
         tests="DisplayName~mkv-mp3-mixed"),
    # Intensity stereo's last band at the lower rates is the centre after a band the right channel codes a value in
    # (l3-test45, l3-test46), long and short; no sample reaches it (FFmpeg misses the ISO reference there).
    dict(file="src/ManagedCodecs.Mp3/Stereo.cs",
         find="bool centre = lsf && band == 21 &&", replace="bool centre = false &&",
         tests="DisplayName~LastBandIsTheCentreAfterACodedBand"),
    dict(file="src/ManagedCodecs.Mp3/Stereo.cs",
         find="bool centre = lsf && band == 12 &&", replace="bool centre = false &&",
         tests="DisplayName~LastBandIsTheCentreAfterACodedBand"),
    # ... and MPEG-1's copies band 20's position, as FFmpeg's does (mkv-mp3-intensity: the centre there is 1.6e-2 off).
    dict(file="src/ManagedCodecs.Mp3/Stereo.cs",
         find="bool centre = lsf && band == 21 &&", replace="bool centre = band == 21 &&",
         tests="DisplayName~mkv-mp3-intensity"),
    # A frame cut short decodes as far as its granules' data is there, as FFmpeg's (l3-compl, l3-sin1k0db).
    dict(file="src/ManagedCodecs.Mp3/Mp3Decoder.cs",
         find="                length = packet.Length - offset;\n                Statistics.TruncatedFrames++;\n",
         replace="                throw new InvalidDataException(\"An MP3 frame is cut short.\");\n",
         tests="DisplayName~FrameCutShortDecodesAsFarAsItsData"),
    # AVI's CBR MP3 is re-split into frames, skipping bytes that start none, as FFmpeg's parser resynchronizes
    # (CbrMp3_SkipsBytesThatStartNoFrame puts junk before a chunk's data).
    dict(file="src/ManagedCodecs.Containers/Avi/AviDemuxer.cs",
         find="                at++;\n                continue;\n", replace="                break;\n",
         tests="DisplayName~CbrMp3_SkipsBytesThatStartNoFrame"),
    # An Annex B stream's (AVI's) frames take its decoding-order times in increasing order, as FFmpeg's do; without it a
    # stream with B pictures comes out at its pictures' decoding times (avi-h264).
    dict(file="src/ManagedCodecs.H264/H264Decoder.cs",
         find="        if (_lengthSize != 0)\n        {\n            return shown;\n        }\n",
         replace="        if (_lengthSize != 0 || shown.Count >= 0)\n        {\n            return shown;\n        }\n",
         tests="DisplayName~avi-h264"),
    # An Annex B stream's k-th frame takes the time of the packet the reorder depth later, as FFmpeg's (frames from time 2
    # in avi-h264, whose B pictures delay two): without it a seek's frame at a time is another than FFmpeg's.
    dict(file="src/ManagedCodecs.H264/H264Decoder.cs",
         find="            int at = _timesDepth;\n", replace="            int at = 0;\n",
         tests="DisplayName~avi-h264.seek"),
    # Seeking indexed AVI video (H.264) starts the largest reorder delay before the time: its packets' times are decoding
    # times, and FFmpeg shows the frame at a time up to that many frames before the keyframe at or before it.
    dict(file="src/ManagedCodecs.Containers/Avi/AviDemuxer.cs",
         find="            videoPts -= MaxReorderFrames;\n", replace="",
         tests="DisplayName~avi-h264.seek"),
    # ---- MPEG-2 (src/ManagedCodecs.Mpeg2/CLAUDE.md).
    # 7.4.4's mismatch control, which only some blocks need.
    dict(file="src/ManagedCodecs.Mpeg2/Mpeg2SliceDecoder.Blocks.cs",
         find="if ((sum & 1) == 0)", replace="if (false)",
         tests="FullyQualifiedName~Mpeg2ConformanceTests"),
    # The saturation of 7.4.3, which FFmpeg's decoder leaves out (so no sample has it).
    dict(file="src/ManagedCodecs.Mpeg2/Mpeg2SliceDecoder.Blocks.cs",
         find="Math.Min((twice * weight * scale) >> 5, 2047 + sign)", replace="(twice * weight * scale) >> 5",
         tests="FullyQualifiedName~Mpeg2DecoderTests"),
    # The vector paths' mean of four samples rounds once, not three times.
    dict(file="src/ManagedCodecs.Mpeg2/Mpeg2Prediction.cs",
         find=" - ((odd | oddBelow) & (mean ^ below) & Vector128<byte>.One)", replace="",
         tests="FullyQualifiedName~Mpeg2PredictionTests"),
    # With threads, a slice missing between two others, or the picture's first error, is found once all are decoded.
    dict(file="src/ManagedCodecs.Mpeg2/Mpeg2SliceDecoder.cs",
         find="        CheckFollows(first, _nextAddress);\n", replace="",
         tests="FullyQualifiedName~Mpeg2DecoderTests"),
    dict(file="src/ManagedCodecs.Mpeg2/Mpeg2Decoder.cs",
         find="            result.Failure?.Throw();\n", replace="",
         tests="FullyQualifiedName~Mpeg2DecoderTests"),
    # 4:2:0's chroma has one block, in frame order whatever dct_type says.
    dict(file="src/ManagedCodecs.Mpeg2/Mpeg2SliceDecoder.Blocks.cs",
         find="else if (fieldDct && height == 16)", replace="else if (fieldDct)",
         tests="FullyQualifiedName~Mpeg2ConformanceTests"),
    # The DC predictors start again after a macroblock that isn't intra, and after a skipped one.
    dict(file="src/ManagedCodecs.Mpeg2/Mpeg2SliceDecoder.cs",
         find="        ResetDc();\n        if (moves)", replace="        if (moves)",
         tests="FullyQualifiedName~Mpeg2ConformanceTests"),
    dict(file="src/ManagedCodecs.Mpeg2/Mpeg2SliceDecoder.cs",
         find="        ResetDc();\n        if (_picture.Type == PictureType.P)", replace="        if (_picture.Type == PictureType.P)",
         tests="FullyQualifiedName~Mpeg2ConformanceTests"),
    # Chroma vectors are halved towards zero, not down.
    dict(file="src/ManagedCodecs.Mpeg2/Mpeg2SliceDecoder.cs",
         find="int y = shiftY == 0 ? vectorY : vectorY / 2;", replace="int y = shiftY == 0 ? vectorY : vectorY >> 1;",
         tests="FullyQualifiedName~Mpeg2ConformanceTests"),
    # A P frame's second field reads its first, for the other parity alone.
    dict(file="src/ManagedCodecs.Mpeg2/Mpeg2SliceDecoder.cs",
         find="if (_secondField && _picture.Type == PictureType.P && parity != _picture.Parity)", replace="if (false)",
         tests="FullyQualifiedName~Mpeg2ConformanceTests"),
    # Dual prime: the other parity's distance is 1 or 3 fields by which is shown first.
    dict(file="src/ManagedCodecs.Mpeg2/Mpeg2SliceDecoder.cs",
         find="int distance = !_picture.IsFrame || shownFirst ? 1 : 3;", replace="int distance = 1;",
         tests="FullyQualifiedName~Mpeg2ConformanceTests"),
    dict(file="src/ManagedCodecs.Mpeg2/Mpeg2SliceDecoder.cs",
         find="(value + (value > 0 ? 1 : 0)) >> 1", replace="value >> 1",
         tests="FullyQualifiedName~Mpeg2ConformanceTests"),
    # A single vector sets both predictors (Tables 7-9 and 7-10).
    dict(file="src/ManagedCodecs.Mpeg2/Mpeg2SliceDecoder.cs",
         find="        if (!two)\n", replace="        if (false)\n",
         tests="FullyQualifiedName~Mpeg2ConformanceTests"),
    # A concealment vector sets the predictors; without one an intra macroblock resets them.
    dict(file="src/ManagedCodecs.Mpeg2/Mpeg2SliceDecoder.cs",
         find="                Array.Clear(_predictors, 0, _predictors.Length);\n            }\n\n            DecodeIntraBlocks", replace="            }\n\n            DecodeIntraBlocks",
         tests="FullyQualifiedName~Mpeg2ConformanceTests"),
    # A picture with a gap would show what its buffer held before.
    dict(file="src/ManagedCodecs.Mpeg2/Mpeg2SliceDecoder.cs",
         find="        if (address != expected)\n", replace="        if (address < expected)\n",
         tests="FullyQualifiedName~Mpeg2DecoderTests"),
    dict(file="src/ManagedCodecs.Mpeg2/Mpeg2Decoder.cs",
         find="if (!_skipped && !_slices.IsComplete)", replace="if (false)",
         tests="FullyQualifiedName~Mpeg2DecoderTests"),
    # A field whose partner was lost doesn't pair up with the next frame's.
    dict(file="src/ManagedCodecs.Mpeg2/Mpeg2Decoder.cs",
         find="_lost = _picture is { IsFrame: false } picture ? picture.TemporalReference : null;", replace="",
         tests="FullyQualifiedName~Mpeg2DecoderTests"),
    # An open group's B pictures after a seek are left out; a closed one's are not.
    dict(file="src/ManagedCodecs.Mpeg2/Mpeg2Decoder.cs",
         find="(_older is null && !_closedGroup)", replace="false",
         tests="FullyQualifiedName~Mpeg2DecoderTests"),
    dict(file="src/ManagedCodecs.Mpeg2/Mpeg2Decoder.cs",
         find="(_older is null && !_closedGroup)", replace="_older is null",
         tests="FullyQualifiedName~Mpeg2DecoderTests"),
    # A size that a few bytes can't fill, before the frame is made.
    dict(file="src/ManagedCodecs.Mpeg2/Mpeg2Decoder.cs",
         find="if (dataLeft < (rows * 6) - 4)", replace="if (false)",
         tests="FullyQualifiedName~Mpeg2DecoderTests"),
    # AVI's decoding times: a frame takes the time of the picture it is shown with (mpeg2-avi) ...
    dict(file="src/ManagedCodecs.Mpeg2/Mpeg2Decoder.cs",
         find="_stream is { HasDecodingTimesOnly: true } && _time", replace="_stream is null && _time",
         tests="FullyQualifiedName~Mpeg2"),
    # ... the last frame an interval more ...
    dict(file="src/ManagedCodecs.Mpeg2/Mpeg2Decoder.cs",
         find="_interval = pts - _time.Value;", replace="_interval = 1;",
         tests="FullyQualifiedName~Mpeg2"),
    # ... and one before a picture lost with its header.
    dict(file="src/ManagedCodecs.Mpeg2/Mpeg2Decoder.cs",
         find="            if (!_started)\n            {\n                // Lost", replace="            if (false)\n            {\n                // Lost",
         tests="FullyQualifiedName~Mpeg2"),
    # QuickTime's partial sync samples are keyframes (mpeg2-mov-hdv).
    dict(file="src/ManagedCodecs.Containers/Mp4/Mp4Demuxer.cs",
         find="if (_stps is not null)", replace="if (false)",
         tests="FullyQualifiedName~Mp4ConformanceTests"),
    # A packet to discard is a reference for later MPEG-2 pictures (mpeg2-mp4-edit's thumbnail).
    dict(file="src/ManagedCodecs.Thumbnails/VideoThumbnail.cs",
         find="is not (CodecIds.H264 or CodecIds.Mpeg2)", replace="is not CodecIds.H264",
         tests="FullyQualifiedName~VideoThumbnailTests"),
    # MPEG-2's size before it is decoded, in Matroska's CodecPrivate too.
    dict(file="src/ManagedCodecs.Thumbnails/VideoThumbnail.cs",
         find="CheckDeclaredSize(video.CodecPrivate.Span, isPacket: false);", replace="",
         tests="FullyQualifiedName~VideoThumbnailTests"),
]
