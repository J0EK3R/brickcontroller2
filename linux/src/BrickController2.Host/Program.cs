// Program: process entry point of the BrickController2 Linux web host.
using System;
using System.Threading.Tasks;

namespace BrickController2.Host;

/// <summary>
/// Entry point; all logic lives in <see cref="HostRunner"/> so that tests can start the host in-process.
/// </summary>
public static class Program
{
    /// <summary>
    /// Starts the host.
    /// </summary>
    /// <param name="args">Command line arguments.</param>
    public static Task<int> Main(string[] args) => HostRunner.RunAsync(args, Console.Out, Console.Error);
}
