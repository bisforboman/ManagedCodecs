using static ManagedCodecs.Opus.SilkMath;

namespace ManagedCodecs.Opus;

/// <summary>
/// SILK's resampler from its internal rate (8, 12 or 16 kHz) to 48 kHz: RFC 6716's reference one (silk/resampler*.c),
/// whose output the test vectors' references are, so SILK's samples come out as libopus's. RFC 6716 4.2.9 leaves the
/// resampler to the implementation; the owner chose the reference's for bit-exact output. Every ratio to 48 kHz is the
/// reference's "UF" path: a 2x all-pass upsampler, then a 12-phase 8-tap FIR interpolator; RFC 8251 5's buffer
/// correction applied. A first millisecond's delay compensation (the decoder's delay matrix) lines SILK up with CELT.
/// </summary>
internal sealed class SilkResampler
{
    private const int OutputKHz = 48;
    private const int FirOrder = 8;
    private const int BatchMs = 10;

    private readonly int[] _sIir = new int[6];
    private readonly short[] _sFir = new short[FirOrder];
    private readonly short[] _delayBuf = new short[48];
    private readonly short[] _buf;
    private readonly int _inputKHz;
    private readonly int _inputDelay;
    private readonly int _batchSize;
    private readonly int _invRatioQ16;

    /// <summary>A resampler that has seen nothing (silk_resampler_init's cleared state), for an input rate of 8 kHz.</summary>
    public SilkResampler()
        : this(8)
    {
    }

    /// <summary>A resampler from <paramref name="inputKHz"/> (8, 12 or 16) to 48 kHz.</summary>
    public SilkResampler(int inputKHz)
    {
        _inputKHz = inputKHz;
        _inputDelay = inputKHz switch { 8 => 0, 12 => 4, _ => 7 };
        _batchSize = inputKHz * BatchMs;
        _buf = new short[(2 * _batchSize) + FirOrder];

        // The input step a output sample, Q16 of the 2x upsampled signal, rounded up.
        int inputHz = inputKHz * 1000;
        const int OutputHz = OutputKHz * 1000;
        _invRatioQ16 = ((inputHz << 15) / OutputHz) << 2;
        while (Smulww(_invRatioQ16, OutputHz) < inputHz << 1)
        {
            _invRatioQ16++;
        }
    }

    /// <summary>A copy of this resampler and its state (a mono stream's, for its second channel when it turns stereo).</summary>
    public SilkResampler Clone()
    {
        var copy = new SilkResampler(_inputKHz);
        _sIir.CopyTo(copy._sIir, 0);
        _sFir.CopyTo(copy._sFir, 0);
        _delayBuf.CopyTo(copy._delayBuf, 0);
        return copy;
    }

    /// <summary>silk_resampler: <paramref name="input"/> (a whole number of milliseconds) to <paramref name="output"/>, six times as many at 48 kHz per 8 kHz.</summary>
    public void Process(Span<short> output, ReadOnlySpan<short> input)
    {
        int samples = _inputKHz - _inputDelay;
        input[..samples].CopyTo(_delayBuf.AsSpan(_inputDelay));
        IirFir(output, _delayBuf.AsSpan(0, _inputKHz));
        IirFir(output[OutputKHz..], input.Slice(samples, input.Length - _inputKHz));
        input[(input.Length - _inputDelay)..].CopyTo(_delayBuf);
    }

    /// <summary>silk_resampler_private_IIR_FIR: 2x upsampling, then interpolation at the ratio's steps, in batches of 10 ms.</summary>
    private void IirFir(Span<short> output, ReadOnlySpan<short> input)
    {
        var buf = _buf;
        _sFir.CopyTo(buf, 0);
        int outAt = 0;
        int samplesIn;
        while (true)
        {
            samplesIn = Math.Min(input.Length, _batchSize);
            Up2(buf.AsSpan(FirOrder), input[..samplesIn]);
            int maxIndexQ16 = samplesIn << 17;
            outAt = Interpolate(output, outAt, maxIndexQ16);
            input = input[samplesIn..];
            if (input.Length == 0)
            {
                break;
            }

            Array.Copy(buf, samplesIn << 1, buf, 0, FirOrder);
        }

        Array.Copy(buf, samplesIn << 1, _sFir, 0, FirOrder);
    }

    private int Interpolate(Span<short> output, int outAt, int maxIndexQ16)
    {
        var buf = _buf;
        var fir = SilkTables.ResamplerFracFir12;
        for (int indexQ16 = 0; indexQ16 < maxIndexQ16; indexQ16 += _invRatioQ16)
        {
            int phase = Smulwb(indexQ16 & 0xFFFF, 12);
            int at = indexQ16 >> 16;
            int mirror = 11 - phase;
            int res = buf[at] * fir[phase * 4];
            res += buf[at + 1] * fir[(phase * 4) + 1];
            res += buf[at + 2] * fir[(phase * 4) + 2];
            res += buf[at + 3] * fir[(phase * 4) + 3];
            res += buf[at + 4] * fir[(mirror * 4) + 3];
            res += buf[at + 5] * fir[(mirror * 4) + 2];
            res += buf[at + 6] * fir[(mirror * 4) + 1];
            res += buf[at + 7] * fir[mirror * 4];
            output[outAt++] = (short)Sat16(RshiftRound(res, 15));
        }

        return outAt;
    }

    /// <summary>silk_resampler_private_up2_HQ: 2x upsampling by two chains of three all-pass sections (Q10 state).</summary>
    private void Up2(Span<short> output, ReadOnlySpan<short> input)
    {
        var s = _sIir;
        var even = SilkTables.ResamplerUp2Hq0;
        var odd = SilkTables.ResamplerUp2Hq1;
        for (int k = 0; k < input.Length; k++)
        {
            int in32 = input[k] << 10;
            output[2 * k] = AllPass(s, 0, in32, even);
            output[(2 * k) + 1] = AllPass(s, 3, in32, odd);
        }
    }

    private static short AllPass(int[] s, int at, int in32, ReadOnlySpan<short> coefficients)
    {
        int y = in32 - s[at];
        int x = Smulwb(y, coefficients[0]);
        int out1 = s[at] + x;
        s[at] = in32 + x;

        y = out1 - s[at + 1];
        x = Smulwb(y, coefficients[1]);
        int out2 = s[at + 1] + x;
        s[at + 1] = out1 + x;

        y = out2 - s[at + 2];
        x = Smlawb(y, y, coefficients[2]);
        out1 = s[at + 2] + x;
        s[at + 2] = out2 + x;
        return (short)Sat16(RshiftRound(out1, 10));
    }
}
