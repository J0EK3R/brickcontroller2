// WebDialogServer: the IDialogServer behind the core DialogService; shows one dialog at a time in the browser.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.Linux.Extensions;
using BrickController2.PlatformServices.InputDevice;
using BrickController2.PlatformServices.InputDeviceService;
using BrickController2.UI.Services.Dialog;

namespace BrickController2.Web.Dialogs;

/// <summary>
/// Implements the dialog contract of the core for the browser. The core <c>DialogService</c> forwards to the registered
/// server; the <c>DialogHost</c> component of the layout registers an instance of this class and renders
/// <see cref="Current"/>. Dialogs are shown one at a time (later requests wait in line) and every dialog ends when its
/// cancellation token fires, so a page that disappears closes its dialogs.
/// </summary>
public sealed class WebDialogServer : IDialogServer
{
    private readonly SemaphoreSlim _oneAtATime = new(1, 1);

    /// <summary>
    /// The dialog that is shown right now, or null.
    /// </summary>
    public DialogModel? Current { get; private set; }

    /// <summary>
    /// Raised when <see cref="Current"/> changed.
    /// </summary>
    public event Action? Changed;

    /// <inheritdoc />
    public bool IsDialogOpen => Current is not null;

    /// <inheritdoc />
    public IInputDeviceEventService? InputDeviceEventService { get; set; }

    /// <inheritdoc />
    public async Task ShowMessageBoxAsync(string title, string message, string buttonText, CancellationToken token)
    {
        var model = new MessageDialogModel { Title = title, Message = message, ButtonText = buttonText };
        await RunAsync(model, model.Completion.ContinueWith(_ => 0, TaskScheduler.Default), token);
    }

    /// <inheritdoc />
    public Task<bool> ShowQuestionDialogAsync(string title, string message, string positiveButtonText, string negativeButtonText, CancellationToken token)
    {
        var model = new QuestionDialogModel { Title = title, Message = message, PositiveText = positiveButtonText, NegativeText = negativeButtonText };
        return RunAsync(model, model.Completion, token);
    }

    /// <inheritdoc />
    public Task<InputDialogResult> ShowInputDialogAsync(string initialValue, string placeHolder, string positiveButtonText, string negativeButtonText, KeyboardType keyboardType, Predicate<string> valuePredicate, CancellationToken token)
    {
        var model = new InputDialogModel
        {
            Value = initialValue,
            Placeholder = placeHolder,
            PositiveText = positiveButtonText,
            NegativeText = negativeButtonText,
            Keyboard = keyboardType,
            IsAcceptable = valuePredicate,
        };
        return RunAsync(model, model.Completion, token);
    }

    /// <inheritdoc />
    public async Task<SelectionDialogResult<T>> ShowSelectionDialogAsync<T>(IEnumerable<T> items, string title, string cancelButtonText, CancellationToken token) where T : notnull
    {
        var list = items.ToList();
        var model = new SelectionDialogModel { Title = title, CancelText = cancelButtonText, Labels = list.Select(i => i.ToString() ?? string.Empty).ToList() };
        var index = await RunAsync(model, model.Completion, token);
        return index >= 0 && index < list.Count ? new SelectionDialogResult<T>(true, list[index]) : new SelectionDialogResult<T>(false, default!);
    }

    /// <inheritdoc />
    public async Task<ProgressDialogResult> ShowProgressDialogAsync(bool isDeterministic, Func<IProgressDialog, CancellationToken, Task> action, string title, string? message = null, string? cancelButtonText = null, CancellationToken token = default)
    {
        var model = new ProgressDialogModel { Title = title, Message = message ?? string.Empty, IsDeterministic = isDeterministic, CancelText = cancelButtonText };
        // the dialog is "done" when the action ends; cancelling (button or token) only fires the token the action watches
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, model.CancelToken);
        var work = Task.Run(() => action(model, linked.Token), CancellationToken.None);
        await RunAsync(model, work.ContinueWith(_ => 0, TaskScheduler.Default), token);
        try
        {
            await work;
        }
        catch (OperationCanceledException)
        {
            // cancelled: reported through the result
        }

        return new ProgressDialogResult(linked.IsCancellationRequested);
    }

    /// <inheritdoc />
    public async Task<GameControllerEventDialogResult> ShowGameControllerEventDialogAsync(string title, string message, string cancelButtonText, CancellationToken token, Func<InputDeviceEventType, string, bool>? eventFilter = null)
    {
        var model = new GameControllerEventDialogModel { Title = title, Message = message, CancelText = cancelButtonText };
        var events = InputDeviceEventService;
        EventHandler<InputDeviceEventArgs>? handler = null;
        if (events is not null)
        {
            handler = (_, args) =>
            {
                // a press or a clear movement counts; releases (0) and small axis noise do not
                foreach (var ((type, code), value) in args.InputDeviceEvents)
                {
                    if (Math.Abs(value) >= 0.5f && (eventFilter?.Invoke(type, code) ?? true))
                    {
                        model.Complete(args.InputDeviceId, type, code);
                        return;
                    }
                }
            };
            events.InputDeviceEvent += handler;
        }

        try
        {
            return await RunAsync(model, model.Completion, token);
        }
        finally
        {
            if (events is not null && handler is not null)
            {
                events.InputDeviceEvent -= handler;
            }
        }
    }

    /// <summary>
    /// Shows a QR code until the user closes it or the token fires.
    /// </summary>
    /// <param name="request">The code and its texts.</param>
    /// <param name="token">Closes the dialog when cancelled.</param>
    public async Task ShowQrAsync(QrDialogRequest request, CancellationToken token)
    {
        var model = new QrDialogModel { Title = request.Title, Warning = request.Warning, Caption = request.Caption, Svg = request.Svg, CloseText = request.CloseText };
        await RunAsync(model, model.Completion.ContinueWith(_ => 0, TaskScheduler.Default), token);
    }

    /// <summary>
    /// Shows a model, waits for its completion task and removes it again. Waits in line while another dialog is open.
    /// When the token fires the dialog is cancelled (which completes the task).
    /// </summary>
    private async Task<T> RunAsync<T>(DialogModel model, Task<T> completion, CancellationToken token)
    {
        await _oneAtATime.WaitAsync(CancellationToken.None);
        try
        {
            Current = model;
            Changed?.Invoke();
            using var registration = token.Register(model.Cancel);
            return await completion;
        }
        finally
        {
            Current = null;
            Changed?.Invoke();
            _oneAtATime.Release();
        }
    }
}
