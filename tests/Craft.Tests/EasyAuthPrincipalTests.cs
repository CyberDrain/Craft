using System.Text;
using System.Text.Json;
using Craft.Auth;

namespace Craft.Tests;

/// <summary>
/// Claim extraction decides whether a caller is treated as a signed-in user (checked against the
/// allowedUsers table) or a service principal (not checked). A mistake here either locks out every API
/// client or lets an unlisted user through, so it is worth pinning down precisely.
/// </summary>
public class EasyAuthPrincipalTests
{
    private static JsonElement Principal(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static JsonElement WithClaims(params (string Typ, string Val)[] claims)
    {
        var items = string.Join(",", claims.Select(c =>
            $$"""{"typ":"{{c.Typ}}","val":"{{c.Val}}"}"""));
        return Principal($$"""{"claims":[{{items}}]}""");
    }

    [Theory]
    [InlineData("/_next/static/chunk.js")]
    [InlineData("/assets/logo.svg")]
    [InlineData("/.auth/me")]
    [InlineData("/favicon.ico")]
    public void StaticAndAuthPaths_SkipInjection(string path)
    {
        // Keeps an allowedUsers table lookup off the static asset path.
        Assert.True(EasyAuthPrincipal.ShouldSkipInjection(path));
    }

    [Theory]
    [InlineData("/api/ListUsers")]
    [InlineData("/dashboard")]
    [InlineData("/")]
    public void ApplicationPaths_GetInjection(string path) =>
        Assert.False(EasyAuthPrincipal.ShouldSkipInjection(path));

    [Fact]
    public void EasyAuthFormat_NeedsTransform()
    {
        Assert.True(EasyAuthPrincipal.NeedsTransform(Principal("""{"claims":[]}""")));
    }

    [Fact]
    public void SwaFormat_PassesThroughUntouched()
    {
        // A principal carrying userRoles came from the trusted front end — EasyAuth strips inbound
        // principal headers upstream, so it cannot have been supplied by the caller.
        Assert.False(EasyAuthPrincipal.NeedsTransform(
            Principal("""{"userRoles":["admin"],"userDetails":"a@b.com"}""")));
        Assert.False(EasyAuthPrincipal.NeedsTransform(
            Principal("""{"claims":[],"userRoles":["admin"]}""")));
    }

    [Fact]
    public void UpnClaim_IsExtracted()
    {
        var claims = EasyAuthPrincipal.ExtractClaims(WithClaims(
            ("http://schemas.xmlsoap.org/ws/2005/05/identity/claims/upn", "user@contoso.com"),
            ("http://schemas.microsoft.com/identity/claims/objectidentifier", "oid-123")));

        Assert.Equal("user@contoso.com", claims.Upn);
        Assert.Equal("oid-123", claims.ObjectId);
        Assert.False(claims.IsAppOnly);
    }

    [Fact]
    public void ShortFormUpnClaim_IsAlsoAccepted()
    {
        var claims = EasyAuthPrincipal.ExtractClaims(WithClaims(("upn", "user@contoso.com")));
        Assert.Equal("user@contoso.com", claims.Upn);
    }

    [Fact]
    public void AuthoritativeUpn_BeatsPreferredUsername()
    {
        // preferred_username is user-changeable and not guaranteed unique, so it must never override a
        // real upn claim — authorization is keyed on the result.
        var claims = EasyAuthPrincipal.ExtractClaims(WithClaims(
            ("preferred_username", "alias@contoso.com"),
            ("upn", "real@contoso.com")));

        Assert.Equal("real@contoso.com", claims.Upn);
    }

    [Fact]
    public void PreferredUsername_IsUsedOnlyWhenNoUpnPresent()
    {
        var claims = EasyAuthPrincipal.ExtractClaims(WithClaims(("preferred_username", "alias@contoso.com")));
        Assert.Equal("alias@contoso.com", claims.Upn);
    }

    [Theory]
    [InlineData("appid")]
    [InlineData("azp")]
    [InlineData("client_id")]
    public void AppOnlyToken_IsDetectedFromTheClientIdClaim(string claimType)
    {
        var claims = EasyAuthPrincipal.ExtractClaims(WithClaims((claimType, "client-abc")));

        Assert.Null(claims.Upn);
        Assert.Equal("client-abc", claims.AppId);
        Assert.True(claims.IsAppOnly);
    }

    [Fact]
    public void AppOnlyToken_IsDetectedFromIdtyp()
    {
        var claims = EasyAuthPrincipal.ExtractClaims(WithClaims(("idtyp", "APP")));
        Assert.True(claims.IsAppOnly);   // comparison is case-insensitive
    }

    [Fact]
    public void TokenWithBothUpnAndAppId_IsTreatedAsAUser()
    {
        // An on-behalf-of token carries both. Treating it as app-only would skip the allowedUsers
        // check for a real human — the presence of a UPN must win.
        var claims = EasyAuthPrincipal.ExtractClaims(WithClaims(
            ("upn", "user@contoso.com"),
            ("appid", "client-abc")));

        Assert.False(claims.IsAppOnly);
        Assert.Equal("user@contoso.com", claims.Upn);
    }

    private const string SubClaim = "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/nameidentifier";
    private const string EmailClaim = "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/emailaddress";
    private const string OidClaim = "http://schemas.microsoft.com/identity/claims/objectidentifier";

    [Theory]
    [InlineData(SubClaim)]
    [InlineData("sub")]
    public void Sub_IsTheStableIdWhenNoEntraOrGithubIdExists(string claimType)
    {
        var claims = EasyAuthPrincipal.ExtractClaims(WithClaims((claimType, "402010017680630319")));

        Assert.Equal("402010017680630319", claims.ObjectId);
    }

    [Fact]
    public void EntraOid_BeatsSub_WhicheverComesFirst()
    {
        // An Entra token carries both; its sub is pairwise per app, the oid is the user.
        var claims = EasyAuthPrincipal.ExtractClaims(WithClaims((SubClaim, "pairwise-sub"), (OidClaim, "user-oid")));

        Assert.Equal("user-oid", claims.ObjectId);
    }

    [Fact]
    public void GithubId_BeatsSub_WhicheverComesFirst()
    {
        var claims = EasyAuthPrincipal.ExtractClaims(WithClaims((SubClaim, "other"), ("urn:github:id", "12345")));

        Assert.Equal("12345", claims.ObjectId);
    }

    [Theory]
    [InlineData("true")]
    [InlineData("True")]
    public void VerifiedEmail_IsExtracted(string verified)
    {
        var claims = EasyAuthPrincipal.ExtractClaims(WithClaims((EmailClaim, "a@b.com"), ("email_verified", verified)));

        Assert.Equal("a@b.com", claims.Email);
    }

    [Theory]
    [InlineData("false")]
    [InlineData(null)]
    public void UnverifiedEmail_IsDropped(string? verified)
    {
        // allowedUsers rows are keyed on the name, so an address anyone can register must not become it.
        var claims = EasyAuthPrincipal.ExtractClaims(verified is null
            ? WithClaims(("email", "a@b.com"))
            : WithClaims(("email", "a@b.com"), ("email_verified", verified)));

        Assert.Null(claims.Email);
    }

    [Fact]
    public void IdTokenNamingItsClient_IsAUser()
    {
        // An OIDC ID token carries a nonce and often azp/client_id; without a username it must still be a user.
        var claims = EasyAuthPrincipal.ExtractClaims(WithClaims(
            (SubClaim, "user-sub"), ("nonce", "n-1"), ("azp", "client-1"), ("client_id", "client-1")));

        Assert.True(claims.IsIdToken);
        Assert.False(claims.IsAppOnly);
    }

    [Theory]
    [InlineData("scp")]
    [InlineData("http://schemas.microsoft.com/identity/claims/scope")]
    public void DelegatedTokenWithoutUsername_IsAUser(string scopeClaim)
    {
        // A delegated token with no upn or preferred_username must never take the API client's role.
        var claims = EasyAuthPrincipal.ExtractClaims(WithClaims(
            (SubClaim, "user-sub"), ("appid", "client-1"), (scopeClaim, "user_impersonation")));

        Assert.True(claims.IsDelegated);
        Assert.False(claims.IsAppOnly);
    }

    [Fact]
    public void EmptyClaimValues_AreNormalisedToNull()
    {
        var claims = EasyAuthPrincipal.ExtractClaims(WithClaims(("upn", ""), ("appid", "")));

        Assert.Null(claims.Upn);
        Assert.Null(claims.AppId);
        Assert.False(claims.IsAppOnly);   // no UPN, but no positive app evidence either
    }

    [Fact]
    public void MissingOrMalformedClaimsArray_DoesNotThrow()
    {
        Assert.Null(EasyAuthPrincipal.ExtractClaims(Principal("""{}""")).Upn);
        Assert.Null(EasyAuthPrincipal.ExtractClaims(Principal("""{"claims":"nope"}""")).Upn);
        Assert.Null(EasyAuthPrincipal.ExtractClaims(Principal("""{"claims":[{"val":"orphan"}]}""")).Upn);
    }

    [Theory]
    [InlineData("tid", "roles")]
    [InlineData("http://schemas.microsoft.com/identity/claims/tenantid", "http://schemas.microsoft.com/ws/2008/06/identity/claims/role")]
    public void TenantAndAppRoles_AreExtracted(string tidType, string roleType)
    {
        // EasyAuth emits one claim per app role, under the short or the mapped claim type.
        var claims = EasyAuthPrincipal.ExtractClaims(WithClaims(
            ("upn", "a@b.com"), (tidType, "tenant-1"), (roleType, "editor"), (roleType, "readonly"), (roleType, "")));

        Assert.Equal("tenant-1", claims.TenantId);
        Assert.Equal(["editor", "readonly"], claims.Roles!);
    }

    [Fact]
    public void NoRolesClaim_LeavesRolesNull() =>
        Assert.Null(EasyAuthPrincipal.ExtractClaims(WithClaims(("upn", "a@b.com"))).Roles);

    [Fact]
    public void GitHubLoginAndId_AreExtracted()
    {
        // A GitHub principal carries no UPN. App Service emits the login (the Sponsors key) on
        // urn:github:login and the numeric id on urn:github:id; the id is reused as the object id so
        // it surfaces as userId. Observed on the test deployment 2026-09-09.
        var claims = EasyAuthPrincipal.ExtractClaims(WithClaims(
            ("urn:github:login", "octocat"),
            ("urn:github:id", "583231")));

        Assert.Null(claims.Upn);
        Assert.Equal("octocat", claims.Login);
        Assert.Equal("583231", claims.ObjectId);
        Assert.False(claims.IsAppOnly);   // a login is an interactive user, not a service principal
    }

    [Fact]
    public void GitHubLogin_NeverLeaksIntoUpn()
    {
        // The login must stay in Login and never populate Upn — the two are authorised differently
        // and a login is not a UPN.
        var claims = EasyAuthPrincipal.ExtractClaims(WithClaims(("urn:github:login", "octocat")));
        Assert.Null(claims.Upn);
        Assert.Equal("octocat", claims.Login);
    }

    [Fact]
    public void UpnWins_WhenAPrincipalSomehowCarriesBothUpnAndLogin()
    {
        var claims = EasyAuthPrincipal.ExtractClaims(WithClaims(
            ("upn", "real@contoso.com"),
            ("urn:github:login", "octocat")));

        Assert.Equal("real@contoso.com", claims.Upn);
        Assert.Equal("octocat", claims.Login);
    }

    [Fact]
    public void IdentityProviderHeader_WinsOverAuthTyp()
    {
        var root = Principal("""{"auth_typ":"from-principal"}""");
        Assert.Equal("from-header", EasyAuthPrincipal.ResolveIdentityProvider("from-header", root));
        Assert.Equal("from-principal", EasyAuthPrincipal.ResolveIdentityProvider("", root));
        Assert.Equal("", EasyAuthPrincipal.ResolveIdentityProvider(null, Principal("{}")));
    }

    private static readonly string[] AdminRole = ["admin"];

    [Fact]
    public void EncodeAndDecode_RoundTrip()
    {
        var encoded = EasyAuthPrincipal.Encode(new { userDetails = "user@contoso.com", userRoles = AdminRole });

        // Must be the base64-of-JSON shape the platform uses, since the hosted app decodes it the same way.
        var decodedJson = Encoding.UTF8.GetString(Convert.FromBase64String(encoded));
        Assert.Contains("user@contoso.com", decodedJson, StringComparison.Ordinal);

        using var document = EasyAuthPrincipal.Decode(encoded);
        Assert.Equal("user@contoso.com", document.RootElement.GetProperty("userDetails").GetString());
    }

    [Fact]
    public void Decode_RejectsGarbage()
    {
        // The middleware catches this and passes the request through as anonymous rather than 500ing.
        Assert.ThrowsAny<FormatException>(() => EasyAuthPrincipal.Decode("not-base64!!"));
    }

    [Fact]
    public void Normalised_KeepsTheTokenClaims()
    {
        // The hosted app reads claims beyond the identity (e.g. azp, the app a user signed in through).
        var source = WithClaims(("upn", "a@b.com"), ("azp", "client-abc"), ("scp", "user_impersonation"));

        using var result = EasyAuthPrincipal.Decode(
            EasyAuthPrincipal.EncodeNormalised(source, "aad", "oid-1", "a@b.com", AdminRole));
        var root = result.RootElement;

        Assert.Equal("a@b.com", root.GetProperty("userDetails").GetString());
        Assert.Equal("admin", root.GetProperty("userRoles")[0].GetString());
        Assert.Equal(source.GetProperty("claims").GetRawText(), root.GetProperty("claims").GetRawText());
        Assert.Equal("client-abc", EasyAuthPrincipal.ExtractClaims(root).AppId);
    }

    [Fact]
    public void Normalised_IsNeverTransformedAgain()
    {
        var source = WithClaims(("upn", "a@b.com"));

        using var result = EasyAuthPrincipal.Decode(
            EasyAuthPrincipal.EncodeNormalised(source, "aad", "oid-1", "a@b.com", Array.Empty<string>()));

        Assert.False(EasyAuthPrincipal.NeedsTransform(result.RootElement));
    }

    [Fact]
    public void Normalised_WithoutClaims_EmitsAnEmptyArray()
    {
        using var result = EasyAuthPrincipal.Decode(
            EasyAuthPrincipal.EncodeNormalised(Principal("{}"), "aad", "id", "name", Array.Empty<string>()));

        Assert.Equal(JsonValueKind.Array, result.RootElement.GetProperty("claims").ValueKind);
        Assert.Equal(0, result.RootElement.GetProperty("claims").GetArrayLength());
    }
}
