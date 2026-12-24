// ShutdownService: stops play and manual connections cleanly when the host stops.
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;

namespace BrickController2.Web.Services;

/// <summary>
/// Hosted service whose only job is the graceful shutdown: outputs to 0, devices disconnected.
/// </summary>
public sealed class ShutdownService : IHostedService
{
    private readonly PlaySession _play;
    private readonly ManualConnectionService _manual;

    /// <summary>
    /// Creates the service.
    /// </summary>
    public ShutdownService(PlaySession play, ManualConnectionService manual)
    {
        _play = play;
        _manual = manual;
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc />
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _play.StopAsync("The host is shutting down.").ConfigureAwait(false);
        await _manual.DisconnectAllAsync().ConfigureAwait(false);
    }
}
