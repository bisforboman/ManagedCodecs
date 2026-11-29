namespace ManagedCodecs.Opus;

/// <summary>What the frames decoded so far used, for the tests to check that each sample exercises what it is named for.</summary>
internal sealed class OpusStatistics
{
    /// <summary>CELT frames decoded, by LM (2.5, 5, 10, 20 ms).</summary>
    public int[] FramesBySize { get; } = new int[4];

    /// <summary>Packets by frame count code (3.2: 0 one frame, 1 two equal, 2 two coded, 3 any).</summary>
    public int[] PacketCodes { get; } = new int[4];

    public int StereoFrames { get; set; }

    public int MonoFrames { get; set; }

    /// <summary>Frames by their bandwidth's end band (13, 17, 19, 21 bands).</summary>
    public Dictionary<int, int> EndBands { get; } = [];

    public int SilenceFrames { get; set; }

    public int LostFrames { get; set; }

    public int TransientFrames { get; set; }

    public int PostFilterFrames { get; set; }

    public int AntiCollapseFrames { get; set; }

    public int IntensityFrames { get; set; }

    public int DualStereoFrames { get; set; }

    public int BoostedBands { get; set; }

    /// <summary>Packets with padding (code 3).</summary>
    public int PaddedPackets { get; set; }
}
