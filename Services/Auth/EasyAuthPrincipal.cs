using System.Buffers.Text;
using System.Text;
using System.Text.Json;

namespace Craft.Auth;

/// <summary>
/// The identity claims CRAFT cares about, pulled out of an App Service EasyAuth principal.
/// </summary>
/// <param name="Upn">
/// Authoritative user principal name, or <see langword="null"/> for an app-only token.
/// </param>
/// <param name="ObjectId">
/// Stable id of the user or service principal: the Entra object id, else a provider's own id (GitHub), else the
/// OIDC <c>sub</c>. Never a name the user can change.
/// </param>
/// <param name="AppId">Client application id, present on client-credentials tokens.</param>
/// <param name="IdentityType">The <c>idtyp</c> claim — <c>"app"</c> for app-only tokens.</param>
/// <param name="Login">
/// Provider login for a signed-in principal that carries no UPN — e.g. the GitHub username. Lets a
/// non-Entra interactive user be resolved and authorised the same way a UPN user is. For such a
/// principal <see cref="ObjectId"/> carries the provider's own stable user id (the GitHub numeric
/// id), so the hosted app can match on either the login or the id.
/// </param>
/// <param name="TenantId">The <c>tid</c> claim — the Entra tenant that issued the token.</param>
/// <param name="Email">The email address, only when the token marks it <c>email_verified</c>.</param>
/// <param name="IsIdToken">
/// True when the principal carries a <c>nonce</c>, which only an OIDC ID token does: the caller signed in
/// interactively, so it is a user even if the token also names the client it signed in through.
/// </param>
/// <param name="IsDelegated">
/// True when the principal carries an <c>scp</c> claim: delegated scopes exist only in a token issued to a
/// signed-in user, never in an app-only token, so it is a user even without a UPN.
/// </param>
/// <param name="Roles">
/// The <c>roles</c> claim values — app roles the issuing tenant assigned. Untrusted on their own: any tenant
/// that consents a multi-tenant app can assign them, so they only count against a per-tenant allow-list.
/// </param>
public sealed record EasyAuthClaims(
    string? Upn, string? ObjectId, string? AppId, string? IdentityType, string? Login = null,
    string? TenantId = null, IReadOnlyList<string>? Roles = null, string? Email = null, bool IsIdToken = false,
    bool IsDelegated = false)
{
    /// <summary>
    /// Whether this is an app-only (client-credentials) token rather than a signed-in user.
    /// </summary>
    /// <remarks>
    /// The distinction decides which authorization path runs: a user is checked against the
    /// allowedUsers table, a service principal is not. Getting it wrong either locks out every API
    /// client or lets an unlisted user through, so it keys off the absence of a UPN plus positive
    /// evidence of an app identity.
    /// </remarks>
    public bool IsAppOnly =>
        string.IsNullOrEmpty(Upn) && !IsIdToken && !IsDelegated &&
        (!string.IsNullOrEmpty(AppId) || string.Equals(IdentityType, "app", StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// Translation between the App Service EasyAuth principal format and the Static Web Apps format the
/// hosted PowerShell application expects.
/// </summary>
public static class EasyAuthPrincipal
{
    /// <summary>
    /// Paths that never get principal-header injection: static assets and the platform's own auth
    /// routes. Skipping them keeps an allowedUsers lookup off the asset path.
    /// </summary>
    public static bool ShouldSkipInjection(string path) =>
        path.StartsWith("/_next/", StringComparison.Ordinal) ||
        path.StartsWith("/assets/", StringComparison.Ordinal) ||
        path.StartsWith("/.auth/", StringComparison.Ordinal) ||
        Path.HasExtension(path);

    /// <summary>
    /// Whether a decoded principal is in EasyAuth format and so needs transforming.
    /// </summary>
    /// <remarks>
    /// EasyAuth emits a <c>claims</c> array; the SWA format emits <c>userRoles</c>. A principal that
    /// already has <c>userRoles</c> came from the trusted front end and passes through untouched —
    /// EasyAuth strips inbound principal headers upstream, so it cannot have been spoofed by a caller.
    /// </remarks>
    public static bool NeedsTransform(JsonElement root) =>
        root.ValueKind == JsonValueKind.Object &&
        root.TryGetProperty("claims", out _) &&
        !root.TryGetProperty("userRoles", out _);

    /// <summary>Decodes a base64 <c>x-ms-client-principal</c> header value.</summary>
    /// <exception cref="FormatException">Not valid base64.</exception>
    /// <exception cref="JsonException">Not valid JSON.</exception>
    public static JsonDocument Decode(string headerValue) =>
        JsonDocument.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(headerValue)));

    /// <summary>Encodes a principal object back into a base64 header value.</summary>
    public static string Encode<T>(T principal) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(principal)));

    /// <summary>
    /// Encodes the normalised SWA-format principal for an EasyAuth <paramref name="source"/>, keeping the
    /// token's original <c>claims</c> so the hosted app can read any of them (e.g. <c>azp</c>, <c>scp</c>).
    /// </summary>
    /// <remarks>
    /// The claims are those of the token EasyAuth validated, and <c>userRoles</c> marks the result as
    /// already normalised (<see cref="NeedsTransform"/>), so it is never transformed twice.
    /// </remarks>
    public static string EncodeNormalised(
        JsonElement source, string identityProvider, string userId, string userDetails, IReadOnlyList<string> userRoles)
    {
        var claims = source.ValueKind == JsonValueKind.Object &&
                     source.TryGetProperty("claims", out var sourceClaims) &&
                     sourceClaims.ValueKind == JsonValueKind.Array
            ? sourceClaims.Clone()
            : JsonDocument.Parse("[]").RootElement.Clone();

        return Encode(new { identityProvider, userId, userDetails, userRoles, claims });
    }

    /// <summary>
    /// Builds an EasyAuth-format principal header from a JWT, given as an Authorization value (<c>Bearer </c> prefix) or
    /// bare, so a token a trusted proxy validated runs through the same normalisation as an EasyAuth principal. Returns
    /// <see langword="null"/> when the value is not a JWT. The signature is not checked: only call this for a request
    /// that came through the trusted proxy, which validated the token.
    /// </summary>
    public static string? FromBearerToken(string? headerValue)
    {
        if (string.IsNullOrEmpty(headerValue)) return null;

        var token = headerValue.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? headerValue[7..] : headerValue;
        var parts = token.Trim().Split('.');
        if (parts.Length != 3) return null;

        try
        {
            using var payload = JsonDocument.Parse(Base64Url.DecodeFromChars(parts[1]));
            if (payload.RootElement.ValueKind != JsonValueKind.Object) return null;

            // EasyAuth emits one claim per array element (roles, aud) and the raw text of anything that is not a string.
            var claims = new List<object>();
            foreach (var property in payload.RootElement.EnumerateObject())
            {
                if (property.Value.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in property.Value.EnumerateArray()) AddClaim(claims, property.Name, item);
                }
                else
                {
                    AddClaim(claims, property.Name, property.Value);
                }
            }

            return Encode(new { auth_typ = "oidc", claims });
        }
        catch (FormatException)
        {
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static void AddClaim(List<object> claims, string typ, JsonElement value)
    {
        var val = value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Null => null,
            _ => value.GetRawText(),
        };
        if (val is not null) claims.Add(new { typ, val });
    }

    /// <summary>
    /// Pulls the identity claims out of an EasyAuth principal.
    /// </summary>
    public static EasyAuthClaims ExtractClaims(JsonElement root)
    {
        string? upn = null, preferredUsername = null, oid = null, appId = null, idtyp = null, login = null, tid = null;
        string? sub = null, email = null;
        bool emailVerified = false, hasNonce = false, hasScope = false;
        List<string>? roles = null;

        if (root.ValueKind == JsonValueKind.Object &&
            root.TryGetProperty("claims", out var claims) &&
            claims.ValueKind == JsonValueKind.Array)
        {
            foreach (var claim in claims.EnumerateArray())
            {
                if (!claim.TryGetProperty("typ", out var typEl)) continue;

                var typ = typEl.GetString() ?? "";
                var val = claim.TryGetProperty("val", out var valEl) ? valEl.GetString() ?? "" : "";

                switch (typ)
                {
                    case "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/upn":
                    case "upn":
                        upn ??= val;
                        break;
                    case "preferred_username":
                        preferredUsername ??= val;
                        break;
                    case "http://schemas.microsoft.com/identity/claims/objectidentifier":
                    case "oid":
                        oid ??= val;
                        break;
                    // client_id is the RFC 9068 JWT access-token claim; providers such as Zitadel send it without azp.
                    case "appid":
                    case "azp":
                    case "client_id":
                        appId ??= val;
                        break;
                    case "idtyp":
                        idtyp ??= val;
                        break;
                    case "http://schemas.microsoft.com/identity/claims/tenantid":
                    case "tid":
                        tid ??= val;
                        break;
                    // EasyAuth emits one claim per role, under the short or the mapped type.
                    case "roles":
                    case "http://schemas.microsoft.com/ws/2008/06/identity/claims/role":
                        if (val.Length > 0) (roles ??= []).Add(val);
                        break;
                    // GitHub (and other non-Entra providers) carry a login rather than a UPN, and no
                    // Entra object id. App Service emits the login as 'urn:github:login' and the numeric
                    // id as 'urn:github:id'; the id is reused as the object id (a github principal never
                    // also carries an Entra objectidentifier) so it surfaces as userId downstream.
                    case "urn:github:login":
                        login ??= val;
                        break;
                    case "urn:github:id":
                        oid ??= val;
                        break;
                    // Standard OIDC claims, so a provider other than Entra or GitHub still yields a stable id,
                    // a usable name and the ID-token signal. EasyAuth maps sub and email to the long names.
                    case "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/nameidentifier":
                    case "sub":
                        sub ??= val;
                        break;
                    case "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/emailaddress":
                    case "email":
                        email ??= val;
                        break;
                    case "email_verified":
                        emailVerified = string.Equals(val, "true", StringComparison.OrdinalIgnoreCase);
                        break;
                    case "scp":
                    case "http://schemas.microsoft.com/identity/claims/scope":
                        hasScope |= val.Length > 0;
                        break;
                    case "nonce":
                        hasNonce = val.Length > 0;
                        break;
                    default:
                        break;
                }
            }
        }

        // preferred_username is a fallback only. It is user-changeable and not guaranteed unique, so an
        // authoritative upn claim always wins when one is present.
        upn = string.IsNullOrEmpty(upn) ? preferredUsername : upn;

        // sub is the last resort for the stable id: oid and the GitHub id win wherever they appear in the token.
        oid = string.IsNullOrEmpty(oid) ? sub : oid;

        // An unverified address must never name the user: allowedUsers rows are keyed on it, so anyone who can
        // register that address at the provider would inherit its roles.
        email = emailVerified ? email : null;

        return new EasyAuthClaims(
            string.IsNullOrEmpty(upn) ? null : upn,
            string.IsNullOrEmpty(oid) ? null : oid,
            string.IsNullOrEmpty(appId) ? null : appId,
            string.IsNullOrEmpty(idtyp) ? null : idtyp,
            string.IsNullOrEmpty(login) ? null : login,
            string.IsNullOrEmpty(tid) ? null : tid,
            roles,
            string.IsNullOrEmpty(email) ? null : email,
            hasNonce,
            hasScope);
    }

    /// <summary>
    /// Resolves the real identity provider: the platform header if present, else the principal's own
    /// <c>auth_typ</c>.
    /// </summary>
    public static string ResolveIdentityProvider(string? idpHeader, JsonElement root)
    {
        if (!string.IsNullOrEmpty(idpHeader)) return idpHeader;

        return root.ValueKind == JsonValueKind.Object && root.TryGetProperty("auth_typ", out var authTyp)
            ? authTyp.GetString() ?? ""
            : "";
    }
}
