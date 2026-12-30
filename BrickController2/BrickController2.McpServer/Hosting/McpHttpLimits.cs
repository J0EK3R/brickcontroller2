// Size and time limits of the MCP HTTP endpoint; a host can register its own instance to raise them.
using System;

namespace BrickController2.McpServer.Hosting;

/// <summary>
/// Limits of the request body. The defaults suit every host; a host that needs larger tool arguments (for example an
/// uploaded firmware image) registers its own instance. The limits only apply to AUTHORIZED requests: the body of a
/// request without a valid token is never read.
/// </summary>
/// <param name="MaxBodyBytes">Largest accepted request body in bytes (413 above it).</param>
/// <param name="BodyReadTimeout">Time an authorized client has to deliver the whole body (408 after it).</param>
public sealed record McpHttpLimits(int MaxBodyBytes = McpHttpLimits.DefaultMaxBodyBytes, TimeSpan? BodyReadTimeout = null)
{
    /// <summary>
    /// Default body limit (64 KB) used by the phone and desktop apps.
    /// </summary>
    public const int DefaultMaxBodyBytes = 64 * 1024;

    /// <summary>
    /// Default time to deliver the body.
    /// </summary>
    public static readonly TimeSpan DefaultBodyReadTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The body read time with the default applied.
    /// </summary>
    public TimeSpan EffectiveBodyReadTimeout => BodyReadTimeout ?? DefaultBodyReadTimeout;
}
