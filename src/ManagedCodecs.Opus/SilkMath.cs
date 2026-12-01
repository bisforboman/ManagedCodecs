using System.Numerics;

namespace ManagedCodecs.Opus;

/// <summary>
/// SILK's fixed-point arithmetic (RFC 6716 4.2; the reference's macros.h, SigProc_FIX.h and Inlines.h): SILK is integer
/// throughout, in the reference's float build too, so its output is bit-exact when these steps are. Each is named after
/// the reference's macro, for reading the two side by side. C's signed overflow wraps as C# int arithmetic does.
/// </summary>
internal static class SilkMath
{
    /// <summary>(a32 * (int16)b32) &gt;&gt; 16, without a 64-bit product.</summary>
    public static int Smulwb(int a32, int b32) => ((a32 >> 16) * (short)b32) + (((a32 & 0xFFFF) * (short)b32) >> 16);

    /// <summary>a32 + <see cref="Smulwb"/>(b32, c32).</summary>
    public static int Smlawb(int a32, int b32, int c32) => a32 + Smulwb(b32, c32);

    /// <summary>(a32 * (b32 &gt;&gt; 16)) &gt;&gt; 16.</summary>
    public static int Smulwt(int a32, int b32) => ((a32 >> 16) * (b32 >> 16)) + (((a32 & 0xFFFF) * (b32 >> 16)) >> 16);

    /// <summary>a32 + <see cref="Smulwt"/>(b32, c32).</summary>
    public static int Smlawt(int a32, int b32, int c32) => a32 + Smulwt(b32, c32);

    /// <summary>(int16)a32 * (int16)b32.</summary>
    public static int Smulbb(int a32, int b32) => (short)a32 * (short)b32;

    /// <summary>a32 + (int16)b32 * (int16)c32.</summary>
    public static int Smlabb(int a32, int b32, int c32) => a32 + ((short)b32 * (short)c32);

    /// <summary>(int16)a32 * (b32 &gt;&gt; 16).</summary>
    public static int Smulbt(int a32, int b32) => (short)a32 * (b32 >> 16);

    /// <summary>a32 + (int16)b32 * (c32 &gt;&gt; 16).</summary>
    public static int Smlabt(int a32, int b32, int c32) => a32 + ((short)b32 * (c32 >> 16));

    /// <summary>(a32 * b32) &gt;&gt; 16, the low half of b32 by <see cref="Smulwb"/> and the high half rounded.</summary>
    public static int Smulww(int a32, int b32) => Smulwb(a32, b32) + (a32 * RshiftRound(b32, 16));

    /// <summary>a32 + <see cref="Smulww"/>(b32, c32).</summary>
    public static int Smlaww(int a32, int b32, int c32) => Smlawb(a32, b32, c32) + (b32 * RshiftRound(c32, 16));

    /// <summary>The top 32 bits of the 64-bit product.</summary>
    public static int Smmul(int a32, int b32) => (int)(((long)a32 * b32) >> 32);

    /// <summary>a &gt;&gt; shift, rounded (shift 1: half up).</summary>
    public static int RshiftRound(int a, int shift) => shift == 1 ? (a >> 1) + (a & 1) : ((a >> (shift - 1)) + 1) >> 1;

    /// <summary>a &gt;&gt; shift, rounded, on 64 bits.</summary>
    public static long RshiftRound64(long a, int shift) => shift == 1 ? (a >> 1) + (a & 1) : ((a >> (shift - 1)) + 1) >> 1;

    /// <summary>Saturated to 16 bits.</summary>
    public static int Sat16(int a) => a > short.MaxValue ? short.MaxValue : a < short.MinValue ? short.MinValue : a;

    /// <summary>a limited to [limit1, limit2] or [limit2, limit1], whichever order they come in.</summary>
    public static int Limit(int a, int limit1, int limit2) => limit1 > limit2
        ? (a > limit1 ? limit1 : a < limit2 ? limit2 : a)
        : (a > limit2 ? limit2 : a < limit1 ? limit1 : a);

    /// <summary>a &lt;&lt; shift, saturated to 32 bits.</summary>
    public static int LshiftSat32(int a, int shift) => Limit(a, int.MinValue >> shift, int.MaxValue >> shift) << shift;

    /// <summary>a + b, saturated to 32 bits.</summary>
    public static int AddSat32(int a, int b)
    {
        long sum = (long)a + b;
        return sum > int.MaxValue ? int.MaxValue : sum < int.MinValue ? int.MinValue : (int)sum;
    }

    /// <summary>a - b, saturated to 32 bits.</summary>
    public static int SubSat32(int a, int b)
    {
        long difference = (long)a - b;
        return difference > int.MaxValue ? int.MaxValue : difference < int.MinValue ? int.MinValue : (int)difference;
    }

    /// <summary>a + b for a and b non-negative, saturated at int.MaxValue.</summary>
    public static int AddPosSat32(int a, int b) => ((a + b) & 0x80000000) != 0 ? int.MaxValue : a + b;

    /// <summary>Leading zeros of a 32-bit value (32 for 0).</summary>
    public static int Clz32(int x) => BitOperations.LeadingZeroCount((uint)x);

    /// <summary>Leading zeros of a 64-bit value.</summary>
    public static int Clz64(long x) => BitOperations.LeadingZeroCount((ulong)x);

    /// <summary>Rotate right by <paramref name="rot"/> (left for a negative one).</summary>
    public static int Ror32(int a32, int rot)
    {
        uint x = (uint)a32;
        if (rot == 0)
        {
            return a32;
        }

        // Shifts, not BitOperations' rotates: the Unity build's netstandard2.1 has none.
        int m = -rot;
        return rot < 0 ? (int)((x << m) | (x >> (32 - m))) : (int)((x << (32 - rot)) | (x >> rot));
    }

    /// <summary>Leading zeros, and the 7 bits after the leading one.</summary>
    public static (int Lz, int FracQ7) ClzFrac(int x)
    {
        int lz = Clz32(x);
        return (lz, Ror32(x, 24 - lz) & 0x7F);
    }

    /// <summary>sqrt(x), approximately (its square within about 1%).</summary>
    public static int SqrtApprox(int x)
    {
        if (x <= 0)
        {
            return 0;
        }

        var (lz, fracQ7) = ClzFrac(x);
        int y = (lz & 1) != 0 ? 32768 : 46214; // 46214 = sqrt(2) * 32768
        y >>= lz >> 1;
        return Smlawb(y, y, Smulbb(213, fracQ7));
    }

    /// <summary>(a32 &lt;&lt; qres) / b32, approximately.</summary>
    public static int Div32VarQ(int a32, int b32, int qres)
    {
        int aHeadroom = Clz32(Math.Abs(a32)) - 1;
        int aNorm = a32 << aHeadroom;
        int bHeadroom = Clz32(Math.Abs(b32)) - 1;
        int bNorm = b32 << bHeadroom;
        int bInv = (int.MaxValue >> 2) / (bNorm >> 16);
        int result = Smulwb(aNorm, bInv);
        aNorm = (int)((uint)aNorm - (uint)(Smmul(bNorm, result) << 3));
        result = Smlawb(result, aNorm, bInv);
        int lshift = 29 + aHeadroom - bHeadroom - qres;
        if (lshift < 0)
        {
            return LshiftSat32(result, -lshift);
        }

        return lshift < 32 ? result >> lshift : 0;
    }

    /// <summary>(1 &lt;&lt; qres) / b32, approximately.</summary>
    public static int Inverse32VarQ(int b32, int qres)
    {
        int bHeadroom = Clz32(Math.Abs(b32)) - 1;
        int bNorm = b32 << bHeadroom;
        int bInv = (int.MaxValue >> 2) / (bNorm >> 16);
        int result = bInv << 16;
        int errQ32 = ((1 << 29) - Smulwb(bNorm, bInv)) << 3;
        result = Smlaww(result, errQ32, bInv);
        int lshift = 61 - bHeadroom - qres;
        if (lshift <= 0)
        {
            return LshiftSat32(result, -lshift);
        }

        return lshift < 32 ? result >> lshift : 0;
    }

    /// <summary>silk_lin2log: 128 log2(x), approximately.</summary>
    public static int Lin2Log(int inLin)
    {
        var (lz, fracQ7) = ClzFrac(inLin);
        return ((31 - lz) << 7) + Smlawb(fracQ7, fracQ7 * (128 - fracQ7), 179);
    }

    /// <summary>silk_log2lin: 2^(x/128), approximately (0 for a negative x).</summary>
    public static int Log2Lin(int inLogQ7)
    {
        if (inLogQ7 < 0)
        {
            return 0;
        }

        int output = 1 << (inLogQ7 >> 7);
        int fracQ7 = inLogQ7 & 0x7F;
        int correction = Smlawb(fracQ7, Smulbb(fracQ7, 128 - fracQ7), -174);
        return inLogQ7 < 2048
            ? output + ((output * correction) >> 7)
            : output + ((output >> 7) * correction);
    }

    /// <summary>silk_RAND: SILK's linear congruential generator.</summary>
    public static int Rand(int seed) => (int)(907633515 + ((uint)seed * 196314165));
}
