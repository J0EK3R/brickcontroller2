// Tests of the panel geometry.
using BrickController2.CameraView.UI;
using Xunit;

namespace BrickController2.Tests.CameraView;

/// <summary>
/// Tests for <see cref="PanelLayoutCalculator"/>.
/// </summary>
public class PanelLayoutCalculatorTests
{
    /// <summary>
    /// Wider than high is landscape, everything else portrait (a square page too).
    /// </summary>
    [Theory]
    [InlineData(800, 400, PanelOrientation.Landscape)]
    [InlineData(400, 800, PanelOrientation.Portrait)]
    [InlineData(500, 500, PanelOrientation.Portrait)]
    public void Orientation_FollowsPageShape(double w, double h, PanelOrientation expected) =>
        Assert.Equal(expected, PanelLayoutCalculator.OrientationOf(w, h));

    /// <summary>
    /// A closed panel takes only the handle strip.
    /// </summary>
    [Fact]
    public void Closed_TakesOnlyTheHandle()
    {
        var layout = PanelLayoutCalculator.Compute(800, 400, false, 0.4f);

        Assert.Equal(0, layout.BodyExtent);
        Assert.Equal(20, layout.TotalExtent);
    }

    /// <summary>
    /// An open panel takes its share of the width (landscape) or of the height (portrait) plus the handle.
    /// </summary>
    [Fact]
    public void Open_TakesShareOfTheMainAxis()
    {
        var landscape = PanelLayoutCalculator.Compute(800, 400, true, 0.4f);
        var portrait = PanelLayoutCalculator.Compute(400, 800, true, 0.4f);

        Assert.Equal(320, landscape.BodyExtent);
        Assert.Equal(340, landscape.TotalExtent);
        Assert.Equal(320, portrait.BodyExtent);
        Assert.Equal(PanelOrientation.Portrait, portrait.Orientation);
    }

    /// <summary>
    /// Sizes are limited: at least 20 %, at most 60 % (landscape) / 50 % (portrait).
    /// </summary>
    [Fact]
    public void Open_ClampsTheShare()
    {
        Assert.Equal(160, PanelLayoutCalculator.Compute(800, 400, true, 0.01f).BodyExtent);
        Assert.Equal(480, PanelLayoutCalculator.Compute(800, 400, true, 0.9f).BodyExtent);
        Assert.Equal(400, PanelLayoutCalculator.Compute(400, 800, true, 0.9f).BodyExtent);
    }

    /// <summary>
    /// Landscape: dragging the grip to the left grows the panel, to the right shrinks it.
    /// </summary>
    [Fact]
    public void Drag_Landscape_LeftGrows()
    {
        Assert.Equal(0.5f, PanelLayoutCalculator.FractionAfterDrag(800, 400, 0.4f, -80), 3);
        Assert.Equal(0.3f, PanelLayoutCalculator.FractionAfterDrag(800, 400, 0.4f, 80), 3);
    }

    /// <summary>
    /// Portrait: dragging the grip down grows the panel.
    /// </summary>
    [Fact]
    public void Drag_Portrait_DownGrows()
    {
        Assert.Equal(0.45f, PanelLayoutCalculator.FractionAfterDrag(400, 800, 0.4f, 40), 3);
        Assert.Equal(0.35f, PanelLayoutCalculator.FractionAfterDrag(400, 800, 0.4f, -40), 3);
    }

    /// <summary>
    /// A long drag stops at the limits.
    /// </summary>
    [Fact]
    public void Drag_IsClamped()
    {
        Assert.Equal(0.6f, PanelLayoutCalculator.FractionAfterDrag(800, 400, 0.4f, -5000));
        Assert.Equal(0.2f, PanelLayoutCalculator.FractionAfterDrag(800, 400, 0.4f, 5000));
        Assert.Equal(0.5f, PanelLayoutCalculator.FractionAfterDrag(400, 800, 0.4f, 5000));
    }

    /// <summary>
    /// A page of size zero (before the first layout) does not divide by zero.
    /// </summary>
    [Fact]
    public void ZeroSizedPage_IsHandled()
    {
        var layout = PanelLayoutCalculator.Compute(0, 0, true, 0.4f);

        Assert.True(layout.BodyExtent >= 0);
        Assert.False(float.IsNaN(PanelLayoutCalculator.FractionAfterDrag(0, 0, 0.4f, 10)));
    }
}
