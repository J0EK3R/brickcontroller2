// In-memory GitHub with real git semantics for the Git Data API calls of git storage (no network in tests).
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BrickController2.GitStorage.Serialization;
using Newtonsoft.Json.Linq;

namespace BrickController2.Tests.GitStorage;

/// <summary>
/// An <see cref="HttpMessageHandler"/> that behaves like api.github.com for one repository: blobs, flat trees, commits and
/// one branch, with the non-fast-forward rule (HTTP 422) of the ref update. Switches simulate failures and foreign commits.
/// </summary>
public sealed class FakeGitHubServer : HttpMessageHandler
{
    public const string Token = "github_pat_TESTTOKEN0123456789";

    private readonly Dictionary<string, byte[]> _blobs = new();
    private readonly Dictionary<string, Dictionary<string, string>> _trees = new(); // tree sha -> flat path -> blob sha
    private readonly Dictionary<string, (string Tree, string? Parent)> _commits = new();
    private int _counter;

    public string Branch { get; } = "main";

    public string? Head { get; private set; }

    public bool IsPrivate { get; set; } = true;

    public bool? CanPush { get; set; } = true;

    public bool Archived { get; set; }

    public bool Offline { get; set; }

    /// <summary>Blob downloads fail with HTTP 500 (everything else works).</summary>
    public bool FailBlobReads { get; set; }

    public int? FailWithStatus { get; set; }

    public string? FailMessage { get; set; }

    /// <summary>Called once right before the next ref update (simulates another client committing).</summary>
    public Action? BeforeRefPatch { get; set; }

    /// <summary>Called once right after the next ref update was applied (a cancel that arrives when the commit is already made).</summary>
    public Action? AfterRefPatch { get; set; }

    /// <summary>Called with method and path at the start of every request, before anything else (cancel or break the connection mid-operation).</summary>
    public Action<string, string>? OnRequest { get; set; }

    public List<(string Method, string Path, string? Body)> Requests { get; } = new();

    public List<string> AuthorizationHeaders { get; } = new();

    public int Commits => _commits.Count;

    /// <summary>Puts files on the branch as one commit made by "somebody else" (foreign files, other devices).</summary>
    public void Seed(params (string Path, string Content)[] files) => CommitFiles(files.ToDictionary(f => f.Path, f => (string?)f.Content));

    /// <summary>Another client commits on top of the head (changes or deletes with null).</summary>
    public void ForeignCommit(string path, string? content) => CommitFiles(new Dictionary<string, string?> { [path] = content });

    public string? ShaOf(string path) => Head is null ? null : Flat(_commits[Head].Tree).GetValueOrDefault(path);

    public string? TextOf(string path) => ShaOf(path) is { } sha ? Encoding.UTF8.GetString(_blobs[sha]) : null;

    public IReadOnlyDictionary<string, string> Files => Head is null ? new Dictionary<string, string>() : Flat(_commits[Head].Tree);

    public List<string> PatchBodies => Requests.Where(r => r.Method == "PATCH").Select(r => r.Body!).ToList();

    private Dictionary<string, string> Flat(string tree) => _trees[tree];

    private void CommitFiles(Dictionary<string, string?> changes)
    {
        var files = Head is null ? new Dictionary<string, string>() : new Dictionary<string, string>(Flat(_commits[Head].Tree));
        foreach (var (path, content) in changes)
        {
            if (content is null)
            {
                files.Remove(path);
            }
            else
            {
                files[path] = AddBlob(Encoding.UTF8.GetBytes(content));
            }
        }

        Head = AddCommit(AddTree(files), Head);
    }

    private string AddBlob(byte[] bytes)
    {
        var sha = ItemSerializer.BlobSha(bytes);
        _blobs[sha] = bytes;
        return sha;
    }

    private string AddTree(Dictionary<string, string> files)
    {
        var sha = Hash("tree" + string.Join("|", files.OrderBy(f => f.Key, StringComparer.Ordinal).Select(f => f.Key + "=" + f.Value)));
        _trees[sha] = files;
        return sha;
    }

    private string AddCommit(string tree, string? parent)
    {
        var sha = Hash("commit" + (++_counter) + tree + parent);
        _commits[sha] = (tree, parent);
        return sha;
    }

    private static string Hash(string text) => Convert.ToHexStringLower(SHA1.HashData(Encoding.UTF8.GetBytes(text)));

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        OnRequest?.Invoke(request.Method.Method, request.RequestUri!.AbsolutePath);
        cancellationToken.ThrowIfCancellationRequested();
        if (Offline)
        {
            throw new HttpRequestException("offline");
        }

        var path = request.RequestUri!.AbsolutePath;
        var body = request.Content is null ? null : request.Content.ReadAsStringAsync(cancellationToken).Result;
        Requests.Add((request.Method.Method, path + request.RequestUri.Query, body));
        AuthorizationHeaders.Add(request.Headers.Authorization?.ToString() ?? string.Empty);

        if (request.Headers.Authorization?.Parameter != Token)
        {
            return Task.FromResult(Json(401, new JObject { ["message"] = "Bad credentials" }));
        }

        if (FailWithStatus is { } status)
        {
            return Task.FromResult(Json(status, new JObject { ["message"] = FailMessage ?? "failure" }));
        }

        var rest = path.Split("/repos/o/r", 2).Last();
        var json = body is null ? null : JObject.Parse(body);
        var method = request.Method.Method;
        return Task.FromResult(Route(method, rest, request.RequestUri.Query, json));
    }

    private HttpResponseMessage Route(string method, string rest, string query, JObject? body)
    {
        if (method == "GET" && rest.Length == 0)
        {
            return Json(200, new JObject
            {
                ["default_branch"] = Branch,
                ["private"] = IsPrivate,
                ["archived"] = Archived,
                ["permissions"] = CanPush is { } push ? new JObject { ["push"] = push } : null,
            });
        }

        if (method == "GET" && rest == "/git/ref/heads/" + Branch)
        {
            return Head is null
                ? Json(409, new JObject { ["message"] = "Git Repository is empty." })
                : Json(200, new JObject { ["object"] = new JObject { ["sha"] = Head } });
        }

        if (method == "GET" && rest.StartsWith("/git/ref/heads/", StringComparison.Ordinal))
        {
            return Json(404, new JObject { ["message"] = "Not Found" });
        }

        if (method == "GET" && rest.StartsWith("/git/commits/", StringComparison.Ordinal))
        {
            return Json(200, new JObject { ["tree"] = new JObject { ["sha"] = _commits[rest.Split('/').Last()].Tree } });
        }

        if (method == "GET" && rest.StartsWith("/git/trees/", StringComparison.Ordinal))
        {
            return Tree(rest.Split('/').Last(), query.Contains("recursive=1", StringComparison.Ordinal));
        }

        if (method == "GET" && rest.StartsWith("/git/blobs/", StringComparison.Ordinal))
        {
            if (FailBlobReads)
            {
                return Json(500, new JObject { ["message"] = "blob failure" });
            }

            var bytes = _blobs[rest.Split('/').Last()];
            return Json(200, new JObject { ["content"] = Convert.ToBase64String(bytes), ["encoding"] = "base64", ["size"] = bytes.Length });
        }

        if (method == "POST" && rest == "/git/blobs")
        {
            // binary content: base64 like the real API
            Assert((string?)body!["encoding"] == "base64", "blobs must be sent as base64");
            var created = AddBlob(Convert.FromBase64String((string)body["content"]!));
            return Json(201, new JObject { ["sha"] = created });
        }

        if (method == "POST" && rest == "/git/trees")
        {
            return NewTree(body!);
        }

        if (method == "POST" && rest == "/git/commits")
        {
            var sha = AddCommit((string)body!["tree"]!, (string?)body["parents"]![0]);
            return Json(201, new JObject { ["sha"] = sha });
        }

        if (method == "PATCH" && rest == "/git/refs/heads/" + Branch)
        {
            var hook = BeforeRefPatch;
            BeforeRefPatch = null;
            hook?.Invoke();
            var target = (string)body!["sha"]!;
            if (_commits[target].Parent != Head)
            {
                return Json(422, new JObject { ["message"] = "Update is not a fast forward" });
            }

            Head = target;
            var after = AfterRefPatch;
            AfterRefPatch = null;
            after?.Invoke();
            return Json(200, new JObject());
        }

        if (method == "PUT" && rest.StartsWith("/contents/", StringComparison.Ordinal))
        {
            var file = rest.Substring("/contents/".Length);
            CommitFiles(new Dictionary<string, string?> { [file] = Encoding.UTF8.GetString(Convert.FromBase64String((string)body!["content"]!)) });
            return Json(201, new JObject());
        }

        return Json(404, new JObject { ["message"] = "Not Found" });
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    /// <summary>The bytes of a file in the repository head (null: absent).</summary>
    public byte[]? BytesOf(string path) => ShaOf(path) is { } sha ? _blobs[sha] : null;

    private HttpResponseMessage Tree(string sha, bool recursive)
    {
        // "bc2" subtree sha is the pseudo sha "sub:" + root tree + ":bc2"
        if (sha.StartsWith("sub:", StringComparison.Ordinal))
        {
            var root = sha.Split(':')[1];
            var entries = Flat(root).Where(f => f.Key.StartsWith("bc2/", StringComparison.Ordinal)).ToList();
            var array = new JArray(entries.Select(f => new JObject { ["path"] = f.Key.Substring(4), ["type"] = "blob", ["sha"] = f.Value }));
            return Json(200, new JObject { ["tree"] = array, ["truncated"] = false });
        }

        var tops = new JArray();
        foreach (var group in Flat(sha).GroupBy(f => f.Key.Split('/')[0]))
        {
            var isDir = group.Any(f => f.Key.Contains('/'));
            tops.Add(new JObject { ["path"] = group.Key, ["type"] = isDir ? "tree" : "blob", ["sha"] = isDir ? $"sub:{sha}:{group.Key}" : group.First().Value });
        }

        return Json(200, new JObject { ["tree"] = tops, ["truncated"] = false });
    }

    private HttpResponseMessage NewTree(JObject body)
    {
        var baseTree = (string?)body["base_tree"];
        var files = baseTree is null ? new Dictionary<string, string>() : new Dictionary<string, string>(Flat(baseTree));
        foreach (var entry in (JArray)body["tree"]!)
        {
            var path = (string)entry["path"]!;
            if (entry["sha"] is { Type: JTokenType.Null })
            {
                if (!files.Remove(path))
                {
                    return Json(422, new JObject { ["message"] = "GitRPC::BadObjectState" });
                }
            }
            else if (entry["sha"] is { Type: JTokenType.String } blobSha)
            {
                // a blob created before through /git/blobs
                if (!_blobs.ContainsKey((string)blobSha!))
                {
                    return Json(422, new JObject { ["message"] = "unknown blob" });
                }

                files[path] = (string)blobSha!;
            }
            else
            {
                files[path] = AddBlob(Encoding.UTF8.GetBytes((string)entry["content"]!));
            }
        }

        return Json(201, new JObject { ["sha"] = AddTree(files) });
    }

    private static HttpResponseMessage Json(int status, JObject body)
        => new((HttpStatusCode)status) { Content = new StringContent(body.ToString(), Encoding.UTF8, "application/json") };
}
