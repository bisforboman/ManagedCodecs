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

    /// <summary>Hybrid frames (SILK below 8 kHz, CELT above).</summary>
    public int HybridFrames { get; set; }

    /// <summary>SILK frames (10 to 60 ms each).</summary>
    public int SilkFrames { get; set; }

    /// <summary>SILK frames by bandwidth: narrowband, mediumband, wideband.</summary>
    public int[] SilkBandwidths { get; } = new int[3];

    /// <summary>SILK frames by signal type: inactive, unvoiced, voiced.</summary>
    public int[] SilkSignalTypes { get; } = new int[3];

    /// <summary>SILK LBRR (redundant, lower-rate) frames read past.</summary>
    public int LbrrFrames { get; set; }

    /// <summary>CELT frames (or hybrid frames' CELT parts) concealed.</summary>
    public int ConcealedCeltFrames { get; set; }

    /// <summary>SILK frames recovered from the next packet's LBRR frames (in-band FEC) in place of lost ones.</summary>
    public int RecoveredFrames { get; set; }

    /// <summary>Stereo SILK frames with the mid channel alone coded.</summary>
    public int MidOnlyFrames { get; set; }

    /// <summary>Redundant CELT frames at mode switches (RFC 6716 4.5.1).</summary>
    public int RedundantFrames { get; set; }

    /// <summary>Mode switches without a redundant frame, faded from a concealment (4.5.2).</summary>
    public int Transitions { get; set; }
}
