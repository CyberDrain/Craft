using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Craft.Configuration;
using Craft.Hosting;
using Craft.Services;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.Net.Http.Headers;

namespace Craft.Caching;

public class CacheService : IDisposable
{
    private readonly ILogger<CacheService> _logger;
    private readonly CraftSettings _settings;
    private readonly bool _enabled;
    private readonly string _cachePath;
    private readonly ConcurrentDictionary<string, CacheEntry> _index = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _refreshingKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _bgRefreshSemaphore = new(3, 3);
    private readonly Timer _evictionTimer;

    // Generation counter: incremented on every invalidation.
    // BG refreshes capture this before starting and only write if it hasn't changed.
    private long _generation;

    // Configurable limits
    private readonly int _maxEntries;
    private readonly TimeSpan _defaultTtl;

    // In-memory body tier: keep hot bodies in RAM so a hit skips the disk read. Budget in bytes;
    // 0 = disabled (disk-only). _memBytes is the running total; _memLock serializes eviction.
    private readonly long _maxMemoryBytes;
    private long _memBytes;
    private readonly object _memLock = new();

    // Per-endpoint TTL overrides (e.g. "ListTenants" -> 5 minutes)
    private readonly Dictionary<string, TimeSpan> _endpointTtls = new(StringComparer.OrdinalIgnoreCase);

    // Control params excluded from cache key generation
    private readonly HashSet<string> _excludedParams;

    // Headers that commonly change a response; App:Cache:KeyHeaders adds to these.
    private static readonly string[] DefaultKeyHeaders = ["Accept", "Accept-Language", "Host", "Origin", "X-Forwarded-Host"];
    private readonly string[] _keyHeaders;

    // Per-request admission policy (required param / excluded values / bypass header)
    private readonly ResponseCachePolicy _policy;

    /// <summary>Name of the query parameter used for scoped cache invalidation.</summary>
    public string ScopeParam => _settings.Cache.ScopeParam;

    /// <summary>Name of the query parameter that triggers full cache invalidation.</summary>
    public string InvalidateParam => _settings.Cache.InvalidateParam;

    /// <summary>
    /// Which requests are allowed into the cache at all. Callers must consult this before both the
    /// read and the write, so an excluded request neither serves nor populates an entry.
    /// </summary>
    public ResponseCachePolicy Policy => _policy;

    /// <summary>Whether the cache is active. When false, all get/set/invalidate operations are no-ops.</summary>
    public bool Enabled => _enabled;

    public CacheService(ILogger<CacheService> logger, CraftSettings settings, bool enabled = true)
    {
        _logger = logger;
        _settings = settings;
        _enabled = enabled;
        _cachePath = Path.Combine(AppContext.BaseDirectory, "_cache");

        _maxEntries = settings.Cache.MaxEntries;
        _defaultTtl = TimeSpan.FromSeconds(settings.Cache.DefaultTtlSeconds);
        _maxMemoryBytes = settings.Cache.MaxMemoryBytes;

        // Build excluded params set from config
        _excludedParams = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            settings.Cache.InvalidateParam
        };

        _keyHeaders = DefaultKeyHeaders.Concat(settings.Cache.KeyHeaders)
            .Where(h => !string.IsNullOrWhiteSpace(h)).Select(h => h.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();

        // Load per-endpoint TTL overrides from config
        foreach (var (endpoint, seconds) in settings.Cache.EndpointTtl)
        {
            _endpointTtls[endpoint] = TimeSpan.FromSeconds(seconds);
        }

        _policy = ResponseCachePolicy.FromSettings(settings.Cache);

        if (!_enabled)
        {
            // Disabled: no disk footprint, no orphan scan, no eviction timer. All operations short-circuit.
            _logger.LogInformation("[Cache] Response cache disabled — serving all responses fresh (no _cache/).");
            _evictionTimer = new Timer(_ => { }, null, Timeout.Infinite, Timeout.Infinite);
            return;
        }
        _logger.LogWarning("[Cache] enabled; in-memory body tier budget = {Bytes} bytes", _maxMemoryBytes);

        if (_policy.ExcludedEndpointCount > 0)
            _logger.LogInformation("[Cache] admission policy: {Count} endpoint(s) excluded outright",
                _policy.ExcludedEndpointCount);

        if (_policy.HasRequiredParam)
            _logger.LogInformation(
                "[Cache] admission policy: requires ?{Param}= and skips {Count} excluded value(s)",
                _policy.RequiredParam, _policy.ExcludedValueCount);
        else if (_policy.ExcludedValueCount > 0)
            // Excluded values are values *of the required param*, so on their own they gate nothing.
            _logger.LogWarning(
                "[Cache] App:Cache:ExcludedParamValues is set but App:Cache:RequiredParam is empty — " +
                "the excluded values are being ignored. Set RequiredParam to make them take effect.");

        Directory.CreateDirectory(_cachePath);

        // Clean up orphan files from previous runs
        CleanupOrphanFiles();

        // Eviction timer runs every 60 seconds to purge expired entries
        // An exception escaping a timer callback terminates the process.
        _evictionTimer = new Timer(_ =>
        {
            try { EvictExpired(); }
            catch (Exception ex) { try { _logger.LogWarning(ex, "[Cache] Eviction sweep failed"); } catch { } }
        }, null, TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(60));
    }

    /// <summary>
    /// Build a cache key from endpoint, the caller, query params (excluding control params) and the key headers.
    /// The caller comes first and every client-supplied part is escaped, so no query or header value can
    /// produce a '|' or '=' that lines one caller's key up with another's. An absent header keys as an empty value.
    /// </summary>
    public string BuildCacheKey(string endpoint, HttpRequest request, string? userKey)
    {
        ArgumentNullException.ThrowIfNull(request);
        var sb = new StringBuilder(endpoint).Append("|_user=").Append(userKey);

        foreach (var kv in request.Query.OrderBy(q => q.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (_excludedParams.Contains(kv.Key))
                continue;
            sb.Append('|').Append(Uri.EscapeDataString(kv.Key)).Append('=').Append(Uri.EscapeDataString(kv.Value.ToString()));
        }

        foreach (var name in _keyHeaders)
            sb.Append("|h:").Append(name).Append('=').Append(Uri.EscapeDataString(request.Headers[name].ToString()));

        return sb.ToString();
    }

    /// <summary>
    /// Extract a stable per-user key component from the x-ms-client-principal header, so a cached
    /// response is only ever served back to the same caller that produced it.
    /// <para>
    /// Keyed to the identity, not the role set: two callers with identical roles are still different
    /// users and must not share entries, because a cache hit skips the handler and with it every
    /// per-user authorization and filtering it would have applied. Uses the normalised principal's
    /// <c>userId</c> (Entra object id, GitHub numeric id, or a service principal's object/app id),
    /// falling back to <c>userDetails</c>.
    /// </para>
    /// <para>
    /// Returns null when there is no principal (an anonymous request) or the header is unparseable;
    /// all such requests share one bucket, which is correct because they share one (empty) identity.
    /// Hashed rather than raw: the value lands in the in-memory index keys and in cache log lines,
    /// and there is no reason to carry a UPN through either.
    /// </para>
    /// </summary>
    public static string? GetUserKey(HttpContext context)
    {
        if (!context.Request.Headers.TryGetValue("x-ms-client-principal", out var headerValue))
            return null;

        try
        {
            var json = Encoding.UTF8.GetString(Convert.FromBase64String(headerValue.ToString()));
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            var id = GetStringProperty(root, "userId");
            if (string.IsNullOrEmpty(id)) id = GetStringProperty(root, "userDetails");
            if (string.IsNullOrEmpty(id)) return null;

            // Short hash — just for cache key differentiation, not security.
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id)))[..16];
        }
        catch { /* swallow parse errors — treat as no principal */ }

        return null;
    }

    private static string? GetStringProperty(JsonElement root, string name) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var el)
            ? el.GetString()
            : null;

    /// <summary>True when the request carries an explicit <c>?{InvalidateParam}=true</c>.</summary>
    public bool AsksInvalidation(HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return string.Equals(request.Query[InvalidateParam].ToString(), "true", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Honours an explicit <c>?{InvalidateParam}=true</c> on the request: only the caller's own entries (within its
    /// scope, when present) are dropped. Every key carries its caller, and a successful write clears everyone's.
    /// </summary>
    public void ApplyRequestedInvalidation(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!AsksInvalidation(context.Request)) return;

        // No generation bump: that would discard every other caller's in-flight writes.
        var scopes = ScopeValues(context);
        RemoveMatching($"|_user={GetUserKey(context)}|", scopes is [var one] ? ScopeNeedle(one) : null, bumpGeneration: false);
    }

    /// <summary>
    /// Invalidates just the caller's scope when one is present, otherwise everything — without a scope
    /// there is no way to know which entries a write affected.
    /// </summary>
    public void InvalidateScopedOrAll(HttpContext context)
    {
        if (ScopeValues(context) is not { Length: > 0 } scopes)
        {
            InvalidateAll();
            return;
        }
        foreach (var scope in scopes) InvalidateByScope(scope);
    }

    // The request's scope values, or null when it has none or one that spans every scope (an excluded value such as AllTenants).
    private string[]? ScopeValues(HttpContext context)
    {
        if (string.IsNullOrEmpty(ScopeParam)) return null;
        var values = context.Request.Query[ScopeParam].Where(v => !string.IsNullOrEmpty(v)).Select(v => v!).ToArray();
        return values.Length == 0 || values.Any(_policy.IsExcludedValue) ? null : values;
    }

    /// <summary>
    /// Get the TTL for a given endpoint.
    /// </summary>
    public TimeSpan GetTtl(string endpoint)
    {
        return _endpointTtls.TryGetValue(endpoint, out var ttl) ? ttl : _defaultTtl;
    }

    /// <summary>
    /// Try to get a cached response. Returns null if not cached, expired, or unreadable.
    /// </summary>
    public async Task<CachedResponse?> Get(string cacheKey, string endpoint)
    {
        if (!_enabled)
            return null;
        if (!_index.TryGetValue(cacheKey, out var entry))
            return null;

        var ttl = GetTtl(endpoint);
        var age = DateTime.UtcNow - entry.CachedAt;

        // Hard expired — remove it
        if (age > ttl * 2)
        {
            Remove(cacheKey);
            return null;
        }

        // In-memory tier: if the body is resident, return it without touching disk (the hot path).
        var memBody = entry.Body;
        if (memBody != null)
        {
            if (CacheProfiler.Enabled) CacheProfiler.RecordMemHit();
            return new CachedResponse
            {
                Result = ToResult(entry, memBody),
                CachedAt = entry.CachedAt,
                IsStale = age > ttl,
                Age = age,
                Ttl = ttl
            };
        }

        try
        {
            // Not resident — read from disk. No File.Exists pre-check: the read itself surfaces a missing
            // file via the catch below, so we save a redundant stat syscall on every disk-tier hit.
            var diskStart = CacheProfiler.Enabled ? Stopwatch.GetTimestamp() : 0;
            var body = await File.ReadAllBytesAsync(entry.FilePath);
            if (CacheProfiler.Enabled) CacheProfiler.RecordGetDisk(Stopwatch.GetTimestamp() - diskStart);

            // Promote into the memory tier so subsequent hits skip the disk.
            StoreBody(entry, body);

            return new CachedResponse
            {
                Result = ToResult(entry, body),
                CachedAt = entry.CachedAt,
                IsStale = age > ttl,
                Age = age,
                Ttl = ttl
            };
        }
        catch
        {
            Remove(cacheKey);
            return null;
        }
    }

    /// <summary>
    /// Rebuilds a response from an index entry and its body. The headers dictionary is shared, not
    /// copied — nothing downstream mutates it, and copying it on every cache hit would defeat the
    /// point of the in-memory tier.
    /// </summary>
    private static ScriptResult ToResult(CacheEntry entry, byte[] body) => new()
    {
        StatusCode = entry.StatusCode,
        BodyBytes = body,
        Headers = entry.Headers,
        ContentType = entry.ContentType
    };

    /// <summary>Charge a body to the in-memory tier (idempotent per entry), evicting LRU bodies if over budget.</summary>
    private void StoreBody(CacheEntry entry, byte[] body)
    {
        if (_maxMemoryBytes <= 0) return;
        var bytes = body.Length;
        var old = entry.BodyBytes;
        entry.Body = body;
        entry.Encoded = null;
        entry.BodyBytes = bytes;
        Interlocked.Add(ref _memBytes, bytes - old);
        if (Interlocked.Read(ref _memBytes) > _maxMemoryBytes) EvictMemLru();
    }

    /// <summary>Drop an entry's in-memory body and reclaim its budget (index entry + disk file are untouched).</summary>
    private void ForgetBody(CacheEntry? entry)
    {
        if (entry == null) return;
        entry.Body = null;
        entry.Encoded = null;
        Interlocked.Add(ref _memBytes, -Interlocked.Exchange(ref entry.BodyBytes, 0));
    }

    /// <summary>
    /// Writes a cache hit's body. When the compression middleware would encode it, the encoded bytes are
    /// kept on the entry and sent as they are, so only the first hit per encoding pays for compression.
    /// </summary>
    public async Task WriteHitBodyAsync(HttpContext context, string cacheKey, byte[] body)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(body);
        // The feature is present only when the compression middleware wraps this request and the client accepts an encoding.
        if (context.Features.Get<IHttpsCompressionFeature>() is not null
            && context.RequestServices.GetService<IResponseCompressionProvider>() is { } negotiator
            && negotiator.ShouldCompressResponse(context)
            && negotiator.GetCompressionProvider(context) is { } provider
            && _index.TryGetValue(cacheKey, out var entry) && ReferenceEquals(entry.Body, body))
        {
            var encoded = entry.Encoded;
            if (encoded?.Encoding != provider.EncodingName)
            {
                using var buffer = new MemoryStream();
                await using (var stream = provider.CreateStream(buffer)) stream.Write(body);
                encoded = new EncodedBody(provider.EncodingName, buffer.ToArray());
                var delta = encoded.Bytes.Length - (entry.Encoded?.Bytes.Length ?? 0);
                entry.Encoded = encoded;
                Interlocked.Add(ref entry.BodyBytes, delta);
                if (Interlocked.Add(ref _memBytes, delta) > _maxMemoryBytes) EvictMemLru();
            }
            context.Response.Headers.ContentEncoding = encoded.Encoding;
            context.Response.Headers.Append(HeaderNames.Vary, HeaderNames.AcceptEncoding);
            context.Response.ContentLength = encoded.Bytes.Length;
            body = encoded.Bytes;
        }
        await context.Response.Body.WriteAsync(body, context.RequestAborted);
    }

    /// <summary>Evict least-recently-used resident bodies until the memory budget is satisfied.</summary>
    private void EvictMemLru()
    {
        lock (_memLock)
        {
            if (Interlocked.Read(ref _memBytes) <= _maxMemoryBytes) return;
            var victims = _index.Values.Where(e => e.Body != null).OrderBy(e => e.LastAccessedAt).ToList();
            foreach (var v in victims)
            {
                if (Interlocked.Read(ref _memBytes) <= _maxMemoryBytes) break;
                ForgetBody(v);
            }
        }
    }

    /// <summary>
    /// Store a response on disk and update the in-memory index.
    /// Evicts LRU entries if over capacity.
    /// </summary>
    public async Task Set(string cacheKey, ScriptResult result)
    {
        if (!_enabled)
            return;
        var setStart = CacheProfiler.Enabled ? Stopwatch.GetTimestamp() : 0;
        try
        {
            // Evict if at capacity before adding
            if (_index.Count >= _maxEntries && !_index.ContainsKey(cacheKey))
            {
                EvictLru(_index.Count - _maxEntries + 1);
            }

            var fileName = Convert.ToHexString(SHA256.HashData(
                Encoding.UTF8.GetBytes(cacheKey)))[..32] + ".json";
            var filePath = Path.Combine(_cachePath, fileName);

            await File.WriteAllBytesAsync(filePath, result.BodyBytes);

            var entry = new CacheEntry
            {
                StatusCode = result.StatusCode,
                CachedAt = DateTime.UtcNow,
                LastAccessedAt = DateTime.UtcNow,
                FilePath = filePath,
                Headers = result.Headers,
                ContentType = result.ContentType
            };
            // Populate the in-memory body BEFORE publishing the entry, so any concurrent Get that sees the
            // new entry always sees its body (the stale-while-revalidate refresh republishes constantly —
            // publishing a body-less entry first would make those Gets fall through to a disk read).
            StoreBody(entry, result.BodyBytes);
            _index[cacheKey] = entry;
            if (CacheProfiler.Enabled) CacheProfiler.RecordSet(Stopwatch.GetTimestamp() - setStart);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to write cache for {Endpoint}", EndpointOf(cacheKey));
        }
    }

    /// <summary>
    /// Remove a specific cache entry.
    /// </summary>
    public void Remove(string cacheKey)
    {
        if (_index.TryRemove(cacheKey, out var entry))
        {
            ForgetBody(entry);
            TryDeleteFile(entry.FilePath);
        }
    }

    /// <summary>
    /// Invalidate by endpoint prefix. E.g. "ListUsers" removes all ListUsers|... keys.
    /// </summary>
    public int InvalidateByEndpoint(string endpointPrefix)
    {
        Interlocked.Increment(ref _generation);
        var count = 0;
        foreach (var key in _index.Keys)
        {
            if (key.StartsWith(endpointPrefix, StringComparison.OrdinalIgnoreCase)
                && (key.Length == endpointPrefix.Length || key[endpointPrefix.Length] == '|'))
            {
                if (_index.TryRemove(key, out var entry))
                {
                    ForgetBody(entry);
                    TryDeleteFile(entry.FilePath);
                    count++;
                }
            }
        }
        if (count > 0)
            _logger.LogInformation("Cache invalidated {Count} entries for endpoint prefix: {Prefix}", count, endpointPrefix);
        return count;
    }

    /// <summary>
    /// Invalidate all entries containing a specific scope parameter value.
    /// The scope parameter name is configured via App:Cache:ScopeParam.
    /// </summary>
    public int InvalidateByScope(string scopeValue)
    {
        if (string.IsNullOrEmpty(_settings.Cache.ScopeParam)) return 0;

        var count = RemoveMatching(null, ScopeNeedle(scopeValue), bumpGeneration: true);
        if (count > 0)
            _logger.LogInformation("Cache invalidated {Count} entries for scope {Param}={Value}", count, _settings.Cache.ScopeParam, scopeValue);
        return count;
    }

    /// <summary>
    /// Nuclear option — clear everything.
    /// </summary>
    public void InvalidateAll()
    {
        Interlocked.Increment(ref _generation);
        var count = _index.Count;
        foreach (var entry in _index.Values)
        {
            TryDeleteFile(entry.FilePath);
        }
        _index.Clear();
        _refreshingKeys.Clear();
        Interlocked.Exchange(ref _memBytes, 0);   // all bodies dropped with the index
        // Every write to a native or PowerShell endpoint lands here, so an empty cache is not worth a log line
        if (count > 0) _logger.LogInformation("All response caches invalidated ({Count} entries)", count);
    }

    /// <summary>
    /// Touch a cache entry to update its last-accessed time (for LRU).
    /// </summary>
    public void Touch(string cacheKey)
    {
        if (_index.TryGetValue(cacheKey, out var entry))
        {
            entry.LastAccessedAt = DateTime.UtcNow;
        }
    }

    // --- Background refresh coordination ---

    /// <summary>
    /// Current cache generation. Incremented on every invalidation.
    /// BG refreshes capture this before starting and check before writing.
    /// </summary>
    public long Generation => Interlocked.Read(ref _generation);

    public bool TryStartRefresh(string cacheKey) => _refreshingKeys.TryAdd(cacheKey, 0);

    public void FinishRefresh(string cacheKey) => _refreshingKeys.TryRemove(cacheKey, out _);

    /// <summary>
    /// Store a response only if the cache generation hasn't changed since the refresh started.
    /// Returns true if the write was accepted, false if it was discarded due to invalidation.
    /// </summary>
    public bool SetIfSameGeneration(string cacheKey, ScriptResult result, long capturedGeneration)
    {
        if (Interlocked.Read(ref _generation) != capturedGeneration)
        {
            _logger.LogDebug("[Cache] Discarding stale write for {Endpoint} (generation changed: {Old} -> {Current})",
                EndpointOf(cacheKey), capturedGeneration, Interlocked.Read(ref _generation));
            return false;
        }
        // Fire and forget the async set — the caller doesn't need to await this
        _ = Set(cacheKey, result);
        return true;
    }

    public async Task WaitForBgRefreshSlot(string endpoint)
    {
        _logger.LogInformation("[BG] {Endpoint} waiting for bg refresh slot", endpoint);
        await _bgRefreshSemaphore.WaitAsync();
        _logger.LogInformation("[BG] {Endpoint} acquired bg refresh slot", endpoint);
    }

    public void ReleaseBgRefreshSlot(string endpoint)
    {
        _bgRefreshSemaphore.Release();
        _logger.LogInformation("[BG] {Endpoint} released bg refresh slot", endpoint);
    }

    // --- Diagnostics ---

    public int Count => _index.Count;

    public CacheStats GetStats()
    {
        var now = DateTime.UtcNow;
        var entries = _index.ToArray();
        return new CacheStats
        {
            TotalEntries = entries.Length,
            MaxEntries = _maxEntries,
            DefaultTtlSeconds = (int)_defaultTtl.TotalSeconds,
            OldestAge = entries.Length > 0
                ? (now - entries.Min(e => e.Value.CachedAt)).TotalSeconds
                : 0,
            RefreshingKeys = _refreshingKeys.Count
        };
    }

    // --- Internal ---

    // Keys always end in header segments, so a query segment is always followed by '|'.
    private string ScopeNeedle(string scopeValue) =>
        $"|{Uri.EscapeDataString(_settings.Cache.ScopeParam)}={Uri.EscapeDataString(scopeValue)}|";

    // userSegment matches only the user slot right after the endpoint; scopeNeedle matches a query segment.
    private int RemoveMatching(string? userSegment, string? scopeNeedle, bool bumpGeneration)
    {
        if (bumpGeneration) Interlocked.Increment(ref _generation);
        var count = 0;
        foreach (var key in _index.Keys)
        {
            if (userSegment is not null && !key.AsSpan(Math.Max(0, key.IndexOf('|'))).StartsWith(userSegment, StringComparison.OrdinalIgnoreCase)) continue;
            if (scopeNeedle is not null && !key.Contains(scopeNeedle, StringComparison.OrdinalIgnoreCase)) continue;
            if (_index.TryRemove(key, out var entry))
            {
                ForgetBody(entry);
                TryDeleteFile(entry.FilePath);
                count++;
            }
        }
        return count;
    }

    private static string EndpointOf(string cacheKey)
    {
        var pipe = cacheKey.IndexOf('|');
        return pipe > 0 ? cacheKey[..pipe] : cacheKey;
    }

    private void EvictExpired()
    {
        var now = DateTime.UtcNow;
        var evicted = 0;

        foreach (var kvp in _index)
        {
            var ttl = GetTtl(EndpointOf(kvp.Key));
            // Hard-expire at 2x TTL (stale entries can still be served up to 1x TTL)
            if (now - kvp.Value.CachedAt > ttl * 2)
            {
                if (_index.TryRemove(kvp.Key, out var entry))
                {
                    ForgetBody(entry);
                    TryDeleteFile(entry.FilePath);
                    evicted++;
                }
            }
        }

        if (evicted > 0)
            _logger.LogInformation("Cache eviction timer removed {Count} expired entries", evicted);
    }

    private void EvictLru(int count)
    {
        var toEvict = _index
            .OrderBy(kvp => kvp.Value.LastAccessedAt)
            .Take(count)
            .Select(kvp => kvp.Key)
            .ToList();

        foreach (var key in toEvict)
        {
            if (_index.TryRemove(key, out var entry))
            {
                ForgetBody(entry);
                TryDeleteFile(entry.FilePath);
            }
        }

        if (toEvict.Count > 0)
            _logger.LogInformation("LRU eviction removed {Count} entries (index size: {Size}/{Max})",
                toEvict.Count, _index.Count, _maxEntries);
    }

    private void CleanupOrphanFiles()
    {
        try
        {
            if (!Directory.Exists(_cachePath)) return;
            var files = Directory.GetFiles(_cachePath, "*.json");
            if (files.Length > 0)
            {
                foreach (var f in files) TryDeleteFile(f);
                _logger.LogInformation("Cleaned up {Count} orphan cache files from previous run", files.Length);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to clean up orphan cache files");
        }
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { /* best effort */ }
    }

    public void Dispose()
    {
        _evictionTimer.Dispose();
        _bgRefreshSemaphore.Dispose();

        // Clean up cache directory
        if (Directory.Exists(_cachePath))
        {
            try { Directory.Delete(_cachePath, true); } catch { /* best effort */ }
        }
        GC.SuppressFinalize(this);
    }
}
