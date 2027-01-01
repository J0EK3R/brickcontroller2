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

/// <summary>
/// The write-back of a native slider: it rounds and caps the value it is given and reports it back at once
/// through the two-way binding. The fake below does exactly that and uses the same guard as the view models.
/// </summary>
public class ServoAngleSliderEchoTests
{
    /// <summary>
    /// Model plus slider, wired like the view model: the setter of the slider property ignores an echo, the model
    /// is assigned before the slider is notified.
    /// </summary>
    private sealed class FakeBinding
    {
        public FakeBinding(int stored) => Model = stored;

        public int Model { get; private set; }

        /// <summary>
        /// Setter of the slider property of the view model.
        /// </summary>
        private void SliderWrites(int value)
        {
            if (!ServoAngleRange.IsSliderEcho(Model, value))
            {
                Model = value;
                Notify();
            }
        }

        /// <summary>
        /// The view model raised PropertyChanged: the slider takes the value capped to its maximum, rounds it to its
        /// step and reports that value back at once.
        /// </summary>
        public void Notify()
        {
            var shown = (int)(System.Math.Round(ServoAngleRange.ToSliderValue(Model) / 5.0) * 5);
            SliderWrites(shown);
        }

        /// <summary>
        /// The user commits a typed value in the number field.
        /// </summary>
        public void Type(int value)
        {
            Model = value;
            Notify();
        }

        /// <summary>
        /// The user moves the slider (the slider rounds to its step first).
        /// </summary>
        public void UserMoves(int value) => SliderWrites((int)(System.Math.Round(value / 5.0) * 5));
    }

    [Theory]
    [InlineData(3600)]
    [InlineData(360000)]
    [InlineData(93)]
    [InlineData(180)]
    [InlineData(90)]
    public void OpeningThePage_KeepsTheStoredValue(int stored)
    {
        var binding = new FakeBinding(stored);

        binding.Notify();

        binding.Model.Should().Be(stored);
    }

    [Theory]
    [InlineData(3600)]
    [InlineData(360000)]
    [InlineData(93)]
    [InlineData(180)]
    public void TypingAValue_KeepsTheTypedValue(int typed)
    {
        var binding = new FakeBinding(90);

        binding.Type(typed);

        binding.Model.Should().Be(typed);
    }

    [Fact]
    public void ARealMove_FromALargeValue_IsApplied()
    {
        var binding = new FakeBinding(3600);
        binding.Notify();

        binding.UserMoves(90);

        binding.Model.Should().Be(90);
    }

    [Fact]
    public void ARealMove_FromATypedValue_IsApplied()
    {
        var binding = new FakeBinding(93);

        binding.UserMoves(100);

        binding.Model.Should().Be(100);
    }

    [Fact]
    public void AMove_ToTheFullScale_FromALargeValue_ChangesNothing()
    {
        // the slider already shows 180, so the user can not move it there; a typed value is needed
        var binding = new FakeBinding(3600);

        binding.UserMoves(180);

        binding.Model.Should().Be(3600);
    }
}
