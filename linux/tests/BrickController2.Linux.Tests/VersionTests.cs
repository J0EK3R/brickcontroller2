// Tests of the version string of the Linux host: parsing, and that it follows the repository root Directory.Build.props.
using System;
using System.IO;
using System.Text.RegularExpressions;
using BrickController2.Host;
using FluentAssertions;
using Xunit;

namespace BrickController2.Linux.Tests;

/// <summary>
/// Checks <see cref="VersionInfo"/> and the version the host assembly really carries.
/// </summary>
public class VersionTests
{
    [Theory]
    [InlineData("2026.3 (51)+abcd1234", "2026.3 (51)", "abcd1234")]
    [InlineData("2026.3 (51)", "2026.3 (51)", "")]
    [InlineData("2026.3 (51)+abcd1234+extra", "2026.3 (51)", "abcd1234")]
    [InlineData(null, "0.0.0", "")]
    [InlineData("  ", "0.0.0", "")]
    public void Parse_SplitsDisplayVersionAndRevision(string? input, string display, string revision)
    {
        var info = VersionInfo.Parse(input);

        info.Display.Should().Be(display);
        info.Revision.Should().Be(revision);
    }

    [Fact]
    public void HostVersion_IsTakenFromTheRootBuildProps()
    {
        // walk up to the repository root file that holds the one and only app version
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Directory.Build.props")) || dir?.Name == "linux")
        {
            dir = dir.Parent;
        }

        dir.Should().NotBeNull();
        var props = File.ReadAllText(Path.Combine(dir!.FullName, "Directory.Build.props"));
        var display = Regex.Match(props, "<ApplicationDisplayVersion>([^<]+)<").Groups[1].Value;
        var code = Regex.Match(props, "<ApplicationVersion>([^<]+)<").Groups[1].Value;

        HostRunner.Version.Should().Be($"{display} ({code})");
        HostRunner.Version.Should().NotContain("0.1.0");
    }

    [Fact]
    public void HostRevision_IsEmptyOrAShortHexSha()
    {
        HostRunner.VersionDetails.Revision.Should().MatchRegex("^([0-9a-f]{7,40})?$");
    }
}
