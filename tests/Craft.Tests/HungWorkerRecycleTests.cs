using System.Collections;
using System.Diagnostics;
using System.Management.Automation;
using System.Management.Automation.Runspaces;
using Craft.Configuration;
using Craft.PowerShellHost;
using Craft.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Craft.Tests;

/// <summary>
/// A pipeline blocked inside a .NET call (a lock, a sync wait, a read with no timeout) never sees PowerShell's stop
/// request. The timeout used to call <see cref="PowerShell.Stop"/> from the cancellation callback, which blocks until
/// the pipeline unwinds, so the timeout was never reported and the worker never went back to the pool. Once every
/// worker had hit such a call the instance served nothing: HTTP shed every request with 503 and background work
/// sat at "N running" for hours, with the process otherwise idle.
/// <para>
/// A worker that does not stop within its grace is now abandoned (<see cref="PowerShellWorker.IsHung"/>), the caller
/// gets a timeout, and the pool replaces the worker.
/// </para>
/// </summary>
public sealed class HungWorkerRecycleTests : IDisposable
{
    private readonly List<ManualResetEventSlim> _gates = [];

    public void Dispose()
    {
        // Release every blocked pipeline so the abandoned runspaces can unwind and close.
        foreach (var gate in _gates) gate.Set();
    }

    private ManualResetEventSlim NewGate()
    {
        var gate = new ManualResetEventSlim(false);
        _gates.Add(gate);
        return gate;
    }

    private static PowerShellWorker NewWorker(TimeSpan grace, ILogger? logger = null)
    {
        var iss = InitialSessionState.CreateDefault2();
        iss.Commands.Add(new SessionStateFunctionEntry("Block", "param($Gate, $Entered) if ($Entered) { $null = $Entered.Set() }; $null = $Gate.Wait(); 'unblocked'"));
        var worker = new PowerShellWorker(7, iss, logger ?? NullLogger.Instance) { StopGrace = grace };
        worker.Runspace.ThreadOptions = PSThreadOptions.ReuseThread;
        if (worker.Runspace.RunspaceStateInfo.State == RunspaceState.BeforeOpen) worker.Runspace.Open();
        return worker;
    }

    /// <summary>Hang a worker the way production did: cancel an invocation blocked in a .NET wait.</summary>
    private static async Task<PowerShellWorker> HungWorkerAsync(ManualResetEventSlim gate)
    {
        var worker = NewWorker(TimeSpan.FromMilliseconds(300));
        await Assert.ThrowsAsync<WorkerHungException>(() => BlockThenCancel(worker, gate));
        return worker;
    }

    /// <summary>
    /// Cancel an invocation once its pipeline is inside the .NET wait. A cancel timer can fire while a cold runspace is
    /// still starting the pipeline (well over 100 ms for a fresh process); that stop succeeds and the worker never hangs.
    /// </summary>
    private static async Task CancelOnceEntered(Func<ManualResetEventSlim, CancellationToken, Task> invoke)
    {
        var entered = new ManualResetEventSlim(false);
        using var cts = new CancellationTokenSource();
        var call = invoke(entered, cts.Token);
        Assert.True(await Task.Run(() => entered.Wait(TimeSpan.FromSeconds(30))), "the pipeline never reached the wait");
        cts.Cancel();
        await call;
    }

    private static Task BlockThenCancel(PowerShellWorker worker, ManualResetEventSlim gate) =>
        CancelOnceEntered((entered, ct) => worker.InvokeAsync("Block", new() { ["Gate"] = gate, ["Entered"] = entered }, ct));

    // ── The worker ──────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task ACancelledInvocationBlockedInDotNet_ReturnsAfterTheGrace()
    {
        var worker = NewWorker(TimeSpan.FromSeconds(1));
        var sw = Stopwatch.StartNew();

        var invoke = Task.Run(() => BlockThenCancel(worker, NewGate()));
        var returned = await Task.WhenAny(invoke, Task.Delay(TimeSpan.FromSeconds(15))) == invoke;

        Assert.True(returned, "InvokeAsync never returned after its token was cancelled");
        await Assert.ThrowsAsync<WorkerHungException>(() => invoke);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(8), $"took {sw.Elapsed.TotalSeconds:0.0}s");
        Assert.True(worker.IsHung);
    }

    [Fact]
    public async Task TheTimeoutIsStillAnOperationCanceledException()
    {
        // Every runner catch site maps OperationCanceledException to its timeout (504, TimeoutException).
        var worker = NewWorker(TimeSpan.FromMilliseconds(300));

        var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => BlockThenCancel(worker, NewGate()));

        Assert.IsType<WorkerHungException>(ex);
    }

    [Fact]
    public async Task AHungWorkerRefusesFurtherCalls()
    {
        var worker = await HungWorkerAsync(NewGate());

        await Assert.ThrowsAsync<WorkerHungException>(() => worker.InvokeAsync("Block", new()));
        await Assert.ThrowsAsync<WorkerHungException>(() => worker.InvokeScriptAsync(ScriptBlock.Create("'x'")));
    }

    [Fact]
    public async Task TheAbandonLogNamesTheBlockedStatement()
    {
        var logger = new CapturingLogger<PowerShellWorker>();
        var worker = NewWorker(TimeSpan.FromMilliseconds(300), logger);

        await Assert.ThrowsAsync<WorkerHungException>(() => BlockThenCancel(worker, NewGate()));

        var line = Assert.Single(logger.Lines, l => l.Message.Contains("did not stop within")).Message;
        Assert.Contains("Blocked at: <ScriptBlock> $null = $Gate.Wait()", line);
    }

    [Fact]
    public async Task AScriptBlockedInDotNet_IsAbandonedToo()
    {
        var worker = NewWorker(TimeSpan.FromMilliseconds(300));
        var key = NewSharedGate();

        await Assert.ThrowsAsync<WorkerHungException>(() => CancelOnceEntered((entered, ct) =>
        {
            PowerShellRunnerService.GetSharedCache("CraftPoolFixture")[key + "-entered"] = entered;
            return worker.InvokeScriptAsync(ScriptBlock.Create(
                $"$c = [Craft.Services.PowerShellRunnerService]::GetSharedCache('CraftPoolFixture'); $null = $c['{key}-entered'].Set(); $null = $c['{key}'].Wait()"), ct: ct);
        }));

        Assert.True(worker.IsHung);
    }

    [Fact]
    public async Task AStoppableInvocation_IsCancelledWithoutAbandoningTheWorker()
    {
        // Start-Sleep honours the stop request, so this must stay an ordinary cancellation and the worker usable.
        using var worker = NewWorker(TimeSpan.FromSeconds(5));
        using var cts = new CancellationTokenSource(200);

        var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => worker.InvokeScriptAsync(ScriptBlock.Create("Start-Sleep -Seconds 30"), ct: cts.Token));

        Assert.IsNotType<WorkerHungException>(ex);
        Assert.False(worker.IsHung);
        Assert.Equal("after", Assert.Single(await worker.InvokeScriptAsync(ScriptBlock.Create("'after'"))).ToString());
    }

    [Fact]
    public async Task ADotNetCallGivenCraftPipelineStopToken_IsCancelledWithoutAbandoningTheWorker()
    {
        // PowerShell 7.4 has no $PSCmdlet.PipelineStopToken, so Craft hands each invocation a token it cancels on stop.
        using var worker = NewWorker(TimeSpan.FromSeconds(5));
        using var cts = new CancellationTokenSource(200);
        var sw = Stopwatch.StartNew();

        // Falls back to no token when the host supplies none, as a consumer running on older hosts must.
        var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => worker.InvokeScriptAsync(ScriptBlock.Create(
            "$t = if ($global:CraftPipelineStopToken) { $global:CraftPipelineStopToken } else { [Threading.CancellationToken]::None }; " +
            "[Threading.Tasks.Task]::Delay([Threading.Timeout]::Infinite, $t).GetAwaiter().GetResult()"), ct: cts.Token));

        Assert.IsNotType<WorkerHungException>(ex);
        Assert.False(worker.IsHung);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3), $"took {sw.Elapsed.TotalSeconds:0.0}s");
        Assert.Equal("after", Assert.Single(await worker.InvokeScriptAsync(ScriptBlock.Create("'after'"))).ToString());
    }

    [Fact]
    public async Task CraftPipelineStopToken_IsFreshEachInvocation_AndSurvivesTheGlobalSweep()
    {
        var dir = Directory.CreateTempSubdirectory("craft-stoptoken-").FullName;
        var settings = new CraftSettings();
        using var worker = new PowerShellWorker(8, InitialSessionState.CreateDefault2(), NullLogger.Instance) { StopGrace = TimeSpan.FromSeconds(5) };
        worker.Initialize(new ScriptRepository(NullLogger<ScriptRepository>.Instance, settings), dir, settings);
        const string Read = "$t = $global:CraftPipelineStopToken; $t -is [Threading.CancellationToken]; $t.CanBeCanceled; $t.IsCancellationRequested";

        using (var cts = new CancellationTokenSource(200))
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => worker.InvokeScriptAsync(ScriptBlock.Create(
                "[Threading.Tasks.Task]::Delay(-1, $global:CraftPipelineStopToken).GetAwaiter().GetResult()"), ct: cts.Token));
        var between = worker.Runspace.SessionStateProxy.PSVariable.GetValue("CraftPipelineStopToken");
        var next = await worker.InvokeScriptAsync(ScriptBlock.Create(Read));
        var after = worker.Runspace.SessionStateProxy.PSVariable.GetValue("CraftPipelineStopToken");
        Directory.Delete(dir, recursive: true);

        Assert.Equal(CancellationToken.None, between);
        Assert.Equal(["True", "True", "False"], next.Select(o => o.ToString()));
        Assert.Equal(CancellationToken.None, after);
    }

    [Fact]
    public async Task ADotNetCallGivenPipelineStopToken_IsCancelledWithoutAbandoningTheWorker()
    {
        // PowerShell 7.6 signals $PSCmdlet.PipelineStopToken on stop, so a .NET wait that takes it unwinds instead of hanging.
        using var worker = NewWorker(TimeSpan.FromSeconds(5));
        using var cts = new CancellationTokenSource(200);
        var script = ScriptBlock.Create(
            "function Wait-Forever { [CmdletBinding()] param() [Threading.Tasks.Task]::Delay(-1, $PSCmdlet.PipelineStopToken).GetAwaiter().GetResult() }; Wait-Forever");

        var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => worker.InvokeScriptAsync(script, ct: cts.Token));

        Assert.IsNotType<WorkerHungException>(ex);
        Assert.False(worker.IsHung);
    }

    [Fact]
    public async Task DisposingAHungWorkerDoesNotBlock_AndClosesItOnceTheCallReturns()
    {
        var gate = NewGate();
        var worker = await HungWorkerAsync(gate);
        var runspace = worker.Runspace;

        var dispose = Task.Run(worker.Dispose);
        Assert.True(await Task.WhenAny(dispose, Task.Delay(TimeSpan.FromSeconds(5))) == dispose, "Dispose blocked on the hung pipeline");
        Assert.NotEqual(RunspaceState.Closed, runspace.RunspaceStateInfo.State);

        gate.Set();
        var deadline = Environment.TickCount64 + 10_000;
        while (runspace.RunspaceStateInfo.State != RunspaceState.Closed && Environment.TickCount64 < deadline)
            await Task.Delay(50);
        Assert.Equal(RunspaceState.Closed, runspace.RunspaceStateInfo.State);
    }

    // ── A sequential run's pinned worker ────────────────────────────────────────────────────────

    [Fact]
    public async Task ASequentialRunSwapsOutAWorkerThatHung_AndRunsTheRemainingStepsOnAFreshOne()
    {
        // A sequential run pins one worker for every step. Kept after a step hung, it would fail every step after.
        await using var h = await OrchestrationHarness.CreateAsync();
        var hung = NewWorker(TimeSpan.FromMilliseconds(300));
        using var fresh = NewWorker(TimeSpan.FromSeconds(5));
        var workers = new Queue<PowerShellWorker>([hung, fresh]);
        h.Svc.NextWorker = () => workers.Dequeue();
        var gate = NewGate();
        h.Svc.BeforeRun = async t =>
        {
            if (FakeOrchestrator.IdOf(t) != "s0") return;
            await Assert.ThrowsAsync<WorkerHungException>(() => BlockThenCancel(hung, gate));
            throw new TimeoutException("step timed out");
        };
        Assert.True(await h.Start("SeqHung", OrchestrationHarness.Batch(3, "s"), sequential: true));

        Assert.True(await h.DriveUntilFinished("SeqHung"));
        // A failed assertion inside the step only fails the step, so say here whether the worker really hung.
        Assert.True(hung.IsHung, "s0 never hung its worker");
        Assert.Equal(new PowerShellWorker?[] { hung, fresh, fresh }, h.Svc.RanOn.ToArray());
        Assert.Equal(new (PowerShellWorker?, bool)[] { (hung, true), (fresh, false) }, h.Svc.Reclaimed.ToArray());
        var run = (await h.Store.GetRunByNameAsync("SeqHung"))!;
        Assert.Equal((1, 3), (run.Failed, run.Done));
    }

    [Fact]
    public async Task ASequentialRunsPostExecutionRunsOnItsPinnedWorker()
    {
        // The driver holds its worker until the post-execution returns, so asking the pool for another deadlocks a full pool.
        await using var h = await OrchestrationHarness.CreateAsync();
        using var pinned = NewWorker(TimeSpan.FromSeconds(5));
        h.Svc.NextWorker = () => pinned;
        Assert.True(await h.Start("SeqPost", OrchestrationHarness.Batch(2, "s"), postExec: "Done", sequential: true));

        Assert.True(await h.DriveUntilFinished("SeqPost"));
        Assert.Equal(new PowerShellWorker?[] { pinned }, h.Svc.PostExecOn.ToArray());
        Assert.Equal(1, h.Svc.Checkouts);
    }

    // ── The pool, through the runner ────────────────────────────────────────────────────────────

    private static (PowerShellWorkerPool Pool, PowerShellRunnerService Runner) StartPool()
    {
        var settings = new CraftSettings();
        settings.Worker.HttpPoolSize = 1;
        settings.Worker.BgPoolSize = 1;
        settings.Worker.HttpTimeoutSeconds = 1;
        settings.Worker.BgTimeoutSeconds = 1;
        settings.Worker.StopGraceSeconds = 1;
        settings.Worker.HttpQueueTimeoutSeconds = 30;

        var repo = new ScriptRepository(NullLogger<ScriptRepository>.Instance, settings);
        var pool = new PowerShellWorkerPool(repo, NullLogger<PowerShellWorkerPool>.Instance,
            new ConfigurationBuilder().Build(), settings);
        pool.Initialize();
        Assert.True(pool.WaitForBgReady(TimeSpan.FromMinutes(2)), "pool never became ready");
        return (pool, new PowerShellRunnerService(NullLogger<PowerShellRunnerService>.Instance, pool, repo, settings));
    }

    private string NewSharedGate()
    {
        var key = Guid.NewGuid().ToString("N");
        PowerShellRunnerService.GetSharedCache("CraftPoolFixture")[key] = NewGate();
        return key;
    }

    private static async Task WaitFor(Func<bool> condition, string what)
    {
        var deadline = Environment.TickCount64 + 60_000;
        while (!condition() && Environment.TickCount64 < deadline) await Task.Delay(50);
        Assert.True(condition(), what);
    }

    [Fact]
    public async Task AHungBackgroundJobTimesOut_AndThePoolKeepsServing()
    {
        var (pool, runner) = StartPool();
        using var _ = pool;

        // A pool of one: without the replacement, the second call would wait for that worker forever.
        for (var i = 0; i < 2; i++)
        {
            var call = runner.ExecuteScript("Wait-CraftPoolFixtureGate", new() { ["GateKey"] = NewSharedGate() });
            Assert.True(await Task.WhenAny(call, Task.Delay(TimeSpan.FromSeconds(30))) == call, $"hung job {i} never timed out");
            await Assert.ThrowsAsync<TimeoutException>(() => call);
        }

        var output = await runner.ExecuteScriptWithOutput("Get-CraftPoolFixtureThing", new() { ["TenantFilter"] = "after" })
            .WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Equal("thing:after", output);
        Assert.Equal(2, pool.HungWorkersTotal);
        Assert.Equal(2, pool.HungWorkers);

        foreach (var gate in _gates) gate.Set();
        await WaitFor(() => pool.HungWorkers == 0, "the abandoned workers were never counted as unwound");
    }

    [Fact]
    public async Task AHungHttpRequestReturns504_AndTheNextRequestGetsAWorker()
    {
        var (pool, runner) = StartPool();
        using var _ = pool;

        for (var i = 0; i < 2; i++)
        {
            var call = runner.ExecuteHttpEndpoint("Wait-CraftPoolFixtureGate", new Hashtable { ["GateKey"] = NewSharedGate() });
            Assert.True(await Task.WhenAny(call, Task.Delay(TimeSpan.FromSeconds(30))) == call, $"hung request {i} never returned");
            Assert.Equal(504, (await call).StatusCode);
        }

        await WaitFor(() => pool.HttpAvailable == pool.HttpPoolSize, "the HTTP pool never got its worker back");
        Assert.Equal(2, pool.HungWorkersTotal);
    }
}
