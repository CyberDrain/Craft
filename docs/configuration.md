# Craft Configuration Guide

Craft (CyberDrain Runtime for Apps, Functions, Tasks) is configured through ASP.NET Core's standard configuration system. All application-specific settings live under the `"App"` section.

## Where defaults come from

**Craft ships no `appsettings.json`.** Every setting's default is the C# property initialiser in
[`Services/CraftSettings.cs`](../Services/CraftSettings.cs) — that file is the single source of truth, and a
deployment that sets nothing at all gets exactly those values.

[`appsettings.example.jsonc`](../appsettings.example.jsonc) is an annotated reference listing every key
alongside its default. It is **documentation only**: the `.jsonc` extension keeps it out of the
`appsettings*.json` content glob in `Craft.csproj`, so it is never copied to the published output or the
container image. It carries comments, which strict JSON does not allow — hence the extension.

Copy out of it only the keys you are actually changing. Restating a default in your own config creates a
value that silently goes stale the day the default moves.

## Configuration Hierarchy

Settings are merged in priority order (highest wins):

1. **Environment variables** — `App__Worker__BgPoolSize=8`
2. **`Properties/launchSettings.json`** — profile env vars injected by `dotnet run` / Visual Studio (local dev only, ignored in Docker/production)
3. **`appsettings.{Environment}.json`** — e.g. `appsettings.Development.json` (loaded when `ASPNETCORE_ENVIRONMENT=Development`)
4. **`appsettings.json`** — supplied by *your* app, if you supply one (always loaded, all environments)
5. **C# property defaults** in `Services/CraftSettings.cs` — the floor; always present

Both appsettings files are optional. When both are present the environment-specific file overlays onto the
base — it doesn't replace it — and values in the environment file win for the same key. Note that both are
gitignored in this repo, since a local `appsettings.json` is the file most likely to hold a storage
connection string.

Environment variables use `__` (double underscore) as the section separator:

```
App__Worker__BgPoolSize=8
App__Auth__CookieName=my-session
App__Scheduler__CheckIntervalSeconds=60
```

In Docker Compose:

```yaml
environment:
  - App__Worker__BgPoolSize=8
  - App__Worker__HttpPoolSize=3
  - CRAFT_LOG_LEVEL=Debug
```

## Full Settings Reference

### Top Level

```jsonc
{
  "App": {
    "Name": "MyApp",  // Display name used in logs and diagnostics

    // Controls when Kestrel starts accepting connections:
    // "Immediate" — Kestrel starts first, init runs in background (default, fast startup)
    // "HttpReady"  — Kestrel starts after HTTP worker pool is ready
    // "AllReady"   — Kestrel starts after all worker pools are fully initialized
    "ReadinessMode": "Immediate",

    // Kestrel request timeout (seconds). Controls how long Kestrel waits for a complete
    // request (headers + body) before aborting. Does NOT control PowerShell execution time.
    // If not set (or 0): derives from Worker.HttpTimeoutSeconds if > 0, else no timeout.
    // Recommended: set slightly higher than HttpTimeoutSeconds to give workers time to respond.
    // Example: HttpTimeoutSeconds=120, KestrelTimeoutSeconds=130
    "KestrelTimeoutSeconds": 0
  }
}
```

---

### Limits (connections)

Behind a reverse proxy such as App Service's auth sidecar, every request in flight holds its own connection, so
`MaxConcurrentConnections` is really a cap on requests in flight. Once slow calls fill it, the health probe is refused
and the platform can recycle a healthy instance. The cap is split so that cannot happen:

```jsonc
{
  "App": {
    "Limits": {
      "MaxRequestBodyMB": 100,           // 0 = unlimited
      "AnonymousMaxRequestBodyKB": 5120, // requests with no signed-in caller; over it gets 413; 0 = off
      "MaxConcurrentConnections": 400,   // 0 or less = unlimited (the split below is then off)
      "ReservedConnections": 50,         // kept for the health path and /api/setup/health
      "ApiConnections": 200              // app-only API clients, all combined; 0 = no API cap
    }
  }
}
```

Every request except a health probe takes a slot from `MaxConcurrentConnections - ReservedConnections`, and an
app-only API client also takes one of `ApiConnections`. With no slot free, the request gets an immediate 429 with
`Retry-After` (the rate limiter's window) instead of holding its connection while it waits for a worker. The UI always
keeps at least `MaxConcurrentConnections - ReservedConnections - ApiConnections` (150 with the defaults), so keep
`ApiConnections` well below `MaxConcurrentConnections - ReservedConnections`. Static files are served before the
split and are not counted. `RateLimit:ApiConcurrencyLimit` still caps each API client on its own inside `ApiConnections`.

---

### Roles (split deployments)

Craft ships as **one image** that can run in split roles selected at runtime, so the cheap-to-scale static
frontend and the compute-heavy PowerShell backend can be deployed and scaled independently.

Three independent capabilities:

| Capability | Serves | Env flag | Config |
|---|---|---|---|
| **Frontend** | static web content from `Frontend/` | `CRAFT_SERVE_FRONTEND` | `App:Roles:Frontend` |
| **Http** | `/api` + auth (`/login`, `/.auth/*`, `/api/me`) via the HTTP pool | `CRAFT_SERVE_API` | `App:Roles:Http` |
| **Background** | scheduler / orchestrator / job-manager / stats via the BG pool | `CRAFT_RUN_BACKGROUND` | `App:Roles:Background` |

**Resolution (highest wins):**
1. If **any** role is explicitly set (env `CRAFT_SERVE_*`/`CRAFT_RUN_*` wins over `App:Roles:*`) → the host
   uses exactly those; unset roles default **off**. (So you declare roles by enabling what you want.)
2. Else (nothing set) → **all three on** — the default monolith.

If all three resolve off, the host fails fast (`EX_CONFIG`). The resolved set is logged at startup:
`[System] Roles: Frontend=on Http=off Background=off | ResponseCache=off Compression=on`.

**Presets** (combinations that fall out of the flags):

| Preset | Frontend | Http | Background | Use |
|---|:-:|:-:|:-:|---|
| `frontend` | ✓ | – | – | Pure static host (CDN origin), no PowerShell |
| `http` | – | ✓ | – | API-only node (does **not** process orchestrations — see caveat) |
| `background` | – | – | ✓ | Worker node — scheduler + orchestrator processing |
| `backend` | – | ✓ | ✓ | Self-contained API + workers, no frontend |
| `frontend+http` | ✓ | ✓ | – | App node without background workers |
| `combined` *(default)* | ✓ | ✓ | ✓ | The monolith |

A node without the **Http** role maps none of the API/auth handlers, so `/api`, `/.auth`, `/login` fall
through to static serving first (a **Frontend** node can expose e.g. `/api/me` from its own static dir) and
finally to `MapFallback` (which `404`s unmatched `/api`/`/.auth`). A node without the **Frontend** role serves
no static content and `404`s SPA routes.

A role-agnostic **health endpoint** is available in every mode (200 while the process is up; body reports
per-role readiness) — point Azure/K8s liveness at it. It defaults to `/healthz` and can be relocated or
disabled: `App:Health:Path` / `CRAFT_HEALTH_PATH` (e.g. `/status`) and `App:Health:Enabled` /
`CRAFT_HEALTH_ENABLED=false`.

> **⚠️ Orchestration caveat.** Triggering an orchestration and processing it must happen in the **same
> process** — the trigger is an in-process queue, not a durable cross-process one. A pure `http` node that
> triggers orchestrations will not run them. Any node that triggers orchestrations from HTTP must also carry
> the **Background** role: use **`backend`** or **`combined`**. A pure `background` node self-triggers via its
> own scheduler and processes in-process, which is fine.

```jsonc
"Roles": {
  "Frontend": true,   // null/unset = not explicitly set
  "Http": true,
  "Background": false
}
```

Docker Compose (env flags, same image):

```yaml
# frontend node (static origin behind a CDN)
environment: [ CRAFT_SERVE_FRONTEND=true ]

# api node (API only — no orchestration processing)
environment: [ CRAFT_SERVE_API=true, WEBSITE_AUTH_CLIENT_ID=..., AUTH_SECRET=... ]

# worker node (scheduler + orchestrator processing)
environment: [ CRAFT_RUN_BACKGROUND=true, AzureWebJobsStorage=... ]

# backend node (API + workers, no frontend) — self-contained backend
environment: [ CRAFT_SERVE_API=true, CRAFT_RUN_BACKGROUND=true, WEBSITE_AUTH_CLIENT_ID=..., AUTH_SECRET=..., AzureWebJobsStorage=... ]

# monolith (unchanged default) — no role flags
```

**Response cache & roles:** the API response cache (see [Cache](#cache)) defaults **on only when a node
serves both a browser UI and its API** (`combined` / `frontend+http`) and **off** otherwise. Override per node
with `App:Cache:Enabled` (bool) or `CRAFT_RESPONSE_CACHE=true/false`.

---

### Worker

Controls the PowerShell runspace pools that execute all scripts.

```jsonc
"Worker": {
  // Number of dedicated HTTP request workers. Each handles one request at a time.
  // Increase if you see HTTP requests queuing during concurrent load.
  // 0 = build no HTTP runspaces — for apps whose routes are all native C# endpoints.
  "HttpPoolSize": 2,

  // Number of background workers for scheduler, orchestrator, and queue tasks.
  // Higher = more parallel orchestrator tasks, but more memory.
  // 0 = build no BG runspaces — for apps whose scheduled work is all native C# tasks (the
  // scheduler and JobManager still run; native tasks execute on the .NET thread pool).
  "BgPoolSize": 4,

  // Extra HTTP workers built only for interactive (non-API-client) requests that find every HTTP worker
  // busy, up to this many beyond HttpPoolSize, and disposed again once no user request has waited for
  // HttpBurstIdleSeconds. API clients never hold more than HttpPoolSize workers at once, so this capacity
  // is always the users'. Not built while the GC heap is above 80% of its limit. 0 = off.
  // Env override: CRAFT_HTTP_BURST_MAX. SkuProfiles entries may set HttpBurstMax per tier.
  "HttpBurstMax": 0,
  "HttpBurstIdleSeconds": 600,

  // Run each worker's PowerShell pipeline on one reused thread instead of a new thread per invocation.
  // Default true — the biggest single per-request dispatch win (~50% of the PS-invoke cost, +68% throughput
  // on dispatch-bound load; see docs/dispatch-analysis.md), and matches the Azure Functions PS worker's
  // persistent runspace. Safe: each worker owns one runspace and serves one request at a time. Set false
  // only to A/B or if a module misbehaves on a long-lived pipeline thread.
  "ReuseRunspaceThread": true,

  // Minutes between timed memory trims (compacting full GC that hands freed heap back to the OS).
  // Runs alongside the every-100-invocations trim, sharing its 2-minute cooldown. 0 = disabled.
  "MemoryTrimIntervalMinutes": 5,

  // Maximum execution time (seconds) for HTTP request handlers.
  // When exceeded, the PowerShell pipeline is stopped and the worker is reclaimed.
  // 0 = no timeout (default). Recommended: 120-300 for HTTP endpoints.
  "HttpTimeoutSeconds": 0,

  // Maximum execution time (seconds) for background jobs (scheduler, orchestrator tasks).
  // When exceeded, the PowerShell pipeline is stopped and the worker is reclaimed.
  // 0 = no timeout (default). Recommended: 600-3600 for background jobs.
  "BgTimeoutSeconds": 0,

  // Grace (seconds) a timed-out or cancelled pipeline gets to stop. A pipeline blocked inside a .NET
  // call never sees the stop; past this grace its worker is abandoned and replaced, and the caller
  // gets the usual timeout. /healthz reports workers.hung / workers.hungTotal.
  "StopGraceSeconds": 30,

  // Extra env vars injected into every runspace.
  // Use "{ApiBasePath}" as a placeholder — replaced with the resolved API directory.
  "EnvVars": {
    "CIPPNG": "true",
    "MyCustomVar": "value"
  },

  // Additional env var names set to the API root path (alongside $env:CRAFT_ROOT).
  // Lets existing scripts use their own root variable without code changes.
  "RootPathVars": ["CIPPRootPath", "CIPPRoot"],

  // Scripts run once on the first worker for process-level warmup.
  // Errors are non-fatal (logged as warnings). Runs after module import.
  "WarmupScripts": [
    "Get-MyAuth | Out-Null",
    "$null = Get-Tenants -IncludeErrors"
  ],

  // .NET assemblies to load into each runspace (paths relative to API/).
  "SharedAssemblies": [
    "Shared/CIPPSharp/bin/CIPPSharp.dll"
  ],

  // Inject shared Synchronized Hashtables into module scopes.
  // Enables cross-runspace state sharing (e.g. token caches).
  "ModuleInjections": [
    {
      "Module": "CIPPCore",       // Target module name
      "Variable": "classictoken", // $script:classictoken inside the module
      "CacheKey": "ClassicTokenCache"  // Shared key — same key = same hashtable
    }
  ],

  // Scripts run after init on EVERY worker (not just the first).
  "PostInitScripts": [],

  // Module directory names to skip during import.
  // Use for test modules or legacy entrypoints you don't want loaded.
  "SkipModules": ["CippEntrypoints"],

  // Modules each pool preloads; empty preloads every module. Other modules still load on demand.
  "HttpModules": ["CIPPCore", "CIPPHTTP"],
  "BgModules": ["CIPPCore", "CIPPDB"],

  // JSON files to preload into PowerShell variables at startup.
  "JsonPreloads": [
    {
      "File": "Config/function-permissions.json",  // Relative to API/
      "Variable": "CIPPFunctionPermissions",       // Variable name (no $ prefix)
      "Scope": "global",    // "global" → $global:Var, "env" → $env:Var (raw JSON string)
      "AsHashtable": true   // true → case-insensitive Hashtable, false → PSObject
    }
  ]
}
```

**Memory impact:** Each worker consumes ~100–200 MB depending on module count. A config with `HttpPoolSize: 2` + `BgPoolSize: 4` uses ~6 workers × 150 MB ≈ 900 MB baseline. Scale accordingly.

**Startup behavior:** The first HTTP worker initializes sequentially and runs `WarmupScripts` (which set process-level state like auth tokens and caches). All remaining workers (HTTP + BG) initialize **in parallel** afterward, benefiting from the process-level state already set. With source (non-compiled) modules, parallel init significantly reduces startup time.

**How app modules load:** a script module (`.psm1` root, no binary root, nested or required modules, type/format data, `ScriptsToProcess` or top-level dot-sourcing) is parsed once per process and each worker builds it with `New-Module`. Anything else is imported per worker from its manifest. A shared module behaves like a manifest import with these differences, which modules can rely on:

- every function in the `.psm1` is exported, including ones `FunctionsToExport` leaves out (ModuleBuilder lists one function per file, and apps call the rest across modules); aliases and variables are not exported;
- `ModuleBase`, `Path` and `$PSScriptRoot` are the module's directory, and `& (Get-Module X) { }` works (ModuleInjections depend on it);
- `Version` reads `0.0`.

**PowerShell logging:** `powershell.config.json` next to `Craft.dll` (`$PSHOME`) sets `LogLevel` to `Warning`. Without it PowerShell formats a syslog entry for every command start and stop, which cost about 11% of all allocation in a CIPP cache collection.

---

### Auth

Controls authentication and the dev-mode auto-login principal.

```jsonc
"Auth": {
  // Cookie name for authenticated sessions
  "CookieName": "craft-session",

  // Azure Table used for user → role mappings
  "UserTableName": "allowedUsers",

  // Storage connection for the allowedUsers table.
  // If empty, uses AzureWebJobsStorage (same storage as the rest of the app).
  // Set this to point to a separate storage account for isolation.
  "UserStorageConnection": "",

  // Azure Table of tenants trusted to grant Entra app roles (see "App roles" below).
  // Empty (default) = the roles claim is ignored.
  "AppRoleTableName": "",

  // Roles assigned to the auto-login principal in Development mode.
  // Production uses real Azure AD auth — this is dev-only.
  "DevRoles": ["superadmin", "admin", "editor", "readonly", "authenticated", "anonymous"],

  // User ID GUID for the dev principal
  "DevUserId": "00000000-0000-0000-0000-000000000000",

  // UPN/email for the dev principal
  "DevUserDetails": "developer@localhost",

  // PowerShell function dispatched for /api/me.
  // Empty string = use the literal "me" as the endpoint name.
  // The PS function (or its MeEndpointHandler wrapper) owns the response shape —
  // /api/me passes status code and body through unchanged.
  "MeEndpointFunction": "me",

  // Optional wrapper PS function invoked for /api/me instead of MeEndpointFunction directly.
  // When set, the handler receives the standard Request/TriggerMetadata parameters and is
  // expected to dispatch internally based on Request.Params.CIPPEndpoint (which is set to
  // MeEndpointFunction). When empty (default), MeEndpointFunction is invoked directly.
  // Example (CIPP): "New-CippCoreRequest"
  "MeEndpointHandler": "",

  // When true (default), any user who authenticates against the configured Azure AD tenant
  // is allowed in — even if they're not in the allowedUsers table.
  // Users not in the table get ["authenticated", "anonymous"] as default roles.
  // The hosted app can then do its own role resolution (e.g. via Entra group mapping).
  // When false, only users explicitly listed in the allowedUsers table can log in.
  // Override via env var: App__Auth__AllowAllTenantUsers=false
  "AllowAllTenantUsers": true
}
```

---

### Scheduler

Drives the cron-based background task system.

```jsonc
"Scheduler": {
  // JSON file containing task definitions (looked up in API/Config/ then API/).
  // Must be a JSON array of task objects with Id, Command, Cron, Priority, etc.
  "ConfigFile": "CIPPTimers.json",

  // How often (seconds) the scheduler checks for due tasks.
  "CheckIntervalSeconds": 30,

  // Table recording each timer's LastFired / NextFire (jitter included), one row per task Id
  // in partition "Timer". Empty = not recorded.
  "StateTable": ""
}
```

**Task file format** (e.g. `CIPPTimers.json`):

```json
[
  {
    "Id": "unique-guid",
    "Command": "Start-MyOrchestrator",
    "Description": "Nightly data collection",
    "Cron": "0 0 3 * * *",
    "Priority": 10,
    "RunOnProcessor": true,
    "IsSystem": true
  }
]
```

- **Cron** — 6-field format (seconds included): `sec min hour day month weekday`
- **Priority** — Lower number = higher priority in the job queue
- **IsSystem** — System tasks can't be disabled from the UI

**How `Command` resolves.** Native-first: if a scanned assembly ships a
`[CraftScheduledTask("<Command>")]` class (see [Native C# endpoints](#native-c-endpoints-and-scheduled-tasks)),
the timer fires that; otherwise the PowerShell script table is consulted, exactly as before. A name
present in both worlds fires the native task and logs the shadowed PowerShell function — same rule,
same visibility, as route collisions. `IsOrchestratorOverride` is not supported on native commands
(the planner/task split is a PowerShell construct; native code does its own fan-out) and is rejected
at load with an error naming the timer.

---

### Background concurrency limiter

Gates how many background/orchestrator tasks run at once, on top of the `Worker.BgPoolSize` runspaces. These
are **root-level** config keys (set at the top of `appsettings.json` or as env vars, not under `App:`).
By default it starts narrow and ramps slowly, to keep idle memory low; tune it for bursty fan-out.

| Key | Default | Effect |
|---|---|---|
| `BackgroundBaseConcurrency` | `clamp(cores, 2, 4)` | starting width when idle |
| `BackgroundScaleUpAfterSeconds` | `15` | how long the queue must be backed up before ramping (doubles per 10s tick) |
| `BackgroundMaxConcurrency` | `BgPoolSize` | ceiling |
| `BackgroundBurstToCeiling` | `false` | jump straight to the ceiling the moment tasks queue, skipping the ramp — **~2.7× faster fan-out** for bursts shorter than the ramp dwell (see docs/orch-analysis.md) |
| `BackgroundOverSubscribe` | `0` | admit this many tasks *above* the ceiling so they can do their pre-invoke table write and queue at the worker checkout while the pool stays full (helps only up to Azure Table write throughput) |
| `BackgroundHttpPressureThreshold` | `HttpPoolSize/2` | busy-HTTP-worker count that throttles BG to 2; `0` disables |
| `BackgroundHttpPressureAfterSeconds` | `10` | how long HTTP pressure must persist before throttling |

```jsonc
// top level of appsettings.json (NOT under "App"):
"BackgroundBurstToCeiling": true,     // fill the pool immediately on a fan-out burst
"BackgroundScaleUpAfterSeconds": 5    // or: ramp sooner without going straight to ceiling
```

---

### Orchestrator

Fan-out/fan-in task execution. Every run's state lives in storage — one partition of `{Prefix}Work` per
run, where each task is one row and every state change is one partition transaction — so a restart has
nothing to recover: claims held by a stopped process lapse and are taken again.

```jsonc
"Orchestrator": {
  // Prefix for Azure Tables: {Prefix}Work, {Prefix}Ready, {Prefix}Names, {Prefix}Finished, {Prefix}TaskResults.
  // The previous design's {Prefix}Queue/QueueIndex/Tasks/Runs/Results tables are dropped at startup.
  "TablePrefix": "Orchestrator",

  // PS function that executes individual tasks. Receives TaskJson parameter.
  // Default: "Invoke-CraftTask" (provided in CraftRuntime/)
  "GenericTaskFunction": "Invoke-CraftTask",

  // PS function for queue-triggered commands. Receives Cmdlet + ParametersJson.
  // Default: "Invoke-CraftQueueTask" (provided in CraftRuntime/)
  "QueueTaskFunction": "Invoke-CraftQueueTask",

  // PS function for post-execution aggregation. Receives FunctionName + ResultsPath, where
  // ResultsPath is a JSON Lines file (one task result per line) that the host writes before
  // the call and deletes after it. Read it a line at a time: it holds the whole run's results,
  // 50-150MB on large runs, and not materialising that as a string is the point of passing a
  // path. A replacement must declare -ResultsPath; the former -ResultsJson parameter is gone.
  // Default: "Invoke-CraftPostExecution" (provided in CraftRuntime/)
  "PostExecFunction": "Invoke-CraftPostExecution",

  // Max task interruptions (host crash/restart) before marking Failed; also PostExecution attempts.
  "MaxRetries": 3,

  // Retention sweep. A run that finished longer ago than RetentionHours is removed with its Work and
  // Results partitions, and a run still unfinished RetentionHours after it started is abandoned (deleted,
  // no post-execution). Abandoning also runs at startup before anything is claimed. Runs once at startup
  // and then every CleanupIntervalHours; 0 keeps only the startup pass. Once a day it also scans for rows no
  // index reaches (Work partitions without a run header, Results partitions and name rows of runs that have
  // none, older than an hour) and deletes them, so storage stays bounded after any interrupted delete.
  "RetentionHours": 24,
  "CleanupIntervalHours": 4
}
```

All three function settings have sensible defaults provided by the `CraftRuntime/` scripts. Most apps only need to set `TablePrefix`.

A table that goes missing while the host is running — deleted through table maintenance, or by a reset
that cleared the orchestrator's state — is recreated by the next read or write that notices it, and that
operation is retried. If the table was only just dropped, the service refuses to recreate it for a while
(Azure documents "at least 40 seconds"; about a minute in practice) and the operation waits that out, up
to two minutes. A batch write into a missing table used to fail silently until the next restart.

**Queuing orchestrator runs from PowerShell:**

Call `Start-CraftOrchestrator` (provided in `CraftRuntime/`) to queue a fan-out run:

```powershell
Start-CraftOrchestrator -InputObject @{
    OrchestratorName = 'MyDataCollection'
    Batch = @(
        @{ FunctionName = 'CollectData'; TenantFilter = 'contoso.com' }
        @{ FunctionName = 'CollectData'; TenantFilter = 'fabrikam.com' }
    )
    PostExecution = @{ FunctionName = 'AggregateResults' }
}
```

This bridges into the C# `OrchestratorService` via `OrchestratorBridge`. Applications can provide their own wrapper function (e.g. CIPP uses `Start-CIPPOrchestrator` for dual-boot compatibility) — just have it call `[Craft.Services.OrchestratorBridge]::QueueOrchestration()` internally. A wrapper **must pass the parent run name explicitly** (read `RunName` from the stamped `$global:CraftOperationContext`, as `Start-CraftOrchestrator` does) — the bridge cannot discover it on its own from the pipeline thread, and without it a parent run finalizes (and runs its `PostExecution`) before the child runs it spawned complete.

**How orchestration works:**
1. A scheduler task or HTTP endpoint calls `Start-CraftOrchestrator` with a batch
2. The PS bridge queues it to the C# `OrchestratorService` via `OrchestratorBridge`
3. Tasks are dispatched through the `JobManager` with priority ordering
4. State is persisted to Azure Table Storage after every change
5. On restart, interrupted tasks resume automatically
6. After all tasks finish, optional `PostExecution` aggregates results and can start a second phase

**Shutdown (top-level keys or environment variables):** on SIGTERM the HTTP API and frontend keep serving and the
scheduler keeps firing while background work drains; only then does Kestrel stop.

| Key | Default | Meaning |
| --- | --- | --- |
| `ShutdownGraceSeconds` | `WEBSITES_CONTAINER_STOP_TIME_LIMIT`, else 30 | How long the platform waits before killing the process. The host's shutdown timeout. |
| `ShutdownDrainSeconds` | grace less max(5, grace / 12): 120 → 110, 30 → 25 | How much of the grace running work gets before Kestrel stops. Capped at the grace. |

During a restart the old and new container run side by side; each timer slot is claimed in the scheduler's
`StateTable` (`TimerSlot` partition) so only one of them fires it.

---

### Cache

In-memory index + disk-backed (`_cache/`) response cache for HTTP `List*` GET endpoints.

```jsonc
"Cache": {
  // Whether the cache is active. Omit (default) for auto: ON only when this node serves BOTH a browser UI
  // and its API (combined / frontend+http roles), OFF for api-only, worker-only and static-only nodes.
  // Set true/false to force it. Env override (wins): CRAFT_RESPONSE_CACHE=true/false.
  // When disabled, no _cache/ directory is created or scanned and all get/set operations are no-ops.
  // "Enabled": true,

  // Bytes budget for the in-memory body tier (LRU over the disk cache) — a HIT returns the body from RAM
  // instead of re-reading the file. Default 64 MiB; 0 = disk-only. Gain scales with response
  // size (+44% throughput for small List* responses, +157% at ~150KB; see docs/cache-analysis.md).
  "MaxMemoryBytes": 67108864,

  // Maximum cached responses held in memory
  "MaxEntries": 1000,

  // Default TTL (seconds) for cached responses
  "DefaultTtlSeconds": 600,

  // Query parameter that drops the caller's own cached entries (within ScopeParam, when sent) when "true"
  "InvalidateParam": "InvalidateCIPPCache",

  // Query parameter for scoped invalidation (e.g. per-tenant).
  // A successful (2xx) write clears every caller's entries; with this set, only those with its scope value.
  "ScopeParam": "tenantFilter",

  // Endpoints never cached, whatever the query string says.
  // Case-insensitive; "*" matches any run of characters.
  "ExcludedEndpoints": ["ListLogs", "ListScheduled*"],

  // Query parameter a request must carry before its response may be cached at all.
  // Empty (default) = every eligible read is cached.
  "RequiredParam": "tenantFilter",

  // Values of RequiredParam that skip the cache (case-insensitive).
  "ExcludedParamValues": ["AllTenants"],

  // Request header that bypasses the cache for a single call. Empty disables the check.
  "NoCacheHeader": "x-craft-no-cache",

  // Request headers whose values are part of the cache key, added to the built-in
  // Accept, Accept-Language, Host, Origin and X-Forwarded-Host. Defaults cannot be removed.
  "KeyHeaders": ["x-forwarded-for"],

  // Per-endpoint TTL overrides (seconds). Key = endpoint name.
  "EndpointTtl": {
    "ListTenants": 300,
    "ListUsers": 120
  }
}
```

#### What gets cached

A response is cached only when **both** gates agree:

1. **The handler** is a side-effect-free read — a `GET` to a `List*` endpoint. This is the naming
   convention, and it is not configurable.
2. **The request** passes the admission policy below.

The policy is evaluated in this order, and the first failure wins:

| Gate | `X-Cache-Bypass` when it fails |
| --- | --- |
| Endpoint matches `ExcludedEndpoints` | `excluded-endpoint` |
| `NoCacheHeader` sent with any value other than `false`/`0`/`no` | `no-cache-header` |
| `RequiredParam` missing from the query string | `missing-required-param` |
| `RequiredParam` present but blank | `empty-required-param` |
| `RequiredParam` value listed in `ExcludedParamValues` | `excluded-param-value` |

A bypassed request neither reads from nor writes to the cache, so it can never collide with an entry
stored by a differently-scoped caller, and it answers with `X-Cache: BYPASS`. `X-Cache: MISS` still
means what it always did — the request was eligible and there was simply no entry for it.

All of these are inert by default (`RequiredParam` empty, no excluded values, no excluded endpoints),
so an existing deployment that upgrades keeps caching exactly what it cached before until it opts in.

**`ExcludedEndpoints` vs `RequiredParam`.** They cover different cases and are worth using together.
`RequiredParam` classifies in bulk: everything that does not take the scoping parameter drops out
without anyone having to enumerate it. `ExcludedEndpoints` handles the exceptions that rule cannot see
— an endpoint that *does* take `tenantFilter` and is still a poor cache candidate, because it is
cheap, near-realtime, or answered per user rather than per tenant. Patterns accept `*` anywhere
(`ListLog*`, `*Logs`, `List*Audit*`), matched case-insensitively against the endpoint name as it
appears in the route.

**`KeyHeaders`.** The key always includes the caller (a hash of the principal's user id), every query
parameter except `InvalidateParam`, and the values of `Accept`, `Accept-Language`, `Host`, `Origin` and
`X-Forwarded-Host`. Add any other request header that changes a response, such as a client IP an access
check reads (`X-Forwarded-For`, already reduced to the trusted client address). An absent header keys as an
empty value. Never add credentials (`Authorization`, `Cookie`) or headers that differ on every call. Every query
name, query value and header value is percent-encoded in the key, so no value can line one caller's key up with
another's.

### Coalescing

Runs identical in-flight reads once. A `GET` to a `List*` endpoint that repeats one still running for the
same caller (same cache key, see `KeyHeaders` above) waits for that run instead of taking a worker of its
own, and every waiter gets the same response, whatever its status. The run is stopped only when every
waiter has disconnected; if the first caller leaves, the others still get the result. A caller's own write
stops new joins on that caller's running reads. A request asking for fresh data (`NoCacheHeader`, or
`InvalidateParam=true`) never joins and queues like any other request. Anonymous requests are never coalesced.

```jsonc
"Coalescing": {
  // Off by default. Env override (wins): CRAFT_REQUEST_COALESCING=true/false.
  "Enabled": true,

  // Endpoints never coalesced. Case-insensitive; "*" matches any run of characters.
  "ExcludedEndpoints": []
}
```

For `RateLimit:ApiConcurrencyLimit` the run holds the client's permit, taken when it starts, so a waiting duplicate
holds none. A run refused a permit answers 429 with `Retry-After` to all its waiters. A background refresh of a cached
entry takes a permit too, and is skipped while the client is at its limit. A duplicate answers with
`X-Coalesced: <flight id>`. Log lines: `[HTTP] /API/<endpoint> joined flight <id> waiters=<n>`
on each join, and once per flight that had any joins, `[HTTP] <id> coalesced <function> joined=<n> left=<n>
<status> <ms>ms` or `[HTTP] <id> coalesced <function> cancelled - no waiters left after <ms>ms`.

**Why require a parameter at all.** `List*` endpoints that take no scope parameter — a tenant list, a
log tail, the scheduler view — are usually fast, query-shaped and answered per user. Caching them buys
little and invites key collisions between users whose results legitimately differ. Requiring
`tenantFilter` keeps the cache to the calls where it pays for itself, and, because every cached key
then contains `tenantFilter=…`, it also makes `ScopeParam` invalidation exact.

Per-call bypass:

```bash
curl -H "x-craft-no-cache: true" https://example/API/ListUsers?tenantFilter=contoso.com
```

---

### Scripts

Controls where the host discovers PowerShell scripts.

```jsonc
"Scripts": {
  // Module directories (under API/Modules/) scanned for HTTP endpoint functions.
  // All HTTP-category functions become /api/{route} endpoints.
  // If a function starts with "Invoke-", that prefix is stripped for the route.
  "HttpModules": ["CIPPHTTP"],

  // Optional global HTTP handler. When set, ALL /API/{endpoint} routes dispatch through
  // this PS function instead of invoking Invoke-{endpoint} directly. The endpoint name
  // is passed via Request.Params.CIPPEndpoint so the handler can dispatch internally.
  // Use when the hosted app expects all routes to go through a common router
  // (e.g. CIPP's New-CippCoreRequest which performs Test-CIPPAccess + telemetry).
  "HttpHandler": "New-CippCoreRequest",

  // Directories (under API/) scanned for background scripts.
  // These are deployed as Function:\ items on each worker.
  "BackgroundScriptDirs": [],

  // RBAC metadata extraction from comment-based help (.ROLE, .FUNCTIONALITY)
  "PermissionExtraction": {
    "Enabled": true,
    "Modules": ["CIPPHTTP"],
    "OutputFile": "Config/function-permissions.json"
  }
}
```

### Native C# endpoints and scheduled tasks

HTTP endpoints and scheduled tasks written in C#, hosted alongside the PowerShell ones. Off unless
you name the assemblies to scan; costs nothing when off.

```jsonc
"Endpoints": {
  "Enabled": true,

  // Absolute, or relative to the API base path.
  "Assemblies": ["bin/MyApp.dll"],

  // What to do when a native endpoint claims a route a PowerShell function already has:
  // PreferNative (default) | PreferPowerShell (instant rollback) | Fail (right for CI).
  "OnCollision": "PreferNative",

  // Refuse to start when Central-dispatch endpoints exist but no ICraftEndpointHandler was found.
  // Default false. Set true (in CI at minimum) when authorization lives in the central handler.
  "RequireHandler": false,

  // Blanket in-flight limit for endpoints that declare none, and per-route overrides.
  // With HttpPoolSize=0 nothing else caps concurrent work — see the comments in EndpointSettings.cs.
  "MaxConcurrency": 0,
  "Concurrency": { "GeoDBDownload": 4 },
  "QueueTimeoutSeconds": 0
}
```

The assembly scan discovers four things:

| Contract | Purpose |
|---|---|
| `ICraftEndpoint` + `[CraftEndpoint("Route")]` | An HTTP endpoint at `/API/{Route}` |
| `ICraftEndpointHandler` | THE central entrypoint — at most one per app |
| `ICraftScheduledTask` + `[CraftScheduledTask("Command")]` | A scheduled task fired from the timer file |
| `ICraftServiceModule` | DI registrations for an app with no `Program.cs` of its own |

**The central handler.** The native counterpart of `Scripts:HttpHandler`: one place every
authenticated API call funnels through (resolve principal → check role/plan → invoke, or refuse).
It wraps the endpoint (`HandleAsync(request, invokeEndpoint, ct)`), so it can short-circuit,
pass through, or post-process. Endpoints opt out per-route in code:

```csharp
[CraftEndpoint("StripeWebhook", Dispatch = EndpointDispatch.Direct)]   // signature IS the auth
[CraftEndpoint("QrRedirect", Dispatch = EndpointDispatch.Direct)]      // deliberately anonymous
[CraftEndpoint("EditLink", Role = "qr.edit")]                          // Central (default) — handler
                                                                       // reads Role off request.Endpoint
```

`Dispatch` defaults to `Central`, so a route that never thought about it gets the application's
authorization rather than becoming accidentally public. Direct routes are listed in the startup log —
that line is the security-review checklist. Two handlers fail startup (which one ran would be
assembly scan order); zero is legal and means every endpoint dispatches direct, exactly the
pre-handler behaviour. `ICraftEndpointFilter` still runs before *every* endpoint including Direct
ones — filters are for telemetry and throttling that public routes must not escape; the handler is
for authorization, which is precisely what a public route opts out of.

**Native scheduled tasks.** Fired by the scheduler from the same timer file as PowerShell commands
(`Command` resolves native-first — see [Scheduler](#scheduler)), enqueued through the same
`JobManager`, so priority ordering, job records and the background concurrency limiter apply
unchanged. They run on the .NET thread pool: no runspace is involved, which is what makes the
all-native configuration real —

```
Worker:HttpPoolSize=0   no HTTP runspaces (all routes native)
Worker:BgPoolSize=0     no BG runspaces  (all scheduled work native)
```

With both at 0 the container hosts no PowerShell at all and startup logs
`No PowerShell pools — native endpoints/tasks only`. One semantic difference to design for:
`Worker:BgTimeoutSeconds` stops a PS pipeline forcibly, but a native task is cancelled
*cooperatively* — pass the token to everything that accepts one, because a task that ignores it
runs on.

---

### Realtime (SSE)

Identity-gated Server-Sent Events channel at `/.craft/events`, fed in-process by
`[Craft.Services.RealtimeBridge]::Publish(...)` from PowerShell. See [realtime-bridge-plan.md](realtime-bridge-plan.md).

**Off by default — opt in.** Set `Enabled: true` (or `CRAFT_REALTIME_ENABLED=true`, which wins over config).
While off the endpoint is not mapped, `Publish` calls are no-ops, and no state or timer is held. When on, the
endpoint is still only mapped by nodes carrying the **Http** or **Frontend** role.

```jsonc
"Realtime": {
  "Enabled": false,           // opt-in switch — set true to serve /.craft/events

  // Tuning (defaults shown)
  "MaxMessageBytes": 16384,   // per-event data cap; over this the payload is dropped and a 413 frame is sent
  "MaxActiveJobs": 10000,     // max stored (userId, jobId) entries
  "MaxConnections": 1000,     // max concurrent SSE streams
  "MaxConnectionsPerUser": 5, // max streams one user may hold (0 = no limit); over it gets 429
  "PerConnectionQueue": 256,  // buffered frames per connection before the oldest is dropped
  "HeartbeatSeconds": 20,     // keep-alive comment interval
  "EntryTtlMinutes": 30       // how long a job's last frame (an "end" included) stays for reconnect replay
}
```

A stream opens only for a signed-in user: the principal Craft's auth middleware resolved must carry a role
other than `anonymous`, so app-only API clients and anonymous callers get a 401. The browser never names a
job. The app grants a job to the user from the authenticated request that started it, and events for that
job then reach that user only:

```powershell
$User = $Request.Headers.'x-ms-client-principal-name'
[Craft.Services.RealtimeBridge]::Watch($User, $JobId)     # grant; the app publishes with Notify
[Craft.Services.RealtimeBridge]::WatchRun($User, $QueueId) # grant, and Craft pushes the run status itself
[Craft.Services.RealtimeBridge]::Notify($JobId)            # from any worker: signal every granted user
```

`WatchRun` pushes what `QueueStatusBridge.GetRun($QueueId)` returns, every 3 seconds while the counts or a
task's status change, ending with an `end` frame when the run finishes. A run that has not appeared within 10
minutes ends with `status: "NotFound"`. One read of the run summaries serves every watch. The status is
app-neutral (camelCase); shaping it for a UI is the app's job:

```jsonc
{
  "runName": "SyncOrchestrator-6f1c2b8e-...", "reference": "...", "label": "Sync users", "link": "",
  "status": "Running",            // Queued | Running | Completed | CompletedWithErrors
  "total": 16, "queued": 0, "running": 1, "completed": 14, "failed": 1,
  "startedUtc": "2026-10-08T01:31:41Z",
  "tasks": [ { "name": "Push-Sync_contoso.com", "status": "Completed", "at": "2026-10-08T01:31:45Z" } ]
}
```

A queue id that spans several runs (chained continuations, child runs named with the same id) is rolled up into
one status. `GetRuns($Lookup)` returns the same shape per run. Counts follow the task list when it holds every
task, so they never trail it; the status follows storage, so a run is never reported done before it and any
child it waits on have finished.

The stream is compressed by the `/api` compressor under the same switch (`App:Api:Compression` /
`CRAFT_API_COMPRESSION`) and level: br or gzip as the browser accepts, one compression context per connection, so
the repeated keys and tenant names of successive frames compress against each other. Each batch of frames is
flushed as it is written, so compression never delays an event.

### Frontend

EasyAuth handles auth, redirects, and excluded paths at the App Service platform layer (see `Setup.UnauthenticatedClientAction` and `Setup.ExcludedPaths`). CRAFT only adds response headers EasyAuth doesn't touch — currently just CSP.

```jsonc
"Frontend": {
  // Content-Security-Policy applied to all responses. Null/empty = no CSP set.
  "ContentSecurityPolicy": "default-src 'self' https: blob: 'unsafe-eval' 'unsafe-inline'; connect-src 'self' https: blob: data:; object-src 'self' blob:; img-src 'self' blob: data: *"
}
```

If you override this, keep `'self'` in both `default-src` and `connect-src`. A policy that only lists the `https:` scheme blocks the app's own same-origin `fetch` calls whenever it is reached over http — behind a TLS-terminating proxy, self-hosted, or in local docker. `'self'` permits exactly one origin, so it does not widen a policy that already allows every `https:` host.

Keep `data:` in `connect-src` as well. Emscripten `SINGLE_FILE` builds inline their WebAssembly as a `data:application/octet-stream;base64,…` URL and then `fetch` it, which `connect-src` gates — wasm-backed layout and parsing libraries are commonly shipped this way. Such loaders normally fall back to decoding the base64 in JavaScript, so blocking it costs a failed request and a console error rather than breaking the feature, but there is no reason to pay for it. It belongs in `connect-src` and not in `default-src`, which would also hand `data:` to `script-src`.

---

## Environment Variables

These are process-level variables read directly (not part of `App:*`):

| Variable | Default | Description |
|----------|---------|-------------|
| `CRAFT_LOG_LEVEL` | `Information` | Minimum log level for file/console output and PowerShell stream capture. Values: `Trace`, `Debug`, `Information`, `Warning`, `Error`, `Critical`. At `Debug`, Write-Debug is captured; at `Trace`, Write-Verbose is also captured. Overrides `App:FileLogging:LogLevel` in appsettings. `App:FileLogging:PowerShellLogLevel` (or `App__FileLogging__PowerShellLogLevel`) narrows the PowerShell capture on its own, e.g. `Information` for no Write-Verbose/Write-Debug in production while the .NET log level stays at `Trace`. |
| `CRAFT_ROOT` | *(auto-set)* | API base path — set automatically, available as `$env:CRAFT_ROOT` in PS |
| `CRAFT_DEV_FRONTEND_URL` | `http://localhost:3000` | Dev mode: proxy frontend requests to this URL (hot-reload) |
| `CRAFT_REALTIME_ENABLED` | *(unset)* | `true`/`false` — realtime SSE channel at `/.craft/events`. Overrides `App:Realtime:Enabled` (which defaults to **off**) |
| `AzureWebJobsStorage` | *(required)* | Azure Storage connection string for Table Storage |
| `ASPNETCORE_ENVIRONMENT` | `Production` | `Development` enables dev auth, dev errors, frontend proxy |

### Authentication Environment Variables

These configure the built-in Azure AD / Entra ID OIDC authentication. When set, Craft handles login, token validation, session cookies, and user authorization via the `allowedUsers` Azure Table.

| Variable | Required | Description |
|----------|----------|-------------|
| `WEBSITE_AUTH_CLIENT_ID` | Yes (prod) | Azure AD app registration client/application ID |
| `AUTH_SECRET` | Yes (prod) | Azure AD client secret for the app registration |
| `WEBSITE_AUTH_AAD_ALLOWED_TENANTS` | No | Comma-separated tenant IDs allowed to sign in to a multi-tenant (`common` issuer) app; App Service rejects other tenants. Unset = any tenant. Written by the setup wizard's *Restricted Multi-Tenant* mode |

When **none** of these are set, Craft's auth is unconfigured — the `/login` endpoint returns an error and API requests receive no identity header. In **Development** mode, a dev principal is injected automatically (see `Auth.DevRoles`).

These variable names are intentionally compatible with Azure App Service's built-in authentication headers so that the same configuration works whether auth is handled by Craft directly or by the App Service platform.

#### Key Vault References

In production on Azure App Service, **do not put secrets in plain-text App Settings**. Use Key Vault references instead:

```
WEBSITE_AUTH_CLIENT_ID              = @Microsoft.KeyVault(VaultName=myvault;SecretName=ApplicationID)
AUTH_SECRET                         = @Microsoft.KeyVault(VaultName=myvault;SecretName=ApplicationSecret)
```

Key Vault references require:
1. The App Service has a **System-Assigned Managed Identity** enabled
2. The Key Vault has an **access policy** granting that identity `Get` permission on secrets
3. The App Setting values use the `@Microsoft.KeyVault(...)` syntax exactly as shown

App Service resolves these at startup and injects the secret values as environment variables. Craft reads them the same way regardless of whether they are plain values or KV references — it's transparent.

> **Note:** Key Vault access in Craft uses **access policies**, not Azure RBAC for Key Vault. Ensure the Key Vault has access policies enabled (the default), not "Azure role-based access control" as the permission model.

#### allowedUsers Table

The `allowedUsers` table works the same way as Azure Static Web Apps user invitations — it's an application-level authorization layer that maps Azure AD identities to app-specific roles. This is separate from Azure AD group membership or app roles; it gives the application full control over who can access it and with what permissions.

By default, the table lives in the same storage account as the rest of the app (`AzureWebJobsStorage`). To isolate it — for example, to share a single user table across multiple Craft instances, or to keep user data in a separate storage account from operational data — set `Auth.UserStorageConnection` to a different connection string.

In `appsettings.json`:
```jsonc
"Auth": {
  "UserStorageConnection": "DefaultEndpointsProtocol=https;AccountName=myuserstorage;AccountKey=..."
}
```

Or via App Settings with a Key Vault reference:
```
App__Auth__UserStorageConnection = @Microsoft.KeyVault(VaultName=myvault;SecretName=UserStorageConnection)
```

#### How Authentication Works

**Login flow:**
1. User visits `/login` (or `/.auth/login/aad`) → redirected to Azure AD
2. Azure AD authenticates user → redirects to `/.auth/callback` with authorization code
3. Craft exchanges the code for tokens, validates the `id_token` JWT signature against Azure AD's published signing keys
4. User's UPN is checked against the `allowedUsers` Azure Table for role mapping (or assigned default roles if `AllowAllTenantUsers` is enabled)
5. An encrypted session cookie is set (AES-256, derived from `AUTH_SECRET`)
6. The `x-ms-client-principal` header is injected on subsequent requests (SWA-compatible format)

**Session details:**
- Cookie name is configurable via `Auth.CookieName` (default: `craft-session`)
- Sessions are stored in-memory with an 8-hour TTL (token expiry + 1 hour grace)
- Cookie is `HttpOnly`, `Secure`, `SameSite=Lax`

**Auth header formats — Craft handles three scenarios:**

| Source | Detection | Behavior |
|--------|-----------|----------|
| **App Service EasyAuth** | `x-ms-client-principal` with `claims` array, no `userRoles` | Transforms to SWA format, adds roles from `allowedUsers` table |
| **Azure SWA** | `x-ms-client-principal` with `userRoles` array | Passes through as-is |
| **Craft session cookie** | No `x-ms-client-principal` header, valid session cookie | Builds and injects the header from the validated session |

This means Craft works identically whether deployed standalone (container), behind Azure App Service authentication, or behind Azure Static Web Apps — downstream PowerShell always sees the same `x-ms-client-principal` header format.

#### allowedUsers Table Schema

The `allowedUsers` Azure Table (name configurable via `Auth.UserTableName`) maps user identities to roles:

| Column | Value |
|--------|-------|
| `PartitionKey` | Any partition value (e.g. `"User"`) |
| `RowKey` | User's UPN / email (e.g. `admin@contoso.com`) |
| `Roles` | JSON array of role strings: `["admin", "editor"]` |

Roles are cached in-memory for 5 minutes. If a user is not in the table, behavior depends on `Auth.AllowAllTenantUsers`:

- **`true` (default):** User is allowed in with default roles `["authenticated", "anonymous"]`. The hosted application can perform its own role resolution (e.g. CIPP maps Entra group membership to CIPP roles via `/api/me`). Users explicitly listed in the table still get their table-defined roles.
- **`false`:** User is denied access (401). Only users explicitly listed in the allowedUsers table, or holding a trusted app role (below), can log in.

#### App roles

Set `Auth.AppRoleTableName` to authorise users from the Entra app roles in their token instead of listing
them in allowedUsers. Define the roles on the sign-in app registration; each tenant that uses the app
(the home tenant, or another tenant that consented a multi-tenant app) assigns users or groups to them on
its enterprise app.

Any tenant that consents a multi-tenant app can assign itself any of its app roles, so a role only counts
when the table lets the token's own tenant (`tid`) grant it:

| Column | Value |
|--------|-------|
| `PartitionKey` | Tenant id (GUID) |
| `RowKey` | A role that tenant may grant, matching the app role's value |

Trusted app roles are unioned with any allowedUsers roles and count as a match, so the user is let in even
when `AllowAllTenantUsers` is `false`. Roles the tenant is not trusted with are dropped. The table shares
the allowedUsers cache, so changes apply within 5 minutes or on `AuthBridge.InvalidateUsers()`. A token
only picks up an assignment change at its next refresh or sign-in.

#### Other OpenID Connect providers

Any OpenID Connect provider (Zitadel, Keycloak, Auth0, …) works through EasyAuth: add it under
`identityProviders.customOpenIdConnectProviders` in the site's `authsettingsV2` and leave the setup wizard
off. Craft reads standard claims from the principal EasyAuth hands it:

| | Taken from, first match wins |
|---|---|
| User name (`userDetails`) | `upn`, `preferred_username`, GitHub login, `email` when `email_verified` is true, the stable id |
| Stable id (`userId`) | Entra `oid`, GitHub id, `sub` |
| App-only caller | `appid`, `azp` or `client_id` (or `idtyp=app`), with no `upn`/`preferred_username` and no `nonce` |

A principal with a `nonce` is an ID token from an interactive sign-in, so it is always a user, even when it
also names the client it signed in through. An unverified email is never used as a name. allowedUsers rows
can be keyed on either the user name or the stable id. Every other token claim (for example a provider's
roles claim) reaches the app unchanged in the principal's `claims` array.

An app-only caller is an API client for the rate limiter, API concurrency cap and egress cap whatever its
client id looks like. Its name is the client id and its `x-ms-client-principal-idp` is `aad`, as for an Entra
app.

EasyAuth accepts a bearer token only when its `aud` is the provider's client id. When a provider issues
machine tokens for a different audience (Zitadel uses the project id), add a second custom provider with the
same `wellKnownOpenIdConfiguration` and that audience as its `clientId`; it is only used to validate tokens.

#### Without EasyAuth: behind an OpenID Connect proxy

`Auth.IdentityHeader` names the one request header Craft takes the caller's identity from. The default,
`x-ms-client-principal`, is the EasyAuth principal: nothing else is trusted unless it is changed.

Off Azure, put an authenticating reverse proxy in front of Craft (oauth2-proxy, or anything that validates tokens and
sets a JWT header the same way) and set `IdentityHeader` to the header it sets, e.g. `Authorization`
(`App__Auth__IdentityHeader=Authorization`). With a JWT header:

- The JWT in that header becomes the principal (a `Bearer ` prefix is optional), through the same claim rules as
  above, so users, app-only callers, allowedUsers roles and API limits behave as under EasyAuth. Craft does not check
  the token's signature: the proxy must have validated it and set the header itself.
- `x-ms-client-principal*` headers are removed from every request: nothing in front strips a caller's own copy.
- `/.auth/me` reports the principal, `/.auth/login/<provider>` redirects to its `post_login_redirect_uri` (a local
  path only), and `/.auth/logout` redirects to `Auth.SignOutUrl` (`{0}` = the escaped local path to return to;
  default oauth2-proxy's `/oauth2/sign_out?rd={0}`).

As behind EasyAuth, Craft must be reachable only through the proxy: anything that can reach it directly can present
any identity.

oauth2-proxy sets `Authorization` with its alpha configuration (`--alpha-config`). A header it injects replaces any
copy the caller sent:

```yaml
server:
  bindAddress: "0.0.0.0:4180"     # alpha config ignores --http-address; without this the proxy exits
upstreamConfig:
  upstreams:
    - id: craft
      path: /
      uri: http://craft:8080/
injectRequestHeaders:
  - name: Authorization
    values:
      - claimSource:
          claim: id_token                  # a browser user's ID token, or an API caller's validated bearer token
          prefix: "Bearer "
providers:
  - id: idp
    provider: oidc
    clientID: "${OIDC_CLIENT_ID}"          # quoted: an all-digit id (Zitadel) is otherwise read as a number
    clientSecret: "${OIDC_CLIENT_SECRET}"
    scope: openid profile email
    code_challenge_method: S256
    oidcConfig:
      issuerURL: https://idp.example
```

Then set, as flags or environment variables: `--skip-jwt-bearer-tokens=true` (validate and pass through API callers'
bearer JWTs), `--extra-jwt-issuers=<issuer>=<audience>` (audiences accepted besides the proxy's client id; Zitadel:
the project id), `--bearer-token-login-fallback=false` (an invalid bearer token gets 403, not a login) and
`--api-route=^/api/` (an unauthenticated API call gets 401, not a login redirect).

Signing out of the proxy leaves the provider's own session, so the next request signs the user straight back in.
For a full sign-out point `SignOutUrl` at the provider's end-session endpoint through the proxy, for example
`/oauth2/sign_out?rd=<end_session_endpoint>?post_logout_redirect_uri=<site>` (oauth2-proxy needs that host in
`--whitelist-domain`).

#### Redirect URIs

When using Craft's built-in auth, the Azure AD app registration must include these redirect URIs:

```
https://<your-host>/.auth/callback
```

If your application also uses OAuth flows (e.g. SAM token refresh), add those redirect URIs to the same app registration as needed.

---

## Example: CIPP Configuration

The CIPP application's `appsettings.Development.json` shows a full real-world configuration:

```jsonc
{
  "App": {
    "Name": "CIPP",

    "Worker": {
      "HttpPoolSize": 2,
      "BgPoolSize": 4,
      "RootPathVars": ["CIPPRootPath", "CIPPRoot"],
      "EnvVars": { "CIPPNG": "true" },
      "WarmupScripts": [
        "if (-not $env:ApplicationID) { Get-CIPPAuthentication | Out-Null }",
        "$null = Get-Tenants -IncludeErrors"
      ],
      "SharedAssemblies": ["Shared/CIPPSharp/bin/CIPPSharp.dll"],
      "ModuleInjections": [
        { "Module": "CIPPCore", "Variable": "classictoken", "CacheKey": "ClassicTokenCache" }
      ],
      "SkipModules": ["CippEntrypoints"],
      "JsonPreloads": [
        { "File": "Config/function-permissions.json", "Variable": "CIPPFunctionPermissions", "Scope": "global", "AsHashtable": true },
        { "File": "Config/cipp-roles.json", "Variable": "CIPPBaseRoles", "Scope": "global" }
      ]
    },

    "Auth": {
      "CookieName": "cipp-session",
      "DevRoles": ["superadmin", "admin", "editor", "readonly", "authenticated", "anonymous"],
      "MeEndpointFunction": "me",
      "MeEndpointHandler": "New-CippCoreRequest",
      "AllowAllTenantUsers": true
    },

    "Scheduler": { "ConfigFile": "CIPPTimers.json" },

    "Orchestrator": {
      "TablePrefix": "CippOrchestrator"
    },

    "Cache": {
      "InvalidateParam": "InvalidateCIPPCache",
      "ScopeParam": "tenantFilter",
      "RequiredParam": "tenantFilter",
      "ExcludedParamValues": ["AllTenants"],
      "ExcludedEndpoints": ["ListLogs", "ListScheduledItems"]
    },

    "Scripts": {
      "HttpModules": ["CIPPHTTP"],
      "BackgroundScriptDirs": [],
      "PermissionExtraction": {
        "Enabled": true,
        "Modules": ["CIPPHTTP"],
        "OutputFile": "Config/function-permissions.json"
      }
    }
  }
}
```

---

## Directory Structure

Craft separates its own built-in scripts from application content:

```
/app/
├── Runtime/              ← Craft built-in (ships with the base image)
│   ├── CraftRuntime/     ← Orchestrator/queue/task scripts
│   └── HTTP/Exec/        ← Built-in admin endpoint
├── API/                  ← Application content (downstream overlay)
│   ├── Modules/          ← PowerShell modules
│   ├── Config/           ← App config files (timers, permissions, etc.)
│   └── Shared/           ← Shared assemblies
└── Frontend/             ← Static frontend build
```

`Runtime/` is owned by Craft and always loaded. `API/` is 100% owned by the downstream application — safe to volume-mount in dev without overwriting Craft internals.

---

## Quick Start: Onboarding a New Application

1. **Place compiled PS modules** in `API/Modules/`
2. **Place frontend build** in `Frontend/` (static files served automatically)
3. **Configure `App:` settings** — either `App__*` environment variables (preferred for containers) or your own `appsettings.json`, using [`appsettings.example.jsonc`](../appsettings.example.jsonc) as the reference. Set only what you're changing; everything else falls back to the defaults in `Services/CraftSettings.cs`.
4. **Set `AzureWebJobsStorage`** to a valid Azure Storage connection string (or `UseDevelopmentStorage=true` for Azurite)
5. **Run:** `dotnet run` or `docker compose up`

The host auto-discovers modules, builds route tables from HTTP endpoint functions, starts the scheduler, and serves both API and frontend from a single process.
