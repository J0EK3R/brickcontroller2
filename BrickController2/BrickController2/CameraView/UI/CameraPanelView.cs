// The camera panel itself: handle strip, camera chooser and the stacked camera pictures.
using System;
using System.Collections.Generic;
using System.Linq;
using BrickController2.CameraView.Settings;
using BrickController2.CameraView.Streaming;
using Microsoft.Maui;
using Microsoft.Maui.Controls;
using Microsoft.Maui.Graphics;

namespace BrickController2.CameraView.UI;

/// <summary>
/// The panel of one page. It consists of a 20 dp handle strip (tap opens / closes, drag resizes) and the body with a
/// row of camera chips and one tile per chosen camera. Only plain, non-focusable views are used (Grid, Label,
/// BoxView and the camera surface), so a game controller or keyboard can never move a focus into the panel.
/// The streams are not owned here: the view only tells the hub which cameras it wants while it is visible.
/// </summary>
public sealed class CameraPanelView : Grid
{
    private static readonly Color PanelColor = Color.FromRgb(16, 16, 16);
    private static readonly Color HandleColor = Color.FromRgb(38, 38, 38);
    private static readonly Color ChipOnColor = Color.FromRgb(30, 110, 200);
    private static readonly Color ChipOffColor = Color.FromRgb(70, 70, 70);

    private readonly CameraPanelServices _services;
    private readonly Func<int?> _creationId;
    private readonly Grid _handle;
    private readonly Label _handleGlyph;
    private readonly Grid _body;
    private readonly FlexLayout _chips;
    private readonly Label _hint;
    private readonly Grid _tiles;
    private readonly Dictionary<string, Tile> _tileById = [];
    private CameraLease? _lease;
    private PanelOrientation _orientation = PanelOrientation.Landscape;
    private PanelOrientation? _arranged;
    private double _pageWidth;
    private double _pageHeight;
    private double _bodyExtent;
    private bool _visible;
    private bool _loaded;
    private List<string> _tileOrder = [];
    private string? _enlargedId;
    private float _dragStart;
    private float _dragFraction;

    /// <summary>
    /// Creates the panel.
    /// </summary>
    /// <param name="services">Shared services.</param>
    /// <param name="creationId">Returns the creation the page shows (per-creation camera choice), null on other pages.</param>
    public CameraPanelView(CameraPanelServices services, Func<int?> creationId)
    {
        _services = services;
        _creationId = creationId;
        BackgroundColor = PanelColor;
        SafeAreaEdges = SafeAreaEdges.None;

        _handleGlyph = new Label
        {
            TextColor = Colors.White,
            FontSize = 14,
            HorizontalTextAlignment = TextAlignment.Center,
            VerticalTextAlignment = TextAlignment.Center,
            HorizontalOptions = LayoutOptions.Center,
            VerticalOptions = LayoutOptions.Center,
        };
        _handle = new Grid { BackgroundColor = HandleColor, Children = { _handleGlyph } };
        SemanticProperties.SetDescription(_handle, services.Translation.Translate("CameraPanel"));
        var tap = new TapGestureRecognizer();
        tap.Tapped += (_, _) => _services.Store.PanelOpen = !_services.Store.PanelOpen;
        var pan = new PanGestureRecognizer();
        pan.PanUpdated += OnHandlePan;
        _handle.GestureRecognizers.Add(tap);
        _handle.GestureRecognizers.Add(pan);

        _chips = new FlexLayout { Wrap = Microsoft.Maui.Layouts.FlexWrap.Wrap, Padding = new Thickness(4, 2) };
        _hint = new Label
        {
            TextColor = Colors.LightGray,
            Margin = new Thickness(12),
            HorizontalTextAlignment = TextAlignment.Center,
            VerticalOptions = LayoutOptions.Center,
            IsVisible = false,
        };
        _tiles = new Grid { BackgroundColor = Colors.Black };
        _body = new Grid
        {
            RowDefinitions = { new RowDefinition(GridLength.Auto), new RowDefinition(GridLength.Star) },
            Children = { _chips, _tiles, _hint },
            IsVisible = false,
        };
        Grid.SetRow((BindableObject)_tiles, 1);
        Grid.SetRow((BindableObject)_hint, 1);

        Children.Add(_handle);
        Children.Add(_body);
    }

    /// <summary>
    /// Raised while the grip is dragged with the body size (dp) the finger asks for.
    /// </summary>
    public event Action<double>? BodyRequested;

    /// <summary>
    /// The page this panel belongs to appeared (true) or disappeared (false).
    /// </summary>
    public void SetVisible(bool visible)
    {
        _visible = visible;
        Refresh();
    }

    /// <summary>
    /// The panel is part of a window (true) or was removed from it (false).
    /// </summary>
    public void SetLoaded(bool loaded)
    {
        _loaded = loaded;
        Refresh();
    }

    /// <summary>
    /// Sets the size of the panel's body and the page size (for the drag), and arranges handle and body for the side.
    /// </summary>
    public void SetGeometry(PanelOrientation orientation, double bodyExtent, double pageWidth, double pageHeight)
    {
        _pageWidth = pageWidth;
        _pageHeight = pageHeight;
        _bodyExtent = bodyExtent;
        _body.IsVisible = bodyExtent > 0;
        if (_arranged != orientation)
        {
            _arranged = orientation;
            _orientation = orientation;
            Arrange(orientation);
            RebuildTiles();
        }

        UpdateGlyph();
    }

    /// <summary>
    /// The body size was set; a closed panel gives up its pictures.
    /// </summary>
    public void BodyResized()
    {
        if (_bodyExtent <= 0)
        {
            _enlargedId = null;
            ClearTiles();
        }
    }

    /// <summary>
    /// Brings chips, tiles and the stream wish in line with the stored state (UI thread).
    /// </summary>
    public void Refresh()
    {
        var store = _services.Store;
        var open = store.Enabled && store.PanelOpen;
        // Disabled cameras are neither offered nor streamed; their ids stay in the stored selection.
        var cameras = store.EnabledCameras;
        var selection = CameraPanelSelection.Resolve(cameras, open ? store.GetSelection(_creationId()) : []);
        var chosen = selection.Chosen;
        var wanted = selection.Wanted;

        UpdateLease(open && _visible && _loaded ? wanted : []);
        if (open)
        {
            BuildChips(cameras, chosen);
            _hint.Text = _services.Translation.Translate(cameras.Count == 0 ? "CameraNoCameras" : "CameraSelectHint");
            _hint.IsVisible = wanted.Count == 0;
            UpdateTiles(_visible && _loaded ? wanted : []);
        }

        UpdateGlyph();
    }

    private void UpdateLease(IReadOnlyList<CameraEntry> wanted)
    {
        if (wanted.Count == 0)
        {
            _lease?.Dispose();
            _lease = null;
            return;
        }

        _lease ??= _services.Hub.CreateLease();
        _lease.SetWanted(wanted);
    }

    /// <summary>
    /// One chip per configured camera; tapping toggles its picture.
    /// </summary>
    private void BuildChips(IReadOnlyList<CameraEntry> cameras, IReadOnlyList<string> chosen)
    {
        _chips.Children.Clear();
        foreach (var camera in cameras)
        {
            var on = chosen.Contains(camera.Id);
            var chip = new Label
            {
                Text = camera.Name,
                TextColor = Colors.White,
                BackgroundColor = on ? ChipOnColor : ChipOffColor,
                FontSize = 12,
                Padding = new Thickness(8, 4),
                Margin = new Thickness(2),
                LineBreakMode = LineBreakMode.TailTruncation,
            };
            var id = camera.Id;
            var tap = new TapGestureRecognizer();
            tap.Tapped += (_, _) => ToggleCamera(id);
            chip.GestureRecognizers.Add(tap);
            _chips.Children.Add(chip);
        }
    }

    private void ToggleCamera(string id)
    {
        var store = _services.Store;
        var creation = _creationId();
        var current = store.GetSelection(creation).ToList();
        if (!current.Remove(id))
        {
            current.Add(id);
        }

        store.SetSelection(creation, current);
        if (creation is not null)
        {
            // The last choice also becomes the starting point of creations without a choice of their own.
            store.SetSelection(null, current);
        }
    }

    /// <summary>
    /// Adds tiles of newly chosen cameras, drops the others, and replaces a tile whose stream object changed.
    /// </summary>
    private void UpdateTiles(IReadOnlyList<CameraEntry> wanted)
    {
        var ids = wanted.Select(c => c.Id).ToHashSet();
        foreach (var gone in _tileById.Keys.Where(k => !ids.Contains(k)).ToList())
        {
            _tileById.Remove(gone, out var tile);
            tile!.Dispose();
        }

        foreach (var camera in wanted)
        {
            var player = _services.Hub.GetPlayer(camera.Id);
            if (player is null)
            {
                continue;
            }

            if (_tileById.TryGetValue(camera.Id, out var existing) && existing.Player == player)
            {
                existing.SetName(camera.Name);
                continue;
            }

            existing?.Dispose();
            _tileById[camera.Id] = CreateTile(camera, player);
        }

        if (_enlargedId is not null && !ids.Contains(_enlargedId))
        {
            _enlargedId = null;
        }

        LayOutTiles(wanted.Select(c => c.Id).Where(_tileById.ContainsKey).ToList());
    }

    private Tile CreateTile(CameraEntry camera, StreamPlayer player)
    {
        var texts = new CameraOverlayTexts(_services.Translation.Translate("CameraNoSignal"), _services.Translation.Translate("CameraConnecting"));
        var tile = new Tile(camera.Id, camera.Name, player, _services.Surfaces.Create(player, texts));
        var tap = new TapGestureRecognizer();
        tap.Tapped += (_, _) => ToggleEnlarged(camera.Id);
        tile.View.GestureRecognizers.Add(tap);
        return tile;
    }

    private void ToggleEnlarged(string id)
    {
        _enlargedId = _enlargedId == id ? null : id;
        LayOutTiles(_tileOrder.ToList());
    }

    /// <summary>
    /// Stacks the tiles along the panel (vertical in landscape, side by side in portrait); the enlarged one gets three shares.
    /// </summary>
    private void LayOutTiles(IReadOnlyList<string> order)
    {
        _tileOrder = order.ToList();
        _tiles.Children.Clear();
        _tiles.RowDefinitions.Clear();
        _tiles.ColumnDefinitions.Clear();
        var vertical = _orientation == PanelOrientation.Landscape;
        for (var i = 0; i < order.Count; i++)
        {
            var share = new GridLength(_enlargedId == order[i] ? 3 : 1, GridUnitType.Star);
            if (vertical)
            {
                _tiles.RowDefinitions.Add(new RowDefinition(share));
            }
            else
            {
                _tiles.ColumnDefinitions.Add(new ColumnDefinition(share));
            }

            var view = _tileById[order[i]].View;
            _tiles.Children.Add(view);
            Grid.SetRow((BindableObject)view, vertical ? i : 0);
            Grid.SetColumn((BindableObject)view, vertical ? 0 : i);
        }
    }

    private void RebuildTiles()
    {
        if (_tileById.Count > 0)
        {
            LayOutTiles(_tileOrder.Where(_tileById.ContainsKey).ToList());
        }
    }

    private void ClearTiles()
    {
        foreach (var tile in _tileById.Values)
        {
            tile.Dispose();
        }

        _tileById.Clear();
        _tileOrder = [];
        _tiles.Children.Clear();
    }

    /// <summary>
    /// Handle at the page side of the panel, body next to it.
    /// </summary>
    private void Arrange(PanelOrientation orientation)
    {
        RowDefinitions.Clear();
        ColumnDefinitions.Clear();
        if (orientation == PanelOrientation.Landscape)
        {
            ColumnDefinitions.Add(new ColumnDefinition(new GridLength(PanelLayoutCalculator.HandleDp)));
            ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
            Grid.SetRow((BindableObject)_handle, 0);
            Grid.SetColumn((BindableObject)_handle, 0);
            Grid.SetRow((BindableObject)_body, 0);
            Grid.SetColumn((BindableObject)_body, 1);
        }
        else
        {
            RowDefinitions.Add(new RowDefinition(GridLength.Star));
            RowDefinitions.Add(new RowDefinition(new GridLength(PanelLayoutCalculator.HandleDp)));
            Grid.SetRow((BindableObject)_body, 0);
            Grid.SetColumn((BindableObject)_body, 0);
            Grid.SetRow((BindableObject)_handle, 1);
            Grid.SetColumn((BindableObject)_handle, 0);
        }
    }

    private void UpdateGlyph()
    {
        var open = _services.Store.PanelOpen;
        // The arrow points where the panel goes when the handle is tapped.
        // U+FE0E asks for the plain text form; without it some phones draw the triangles as coloured emoji.
        _handleGlyph.Text = (_orientation == PanelOrientation.Landscape ? (open ? "\u25B6" : "\u25C0") : (open ? "\u25B2" : "\u25BC")) + "\uFE0E";
    }

    private void OnHandlePan(object? sender, PanUpdatedEventArgs e)
    {
        var store = _services.Store;
        if (!store.PanelOpen)
        {
            return;
        }

        var delta = _orientation == PanelOrientation.Landscape ? e.TotalX : e.TotalY;
        switch (e.StatusType)
        {
            case GestureStatus.Started:
                _dragStart = store.PanelSize;
                _dragFraction = _dragStart;
                break;
            case GestureStatus.Running:
                _dragFraction = PanelLayoutCalculator.FractionAfterDrag(_pageWidth, _pageHeight, _dragStart, delta);
                BodyRequested?.Invoke(PanelLayoutCalculator.Compute(_pageWidth, _pageHeight, true, _dragFraction).BodyExtent);
                break;
            case GestureStatus.Completed:
                store.PanelSize = _dragFraction;
                break;
        }
    }

    /// <summary>
    /// One camera picture with its name.
    /// </summary>
    private sealed class Tile : IDisposable
    {
        private readonly Label _name;

        public Tile(string id, string name, StreamPlayer player, View surface)
        {
            Id = id;
            Player = player;
            _name = new Label
            {
                Text = name,
                TextColor = Colors.White,
                BackgroundColor = Color.FromRgba(0, 0, 0, 140),
                FontSize = 11,
                Padding = new Thickness(4, 1),
                HorizontalOptions = LayoutOptions.Start,
                VerticalOptions = LayoutOptions.End,
                InputTransparent = true,
            };
            // The name is added after the picture so it is drawn above it. The tile clips its children: a native SurfaceView
            // clears the window pixels under it when it draws, and without the clip it cleared the whole page (everything
            // drawn before the picture stayed black on the test phone).
            View = new Grid { BackgroundColor = Colors.Black, IsClippedToBounds = true, Children = { surface, _name } };
        }

        public string Id { get; }

        public StreamPlayer Player { get; }

        public Grid View { get; }

        public void SetName(string name) => _name.Text = name;

        public void Dispose() => View.Children.Clear();
    }
}
