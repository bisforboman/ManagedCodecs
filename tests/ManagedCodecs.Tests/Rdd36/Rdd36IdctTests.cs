using ManagedCodecs.Rdd36;

namespace ManagedCodecs.Tests.Rdd36;

/// <summary>
/// The inverse transforms (<see cref="Rdd36Idct"/>, <see cref="Rdd36Idct12"/>): against samples measured from FFmpeg's decoder, whose arithmetic it
/// follows; its shortcuts against its plain reference on random blocks; and RDD 36's own demand on an inverse
/// transform, the accuracy qualification of Annex A.
/// </summary>
public class Rdd36IdctTests
{
    /// <summary>
    /// Blocks FFmpeg 6.1.1 decoded (coefficients times 8 at 8 * v + u, then its 64 samples), from streams written for
    /// the measurement (docs/decisions/2026-11-15-rdd36-decoder.md): among the ones that tell this arithmetic from
    /// its neighbours.
    /// </summary>
    public static TheoryData<int[], int[]> MeasuredBlocks() => new()
    {
        // W3 is 19265: with 19266 a sample differs.
        {
            [0, 0, -816, 0, 0, 0, 1206, 0, 0, 0, 0, 0, 0, -1176, 0, 0, 0, -2274, 0, 2304, 0, 0, 0, 0, -486, 0, 0, 0, 0, 0, 1926, 1614, 0, 0, 0, 0, 0, 0, 690, 1434, 0, 0, 0, 0, 0, 0, 1848, 0, 1674, 0, 0, 0, 0, 0, 0, 0, 522, 0, 0, 0, 942, 1140, 0, 0],
            [575, 116, 669, 181, 766, 854, 436, 618, 255, 639, 194, 445, 532, 540, 461, 415, 580, 767, 486, 932, 501, 580, 511, 608, 415, 609, 825, 445, 400, 439, 182, 469, 611, 375, 837, 600, 495, 199, 403, 435, 522, 506, 808, 485, 502, 588, 397, 513, 543, 137, 489, 533, 362, 691, 398, 463, 492, 441, 292, 579, 641, 710, 803, 471]
        },
        // W4 is 16384: with 16383 a sample differs.
        {
            [81, 0, 0, 0, 207, 252, 0, 234, -189, 0, 0, -117, 0, 0, 0, 261, 0, 0, 216, 0, 0, 0, 0, 0, -81, 234, 0, 0, -81, 234, 0, 0, 0, 0, 0, -90, 0, -243, 252, 0, 0, 0, 0, 0, 0, 153, 0, 0, 0, -27, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, -27, 0, 0, 0],
            [539, 474, 548, 488, 493, 463, 515, 505, 524, 489, 511, 501, 530, 465, 536, 510, 507, 480, 505, 517, 546, 487, 546, 520, 508, 477, 533, 520, 543, 508, 503, 526, 518, 499, 539, 521, 528, 513, 493, 502, 549, 495, 510, 554, 503, 496, 545, 472, 557, 498, 500, 552, 499, 507, 558, 495, 531, 519, 503, 507, 532, 540, 502, 572]
        },
        // Rows are rounded: without 2^14 a sample differs.
        {
            [74, 60, 0, 0, 0, 0, 0, 0, -90, 0, 0, -112, 0, 0, 0, 126, -76, -78, 0, 0, -192, -118, 0, -38, 0, 0, 0, 0, -56, 0, -80, 0, -38, -80, 60, 0, 0, 0, 0, 138, 0, 48, 0, 0, 0, 0, 82, 0, 0, 0, 0, -152, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 172, 0],
            [485, 515, 532, 482, 505, 499, 517, 513, 504, 525, 503, 511, 518, 508, 518, 500, 523, 502, 541, 529, 505, 506, 487, 524, 539, 503, 513, 519, 528, 491, 518, 512, 538, 498, 515, 516, 523, 510, 519, 517, 515, 541, 507, 544, 512, 504, 521, 509, 530, 524, 509, 517, 508, 554, 498, 500, 502, 524, 506, 501, 511, 530, 519, 519]
        },
        // A dense block.
        {
            [96, 96, 0, 24, -120, -72, -192, -144, 48, 0, 48, -120, -144, -120, 24, 144, 96, -96, 192, 24, 144, 144, -168, 0, -168, -120, -96, -48, 120, -48, 168, 96, 192, 24, -120, 192, 24, -168, -120, 24, -24, 24, 96, -48, 144, -192, -24, 192, 24, 24, 48, -120, 192, 72, -96, 120, 96, 168, 96, -96, 0, -120, -168, 24],
            [517, 541, 507, 496, 559, 478, 528, 545, 490, 523, 519, 516, 456, 557, 538, 494, 523, 582, 534, 517, 496, 464, 528, 518, 497, 545, 517, 493, 543, 551, 495, 488, 491, 565, 518, 523, 526, 548, 490, 475, 492, 452, 508, 527, 491, 502, 491, 509, 519, 533, 488, 505, 498, 497, 502, 520, 551, 552, 458, 568, 516, 527, 562, 499]
        },
        // Samples at both clamps, 4 and 1019.
        {
            [540, -2160, -2880, 0, 1200, 3720, -500, 5100, -2100, 840, 0, 1760, -5920, 200, -5040, -1620, 6200, 840, -480, -8260, 3680, 1100, 3280, -7140, -3200, 0, 740, -2240, 3360, 3680, -4240, 5800, 0, 8540, 9760, 1680, -1000, 2500, -2400, 5500, -1440, 1400, 1300, 280, 0, -2760, -1880, -1600, 7000, 2040, 420, 1500, 3180, 920, -6200, 1640, 1960, -720, -1600, -6860, 2480, 1920, 2000, 7080],
            [1019, 1019, 904, 1019, 272, 4, 1019, 419, 4, 4, 411, 999, 4, 1019, 303, 216, 4, 502, 873, 1019, 1019, 1019, 1019, 452, 1019, 1019, 4, 4, 118, 870, 786, 4, 1019, 4, 1019, 4, 1019, 4, 1019, 4, 439, 4, 4, 1019, 1019, 172, 1019, 205, 4, 4, 1019, 1019, 721, 537, 4, 1019, 1019, 591, 1019, 1019, 520, 797, 298, 1019]
        },
    };

    [Theory]
    [MemberData(nameof(MeasuredBlocks))]
    public void GivesTheSamplesFfmpegGave(int[] coefficients, int[] samples)
    {
        var block = coefficients.Select(c => (short)c).ToArray();
        var fast = new ushort[64];
        var reference = new ushort[64];

        Rdd36Idct.Put(block, fast, 8);
        Rdd36Idct.PutReference(block, reference, 8);

        Assert.Equal(samples, reference.Select(s => (int)s));
        Assert.Equal(samples, fast.Select(s => (int)s));
    }

    /// <summary>The same for the 12-bit transform (<see cref="Rdd36Idct12"/>), from 4:4:4 streams written for the measurement.</summary>
    public static TheoryData<int[], int[]> MeasuredBlocksOf12Bits() => new()
    {
        // W3 is 38531: with 38532 a sample differs.
        {
            [0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, -1404, -1650, 0, 0, 0, 0, -651, 0, 0, 0, 0, 0, 0, 0, 1602, 0, 0, -1215, 0, 0, 0, 0, 0, 0, 0, 0, 2268, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, -2319, 0, 0, 0, 0, 0, 0, 0, 0],
            [1537, 2046, 2454, 3223, 2126, 1654, 1566, 2614, 1505, 1903, 2704, 1044, 2158, 1926, 2521, 1201, 2368, 2158, 1020, 2233, 1596, 2641, 1709, 1957, 3127, 1947, 1876, 2036, 2656, 1833, 2259, 2763, 2332, 2486, 2415, 1241, 1861, 2372, 2798, 1969, 1986, 2089, 951, 1851, 1214, 2573, 1640, 1576, 2246, 1072, 1873, 1786, 2899, 1094, 1689, 1943, 1283, 2682, 3091, 2969, 1872, 2291, 2203, 2360]
        },
        // W4 is 32767: with 32768 a sample differs.
        {
            [0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, -513, 0, 0, 0, -510, 0, 591, 0, 0, -1143, 0, 0, 0, 0, 0, 0, 0, -2460, 0, 0, 0, -1068, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, -174, 0, 0, 0, 0, 2460, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 2622, 0],
            [1606, 2529, 2423, 1415, 1238, 2694, 2205, 1206, 1540, 2708, 2482, 2802, 1822, 1272, 2233, 2592, 3235, 1077, 1596, 2262, 2697, 2751, 1286, 2547, 1728, 2065, 1017, 2745, 2460, 700, 2163, 2438, 1816, 1256, 2748, 1665, 1534, 2446, 1428, 2423, 2117, 2815, 1435, 1602, 2473, 2635, 3237, 1137, 1835, 2125, 3213, 2060, 1733, 2068, 1969, 2450, 2508, 1809, 1469, 1833, 2426, 1818, 1862, 1591]
        },
        // A row with only its first coefficient, odd, is (x0 + 1) >> 1: the full sums differ here.
        {
            [0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, -3, 0, 0, 0, 0, 2043, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1404, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1341, 0, 0, 0, 0, 0, 0, 0],
            [2234, 1694, 2693, 1389, 2801, 1496, 2494, 1953, 1906, 1945, 1873, 1968, 1865, 1960, 1887, 1926, 2159, 2492, 1876, 2680, 1810, 2614, 1999, 2332, 1772, 1940, 1629, 2034, 1595, 2001, 1691, 1860, 2238, 2405, 2094, 2499, 2061, 2466, 2157, 2325, 1764, 2097, 1482, 2286, 1415, 2219, 1604, 1938, 2169, 2209, 2136, 2232, 2128, 2224, 2150, 2190, 2142, 1601, 2601, 1296, 2709, 1403, 2402, 1860]
        },
        // A dense block, with samples at both clamps, 4 and 4091.
        {
            [537, -834, 237, -570, -948, -1083, 765, 603, 1014, -72, -1335, -639, 1197, -570, -933, 1113, 1203, -813, 1260, 1119, -675, 1101, -1332, 720, 1095, -1116, -1314, -258, -621, -1239, 450, -936, -375, -873, -957, 528, 258, 243, -990, -201, 333, -606, 414, 828, -1287, -999, -831, 231, 999, 591, -1329, 546, -141, -558, -675, -180, -1350, -477, 798, 756, -1173, -156, -918, -378],
            [913, 2990, 1922, 2097, 4091, 2952, 3783, 2479, 2730, 1234, 3375, 2282, 2235, 1109, 1898, 3268, 2107, 2724, 2297, 1280, 2362, 1443, 1880, 1638, 1550, 1771, 2666, 1943, 2698, 1792, 1230, 2468, 560, 1546, 1881, 1875, 1402, 2418, 862, 2206, 1575, 2653, 3591, 2575, 2614, 3527, 857, 2774, 1860, 2594, 1877, 4, 480, 2927, 3014, 2648, 2891, 1690, 1676, 1554, 1245, 2024, 3269, 1726]
        },
        // Beyond what pictures give: the mid-range level is added to a column's first value in 16 bits (24574 + 8192 does
        // not wrap, with the rounding's 2 it would), and the sums wrap at 32.
        {
            [0, 0, 0, 0, 0, 0, -22623, 26607, 0, 0, 25923, 0, 0, 0, 0, -31422, 6465, 0, -5715, 16596, 0, 0, -4566, 0, 0, -7275, 0, 0, 6486, 0, 0, 0, 27663, -11292, -29946, 0, 0, -18114, 0, 0, 0, -31095, 0, 30072, 0, 0, 0, 31416, -26889, 0, 0, 16161, 7428, -24891, 0, 0, 0, 0, 0, 0, 16923, 0, 0, 0],
            [2043, 4, 4, 4091, 4091, 4091, 4091, 4091, 4091, 4, 4091, 4, 4, 4, 4091, 3003, 4091, 4091, 4091, 4, 4, 4, 4091, 4, 4, 4, 4091, 4091, 4, 4091, 4, 3711, 4, 4, 4091, 2780, 4091, 4, 686, 4091, 4, 4, 4, 4091, 4091, 4, 4, 4, 4091, 4029, 4091, 4091, 4, 4, 4, 4, 4, 4, 4091, 4, 3841, 4, 4, 4]
        },
    };

    [Theory]
    [MemberData(nameof(MeasuredBlocksOf12Bits))]
    public void GivesThe12BitSamplesFfmpegGave(int[] coefficients, int[] samples)
    {
        var block = coefficients.Select(c => (short)c).ToArray();
        var fast = new ushort[64];
        var reference = new ushort[64];

        Rdd36Idct12.Put(block, fast, 8);
        Rdd36Idct12.PutReference(block, reference, 8);

        Assert.Equal(samples, reference.Select(s => (int)s));
        Assert.Equal(samples, fast.Select(s => (int)s));
    }

    [Theory]
    // A block with only its first coefficient, as FFmpeg decoded it.
    [InlineData(-16200, 23)]
    [InlineData(-13497, 361)]
    [InlineData(-8097, 1036)]
    [InlineData(-264, 2015)]
    [InlineData(-237, 2018)]
    [InlineData(-210, 2022)]
    [InlineData(-183, 2025)]
    [InlineData(-156, 2028)]
    [InlineData(-129, 2032)]
    [InlineData(-102, 2035)]
    [InlineData(-75, 2039)]
    [InlineData(-48, 2042)]
    [InlineData(-21, 2045)]
    [InlineData(3, 2048)]
    [InlineData(30, 2052)]
    [InlineData(57, 2055)]
    [InlineData(84, 2058)]
    [InlineData(111, 2062)]
    [InlineData(138, 2065)]
    [InlineData(165, 2069)]
    [InlineData(192, 2072)]
    [InlineData(219, 2075)]
    [InlineData(246, 2079)]
    [InlineData(6306, 2836)]
    [InlineData(16200, 4073)]
    [InlineData(short.MinValue, 4)] // the clamps (7.5.1 allows them or 0 to 4095)
    [InlineData(short.MaxValue, 4091)]
    public void GivesTheFlat12BitBlocksFfmpegGave(int coefficient, int sample)
    {
        var block = new short[64];
        block[0] = (short)coefficient;
        var fast = new ushort[64];
        var reference = new ushort[64];

        Rdd36Idct12.Put(block, fast, 8);
        Rdd36Idct12.PutReference(block, reference, 8);

        Assert.All(reference, s => Assert.Equal(sample, s));
        Assert.All(fast, s => Assert.Equal(sample, s));
    }

    [Theory]
    // A block with only its first coefficient, as FFmpeg decoded it: sample - 512 is (((x + 1) >> 1) + 8) >> 4, so
    // the steps come at 15, 48, 80 going up and at -17, -49 going down, not at the 16s of an exact rounding.
    [InlineData(0, 512)]
    [InlineData(14, 512)]
    [InlineData(15, 513)]
    [InlineData(46, 513)]
    [InlineData(48, 514)]
    [InlineData(78, 514)]
    [InlineData(80, 515)]
    [InlineData(-16, 512)]
    [InlineData(-18, 511)]
    [InlineData(-48, 511)]
    [InlineData(-50, 510)]
    [InlineData(2000, 575)]
    [InlineData(2046, 576)]
    [InlineData(4000, 637)]
    [InlineData(4094, 640)]
    [InlineData(8000, 762)]
    [InlineData(-2048, 448)]
    [InlineData(-4096, 384)]
    [InlineData(16382, 1019)] // the upper clamp: 1019, not 1023
    public void GivesTheFlatBlocksFfmpegGave(int coefficient, int sample)
    {
        var block = new short[64];
        block[0] = (short)coefficient;
        var fast = new ushort[64];
        var reference = new ushort[64];

        Rdd36Idct.Put(block, fast, 8);
        Rdd36Idct.PutReference(block, reference, 8);

        Assert.All(reference, s => Assert.Equal(sample, s));
        Assert.All(fast, s => Assert.Equal(sample, s));
    }

    [Fact]
    public void ClampsToTheLevelsBetweenTheTimingReferences()
    {
        // 7.5.1 allows either clamp; FFmpeg's is 4 to 1019 (the 10-bit levels outside BT.601's timing references).
        var block = new short[64];
        var samples = new ushort[64];
        block[0] = short.MinValue;
        Rdd36Idct.Put(block, samples, 8);
        Assert.All(samples, s => Assert.Equal(4, s));

        block[0] = short.MaxValue;
        Rdd36Idct.Put(block, samples, 8);
        Assert.All(samples, s => Assert.Equal(1019, s));
    }

    [Theory]
    [InlineData(0, false)] // as pictures give them: sparse, small
    [InlineData(0, true)]
    [InlineData(1, false)] // dense, within the 12 bits RDD 36 expects of coefficients (times 8: 15 bits)
    [InlineData(1, true)]
    [InlineData(2, false)] // any 16 bits: sums wrap, the same way in both
    [InlineData(2, true)]
    [InlineData(3, false)] // the first row alone
    [InlineData(3, true)]
    [InlineData(4, false)] // the first column alone: every row has only its first coefficient
    [InlineData(4, true)]
    [InlineData(5, false)] // one row, not the first
    [InlineData(5, true)]
    public void TheShortcutsGiveWhatTheReferenceGives(int kind, bool twelveBits)
    {
        var random = new Random(kind);
        var block = new short[64];
        var fast = new ushort[(7 * 11) + 8];
        var reference = new ushort[(7 * 11) + 8];
        for (int round = 0; round < 20000; round++)
        {
            Array.Clear(block);
            switch (kind)
            {
                case 0:
                    block[0] = (short)random.Next(-4000, 4001);
                    for (int i = random.Next(0, 6); i > 0; i--)
                    {
                        block[random.Next(64)] = (short)random.Next(-300, 301);
                    }

                    break;
                case 1:
                    for (int i = 0; i < 64; i++)
                    {
                        block[i] = (short)random.Next(-16384, 16384);
                    }

                    break;
                case 2:
                    for (int i = 0; i < 64; i++)
                    {
                        block[i] = (short)random.Next(short.MinValue, short.MaxValue + 1);
                    }

                    break;
                case 3:
                    for (int i = 0; i < 8; i++)
                    {
                        block[i] = (short)random.Next(-2000, 2001);
                    }

                    break;
                case 4:
                    for (int i = 0; i < 8; i++)
                    {
                        block[i * 8] = (short)(random.Next(4) == 0 ? 0 : random.Next(-2000, 2001));
                    }

                    break;
                default:
                    for (int i = 0, row = random.Next(1, 8); i < 8; i++)
                    {
                        block[(row * 8) + i] = (short)random.Next(-2000, 2001);
                    }

                    break;
            }

            Array.Fill(reference, (ushort)0xFFFF);
            if (twelveBits)
            {
                Rdd36Idct12.PutReference(block, reference, 11);
            }
            else
            {
                Rdd36Idct.PutReference(block, reference, 11);
            }

            foreach (var (name, put) in Transforms(twelveBits))
            {
                Array.Fill(fast, (ushort)0xFFFF);
                put(block, fast, 11);
                Assert.True(reference.AsSpan().SequenceEqual(fast), $"Round {round}: {name} differs from the reference.");
            }
        }

        // A stride of 11: the three samples between rows were left alone.
        for (int y = 0; y < 7; y++)
        {
            Assert.Equal([0xFFFF, 0xFFFF, 0xFFFF], fast[((y * 11) + 8)..((y + 1) * 11)]);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EveryFlatBlockIsTheReferences(bool twelveBits)
    {
        // A block with only its first coefficient has a path of its own in each transform.
        var block = new short[64];
        var fast = new ushort[64];
        var reference = new ushort[64];
        var transforms = Transforms(twelveBits);
        for (int first = short.MinValue; first <= short.MaxValue; first++)
        {
            block[0] = (short)first;
            if (twelveBits)
            {
                Rdd36Idct12.PutReference(block, reference, 8);
            }
            else
            {
                Rdd36Idct.PutReference(block, reference, 8);
            }

            foreach (var (name, put) in transforms)
            {
                put(block, fast, 8);
                Assert.True(reference.AsSpan().SequenceEqual(fast), $"{name} of {first} differs from the reference.");
            }
        }
    }

    private delegate void Transform(ReadOnlySpan<short> block, Span<ushort> dest, int stride);

    /// <summary>The scalar transform and the vector ones this machine can run.</summary>
    private static List<(string Name, Transform Put)> Transforms(bool twelveBits)
    {
        List<(string, Transform)> transforms = [("PutScalar", twelveBits ? Rdd36Idct12.PutScalar : Rdd36Idct.PutScalar)];
#if !UNITY_BUILD
        if (System.Runtime.Intrinsics.Vector128.IsHardwareAccelerated)
        {
            transforms.Add(("Put128", twelveBits ? Rdd36IdctVector.Put128<Rdd36Idct12.Vectors> : Rdd36IdctVector.Put128<Rdd36Idct.Vectors>));
        }

        if (System.Runtime.Intrinsics.X86.Avx2.IsSupported)
        {
            transforms.Add(("Put256", twelveBits ? Rdd36IdctVector.Put256<Rdd36Idct12.Vectors> : Rdd36IdctVector.Put256<Rdd36Idct.Vectors>));
        }

#endif
        return transforms;
    }

    [Fact]
    public void TheSamplesAreTheUnroundedValuesRounded()
    {
        // What Annex A is measured on (below) is what the samples come from: (value + 2^17) >> 18, plus 512, clamped.
        var random = new Random(12);
        var block = new short[64];
        var samples = new ushort[64];
        var values = new int[64];
        for (int round = 0; round < 2000; round++)
        {
            for (int i = 0; i < 64; i++)
            {
                block[i] = (short)(random.Next(8) == 0 ? random.Next(-3000, 3001) : 0);
            }

            Rdd36Idct.PutReference(block, samples, 8);
            Rdd36Idct.Unrounded(block, values);

            for (int i = 0; i < 64; i++)
            {
                Assert.Equal(Math.Clamp(((values[i] + (1 << 17)) >> 18) + 512, 4, 1019), samples[i]);
            }
        }
    }

    [Fact]
    public void The12BitSamplesAreTheUnroundedValuesRounded()
    {
        // The mid-range level and the rounding come in with a column's first value: W4 * (8192 + 2) more, which is
        // 2048 levels of 2^17 and 57342 (not 2^16, a half).
        var random = new Random(13);
        var block = new short[64];
        var samples = new ushort[64];
        var values = new int[64];
        for (int round = 0; round < 2000; round++)
        {
            for (int i = 0; i < 64; i++)
            {
                block[i] = (short)(random.Next(8) == 0 ? random.Next(-3000, 3001) : 0);
            }

            Rdd36Idct12.PutReference(block, samples, 8);
            Rdd36Idct12.Unrounded(block, values);

            for (int i = 0; i < 64; i++)
            {
                Assert.Equal(Math.Clamp(((values[i] + 57342) >> 17) + 2048, 4, 4091), samples[i]);
            }
        }
    }

    [Theory]
    [InlineData(2048, 2047, 1, false)]
    [InlineData(2048, 2047, -1, false)]
    [InlineData(40, 40, 1, false)]
    [InlineData(40, 40, -1, false)]
    [InlineData(2400, 2400, 1, false)]
    [InlineData(2400, 2400, -1, false)]
    [InlineData(2048, 2047, 1, true)]
    [InlineData(2048, 2047, -1, true)]
    [InlineData(40, 40, 1, true)]
    [InlineData(40, 40, -1, true)]
    [InlineData(2400, 2400, 1, true)]
    [InlineData(2400, 2400, -1, true)]
    public void MeetsAnnexAsAccuracyQualification(int low, int high, int sign, bool twelveBits)
    {
        // RDD 36, Annex A, steps 1 to 7 (after IEEE Std 1180-1990, 3.2): 10,000 blocks of random integers in
        // [-low, high], divided by 8, through a reference forward DCT, rounded to quarter-integers and clipped to
        // [-2048, 2047.75]; then through a reference inverse DCT and through the one under test, both clipped to
        // [-256, 256] at full precision, and the errors between them. The random numbers are the generator of IEEE
        // 1180's appendix, as it is commonly reproduced (the standard itself was not at hand).
        const int Blocks = 10000;
        var peak = new double[64];
        var sum = new double[64];
        var squares = new double[64];
        var pixels = new double[64];
        var coefficients = new double[64];
        var reference = new double[64];
        var block = new short[64];
        var values = new int[64];
        long randx = 1;
        for (int n = 0; n < Blocks; n++)
        {
            for (int i = 0; i < 64; i++)
            {
                randx = ((randx * 1103515245) + 12345) & 0xFFFFFFFF;
                double x = (randx & 0x7FFFFFFE) / (double)0x7FFFFFFF * (low + high + 1);
                pixels[i] = sign * ((long)x - low) / 8.0;
            }

            ReferenceDct(pixels, coefficients, forward: true);
            for (int i = 0; i < 64; i++)
            {
                coefficients[i] = Math.Clamp(Math.Floor((coefficients[i] * 4) + 0.5) / 4, -2048, 2047.75);

                // The transform takes coefficients times 8: quarter-integers are whole there.
                block[i] = (short)(coefficients[i] * 8);
            }

            ReferenceDct(coefficients, reference, forward: false);
            if (twelveBits)
            {
                Rdd36Idct12.Unrounded(block, values);
            }
            else
            {
                Rdd36Idct.Unrounded(block, values);
            }

            for (int i = 0; i < 64; i++)
            {
                double error = Math.Clamp(values[i] / (double)(1 << (twelveBits ? 20 : 19)), -256, 256) - Math.Clamp(reference[i], -256, 256);
                peak[i] = Math.Max(peak[i], Math.Abs(error));
                sum[i] += error;
                squares[i] += error * error;
            }
        }

        // The criteria (1) to (5) that end Annex A.
        Assert.True(peak.Max() <= 0.15, $"Peak error {peak.Max()}.");
        Assert.True(squares.Max() / Blocks <= 0.002, $"Mean square error at a pixel {squares.Max() / Blocks}.");
        Assert.True(squares.Sum() / (64 * Blocks) <= 0.001, $"Overall mean square error {squares.Sum() / (64 * Blocks)}.");
        Assert.True(sum.Max(Math.Abs) / Blocks <= 0.0015, $"Mean error at a pixel {sum.Max(Math.Abs) / Blocks}.");
        Assert.True(Math.Abs(sum.Sum()) / (64 * Blocks) <= 0.00015, $"Overall mean error {Math.Abs(sum.Sum()) / (64 * Blocks)}.");
    }

    [Fact]
    public void RefusesBuffersThatAreTooSmall()
    {
        Assert.Throws<ArgumentException>(() => Rdd36Idct12.Put(new short[63], new ushort[64], 8));
        Assert.Throws<ArgumentException>(() => Rdd36Idct12.PutReference(new short[64], new ushort[63], 8));
        Assert.Throws<ArgumentException>(() => Rdd36Idct.Put(new short[63], new ushort[64], 8));
        Assert.Throws<ArgumentException>(() => Rdd36Idct.Put(new short[64], new ushort[63], 8));
        Assert.Throws<ArgumentException>(() => Rdd36Idct.Put(new short[64], new ushort[64], 7));
        Assert.Throws<ArgumentException>(() => Rdd36Idct.PutReference(new short[64], new ushort[(7 * 9) + 7], 9));
    }

    /// <summary>
    /// The separable, orthogonal 8x8 DCT of 7.4 and its inverse in double precision:
    /// f[y][x] = 1/4 * sum of C(u) C(v) F[v][u] cos((2x + 1) u pi / 16) cos((2y + 1) v pi / 16), C(0) = 1/sqrt(2).
    /// </summary>
    private static void ReferenceDct(double[] input, double[] output, bool forward)
    {
        // Separable: basis[k][n] = C(k) / 2 * cos((2n + 1) k pi / 16); F = B f B^T, f = B^T F B.
        var basis = new double[8, 8];
        for (int k = 0; k < 8; k++)
        {
            for (int n = 0; n < 8; n++)
            {
                basis[k, n] = (k == 0 ? Math.Sqrt(0.5) : 1) / 2 * Math.Cos(((2 * n) + 1) * k * Math.PI / 16);
            }
        }

        var half = new double[64];
        for (int a = 0; a < 8; a++)
        {
            for (int b = 0; b < 8; b++)
            {
                double total = 0;
                for (int c = 0; c < 8; c++)
                {
                    total += input[(a * 8) + c] * (forward ? basis[b, c] : basis[c, b]);
                }

                half[(a * 8) + b] = total;
            }
        }

        for (int a = 0; a < 8; a++)
        {
            for (int b = 0; b < 8; b++)
            {
                double total = 0;
                for (int c = 0; c < 8; c++)
                {
                    total += half[(c * 8) + b] * (forward ? basis[a, c] : basis[c, a]);
                }

                output[(a * 8) + b] = total;
            }
        }
    }
}
