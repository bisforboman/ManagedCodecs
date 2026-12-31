namespace ManagedCodecs.Containers;

/// <summary>The start timecodes that Matroska and AVI keep as text (hh:mm:ss:ff), as the frame number a <see cref="Timecode"/> is.</summary>
internal static class TimecodeText
{
    /// <summary>
    /// The first of <paramref name="texts"/> that is a timecode at <paramref name="framesPerSecond"/>, or null. The text
    /// doesn't say what it counts in: it is taken to be the video's rate, rounded (30 for 29.97).
    /// </summary>
    public static Timecode? First(IEnumerable<string> texts, double framesPerSecond)
    {
        foreach (string text in texts)
        {
            if (Parse(text, framesPerSecond) is { } timecode)
            {
                return timecode;
            }
        }

        return null;
    }

    /// <summary>
    /// hh:mm:ss:ff, or with ';' or '.' before the frames for drop frame, as FFmpeg's <c>-timecode</c> takes it. Null for
    /// anything else: a field past its range, a code that drop frame drops, or drop frame at a rate that has none.
    /// </summary>
    public static Timecode? Parse(string text, double framesPerSecond)
    {
        if (!(framesPerSecond is >= 0.5 and < 1000))
        {
            return null;
        }

        int timecodeBase = (int)Math.Round(framesPerSecond, MidpointRounding.AwayFromZero);
        var s = text.AsSpan().Trim();
        if (s.Length != (timecodeBase > 100 && s.Length == 12 ? 12 : 11) || s[2] != ':' || s[5] != ':' || s[8] is not (':' or ';' or '.'))
        {
            return null;
        }

        bool dropFrame = s[8] != ':';
        int hours = Number(s[..2]);
        int minutes = Number(s.Slice(3, 2));
        int seconds = Number(s.Slice(6, 2));
        int frames = Number(s[9..]);
        if (hours is < 0 or > 23 || minutes is < 0 or > 59 || seconds is < 0 or > 59 || frames < 0 || frames >= timecodeBase)
        {
            return null;
        }

        long totalMinutes = (hours * 60L) + minutes;
        long number = (((totalMinutes * 60) + seconds) * timecodeBase) + frames;
        if (dropFrame)
        {
            // SMPTE ST 12-1: every minute but each tenth starts at code 2 (at a base of 30; 4 at 60).
            int drop = 2 * (timecodeBase / 30);
            if (timecodeBase % 30 != 0 || (minutes % 10 != 0 && seconds == 0 && frames < drop))
            {
                return null;
            }

            number -= drop * (totalMinutes - (totalMinutes / 10));
        }

        return new Timecode(number, timecodeBase, dropFrame);
    }

    // The digits' value, or -1 where one isn't a digit.
    private static int Number(ReadOnlySpan<char> digits)
    {
        int value = 0;
        foreach (char c in digits)
        {
            if (c is < '0' or > '9')
            {
                return -1;
            }

            value = (value * 10) + (c - '0');
        }

        return value;
    }
}
