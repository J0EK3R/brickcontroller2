// Keeps the credentials in memory in front of a slow secret store.
using System.Threading.Tasks;

namespace BrickController2.GitStorage.Security;

/// <summary>
/// Every API request asks for the access token, and one read of the platform's encrypted storage costs about 0.35 s on
/// a phone (14 requests = 5 s of one update). This decorator reads once and serves the copy until a save or a clear
/// replaces it. It is the only access path to the inner store, so the copy cannot get stale.
/// </summary>
public sealed class CachingGitSecretStore : IGitSecretStore
{
    private readonly IGitSecretStore _inner;
    private readonly object _lock = new();
    private bool _valid;
    private GitCredentials? _cached;

    /// <summary>
    /// Creates the decorator.
    /// </summary>
    /// <param name="inner">The real store.</param>
    public CachingGitSecretStore(IGitSecretStore inner)
    {
        _inner = inner;
    }

    /// <inheritdoc />
    public bool IsEncrypted => _inner.IsEncrypted;

    /// <inheritdoc />
    public async Task<GitCredentials?> LoadAsync()
    {
        lock (_lock)
        {
            if (_valid)
            {
                return _cached;
            }
        }

        var loaded = await _inner.LoadAsync();
        lock (_lock)
        {
            // a save or clear that finished while this read was running is newer than the read: it wins
            if (!_valid)
            {
                _cached = loaded;
                _valid = true;
            }

            return _cached;
        }
    }

    /// <inheritdoc />
    public async Task SaveAsync(GitCredentials credentials)
    {
        await _inner.SaveAsync(credentials);
        Set(credentials);
    }

    /// <inheritdoc />
    public async Task ClearAsync()
    {
        await _inner.ClearAsync();
        Set(null);
    }

    // Makes the given credentials (or none) the cached state.
    private void Set(GitCredentials? credentials)
    {
        lock (_lock)
        {
            _cached = credentials;
            _valid = true;
        }
    }
}
