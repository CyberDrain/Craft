<#
.SYNOPSIS
  Connection budgets section of run-e2e.ps1 (dot-sourced; uses its Add-Result/Info/Json/Fetch and the Azurite network).

.DESCRIPTION
  Every request in flight holds a connection, so once slow calls filled Kestrel's connection cap the health probe was
  refused and App Service auto-heal recycled a healthy instance. Limits:ReservedConnections keeps part of the cap for
  the probes and Limits:ApiConnections keeps API clients out of the UI's share; over either, a request gets an
  immediate 429.

  A throwaway container with a 12-connection cap, 4 reserved and 4 for API clients is flooded by 20 slow API-client
  requests (a user request and the probes must still answer), then by 16 slow UI requests (the probes must still
  answer). A control container with no reserve and no API cap takes the same UI flood: there the probe must be
  refused, which proves the flood reaches the cap.

  Last, 160 requests wait for a worker on a 2-CPU container: a waiting request must hold no thread, or the probes
  stall while the thread pool grows.
#>

$connConn = 'DefaultEndpointsProtocol=http;AccountName=devstoreaccount1;AccountKey=Eby8vdM02xNOcqFlqUwJPLlmEtlCDXJ1OUzFT50uSRZ6IFsuFq2UVErCz4I6tq/K1SZFPTOtr/KBHBeksoGMGw==;BlobEndpoint=http://azurite:10000/devstoreaccount1;QueueEndpoint=http://azurite:10001/devstoreaccount1;TableEndpoint=http://azurite:10002/devstoreaccount1;'
$connApi  = (Resolve-Path (Join-Path $root 'api-harness/API')).Path
$connAppPrincipal = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes('{"claims":[{"typ":"appid","val":"11111111-2222-3333-4444-555555555555"}]}'))

function Start-ConnContainer($Name, $HostPort, $Reserved, $ApiConnections) {
  docker rm -f $Name 2>&1 | Out-Null
  docker run -d --name $Name --network craft-e2e-aznet -p "${HostPort}:8080" `
    -v "${connApi}:/app/API:ro" `
    -e ASPNETCORE_ENVIRONMENT=Production -e CRAFT_SERVE_API=true -e CRAFT_RUN_BACKGROUND=true `
    -e App__Scripts__HttpModules__0=PerfApi -e App__ReadinessMode=Immediate -e App__Setup__Enabled=false `
    -e App__Worker__IgnoreSkuProfiles=true -e App__Worker__HttpPoolSize=2 -e App__Worker__BgPoolSize=1 `
    -e App__Worker__HttpBurstMax=2 -e App__Worker__HttpQueueTimeoutSeconds=60 `
    -e App__Limits__MaxConcurrentConnections=12 -e "App__Limits__ReservedConnections=$Reserved" `
    -e "App__Limits__ApiConnections=$ApiConnections" `
    -e App__Orchestrator__TablePrefix=E2EConn -e App__RateLimit__Enabled=false -e CRAFT_LOG_LEVEL=Information `
    -e "AzureWebJobsStorage=$connConn" `
    $SutImage 2>&1 | Out-Null
  $dl = (Get-Date).AddSeconds(180)
  while ((Get-Date) -lt $dl) {
    if ((Json "http://127.0.0.1:$HostPort/API/PerfPing").ok -eq $true) { return $true }
    Start-Sleep -Seconds 2
  }
  return $false
}

# $Count slow requests at once, each on its own connection; API-client ones carry an app-only principal.
function Start-ConnFlood($Base, $Count, [switch]$ApiClient) {
  $principal = if ($ApiClient) { $connAppPrincipal } else { $null }
  1..$Count | ForEach-Object {
    Start-ThreadJob -ThrottleLimit 64 -ArgumentList $Base, $principal -ScriptBlock {
      param($Base, $Principal)
      $headers = if ($Principal) { @{ 'x-ms-client-principal' = $Principal } } else { @{} }
      $sw = [Diagnostics.Stopwatch]::StartNew()
      $r = try { Invoke-WebRequest "$Base/API/PerfSleep?ms=6000" -Headers $headers -TimeoutSec 90 -SkipHttpErrorCheck } catch { $null }
      [pscustomobject]@{
        Code       = if ($r) { [int]$r.StatusCode } else { 0 }
        Ms         = $sw.ElapsedMilliseconds
        RetryAfter = if ($r) { "$($r.Headers['Retry-After'])" } else { '' }
      }
    }
  }
}

function Receive-ConnFlood($Jobs) {
  $runs = @($Jobs | Wait-Job -Timeout 150 | Receive-Job)
  $Jobs | Remove-Job -Force
  return $runs
}

# Both probe paths, three times each; true only when every one answers 200 within 5 s.
function Test-ConnProbes($Base) {
  $codes = foreach ($i in 1..3) {
    foreach ($p in '/healthz', '/api/setup/health') { (Fetch "$Base$p" @('--max-time', '5')).Code }
  }
  return [pscustomobject]@{ Ok = @($codes | Where-Object { $_ -ne 200 }).Count -eq 0; Codes = ($codes -join ',') }
}

Info "connections: launching a container with a 12-connection cap, 4 reserved, 4 for API clients ..."
$connName = 'craft-e2e-conn'
$connBase = 'http://127.0.0.1:5405'
try {
  $up = Start-ConnContainer $connName 5405 4 4
  Add-Result 'connections' 'container-ready' $up '-' "PerfPing ok=$up"

  # ── API flood: 4 admitted, the rest an immediate 429; users and probes unaffected ──
  $flood = Start-ConnFlood $connBase 20 -ApiClient
  Start-Sleep -Milliseconds 1500
  $sw = [Diagnostics.Stopwatch]::StartNew()
  $user = try { Invoke-WebRequest "$connBase/API/PerfPing" -TimeoutSec 30 -SkipHttpErrorCheck } catch { $null }
  $sw.Stop()
  Add-Result 'connections' 'user-during-api-flood' ($user -and $user.StatusCode -eq 200) ("{0}ms" -f $sw.ElapsedMilliseconds) "user PerfPing while 20 API-client requests flood -> HTTP $(if ($user) { $user.StatusCode } else { 'none' })"
  $probe = Test-ConnProbes $connBase
  Add-Result 'connections' 'probes-during-api-flood' $probe.Ok '-' "healthz / setup health codes $($probe.Codes) (expect all 200)"

  $runs = Receive-ConnFlood $flood
  $admitted = @($runs | Where-Object Code -eq 200)
  $shed = @($runs | Where-Object Code -eq 429)
  $slowShed = ($shed | Measure-Object Ms -Maximum).Maximum
  $apiOk = $runs.Count -eq 20 -and $admitted.Count -ge 1 -and $admitted.Count -le 4 -and $shed.Count -eq (20 - $admitted.Count) -and
    $slowShed -lt 3000 -and @($shed | Where-Object RetryAfter -ne '10').Count -eq 0
  Add-Result 'connections' 'api-capped' $apiOk ("{0}ms" -f $slowShed) "20 API-client requests, ApiConnections=4 -> $($admitted.Count) admitted, $($shed.Count) x 429 (slowest $slowShed ms, Retry-After $((@($shed.RetryAfter) | Sort-Object -Unique) -join ','))"

  # ── UI flood: the shared cap (12 - 4 reserved) sheds the excess; probes still answer ──
  $flood = Start-ConnFlood $connBase 16
  Start-Sleep -Milliseconds 1500
  $probe = Test-ConnProbes $connBase
  Add-Result 'connections' 'probes-during-ui-flood' $probe.Ok '-' "healthz / setup health codes $($probe.Codes) (expect all 200)"
  $runs = Receive-ConnFlood $flood
  $admitted = @($runs | Where-Object Code -eq 200)
  $shed = @($runs | Where-Object Code -eq 429)
  Add-Result 'connections' 'ui-shared-cap' ($runs.Count -eq 16 -and $admitted.Count -le 8 -and $admitted.Count + $shed.Count -eq 16) '-' "16 UI requests, 8 shared slots -> $($admitted.Count) admitted, $($shed.Count) x 429"
}
catch { Add-Result 'connections' 'flow' $false '-' $_.Exception.Message }
finally {
  if ($KeepUp) { Info "connections: leaving $connName up (-KeepUp)" }
  else { docker rm -f $connName 2>&1 | Out-Null }
}

Info "connections: control container with no reserve and no API cap ..."
$ctlName = 'craft-e2e-conn-ctl'
$ctlBase = 'http://127.0.0.1:5406'
try {
  $up = Start-ConnContainer $ctlName 5406 0 0
  $flood = Start-ConnFlood $ctlBase 16
  Start-Sleep -Milliseconds 1500
  $probe = Test-ConnProbes $ctlBase
  Receive-ConnFlood $flood | Out-Null
  Add-Result 'connections' 'control-cap-reached' ($up -and -not $probe.Ok) '-' "no reserve: healthz / setup health codes $($probe.Codes) (expect refusals: the flood fills the cap)"
}
catch { Add-Result 'connections' 'control' $false '-' $_.Exception.Message }
finally {
  if ($KeepUp) { Info "connections: leaving $ctlName up (-KeepUp)" }
  else { docker rm -f $ctlName 2>&1 | Out-Null }
}

# ── Queued requests hold no thread ──
# A request waiting for a worker used to block a thread-pool thread, so 160 of them starved the pool and every
# probe waited ~25 s while .NET added threads at ~4 a second. Sized like a 2-core CIPP instance (33 min threads).
Info "connections: 160 requests queued for a worker on a 2-CPU container; probes must still answer ..."
$thrName = 'craft-e2e-conn-thr'
$thrBase = 'http://127.0.0.1:5407'
$thrClient = $null
try {
  docker rm -f $thrName 2>&1 | Out-Null
  docker run -d --name $thrName --network craft-e2e-aznet --cpus 2 -p '5407:8080' `
    -v "${connApi}:/app/API:ro" `
    -e ASPNETCORE_ENVIRONMENT=Production -e CRAFT_SERVE_API=true -e CRAFT_RUN_BACKGROUND=true `
    -e App__Scripts__HttpModules__0=PerfApi -e App__ReadinessMode=Immediate -e App__Setup__Enabled=false `
    -e App__Worker__IgnoreSkuProfiles=true -e App__Worker__HttpPoolSize=6 -e App__Worker__BgPoolSize=8 `
    -e App__Worker__HttpBurstMax=3 -e App__Worker__HttpQueueTimeoutSeconds=60 `
    -e App__Orchestrator__TablePrefix=E2EThr -e App__RateLimit__Enabled=false -e CRAFT_LOG_LEVEL=Information `
    -e "AzureWebJobsStorage=$connConn" `
    $SutImage 2>&1 | Out-Null
  $handler = [System.Net.Http.SocketsHttpHandler]::new(); $handler.MaxConnectionsPerServer = 1000; $handler.UseProxy = $false
  $thrClient = [System.Net.Http.HttpClient]::new($handler); $thrClient.Timeout = [TimeSpan]::FromSeconds(90)
  $dl = (Get-Date).AddSeconds(180)
  while ((Get-Date) -lt $dl -and (Json "$thrBase/API/PerfPing").ok -ne $true) { Start-Sleep -Seconds 2 }
  # Build all 9 HTTP workers (burst included) first, so the flood waits on checkout and not on worker builds.
  [Threading.Tasks.Task]::WaitAll(@(1..12 | ForEach-Object { $thrClient.GetAsync("$thrBase/API/PerfSleep?ms=3000") }))

  $tasks = @(1..160 | ForEach-Object { $thrClient.GetAsync("$thrBase/API/PerfSleep?ms=20000") })
  $probeMs = [System.Collections.Generic.List[int]]::new()
  $bad = 0
  $sw = [Diagnostics.Stopwatch]::StartNew()
  while ($sw.Elapsed.TotalSeconds -lt 12) {
    $r = Fetch "$thrBase/healthz" @('--max-time', '5')
    $probeMs.Add($r.TimeMs); if ($r.Code -ne 200) { $bad++ }
    Start-Sleep -Milliseconds 400
  }
  $finished = @($tasks | Where-Object IsCompleted).Count
  $worst = ($probeMs | Measure-Object -Maximum).Maximum
  Add-Result 'connections' 'queued-hold-no-thread' ($bad -eq 0 -and $worst -lt 1000 -and $finished -lt 20) ("{0}ms" -f $worst) "$($probeMs.Count) healthz probes while 160 requests wait for 9 workers: worst $worst ms, $bad not 200, $finished of the flood finished (expect all 200 under 1 s, flood still queued)"
}
catch { Add-Result 'connections' 'queued-hold-no-thread' $false '-' $_.Exception.Message }
finally {
  if ($thrClient) { $thrClient.Dispose() }
  if ($KeepUp) { Info "connections: leaving $thrName up (-KeepUp)" }
  else { docker rm -f $thrName 2>&1 | Out-Null }
}
