using System.Collections;
using System.Text.Json;
using Craft.Auth;
using Craft.Configuration;
using Craft.Services;

namespace Craft.Hosting.Endpoints;

/// <summary>
/// The two auth-adjacent routes CRAFT serves.
/// <para>
/// Login, logout and callback are handled entirely by the upstream App Service EasyAuth layer at the
/// platform edge — CRAFT maps none of them.
/// </para>
/// </summary>
public static class AuthEndpoints
{
    /// <summary>Maps <c>/.auth/me</c> and <c>/api/me</c>.</summary>
    /// <param name="meIsNative">
    /// A native endpoint answers /api/me (see <see cref="MeRoute"/>), so it is not mapped here: an
    /// application without PowerShell workers has nothing to run the PowerShell <c>me</c> function on.
    /// </param>
    public static WebApplication MapCraftAuthEndpoints(
        this WebApplication app, CraftSettings settings, ILogger logger, bool meIsNative = false)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(logger);

        var isDevelopment = app.Environment.IsDevelopment();
        var behindTrustedProxy = settings.Auth.IdentityFromJwt;

        // Under EasyAuth the platform serves /.auth/me at the edge, so this handler is shadowed and only ever runs
        // locally — where it lets the SPA boot without a login. Behind a trusted proxy it is the real endpoint and
        // reports the principal CraftAuthMiddleware resolved from the proxy's token.
        app.MapGet("/.auth/me", (HttpContext context) => Results.Json(new
        {
            clientPrincipal = behindTrustedProxy
                ? (object?)ResolvedPrincipal(context)
                : isDevelopment
                    ? new
                    {
                        identityProvider = settings.Auth.DevIdentityProvider,
                        userId = settings.Auth.DevUserId,
                        userDetails = settings.Auth.DevUserDetails,
                        userRoles = settings.Auth.DevRoles.ToArray(),
                    }
                    : null,
        }));

        if (behindTrustedProxy)
        {
            // The proxy signs a user in before any request reaches Craft, so an EasyAuth-style login link only has to
            // send them on, and logout hands over to the proxy's own sign-out.
            app.MapGet("/.auth/login/{provider}", (string? post_login_redirect_uri) =>
                Results.Redirect(LocalPathOrRoot(post_login_redirect_uri)));
            app.MapGet("/.auth/logout", (string? post_logout_redirect_uri) =>
                Results.Redirect(settings.Auth.SignOutUrl.Replace(
                    "{0}", Uri.EscapeDataString(LocalPathOrRoot(post_logout_redirect_uri)), StringComparison.Ordinal)));
        }

        if (meIsNative)
        {
            logger.LogInformation("[Auth] /api/me is answered by the native endpoint {Route}", MeRoute(settings));
            return app;
        }

        var psRunner = app.Services.GetRequiredService<PowerShellRunnerService>();
        app.MapGet("/api/me", async (HttpContext context) =>
        {
            var meFunction = MeRoute(settings);

            var request = await PowerShellRunnerService.SnapshotRequest(context);
            var parameters = (Hashtable)request["Params"]!;
            parameters["CIPPEndpoint"] = meFunction;

            // ALWAYS 200, even on failure. The SPA treats clientPrincipal:null as "not authenticated"
            // and ignores the status code — returning 4xx/5xx here sends it into a retry storm
            // (observed in the wild as 40+ requests in 6 seconds). Real errors are logged, not returned.
            context.Response.StatusCode = 200;
            context.Response.ContentType = "application/json";

            try
            {
                var result = await psRunner.ExecuteHttpEndpoint(meFunction, request);

                if (result.StatusCode is >= 200 and < 300)
                {
                    await context.Response.Body.WriteAsync(result.BodyBytes);
                    return;
                }

                logger.LogWarning("[Auth] /api/me PS returned {Status}: {Body}",
                    result.StatusCode, result.Body);

                await context.Response.WriteAsync(JsonSerializer.Serialize(new
                {
                    clientPrincipal = (object?)null,
                    permissions = Array.Empty<string>(),
                    message = "Access denied, are you logged in? Using the correct account? " +
                              "If you are, contact your administrator to get access.",
                }));
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "[Auth] /api/me failed");
                await context.Response.WriteAsync(JsonSerializer.Serialize(new
                {
                    clientPrincipal = (object?)null,
                    permissions = Array.Empty<string>(),
                }));
            }
        });

        return app;
    }

    /// <summary>
    /// The endpoint behind /api/me: <see cref="AuthSettings.MeEndpointFunction"/>, or "me". A native
    /// endpoint on this route answers /api/me itself; otherwise the PowerShell function of that name does.
    /// </summary>
    public static string MeRoute(CraftSettings settings) =>
        string.IsNullOrEmpty(settings.Auth.MeEndpointFunction) ? "me" : settings.Auth.MeEndpointFunction;

    /// <summary>
    /// <paramref name="target"/> when it is a path on this site, else <c>/</c>, so a redirect parameter can never send
    /// the browser to another host (<c>//evil</c> and <c>/\evil</c> are host references to a browser).
    /// </summary>
    internal static string LocalPathOrRoot(string? target) =>
        !string.IsNullOrEmpty(target) && target[0] == '/' &&
        (target.Length == 1 || (target[1] != '/' && target[1] != '\\'))
            ? target
            : "/";

    /// <summary>
    /// The SWA principal <see cref="CraftAuthMiddleware"/> resolved for this request, or <see langword="null"/> when the
    /// caller is anonymous or its token named no identity Craft recognises.
    /// </summary>
    internal static JsonElement? ResolvedPrincipal(HttpContext context)
    {
        var header = context.Request.Headers["x-ms-client-principal"].ToString();
        if (string.IsNullOrEmpty(header)) return null;

        using var document = EasyAuthPrincipal.Decode(header);
        var root = document.RootElement;
        if (EasyAuthPrincipal.NeedsTransform(root) || !root.TryGetProperty("userRoles", out _)) return null;

        // The token's claims stay on the request for the app; /.auth/me reports only the SWA fields.
        return JsonSerializer.SerializeToElement(new
        {
            identityProvider = root.GetProperty("identityProvider").GetString(),
            userId = root.GetProperty("userId").GetString(),
            userDetails = root.GetProperty("userDetails").GetString(),
            userRoles = root.GetProperty("userRoles").Clone(),
        });
    }
}
