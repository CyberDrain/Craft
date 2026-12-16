<#
.SYNOPSIS
  Request coalescing section of run-e2e.ps1 (dot-sourced; uses its Add-Result/Info/Json and the Azurite network).

.DESCRIPTION
  A GET List* read that repeats one still running for the same caller waits for that run instead of running again,
  and the run stops only when every waiter has gone.

  A throwaway container with coalescing on and an API-client concurrency limit of 1 serves ListPerfSlow, which counts
  runs started and finished. Duplicates from one API client must share one run and one body without being refused by
  the concurrency limit, the run itself must hold the client's permit, a no-cache read must not join, two clients
  must get a run each, a run must survive its first caller leaving, and a run whose callers have all left must stop.
#>

Info "coalescing: launching a container with request coalescing on ..."
$coalName = 'craft-e2e-coalesce'
$coalBase = 'http://127.0.0.1:5405'
$coalApi  = (Resolve-Path (Join-Path $root 'api-harness/API')).Path
$coalConn = 'DefaultEndpointsProtocol=http;AccountName=devstoreaccount1;AccountKey=Eby8vdM02xNOcqFlqUwJPLlmEtlCDXJ1OUzFT50uSRZ6IFsuFq2UVErCz4I6tq/K1SZFPTOtr/KBHBeksoGMGw==;BlobEndpoint=http://azurite:10000/devstoreaccount1;QueueEndpoint=http://azurite:10001/devstoreaccount1;TableEndpoint=http://azurite:10002/devstoreaccount1;'
docker rm -f $coalName 2>&1 | Out-Null
docker run -d --name $coalName --network craft-e2e-aznet -p '5405:8080' `
  -v "${coalApi}:/app/API:ro" `
  -e ASPNETCORE_ENVIRONMENT=Production -e CRAFT_SERVE_API=true -e CRAFT_RUN_BACKGROUND=true `
  -e App__Scripts__HttpModules__0=PerfApi -e App__ReadinessMode=Immediate -e App__Setup__Enabled=false `
  -e App__Worker__IgnoreSkuProfiles=true -e App__Worker__HttpPoolSize=2 -e App__Worker__BgPoolSize=1 `
  -e App__Orchestrator__TablePrefix=E2ECoalesce -e App__RateLimit__Enabled=false -e CRAFT_LOG_LEVEL=Information `
  -e CRAFT_REQUEST_COALESCING=true -e CRAFT_RESPONSE_CACHE=false -e CRAFT_API_CONCURRENCY_LIMIT=1 `
  -e "AzureWebJobsStorage=$coalConn" `
  $SutImage 2>&1 | Out-Null
try {
  $up = $false; $dl = (Get-Date).AddSeconds(180)
  while ((Get-Date) -lt $dl) {
    if ((Json "$coalBase/API/PerfPing").ok -eq $true) { $up = $true; break }
    Start-Sleep -Seconds 2
  }
  Add-Result 'coalescing' 'container-ready' $up '-' "PerfPing ok=$up"

  # App-only principals, the shape CraftAuthMiddleware turns into API clients with their own identity.
  function New-CoalescePrincipal($AppId) { [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes("{`"claims`":[{`"typ`":`"appid`",`"val`":`"$AppId`"}]}")) }
  $clientA = New-CoalescePrincipal '11111111-2222-3333-4444-555555555555'
  $clientB = New-CoalescePrincipal '66666666-7777-8888-9999-000000000000'

  # One request on its own thread. TimeoutSec short of the run = a caller that hangs up.
  function Start-CoalesceCall($Url, $Principal, $TimeoutSec = 60, $Headers = @{}) {
    Start-ThreadJob -ArgumentList $Url, $Principal, $TimeoutSec, $Headers -ScriptBlock {
      param($Url, $Principal, $TimeoutSec, $Headers)
      $r = try { Invoke-WebRequest $Url -Headers (@{ 'x-ms-client-principal' = $Principal } + $Headers) -TimeoutSec $TimeoutSec -SkipHttpErrorCheck } catch { $null }
      [pscustomobject]@{
        Code      = if ($r) { [int]$r.StatusCode } else { 0 }
        Run       = if ($r -and $r.StatusCode -eq 200) { ($r.Content | ConvertFrom-Json).run } else { $null }
        Coalesced = if ($r) { "$($r.Headers['X-Coalesced'])" } else { '' }
      }
    }
  }
  function Receive-CoalesceCalls($Jobs) { $out = @($Jobs | Wait-Job -Timeout 90 | Receive-Job); $Jobs | Remove-Job -Force; $out }
  function Get-CoalesceCount { Json "$coalBase/API/PerfCoalesceCount" }

  # ── Five duplicates from one API client: one run, one body, no 429 ─────────────
  $c0 = Get-CoalesceCount
  $jobs = foreach ($i in 1..5) { Start-CoalesceCall "$coalBase/API/ListPerfSlow?ms=4000&case=dup" $clientA; Start-Sleep -Milliseconds 300 }
  $calls = Receive-CoalesceCalls $jobs
  $c1 = Get-CoalesceCount
  $runs = @($calls.Run | Where-Object { $_ } | Sort-Object -Unique)
  $joined = @($calls | Where-Object Coalesced).Count
  Add-Result 'coalescing' 'duplicates-run-once' ($runs.Count -eq 1 -and ($c1.started - $c0.started) -eq 1 -and $joined -eq 4) '-' "5 identical reads -> $($c1.started - $c0.started) run(s), $($runs.Count) distinct body, $joined with X-Coalesced (expect 1, 1, 4)"
  Add-Result 'coalescing' 'followers-not-limited' (@($calls | Where-Object Code -ne 200).Count -eq 0) '-' "codes $(($calls.Code | Sort-Object) -join ',') with ApiConcurrencyLimit=1 (expect all 200)"

  # ── The run holds the client's one permit: a different read is refused, a duplicate joins ──
  $first = Start-CoalesceCall "$coalBase/API/ListPerfSlow?ms=4000&case=permit" $clientA
  Start-Sleep -Milliseconds 800
  $calls = Receive-CoalesceCalls @(
    $first
    Start-CoalesceCall "$coalBase/API/ListPerfSlow?ms=4000&case=permit" $clientA
    Start-CoalesceCall "$coalBase/API/ListPerfSlow?ms=500&case=other" $clientA
  )
  Add-Result 'coalescing' 'run-holds-permit' ($calls[0].Code -eq 200 -and $calls[1].Code -eq 200 -and $calls[1].Coalesced -and $calls[2].Code -eq 429) '-' "run, its duplicate, a different read -> $(($calls.Code) -join ',') (expect 200,200,429)"

  # ── A caller asking for no cache never joins: it queues like any request, so here it meets the client's held permit ──
  $first = Start-CoalesceCall "$coalBase/API/ListPerfSlow?ms=3000&case=nocache" $clientB
  Start-Sleep -Milliseconds 800
  $calls = Receive-CoalesceCalls @(
    $first
    Start-CoalesceCall "$coalBase/API/ListPerfSlow?ms=3000&case=nocache" $clientB 60 @{ 'x-craft-no-cache' = '1' }
  )
  Add-Result 'coalescing' 'no-cache-not-joined' ($calls[0].Code -eq 200 -and $calls[1].Code -eq 429 -and -not $calls[1].Coalesced) '-' "run, no-cache duplicate -> $(($calls.Code) -join ','), X-Coalesced '$($calls[1].Coalesced)' (expect 200,429, none)"

  # ── Two API clients, same request: a run each ─────────────────────────────────
  $c0 = Get-CoalesceCount
  $calls = Receive-CoalesceCalls @(
    Start-CoalesceCall "$coalBase/API/ListPerfSlow?ms=3000&case=iso" $clientA
    Start-CoalesceCall "$coalBase/API/ListPerfSlow?ms=3000&case=iso" $clientB
  )
  $c1 = Get-CoalesceCount
  $runs = @($calls.Run | Where-Object { $_ } | Sort-Object -Unique)
  Add-Result 'coalescing' 'callers-isolated' ($runs.Count -eq 2 -and ($c1.started - $c0.started) -eq 2) '-' "2 clients -> $($c1.started - $c0.started) runs, $($runs.Count) distinct bodies (expect 2, 2)"

  # ── The first caller hangs up: the run carries on for the second ──────────────
  $c0 = Get-CoalesceCount
  $leader = Start-CoalesceCall "$coalBase/API/ListPerfSlow?ms=4000&case=leader" $clientA 2
  Start-Sleep -Milliseconds 500
  $follower = Start-CoalesceCall "$coalBase/API/ListPerfSlow?ms=4000&case=leader" $clientA
  $calls = Receive-CoalesceCalls @($leader, $follower)
  $c1 = Get-CoalesceCount
  $ok = $calls[0].Code -eq 0 -and $calls[1].Code -eq 200 -and ($c1.started - $c0.started) -eq 1 -and ($c1.finished - $c0.finished) -eq 1
  Add-Result 'coalescing' 'leader-leaves' $ok '-' "leader hung up at 2 s, follower -> HTTP $($calls[1].Code); runs started $($c1.started - $c0.started), finished $($c1.finished - $c0.finished) (expect 200, 1, 1)"

  # ── Everyone hangs up: the run stops ──────────────────────────────────────────
  $c0 = Get-CoalesceCount
  $null = Receive-CoalesceCalls @(
    Start-CoalesceCall "$coalBase/API/ListPerfSlow?ms=6000&case=gone" $clientA 2
    Start-CoalesceCall "$coalBase/API/ListPerfSlow?ms=6000&case=gone" $clientA 2
  )
  Start-Sleep -Seconds 6
  $c1 = Get-CoalesceCount
  Add-Result 'coalescing' 'all-leave-stops-run' (($c1.started - $c0.started) -eq 1 -and ($c1.finished - $c0.finished) -eq 0) '-' "both callers hung up at 2 s of a 6 s run -> started $($c1.started - $c0.started), finished $($c1.finished - $c0.finished) (expect 1, 0)"
}
catch { Add-Result 'coalescing' 'flow' $false '-' $_.Exception.Message }
finally {
  if ($KeepUp) { Info "coalescing: leaving $coalName up (-KeepUp)" }
  else { docker rm -f $coalName 2>&1 | Out-Null }
}
