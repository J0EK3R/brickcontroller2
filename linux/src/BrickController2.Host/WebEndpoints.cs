// WebEndpoints: session guard, login/logout pages, token regeneration and /healthz in front of the Blazor endpoints.
using System;
using System.Globalization;
using System.Net;
using System.Threading.Tasks;
using BrickController2.Web.Services;
using BrickController2.Web.Resources;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;

namespace BrickController2.Host;

/// <summary>
/// Middleware of the web UI. While the login is required only <c>/healthz</c>, <c>/login</c> and <c>/logout</c> are reachable without a valid
/// session cookie; pages, static files and the <c>/_blazor</c> circuit all need it. While it is off everything is open,
/// but the same-origin checks stay.
/// </summary>
public sealed class WebEndpoints
{
    private readonly WebAuth _auth;
    private readonly TokenStore _tokens;
    private readonly string _version;
    private readonly Action<bool> _persistRequired;
    private readonly Action<bool> _persistBlockEmbedding;
    private readonly UiLanguageSetting _language;
    private readonly Action<string> _persistLanguage;

    /// <summary>
    /// Creates the endpoint set.
    /// </summary>
    /// <param name="auth">Authenticator.</param>
    /// <param name="tokens">Token file store.</param>
    /// <param name="version">Version text for /healthz.</param>
    /// <param name="persistRequired">Stores the "login required" choice in settings.json.</param>
    /// <param name="persistBlockEmbedding">Stores the "block embedding" choice in settings.json.</param>
    /// <param name="language">Live UI language setting, changed by <c>POST /settings/language</c>.</param>
    /// <param name="persistLanguage">Stores the UI language choice in settings.json.</param>
    public WebEndpoints(WebAuth auth, TokenStore tokens, string version, Action<bool> persistRequired, Action<bool> persistBlockEmbedding,
        UiLanguageSetting language, Action<string> persistLanguage)
    {
        _language = language;
        _persistLanguage = persistLanguage;
        _persistBlockEmbedding = persistBlockEmbedding;
        _persistRequired = persistRequired;
        _auth = auth;
        _tokens = tokens;
        _version = version;
    }

    /// <summary>
    /// The session guard.
    /// </summary>
    public async Task GuardAsync(HttpContext ctx, RequestDelegate next)
    {
        var path = ctx.Request.Path.Value ?? "/";
        // the framework defaults are switched off, so these headers are the only source; they are added when the
        // response starts and thereby cover pages, static files, the login page and error answers alike
        ctx.Response.OnStarting(ApplyEmbeddingHeaders, ctx);
        switch (path)
        {
            case "/healthz":
                ctx.Response.ContentType = "application/json";
                await ctx.Response.WriteAsync($"{{\"status\":\"ok\",\"version\":\"{_version}\"}}");
                return;
            case "/login":
                await LoginAsync(ctx);
                return;
            case "/logout":
                Logout(ctx);
                return;
        }

        if (!_auth.CookieValid(ctx.Request.Cookies[WebAuth.CookieName]))
        {
            await DenyAsync(ctx);
            return;
        }

        if (path == "/settings/token/regenerate")
        {
            Regenerate(ctx);
            return;
        }

        if (path == "/settings/access")
        {
            await SwitchAccessAsync(ctx);
            return;
        }

        if (path == "/settings/embedding")
        {
            await SwitchEmbeddingAsync(ctx);
            return;
        }

        if (path == "/settings/language")
        {
            await SwitchLanguageAsync(ctx);
            return;
        }

        // CSWSH / DNS rebinding guard for the circuit: a browser supplied Origin must name this host
        if (path.StartsWith("/_blazor", StringComparison.Ordinal) && !OriginOk(ctx.Request))
        {
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        await next(ctx);
    }

    /// <summary>
    /// Pages are redirected to the login form, everything else gets 401.
    /// </summary>
    private static async Task DenyAsync(HttpContext ctx)
    {
        var wantsPage = HttpMethods.IsGet(ctx.Request.Method)
            && !ctx.Request.Path.StartsWithSegments("/_blazor")
            && !ctx.Request.Path.StartsWithSegments("/_framework")
            && !ctx.Request.Path.StartsWithSegments("/_content");
        if (wantsPage)
        {
            ctx.Response.Redirect("/login");
            return;
        }

        ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
        await ctx.Response.WriteAsync("unauthorized");
    }

    /// <summary>
    /// GET shows the form, POST checks the token and sets the cookie.
    /// </summary>
    private async Task LoginAsync(HttpContext ctx)
    {
        // without a required login (or with a valid session) there is nothing to log in to
        if (!_auth.Required || (HttpMethods.IsGet(ctx.Request.Method) && _auth.CookieValid(ctx.Request.Cookies[WebAuth.CookieName])))
        {
            ctx.Response.Redirect("/");
            return;
        }

        if (HttpMethods.IsGet(ctx.Request.Method))
        {
            await PageAsync(ctx, StatusCodes.Status200OK, null);
            return;
        }

        if (!HttpMethods.IsPost(ctx.Request.Method))
        {
            ctx.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            return;
        }

        if (!OriginOk(ctx.Request))
        {
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        var client = ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        if (_auth.IsThrottled(client))
        {
            await PageAsync(ctx, StatusCodes.Status429TooManyRequests, UiText.Key("Too many failed attempts, wait a minute."));
            return;
        }

        var form = await ctx.Request.ReadFormAsync();
        if (!_auth.TokenMatches(form["token"].ToString()))
        {
            _auth.RecordFailure(client);
            await PageAsync(ctx, StatusCodes.Status401Unauthorized, UiText.Key("Wrong token."));
            return;
        }

        SetCookie(ctx);
        ctx.Response.Redirect("/");
    }

    /// <summary>
    /// The session cookie: not readable by scripts, never sent cross-site.
    /// </summary>
    private void SetCookie(HttpContext ctx) => ctx.Response.Cookies.Append(WebAuth.CookieName, _auth.IssueCookie(), new CookieOptions
    {
        HttpOnly = true,
        SameSite = SameSiteMode.Strict,
        Path = "/",
        MaxAge = WebAuth.Lifetime,
        IsEssential = true,
    });

    /// <summary>
    /// Deletes the cookie (POST only, same-origin).
    /// </summary>
    private static void Logout(HttpContext ctx)
    {
        if (HttpMethods.IsPost(ctx.Request.Method) && OriginOk(ctx.Request))
        {
            ctx.Response.Cookies.Delete(WebAuth.CookieName, new CookieOptions { Path = "/" });
        }

        ctx.Response.Redirect("/login");
    }

    /// <summary>
    /// POST /settings/token/regenerate: new token, this browser stays logged in.
    /// </summary>
    private void Regenerate(HttpContext ctx)
    {
        if (!HttpMethods.IsPost(ctx.Request.Method))
        {
            ctx.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            return;
        }

        // a form post of our own page always carries its Origin; the strict cookie already blocks cross-site posts
        if (!ctx.Request.Headers.ContainsKey("Origin") || !OriginOk(ctx.Request) || TokenStore.IsFromEnvironment)
        {
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        _auth.SetToken(_tokens.Regenerate());
        SetCookie(ctx);
        ctx.Response.Redirect("/settings/web-access?regenerated=1");
    }

    /// <summary>
    /// POST /settings/access (form field required=true|false): switches the login on or off. Switching on gives this
    /// browser a session cookie so it is not locked out.
    /// </summary>
    private async Task SwitchAccessAsync(HttpContext ctx)
    {
        if (!HttpMethods.IsPost(ctx.Request.Method))
        {
            ctx.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            return;
        }

        // same rule as the regeneration: a form post of our own page always carries its Origin
        if (!ctx.Request.Headers.ContainsKey("Origin") || !OriginOk(ctx.Request))
        {
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        var form = await ctx.Request.ReadFormAsync();
        var required = string.Equals(form["required"].ToString(), "true", StringComparison.OrdinalIgnoreCase);
        if (required)
        {
            SetCookie(ctx); // before the switch is visible to other requests
        }

        _auth.SetRequired(required);
        _persistRequired(required);
        ctx.Response.Redirect(required ? "/settings/web-access?access=on" : "/settings/web-access?access=off");
    }

    /// <summary>
    /// POST /settings/embedding (form field block=true|false): switches the anti-embedding headers on or off. Persists
    /// first, then changes the run-time state.
    /// </summary>
    private async Task SwitchEmbeddingAsync(HttpContext ctx)
    {
        if (!HttpMethods.IsPost(ctx.Request.Method))
        {
            ctx.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            return;
        }

        // a form post of our own page always carries its Origin
        if (!ctx.Request.Headers.ContainsKey("Origin") || !OriginOk(ctx.Request))
        {
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        var form = await ctx.Request.ReadFormAsync();
        var block = string.Equals(form["block"].ToString(), "true", StringComparison.OrdinalIgnoreCase);
        _persistBlockEmbedding(block);
        _auth.SetBlockEmbedding(block);
        ctx.Response.Redirect(block ? "/settings/web-access?embedding=on" : "/settings/web-access?embedding=off");
    }

    /// <summary>
    /// POST /settings/language (form field language=system|en|de): stores the UI language. Persists first, then changes the
    /// run-time state, so a failed write leaves the old language in place. The redirect is a new page load and thereby a
    /// new Blazor circuit in the new language.
    /// </summary>
    private async Task SwitchLanguageAsync(HttpContext ctx)
    {
        if (!HttpMethods.IsPost(ctx.Request.Method))
        {
            ctx.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            return;
        }

        // a form post of our own page always carries its Origin
        if (!ctx.Request.Headers.ContainsKey("Origin") || !OriginOk(ctx.Request))
        {
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        var form = await ctx.Request.ReadFormAsync();
        var choice = form["language"].ToString();
        if (!UiLanguage.IsValid(choice))
        {
            ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        _persistLanguage(choice);
        _language.Set(choice);
        // work without a request (MCP, MQTT, background jobs) follows an explicit choice, else English
        CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.GetCultureInfo(UiLanguage.ForServer(choice));
        ctx.Response.Redirect("/settings/appearance?language=changed");
    }

    /// <summary>
    /// Adds <c>X-Frame-Options</c> and the CSP <c>frame-ancestors</c> directive while the option is on.
    /// </summary>
    private Task ApplyEmbeddingHeaders(object state)
    {
        if (_auth.BlockEmbedding)
        {
            var headers = ((HttpContext)state).Response.Headers;
            headers["X-Frame-Options"] = "SAMEORIGIN";
            headers["Content-Security-Policy"] = "frame-ancestors 'self'";
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// A browser supplied Origin must name this server.
    /// </summary>
    private static bool OriginOk(HttpRequest request)
    {
        if (!request.Headers.TryGetValue("Origin", out var origin) || origin.Count == 0)
        {
            return true;
        }

        return Uri.TryCreate(origin[0], UriKind.Absolute, out var uri)
            && string.Equals(uri.Authority, request.Host.Value, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Renders the self-contained login page in the language of the request (the request localization middleware has set
    /// the culture before the guard runs).
    /// </summary>
    /// <param name="ctx">The request.</param>
    /// <param name="status">HTTP status of the page.</param>
    /// <param name="error">English source text of the error message, or null.</param>
    private static async Task PageAsync(HttpContext ctx, int status, string? error)
    {
        var L = ctx.RequestServices.GetRequiredService<IStringLocalizer<Strings>>();
        string Html(LocalizedString text) => WebUtility.HtmlEncode(text.Value);
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "text/html; charset=utf-8";
        var message = error is null ? string.Empty : $"<p style=\"color:#cf222e\">{Html(L[error])}</p>";
        // the command is markup, the sentence around it a translated text
        var hint = Html(L["Show the token on the device with {0}.", "\u0001"])
            .Replace("\u0001", "<code>brickcontroller2 --show-token</code>", StringComparison.Ordinal);
        var language = System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
        await ctx.Response.WriteAsync($$"""
            <!DOCTYPE html><html lang="{{language}}"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
            <meta name="color-scheme" content="light dark"><title>BrickController2 - {{Html(L["Log in"])}}</title>
            <style>body{font:16px system-ui,sans-serif;max-width:340px;margin:80px auto;padding:0 12px}
            input,button{font:inherit;padding:8px;width:100%;box-sizing:border-box;margin:6px 0}
            button{background:#d9381e;color:#fff;border:0;border-radius:6px;cursor:pointer}h1{color:#d9381e;font-size:22px}</style></head>
            <body><h1>BrickController2</h1><form method="post" action="/login">
            <label for="token">{{Html(L["Access token"])}}</label><input id="token" name="token" type="password" autocomplete="current-password" autofocus>
            {{message}}<button type="submit">{{Html(L["Log in"])}}</button></form>
            <p style="color:#6a737d;font-size:13px">{{hint}}</p></body></html>
            """);
    }
}
