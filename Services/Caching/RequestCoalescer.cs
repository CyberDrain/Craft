using System.Collections.Concurrent;
using System.Diagnostics;
using Craft.Configuration;
using Craft.Hosting;
using Craft.Hosting.Endpoints;
using Craft.Services;

namespace Craft.Caching;

/// <summary>
/// Runs identical in-flight reads once. A GET <c>List*</c> request that repeats one already running for the
/// same caller (same endpoint, query and key headers, see <see cref="CacheService.BuildCacheKey"/>) waits for
/// that run's result instead of taking a worker of its own. Every waiter gets the same result, whatever its
/// status. The run is cancelled only when every waiter has gone.
/// <para>
/// Only running flights are held: a flight leaves the dictionary before its result is handed out, so the
/// dictionary is bounded by concurrent requests and a late arrival starts a new run (or hits the cache).
/// </para>
/// </summary>
public sealed class RequestCoalescer
{
    private readonly ConcurrentDictionary<string, Flight> _flights = new(StringComparer.Ordinal);
    private readonly CacheService _cache;
    private readonly ILogger _logger;
    private readonly List<string> _excludedEndpoints;

    public RequestCoalescer(ILogger<RequestCoalescer> logger, CraftSettings settings, CacheService cache)
        : this(logger, settings, cache, Environment.GetEnvironmentVariable) { }

    internal RequestCoalescer(ILogger logger, CraftSettings settings, CacheService cache, Func<string, string?> env)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _logger = logger;
        _cache = cache;
        Enabled = EnvFlag.Read(env, "CRAFT_REQUEST_COALESCING") ?? settings.Coalescing.Enabled;
        _excludedEndpoints = settings.Coalescing.ExcludedEndpoints;
    }

    public bool Enabled { get; }

    /// <summary>Running flights. Diagnostics and tests.</summary>
    public int Count => _flights.Count;

    /// <summary>
    /// The flight key and caller for a request that may be coalesced, or null: coalescing off, not a GET
    /// <c>List*</c> read, an excluded endpoint, a request asking for fresh data (no-cache header or an
    /// explicit invalidation), or no caller identity.
    /// </summary>
    public (string Key, string User)? KeyFor(HttpContext context, string endpoint)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!Enabled || !PowerShellDispatchEndpoint.IsCacheableRead(context.Request.Method, endpoint)) return null;
        if (_cache.Policy.AsksNoCache(context.Request) || _cache.AsksInvalidation(context.Request)) return null;
        foreach (var pattern in _excludedEndpoints)
            if (ResponseCachePolicy.GlobMatches(pattern, endpoint)) return null;
        if (CacheService.GetUserKey(context) is not { } user) return null;
        return (_cache.BuildCacheKey(endpoint, context.Request, user), user);
    }

    /// <summary>True when the dispatcher will run this request through a flight, which takes its own concurrency permit.</summary>
    public bool Coalesces(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return Enabled
            && context.Request.RouteValues["endpoint"] is string endpoint
            && KeyFor(context, endpoint) is not null;
    }

    /// <summary>
    /// Joins the running flight for <paramref name="key"/>, or starts one that runs <paramref name="execute"/>.
    /// The caller counts as a waiter until <see cref="WaitAsync"/> returns.
    /// </summary>
    public Flight Join(string key, string user, string label, Func<CancellationToken, Task<ScriptResult>> execute, out bool joined)
    {
        ArgumentNullException.ThrowIfNull(execute);
        while (true)
        {
            var existing = _flights.TryGetValue(key, out var found) ? found : null;
            if (existing is not null && existing.TryAddWaiter())
            {
                joined = true;
                return existing;
            }

            // Replace only the exact instance seen, so two leaders can never both win.
            var flight = new Flight(this, key, user, label);
            if (existing is null ? !_flights.TryAdd(key, flight) : !_flights.TryUpdate(key, flight, existing))
                continue;

            joined = false;
            flight.Start(execute);
            return flight;
        }
    }

    /// <summary>Waits for the flight's result. A cancelled <paramref name="aborted"/> leaves the flight and throws.</summary>
    public static async Task<ScriptResult> WaitAsync(Flight flight, CancellationToken aborted)
    {
        ArgumentNullException.ThrowIfNull(flight);
        try
        {
            return await flight.Task.WaitAsync(aborted).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (aborted.IsCancellationRequested)
        {
            flight.Leave();
            throw;
        }
    }

    /// <summary>
    /// Stops new joins on this caller's running flights, so a read sent after the caller's write gets a run
    /// that started after it. Other callers are unaffected.
    /// </summary>
    public void CloseFlightsFor(string? user)
    {
        if (!Enabled || user is null) return;
        foreach (var flight in _flights.Values)
            if (flight.User == user) flight.Close();
    }

    private void Remove(Flight flight) => _flights.TryRemove(new KeyValuePair<string, Flight>(flight.Key, flight));

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001",
        Justification = "_cts is never disposed: Leave can cancel it at any moment, and it holds no timer.")]
    public sealed class Flight
    {
        private readonly RequestCoalescer _owner;
        private readonly object _lock = new();
        private readonly CancellationTokenSource _cts = new();
        private readonly TaskCompletionSource<ScriptResult> _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Stopwatch _sw = Stopwatch.StartNew();
        private int _waiters = 1;
        private int _joined;
        private int _left;
        private bool _running = true;
        private volatile bool _closed;

        internal Flight(RequestCoalescer owner, string key, string user, string label)
        {
            _owner = owner;
            Key = key;
            User = user;
            Label = label;
            Id = Guid.NewGuid().ToString("N")[..8];
        }

        public string Key { get; }
        public string User { get; }
        public string Label { get; }
        public string Id { get; }
        public Task<ScriptResult> Task => _tcs.Task;

        public int Waiters
        {
            get { lock (_lock) return _waiters; }
        }

        internal bool TryAddWaiter()
        {
            lock (_lock)
            {
                if (!_running || _closed) return false;
                _waiters++;
                _joined++;
                return true;
            }
        }

        internal void Close() => _closed = true;

        internal void Leave()
        {
            lock (_lock)
            {
                _left++;
                if (--_waiters > 0 || !_running) return;
                _running = false;
            }

            _owner.Remove(this);
            if (_joined > 0)
                _owner._logger.LogInformation("[HTTP] {FlightId} coalesced {Function} cancelled - no waiters left after {Ms}ms",
                    Id, Label, _sw.ElapsedMilliseconds);
            _cts.Cancel();
        }

        internal void Start(Func<CancellationToken, Task<ScriptResult>> execute)
        {
            _ = System.Threading.Tasks.Task.Run(async () =>
            {
                ScriptResult? result = null;
                Exception? error = null;
                try { result = await execute(_cts.Token).ConfigureAwait(false); }
                catch (Exception ex) { error = ex; }

                int joined, left;
                lock (_lock)
                {
                    _running = false;
                    joined = _joined;
                    left = _left;
                }

                // Out of the dictionary before anyone resumes, so nobody can join a finished flight.
                _owner.Remove(this);
                if (joined > 0 && !_cts.IsCancellationRequested)
                    _owner._logger.LogInformation("[HTTP] {FlightId} coalesced {Function} joined={Joined} left={Left} {StatusCode} {Ms}ms",
                        Id, Label, joined, left, result?.StatusCode ?? 500, _sw.ElapsedMilliseconds);

                if (error is not null) _tcs.SetException(error);
                else _tcs.SetResult(result!);
            });
        }
    }
}
