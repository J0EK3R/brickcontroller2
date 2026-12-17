using System;
using System.Collections.Generic;
using BrickController2.McpServer.Security;
using FluentAssertions;
using Xunit;

namespace BrickController2.Tests.Mcp;

public class McpSecurityTests
{
    private readonly FakeTime _time = new();
    private readonly FixedTokenStore _tokens = new("secret-token");
    private readonly McpAuthenticator _auth;

    public McpSecurityTests()
    {
        _auth = new McpAuthenticator(_tokens, _time);
    }

    [Fact]
    public void Authorize_ValidToken_IsOk()
        => _auth.Authorize("Bearer secret-token", null, null, "1.1.1.1").Should().Be(AuthStatus.Ok);

    [Theory]
    [InlineData("bearer secret-token")]
    [InlineData("BEARER secret-token")]
    public void Authorize_SchemeIsCaseInsensitive(string header)
        => _auth.Authorize(header, null, null, "1.1.1.1").Should().Be(AuthStatus.Ok);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Bearer wrong")]
    [InlineData("Bearer ")]
    [InlineData("Basic secret-token")]
    [InlineData("secret-token")]
    public void Authorize_MissingOrWrongToken_IsUnauthorized(string? header)
        => _auth.Authorize(header, null, null, "1.1.1.1").Should().Be(AuthStatus.Unauthorized);

    [Fact]
    public void Authorize_TokenIsCaseSensitive()
        => _auth.Authorize("Bearer SECRET-TOKEN", null, null, "1.1.1.1").Should().Be(AuthStatus.Unauthorized);

    [Fact]
    public void Authorize_AfterFiveFailures_BlocksEvenValidTokenFor30Seconds()
    {
        for (var i = 0; i < 5; i++)
        {
            _auth.Authorize("Bearer wrong", null, null, "2.2.2.2");
        }

        _auth.Authorize("Bearer secret-token", null, null, "2.2.2.2").Should().Be(AuthStatus.TooManyRequests);
        _time.Advance(TimeSpan.FromSeconds(31));
        _auth.Authorize("Bearer secret-token", null, null, "2.2.2.2").Should().Be(AuthStatus.Ok);
    }

    [Fact]
    public void Authorize_ThrottleIsPerAddress()
    {
        for (var i = 0; i < 5; i++)
        {
            _auth.Authorize("Bearer wrong", null, null, "2.2.2.2");
        }

        _auth.Authorize("Bearer secret-token", null, null, "3.3.3.3").Should().Be(AuthStatus.Ok);
    }

    [Fact]
    public void Authorize_SuccessResetsFailureCounter()
    {
        for (var i = 0; i < 4; i++) _auth.Authorize("Bearer wrong", null, null, "4.4.4.4");
        _auth.Authorize("Bearer secret-token", null, null, "4.4.4.4");
        for (var i = 0; i < 4; i++) _auth.Authorize("Bearer wrong", null, null, "4.4.4.4");

        _auth.Authorize("Bearer secret-token", null, null, "4.4.4.4").Should().Be(AuthStatus.Ok);
    }

    [Theory]
    [InlineData("http://localhost:3000", "192.168.1.5:8765", AuthStatus.Ok)]
    [InlineData("http://127.0.0.1", "192.168.1.5:8765", AuthStatus.Ok)]
    [InlineData("http://192.168.1.5:8765", "192.168.1.5:8765", AuthStatus.Ok)]
    [InlineData("http://evil.example", "192.168.1.5:8765", AuthStatus.Forbidden)]
    [InlineData("not a uri", "192.168.1.5:8765", AuthStatus.Forbidden)]
    [InlineData("http://[::1]:3000", "[::1]:8765", AuthStatus.Ok)]
    [InlineData("http://[fe80::1]:8765", "[fe80::1]:8765", AuthStatus.Ok)]
    [InlineData("http://[fe80::2]:8765", "[fe80::1]:8765", AuthStatus.Forbidden)]
    public void Authorize_OriginMustBeLoopbackOrSameHost(string origin, string host, AuthStatus expected)
        => _auth.Authorize("Bearer secret-token", origin, host, "5.5.5.5").Should().Be(expected);

    [Fact]
    public void TokenStore_CreatesUrlSafeTokenOfExpectedLengthAndPersistsIt()
    {
        var secrets = new MemorySecretStore();
        var store = new McpTokenStore(secrets);

        var token = store.GetToken();

        token.Should().MatchRegex("^[A-Za-z0-9_-]{43}$"); // 32 bytes Base64Url without padding
        secrets.Secret.Should().Be(token);
        store.GetToken().Should().Be(token);
        new McpTokenStore(secrets).GetToken().Should().Be(token);
    }

    [Fact]
    public void TokenStore_Regenerate_InvalidatesOldToken()
    {
        var store = new McpTokenStore(new MemorySecretStore());
        var auth = new McpAuthenticator(store, _time);
        var old = store.GetToken();

        var fresh = store.Regenerate();

        fresh.Should().NotBe(old);
        auth.Authorize($"Bearer {old}", null, null, "6.6.6.6").Should().Be(AuthStatus.Unauthorized);
        auth.Authorize($"Bearer {fresh}", null, null, "6.6.6.7").Should().Be(AuthStatus.Ok);
    }

    [Fact]
    public void TokenStore_TwoStoresProduceDifferentTokens()
    {
        var tokens = new HashSet<string>();
        for (var i = 0; i < 20; i++)
        {
            tokens.Add(new McpTokenStore(new MemorySecretStore()).GetToken());
        }

        tokens.Should().HaveCount(20);
    }
}
