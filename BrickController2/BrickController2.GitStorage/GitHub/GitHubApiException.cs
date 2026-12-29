// Failure of a GitHub call with a machine readable reason.
using System;

namespace BrickController2.GitStorage.GitHub;

/// <summary>
/// What went wrong with a GitHub call; the text for the user is chosen from this reason.
/// </summary>
public enum GitHubFailure
{
    /// <summary>No connection or timeout; nothing was changed.</summary>
    Offline,

    /// <summary>The token is wrong, expired or revoked (HTTP 401).</summary>
    Unauthorized,

    /// <summary>The token may not do this (HTTP 403 "Resource not accessible").</summary>
    Forbidden,

    /// <summary>Repository not found or no access (HTTP 404).</summary>
    NotFound,

    /// <summary>The branch does not exist.</summary>
    BranchNotFound,

    /// <summary>The rate limit is used up (HTTP 403/429).</summary>
    RateLimited,

    /// <summary>The repository has no commit yet (HTTP 409 on the ref).</summary>
    EmptyRepository,

    /// <summary>The branch kept moving; the commit could not be placed after several tries.</summary>
    HeadMoved,

    /// <summary>The repository or branch needs a newer app version (unknown marker format).</summary>
    UnsupportedFormat,

    /// <summary>Anything else; <see cref="Exception.Message"/> carries GitHub's message.</summary>
    Other,
}

/// <summary>
/// Thrown by the GitHub client. The message never contains a token (it passes through the redactor).
/// </summary>
public sealed class GitHubApiException : Exception
{
    /// <summary>
    /// Creates the exception.
    /// </summary>
    /// <param name="failure">The reason.</param>
    /// <param name="statusCode">HTTP status, 0 when there was no answer.</param>
    /// <param name="message">Redacted detail text.</param>
    /// <param name="rateLimitReset">When the rate limit resets (only for <see cref="GitHubFailure.RateLimited"/>).</param>
    public GitHubApiException(GitHubFailure failure, int statusCode, string message, DateTimeOffset? rateLimitReset = null)
        : base(message)
    {
        Failure = failure;
        StatusCode = statusCode;
        RateLimitReset = rateLimitReset;
    }

    /// <summary>
    /// The reason.
    /// </summary>
    public GitHubFailure Failure { get; }

    /// <summary>
    /// HTTP status, 0 when there was no answer.
    /// </summary>
    public int StatusCode { get; }

    /// <summary>
    /// Reset time of the rate limit, if known.
    /// </summary>
    public DateTimeOffset? RateLimitReset { get; }
}
