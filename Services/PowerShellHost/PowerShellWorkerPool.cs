using System.Collections.Concurrent;
using System.Management.Automation.Runspaces;
using Craft.Configuration;
using Craft.Services;

namespace Craft.PowerShellHost;

public class PowerShellWorkerPool : IDisposable
{
    private readonly TieredHandoff<PowerShellWorker> _httpPool = new();
    private readonly BlockingCollection<PowerShellWorker> _bgPool;
    private readonly ILogger<PowerShellWorkerPool> _logger;
    private readonly ScriptRepository _repo;
    private readonly CraftSettings _settings;
    private readonly string _apiBasePath;
    private readonly int _httpPoolSize;
    private readonly int _bgPoolSize;
    private int _nextId;
    private readonly List<int> _httpWorkerIds = new();
    private readonly List<int> _bgWorkerIds = new();

    private readonly ConcurrentDictionary<int, int> _workerFaults = new(); // workerId → consecutive fault count
    private const int MaxConsecutiveFaults = 3;
    private readonly ManualResetEventSlim _ready = new(false);
    private readonly ManualResetEventSlim _httpReady = new(false);
    private readonly ManualResetEventSlim _bgReady = new(false);
    private SharedScriptModules? _httpModules;
    private SharedScriptModules? _bgModules;
    // One TypeTable for every worker when no module ships type data. Each runspace otherwise builds its own, and a
    // recycled worker's table stays reachable from the shared modules' call-site rule caches for the life of the process.
    private TypeTable? _sharedTypes;
    // A module in both lists is parsed once. Only the pools this node runs are parsed, the HTTP pool's first, so
    // background-only modules never hold up HTTP ready.
    private readonly ConcurrentDictionary<string, System.Management.Automation.ScriptBlock> _parsed =
        new(StringComparer.OrdinalIgnoreCase);

    public bool IsReady => _httpReady.IsSet;
    /// <summary>True once the background worker pool has finished initializing.</summary>
    public bool BackgroundReady => _bgReady.IsSet;
    public int HttpAvailable => _httpPool.Count;
    public int BgAvailable => _bgPool.Count;
    /// <summary>Configured HTTP pool size: the workers API clients may hold and the floor burst trims back to.</summary>
    public int HttpPoolSize => _httpPoolSize;
    /// <summary>HTTP workers currently built, the configured pool plus any burst workers.</summary>
    public int HttpWorkers => Volatile.Read(ref _httpWorkers);
    public int BgPoolSize => _bgPoolSize;
    /// <summary>Workers abandoned as hung whose blocked call has not returned yet.</summary>
    public int HungWorkers => Volatile.Read(ref _hungNow);
    /// <summary>Workers abandoned as hung since startup.</summary>
    public long HungWorkersTotal => Interlocked.Read(ref _hungTotal);
    private int _hungNow;
    private long _hungTotal;

    // Burst: user requests that find no free HTTP worker grow the pool past HttpPoolSize, up to HttpBurstMax more,
    // while API clients stay capped at HttpPoolSize workers so the extra capacity is only ever theirs.
    private readonly int _httpBurstMax;
    private readonly long _httpBurstIdleMs;
    private readonly SemaphoreSlim? _apiClientSlots;
    private int _httpWorkers;
    private int _httpWorkersPlanned; // built + building, so a finished build is never counted twice
    private int _httpBurstBuilding;
    private long _lastUserWait;
    private volatile bool _httpBurstReady;
    private Timer? _httpBurstTrim;
    private const int MaxConcurrentBurstBuilds = 2;

    public PowerShellWorkerPool(ScriptRepository repo, ILogger<PowerShellWorkerPool> logger, IConfiguration config, CraftSettings settings)
    {
        _repo = repo;
        _logger = logger;
        _settings = settings;
        _apiBasePath = Path.Combine(AppContext.BaseDirectory, "API");

        // 0 is meaningful and must survive: it means "this node hosts no PowerShell over HTTP", which is
        // how an app whose endpoints are all native runs without paying for runspaces nothing dispatches
        // to. Clamping it to 1 would build a worker, load every module into it, and hold the memory for
        // the process lifetime. Anything below 0 is a typo, not an intent.
        _httpPoolSize = Math.Max(0, settings.Worker.HttpPoolSize);
        _bgPoolSize = Math.Max(1, settings.Worker.BgPoolSize);

        _bgPool = new BlockingCollection<PowerShellWorker>(_bgPoolSize);

        _httpBurstMax = _httpPoolSize > 0 ? Math.Max(0, settings.Worker.HttpBurstMax) : 0;
        _httpBurstIdleMs = Math.Max(0, settings.Worker.HttpBurstIdleSeconds) * 1000L;
        if (_httpBurstMax > 0)
            _apiClientSlots = new SemaphoreSlim(_httpPoolSize);
    }

    /// <summary>
    /// Initialize the worker pool(s). <paramref name="enableHttp"/> / <paramref name="enableBg"/> are driven
    /// by the node's deployment roles: an Http-only node builds no BG pool, a Background-only node builds no
    /// HTTP pool. The disabled pool's ready event is signaled immediately so nothing waits on a pool this
    /// node never populates.
    /// </summary>
    public void Initialize(bool enableHttp = true, bool enableBg = true)
    {
        if (!enableHttp && !enableBg)
        {
            _httpReady.Set(); _ready.Set(); _bgReady.Set();

            // A deliberate opt-out, not a misconfiguration: an app serving only native endpoints
            // (HttpPoolSize=0) and/or native scheduled tasks (BgPoolSize=0) has no PowerShell to
            // host. Every other route to "no pools" is a role mistake and stays a warning, because
            // it means this node will accept requests it cannot serve.
            if (_httpPoolSize == 0 || _bgPoolSize == 0)
                _logger.LogInformation(
                    "[System] No PowerShell pools (Worker:HttpPoolSize={Http}, BgPoolSize={Bg}) — native endpoints/tasks only",
                    _httpPoolSize, _bgPoolSize);
            else
                _logger.LogWarning("[System] Pool.Initialize called with no pools enabled — nothing to do");
            return;
        }

        // Set PSModulePath at process level BEFORE creating ISS —
        // PowerShell's command discovery reads the process environment, not ISS env vars
        var modulesPath = Path.Combine(_apiBasePath, "Modules");
        if (Directory.Exists(modulesPath))
        {
            var currentPath = Environment.GetEnvironmentVariable("PSModulePath") ?? "";
            if (!currentPath.Contains(modulesPath, StringComparison.OrdinalIgnoreCase))
            {
                Environment.SetEnvironmentVariable("PSModulePath",
                    modulesPath + Path.PathSeparator + currentPath);
                _logger.LogInformation("[System] PSModulePath: prepended {Path}", modulesPath);
            }
        }

        // DEV ONLY: expand wildcard FunctionsToExport in module manifests so PowerShell
        // name-based command auto-loading works for modules not eagerly imported into a pool.
        // Must run before any ISS is built (auto-load reads the manifest off disk).
        ExpandModuleExportsForDev(modulesPath);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        StartupInfoBridge.SetCpuCount(Environment.ProcessorCount);
        StartupInfoBridge.SetPoolConfig(enableHttp ? _httpPoolSize : 0, enableBg ? _bgPoolSize : 0);

        // Test whether thread priority control works on this OS
        try
        {
            var original = Thread.CurrentThread.Priority;
            Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
            var actual = Thread.CurrentThread.Priority;
            Thread.CurrentThread.Priority = original;
            _logger.LogInformation("[System] Thread priority control: {Status} (set BelowNormal, read back {Actual})",
                actual == ThreadPriority.BelowNormal ? "supported" : "ineffective", actual);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("[System] Thread priority control: not supported ({Error})", ex.Message);
        }

        var warmupMode = _settings.Worker.WarmupMode?.Trim() ?? "AfterReady";
        var hasWarmup = _settings.Worker.WarmupScripts.Count > 0;
        if (hasWarmup)
            _logger.LogInformation("[System] WarmupMode: {Mode} ({Count} scripts)", warmupMode, _settings.Worker.WarmupScripts.Count);
        StartupInfoBridge.SetWarmupMode(warmupMode);

        var httpModuleList = _settings.Worker.HttpModules;
        var bgModuleList = _settings.Worker.BgModules;
        if (httpModuleList.Count > 0)
            _logger.LogInformation("[System] HTTP workers: loading {Count} modules: {Modules}", httpModuleList.Count, string.Join(", ", httpModuleList));
        if (bgModuleList.Count > 0)
            _logger.LogInformation("[System] BG workers: loading {Count} modules: {Modules}", bgModuleList.Count, string.Join(", ", bgModuleList));
        if (httpModuleList.Count > 0 && bgModuleList.Count > 0)
        {
            var shared = httpModuleList.Intersect(bgModuleList, StringComparer.OrdinalIgnoreCase).Count();
            StartupInfoBridge.SetModuleCounts(shared, httpModuleList.Count - shared, bgModuleList.Count - shared);
        }
        BuildPools(sw, warmupMode, enableHttp, enableBg);
    }

    private SharedScriptModules LoadModules(List<string> moduleList, string pool)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var before = _parsed.Count;
        var modules = SharedScriptModules.Load(ModuleManifests(moduleList.Count > 0 ? moduleList : null), _parsed, _logger);
        _logger.LogInformation("[System] {Pool} script modules parsed once and shared by every worker: {Count} ({Ms}ms)",
            pool, _parsed.Count - before, sw.ElapsedMilliseconds);
        return modules;
    }

    /// <summary>
    /// HTTP is signalled ready after its first worker so the API serves while the rest of the pool opens in parallel.
    /// </summary>
    private void BuildPools(System.Diagnostics.Stopwatch sw, string warmupMode, bool enableHttp, bool enableBg)
    {
        // Warmup normally runs on the HTTP first worker (unless WarmupMode=Background), but a node without
        // that pool runs it on the pool it does have, so warmup never silently gets skipped.
        var isBgWarmup = warmupMode.Equals("Background", StringComparison.OrdinalIgnoreCase);
        var warmupOnHttp = enableHttp && (!isBgWarmup || !enableBg);
        var warmupOnBg = enableBg && !warmupOnHttp;

        var typeManifests = (enableHttp ? ModuleManifests(_settings.Worker.HttpModules.Count > 0 ? _settings.Worker.HttpModules : null) : [])
            .Concat(enableBg ? ModuleManifests(_settings.Worker.BgModules.Count > 0 ? _settings.Worker.BgModules : null) : [])
            .Distinct(StringComparer.OrdinalIgnoreCase);
        if (SharedScriptModules.TypeDataBlocker(typeManifests) is { } blocker)
            _logger.LogInformation("[System] Type data: each worker keeps its own TypeTable ({Reason})", blocker);
        else
        {
            _sharedTypes = TypeTable.LoadDefaultTypeFiles();
            _logger.LogInformation("[System] Type data: one TypeTable shared by every worker; Update-TypeData is unavailable");
        }

        if (enableHttp)
        {
            _httpModules = LoadModules(_settings.Worker.HttpModules, "HTTP");
            var first = BuildWorker(isHttp: true);
            if (warmupOnHttp)
                RunWarmup(first, sw);
            AddToHttpPool(first);

            _httpReady.Set();
            _ready.Set();
            var functions = first.FunctionCount();
            StartupInfoBridge.SetHttpReady(sw.ElapsedMilliseconds, functions);
            _logger.LogInformation("[System] HTTP ready: 1 worker in {Ms}ms — API accepting requests ({FnCount} functions)",
                sw.ElapsedMilliseconds, functions);

            if (_httpPoolSize > 1)
            {
                foreach (var w in BuildWorkers(isHttp: true, _httpPoolSize - 1))
                    AddToHttpPool(w);
                StartupInfoBridge.SetHttpPoolFull(sw.ElapsedMilliseconds);
                _logger.LogInformation("[System] HTTP pool full: {Count} workers in {Ms}ms", _httpPoolSize, sw.ElapsedMilliseconds);
            }
        }
        else
        {
            // No Http role — no HTTP workers. Signal http-ready so any waiter (readiness mode / WaitForReady)
            // doesn't block on a pool this node never populates.
            _httpReady.Set();
            _ready.Set();
            _logger.LogInformation("[System] HTTP pool disabled ({Reason}) — no HTTP workers created",
                _httpPoolSize == 0 ? "Worker:HttpPoolSize=0" : "no Http role");
        }

        if (enableBg)
        {
            var bgSw = System.Diagnostics.Stopwatch.StartNew();
            _bgModules = LoadModules(_settings.Worker.BgModules, "BG");
            var first = BuildWorker(isHttp: false);
            if (warmupOnBg)
                RunWarmup(first, sw);
            AddToBgPool(first);

            var functions = first.FunctionCount();
            StartupInfoBridge.SetBgReady(sw.ElapsedMilliseconds, functions);
            _logger.LogInformation("[System] BG first worker ready in {Ms}ms — {FnCount} functions", bgSw.ElapsedMilliseconds, functions);

            if (_bgPoolSize > 1)
                foreach (var w in BuildWorkers(isHttp: false, _bgPoolSize - 1))
                    AddToBgPool(w);
        }
        else
        {
            _logger.LogInformation(
                "[System] BG pool disabled (no Background role, or Worker:BgPoolSize=0) — no BG workers created");
        }

        _bgReady.Set();

        // Pre-register all workers in metrics bridge so they appear in snapshots before first use
        RegisterAllWorkers();

        StartupInfoBridge.SetFullyReady(sw.ElapsedMilliseconds);
        _logger.LogInformation("[System] Pool fully ready: {Http} HTTP + {Bg} BG workers in {Ms}ms",
            _httpWorkerIds.Count, _bgWorkerIds.Count, sw.ElapsedMilliseconds);

        // Burst only once every pool is built, so startup is not slowed by extra HTTP workers competing for CPU.
        if (enableHttp && _httpBurstMax > 0)
        {
            var tick = TimeSpan.FromMilliseconds(Math.Clamp(_httpBurstIdleMs, 1000, 60_000));
            _httpBurstTrim = new Timer(_ => TrimHttpBurst(), null, tick, tick);
            _httpBurstReady = true;
            _logger.LogInformation("[System] HTTP burst: up to {Max} more workers for interactive requests, trimmed after {Idle}s idle",
                _httpBurstMax, _httpBurstIdleMs / 1000);
        }
    }

    private PowerShellWorker BuildWorker(bool isHttp) => OpenWorker(isHttp, BuildISS(isHttp));

    /// <summary>
    /// Open <paramref name="count"/> workers in parallel from one ISS. Built here, after the first worker's warmup,
    /// so process env vars that warmup set are copied into these runspaces too.
    /// </summary>
    private List<PowerShellWorker> BuildWorkers(bool isHttp, int count)
    {
        var iss = BuildISS(isHttp);
        var workers = new PowerShellWorker[count];
        Parallel.For(0, count, i => workers[i] = OpenWorker(isHttp, iss));
        return [.. workers];
    }

    private PowerShellWorker OpenWorker(bool isHttp, InitialSessionState iss)
    {
        var worker = NewWorker(iss);
        worker.Initialize(_repo, _apiBasePath, _settings, (isHttp ? _httpModules : _bgModules)?.Modules);
        return worker;
    }

    /// <summary>
    /// Run configured warmup scripts on a worker. Sets process-level env vars
    /// (visible to all workers) and primes caches. Non-fatal on failure.
    /// </summary>
    private void RunWarmup(PowerShellWorker worker, System.Diagnostics.Stopwatch sw)
    {
        if (_settings.Worker.WarmupScripts.Count == 0) return;

        var warmSw = System.Diagnostics.Stopwatch.StartNew();
        worker.Warmup(_settings);
        _logger.LogInformation("[System] Warmup completed in {Ms}ms (at {Total}ms)", warmSw.ElapsedMilliseconds, sw.ElapsedMilliseconds);
        StartupInfoBridge.SetWarmupDone(warmSw.ElapsedMilliseconds);
    }

    /// <summary>
    /// Pre-register all pool workers with WorkerMetricsBridge so they appear
    /// in snapshots even before their first checkout.
    /// </summary>
    private void RegisterAllWorkers()
    {
        foreach (var id in _httpWorkerIds)
            WorkerMetricsBridge.RegisterWorker(id, isHttp: true);
        foreach (var id in _bgWorkerIds)
            WorkerMetricsBridge.RegisterWorker(id, isHttp: false);
    }

    private void AddToHttpPool(PowerShellWorker worker)
    {
        Interlocked.Increment(ref _httpWorkers);
        Interlocked.Increment(ref _httpWorkersPlanned);
        _httpPool.Add(worker);
        _httpWorkerIds.Add(worker.Id);
    }

    private void AddToBgPool(PowerShellWorker worker)
    {
        _bgPool.Add(worker);
        _bgWorkerIds.Add(worker.Id);
    }

    /// <summary>
    /// Block until the pool has finished initializing, or the timeout expires.
    /// </summary>
    public bool WaitForReady(TimeSpan timeout) => _httpReady.Wait(timeout);

    /// <summary>
    /// Block until the BG worker pool is ready (scheduler/background tasks should wait on this).
    /// </summary>
    public bool WaitForBgReady(TimeSpan timeout) => _bgReady.Wait(timeout);

    /// <summary>
    /// Check out an HTTP worker. <paramref name="lowPriority"/> callers (API clients, background cache
    /// refreshes) only get a worker when no interactive request is waiting for one.
    /// </summary>
    public async Task<PowerShellWorker?> CheckoutHttpAsync(TimeSpan timeout, bool lowPriority = false)
    {
        // Wait for HTTP pool initialization before attempting checkout
        if (!_httpReady.IsSet)
            _httpReady.Wait(timeout);

        var holdsSlot = false;
        if (lowPriority && _apiClientSlots != null)
        {
            var waitStart = System.Diagnostics.Stopwatch.GetTimestamp();
            if (!await _apiClientSlots.WaitAsync(timeout).ConfigureAwait(false)) return null;
            holdsSlot = true;
            timeout -= System.Diagnostics.Stopwatch.GetElapsedTime(waitStart);
        }
        else if (!lowPriority && _httpBurstReady && _httpPool.Count == 0)
        {
            GrowHttpBurst();
        }

        if (await _httpPool.TryTakeAsync(lowPriority, timeout).ConfigureAwait(false) is { } w)
        {
            w.HoldsApiClientSlot = holdsSlot;
            w.CheckoutTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
            WorkerMetricsBridge.RecordCheckout(w.Id, isHttp: true);

            // Boost thread priority so HTTP requests get CPU preference over BG work
            try { Thread.CurrentThread.Priority = ThreadPriority.AboveNormal; }
            catch (Exception ex) { _logger.LogWarning("[Pool] Failed to set HTTP thread priority: {Error}", ex.Message); }

            return w;
        }
        if (holdsSlot) _apiClientSlots!.Release();
        return null;
    }

    /// <summary>
    /// A user request found every HTTP worker busy: build one more in the background, within HttpBurstMax, two at a
    /// time and only while the GC heap is under 80% of its limit. The waiting request takes whichever
    /// worker frees first, so it never waits on the build itself. Each finished build starts the next while more
    /// user requests wait than are being built for.
    /// </summary>
    private void GrowHttpBurst()
    {
        Volatile.Write(ref _lastUserWait, Environment.TickCount64);
        var memory = GC.GetGCMemoryInfo();
        if (memory.HeapSizeBytes > memory.TotalAvailableMemoryBytes / 5 * 4) return;
        if (Interlocked.Increment(ref _httpWorkersPlanned) > _httpPoolSize + _httpBurstMax)
        {
            Interlocked.Decrement(ref _httpWorkersPlanned);
            return;
        }
        if (Interlocked.Increment(ref _httpBurstBuilding) > MaxConcurrentBurstBuilds)
        {
            Interlocked.Decrement(ref _httpBurstBuilding);
            Interlocked.Decrement(ref _httpWorkersPlanned);
            return;
        }

        _ = Task.Run(() =>
        {
            PowerShellWorker? worker = null;
            try { worker = BuildWorker(isHttp: true); }
            catch (Exception ex) { _logger.LogError(ex, "[Pool] HTTP burst: building a worker failed"); }
            // Before the worker is handed out, so the request it serves can start another build straight away.
            Interlocked.Decrement(ref _httpBurstBuilding);
            if (worker == null)
            {
                Interlocked.Decrement(ref _httpWorkersPlanned);
                return;
            }
            WorkerMetricsBridge.RegisterWorker(worker.Id, isHttp: true);
            var workers = Interlocked.Increment(ref _httpWorkers);
            _httpPool.Add(worker);
            _logger.LogInformation("[Pool] HTTP burst: added W{Id} for interactive requests ({Workers}/{Max} HTTP workers)",
                worker.Id, workers, _httpPoolSize + _httpBurstMax);
            // Requests that arrived while two builds were running skipped their own build.
            if (_httpPool.PriorityWaiting > Volatile.Read(ref _httpBurstBuilding)) GrowHttpBurst();
        });
    }

    /// <summary>
    /// Once no user request has waited for HttpBurstIdleSeconds, dispose one free HTTP worker per call (the timer runs
    /// every minute, or every HttpBurstIdleSeconds when shorter) until the pool is back to HttpPoolSize.
    /// </summary>
    internal void TrimHttpBurst()
    {
        try
        {
            if (Volatile.Read(ref _httpWorkers) <= _httpPoolSize
                || Environment.TickCount64 - Volatile.Read(ref _lastUserWait) < _httpBurstIdleMs
                || _httpPool.TryTake() is not { } worker)
                return;

            var workers = Interlocked.Decrement(ref _httpWorkers);
            Interlocked.Decrement(ref _httpWorkersPlanned);
            WorkerMetricsBridge.DeregisterWorker(worker.Id);
            worker.Dispose();
            _logger.LogInformation("[Pool] HTTP burst: disposed idle W{Id} ({Workers}/{Base} HTTP workers)", worker.Id, workers, _httpPoolSize);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[Pool] HTTP burst: trim failed");
        }
    }

    public PowerShellWorker CheckoutBackground(CancellationToken ct)
    {
        _bgReady.Wait(ct);
        var w = _bgPool.Take(ct);
        w.CheckoutTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
        WorkerMetricsBridge.RecordCheckout(w.Id, isHttp: false);

        // Lower thread priority so HTTP workers get CPU preference under contention
        try { Thread.CurrentThread.Priority = ThreadPriority.Lowest; }
        catch (Exception ex) { _logger.LogWarning("[Pool] Failed to set BG thread priority: {Error}", ex.Message); }

        return w;
    }

    public void Reclaim(PowerShellWorker worker, bool isHttp, bool faulted = false)
    {
        if (worker.HoldsApiClientSlot)
        {
            worker.HoldsApiClientSlot = false;
            _apiClientSlots!.Release();
        }

        // Restore normal thread priority (HTTP was boosted, BG was lowered)
        try { Thread.CurrentThread.Priority = ThreadPriority.Normal; }
        catch (Exception ex) { _logger.LogWarning("[Pool] Failed to restore thread priority: {Error}", ex.Message); }

        // Track elapsed time since checkout
        var elapsedMs = worker.CheckoutTimestamp > 0
            ? (long)System.Diagnostics.Stopwatch.GetElapsedTime(worker.CheckoutTimestamp).TotalMilliseconds
            : 0;
        WorkerMetricsBridge.RecordReclaim(worker.Id, faulted, elapsedMs);
        worker.CheckoutTimestamp = 0;
        worker.InvocationCount++;

        if (worker.HungRun is { } hungRun)
        {
            _workerFaults.TryRemove(worker.Id, out _);
            Interlocked.Increment(ref _hungTotal);
            var stuck = Interlocked.Increment(ref _hungNow);
            _ = hungRun.ContinueWith(_ => Interlocked.Decrement(ref _hungNow), CancellationToken.None,
                TaskContinuationOptions.None, TaskScheduler.Default);
            _logger.LogError("[Pool] Replacing hung W{Id} ({Type}); {Stuck} abandoned worker(s) still blocked",
                worker.Id, isHttp ? "HTTP" : "BG", stuck);
            Replace(worker, isHttp);
            return;
        }

        bool needsReplace = false;

        if (faulted)
        {
            var faults = _workerFaults.AddOrUpdate(worker.Id, 1, (_, c) => c + 1);
            if (faults >= MaxConsecutiveFaults)
            {
                _logger.LogWarning("[Pool] Worker W{Id} hit {Faults} consecutive faults, replacing", worker.Id, faults);
                _workerFaults.TryRemove(worker.Id, out _);
                needsReplace = true;
            }
        }
        else
        {
            _workerFaults.TryRemove(worker.Id, out _); // Reset on success

            // Recycle worker after N invocations to reclaim native memory
            var recycleAfter = _settings.Worker.RecycleAfterInvocations;
            if (recycleAfter > 0 && worker.InvocationCount >= recycleAfter)
            {
                _logger.LogInformation("[Pool] Recycling W{Id} after {Count} invocations (native memory reclaim)",
                    worker.Id, worker.InvocationCount);
                needsReplace = true;
            }
        }

        if (needsReplace)
        {
            Replace(worker, isHttp);
            return;
        }

        if (isHttp) _httpPool.Add(worker); else _bgPool.Add(worker);
    }

    private void Replace(PowerShellWorker worker, bool isHttp)
    {
        var oldId = worker.Id;
        WorkerMetricsBridge.DeregisterWorker(oldId);
        worker.Dispose();

        // Build the replacement off the calling thread so the dispatch loop is not held for it. Capacity briefly drops
        // by 1 until this Task completes, but the thread that just finished a task returns to the dispatch loop.
        _ = Task.Run(() =>
        {
            try
            {
                var fresh = BuildWorker(isHttp);
                WorkerMetricsBridge.RegisterWorker(fresh.Id, isHttp);
                if (isHttp) _httpPool.Add(fresh); else _bgPool.Add(fresh);
                _logger.LogInformation("[Pool] Replaced W{OldId} → W{NewId} ({Type}) (background recycle)",
                    oldId, fresh.Id, isHttp ? "HTTP" : "BG");
            }
            catch (Exception ex)
            {
                if (isHttp)
                {
                    Interlocked.Decrement(ref _httpWorkers);
                    Interlocked.Decrement(ref _httpWorkersPlanned);
                }
                _logger.LogError(ex, "[Pool] Background recycle failed for W{OldId} ({Type}); pool capacity reduced by 1",
                    oldId, isHttp ? "HTTP" : "BG");
            }
        });
    }

    internal int WorkersBuilt => Volatile.Read(ref _nextId);

    private PowerShellWorker NewWorker(InitialSessionState iss) =>
        new(Interlocked.Increment(ref _nextId), iss, _logger)
        {
            StopGrace = TimeSpan.FromSeconds(_settings.Worker.StopGraceSeconds > 0 ? _settings.Worker.StopGraceSeconds : 30),
        };

    private InitialSessionState BuildISS(bool isHttp)
    {
        var modules = isHttp ? _httpModules : _bgModules;
        var iss = BuildISSWithImports(modules?.NativeImports ?? [], "BuildISS");
        foreach (var assembly in modules?.Assemblies ?? [])
            iss.Assemblies.Add(new SessionStateAssemblyEntry(Path.GetFileNameWithoutExtension(assembly), assembly));
        return iss;
    }

    /// <summary>
    /// Register configured SharedAssemblies on the InitialSessionState so the runspace's
    /// type resolver knows about them from creation. This complements the runtime
    /// [Reflection.Assembly]::LoadFile script in PowerShellWorker.Initialize() and ensures
    /// type literals (e.g. [CIPP.TestDataCache]) resolve in cloned/recycled runspaces.
    /// Logs each path so silent load failures during cold-start become observable.
    /// </summary>
    private void RegisterSharedAssemblies(InitialSessionState iss, string buildContext)
    {
        if (_settings.Worker.SharedAssemblies.Count == 0) return;

        foreach (var asmRelPath in _settings.Worker.SharedAssemblies)
        {
            if (string.IsNullOrWhiteSpace(asmRelPath)) continue;

            var asmPath = Path.GetFullPath(Path.Combine(_apiBasePath, asmRelPath));
            if (!File.Exists(asmPath))
            {
                _logger.LogError("[Pool] SharedAssembly missing for {Context}: {Path}", buildContext, asmPath);
                continue;
            }

            try
            {
                var asmName = Path.GetFileNameWithoutExtension(asmPath);
                iss.Assemblies.Add(new SessionStateAssemblyEntry(asmName, asmPath));
                _logger.LogDebug("[Pool] SharedAssembly registered for {Context}: {Name} ({Path})",
                    buildContext, asmName, asmPath);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[Pool] SharedAssembly registration failed for {Context}: {Path}",
                    buildContext, asmPath);
            }
        }
    }

    /// <summary>
    /// The app module manifests to load, filtered by <paramref name="moduleList"/> when given (else every module
    /// minus SkipModules), in directory order.
    /// </summary>
    private List<string> ModuleManifests(List<string>? moduleList)
    {
        var manifests = new List<string>();
        var modulesPath = Path.Combine(_apiBasePath, "Modules");
        if (!Directory.Exists(modulesPath)) return manifests;
        foreach (var moduleDir in Directory.GetDirectories(modulesPath))
        {
            var moduleName = Path.GetFileName(moduleDir);
            if (_settings.Worker.SkipModules.Contains(moduleName, StringComparer.OrdinalIgnoreCase))
                continue;
            if (moduleList != null && !moduleList.Contains(moduleName, StringComparer.OrdinalIgnoreCase))
                continue;
            if (FindModuleManifest(moduleDir, moduleName) is { } manifest)
                manifests.Add(manifest);
        }
        return manifests;
    }

    private InitialSessionState BuildISSWithImports(IEnumerable<string> modules, string buildContext)
    {
        var iss = InitialSessionState.CreateDefault();
        if (OperatingSystem.IsWindows())
            iss.ExecutionPolicy = Microsoft.PowerShell.ExecutionPolicy.Bypass;
        if (_sharedTypes is not null)
        {
            iss.Types.Clear();
            iss.Types.Add(new SessionStateTypeEntry(_sharedTypes));
        }

        RegisterSharedAssemblies(iss, buildContext);

        // Copy environment variables into the runspace
        foreach (System.Collections.DictionaryEntry env in Environment.GetEnvironmentVariables())
            iss.EnvironmentVariables.Add(new SessionStateVariableEntry((string)env.Key, env.Value, null));

        // Set PowerShell preference variables based on configured log level.
        // This controls which PS streams actually produce records for CRAFT to capture.
        // The value must be the ActionPreference enum: a string entry replaces the
        // type-constrained built-in with a raw string, and module code that re-binds it
        // (e.g. -Verbose:$VerbosePreference) then fails parameter binding.
        var logLevel = _settings.FileLogging.ParsedPowerShellLogLevel;
        if (logLevel <= Microsoft.Extensions.Logging.LogLevel.Trace)
            iss.Variables.Add(new SessionStateVariableEntry("VerbosePreference", System.Management.Automation.ActionPreference.Continue, "Set by CRAFT log level"));
        if (logLevel <= Microsoft.Extensions.Logging.LogLevel.Debug)
            iss.Variables.Add(new SessionStateVariableEntry("DebugPreference", System.Management.Automation.ActionPreference.Continue, "Set by CRAFT log level"));

        foreach (var module in modules)
            iss.ImportPSModule(new[] { module });
        return iss;
    }

    /// <summary>
    /// Find the best module manifest (.psd1) for a module directory.
    /// Prefers {ModuleName}.psd1 over other .psd1 files. Skips build.psd1.
    /// Returns null if no valid manifest found — the module will use its .psm1 via auto-import.
    /// </summary>
    private static string? FindModuleManifest(string moduleDir, string moduleName)
    {
        var manifests = Directory.GetFiles(moduleDir, "*.psd1", SearchOption.AllDirectories);
        // Filter out ModuleBuilder config files
        manifests = Array.FindAll(manifests, m =>
            !Path.GetFileName(m).Equals("build.psd1", StringComparison.OrdinalIgnoreCase));
        if (manifests.Length == 0) return null;
        return Array.Find(manifests, m =>
            Path.GetFileNameWithoutExtension(m).Equals(moduleName, StringComparison.OrdinalIgnoreCase))
            ?? manifests[0];
    }

    // Matches a FunctionsToExport assignment and its value in any form — a quoted scalar
    // ('*' / "*") or an @(...) array (possibly multi-line; function names never contain ')').
    // Used to rewrite the value to a freshly-computed explicit list on every run.
    private static readonly System.Text.RegularExpressions.Regex s_functionsToExportRegex = new(
        @"FunctionsToExport\s*=\s*(?:'[^']*'|""[^""]*""|@\([^)]*\))",
        System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>
    /// Pick the encoding to write a manifest back with, preserving its original BOM/encoding
    /// (CIPP ships a mix of UTF-16LE and UTF-8-without-BOM .psd1 files). Defaults to UTF-8 no BOM.
    /// </summary>
    private static System.Text.Encoding DetectManifestEncoding(byte[] bytes)
    {
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return new System.Text.UnicodeEncoding(bigEndian: false, byteOrderMark: true);
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            return new System.Text.UnicodeEncoding(bigEndian: true, byteOrderMark: true);
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
        return new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    }

    /// <summary>
    /// DEV ONLY. Rewrite each targeted module manifest's <c>FunctionsToExport</c> to the explicit list
    /// of functions the module exports (its Public/*.ps1 basenames — the same set the source .psm1 stub
    /// exports and that ModuleBuilder bakes in for production). This restores PowerShell name-based
    /// command auto-loading for modules that aren't eagerly imported into a pool.
    ///
    /// The list is regenerated from the current Public/*.ps1 set on every run — whether the manifest
    /// currently holds a wildcard or a previously-written explicit list — so functions added since the
    /// last run are picked up rather than skipped. The manifest is only written when the regenerated
    /// content differs, so an already-current manifest leaves the file (and the dev file-watcher) stable.
    ///
    /// Gated by Worker.DevExpandModuleExports (or CRAFT_DEV_EXPAND_EXPORTS=true). Mutates on-disk
    /// manifests, so this is intended for bind-mounted source in local dev only.
    /// </summary>
    private void ExpandModuleExportsForDev(string modulesPath)
    {
        var enabled = _settings.Worker.DevExpandModuleExports
            || string.Equals(Environment.GetEnvironmentVariable("CRAFT_DEV_EXPAND_EXPORTS"), "true", StringComparison.OrdinalIgnoreCase);
        if (!enabled) return;
        if (!Directory.Exists(modulesPath))
        {
            _logger.LogWarning("[DevExports] Modules path not found, skipping export expansion: {Path}", modulesPath);
            return;
        }

        // Target the configured module list, or every module dir (minus SkipModules) when empty.
        IEnumerable<string> moduleDirs;
        var configured = _settings.Worker.DevExpandModules;
        if (configured.Count > 0)
        {
            moduleDirs = configured
                .Select(name => Path.Combine(modulesPath, name))
                .Where(Directory.Exists);
        }
        else
        {
            moduleDirs = Directory.GetDirectories(modulesPath)
                .Where(dir => !_settings.Worker.SkipModules.Contains(Path.GetFileName(dir), StringComparer.OrdinalIgnoreCase));
        }

        var expanded = 0;
        foreach (var moduleDir in moduleDirs)
        {
            var moduleName = Path.GetFileName(moduleDir);
            try
            {
                var manifest = FindModuleManifest(moduleDir, moduleName);
                if (manifest == null) continue;

                var publicDir = Path.Combine(moduleDir, "Public");
                if (!Directory.Exists(publicDir))
                {
                    _logger.LogWarning("[DevExports] {Module}: no Public/ folder — left as-is", moduleName);
                    continue;
                }

                var functionNames = Directory
                    .EnumerateFiles(publicDir, "*.ps1", SearchOption.AllDirectories)
                    .Select(Path.GetFileNameWithoutExtension)
                    .Where(n => !string.IsNullOrWhiteSpace(n))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (functionNames.Count == 0)
                {
                    _logger.LogWarning("[DevExports] {Module}: no Public/*.ps1 functions found — left as-is", moduleName);
                    continue;
                }

                // Preserve the manifest's original encoding (some are UTF-16, most UTF-8-no-BOM).
                var rawBytes = File.ReadAllBytes(manifest);
                var encoding = DetectManifestEncoding(rawBytes);
                string content;
                using (var reader = new StreamReader(new MemoryStream(rawBytes), System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
                    content = reader.ReadToEnd();

                if (!s_functionsToExportRegex.IsMatch(content))
                {
                    _logger.LogWarning("[DevExports] {Module}: no FunctionsToExport entry to rewrite — left as-is", moduleName);
                    continue;
                }

                // Always regenerate the export list from the current Public/*.ps1 set so functions
                // added since the last run are picked up. PowerShell single-quoted strings escape a
                // quote by doubling it.
                var literal = string.Join(", ", functionNames.Select(n => $"'{n!.Replace("'", "''")}'"));
                var replacement = $"FunctionsToExport = @({literal})";
                var updated = s_functionsToExportRegex.Replace(content, replacement, count: 1);

                // Only write when the result actually changed — keeps the file mtime (and the dev
                // file-watcher) stable once the manifest already lists the current function set.
                if (string.Equals(updated, content, StringComparison.Ordinal)) continue;

                File.WriteAllText(manifest, updated, encoding);
                expanded++;
                _logger.LogInformation("[DevExports] {Module}: wrote FunctionsToExport with {Count} explicit functions", moduleName, functionNames.Count);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[DevExports] {Module}: failed to expand FunctionsToExport", moduleName);
            }
        }

        if (expanded > 0)
            _logger.LogInformation("[DevExports] Expanded wildcard exports in {Count} module manifest(s)", expanded);
    }

    public void Dispose()
    {
        // Nothing here owns unmanaged resources directly, but suppressing finalization keeps a
        // derived type that adds a finalizer from having to re-implement IDisposable to do it.
        GC.SuppressFinalize(this);
        _httpBurstTrim?.Dispose();
        while (_httpPool.TryTake() is { } h) h.Dispose();
        try { while (_bgPool.TryTake(out var w)) w.Dispose(); } catch (ObjectDisposedException) { }
        _bgPool.Dispose();
    }
}
