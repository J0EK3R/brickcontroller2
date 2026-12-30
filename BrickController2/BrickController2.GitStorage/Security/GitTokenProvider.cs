// Hands the current access token to the GitHub client and keeps GitHub App tokens fresh.
using System;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.GitStorage.GitHub;

namespace BrickController2.GitStorage.Security;

/// <summary>
/// Supplies the access token for every API call. Access tokens are used as stored. GitHub App tokens are refreshed
/// five minutes before they expire: the new pair is persisted BEFORE the token is returned (a refresh token is single
/// use) and refreshes are serialized, so two concurrent calls never refresh twice. A missing login or a dead refresh
/// token is reported as <see cref="GitHubFailure.Unauthorized"/>.
/// </summary>
public sealed class GitTokenProvider
{
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(5);

    private readonly IGitSecretStore _store;
    private readonly DeviceFlowClient? _flow;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _lock = new(1, 1);

    /// <summary>
    /// Creates the provider.
    /// </summary>
    /// <param name="store">Credential storage.</param>
    /// <param name="flow">Device flow client used to refresh (null: no refresh).</param>
    /// <param name="time">Clock.</param>
    public GitTokenProvider(IGitSecretStore store, DeviceFlowClient? flow = null, TimeProvider? time = null)
    {
        _store = store;
        _flow = flow;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>
    /// Current credentials, or null when nobody is signed in.
    /// </summary>
    public Task<GitCredentials?> GetCredentialsAsync() => _store.LoadAsync();

    /// <summary>
    /// The access token to send; refreshes it first when it is about to expire.
    /// </summary>
    /// <param name="token">Cancellation.</param>
    /// <exception cref="GitHubApiException">Nobody is signed in or the login cannot be renewed (reason Unauthorized).</exception>
    public async Task<string> GetAccessTokenAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var credentials = await _store.LoadAsync()
                          ?? throw new GitHubApiException(GitHubFailure.Unauthorized, 0, "Not signed in.");
        if (!NeedsRefresh(credentials))
        {
            return credentials.AccessToken;
        }

        return (await RefreshAsync(credentials.AccessToken, token)).AccessToken;
    }

    /// <summary>
    /// Called after a 401: refreshes once if the rejected token is still the stored one.
    /// </summary>
    /// <param name="rejectedToken">The token GitHub rejected.</param>
    /// <param name="token">Cancellation.</param>
    /// <returns>True when a new token is available and the call may be repeated.</returns>
    public async Task<bool> RefreshAfterUnauthorizedAsync(string rejectedToken, CancellationToken token)
    {
        var credentials = await _store.LoadAsync();
        if (credentials?.RefreshToken is null || _flow is null)
        {
            return false;
        }

        var renewed = await RefreshAsync(rejectedToken, token);
        return renewed.AccessToken != rejectedToken;
    }

    // Refreshes under the lock; a caller that waited finds the new token already stored and does nothing.
    private async Task<GitCredentials> RefreshAsync(string staleAccessToken, CancellationToken token)
    {
        await _lock.WaitAsync(token);
        try
        {
            var current = await _store.LoadAsync()
                          ?? throw new GitHubApiException(GitHubFailure.Unauthorized, 0, "Not signed in.");
            if (current.AccessToken != staleAccessToken || _flow is null || current.RefreshToken is null)
            {
                return current;
            }

            try
            {
                var renewed = await _flow.RefreshAsync(current.RefreshToken, token);

                // an App without expiring tokens answers without a new refresh token: keep it non-expiring
                await _store.SaveAsync(renewed);
                return renewed;
            }
            catch (DeviceFlowException exception) when (exception.Failure == DeviceFlowFailure.BadRefreshToken)
            {
                await _store.ClearAsync();
                throw new GitHubApiException(GitHubFailure.Unauthorized, 401, "The login expired. Sign in with GitHub again.");
            }
            catch (DeviceFlowException exception)
            {
                var failure = exception.Failure == DeviceFlowFailure.Offline ? GitHubFailure.Offline : GitHubFailure.Unauthorized;
                throw new GitHubApiException(failure, 0, "Could not renew the login: " + exception.Message);
            }
        }
        finally
        {
            _lock.Release();
        }
    }

    private bool NeedsRefresh(GitCredentials credentials)
        => credentials.Kind == GitLoginKind.GitHubApp
           && credentials.RefreshToken is not null
           && credentials.AccessExpiresAt is { } expires
           && expires - RefreshMargin <= _time.GetUtcNow();
}
