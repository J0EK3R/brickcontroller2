// Pure geometry of the camera panel: orientation, sizes and what a drag of the grip changes.
using System;

namespace BrickController2.CameraView.UI;

/// <summary>
/// Where the panel sits.
/// </summary>
public enum PanelOrientation
{
    /// <summary>
    /// Page wider than high: the panel is on the right, the content moves left.
    /// </summary>
    Landscape,

    /// <summary>
    /// Page higher than wide: the panel is at the top, the content moves down.
    /// </summary>
    Portrait,
}

/// <summary>
/// Sizes of the panel for one page size, in device independent units.
/// </summary>
/// <param name="Orientation">Side of the panel.</param>
/// <param name="HandleExtent">Thickness of the handle strip (always visible).</param>
/// <param name="BodyExtent">Size of the picture area along the panel's main axis: width in landscape, height in portrait; 0 when closed.</param>
public readonly record struct PanelLayout(PanelOrientation Orientation, double HandleExtent, double BodyExtent)
{
    /// <summary>
    /// What the panel takes from the page along its main axis (handle plus body).
    /// </summary>
    public double TotalExtent => HandleExtent + BodyExtent;
}

/// <summary>
/// Computes <see cref="PanelLayout"/> and resize results; no UI types, so it is unit tested.
/// </summary>
public static class PanelLayoutCalculator
{
    /// <summary>
    /// Thickness of the handle strip: wide enough to hit with a thumb, far narrower than the system gesture zone logic needs
    /// because the strip is tap only.
    /// </summary>
    public const double HandleDp = 20;

    /// <summary>
    /// Smallest share of the page the open panel may take.
    /// </summary>
    public const float MinFraction = 0.2f;

    private const float MaxFractionLandscape = 0.6f;
    private const float MaxFractionPortrait = 0.5f;

    /// <summary>
    /// Landscape when the page is wider than high.
    /// </summary>
    public static PanelOrientation OrientationOf(double width, double height) =>
        width > height ? PanelOrientation.Landscape : PanelOrientation.Portrait;

    /// <summary>
    /// Layout of the panel on a page of the given size.
    /// </summary>
    /// <param name="width">Page width.</param>
    /// <param name="height">Page height.</param>
    /// <param name="open">True when the panel is pulled out.</param>
    /// <param name="fraction">Share of the page for the open panel (clamped).</param>
    public static PanelLayout Compute(double width, double height, bool open, float fraction)
    {
        var orientation = OrientationOf(width, height);
        var body = open ? Math.Round(Clamp(fraction, orientation) * Main(width, height, orientation)) : 0;
        return new PanelLayout(orientation, HandleDp, body);
    }

    /// <summary>
    /// The new size share after the grip was dragged.
    /// </summary>
    /// <param name="width">Page width.</param>
    /// <param name="height">Page height.</param>
    /// <param name="startFraction">Share when the drag began.</param>
    /// <param name="delta">Finger movement since the drag began along the main axis (x in landscape, y in portrait), positive = right / down.</param>
    public static float FractionAfterDrag(double width, double height, float startFraction, double delta)
    {
        var orientation = OrientationOf(width, height);
        // Landscape: the panel is at the right, pulling the grip to the left makes it bigger.
        // Portrait: the panel is at the top, pulling the grip down makes it bigger.
        var growth = orientation == PanelOrientation.Landscape ? -delta : delta;
        var main = Main(width, height, orientation);
        return Clamp((float)(startFraction + (growth / main)), orientation);
    }

    private static double Main(double width, double height, PanelOrientation orientation) =>
        Math.Max(1, orientation == PanelOrientation.Landscape ? width : height);

    private static float Clamp(float fraction, PanelOrientation orientation) =>
        Math.Clamp(fraction, MinFraction, orientation == PanelOrientation.Landscape ? MaxFractionLandscape : MaxFractionPortrait);
}
