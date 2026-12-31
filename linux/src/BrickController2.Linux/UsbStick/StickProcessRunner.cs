// StickProcessRunner: runs a command line program (esptool) and reports its output lines; replaced by a fake in tests.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace BrickController2.Linux.UsbStick;

/// <summary>
/// Runs a command line program (esptool); replaced by a fake in tests that must not depend on the real tool.
/// </summary>
public interface IStickProcessRunner
{
    /// <summary>
    /// Runs the program and reports every output line.
    /// </summary>
    /// <param name="fileName">Program.</param>
    /// <param name="arguments">Arguments (no shell is involved).</param>
    /// <param name="timeout">Kills the program after this time.</param>
    /// <param name="onLine">Receives each line of standard output and standard error.</param>
    /// <param name="cancellationToken">Kills the program.</param>
    /// <returns>The exit code; -1 when the program was killed because of the timeout.</returns>
    Task<int> RunAsync(string fileName, IReadOnlyList<string> arguments, TimeSpan timeout, Action<string> onLine, CancellationToken cancellationToken);
}

/// <summary>
/// <see cref="IStickProcessRunner"/> on <see cref="Process"/>.
/// </summary>
public sealed class StickProcessRunner : IStickProcessRunner
{
    /// <inheritdoc />
    public async Task<int> RunAsync(string fileName, IReadOnlyList<string> arguments, TimeSpan timeout, Action<string> onLine, CancellationToken cancellationToken)
    {
        var info = new ProcessStartInfo(fileName)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        using var process = new Process { StartInfo = info };
        process.OutputDataReceived += (_, e) => { if (e.Data is not null) { onLine(e.Data); } };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) { onLine(e.Data); } };
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        try
        {
            await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
            process.WaitForExit(); // lets the output handlers finish
            return process.ExitCode;
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            return -1;
        }
    }
}

