using ManagedCodecs.Containers;
using ManagedCodecs.Mpeg2;

namespace ManagedCodecs.Tests.Mpeg2;

/// <summary>
/// After a seek in each container the frames at and after the time are those of a read from the start, with the same times: in open
/// groups the B pictures before the I picture are left out, and in AVI the times are the decoder's own. One decoder, flushed,
/// as a player has it. Not mpeg2-mov: a keyframe of its random stream is an I field and a P field predicted from the frame
/// before, which nothing can decode from there.
/// </summary>
public class Mpeg2SeekTests
{
    [Theory]
    [InlineData("mpeg2-ipb.mkv")]
    [InlineData("mpeg2-mp4.mp4")]
    [InlineData("mpeg2-mov-hdv.mov")]
    [InlineData("mpeg2-mov-xdcam.mov")]
    [InlineData("mpeg2-avi.avi")]
    [InlineData("mpeg2-avi-lowdelay.avi")]
    [InlineData("mxf-mpeg2-b.mxf")]
    public void FramesAfterASeekAreThoseOfAReadFromTheStart(string sampleName)
    {
        using var demuxer = Demuxer.Open(TestSamples.PathOf(sampleName));
        var decoder = new Mpeg2Decoder(demuxer.Video!);
        var all = Read(demuxer, decoder);
        Assert.True(all.Count > 10);
        foreach (var (pts, _) in all)
        {
            demuxer.Seek(pts, demuxer.Video!.StreamIndex);
            var read = Read(demuxer, decoder).Where(f => f.Pts >= pts).ToList();
            var expected = all.Where(f => f.Pts >= pts).ToList();
            Assert.True(expected.SequenceEqual(read), $"Seek to {pts}: {read.Count} frames from {read.FirstOrDefault().Pts}, {expected.Count} expected.");
        }
    }

    private static List<(long Pts, string Md5)> Read(IDemuxer demuxer, Mpeg2Decoder decoder)
    {
        var frames = demuxer.ReadPackets().Where(p => p.StreamIndex == demuxer.Video!.StreamIndex).SelectMany(p => decoder.Decode(p)).ToList();
        frames.AddRange(decoder.Flush());
        return [.. frames.Select(f => (f.Pts, FrameMd5.Hash(f)))];
    }
}
