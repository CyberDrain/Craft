using Microsoft.AspNetCore.Http.Features;

namespace Craft.Hosting;

/// <summary>
/// Caps the body of a request that reached the app with no principal (the deployment's public, EasyAuth-excluded
/// paths) far below the global limit. The whole body is read and parsed before a handler runs, so a handler cannot
/// refuse a large one itself, and an anonymous caller could otherwise tie up a worker per 100 MB request.
/// </summary>
public static class AnonymousBodyLimit
{
    /// <summary>Registers the cap. Must run after <see cref="CraftAuthMiddleware"/>, which settles the principal.</summary>
    public static WebApplication UseCraftAnonymousBodyLimit(this WebApplication app, int maxKb, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(app);
        if (maxKb <= 0) return app;
        var maxBytes = maxKb * 1024L;
        logger.LogInformation("[System] Request bodies without a signed-in caller are limited to {Kb} KB", maxKb);
        app.Use(async (context, next) =>
        {
            if (Apply(context, maxBytes)) await next();
        });
        return app;
    }

    /// <summary>Applies the cap; false when the request was refused with 413.</summary>
    internal static bool Apply(HttpContext context, long maxBytes)
    {
        if (!string.IsNullOrEmpty(context.Request.Headers["x-ms-client-principal"].ToString())) return true;

        if (context.Request.ContentLength > maxBytes)
        {
            context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
            return false;
        }

        // A body without a length (chunked) is held to the same cap as Kestrel reads it
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit &&
            (limit.MaxRequestBodySize is null || limit.MaxRequestBodySize > maxBytes))
            limit.MaxRequestBodySize = maxBytes;
        return true;
    }
}
