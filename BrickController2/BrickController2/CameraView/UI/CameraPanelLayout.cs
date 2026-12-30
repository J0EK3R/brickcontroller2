// The grid that holds a page's content and its camera panel, and moves the content aside.
using System;
using System.Collections.Generic;
using System.Linq;
using BrickController2.CameraView.Settings;
using Microsoft.Maui;
using Microsoft.Maui.Controls;
using Microsoft.Maui.Graphics;

namespace BrickController2.CameraView.UI;

/// <summary>
/// Page content plus panel. Landscape: content left, panel right. Portrait: panel on top, content below.
/// The panel never overlaps the content, so nothing of the page is hidden and the page's dialogs (inside the content)
/// keep covering the content only.
/// </summary>
public sealed class CameraPanelLayout : Grid
{
    private readonly CameraPanelServices _services;
    private readonly ContentPage _page;
    private readonly CameraPanelView _panel;
    private View? _content;
    private double _bodyExtent;
    private bool _bodyKnown;
    private PanelOrientation? _orientation;
    private bool _loaded;

    /// <summary>
    /// Creates the layout and its panel; the page content is added with <see cref="SetContent"/>.
    /// </summary>
    /// <param name="services">Shared services.</param>
    /// <param name="page">The page that owns this layout (its appearing / disappearing drive the streams).</param>
    /// <param name="creationId">Returns the id of the creation the page shows, null on other pages.</param>
    public CameraPanelLayout(CameraPanelServices services, ContentPage page, Func<int?> creationId)
    {
        _services = services;
        _page = page;
        // The page sits inside the safe area already; the layout must not inset a second time.
        SafeAreaEdges = SafeAreaEdges.None;
        _panel = new CameraPanelView(services, creationId);
        _panel.BodyRequested += OnBodyRequested;
        Add(_panel);
        SizeChanged += (_, _) => OnSizeChanged();
        Loaded += (_, _) => OnLoaded();
        Unloaded += (_, _) => OnUnloaded();
        page.Appearing += (_, _) => _panel.SetVisible(true);
        page.Disappearing += (_, _) => _panel.SetVisible(false);
    }

    /// <summary>
    /// Puts the page's original content into the layout.
    /// </summary>
    public void SetContent(View content)
    {
        _content = content;
        Children.Insert(0, content);
    }

    /// <summary>
    /// The page changed size (rotation, window resize): the open panel keeps its share of the new size.
    /// </summary>
    private void OnSizeChanged()
    {
        _bodyExtent = TargetBodyExtent();
        _bodyKnown = Width > 0;
        ApplyLayout();
    }

    private void OnLoaded()
    {
        _loaded = true;
        // On screen means foreground (see CameraStreamHub.Wake).
        _services.Hub.Wake();
        _services.Store.Changed += OnStoreChanged;
        _panel.SetLoaded(true);
        OnStoreChanged(this, EventArgs.Empty);
    }

    private void OnUnloaded()
    {
        _loaded = false;
        _services.Store.Changed -= OnStoreChanged;
        _panel.SetLoaded(false);
    }

    /// <summary>
    /// The state changed (possibly from another page): refresh the panel and slide to the new size.
    /// </summary>
    private void OnStoreChanged(object? sender, EventArgs e)
    {
        if (!_loaded)
        {
            return;
        }

        Dispatcher.Dispatch(() =>
        {
            _panel.Refresh();
            ResizeTo(TargetBodyExtent());
        });
    }

    /// <summary>
    /// The panel's own drag changes the body size directly.
    /// </summary>
    private void OnBodyRequested(double extent)
    {
        _bodyExtent = extent;
        ApplyLayout();
    }

    private double TargetBodyExtent()
    {
        var store = _services.Store;
        return store.Enabled && store.PanelOpen ? PanelLayoutCalculator.Compute(Width, Height, true, store.PanelSize).BodyExtent : 0;
    }

    /// <summary>
    /// Jumps to a new body size; a closed panel gives up its pictures.
    /// </summary>
    private void ResizeTo(double target)
    {
        _bodyExtent = target;
        _bodyKnown = Width > 0;
        ApplyLayout();
        _panel.BodyResized();
    }

    /// <summary>
    /// Places content and panel for the current page size and body size.
    /// </summary>
    private void ApplyLayout()
    {
        if (Width <= 0 || Height <= 0 || _content is null)
        {
            return;
        }

        if (!_bodyKnown)
        {
            _bodyExtent = TargetBodyExtent();
            _bodyKnown = true;
        }

        var enabled = _services.Store.Enabled;
        var orientation = PanelLayoutCalculator.OrientationOf(Width, Height);
        if (_orientation != orientation)
        {
            _orientation = orientation;
            ArrangeFor(orientation);
        }

        _panel.IsVisible = enabled;
        var total = PanelLayoutCalculator.HandleDp + _bodyExtent;
        if (orientation == PanelOrientation.Landscape)
        {
            _panel.WidthRequest = total;
            _panel.HeightRequest = -1;
        }
        else
        {
            _panel.HeightRequest = total;
            _panel.WidthRequest = -1;
        }

        _panel.SetGeometry(orientation, _bodyExtent, Width, Height);
    }

    private void ArrangeFor(PanelOrientation orientation)
    {
        RowDefinitions.Clear();
        ColumnDefinitions.Clear();
        if (orientation == PanelOrientation.Landscape)
        {
            ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
            ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
            SetPosition(_content!, 0, 0);
            SetPosition(_panel, 0, 1);
        }
        else
        {
            RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            RowDefinitions.Add(new RowDefinition(GridLength.Star));
            SetPosition(_panel, 0, 0);
            SetPosition(_content!, 1, 0);
        }
    }

    private static void SetPosition(View view, int row, int column)
    {
        Grid.SetRow((BindableObject)view, row);
        Grid.SetColumn((BindableObject)view, column);
    }
}
