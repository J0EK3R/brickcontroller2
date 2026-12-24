// HostMainThreadService: replacement for the MAUI main thread service on a headless host.
using System;
using System.Threading.Tasks;
using BrickController2.UI.Services.MainThread;

namespace BrickController2.Linux.Platform;

/// <summary>
/// A headless host has no UI thread. Work that the core wants to run "on the main thread" simply runs inline on the
/// calling thread; UI components marshal to their own synchronization context (Blazor <c>InvokeAsync</c>).
/// </summary>
public sealed class HostMainThreadService : IMainThreadService
{
    /// <summary>
    /// Always true: every thread is acceptable.
    /// </summary>
    public bool IsOnMainThread => true;

    /// <summary>
    /// Runs the action inline.
    /// </summary>
    /// <param name="action">Action to run.</param>
    public Task RunOnMainThread(Action action)
    {
        action();
        return Task.CompletedTask;
    }
}
