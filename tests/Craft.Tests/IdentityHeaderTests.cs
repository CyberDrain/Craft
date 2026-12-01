using System.Net;
using System.Text;
using System.Text.Json;
using Craft.Auth;
using Craft.Configuration;
using Craft.Hosting;
using Craft.Hosting.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Craft.Tests;

/// <summary>
/// Pins <see cref="AuthSettings.IdentityHeader"/>. By default only the EasyAuth principal is trusted, exactly as before.
/// Named as a JWT header, the token an authenticating proxy validated becomes the principal through the same claim
/// rules as an EasyAuth principal, and a caller's own principal headers are dropped.
/// </summary>
public class IdentityHeaderTests
{
    private const string UserToken = """{"sub":"user-sub","preferred_username":"alice","nonce":"n"}""";
    private static readonly string[] AdminRoles = ["admin"];
    private static readonly string[] SuperAdmin = ["superadmin"];

    private static string Jwt(string payloadJson)
    {
        static string B64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return $"{B64("""{"alg":"RS256"}""")}.{B64(payloadJson)}.signature";
    }

    private static string Bearer(string payloadJson) => "Bearer " + Jwt(payloadJson);

    private static EasyAuthClaims ClaimsOf(string payloadJson)
    {
        var header = EasyAuthPrincipal.FromBearerToken(Bearer(payloadJson));
        Assert.NotNull(header);
        using var document = EasyAuthPrincipal.Decode(header);
        Assert.True(EasyAuthPrincipal.NeedsTransform(document.RootElement));
        return EasyAuthPrincipal.ExtractClaims(document.RootElement);
    }

    private static string Forged => EasyAuthPrincipal.Encode(new
    {
        identityProvider = "aad",
        userId = "x",
        userDetails = "evil@x",
        userRoles = SuperAdmin,
    });

    private static async Task<WebApplication> StartAsync(string? identityHeader = null)
    {
        var settings = new CraftSettings();
        if (identityHeader is not null) settings.Auth.IdentityHeader = identityHeader;
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        var app = builder.Build();
        app.UseCraftAuth(settings, new AuthService(NullLogger<AuthService>.Instance, new ConfigurationBuilder().Build(), settings, new MemoryTableStore()), NullLogger.Instance);
        app.MapCraftAuthEndpoints(settings, NullLogger.Instance, meIsNative: true);
        app.MapGet("/api/echo", (HttpContext context) => Results.Json(new
        {
            principal = context.Request.Headers["x-ms-client-principal"].ToString(),
            idp = context.Request.Headers["x-ms-client-principal-idp"].ToString(),
        }));
        await app.StartAsync();
        return app;
    }

    private static async Task<JsonElement> EchoAsync(HttpClient client, params (string Name, string Value)[] headers)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/echo");
        foreach (var (name, value) in headers) request.Headers.TryAddWithoutValidation(name, value);
        using var response = await client.SendAsync(request);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.Clone();
    }

    private static string? UserDetails(JsonElement echo)
    {
        var header = echo.GetProperty("principal").GetString();
        if (string.IsNullOrEmpty(header)) return null;
        using var principal = EasyAuthPrincipal.Decode(header);
        return principal.RootElement.TryGetProperty("userDetails", out var details) ? details.GetString() : null;
    }

    [Fact]
    public void IdentityHeader_DefaultsToTheEasyAuthPrincipal()
    {
        var auth = new AuthSettings();

        Assert.Equal("x-ms-client-principal", auth.IdentityHeader);
        Assert.False(auth.IdentityFromJwt);
        Assert.False(new AuthSettings { IdentityHeader = "X-MS-CLIENT-PRINCIPAL" }.IdentityFromJwt);
        Assert.False(new AuthSettings { IdentityHeader = "" }.IdentityFromJwt);
        Assert.True(new AuthSettings { IdentityHeader = "Authorization" }.IdentityFromJwt);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Basic dXNlcjpwYXNz")]
    [InlineData("Bearer opaque-token")]
    [InlineData("Bearer a.!!!.c")]
    [InlineData("Bearer YQ.YQ.YQ")]
    public void NonJwtValue_YieldsNoPrincipal(string? value) =>
        Assert.Null(EasyAuthPrincipal.FromBearerToken(value));

    [Fact]
    public void BareJwt_IsAccepted_ForPlatformHeaders() =>
        Assert.NotNull(EasyAuthPrincipal.FromBearerToken(Jwt("""{"sub":"s-1"}""")));

    [Fact]
    public void EntraAccessToken_KeepsEntraPrecedence()
    {
        var claims = ClaimsOf("""
            {"oid":"user-oid","sub":"pairwise","upn":"a@b.com","tid":"tenant-1","roles":["editor","viewer"],"azp":"client-1"}
            """);

        Assert.Equal("a@b.com", claims.Upn);
        Assert.Equal("user-oid", claims.ObjectId);
        Assert.Equal("tenant-1", claims.TenantId);
        Assert.Equal(["editor", "viewer"], claims.Roles!);
        Assert.False(claims.IsAppOnly);
    }

    [Fact]
    public void ClientCredentialsToken_IsAnApp()
    {
        var claims = ClaimsOf("""{"sub":"402022028992903685","aud":["402022027331959301"],"client_id":"api-client-1","exp":1796161089}""");

        Assert.True(claims.IsAppOnly);
        Assert.Equal("api-client-1", claims.AppId);
        Assert.Equal("402022028992903685", claims.ObjectId);
    }

    [Fact]
    public void IdToken_IsAUser_WithItsVerifiedEmail()
    {
        // email_verified is a JSON boolean in a raw JWT, not EasyAuth's string.
        var claims = ClaimsOf("""
            {"sub":"user-sub","nonce":"n-1","azp":"client-1","client_id":"client-1","email":"a@b.com","email_verified":true}
            """);

        Assert.False(claims.IsAppOnly);
        Assert.Equal("a@b.com", claims.Email);
        Assert.Equal("user-sub", claims.ObjectId);
    }

    [Fact]
    public void RemovePrincipalHeaders_DropsEveryPrincipalHeader()
    {
        var context = new DefaultHttpContext();
        context.Request.Headers["x-ms-client-principal"] = "forged";
        context.Request.Headers["X-MS-CLIENT-PRINCIPAL-IDP"] = "aad";
        context.Request.Headers["x-ms-client-principal-name"] = "evil";
        context.Request.Headers.Authorization = "Bearer keep";

        Assert.True(CraftAuthMiddleware.RemovePrincipalHeaders(context));
        Assert.Single(context.Request.Headers);
        Assert.False(CraftAuthMiddleware.RemovePrincipalHeaders(context));
    }

    [Theory]
    [InlineData("/dashboard?tab=1", "/dashboard?tab=1")]
    [InlineData("/", "/")]
    [InlineData(null, "/")]
    [InlineData("", "/")]
    [InlineData("//evil.example", "/")]
    [InlineData("/\\evil.example", "/")]
    [InlineData("https://evil.example/", "/")]
    [InlineData("dashboard", "/")]
    public void LoginAndLogoutRedirects_StayOnThisSite(string? target, string expected) =>
        Assert.Equal(expected, AuthEndpoints.LocalPathOrRoot(target));

    [Fact]
    public void ResolvedPrincipal_ReportsTheNormalisedFields()
    {
        var context = new DefaultHttpContext();
        context.Request.Headers["x-ms-client-principal"] = EasyAuthPrincipal.Encode(new
        {
            identityProvider = "oidc",
            userId = "user-sub",
            userDetails = "alice",
            userRoles = AdminRoles,
            claims = new[] { new { typ = "sub", val = "user-sub" } },
        });

        var principal = AuthEndpoints.ResolvedPrincipal(context);

        Assert.NotNull(principal);
        Assert.Equal("alice", principal.Value.GetProperty("userDetails").GetString());
        Assert.Equal("user-sub", principal.Value.GetProperty("userId").GetString());
        Assert.Equal("admin", principal.Value.GetProperty("userRoles")[0].GetString());
        Assert.False(principal.Value.TryGetProperty("claims", out _));
    }

    [Fact]
    public void ResolvedPrincipal_IsNullForAnonymousOrUnrecognisedCallers()
    {
        var anonymous = new DefaultHttpContext();
        var unrecognised = new DefaultHttpContext();
        unrecognised.Request.Headers["x-ms-client-principal"] =
            EasyAuthPrincipal.FromBearerToken(Bearer("""{"iss":"https://idp.example"}"""));

        Assert.Null(AuthEndpoints.ResolvedPrincipal(anonymous));
        Assert.Null(AuthEndpoints.ResolvedPrincipal(unrecognised));
    }

    [Fact]
    public async Task Default_TrustsOnlyTheEasyAuthPrincipal_NeverABearerToken()
    {
        await using var app = await StartAsync();
        using var client = app.GetTestClient();

        Assert.Null(UserDetails(await EchoAsync(client, ("Authorization", Bearer(UserToken)))));
        Assert.Equal("evil@x", UserDetails(await EchoAsync(client, ("x-ms-client-principal", Forged))));   // EasyAuth's job to strip
    }

    [Fact]
    public async Task JwtIdentityHeader_BuildsThePrincipalFromTheToken()
    {
        await using var app = await StartAsync("Authorization");
        using var client = app.GetTestClient();

        var echo = await EchoAsync(client, ("Authorization", Bearer(UserToken)));

        using var principal = EasyAuthPrincipal.Decode(echo.GetProperty("principal").GetString()!);
        Assert.Equal("alice", principal.RootElement.GetProperty("userDetails").GetString());
        Assert.Equal("user-sub", principal.RootElement.GetProperty("userId").GetString());
        Assert.Equal("azureStaticWebApps", echo.GetProperty("idp").GetString());
    }

    [Fact]
    public async Task JwtIdentityHeader_DropsACallersPrincipalHeaders()
    {
        await using var app = await StartAsync("Authorization");
        using var client = app.GetTestClient();

        Assert.Null(UserDetails(await EchoAsync(client, ("x-ms-client-principal", Forged))));
        Assert.Equal("alice", UserDetails(await EchoAsync(client, ("x-ms-client-principal", Forged), ("Authorization", Bearer(UserToken)))));
    }

    [Fact]
    public async Task PlatformIdentityHeader_CarryingABareJwt_IsRead()
    {
        await using var app = await StartAsync("X-Platform-Jwt");
        using var client = app.GetTestClient();

        var echo = await EchoAsync(client, ("X-Platform-Jwt", Jwt("""{"sub":"s-1","client_id":"svc"}""")), ("Authorization", Bearer(UserToken)));

        Assert.Equal("aad", echo.GetProperty("idp").GetString());   // the configured header, not Authorization
    }

    [Fact]
    public async Task AuthRoutes_ServeThePrincipal_AndRedirectLocally()
    {
        await using var app = await StartAsync("Authorization");
        using var client = app.GetTestClient();

        using var me = new HttpRequestMessage(HttpMethod.Get, "/.auth/me");
        me.Headers.TryAddWithoutValidation("Authorization", Bearer(UserToken));
        using var meResponse = await client.SendAsync(me);
        Assert.Contains("\"userDetails\":\"alice\"", await meResponse.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Contains("\"clientPrincipal\":null", await client.GetStringAsync("/.auth/me"), StringComparison.Ordinal);

        using var login = await client.GetAsync("/.auth/login/aad?post_login_redirect_uri=//evil.example");
        Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
        Assert.Equal("/", login.Headers.Location!.OriginalString);

        using var logout = await client.GetAsync("/.auth/logout?post_logout_redirect_uri=/bye");
        Assert.Equal("/oauth2/sign_out?rd=%2Fbye", logout.Headers.Location!.OriginalString);
    }
}
