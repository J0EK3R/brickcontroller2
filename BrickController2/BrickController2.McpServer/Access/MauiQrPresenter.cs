// MAUI presenter of the QR code: a white modal page, black modules, no view model, no payload in any property.
using System;
using System.Threading;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Maui;
using Microsoft.Maui.Controls;
using Microsoft.Maui.Graphics;

namespace BrickController2.McpServer.Access;

/// <summary>
/// Shows the code on a code-built modal page. The page is white in light and dark mode (a scanner needs dark modules on
/// a light background) and has no binding context: the UI state tools of the MCP server cannot see anything on it.
/// All decisions are made by tested classes, this one only draws.
/// </summary>
public sealed class MauiQrPresenter : IMcpQrPresenter
{
    private readonly Action<Action> _dispatch;

    /// <summary>
    /// Creates the presenter.
    /// </summary>
    /// <param name="dispatch">Runs an action on the UI thread.</param>
    public MauiQrPresenter(Action<Action> dispatch)
    {
        _dispatch = dispatch;
    }

    /// <inheritdoc />
    public bool CoversSettingsPage => true;

    /// <inheritdoc />
    public Task ShowAsync(McpQrContent content, CancellationToken token)
    {
        var closed = new TaskCompletionSource();
        _dispatch(() => _ = PushAsync(content, token, closed));
        return closed.Task;
    }

    /// <summary>
    /// Pushes the page on the UI thread and completes <paramref name="closed"/> when the page was really popped. <c>Disappearing</c>
    /// is not used for that: it also fires when the app only goes to the background, while the page (and the code) stays on screen.
    /// </summary>
    private static async Task PushAsync(McpQrContent content, CancellationToken token, TaskCompletionSource closed)
    {
        try
        {
            var window = Application.Current!.Windows[0];
            var navigation = window.Page!.Navigation;
            var pushed = false;
            var popping = false;
            var page = BuildPage(content, () => navigation.PopModalAsync());

            // The modal stack decides: this fires for our own pop, the user's close button and the system back button.
            void OnModalPopped(object? sender, ModalPoppedEventArgs e)
            {
                if (ReferenceEquals(e.Modal, page))
                {
                    window.ModalPopped -= OnModalPopped;
                    closed.TrySetResult();
                }
            }

            window.ModalPopped += OnModalPopped;

            // Pops the page once (UI thread only); a no-op before the push finished, after it was closed or while a pop runs.
            async Task PopOnceAsync()
            {
                if (pushed && !popping && navigation.ModalStack.Contains(page))
                {
                    popping = true;
                    await navigation.PopModalAsync();
                }
            }

            // Back from the background after the time is over (or the code was cancelled meanwhile): close it now.
            void OnResumed(object? sender, EventArgs e)
            {
                if (token.IsCancellationRequested)
                {
                    _ = PopOnceAsync();
                }
            }

            window.Resumed += OnResumed;

            // The token closes the page from any thread; the pop itself must run on the UI thread.
            using var registration = token.Register(() => Application.Current?.Dispatcher.Dispatch(async () => await PopOnceAsync()));

            try
            {
                await navigation.PushModalAsync(page);
                pushed = true;
                if (token.IsCancellationRequested)
                {
                    // Cancelled while the page was still being pushed: the registration ran too early.
                    await PopOnceAsync();
                }

                await closed.Task;
            }
            finally
            {
                window.ModalPopped -= OnModalPopped;
                window.Resumed -= OnResumed;
            }
        }
        catch (Exception ex)
        {
            closed.TrySetException(ex);
        }
    }

    /// <summary>
    /// Builds the page: title, warning, code, caption, close button.
    /// </summary>
    private static ContentPage BuildPage(McpQrContent content, Func<Task> close)
    {
        var drawable = new QrDrawable(content.Matrix);
        var code = new GraphicsView { Drawable = drawable, HorizontalOptions = LayoutOptions.Center, VerticalOptions = LayoutOptions.Center };
        AutomationProperties.SetName(code, "QR code of the MCP access"); // generic: nothing about the content

        var button = new Button { Text = content.CloseText };
        button.Clicked += async (_, _) => await close();

        var grid = new Grid
        {
            Padding = 16,
            RowSpacing = 8,
            RowDefinitions =
            {
                new RowDefinition(GridLength.Auto),
                new RowDefinition(GridLength.Auto),
                new RowDefinition(GridLength.Star),
                new RowDefinition(GridLength.Auto),
                new RowDefinition(GridLength.Auto),
            },
        };
        grid.Add(new Label { Text = content.Title, FontSize = 22, TextColor = Colors.Black }, 0, 0);
        grid.Add(new Label { Text = content.Warning, TextColor = Colors.DarkRed }, 0, 1);
        grid.Add(code, 0, 2);
        grid.Add(new Label { Text = content.Caption, TextColor = Colors.Black, HorizontalTextAlignment = TextAlignment.Center }, 0, 3);
        grid.Add(button, 0, 4);

        var page = new ContentPage { BackgroundColor = Colors.White, Content = grid };
        // Square code, 90 % of the short side of the free area (the rows around it need about 40 % of the height).
        page.SizeChanged += (_, _) =>
        {
            var side = Math.Max(0, Math.Min(page.Width * 0.9, page.Height * 0.55));
            code.WidthRequest = side;
            code.HeightRequest = side;
        };
        return page;
    }

    /// <summary>
    /// Draws the matrix with an integer module size (sharp edges, no antialiasing) centered on a white square.
    /// </summary>
    private sealed class QrDrawable : IDrawable
    {
        private readonly bool[,] _matrix;

        public QrDrawable(bool[,] matrix)
        {
            _matrix = matrix;
        }

        /// <inheritdoc />
        public void Draw(ICanvas canvas, RectF dirtyRect)
        {
            var count = _matrix.GetLength(0);
            var module = Math.Max(1, (int)Math.Floor(Math.Min(dirtyRect.Width, dirtyRect.Height) / count));
            var left = (dirtyRect.Width - (module * count)) / 2;
            var top = (dirtyRect.Height - (module * count)) / 2;

            canvas.Antialias = false;
            canvas.FillColor = Colors.White;
            canvas.FillRectangle(dirtyRect);
            canvas.FillColor = Colors.Black;
            for (var y = 0; y < count; y++)
            {
                for (var x = 0; x < count; x++)
                {
                    if (_matrix[x, y])
                    {
                        canvas.FillRectangle(left + (x * module), top + (y * module), module, module);
                    }
                }
            }
        }
    }
}
