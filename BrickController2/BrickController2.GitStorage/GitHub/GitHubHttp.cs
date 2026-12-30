// Creates the HttpClient used for api.github.com.
using System.Net.Http;

namespace BrickController2.GitStorage.GitHub;

/// <summary>
/// Factory of the HTTP client: redirects are NOT followed, so a token can never be forwarded to another host.
/// </summary>
public static class GitHubHttp
{
    /// <summary>
    /// Creates the client for <see cref="GitHubClient.BaseAddress"/>.
    /// </summary>
    public static HttpClient Create()
    {
        var handler = new HttpClientHandler { AllowAutoRedirect = false };
        return new HttpClient(handler) { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
    }
}
