// TokenStore: the access token file of the data folder (random, mode 0600).
using System;
using System.IO;
using System.Security.Cryptography;

namespace BrickController2.Host;

/// <summary>
/// Creates, reads and replaces the access token. The environment variable BC2_TOKEN overrides the file.
/// </summary>
public sealed class TokenStore
{
    private readonly string _path;

    /// <summary>
    /// Creates the store.
    /// </summary>
    /// <param name="dataDirectory">Data folder; the token file is <c>token</c> inside it.</param>
    public TokenStore(string dataDirectory) => _path = Path.Combine(dataDirectory, "token");

    /// <summary>
    /// True when the environment overrides the file.
    /// </summary>
    public static bool IsFromEnvironment => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("BC2_TOKEN"));

    /// <summary>
    /// The current token: environment override, else the file (created on first use).
    /// </summary>
    public string GetOrCreate()
    {
        if (IsFromEnvironment)
        {
            return Environment.GetEnvironmentVariable("BC2_TOKEN")!.Trim();
        }

        if (File.Exists(_path) && File.ReadAllText(_path).Trim() is { Length: > 0 } existing)
        {
            return existing;
        }

        return Regenerate();
    }

    /// <summary>
    /// Writes a new random token and returns it.
    /// </summary>
    public string Regenerate()
    {
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);

        // create the file with 0600 from the start so the token is never world readable, even briefly
        var options = new FileStreamOptions
        {
            Mode = FileMode.Create,
            Access = FileAccess.Write,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
        };
        using (var stream = new FileStream(_path, options))
        using (var writer = new StreamWriter(stream))
        {
            writer.Write(token);
        }

        // an existing file keeps its old mode when overwritten: enforce it explicitly
        File.SetUnixFileMode(_path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        return token;
    }
}
