using Craft.Auth;
using Craft.Caching;
using Craft.Configuration;
using Craft.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;

namespace Craft.Tests;

/// <summary>
/// Identical in-flight reads from one caller run once. The key is the response cache's key, so a request
/// that would be served another caller's cached body would also join their flight: the isolation tests in
/// <see cref="CacheUserKeyTests"/> cover both.
/// </summary>
public class RequestCoalescerTests
{
    private static RequestCoalescer Coalescer(bool enabled = true, string? env = null, params string[] excluded)
    {
        var settings = new CraftSettings();
        settings.Coalescing.Enabled = enabled;
        settings.Coalescing.ExcludedEndpoints.AddRange(excluded);
        settings.Cache.KeyHeaders.AddRange(["x-forwarded-for", "x-cipp-impersonate-role"]);
        var cache = new CacheService(NullLogger<CacheService>.Instance, settings, enabled: false);
        return new RequestCoalescer(NullLogger.Instance, settings, cache,
            name => name == "CRAFT_REQUEST_COALESCING" ? env : null);
    }

    private static DefaultHttpContext Request(string? userId = "user-1", string query = "?tenantFilter=contoso.com",
        string method = "GET", (string Name, string Value)[]? headers = null)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Request.QueryString = new QueryString(query);
        if (userId is not null)
            context.Request.Headers["x-ms-client-principal"] = EasyAuthPrincipal.Encode(new { userId, userRoles = Array.Empty<string>() });
        foreach (var (name, value) in headers ?? []) context.Request.Headers[name] = value;
        return context;
    }

    /// <summary>An executor that counts runs and finishes when the test says so.</summary>
    private sealed class Gate
    {
        public readonly TaskCompletionSource<ScriptResult> Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Runs;
        public CancellationToken Token;

        public Task<ScriptResult> Execute(CancellationToken ct)
        {
            Interlocked.Increment(ref Runs);
            Token = ct;
            ct.Register(() => Release.TrySetResult(new ScriptResult { StatusCode = 499 }));
            return Release.Task;
        }
    }

    [Fact]
    public async Task DuplicatesRunOnce_AndShareOneBody()
    {
        var coalescer = Coalescer();
        var gate = new Gate();
        var flights = Enumerable.Range(0, 10)
            .Select(i => coalescer.Join("k", "u", "Invoke-ListUsers", gate.Execute, out _)).ToArray();
        var waits = flights.Select(f => RequestCoalescer.WaitAsync(f, CancellationToken.None)).ToArray();

        Assert.All(flights, f => Assert.Same(flights[0], f));
        Assert.Equal(10, flights[0].Waiters);

        var body = "[1,2,3]"u8.ToArray();
        gate.Release.SetResult(new ScriptResult { BodyBytes = body });
        var results = await Task.WhenAll(waits);

        Assert.Equal(1, gate.Runs);
        Assert.All(results, r => Assert.Same(body, r.BodyBytes));
        Assert.Equal(0, coalescer.Count);
    }

    [Theory]
    [InlineData(500)]
    [InlineData(503)]
    [InlineData(504)]
    public async Task FailuresAreShared(int status)
    {
        var coalescer = Coalescer();
        var gate = new Gate();
        var first = coalescer.Join("k", "u", "f", gate.Execute, out _);
        var second = coalescer.Join("k", "u", "f", gate.Execute, out var joined);
        var waits = new[] { RequestCoalescer.WaitAsync(first, default), RequestCoalescer.WaitAsync(second, default) };

        gate.Release.SetResult(new ScriptResult { StatusCode = status });

        Assert.True(joined);
        Assert.All(await Task.WhenAll(waits), r => Assert.Equal(status, r.StatusCode));
        Assert.Equal(1, gate.Runs);
    }

    [Fact]
    public async Task LeaderLeaving_KeepsTheRunGoingForTheOthers()
    {
        var coalescer = Coalescer();
        var gate = new Gate();
        using var leaderAbort = new CancellationTokenSource();
        var leader = RequestCoalescer.WaitAsync(coalescer.Join("k", "u", "f", gate.Execute, out _), leaderAbort.Token);
        var follower = RequestCoalescer.WaitAsync(coalescer.Join("k", "u", "f", gate.Execute, out _), default);

        await leaderAbort.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => leader);
        await WaitForRun(gate);
        Assert.False(gate.Token.IsCancellationRequested);

        gate.Release.SetResult(new ScriptResult { StatusCode = 200 });
        Assert.Equal(200, (await follower).StatusCode);
    }

    [Fact]
    public async Task EveryoneLeaving_CancelsTheRun_AndTheNextRequestStartsAgain()
    {
        var coalescer = Coalescer();
        var gate = new Gate();
        using var a = new CancellationTokenSource();
        using var b = new CancellationTokenSource();
        var first = RequestCoalescer.WaitAsync(coalescer.Join("k", "u", "f", gate.Execute, out _), a.Token);
        var second = RequestCoalescer.WaitAsync(coalescer.Join("k", "u", "f", gate.Execute, out _), b.Token);
        await WaitForRun(gate);

        await a.CancelAsync();
        await b.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);

        Assert.True(gate.Token.IsCancellationRequested);
        Assert.Equal(0, coalescer.Count);

        var next = new Gate();
        coalescer.Join("k", "u", "f", next.Execute, out var joined);
        Assert.False(joined);
    }

    [Fact]
    public async Task FinishedFlight_IsNeverJoined()
    {
        var coalescer = Coalescer();
        var gate = new Gate();
        var flight = coalescer.Join("k", "u", "f", gate.Execute, out _);
        gate.Release.SetResult(new ScriptResult());
        await RequestCoalescer.WaitAsync(flight, default);

        var next = coalescer.Join("k", "u", "f", new Gate().Execute, out var joined);
        Assert.False(joined);
        Assert.NotSame(flight, next);
    }

    [Fact]
    public void OwnWrite_StopsJoins_AnotherCallersWriteDoesNot()
    {
        var coalescer = Coalescer();
        var mine = coalescer.Join("k-mine", "me", "f", new Gate().Execute, out _);
        var theirs = coalescer.Join("k-theirs", "them", "f", new Gate().Execute, out _);

        coalescer.CloseFlightsFor("me");

        Assert.NotSame(mine, coalescer.Join("k-mine", "me", "f", new Gate().Execute, out var joinedMine));
        Assert.False(joinedMine);
        Assert.Same(theirs, coalescer.Join("k-theirs", "them", "f", new Gate().Execute, out var joinedTheirs));
        Assert.True(joinedTheirs);
    }

    [Fact]
    public void KeyFor_SeparatesCallersQueriesAndKeyHeaders()
    {
        var coalescer = Coalescer();
        string Key(DefaultHttpContext c) => coalescer.KeyFor(c, "ListUsers")!.Value.Key;

        var baseline = Key(Request());
        Assert.Equal(baseline, Key(Request()));
        Assert.NotEqual(baseline, Key(Request(userId: "user-2")));
        Assert.NotEqual(baseline, Key(Request(query: "?tenantFilter=fabrikam.com")));
        Assert.NotEqual(baseline, Key(Request(headers: [("x-forwarded-for", "203.0.113.7")])));
        Assert.NotEqual(baseline, Key(Request(headers: [("x-cipp-impersonate-role", "readonly")])));
        Assert.NotEqual(baseline, Key(Request(headers: [("Host", "cipp.contoso.com")])));
        Assert.Equal(baseline, Key(Request(headers: [("User-Agent", "something")])));
    }

    [Fact]
    public void KeyFor_IsNullForEverythingThatMustNotBeCoalesced()
    {
        Assert.Null(Coalescer().KeyFor(Request(userId: null), "ListUsers"));
        Assert.Null(Coalescer().KeyFor(Request(method: "POST"), "ListUsers"));
        Assert.Null(Coalescer().KeyFor(Request(), "ExecAlertsList"));
        Assert.Null(Coalescer(excluded: "ListLog*").KeyFor(Request(), "ListLogs"));
        Assert.Null(Coalescer().KeyFor(Request(headers: [("x-craft-no-cache", "1")]), "ListUsers"));
        Assert.Null(Coalescer().KeyFor(Request(query: "?tenantFilter=contoso.com&InvalidateCache=true"), "ListUsers"));
        Assert.Null(Coalescer(enabled: false).KeyFor(Request(), "ListUsers"));
        Assert.Null(Coalescer(enabled: true, env: "false").KeyFor(Request(), "ListUsers"));
        Assert.NotNull(Coalescer(enabled: false, env: "true").KeyFor(Request(), "ListUsers"));
    }

    [Fact]
    public async Task JoinRacingLastLeave_NeverJoinsACancelledFlight_AndLeavesNothingBehind()
    {
        var coalescer = Coalescer();
        for (var i = 0; i < 10_000; i++)
        {
            var gate = new Gate();
            using var abort = new CancellationTokenSource();
            var leaderFlight = coalescer.Join("k", "u", "f", gate.Execute, out _);
            var leader = RequestCoalescer.WaitAsync(leaderFlight, abort.Token);

            RequestCoalescer.Flight? joinedFlight = null;
            var join = Task.Run(() => joinedFlight = coalescer.Join("k", "u", "f", gate.Execute, out _));
            var leave = Task.Run(abort.Cancel);
            await Task.WhenAll(join, leave);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => leader);

            // A follower that joined before the leader left must get a real result, never the cancelled run's 499.
            var joinedLeader = ReferenceEquals(joinedFlight, leaderFlight);
            gate.Release.TrySetResult(new ScriptResult { StatusCode = 200 });
            var result = await joinedFlight!.Task;
            await leaderFlight.Task;
            if (joinedLeader) Assert.Equal(200, result.StatusCode);
            Assert.Equal(0, coalescer.Count);
        }
    }

    private static async Task WaitForRun(Gate gate, int runs = 1)
    {
        for (var i = 0; i < 500 && Volatile.Read(ref gate.Runs) < runs; i++) await Task.Delay(10);
        Assert.Equal(runs, Volatile.Read(ref gate.Runs));
    }
}
