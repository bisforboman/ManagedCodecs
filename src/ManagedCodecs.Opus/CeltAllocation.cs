namespace ManagedCodecs.Opus;

/// <summary>
/// CELT's bit allocation (RFC 6716 4.3.3, rate.c): each band's caps, the static allocation interpolated to the frame's
/// budget, band skipping, intensity and dual stereo, and the split of each band's bits between fine energy and PVQ. All of
/// it in integers (1/8 bit), and normative: the encoder runs the same arithmetic, so a difference here reads other bits.
/// </summary>
internal static class CeltAllocation
{
    private const int BitRes = RangeDecoder.BitRes;
    private const int AllocSteps = 6;
    private const int FineOffset = 21;
    private const int LogMaxPseudo = 6;

    /// <summary>The most fine energy bits a band takes (MAX_FINE_BITS).</summary>
    public const int MaxFineBits = 8;

    /// <summary>The allocation vectors of <see cref="CeltTables.Allocation"/>.</summary>
    private const int AllocVectors = 11;

    /// <summary>init_caps (4.3.3): each band's most bits, in 1/8 bit, from the cache's caps.</summary>
    public static void InitCaps(Span<int> cap, int lm, int channels)
    {
        var edges = CeltTables.BandEdges;
        var caps = CeltTables.CacheCaps;
        for (int i = 0; i < CeltTables.Bands; i++)
        {
            int n = (edges[i + 1] - edges[i]) << lm;
            cap[i] = ((caps[(CeltTables.Bands * ((2 * lm) + channels - 1)) + i] + 64) * channels * n) >> 2;
        }
    }

    /// <summary>get_pulses: the pulse count of a pseudo-pulse index (40 of them, the larger ones spaced by eighths of octaves).</summary>
    public static int GetPulses(int i) => i < 8 ? i : (8 + (i & 7)) << ((i >> 3) - 1);

    /// <summary>bits2pulses: the pseudo-pulse index whose cost in the cache is nearest <paramref name="bits"/> (1/8 bit).</summary>
    public static int BitsToPulses(int band, int lm, int bits)
    {
        var cache = CeltTables.CacheBits[CeltTables.CacheIndex[((lm + 1) * CeltTables.Bands) + band]..];
        int lo = 0;
        int hi = cache[0];
        bits--;
        for (int i = 0; i < LogMaxPseudo; i++)
        {
            int mid = (lo + hi + 1) >> 1;
            if (cache[mid] >= bits)
            {
                hi = mid;
            }
            else
            {
                lo = mid;
            }
        }

        return bits - (lo == 0 ? -1 : cache[lo]) <= cache[hi] - bits ? lo : hi;
    }

    /// <summary>pulses2bits: what a pseudo-pulse index costs, in 1/8 bit.</summary>
    public static int PulsesToBits(int band, int lm, int pulses)
    {
        var cache = CeltTables.CacheBits[CeltTables.CacheIndex[((lm + 1) * CeltTables.Bands) + band]..];
        return pulses == 0 ? 0 : cache[pulses] + 1;
    }

    /// <summary>
    /// compute_allocation (4.3.3): splits <paramref name="total"/> (1/8 bit) between the bands [start, end), reading the
    /// skip flags, intensity and dual stereo on the way. Returns the coded bands' end.
    /// </summary>
    public static int Compute(
        int start,
        int end,
        scoped ReadOnlySpan<int> offsets,
        scoped ReadOnlySpan<int> cap,
        int allocTrim,
        out int intensity,
        out bool dualStereo,
        int total,
        out int balance,
        scoped Span<int> pulses,
        scoped Span<int> ebits,
        scoped Span<int> finePriority,
        int channels,
        int lm,
        ref RangeDecoder dec)
    {
        var edges = CeltTables.BandEdges;
        var alloc = CeltTables.Allocation;
        const int Len = CeltTables.Bands;
        total = Math.Max(total, 0);
        int skipStart = start;

        // Reservations for the skip flag, intensity and dual stereo.
        int skipRsv = total >= 1 << BitRes ? 1 << BitRes : 0;
        total -= skipRsv;
        int intensityRsv = 0;
        int dualStereoRsv = 0;
        if (channels == 2)
        {
            intensityRsv = CeltTables.Log2Frac[end - start];
            if (intensityRsv > total)
            {
                intensityRsv = 0;
            }
            else
            {
                total -= intensityRsv;
                dualStereoRsv = total >= 1 << BitRes ? 1 << BitRes : 0;
                total -= dualStereoRsv;
            }
        }

        Span<int> bits1 = stackalloc int[Len];
        Span<int> bits2 = stackalloc int[Len];
        Span<int> thresh = stackalloc int[Len];
        Span<int> trimOffset = stackalloc int[Len];
        for (int j = start; j < end; j++)
        {
            int width = edges[j + 1] - edges[j];

            // Below this a band gets no PVQ bits at all (3/16 bit a coefficient, at least one bit a channel).
            thresh[j] = Math.Max(channels << BitRes, ((3 * width) << lm << BitRes) >> 4);
            trimOffset[j] = (channels * width * (allocTrim - 5 - lm) * (end - j - 1) * (1 << (lm + BitRes))) >> 6;

            // Less resolution to single-coefficient bands, which gain more from a coarse value each.
            if (width << lm == 1)
            {
                trimOffset[j] -= channels << BitRes;
            }
        }

        // The highest allocation vector that fits the budget, by bisection.
        int lo = 1;
        int hi = AllocVectors - 1;
        do
        {
            bool done = false;
            int psum = 0;
            int mid = (lo + hi) >> 1;
            for (int j = end; j-- > start;)
            {
                int n = edges[j + 1] - edges[j];
                int bitsj = (channels * n * alloc[(mid * Len) + j]) << lm >> 2;
                if (bitsj > 0)
                {
                    bitsj = Math.Max(0, bitsj + trimOffset[j]);
                }

                bitsj += offsets[j];
                if (bitsj >= thresh[j] || done)
                {
                    done = true;
                    psum += Math.Min(bitsj, cap[j]);
                }
                else if (bitsj >= channels << BitRes)
                {
                    psum += channels << BitRes;
                }
            }

            if (psum > total)
            {
                hi = mid - 1;
            }
            else
            {
                lo = mid + 1;
            }
        }
        while (lo <= hi);

        hi = lo--;
        for (int j = start; j < end; j++)
        {
            int n = edges[j + 1] - edges[j];
            int bits1j = (channels * n * alloc[(lo * Len) + j]) << lm >> 2;
            int bits2j = hi >= AllocVectors ? cap[j] : (channels * n * alloc[(hi * Len) + j]) << lm >> 2;
            if (bits1j > 0)
            {
                bits1j = Math.Max(0, bits1j + trimOffset[j]);
            }

            if (bits2j > 0)
            {
                bits2j = Math.Max(0, bits2j + trimOffset[j]);
            }

            if (lo > 0)
            {
                bits1j += offsets[j];
            }

            bits2j += offsets[j];
            if (offsets[j] > 0)
            {
                skipStart = j;
            }

            bits1[j] = bits1j;
            bits2[j] = Math.Max(0, bits2j - bits1j);
        }

        return Interpolate(start, end, skipStart, bits1, bits2, thresh, cap, total, out balance, skipRsv, out intensity, intensityRsv, out dualStereo, dualStereoRsv, pulses, ebits, finePriority, channels, lm, ref dec);
    }

    /// <summary>interp_bits2pulses (4.3.3): interpolates between two allocation vectors in 1/64 steps, then skips bands from the top.</summary>
    private static int Interpolate(
        int start,
        int end,
        int skipStart,
        scoped ReadOnlySpan<int> bits1,
        scoped ReadOnlySpan<int> bits2,
        scoped ReadOnlySpan<int> thresh,
        scoped ReadOnlySpan<int> cap,
        int total,
        out int balanceOut,
        int skipRsv,
        out int intensity,
        int intensityRsv,
        out bool dualStereo,
        int dualStereoRsv,
        scoped Span<int> bits,
        scoped Span<int> ebits,
        scoped Span<int> finePriority,
        int channels,
        int lm,
        ref RangeDecoder dec)
    {
        var edges = CeltTables.BandEdges;
        int allocFloor = channels << BitRes;
        int stereo = channels > 1 ? 1 : 0;
        int logM = lm << BitRes;
        int lo = 0;
        int hi = 1 << AllocSteps;
        int psum;
        bool done;
        for (int i = 0; i < AllocSteps; i++)
        {
            int mid = (lo + hi) >> 1;
            psum = 0;
            done = false;
            for (int j = end; j-- > start;)
            {
                int tmp = bits1[j] + ((mid * bits2[j]) >> AllocSteps);
                if (tmp >= thresh[j] || done)
                {
                    done = true;
                    psum += Math.Min(tmp, cap[j]);
                }
                else if (tmp >= allocFloor)
                {
                    psum += allocFloor;
                }
            }

            if (psum > total)
            {
                hi = mid;
            }
            else
            {
                lo = mid;
            }
        }

        psum = 0;
        done = false;
        for (int j = end; j-- > start;)
        {
            int tmp = bits1[j] + ((lo * bits2[j]) >> AllocSteps);
            if (tmp < thresh[j] && !done)
            {
                tmp = tmp >= allocFloor ? allocFloor : 0;
            }
            else
            {
                done = true;
            }

            tmp = Math.Min(tmp, cap[j]);
            bits[j] = tmp;
            psum += tmp;
        }

        // Skipping: from the top, each band above its threshold codes whether it is the last; bands below are skipped.
        int codedBands;
        int left;
        int percoeff;
        for (codedBands = end; ; codedBands--)
        {
            int j = codedBands - 1;

            // Never skip the first band, nor one dynalloc boosted.
            if (j <= skipStart)
            {
                total += skipRsv;
                break;
            }

            // The left-over bits this band would get, including those taken back from skipped bands above.
            left = total - psum;
            percoeff = left / (edges[codedBands] - edges[start]);
            left -= (edges[codedBands] - edges[start]) * percoeff;
            int rem = Math.Max(left - (edges[j] - edges[start]), 0);
            int bandWidth = edges[codedBands] - edges[j];
            int bandBits = bits[j] + (percoeff * bandWidth) + rem;

            // Only a band above its threshold codes the flag; one below is skipped without it.
            if (bandBits >= Math.Max(thresh[j], allocFloor + (1 << BitRes)))
            {
                if (dec.BitLogp(1))
                {
                    break;
                }

                psum += 1 << BitRes;
                bandBits -= 1 << BitRes;
            }

            psum -= bits[j] + intensityRsv;
            if (intensityRsv > 0)
            {
                intensityRsv = CeltTables.Log2Frac[j - start];
            }

            psum += intensityRsv;
            if (bandBits >= allocFloor)
            {
                psum += allocFloor;
                bits[j] = allocFloor;
            }
            else
            {
                bits[j] = 0;
            }
        }

        if (codedBands <= start)
        {
            throw new InvalidDataException("CELT's allocation coded no band (RFC 6716 4.3.3).");
        }

        intensity = intensityRsv > 0 ? start + (int)dec.DecodeUint((uint)(codedBands + 1 - start)) : 0;
        if (intensity <= start)
        {
            total += dualStereoRsv;
            dualStereoRsv = 0;
        }

        dualStereo = dualStereoRsv > 0 && dec.BitLogp(1);

        // What is left, spread over the coded bands: equally a coefficient, then the remainder from the bottom.
        left = total - psum;
        percoeff = left / (edges[codedBands] - edges[start]);
        left -= (edges[codedBands] - edges[start]) * percoeff;
        for (int j = start; j < codedBands; j++)
        {
            bits[j] += percoeff * (edges[j + 1] - edges[j]);
        }

        for (int j = start; j < codedBands; j++)
        {
            int tmp = Math.Min(left, edges[j + 1] - edges[j]);
            bits[j] += tmp;
            left -= tmp;
        }

        // Each band's bits split between fine energy and PVQ; what a cap takes off goes on to the next band.
        int balance = 0;
        int band;
        for (band = start; band < codedBands; band++)
        {
            int n0 = edges[band + 1] - edges[band];
            int n = n0 << lm;
            int excess;
            bits[band] += balance;
            if (n > 1)
            {
                excess = Math.Max(bits[band] - cap[band], 0);
                bits[band] -= excess;
                int den = (channels * n) + (channels == 2 && n > 2 && !dualStereo && band < intensity ? 1 : 0);
                int nClogN = den * (CeltTables.LogN[band] + logM);

                // Fine bits offset by log2(N)/2 + FINE_OFFSET against their fair share of the band's bits.
                int offset = (nClogN >> 1) - (den * FineOffset);
                if (n == 2)
                {
                    offset += den << BitRes >> 2;
                }

                // The second and third fine bit's offset.
                if (bits[band] + offset < (den * 2) << BitRes)
                {
                    offset += nClogN >> 2;
                }
                else if (bits[band] + offset < (den * 3) << BitRes)
                {
                    offset += nClogN >> 3;
                }

                ebits[band] = Math.Max(0, (bits[band] + offset + (den << (BitRes - 1))) / (den << BitRes));
                if (channels * ebits[band] > (bits[band] >> BitRes))
                {
                    ebits[band] = bits[band] >> stereo >> BitRes;
                }

                ebits[band] = Math.Min(ebits[band], MaxFineBits);

                // Rounded down or capped: a candidate for the last fine energy pass.
                finePriority[band] = ebits[band] * (den << BitRes) >= bits[band] + offset ? 1 : 0;
                bits[band] -= (channels * ebits[band]) << BitRes;
            }
            else
            {
                excess = Math.Max(0, bits[band] - (channels << BitRes));
                bits[band] -= excess;
                ebits[band] = 0;
                finePriority[band] = 1;
            }

            // Fine energy can't use quant_all_bands' rebalancing: it takes what a cap leaves here.
            if (excess > 0)
            {
                int extraFine = Math.Min(excess >> (stereo + BitRes), MaxFineBits - ebits[band]);
                ebits[band] += extraFine;
                int extraBits = (extraFine * channels) << BitRes;
                finePriority[band] = extraBits >= excess - balance ? 1 : 0;
                excess -= extraBits;
            }

            balance = excess;
        }

        balanceOut = balance;

        // Skipped bands: whatever they hold goes to fine energy.
        for (; band < end; band++)
        {
            ebits[band] = bits[band] >> stereo >> BitRes;
            bits[band] = 0;
            finePriority[band] = ebits[band] < 1 ? 1 : 0;
        }

        return codedBands;
    }
}
