// Tests of the pure rules for the max servo angle editors (slider range, number field input, turns display).

using BrickController2.UI.ViewModels;
using FluentAssertions;
using System.Globalization;
using Xunit;

namespace BrickController2.Tests.UI.ViewModels;

/// <summary>
/// Rules of <see cref="ServoAngleRange"/>.
/// </summary>
public class ServoAngleRangeTests
{
    [Theory]
    [InlineData(180, false)]
    [InlineData(181, true)]
    [InlineData(360000, true)]
    public void IsExtended_OnlyAboveTheSliderRange(int limit, bool expected)
    {
        ServoAngleRange.IsExtended(limit).Should().Be(expected);
    }

    [Theory]
    [InlineData(90, 90)]
    [InlineData(180, 180)]
    [InlineData(5000, 180)]
    public void ToSliderValue_ShowsALargerValueAsFullScale(int angle, int expected)
    {
        ServoAngleRange.ToSliderValue(angle).Should().Be(expected);
    }

    [Theory]
    [InlineData(5000, 180, 180)]
    [InlineData(5000, 360000, 5000)]
    [InlineData(90, 180, 90)]
    [InlineData(0, 180, 0)]
    public void ClampToLimit_ReducesButNeverRaises(int angle, int limit, int expected)
    {
        ServoAngleRange.ClampToLimit(angle, limit).Should().Be(expected);
    }

    [Theory]
    [InlineData("1000", 360000, true, 1000)]
    [InlineData("0", 360000, true, 1)]
    [InlineData("999999999", 360000, true, 360000)]
    [InlineData("99999999999999999999", 360000, true, 360000)]
    [InlineData("12", 180, true, 12)]
    [InlineData("500", 180, true, 180)]
    [InlineData("", 360000, false, 0)]
    [InlineData("abc", 360000, false, 0)]
    [InlineData("-5", 360000, false, 0)]
    [InlineData("1.5", 360000, false, 0)]
    [InlineData(null, 360000, false, 0)]
    public void TryParse_LimitsTheValue_AndIgnoresText(string? text, int limit, bool expectedResult, int expectedAngle)
    {
        ServoAngleRange.TryParse(text, limit, out var angle).Should().Be(expectedResult);
        angle.Should().Be(expectedAngle);
    }

    [Theory]
    [InlineData("720", 90, 360000, 720)]        // typed text is applied
    [InlineData("720", 90, 180, 180)]           // too large: limited
    [InlineData("0", 90, 360000, 1)]            // 0 is never stored
    [InlineData("", 90, 360000, 90)]            // empty: back to the stored value
    [InlineData("abc", 90, 360000, 90)]         // invalid: back to the stored value
    [InlineData("-3", 90, 360000, 90)]
    [InlineData(null, 90, 360000, 90)]          // nothing typed: nothing changes
    public void Commit_AppliesValidText_AndFallsBackToTheStoredValue(string? pending, int stored, int limit, int expected)
    {
        // the view models call this at Completed / Unfocused and at the start of Save, test, calibrate and leaving the page
        ServoAngleRange.Commit(pending, stored, limit).Should().Be(expected);
    }

    [Theory]
    [InlineData(0, "en-US", "0")]
    [InlineData(180, "en-US", "0.5")]
    [InlineData(180, "de-DE", "0,5")]
    [InlineData(4500, "en-US", "12.5")]
    [InlineData(360000, "en-US", "1000")]
    public void FormatTurns_UsesOneDecimalAndTheCulture(int angle, string culture, string expected)
    {
        ServoAngleRange.FormatTurns(angle, CultureInfo.GetCultureInfo(culture)).Should().Be(expected);
    }
}
