using AtcTrainer.Core.Units;
using MetricUnits;

namespace AtcTrainer.Tests;

public class UnitTests
{
    [Theory]
    [InlineData("120", 12000)]
    [InlineData("FL177", 17700)]
    [InlineData("17700", 17700)]
    [InlineData("900FT", 900)]
    [InlineData("900 ft", 900)]
    [InlineData("5", 500)]
    [InlineData("0", 0)]
    public void FeetInput(string text, double feet)
    {
        Assert.True(FeetKnots.Instance.TryParseAltitude(text, out var value));
        Assert.Equal(feet, value);
    }

    [Theory]
    [InlineData("8400", 27600)]
    [InlineData("8400M", 27600)]
    [InlineData("S0840", 27600)]
    [InlineData("8900", 29100)]
    [InlineData("FL276", 27600)]
    [InlineData("900FT", 900)]
    public void MetricInput(string text, double feet)
    {
        Assert.True(new MetresKmh().TryParseAltitude(text, out var value));
        Assert.Equal(feet, value, 6);
    }

    [Theory]
    [InlineData("")]
    [InlineData("-100")]
    [InlineData("ABC")]
    [InlineData("99999999999")]
    public void RejectsBadAltitude(string text)
    {
        Assert.False(FeetKnots.Instance.TryParseAltitude(text, out _));
        Assert.False(new MetresKmh().TryParseAltitude(text, out _));
    }

    public static TheoryData<IUnitSystem> Systems => [FeetKnots.Instance, new MetresKmh()];

    [Theory, MemberData(nameof(Systems))]
    public void FormattedTextWithUnitParsesBack(IUnitSystem units)
    {
        for (var feet = 0; feet <= 48000; feet += 37)
        {
            var text = units.FormatAltitude(feet);
            Assert.True(units.TryParseAltitude(text + units.AltitudeUnit, out var value), text);
            Assert.InRange(value, feet - 20, feet + 20); // 显示取整到 10
            Assert.Equal(text, units.FormatAltitude(value));
        }
        for (var knots = 30; knots <= 600; knots++)
        {
            Assert.True(units.TryParseSpeed(units.FormatSpeed(knots) + units.SpeedUnit, out var value));
            Assert.InRange(value, knots - 1, knots + 1);
        }
    }

    [Fact]
    public void MetricStepsFollowLevels()
    {
        var m = new MetresKmh();
        Assert.Equal(29100, m.StepAltitude(27600, 1));  // 8400 → 8900
        Assert.Equal(27600, m.StepAltitude(29100, -1));
        Assert.Equal(27600, m.StepAltitude(27000, 1));  // 层间先对齐
        Assert.Equal(26600, m.StepAltitude(27000, -1));
        Assert.Equal(0, m.StepAltitude(500, -5));
        Assert.Equal("16700", m.FormatAltitude(m.StepAltitude(48900, 3))); // 表顶以上每 600 米一档
        Assert.Equal("084", m.FormatAltitudeTag(27600));
        Assert.Equal("085", m.FormatSpeedTag(459));
    }

    [Fact]
    public void FeetSteps()
    {
        Assert.Equal(18000, FeetKnots.Instance.StepAltitude(17700, 1));
        Assert.Equal(17000, FeetKnots.Instance.StepAltitude(17700, -1));
        Assert.Equal(260, FeetKnots.Instance.StepSpeed(250, 1));
    }
}
