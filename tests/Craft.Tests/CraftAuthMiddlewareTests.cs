using System.Net;
using System.Text;
using System.Text.Json;
using Craft.Auth;
using Craft.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;

namespace Craft.Tests;

/// <summary>
/// Pins how an EasyAuth principal is rewritten for the hosted app. An app-only token must become an API
/// client (idp "aad", name = app id, no allowedUsers lookup); a signed-in user must be authorised against
/// allowedUsers and keep its own identity even when the token names the app it signed in through. Both
/// keep the token's claims. Getting the split wrong either locks out every API client or runs a user as
/// an app.
/// </summary>
public class CraftAuthMiddlewareTests
{
    private const string OidClaim = "http://schemas.microsoft.com/identity/claims/objectidentifier";
    private static readonly string[] AdminRoles = ["admin"];
    private static readonly string?[] UserIdentifiers = ["a@b.com", "user-oid"];

    private static string EasyAuthHeader(params (string Typ, string Val)[] claims)
    {
        var items = string.Join(",", claims.Select(c => $$"""{"typ":"{{c.Typ}}","val":"{{c.Val}}"}"""));
        return Convert.ToBase64String(Encoding.UTF8.GetBytes($$"""{"auth_typ":"aad","claims":[{{items}}]}"""));
    }

    private static DefaultHttpContext Request(string principalHeader)
    {
        var context = new DefaultHttpContext();
        context.Request.Headers["x-ms-client-principal"] = principalHeader;
        context.Request.Headers["x-ms-client-principal-idp"] = "aad";
        context.Response.Body = new MemoryStream();
        return context;
    }

    private sealed class RoleLookup(string[]? roles)
    {
        public List<string?[]> Calls { get; } = [];
        public List<EasyAuthClaims> Claims { get; } = [];

        public Task<string[]?> Resolve(IEnumerable<string?> ids, EasyAuthClaims claims)
        {
            Calls.Add([.. ids]);
            Claims.Add(claims);
            return Task.FromResult(roles);
        }
    }

    private static async Task<bool> Normalise(HttpContext context, RoleLookup lookup) =>
        await CraftAuthMiddleware.TryNormalisePrincipalAsync(
            context, lookup.Resolve, NullLogger.Instance, context.Request.Headers["x-ms-client-principal"].ToString());

    private static JsonElement Principal(HttpContext context)
    {
        using var document = EasyAuthPrincipal.Decode(context.Request.Headers["x-ms-client-principal"].ToString());
        return document.RootElement.Clone();
    }

    private static string? Claim(JsonElement principal, string typ) =>
        principal.GetProperty("claims").EnumerateArray()
            .Where(c => c.GetProperty("typ").GetString() == typ)
            .Select(c => c.GetProperty("val").GetString())
            .FirstOrDefault();

    [Fact]
    public async Task SignedInUser_HandsTheTokensTenantAndAppRolesToTheLookup()
    {
        // The lookup can only judge an app role against the tenant that issued it.
        var lookup = new RoleLookup(AdminRoles);
        var context = Request(EasyAuthHeader(
            ("upn", "a@b.com"), (OidClaim, "user-oid"),
            ("http://schemas.microsoft.com/identity/claims/tenantid", "tenant-1"), ("roles", "editor")));

        Assert.True(await Normalise(context, lookup));

        var claims = Assert.Single(lookup.Claims);
        Assert.Equal("tenant-1", claims.TenantId);
        Assert.Equal(["editor"], claims.Roles!);
    }

    [Fact]
    public async Task AppOnlyToken_BecomesAnApiClient()
    {
        var lookup = new RoleLookup(AdminRoles);
        var context = Request(EasyAuthHeader(("appid", "app-1"), (OidClaim, "sp-oid"), ("idtyp", "app"), ("azpacr", "1")));

        Assert.True(await Normalise(context, lookup));

        Assert.Equal("aad", context.Request.Headers["x-ms-client-principal-idp"].ToString());
        Assert.Equal("app-1", context.Request.Headers["x-ms-client-principal-name"].ToString());
        var principal = Principal(context);
        Assert.Equal("app-1", principal.GetProperty("userDetails").GetString());
        Assert.Equal("sp-oid", principal.GetProperty("userId").GetString());
        Assert.Equal(0, principal.GetProperty("userRoles").GetArrayLength());
        Assert.Equal("1", Claim(principal, "azpacr"));
        Assert.Empty(lookup.Calls);   // an API client is never looked up in allowedUsers
    }

    [Fact]
    public async Task ClientIdOnlyAccessToken_BecomesAnApiClient()
    {
        // The claims a Zitadel client-credentials JWT reaches Craft with: RFC 9068 client_id, no azp or idtyp.
        var lookup = new RoleLookup(AdminRoles);
        var context = Request(EasyAuthHeader(
            ("http://schemas.xmlsoap.org/ws/2005/05/identity/claims/nameidentifier", "402010024374739503"),
            ("aud", "402010003789095471"), ("client_id", "api-client-1")));
        context.Request.Headers["x-ms-client-principal-idp"] = "zitadelapi";

        Assert.True(await Normalise(context, lookup));

        Assert.Equal("aad", context.Request.Headers["x-ms-client-principal-idp"].ToString());
        Assert.Equal("api-client-1", context.Request.Headers["x-ms-client-principal-name"].ToString());
        Assert.Equal("402010024374739503", Principal(context).GetProperty("userId").GetString());
        Assert.Equal("zitadelapi", Principal(context).GetProperty("identityProvider").GetString());
        Assert.True(CallerClassifier.IsApiClient(context));
        Assert.Empty(lookup.Calls);
    }

    private const string SubClaim = "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/nameidentifier";

    [Theory]
    [InlineData("true", "a@b.com")]
    [InlineData("false", "user-sub")]
    public async Task OidcUserWithoutUsername_IsNamedByVerifiedEmailElseSub(string verified, string expectedName)
    {
        var lookup = new RoleLookup(AdminRoles);
        var context = Request(EasyAuthHeader(
            (SubClaim, "user-sub"), ("http://schemas.xmlsoap.org/ws/2005/05/identity/claims/emailaddress", "a@b.com"),
            ("email_verified", verified), ("nonce", "n-1"), ("azp", "client-1"), ("client_id", "client-1")));
        context.Request.Headers["x-ms-client-principal-idp"] = "zitadel";

        Assert.True(await Normalise(context, lookup));

        Assert.Equal("azureStaticWebApps", context.Request.Headers["x-ms-client-principal-idp"].ToString());
        Assert.Equal(expectedName, context.Request.Headers["x-ms-client-principal-name"].ToString());
        var principal = Principal(context);
        Assert.Equal("user-sub", principal.GetProperty("userId").GetString());
        Assert.Equal(expectedName, principal.GetProperty("userDetails").GetString());
        Assert.Equal(new string?[] { expectedName, "user-sub" }, Assert.Single(lookup.Calls));
        Assert.False(CallerClassifier.IsApiClient(context));
    }

    [Fact]
    public async Task EntraUser_KeepsUpnAndOid_OverSubAndEmail()
    {
        var lookup = new RoleLookup(AdminRoles);
        var context = Request(EasyAuthHeader(
            (SubClaim, "pairwise-sub"), ("upn", "a@b.com"), (OidClaim, "user-oid"),
            ("http://schemas.xmlsoap.org/ws/2005/05/identity/claims/emailaddress", "other@b.com"), ("nonce", "n-1")));

        Assert.True(await Normalise(context, lookup));

        var principal = Principal(context);
        Assert.Equal("a@b.com", principal.GetProperty("userDetails").GetString());
        Assert.Equal("user-oid", principal.GetProperty("userId").GetString());
        Assert.Equal(UserIdentifiers, Assert.Single(lookup.Calls));
    }

    [Fact]
    public async Task SignedInUser_IsAuthorisedAndKeepsItsOwnIdentity()
    {
        var lookup = new RoleLookup(AdminRoles);
        var context = Request(EasyAuthHeader(
            ("upn", "a@b.com"), (OidClaim, "user-oid"), ("azp", "client-abc"), ("scp", "user_impersonation")));

        Assert.True(await Normalise(context, lookup));

        // The token names the app the user signed in through, but the caller is the user, not that app.
        Assert.Equal("azureStaticWebApps", context.Request.Headers["x-ms-client-principal-idp"].ToString());
        Assert.Equal("a@b.com", context.Request.Headers["x-ms-client-principal-name"].ToString());
        var principal = Principal(context);
        Assert.Equal("a@b.com", principal.GetProperty("userDetails").GetString());
        Assert.Equal("user-oid", principal.GetProperty("userId").GetString());
        Assert.Equal("admin", principal.GetProperty("userRoles")[0].GetString());
        Assert.Equal("client-abc", Claim(principal, "azp"));
        Assert.Equal("user_impersonation", Claim(principal, "scp"));
        Assert.Equal(UserIdentifiers, Assert.Single(lookup.Calls));
    }

    [Fact]
    public async Task UserNotInAllowedUsers_IsRejectedAndThePrincipalStripped()
    {
        var context = Request(EasyAuthHeader(("upn", "a@b.com"), ("azp", "client-abc")));

        Assert.False(await Normalise(context, new RoleLookup(null)));

        Assert.Equal(StatusCodes.Status401Unauthorized, context.Response.StatusCode);
        Assert.False(context.Request.Headers.ContainsKey("x-ms-client-principal"));
    }

    [Fact]
    public async Task NormalisedPrincipal_PassesThroughUntouched()
    {
        var normalised = EasyAuthPrincipal.EncodeNormalised(
            JsonDocument.Parse("""{"claims":[{"typ":"upn","val":"a@b.com"}]}""").RootElement,
            "aad", "user-oid", "a@b.com", AdminRoles);
        var lookup = new RoleLookup(null);
        var context = Request(normalised);

        Assert.True(await Normalise(context, lookup));

        Assert.Equal(normalised, context.Request.Headers["x-ms-client-principal"].ToString());
        Assert.Empty(lookup.Calls);
    }

    [Fact]
    public async Task PrincipalWithNoIdentity_PassesThroughUntouched()
    {
        var header = EasyAuthHeader(("scp", "user_impersonation"));
        var lookup = new RoleLookup(AdminRoles);
        var context = Request(header);

        Assert.True(await Normalise(context, lookup));

        Assert.Equal(header, context.Request.Headers["x-ms-client-principal"].ToString());
        Assert.Empty(lookup.Calls);
    }

    [Fact]
    public async Task UnparseablePrincipal_PassesThroughUntouched()
    {
        var context = Request("not-base64!!");

        Assert.True(await Normalise(context, new RoleLookup(AdminRoles)));

        Assert.Equal("not-base64!!", context.Request.Headers["x-ms-client-principal"].ToString());
    }

    // The container's site-bridge address as App Service gives it (measured: EasyAuth connects from .5)
    private const string ContainerAddress = "169.254.132.4";

    private static DefaultHttpContext FromPeer(string peer, string local = ContainerAddress)
    {
        var context = Request(EasyAuthHeader(("upn", "a@b.com")));
        context.Request.Headers["x-ms-client-principal-name"] = "a@b.com";
        context.Request.Headers["x-ms-client-principal-id"] = "user-oid";
        context.Connection.RemoteIpAddress = IPAddress.Parse(peer);
        context.Connection.LocalIpAddress = IPAddress.Parse(local);
        return context;
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("127.1.2.3")]
    [InlineData("::1")]
    [InlineData("::ffff:127.0.0.1")]
    public void LoopbackPrincipal_IsDroppedOutsideDevelopment(string peer)
    {
        // A request from inside the container never went through EasyAuth, so its principal is the caller's own.
        var context = FromPeer(peer);

        Assert.True(CraftAuthMiddleware.DropLocalPrincipal(context, isDevelopment: false));
        Assert.DoesNotContain(context.Request.Headers.Keys, k => k.StartsWith("x-ms-client-principal", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("169.254.132.4", "169.254.132.4")]                   // the container calling its own address or hostname
    [InlineData("::ffff:169.254.132.4", "::ffff:169.254.132.4")]
    [InlineData("::ffff:169.254.132.4", "169.254.132.4")]
    public void SelfConnectionPrincipal_IsDroppedOutsideDevelopment(string peer, string local)
    {
        var context = FromPeer(peer, local);

        Assert.True(CraftAuthMiddleware.DropLocalPrincipal(context, isDevelopment: false));
        Assert.DoesNotContain(context.Request.Headers.Keys, k => k.StartsWith("x-ms-client-principal", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("169.254.132.5", false)]  // the App Service auth container, on the site bridge
    [InlineData("172.18.0.5", false)]     // a sibling container, e.g. the local EasyAuth simulator
    [InlineData("127.0.0.1", true)]       // local dev keeps forging principals to test roles
    public void PrincipalIsKept_FromTheFrontEndAndInDevelopment(string peer, bool isDevelopment)
    {
        var context = FromPeer(peer);

        Assert.False(CraftAuthMiddleware.DropLocalPrincipal(context, isDevelopment));
        Assert.Equal(4, context.Request.Headers.Keys.Count(k => k.StartsWith("x-ms-client-principal", StringComparison.OrdinalIgnoreCase)));
    }

    [Fact]
    public void LoopbackWithoutAPrincipal_ReportsNothingDropped()
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Loopback;

        Assert.False(CraftAuthMiddleware.DropLocalPrincipal(context, isDevelopment: false));
    }
}
