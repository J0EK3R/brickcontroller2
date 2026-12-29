// OAuth device flow of the GitHub App ("Sign in with GitHub"): no server, no client secret.
using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace BrickController2.GitStorage.Security;

/// <summary>
/// The code the user has to enter on github.com.
/// </summary>
/// <param name="DeviceCode">Secret code the app polls with (never shown, never logged).</param>
/// <param name="UserCode">Short code the user types on the verification page.</param>
/// <param name="VerificationUri">Page where the code is entered.</param>
/// <param name="ExpiresAt">When the code expires.</param>
/// <param name="Interval">Minimum polling interval.</param>
public sealed record DeviceCodeInfo(string DeviceCode, string UserCode, string VerificationUri, DateTimeOffset ExpiresAt, TimeSpan Interval)
{
    /// <inheritdoc />
    public override string ToString() => $"DeviceCodeInfo({UserCode}, {VerificationUri})";
}

/// <summary>
/// Why the device flow ended without a token.
/// </summary>
public enum DeviceFlowFailure
{
    /// <summary>The code expired before the user entered it.</summary>
    Expired,

    /// <summary>The user cancelled on GitHub.</summary>
    Denied,

    /// <summary>Device Flow is not enabled in the App settings.</summary>
    DeviceFlowDisabled,

    /// <summary>The Client ID or the device code is wrong.</summary>
    Configuration,

    /// <summary>A refresh token is invalid or expired: the user has to sign in again.</summary>
    BadRefreshToken,

    /// <summary>No connection.</summary>
    Offline,

    /// <summary>Anything else.</summary>
    Other,
}

/// <summary>
/// Thrown when the device flow or a refresh fails.
/// </summary>
public sealed class DeviceFlowException : Exception
{
    /// <summary>
    /// Creates the exception.
    /// </summary>
    /// <param name="failure">The reason.</param>
    /// <param name="message">Short text (no secrets).</param>
    public DeviceFlowException(DeviceFlowFailure failure, string message)
        : base(message)
    {
        Failure = failure;
    }

    /// <summary>
    /// The reason.
    /// </summary>
    public DeviceFlowFailure Failure { get; }
}

/// <summary>
/// Implements the three calls of the flow: request a code, poll for the token, refresh the token. A request never
/// contains a client secret (the app has none). Polling never goes faster than GitHub's interval; "slow_down" adds 5 s.
/// </summary>
public sealed class DeviceFlowClient
{
    private static readonly Uri CodeUrl = new("https://github.com/login/device/code");
    private static readonly Uri TokenUrl = new("https://github.com/login/oauth/access_token");
    private static readonly TimeSpan SlowDownStep = TimeSpan.FromSeconds(5);

    private readonly HttpClient _http;
    private readonly string _clientId;
    private readonly TimeProvider _time;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;

    /// <summary>
    /// Creates the client.
    /// </summary>
    /// <param name="http">HTTP client (does not follow redirects).</param>
    /// <param name="clientId">Client ID of the GitHub App.</param>
    /// <param name="time">Clock.</param>
    /// <param name="delay">Waits between polls (tests pass a fake that advances the clock).</param>
    public DeviceFlowClient(HttpClient http, string clientId, TimeProvider? time = null, Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _http = http;
        _clientId = clientId;
        _time = time ?? TimeProvider.System;
        _delay = delay ?? Task.Delay;
    }

    /// <summary>
    /// Asks GitHub for a device code and a user code.
    /// </summary>
    /// <param name="token">Cancellation.</param>
    public async Task<DeviceCodeInfo> StartAsync(CancellationToken token)
    {
        var json = await PostAsync(CodeUrl, new Dictionary<string, string> { ["client_id"] = _clientId }, token);
        ThrowIfError(json);
        return new DeviceCodeInfo(
            (string)json["device_code"]!,
            (string)json["user_code"]!,
            (string?)json["verification_uri"] ?? "https://github.com/login/device",
            _time.GetUtcNow().AddSeconds((double?)json["expires_in"] ?? 900),
            TimeSpan.FromSeconds((double?)json["interval"] ?? 5));
    }

    /// <summary>
    /// Polls until the user has entered the code (or the code expired, the user denied, the token was cancelled).
    /// A poll that fails because of the network (no connection, timeout, an answer that is not JSON) is not an error: the app may
    /// have been in the background or the phone briefly offline, so the next poll simply tries again until the code expires.
    /// </summary>
    /// <param name="code">The code from <see cref="StartAsync"/>.</param>
    /// <param name="token">Cancellation; stops the polling.</param>
    /// <returns>The credentials of the new login.</returns>
    public async Task<GitCredentials> PollAsync(DeviceCodeInfo code, CancellationToken token)
    {
        var interval = code.Interval;
        while (true)
        {
            // wait first: GitHub rejects polls that come faster than the interval
            await _delay(interval, token);
            if (_time.GetUtcNow() >= code.ExpiresAt)
            {
                throw new DeviceFlowException(DeviceFlowFailure.Expired, "The code expired.");
            }

            JObject json;
            try
            {
                json = await PostAsync(
                    TokenUrl,
                    new Dictionary<string, string>
                    {
                        ["client_id"] = _clientId,
                        ["device_code"] = code.DeviceCode,
                        ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code",
                    },
                    token);
            }
            catch (DeviceFlowException)
            {
                // transport problem only (PostAsync does not interpret GitHub's error field): wait and ask again
                continue;
            }

            switch ((string?)json["error"])
            {
                case null:
                    return ToCredentials(json);
                case "authorization_pending":
                    continue;
                case "slow_down":
                    // GitHub may send the new interval; otherwise add five seconds
                    interval = json["interval"] is { } newInterval ? TimeSpan.FromSeconds((double)newInterval) : interval + SlowDownStep;
                    continue;
                default:
                    ThrowIfError(json);
                    continue;
            }
        }
    }

    /// <summary>
    /// Exchanges a refresh token for a new access token. The refresh token is single use: the caller must persist the
    /// returned pair before the next API call.
    /// </summary>
    /// <param name="refreshToken">The current refresh token.</param>
    /// <param name="token">Cancellation.</param>
    public async Task<GitCredentials> RefreshAsync(string refreshToken, CancellationToken token)
    {
        var json = await PostAsync(
            TokenUrl,
            new Dictionary<string, string>
            {
                ["client_id"] = _clientId,
                ["grant_type"] = "refresh_token",
                ["refresh_token"] = refreshToken,
            },
            token);
        ThrowIfError(json);
        return ToCredentials(json);
    }

    // Builds the credentials from a token answer; the answer has no refresh token when the App's tokens do not expire.
    private GitCredentials ToCredentials(JObject json)
    {
        var now = _time.GetUtcNow();
        return new GitCredentials(
            GitLoginKind.GitHubApp,
            (string)json["access_token"]!,
            (string?)json["refresh_token"],
            json["expires_in"] is { } access ? now.AddSeconds((double)access) : null,
            json["refresh_token_expires_in"] is { } refresh ? now.AddSeconds((double)refresh) : null);
    }

    private static void ThrowIfError(JObject json)
    {
        var error = (string?)json["error"];
        if (error is null)
        {
            return;
        }

        var failure = error switch
        {
            "expired_token" => DeviceFlowFailure.Expired,
            "access_denied" => DeviceFlowFailure.Denied,
            "device_flow_disabled" => DeviceFlowFailure.DeviceFlowDisabled,
            "incorrect_client_credentials" or "incorrect_device_code" => DeviceFlowFailure.Configuration,
            "bad_refresh_token" => DeviceFlowFailure.BadRefreshToken,
            _ => DeviceFlowFailure.Other,
        };
        throw new DeviceFlowException(failure, error);
    }

    // Form post with a JSON answer; HTTP 200 carries errors in an "error" field.
    private async Task<JObject> PostAsync(Uri url, Dictionary<string, string> form, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new FormUrlEncodedContent(form) };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.UserAgent.ParseAdd("BrickController2");
        try
        {
            using var response = await _http.SendAsync(request, token);
            var text = await response.Content.ReadAsStringAsync(token);
            return JObject.Parse(text);
        }
        catch (HttpRequestException)
        {
            throw new DeviceFlowException(DeviceFlowFailure.Offline, "No connection.");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            // the HTTP client's own timeout, not a cancellation by the caller
            throw new DeviceFlowException(DeviceFlowFailure.Offline, "No connection.");
        }
        catch (Newtonsoft.Json.JsonException)
        {
            throw new DeviceFlowException(DeviceFlowFailure.Other, "Unexpected answer from GitHub.");
        }
    }
}
