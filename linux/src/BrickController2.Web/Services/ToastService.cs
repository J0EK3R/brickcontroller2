// ToastService: short, self-closing messages shown in the corner of the page.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace BrickController2.Web.Services;

/// <summary>
/// One toast message.
/// </summary>
/// <param name="Id">Unique id (used as the render key).</param>
/// <param name="Text">The message.</param>
/// <param name="IsError">True for an error (red).</param>
public sealed record Toast(int Id, string Text, bool IsError);

/// <summary>
/// Per circuit list of toasts; the <c>ToastHost</c> component renders it. Toasts disappear after a few seconds.
/// </summary>
public sealed class ToastService
{
    private readonly object _gate = new();
    private readonly List<Toast> _items = [];
    private int _nextId;

    /// <summary>
    /// How long a toast stays.
    /// </summary>
    public TimeSpan Lifetime { get; set; } = TimeSpan.FromSeconds(4);

    /// <summary>
    /// Raised when the list changed (from any thread).
    /// </summary>
    public event Action? Changed;

    /// <summary>
    /// The toasts that are visible now.
    /// </summary>
    public IReadOnlyList<Toast> Items
    {
        get
        {
            lock (_gate)
            {
                return _items.ToArray();
            }
        }
    }

    /// <summary>
    /// Shows an information toast.
    /// </summary>
    /// <param name="text">The message.</param>
    public void Show(string text) => Add(text, false);

    /// <summary>
    /// Shows an error toast.
    /// </summary>
    /// <param name="text">The message.</param>
    public void ShowError(string text) => Add(text, true);

    private void Add(string text, bool isError)
    {
        Toast toast;
        lock (_gate)
        {
            toast = new Toast(++_nextId, text, isError);
            _items.Add(toast);
        }

        Changed?.Invoke();
        _ = RemoveLaterAsync(toast);
    }

    private async Task RemoveLaterAsync(Toast toast)
    {
        await Task.Delay(Lifetime);
        lock (_gate)
        {
            _items.Remove(toast);
        }

        Changed?.Invoke();
    }
}
