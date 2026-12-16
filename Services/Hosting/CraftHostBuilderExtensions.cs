using System.Globalization;
using System.IO.Compression;
using System.Threading.RateLimiting;
using Craft.Auth;
using Craft.Caching;
using Craft.Configuration;
using Craft.Endpoints;
using Craft.Orchestration;
using Craft.PowerShellHost;
using Craft.Realtime;
using Craft.Services;
using Craft.Setup;
using Craft.Storage;
using Craft.Telemetry;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Logging.Console;
using Microsoft.Extensions.Options;

namespace Craft.Hosting;

/// <summary>
/// Host wiring, split out of <c>Program.cs</c> so startup reads as a short sequence of named steps
/// rather than several hundred lines of inline configuration.
/// </summary>
public static class CraftHostBuilderExtensions
{
    /// <summary>
    /// Resolves the Kestrel request timeout in seconds: an explicit <c>KestrelTimeoutSeconds</c> wins,
    /// otherwise it derives from <c>Worker.HttpTimeoutSeconds</c>, otherwise 600s.
    /// </summary>
    /// <remarks>
    /// Deriving from the worker timeout matters: if Kestrel gives up before the PowerShell worker does,
    /// the caller sees a connection abort while the script keeps running and holding a runspace.
    /// </remarks>
    public static int ResolveKestrelTimeoutSeconds(CraftSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var timeout = settings.KestrelTimeoutSeconds;
        if (timeout > 0) return timeout;

        return settings.Worker.HttpTimeoutSeconds > 0 ? settings.Worker.HttpTimeoutSeconds : 600;
    }

    /// <summary>
    /// Resolves the .NET thread-pool minimum: an explicit <c>Worker:MinThreads</c> (or
    /// <c>CRAFT_MIN_THREADS</c>) wins, otherwise it is derived from the worker pools.
    /// </summary>
    /// <remarks>
    /// The derived floor is <c>HttpPoolSize + HttpBurstMax + BgPoolSize + 16</c>, never below the old
    /// <c>max(ProcessorCount * 4, 32)</c>.
    /// <para>
    /// The pool term is the important part. PowerShell blocks a thread for the duration of every
    /// outbound call it makes, so a pool of N workers can park N threads simultaneously; if the
    /// thread-pool minimum is below that, the CLR has to inject the difference at about one thread
    /// per second before the pool can reach its own concurrency. Sizing the minimum off cores alone
    /// — as this did — meant a 1-core container floored at 32 and any pool above that paid the ramp
    /// on every restart.
    /// </para>
    /// The +16 is headroom for the runtime's own work (Kestrel, timers, the storage SDK) so those do
    /// not have to contend with parked PowerShell threads for the same minimum.
    /// </remarks>
    public static int ResolveMinThreads(CraftSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        if (int.TryParse(Environment.GetEnvironmentVariable("CRAFT_MIN_THREADS"), out var fromEnv) && fromEnv > 0)
            return fromEnv;

        if (settings.Worker.MinThreads > 0) return settings.Worker.MinThreads;

        var baseline = Math.Max(Environment.ProcessorCount * 4, 32);
        var forPools = settings.Worker.HttpPoolSize + Math.Max(0, settings.Worker.HttpBurstMax) + settings.Worker.BgPoolSize + 16;
        return Math.Max(baseline, forPools);
    }

    /// <summary>The built-in HTTP worker-checkout wait when nothing overrides it.</summary>
    public const int DefaultHttpQueueTimeoutSeconds = 30;

    /// <summary>
    /// Resolves how long an HTTP request waits for a free runspace before it is shed with 503:
    /// the <c>CRAFT_HTTP_QUEUE_TIMEOUT</c> env var (seconds) wins, then an explicit
    /// <c>Worker:HttpQueueTimeoutSeconds</c>, otherwise the built-in
    /// <see cref="DefaultHttpQueueTimeoutSeconds"/>. See <see cref="WorkerSettings.HttpQueueTimeoutSeconds"/>
    /// for why this is a load-shedding bound and not a capacity knob.
    /// </summary>
    public static TimeSpan ResolveHttpQueueTimeout(WorkerSettings worker)
    {
        ArgumentNullException.ThrowIfNull(worker);

        if (int.TryParse(
                Environment.GetEnvironmentVariable("CRAFT_HTTP_QUEUE_TIMEOUT"),
                NumberStyles.Integer, CultureInfo.InvariantCulture, out var fromEnv) && fromEnv > 0)
            return TimeSpan.FromSeconds(fromEnv);

        if (worker.HttpQueueTimeoutSeconds > 0)
            return TimeSpan.FromSeconds(worker.HttpQueueTimeoutSeconds);

        return TimeSpan.FromSeconds(DefaultHttpQueueTimeoutSeconds);
    }

    /// <summary>
    /// Kestrel limits: request timeouts, HTTP/2 tuning, and the DoS-relevant caps (body size,
    /// connection count, slow-loris minimum data rates). The caps apply regardless of the timeout.
    /// </summary>
    public static WebApplicationBuilder ConfigureCraftKestrel(
        this WebApplicationBuilder builder, CraftSettings settings)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(settings);

        var timeout = ResolveKestrelTimeoutSeconds(settings);

        builder.WebHost.ConfigureKestrel(options =>
        {
            options.Limits.KeepAliveTimeout = TimeSpan.FromSeconds(timeout);
            options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(Math.Min(60, timeout));

            // HTTP/2 — better multiplexing for the browser UI.
            options.Limits.Http2.MaxStreamsPerConnection = 100;
            options.Limits.Http2.HeaderTableSize = 4096;
            options.Limits.Http2.MaxFrameSize = 16384;
            options.Limits.Http2.MaxRequestHeaderFieldSize = 8192;
            options.Limits.Http2.InitialConnectionWindowSize = 131072;
            options.Limits.Http2.InitialStreamWindowSize = 98304;

            // Request body cap. Default 100 MB; 0 means unlimited.
            var maxBodyMb = settings.Limits.MaxRequestBodyMB;
            options.Limits.MaxRequestBodySize = maxBodyMb > 0 ? maxBodyMb * 1024L * 1024L : null;

            // Concurrent connection cap. Default 200; <= 0 hands the decision to the OS.
            var maxConn = settings.Limits.MaxConcurrentConnections;
            options.Limits.MaxConcurrentConnections = maxConn > 0 ? maxConn : null;
            options.Limits.MaxConcurrentUpgradedConnections = maxConn > 0 ? maxConn : null;

            // Slow-loris protection.
            options.Limits.MinRequestBodyDataRate =
                new MinDataRate(bytesPerSecond: 240, gracePeriod: TimeSpan.FromSeconds(5));
            options.Limits.MinResponseDataRate =
                new MinDataRate(bytesPerSecond: 240, gracePeriod: TimeSpan.FromSeconds(5));
        });

        return builder;
    }

    /// <summary>
    /// File logging with rotation plus a timestamped console sink, both honouring the configured level
    /// (<c>App:FileLogging:LogLevel</c>, overridable with <c>CRAFT_LOG_LEVEL</c>).
    /// </summary>
    /// <returns>
    /// The resolved level. Startup logs it, and it also gates PowerShell stream capture — at Debug,
    /// Write-Debug is captured; at Trace, Write-Verbose as well.
    /// </returns>
    public static LogLevel AddCraftLogging(this WebApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        var fileLoggingSettings = new FileLoggingSettings();
        builder.Configuration.GetSection("App:FileLogging").Bind(fileLoggingSettings);
        var level = fileLoggingSettings.ParsedLogLevel;

        var redactEnv = Environment.GetEnvironmentVariable("CRAFT_LOG_REDACTION");
        LogRedactor.Configure(
            fileLoggingSettings.Redact && redactEnv is not ("0" or "false" or "False" or "FALSE"),
            fileLoggingSettings.RedactAllowDomains);

        var fileLoggerProvider = new FileLoggerProvider(fileLoggingSettings, level);
        builder.Logging.AddProvider(fileLoggerProvider);
        LogBridge.Initialize(fileLoggerProvider);

        builder.Logging.AddSimpleConsole(options =>
        {
            options.TimestampFormat = "yyyy-MM-ddTHH:mm:ss.fffZ ";
            options.SingleLine = true;
        });
        var services = builder.Logging.Services;
        services.Remove(services.Single(d =>
            d.ServiceType == typeof(ILoggerProvider) && d.ImplementationType == typeof(ConsoleLoggerProvider)));
        services.AddSingleton<ConsoleLoggerProvider>();
        services.AddSingleton<ILoggerProvider>(sp =>
            new RedactingConsoleLoggerProvider(sp.GetRequiredService<ConsoleLoggerProvider>(),
                level > LogLevel.Debug ? LogLevel.Information : LogLevel.Trace));

        if (level > LogLevel.Debug)
        {
            // Framework logging is noise at Information and above.
            builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
            builder.Logging.AddFilter("Microsoft.Hosting", LogLevel.Warning);
            builder.Logging.AddFilter("Microsoft.Extensions.Hosting", LogLevel.Warning);
        }

        return level;
    }

    private static readonly string[] second = new[] { "application/json", "text/json", "application/javascript", "text/javascript", "text/event-stream" };

    /// <summary>
    /// Resolves the on-the-fly compression level from the <c>CRAFT_API_COMPRESSION_LEVEL</c> env var
    /// (which wins) or <c>App:Api:CompressionLevel</c>, parsed as a
    /// <see cref="CompressionLevel"/> name (case-insensitive). An unset or unrecognised value is
    /// <see cref="CompressionLevel.Fastest"/> — the safe default on a small, shared-core container.
    /// </summary>
    public static CompressionLevel ResolveCompressionLevel(CraftSettings settings, Func<string, string?> env)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(env);

        var raw = env("CRAFT_API_COMPRESSION_LEVEL");
        if (string.IsNullOrWhiteSpace(raw)) raw = settings.Api.CompressionLevel;

        return Enum.TryParse<CompressionLevel>(raw, ignoreCase: true, out var level)
            ? level
            : CompressionLevel.Fastest;
    }

    /// <summary>Convenience overload resolving against the real process environment.</summary>
    public static CompressionLevel ResolveCompressionLevel(CraftSettings settings) =>
        ResolveCompressionLevel(settings, Environment.GetEnvironmentVariable);

    /// <summary>Response compression, matching Azure Static Web Apps behaviour.</summary>
    /// <param name="level">
    /// Compression level applied to both the Brotli and gzip providers. Defaults to
    /// <see cref="CompressionLevel.Fastest"/> — deliberate on a small container, where the request-path
    /// CPU of Optimal/SmallestSize usually costs more than the bytes it saves. Resolve it from config
    /// with <see cref="ResolveCompressionLevel(CraftSettings)"/>.
    /// </param>
    public static IServiceCollection AddCraftResponseCompression(
        this IServiceCollection services, CompressionLevel level = CompressionLevel.Fastest)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddResponseCompression(options =>
        {
            options.EnableForHttps = true;
            // Order is preference: equal-q ties go to the earliest provider, so br wins over gzip.
            // Every provider is coalesced — see CoalescingCompressionProvider.
            ICompressionProvider[] providers =
            [
                new BrotliCompressionProvider(Options.Create(new BrotliCompressionProviderOptions { Level = level })),
                new GzipCompressionProvider(Options.Create(new GzipCompressionProviderOptions { Level = level })),
            ];
            foreach (var provider in providers)
                options.Providers.Add(new CoalescingCompressionProvider(provider));
            options.MimeTypes = ResponseCompressionDefaults.MimeTypes.Concat(
                second);
        });

        return services;
    }

    /// <summary>
    /// Registers the Craft service graph. Background hosted services are registered only on nodes
    /// carrying the Background role — every node builds the same object graph, but only a Background
    /// node actually runs the scheduler, job manager and stats sampler.
    /// </summary>
    public static IServiceCollection AddCraftServices(this IServiceCollection services, CraftRoles roles)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(roles);

        services.AddSingleton<ICraftTableStore, AzureTableStore>();
        services.AddSingleton<StorageHealthMonitor>();
        services.AddSingleton<RealtimeService>();

        services.AddSingleton<ScriptRepository>();
        services.AddSingleton<PowerShellWorkerPool>();
        services.AddSingleton<PowerShellRunnerService>();

        services.AddSingleton(sp => new CacheService(
            sp.GetRequiredService<ILogger<CacheService>>(),
            sp.GetRequiredService<CraftSettings>(),
            roles.ResponseCacheEnabled));
        services.AddSingleton<RequestCoalescer>();

        services.AddSingleton<BackgroundTaskLimiter>();
        services.AddSingleton<JobManager>();
        // Durable orchestration state and task results, over the shared ICraftTableStore (and its
        // bounded connection pool).
        services.AddSingleton(_ => new PartitionRateLimiter());
        services.AddSingleton<WorkStore>();
        services.AddSingleton<ResultStore>();
        // Table-backed queue view for the status APIs — the JobManager only buffers a worker-pool-sized
        // slice of the backlog, so status must read the tables. All roles: an HTTP-only node serves the
        // worker-health endpoint for work that runs elsewhere.
        services.AddSingleton<JobQueueStatusReader>();
        services.AddSingleton<OrchestratorService>();
        services.AddSingleton<AuthService>();
        services.AddSingleton<SetupService>();
        // The scheduler's native-task lookup. Empty here; AddNativeEndpoints registers the
        // discovered set on top when the application ships any, and last registration wins on
        // resolve — so SchedulerService injects it unconditionally either way.
        services.AddSingleton(NativeScheduledTasks.Empty);
        services.AddSingleton<SchedulerService>();
        services.AddSingleton<StatsHistoryService>();

        if (roles.Background)
        {
            services.AddHostedService(sp => sp.GetRequiredService<JobManager>());
            // Feeds the JobManager from storage a batch at a time, so the backlog lives in storage
            // rather than in this process.
            services.AddSingleton<WorkPump>();
            services.AddHostedService(sp => sp.GetRequiredService<WorkPump>());
            services.AddHostedService(sp => sp.GetRequiredService<SchedulerService>());
            services.AddHostedService(sp => sp.GetRequiredService<StatsHistoryService>());
        }

        services.AddSingleton(sp =>
        {
            var health = sp.GetRequiredService<IOptions<CraftSettings>>().Value.ContainerHealth;
            var logger = sp.GetRequiredService<ILoggerFactory>().CreateLogger<ContainerHealthMonitor>();
            return new ContainerHealthMonitor(logger, health);
        });

        // Startup telemetry emitter. Registered on EVERY node (not just Background) so a frontend+api
        // node still reports; the service self-gates on role, config, and the persisted storm guard,
        // and fires at most once per process. The roles are made injectable here for it to report
        // host.roles, and IHttpClientFactory for the single outbound POST.
        services.AddSingleton(roles);
        services.AddHttpClient();
        services.AddSingleton<StartupTelemetryService>();
        services.AddHostedService(sp => sp.GetRequiredService<StartupTelemetryService>());

        services.AddHostedService<MemoryTrimService>();

        return services;
    }

    /// <summary>
    /// Seconds to advertise in <c>Retry-After</c> on a throttled response. Prefers the limiter's own
    /// estimate of when a permit next frees up, falling back to the whole window — a safe upper bound
    /// for a fixed window, and the only figure available when the lease carries no metadata.
    /// </summary>
    /// <remarks>
    /// Rounded up, and floored at one second, on purpose. Truncating a 0.4s wait to
    /// <c>Retry-After: 0</c> tells a well-behaved client to retry immediately, which turns being
    /// throttled into a hot loop — the opposite of what the header is for.
    /// </remarks>
    public static int ResolveRetryAfterSeconds(RateLimitLease lease, TimeSpan window)
    {
        ArgumentNullException.ThrowIfNull(lease);

        var retryAfter = lease.TryGetMetadata(MetadataName.RetryAfter, out var metadata)
            ? metadata
            : window;

        return Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds));
    }

    /// <summary>DI key of the per-AppId API concurrency limiter, registered when the cap is on.</summary>
    public const string ApiConcurrencyLimiterKey = "Craft.ApiConcurrency";

    /// <summary>
    /// The request limiter, a chain of up to two partitioned limiters sharing one 429 + Retry-After
    /// rejection path:
    /// <list type="bullet">
    ///   <item><description>A per-client fixed-window <b>rate</b> limiter (on by default) so a single
    ///   caller cannot exhaust the small HTTP worker pool; turn off with <c>App:RateLimit:Enabled=false</c>.</description></item>
    ///   <item><description>A per-client <b>concurrency</b> cap on app-only API callers
    ///   (<c>App:RateLimit:ApiConcurrencyLimit</c>, off by default) so one automation cannot hold every
    ///   runspace at once and starve the interactive UI, which is never capped.</description></item>
    /// </list>
    /// The middleware is skipped entirely when neither is active.
    /// </summary>
    public static IServiceCollection AddCraftRateLimiter(
        this IServiceCollection services, CraftSettings settings)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(settings);

        var rl = settings.RateLimit;
        if (!rl.RequiresLimiterMiddleware) return services;

        var window = TimeSpan.FromSeconds(Math.Max(1, rl.WindowSeconds));

        // Per-client CONCURRENCY on app-only API callers only, keyed on the AppId so each client's budget is its
        // own. A null AppId (an interactive caller) is never limited.
        var apiConcurrency = rl.ResolvedApiConcurrencyLimit;
        PartitionedRateLimiter<string?>? perApp = null;
        if (apiConcurrency > 0)
        {
            perApp = PartitionedRateLimiter.Create<string?, string>(appId => appId is null
                ? RateLimitPartition.GetNoLimiter("")
                : RateLimitPartition.GetConcurrencyLimiter("app:" + appId, _ => new ConcurrencyLimiterOptions
                {
                    PermitLimit = apiConcurrency,
                    QueueLimit = 0,   // fail fast: the excess is rejected, not parked
                    QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                }));
            services.AddKeyedSingleton(ApiConcurrencyLimiterKey, perApp);
        }

        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = 429;

            // Without this the 429 carries no timing hint at all and every caller has to invent its
            // own backoff. Retry-After is the one thing HTTP clients and SDKs already know how to
            // honour unprompted, so emitting it is what makes the limit self-documenting.
            options.OnRejected = (context, _) =>
            {
                var retryAfter = ResolveRetryAfterSeconds(context.Lease, window);
                context.HttpContext.Response.Headers.RetryAfter =
                    retryAfter.ToString(CultureInfo.InvariantCulture);

                // A 429 is otherwise invisible — the caller sees it, the operator does not. Log the
                // client the limit fired for (the same partition key the limiter counts against) so a
                // throttled integration or a runaway loop can be identified. Warning, not Error: this
                // is an expected, client-caused outcome, but one worth surfacing. Resolved per
                // rejection because service registration has no built provider yet; CreateLogger is
                // cheap and the factory caches per category. Never let logging break the response.
                try
                {
                    context.HttpContext.RequestServices.GetService<ILoggerFactory>()?
                        .CreateLogger("Craft.Hosting.RateLimiter")
                        .LogWarning(
                            "Rate limit exceeded — 429 for {Client} on {Method} {Path}; Retry-After {RetryAfter}s",
                            RateLimitPartitionKey.Resolve(context.HttpContext),
                            context.HttpContext.Request.Method,
                            context.HttpContext.Request.Path.Value,
                            retryAfter);
                }
                catch { /* logging must never turn a throttle into a 500 */ }

                return ValueTask.CompletedTask;
            };

            // Built as a chain so a request must satisfy every active limiter. Order is immaterial —
            // rejection by either sheds the request through the one OnRejected above.
            var limiters = new List<PartitionedRateLimiter<HttpContext>>(2);

            if (rl.IsEnabled)
            {
                // Per-client request RATE. Partition key is the authenticated principal (else address).
                limiters.Add(PartitionedRateLimiter.Create<HttpContext, string>(context =>
                    RateLimitPartition.GetFixedWindowLimiter(
                        RateLimitPartitionKey.Resolve(context),
                        _ => new FixedWindowRateLimiterOptions
                        {
                            PermitLimit = Math.Max(1, rl.PermitPerWindow),
                            Window = window,
                            QueueLimit = Math.Max(0, rl.QueueLimit),
                            QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                        })));
            }

            if (perApp is not null)
            {
                // The lease is held for the whole downstream pipeline, so a permit covers both the wait for a
                // runspace and execution. A read that may be coalesced takes its permit when its run starts
                // instead (PowerShellDispatchEndpoint), so duplicates waiting on that run hold none.
                limiters.Add(perApp.WithTranslatedKey<HttpContext>(context =>
                    CallerClassifier.ApiClientId(context) is { } appId
                    && context.RequestServices.GetService<RequestCoalescer>()?.Coalesces(context) != true
                        ? appId
                        : null, leaveOpen: true));
            }

            options.GlobalLimiter = limiters.Count == 1
                ? limiters[0]
                : PartitionedRateLimiter.CreateChained(limiters.ToArray());
        });

        return services;
    }

    /// <summary>
    /// Registers the per-instance API egress ledger and its background flush service, but only when
    /// egress accounting is enabled — i.e. the deployment is hosted (the env var named by
    /// <c>RateLimit.Egress.HostedEnv</c>, default <c>CIPP_HOSTED</c>, is present) or
    /// <c>CRAFT_API_EGRESS_LIMIT_ENABLED</c> forces it on. When off, nothing is registered and the
    /// middleware is never added, so a non-hosted instance pays nothing. See
    /// <see cref="EgressLimitSettings"/> and <see cref="ApiEgressLimiterMiddleware"/>.
    /// </summary>
    public static IServiceCollection AddCraftEgressLimiter(
        this IServiceCollection services, CraftSettings settings)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(settings);

        if (!settings.RateLimit.Egress.ResolvedEnabled) return services;

        // Singleton so the middleware and the flush loop share one counter; the same instance is the
        // hosted service that loads on start and flushes on a timer and on shutdown.
        services.AddSingleton<EgressLedger>();
        services.AddHostedService(sp => sp.GetRequiredService<EgressLedger>());
        return services;
    }
}
