// Common base of the git storage rows on the settings page.
using System;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using BrickController2.GitStorage.Localization;
using BrickController2.GitStorage.Sync;
using BrickController2.UI.Commands;
using BrickController2.UI.Services.Settings;

namespace BrickController2.GitStorage.Settings;

/// <summary>
/// Base class of the git storage rows: one group of its own (header text = group id), ordering, a token that closes
/// open dialogs when the page goes away, and a refresh when the sync service reports a change.
/// </summary>
public abstract class GitSettingsItemBase : ISettingsItem
{
    private const int MaxButtonText = 9;

    private readonly GitSyncService _service;
    private CancellationTokenSource? _attachedTokenSource;

    /// <summary>
    /// Creates the row.
    /// </summary>
    /// <param name="service">The sync service (informs the row about changes).</param>
    /// <param name="texts">Module texts.</param>
    protected GitSettingsItemBase(GitSyncService service, GitStorageTexts texts)
    {
        _service = service;
        Texts = texts;
        Command = new SafeCommand(OnPressedAsync);
    }

    /// <inheritdoc />
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <inheritdoc />
    public abstract string TitleKey { get; }

    /// <inheritdoc />
    public abstract string Value { get; }

    /// <inheritdoc />
    public virtual string Status => string.Empty;

    /// <inheritdoc />
    public ICommand Command { get; }

    /// <inheritdoc />
    public string GroupId => Texts.GroupHeader;

    /// <summary>
    /// Whether the row is shown; the rows that need a configured repository override this.
    /// </summary>
    public virtual bool IsVisible => true;

    /// <summary>
    /// Whether the row sits in the collapsed "Advanced" sub-area of the group; the basic rows keep <c>false</c>.
    /// </summary>
    public virtual bool IsAdvanced => false;

    /// <inheritdoc />
    public abstract int Order { get; }

    /// <summary>
    /// Module texts.
    /// </summary>
    protected GitStorageTexts Texts { get; }

    /// <summary>
    /// Token cancelled when the page disappears; never cancelled while not attached.
    /// </summary>
    protected CancellationToken DisappearingToken => _attachedTokenSource?.Token ?? default;

    /// <inheritdoc />
    public virtual void Attach()
    {
        _attachedTokenSource?.Cancel();
        _attachedTokenSource = new CancellationTokenSource();
        _service.Changed += OnServiceChanged;
        RaiseChanged();
    }

    /// <inheritdoc />
    public virtual void Detach()
    {
        _service.Changed -= OnServiceChanged;
        _attachedTokenSource?.Cancel();
        _attachedTokenSource = null;
    }

    /// <summary>
    /// Runs the action of the row button and completes with it (the command itself only fires and forgets); used by the tests.
    /// </summary>
    internal Task PressAsync() => OnPressedAsync();

    /// <summary>
    /// Shortens a value for the settings button, which is only about nine characters wide on a phone: the tail is replaced
    /// by an ellipsis. The full text belongs into <see cref="Status"/>, which has the whole row width.
    /// </summary>
    /// <param name="text">The full value.</param>
    internal static string Shorten(string text) => text.Length <= MaxButtonText ? text : string.Concat(text.AsSpan(0, MaxButtonText - 1), "\u2026");

    /// <summary>
    /// Executed when the row button is pressed.
    /// </summary>
    protected abstract Task OnPressedAsync();

    /// <summary>
    /// Tells the UI that value and status text changed.
    /// </summary>
    protected void RaiseChanged()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Value)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Status)));
        // a repository was set or cleared: the rows that depend on it appear or disappear
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsVisible)));
    }

    // Runs a dialog flow; closing the page while a dialog is open is not an error.
    internal async Task RunSafeAsync(Func<Task> flow)
    {
        try
        {
            await flow();
        }
        catch (OperationCanceledException)
        {
            // page left or user cancelled
        }
    }

    private void OnServiceChanged(object? sender, EventArgs e) => RaiseChanged();
}
