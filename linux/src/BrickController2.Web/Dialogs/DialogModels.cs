// DialogModels: the state of the dialogs the web dialog server shows (one model class per dialog kind).
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.PlatformServices.InputDevice;
using BrickController2.UI.Services.Dialog;

namespace BrickController2.Web.Dialogs;

/// <summary>
/// Base of all dialog models: a title and a way to close the dialog without an answer ("cancel").
/// </summary>
public abstract class DialogModel
{
    /// <summary>
    /// Title shown in the dialog header.
    /// </summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>
    /// Raised when the model changed while it is shown (progress dialogs).
    /// </summary>
    public event Action? Changed;

    /// <summary>
    /// Closes the dialog with the cancel result (closing it by escape, backdrop, cancel button or a cancelled token).
    /// </summary>
    public abstract void Cancel();

    /// <summary>
    /// Tells the host to render again.
    /// </summary>
    protected void RaiseChanged() => Changed?.Invoke();
}

/// <summary>
/// A message with one button.
/// </summary>
public sealed class MessageDialogModel : DialogModel
{
    private readonly TaskCompletionSource _done = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// The message text.
    /// </summary>
    public string Message { get; set; } = string.Empty;

    /// <summary>
    /// Text of the only button.
    /// </summary>
    public string ButtonText { get; set; } = string.Empty;

    /// <summary>
    /// Completes when the dialog was closed.
    /// </summary>
    public Task Completion => _done.Task;

    /// <inheritdoc />
    public override void Cancel() => _done.TrySetResult();
}

/// <summary>
/// A yes / no question.
/// </summary>
public sealed class QuestionDialogModel : DialogModel
{
    private readonly TaskCompletionSource<bool> _done = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// The question.
    /// </summary>
    public string Message { get; set; } = string.Empty;

    /// <summary>
    /// Text of the confirming button.
    /// </summary>
    public string PositiveText { get; set; } = string.Empty;

    /// <summary>
    /// Text of the declining button.
    /// </summary>
    public string NegativeText { get; set; } = string.Empty;

    /// <summary>
    /// Completes with the answer; a cancelled dialog answers "no".
    /// </summary>
    public Task<bool> Completion => _done.Task;

    /// <summary>
    /// Answers the question.
    /// </summary>
    /// <param name="yes">True for the positive button.</param>
    public void Answer(bool yes) => _done.TrySetResult(yes);

    /// <inheritdoc />
    public override void Cancel() => Answer(false);
}

/// <summary>
/// A text input with validation.
/// </summary>
public sealed class InputDialogModel : DialogModel
{
    private readonly TaskCompletionSource<InputDialogResult> _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private string _value = string.Empty;

    /// <summary>
    /// The text in the input field.
    /// </summary>
    public string Value
    {
        get => _value;
        set => _value = value ?? string.Empty;
    }

    /// <summary>
    /// Placeholder text of the field.
    /// </summary>
    public string Placeholder { get; set; } = string.Empty;

    /// <summary>
    /// Text of the confirming button.
    /// </summary>
    public string PositiveText { get; set; } = string.Empty;

    /// <summary>
    /// Text of the cancel button.
    /// </summary>
    public string NegativeText { get; set; } = string.Empty;

    /// <summary>
    /// Keyboard hint (numeric keypad on phones).
    /// </summary>
    public KeyboardType Keyboard { get; set; }

    /// <summary>
    /// Decides whether the current text may be confirmed.
    /// </summary>
    public Predicate<string> IsAcceptable { get; set; } = _ => true;

    /// <summary>
    /// True when the OK button is enabled.
    /// </summary>
    public bool IsValid => IsAcceptable(Value);

    /// <summary>
    /// Completes with the entered text or the cancel result.
    /// </summary>
    public Task<InputDialogResult> Completion => _done.Task;

    /// <summary>
    /// Confirms the text (ignored while it is not acceptable).
    /// </summary>
    public void Submit()
    {
        if (IsValid)
        {
            _done.TrySetResult(new InputDialogResult(true, Value));
        }
    }

    /// <inheritdoc />
    public override void Cancel() => _done.TrySetResult(new InputDialogResult(false, string.Empty));
}

/// <summary>
/// A list of entries to pick one from.
/// </summary>
public sealed class SelectionDialogModel : DialogModel
{
    private readonly TaskCompletionSource<int> _done = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Display texts of the entries (their <c>ToString()</c>).
    /// </summary>
    public IReadOnlyList<string> Labels { get; set; } = [];

    /// <summary>
    /// Text of the cancel button.
    /// </summary>
    public string CancelText { get; set; } = string.Empty;

    /// <summary>
    /// Completes with the picked index, or -1 when cancelled.
    /// </summary>
    public Task<int> Completion => _done.Task;

    /// <summary>
    /// Picks an entry.
    /// </summary>
    /// <param name="index">Index of the entry.</param>
    public void Select(int index) => _done.TrySetResult(index);

    /// <inheritdoc />
    public override void Cancel() => Select(-1);
}

/// <summary>
/// A running operation with a progress bar and an optional cancel button.
/// </summary>
public sealed class ProgressDialogModel : DialogModel, IProgressDialog
{
    private readonly CancellationTokenSource _cancelSource = new();
    private string _message = string.Empty;
    private int _percent;

    /// <summary>
    /// Token cancelled when the user cancels the dialog; the action must watch it.
    /// </summary>
    public CancellationToken CancelToken => _cancelSource.Token;

    /// <summary>
    /// True for a percent bar, false for a spinner.
    /// </summary>
    public bool IsDeterministic { get; set; }

    /// <summary>
    /// Text of the cancel button; null hides it.
    /// </summary>
    public string? CancelText { get; set; }

    /// <summary>
    /// The message below the title.
    /// </summary>
    public string Message
    {
        get => _message;
        set
        {
            _message = value;
            RaiseChanged();
        }
    }

    /// <summary>
    /// Progress 0..100.
    /// </summary>
    public int Percent
    {
        get => _percent;
        set
        {
            _percent = Math.Clamp(value, 0, 100);
            RaiseChanged();
        }
    }

    /// <inheritdoc />
    string IProgressDialog.Title
    {
        set
        {
            Title = value;
            RaiseChanged();
        }
    }

    /// <inheritdoc />
    public override void Cancel() => _cancelSource.Cancel();
}

/// <summary>
/// Waits for a button or axis event of any input device.
/// </summary>
public sealed class GameControllerEventDialogModel : DialogModel
{
    private readonly TaskCompletionSource<GameControllerEventDialogResult> _done = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// The instruction text.
    /// </summary>
    public string Message { get; set; } = string.Empty;

    /// <summary>
    /// Text of the cancel button.
    /// </summary>
    public string CancelText { get; set; } = string.Empty;

    /// <summary>
    /// Completes with the first matching event or the cancel result.
    /// </summary>
    public Task<GameControllerEventDialogResult> Completion => _done.Task;

    /// <summary>
    /// Completes the dialog with an event.
    /// </summary>
    /// <param name="controllerId">Id of the input device.</param>
    /// <param name="type">Kind of event.</param>
    /// <param name="code">Event code.</param>
    public void Complete(string controllerId, InputDeviceEventType type, string code)
        => _done.TrySetResult(new GameControllerEventDialogResult(true, controllerId, type, code));

    /// <inheritdoc />
    public override void Cancel() => _done.TrySetResult(new GameControllerEventDialogResult(false, InputDeviceEventType.Axis, string.Empty));
}

/// <summary>
/// A QR code with a warning and a close button. Holds the drawn code (SVG), never the text the code encodes.
/// </summary>
public sealed class QrDialogModel : DialogModel
{
    private readonly TaskCompletionSource _done = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// The warning above the code.
    /// </summary>
    public string Warning { get; set; } = string.Empty;

    /// <summary>
    /// Readable address(es) below the code, one per line.
    /// </summary>
    public string Caption { get; set; } = string.Empty;

    /// <summary>
    /// The code as SVG markup (shapes only, produced by the extension's renderer).
    /// </summary>
    public string Svg { get; set; } = string.Empty;

    /// <summary>
    /// Text of the close button.
    /// </summary>
    public string CloseText { get; set; } = string.Empty;

    /// <summary>
    /// Completes when the dialog was closed.
    /// </summary>
    public Task Completion => _done.Task;

    /// <inheritdoc />
    public override void Cancel() => _done.TrySetResult();
}
