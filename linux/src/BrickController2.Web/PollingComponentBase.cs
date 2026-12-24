// PollingComponentBase: base class for pages that show state that changes without UI events.
using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Components;

namespace BrickController2.Web;

/// <summary>
/// Re-renders itself periodically. Pages poll instead of subscribing to <c>PropertyChanged</c>, because the notifications
/// arrive on the host's dispatcher thread and not inside a Blazor circuit.
/// </summary>
public abstract class PollingComponentBase : ComponentBase, IDisposable
{
    private readonly CancellationTokenSource _cts = new();

    /// <summary>
    /// Time between two refreshes.
    /// </summary>
    protected virtual TimeSpan PollInterval => TimeSpan.FromMilliseconds(700);

    /// <summary>
    /// Hook called before each refresh to pull fresh state; the default does nothing.
    /// </summary>
    protected virtual void OnPoll()
    {
    }

    /// <inheritdoc />
    protected override void OnAfterRender(bool firstRender)
    {
        if (firstRender)
        {
            _ = PollAsync(_cts.Token);
        }
    }

    /// <summary>
    /// The refresh loop.
    /// </summary>
    private async Task PollAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(PollInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(token))
            {
                OnPoll();
                await InvokeAsync(StateHasChanged);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    /// <inheritdoc />
    public virtual void Dispose()
    {
        _cts.Cancel();
        _cts.Dispose();
        GC.SuppressFinalize(this);
    }
}
