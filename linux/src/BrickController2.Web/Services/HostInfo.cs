// HostInfo: static facts about the running host, shown on the status and settings pages.
using System;

namespace BrickController2.Web.Services;

/// <summary>
/// Immutable description of the running host.
/// </summary>
/// <param name="Version">Application version.</param>
/// <param name="StartedAt">UTC start time.</param>
/// <param name="DataDirectory">Folder with databases, preferences, settings and token.</param>
/// <param name="Simulate">True when the simulated Bluetooth stack is used.</param>
/// <param name="Adapter">Configured Bluetooth adapter name.</param>
/// <param name="Advertiser">Configured advertising backend.</param>
/// <param name="Url">URL(s) the host listens on.</param>
/// <param name="Shaper">Advertising shaper mode for the status page ("off" or "on, N hardware set(s)").</param>
/// <param name="Revision">Short git commit the host was built from; empty when unknown.</param>
public sealed record HostInfo(
    string Version,
    DateTimeOffset StartedAt,
    string DataDirectory,
    bool Simulate,
    string Adapter,
    string Advertiser,
    string Url,
    string Shaper = "off",
    string Revision = "");
