using System.Globalization;

namespace Craft.Hosting;

/// <summary>
/// Splits Kestrel's connection cap between the health probes, the UI and app-only API clients.
/// <para>
/// Behind App Service every request in flight holds its own connection from the auth sidecar, so the
/// connection cap is really a cap on requests in flight. When slow API calls filled it, the sidecar answered
/// the next health probe with a 500, and auto-heal recycled a healthy instance. Here every request except a
/// health probe takes a slot from the connection cap minus the reserve, and an API client also takes one of
/// its own budget. A request that finds no slot gets an immediate 429 and gives its connection back, instead
/// of holding it while it waits for a worker.
/// </para>
/// <para>
/// Runs after <see cref="CraftAuthMiddleware"/> so <see cref="CallerClassifier"/> can tell API from UI, and
/// after static file serving, which answers without holding a connection for long.
/// </para>
/// </summary>
public sealed class ConnectionBudgetMiddleware
{
    private const string SetupHealthPath = "/api/setup/health";

    private readonly RequestDelegate _next;
    private readonly ILogger _logger;
    private readonly int _sharedMax;
    private readonly int _apiMax;
    private readonly string? _healthPath;
    private readonly string _retryAfter;
    private int _shared;
    private int _api;

    /// <param name="next">The rest of the pipeline.</param>
    /// <param name="loggerFactory">Logger source.</param>
    /// <param name="sharedMax">Slots for every request but the health probes; 0 or less = unlimited.</param>
    /// <param name="apiMax">Slots for app-only API clients, inside <paramref name="sharedMax"/>; 0 or less = unlimited.</param>
    /// <param name="healthPath">The mapped health probe path, or null when the probe is off.</param>
    /// <param name="retryAfterSeconds">Retry-After sent with a 429.</param>
    public ConnectionBudgetMiddleware(RequestDelegate next, ILoggerFactory loggerFactory,
        int sharedMax, int apiMax, string? healthPath, int retryAfterSeconds)
    {
        ArgumentNullException.ThrowIfNull(loggerFactory);
        _next = next ?? throw new ArgumentNullException(nameof(next));
        _logger = loggerFactory.CreateLogger("Craft.Hosting.ConnectionBudget");
        _sharedMax = sharedMax;
        _apiMax = apiMax;
        _healthPath = healthPath;
        _retryAfter = Math.Max(1, retryAfterSeconds).ToString(CultureInfo.InvariantCulture);
    }

    public async Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var path = context.Request.Path.Value;
        if (string.Equals(path, SetupHealthPath, StringComparison.OrdinalIgnoreCase) ||
            (_healthPath is not null && string.Equals(path, _healthPath, StringComparison.OrdinalIgnoreCase)))
        {
            await _next(context);
            return;
        }

        var api = _apiMax > 0 && CallerClassifier.IsApiClient(context);
        if (api && !TryTake(ref _api, _apiMax))
        {
            await Reject(context, "API client", _apiMax);
            return;
        }

        if (!TryTake(ref _shared, _sharedMax))
        {
            if (api) Interlocked.Decrement(ref _api);
            await Reject(context, "request", _sharedMax);
            return;
        }

        try
        {
            await _next(context);
        }
        finally
        {
            if (api) Interlocked.Decrement(ref _api);
            if (_sharedMax > 0) Interlocked.Decrement(ref _shared);
        }
    }

    private static bool TryTake(ref int count, int max)
    {
        if (max <= 0) return true;
        if (Interlocked.Increment(ref count) <= max) return true;
        Interlocked.Decrement(ref count);
        return false;
    }

    private Task Reject(HttpContext context, string budget, int max)
    {
        _logger.LogWarning("[Connections] {Budget} budget full ({Max}) — 429 for {Client} on {Method} {Path}",
            budget, max, RateLimitPartitionKey.Resolve(context), context.Request.Method, context.Request.Path.Value);

        context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        context.Response.Headers.RetryAfter = _retryAfter;
        context.Response.ContentType = "application/json";
        return context.Response.WriteAsync("""{"error":"Server busy, please retry"}""");
    }
}
