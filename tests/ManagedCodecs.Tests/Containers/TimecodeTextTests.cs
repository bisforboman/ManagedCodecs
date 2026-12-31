using ManagedCodecs.Containers;

namespace ManagedCodecs.Tests.Containers;

/// <summary>
/// Timecodes that are text in the file (Matroska's TIMECODE tag, AVI's 'ISMP'): <see cref="TimecodeText"/> undoes
/// <see cref="Timecode.ToString"/>. The files are compared with ffprobe in VideoProbeTests (mkv-timecode, mkv-timecode-track, avi-timecode).
/// </summary>
public class TimecodeTextTests
{
    [Theory]
    [InlineData("01:00:00:00", 25, 90_000, 25, false)]
    [InlineData("01:00:00:00", 24000 / 1001.0, 86_400, 24, false)]
    [InlineData("01:09:59;29", 30000 / 1001.0, 125_873, 30, true)]
    [InlineData("01:09:59.29", 30000 / 1001.0, 125_873, 30, true)]
    [InlineData("01:00:00;00", 60000 / 1001.0, 215_784, 60, true)]
    [InlineData(" 00:00:01:00 ", 25, 25, 25, false)]
    [InlineData("00:00:01:100", 120, 220, 120, false)]
    [InlineData("00:00:01:10", 120, 130, 120, false)]
    public void ReadsTheText(string text, double rate, long frame, int timecodeBase, bool dropFrame) =>
        Assert.Equal(new Timecode(frame, timecodeBase, dropFrame), TimecodeText.Parse(text, rate));

    [Theory]
    [InlineData("", 25)]
    [InlineData("garbage", 25)]
    [InlineData("1:00:00:00", 25)]
    [InlineData("01:00:00:000", 25)]
    [InlineData("01-00-00-00", 25)]
    [InlineData("01:00:00,00", 30)]
    [InlineData("0a:00:00:00", 25)]
    [InlineData("24:00:00:00", 25)]
    [InlineData("00:60:00:00", 25)]
    [InlineData("00:00:60:00", 25)]
    [InlineData("00:00:00:25", 25)] // no such frame at 25 a second
    [InlineData("00:00:00;00", 25)] // no drop frame at 25 a second
    [InlineData("00:01:00;01", 30)] // a dropped code
    [InlineData("00:01:00;03", 60)]
    [InlineData("00:00:00:00", 0)]
    [InlineData("00:00:00:00", double.NaN)]
    [InlineData("00:00:00:00", double.PositiveInfinity)]
    public void GivesNoneForAnythingElse(string text, double rate) => Assert.Null(TimecodeText.Parse(text, rate));

    [Theory]
    [InlineData(25, false)]
    [InlineData(30, true)]
    [InlineData(60, true)]
    public void UndoesToString(int timecodeBase, bool dropFrame)
    {
        // Every frame of 21 minutes: two ten-minute boundaries and those between.
        for (long frame = 0; frame < 21 * 60 * timecodeBase; frame++)
        {
            var timecode = new Timecode(frame, timecodeBase, dropFrame);
            Assert.Equal(timecode, TimecodeText.Parse(timecode.ToString(), timecodeBase));
        }
    }
}
