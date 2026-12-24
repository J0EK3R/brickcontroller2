// CommandLine: parser for the host's command line verbs and options.
using System;
using System.Collections.Generic;

namespace BrickController2.Host;

/// <summary>
/// Parsed command line.
/// </summary>
public sealed class CommandLine
{
    /// <summary>
    /// Folder for databases, preferences, settings and token (null = default).
    /// </summary>
    public string? DataDir { get; private set; }

    /// <summary>
    /// URL(s) to listen on (null = from settings.json or the default).
    /// </summary>
    public string? Url { get; private set; }

    /// <summary>
    /// Use the simulated Bluetooth stack.
    /// </summary>
    public bool Simulate { get; private set; }

    /// <summary>
    /// Print the token and exit.
    /// </summary>
    public bool ShowToken { get; private set; }

    /// <summary>
    /// Replace the token, print it and exit.
    /// </summary>
    public bool RegenerateToken { get; private set; }

    /// <summary>
    /// Start with the login switched off even when settings.json asks for it (loopback only).
    /// </summary>
    public bool NoAuth { get; private set; }

    /// <summary>
    /// Start with the login switched on even when settings.json does not ask for it.
    /// </summary>
    public bool RequireToken { get; private set; }

    /// <summary>
    /// Measure the advertising transports and exit.
    /// </summary>
    public bool AdvBench { get; private set; }

    /// <summary>
    /// Do not load extension assemblies (BrickController2.Linux.Ext*.dll) next to the executable.
    /// </summary>
    public bool NoExtensions { get; private set; }

    /// <summary>
    /// Print the version and exit.
    /// </summary>
    public bool Version { get; private set; }

    /// <summary>
    /// Print the help text and exit.
    /// </summary>
    public bool Help { get; private set; }

    /// <summary>
    /// Problem found while parsing, or null.
    /// </summary>
    public string? Error { get; private set; }

    /// <summary>
    /// Parses the arguments; unknown options set <see cref="Error"/>.
    /// </summary>
    /// <param name="args">Raw arguments.</param>
    public static CommandLine Parse(IReadOnlyList<string> args)
    {
        var result = new CommandLine();
        for (var i = 0; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--data-dir": result.DataDir = Next(args, ref i, result); break;
                case "--url": result.Url = Next(args, ref i, result); break;
                case "--simulate": result.Simulate = true; break;
                case "--show-token": result.ShowToken = true; break;
                case "--regenerate-token": result.RegenerateToken = true; break;
                case "--no-auth": result.NoAuth = true; break;
                case "--require-token": result.RequireToken = true; break;
                case "--adv-bench": result.AdvBench = true; break;
                case "--no-extensions": result.NoExtensions = true; break;
                case "--version": result.Version = true; break;
                case "--help" or "-h" or "-?": result.Help = true; break;
                default: result.Error ??= $"Unknown argument: {args[i]}"; break;
            }
        }

        return result;
    }

    /// <summary>
    /// Usage text.
    /// </summary>
    public static string HelpText => """
        brickcontroller2 - BrickController2 web host

        Usage: brickcontroller2 [options]
          --data-dir <path>     data folder (default: $XDG_DATA_HOME or ~/.local/share/brickcontroller2)
          --url <url>           listen URL, default http://0.0.0.0:8790
          --simulate            use a simulated Bluetooth stack (no hardware needed)
          --show-token          print the access token and exit
          --regenerate-token    create a new access token, print it and exit
          --require-token       ask for the access token at start (default: off, changeable on the settings page)
          --no-auth             start with the login off, overriding settings.json (only allowed with a loopback URL)
          --adv-bench           measure the advertising update time of each transport and exit
          --no-extensions       do not load extension assemblies (for example MCP and MQTT)
          --version             print the version and exit
          --help                this text

        Environment: BC2_TOKEN overrides the token file.
        """;

    /// <summary>
    /// Reads the value of an option, recording an error when it is missing.
    /// </summary>
    private static string? Next(IReadOnlyList<string> args, ref int i, CommandLine result)
    {
        if (i + 1 < args.Count)
        {
            return args[++i];
        }

        result.Error ??= $"Missing value for {args[i]}";
        return null;
    }
}
