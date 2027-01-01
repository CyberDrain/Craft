using System.Diagnostics;
using System.Net;
using Craft.Auth;
using Craft.Configuration;

namespace Craft.Hosting;

/// <summary>
/// Normalises the platform-injected principal into the Static Web Apps shape the hosted PowerShell
/// application consumes.
/// <para>
/// Three cases:
/// <list type="number">
///   <item><description>App Service EasyAuth principal (<c>claims</c>, no <c>userRoles</c>) — transformed, with roles looked up from the allowedUsers table.</description></item>
///   <item><description>Already SWA-format (<c>userRoles</c> present) — passed through untouched.</description></item>
///   <item><description>No principal header at all — a dev principal is injected, in Development only.</description></item>
/// </list>
/// Outside Development, principal headers on a connection made inside the container (loopback, or the container's
/// own address) are dropped first: they did not come through EasyAuth.
/// </para>
/// <para>
/// Authentication itself belongs to the upstream EasyAuth platform. This middleware only translates
/// and authorises; it never issues or validates a token.
/// </para>
/// </summary>
public static class CraftAuthMiddleware
{
    /// <summary>Registers the principal-normalising middleware.</summary>
    public static WebApplication UseCraftAuth(
        this WebApplication app, CraftSettings settings, AuthService authService, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(authService);
        ArgumentNullException.ThrowIfNull(logger);

        var isDevelopment = app.Environment.IsDevelopment();
        var jwtHeader = settings.Auth.IdentityFromJwt ? settings.Auth.IdentityHeader : null;
        if (jwtHeader is not null)
            logger.LogInformation("[Auth] Identity comes from the JWT in {Header}; client-supplied principal headers are dropped", jwtHeader);

        app.Use(async (context, next) =>
        {
            var authStart = CacheProfiler.Enabled ? Stopwatch.GetTimestamp() : 0;
            var path = context.Request.Path.Value ?? "";

            if (jwtHeader is not null)
            {
                // No EasyAuth in front, so nothing upstream strips these: any copy came from the caller.
                if (RemovePrincipalHeaders(context))
                    logger.LogWarning("[Auth] Dropped client-supplied principal headers on a request to {Path}", path);
            }
            else if (DropLocalPrincipal(context, isDevelopment))
            {
                logger.LogWarning("[Auth] Dropped principal headers from a connection made inside the container to {Path}", path);
            }

            // Behind a proxy /.auth/me is Craft's own endpoint and reports the principal resolved here.
            if (EasyAuthPrincipal.ShouldSkipInjection(path) && !(jwtHeader is not null && path == "/.auth/me"))
            {
                await next();
                return;
            }

            if (jwtHeader is not null && EasyAuthPrincipal.FromBearerToken(context.Request.Headers[jwtHeader].ToString()) is { } proxyPrincipal)
            {
                context.Request.Headers["x-ms-client-principal"] = proxyPrincipal;
            }

            var hasPrincipal =
                context.Request.Headers.TryGetValue("x-ms-client-principal", out var existingHeader) &&
                !string.IsNullOrEmpty(existingHeader.ToString());

            if (hasPrincipal)
            {
                // Returns false when the caller was rejected and a response has already been written.
                if (!await TryNormalisePrincipalAsync(context, (ids, claims) => authService.GetUserRoles(ids, claims.TenantId, claims.Roles), logger, existingHeader.ToString()))
                    return;
            }
            else if (isDevelopment)
            {
                // Local dev only: EasyAuth owns authentication in a real deployment, where a missing
                // header simply means anonymous.
                InjectDevPrincipal(context, settings, logger, path);
            }

            if (CacheProfiler.Enabled) CacheProfiler.RecordAuth(Stopwatch.GetTimestamp() - authStart);
            await next();
        });

        return app;
    }

    /// <summary>
    /// EasyAuth strips inbound principal headers at the front end, but a caller inside the container reaches Craft
    /// without passing through it: over loopback, or over the container's own address or hostname, where the socket
    /// peer is the address the connection arrived on. EasyAuth always connects from a different address on the site
    /// bridge. Outside Development such a connection never carries a principal, so its <c>x-ms-client-principal*</c>
    /// headers are removed. Reads the socket, never <c>X-Forwarded-For</c>.
    /// </summary>
    /// <returns><see langword="true"/> when headers were removed.</returns>
    internal static bool DropLocalPrincipal(HttpContext context, bool isDevelopment)
    {
        if (isDevelopment || context.Connection.RemoteIpAddress is not { } peer) return false;
        peer = peer.IsIPv4MappedToIPv6 ? peer.MapToIPv4() : peer;
        var local = context.Connection.LocalIpAddress is { IsIPv4MappedToIPv6: true } mapped ? mapped.MapToIPv4() : context.Connection.LocalIpAddress;
        if (!IPAddress.IsLoopback(peer) && !peer.Equals(local)) return false;

        return RemovePrincipalHeaders(context);
    }

    /// <summary>Removes every <c>x-ms-client-principal*</c> header.</summary>
    /// <returns><see langword="true"/> when headers were removed.</returns>
    internal static bool RemovePrincipalHeaders(HttpContext context)
    {
        var names = context.Request.Headers.Keys
            .Where(k => k.StartsWith("x-ms-client-principal", StringComparison.OrdinalIgnoreCase)).ToList();
        foreach (var name in names) context.Request.Headers.Remove(name);
        return names.Count > 0;
    }

    /// <param name="resolveUserRoles">
    /// Resolves a signed-in user's roles from the allowedUsers table by its identifiers, plus any app roles
    /// its token carries that the issuing tenant is trusted to grant.
    /// </param>
    /// <returns><see langword="false"/> if the request was rejected and the response is already written.</returns>
    internal static async Task<bool> TryNormalisePrincipalAsync(
        HttpContext context, Func<IEnumerable<string?>, EasyAuthClaims, Task<string[]?>> resolveUserRoles, ILogger logger, string headerValue)
    {
        try
        {
            using var document = EasyAuthPrincipal.Decode(headerValue);
            var root = document.RootElement;

            // Already SWA-format — pass through. EasyAuth strips inbound principal headers upstream, so
            // anything reaching here came from the trusted front end.
            if (!EasyAuthPrincipal.NeedsTransform(root)) return true;

            var realIdp = EasyAuthPrincipal.ResolveIdentityProvider(
                context.Request.Headers["x-ms-client-principal-idp"].ToString(), root);

            var claims = EasyAuthPrincipal.ExtractClaims(root);

            if (claims.IsAppOnly && !string.IsNullOrEmpty(claims.AppId))
            {
                // Service principal. The idp header MUST stay "aad": the hosted app keys off it to treat
                // the caller as an API client and resolve its name from the ApiClients table. The real
                // provider goes in identityProvider for audit only.
                context.Request.Headers["x-ms-client-principal"] = EasyAuthPrincipal.EncodeNormalised(
                    root, realIdp, claims.ObjectId ?? claims.AppId, claims.AppId, Array.Empty<string>());
                context.Request.Headers["x-ms-client-principal-idp"] = "aad";
                context.Request.Headers["x-ms-client-principal-name"] = claims.AppId;
                context.Items[CallerClassifier.ApiClientItem] = true;
                return true;
            }

            // A signed-in interactive user, named by the first of: an Entra UPN (or preferred_username), a
            // provider login (GitHub), a verified email, or the stable id (an OIDC sub). All are resolved
            // against the allowedUsers table and normalised to the same SWA shape. A principal with none of
            // them passes through untouched. ObjectId holds the stable id, so userId and userDetails
            // together let the hosted app match on either the id or the name.
            var userName = !string.IsNullOrEmpty(claims.Upn) ? claims.Upn
                : !string.IsNullOrEmpty(claims.Login) ? claims.Login
                : !string.IsNullOrEmpty(claims.Email) ? claims.Email
                : claims.ObjectId;
            if (string.IsNullOrEmpty(userName)) return true;

            // Resolve roles by the display name AND the stable object id (an Entra oid, a GitHub numeric id
            // or an OIDC sub), so an allowedUsers row keyed on either one grants the user its roles.
            var roles = await resolveUserRoles(new[] { userName, claims.ObjectId }, claims);
            if (roles is null)
            {
                // Authenticated by the platform but not authorised here. Strip the header so nothing
                // downstream can mistake this for a valid principal.
                context.Request.Headers.Remove("x-ms-client-principal");
                context.Response.StatusCode = 401;
                await context.Response.WriteAsync("Unauthorized: user not in allowedUsers table and holds no trusted app role.");
                return false;
            }

            context.Request.Headers["x-ms-client-principal"] = EasyAuthPrincipal.EncodeNormalised(
                root, realIdp, claims.ObjectId ?? userName, userName, roles);
            context.Request.Headers["x-ms-client-principal-idp"] = "azureStaticWebApps";
            context.Request.Headers["x-ms-client-principal-name"] = userName;

            return true;
        }
        catch (Exception ex)
        {
            // Unparseable header — pass through untouched rather than 500. Downstream sees whatever was
            // there, and an unrecognised principal is treated as anonymous.
            logger.LogWarning(ex, "[Auth] Failed to parse x-ms-client-principal header");
            return true;
        }
    }

    private static void InjectDevPrincipal(
        HttpContext context, CraftSettings settings, ILogger logger, string path)
    {
        logger.LogDebug("[Auth] Dev auth bypass: injecting dev principal for {Path}", path);

        context.Request.Headers["x-ms-client-principal"] = EasyAuthPrincipal.Encode(new
        {
            identityProvider = settings.Auth.DevIdentityProvider,
            userId = settings.Auth.DevUserId,
            userDetails = settings.Auth.DevUserDetails,
            userRoles = settings.Auth.DevRoles.ToArray(),
        });

        // The idp header is the user-type signal (see the app-only branch above); the configurable
        // DevIdentityProvider only populates the principal's own identityProvider field.
        context.Request.Headers["x-ms-client-principal-idp"] = "azureStaticWebApps";
        context.Request.Headers["x-ms-client-principal-name"] = settings.Auth.DevUserDetails;
    }
}
