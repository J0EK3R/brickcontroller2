// SecretFileTests: the file based secret store of the Linux host.
using System;
using System.IO;
using BrickController2.Linux.Ext.Secrets;
using FluentAssertions;
using Xunit;

namespace BrickController2.Linux.Ext.Tests;

/// <summary>
/// Tests of <see cref="SecretFile"/> and the two stores built on it.
/// </summary>
public class SecretFileTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "bc2-secrets-" + Guid.NewGuid().ToString("N"));

    public SecretFileTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void Write_ThenRead_RoundTripsAndSurvivesANewInstance()
    {
        new McpFileSecretStore(new SecretFile(_dir)).Write("tok-1");

        new McpFileSecretStore(new SecretFile(_dir)).Read().Should().Be("tok-1");
    }

    [Fact]
    public void BothStoresShareTheFileWithoutClashing()
    {
        var file = new SecretFile(_dir);
        var mcp = new McpFileSecretStore(file);
        var mqtt = new MqttFileSecretStore(file);

        mcp.Write("token");
        mqtt.Write("password");

        mcp.Read().Should().Be("token");
        mqtt.Read().Should().Be("password");
    }

    [Fact]
    public void WritingAnEmptyText_RemovesTheSecret()
    {
        var store = new MqttFileSecretStore(new SecretFile(_dir));
        store.Write("password");

        store.Write(string.Empty);

        store.Read().Should().BeNull();
    }

    [Fact]
    public void Read_WithoutFileOrWithDamagedFile_ReturnsNull()
    {
        var file = new SecretFile(_dir);
        new McpFileSecretStore(file).Read().Should().BeNull();

        File.WriteAllText(file.FilePath, "{ not json");

        new McpFileSecretStore(file).Read().Should().BeNull();
    }

    [Fact]
    public void TheFileIsOnlyReadableByTheOwner()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // no Unix permission bits
        }

        var file = new SecretFile(_dir);
        new McpFileSecretStore(file).Write("tok");
        new McpFileSecretStore(file).Write("tok-2"); // the replace path must keep the mode too

        File.GetUnixFileMode(file.FilePath).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);
        Directory.GetFiles(_dir).Should().ContainSingle("no temp file may be left behind");
    }
}
