using Craft.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;

namespace Craft.Tests;

/// <summary>
/// The budgets exist so a flood of slow calls can never refuse the health probe (which got a healthy hosted
/// instance recycled by auto-heal) and so API clients can never take the UI's share. Pinned: probes pass when
/// every slot is taken, API overflow is a 429 with Retry-After while the UI still gets in, the shared cap
/// covers both, and slots come back after success, failure and rejection.
/// </summary>
public class ConnectionBudgetMiddlewareTests
{
    private const string HealthPath = "/healthz";

    private static DefaultHttpContext Ctx(string path, bool api)
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Path = path;
        ctx.Request.Headers["x-ms-client-principal-idp"] = api ? "aad" : "azureStaticWebApps";
        ctx.Request.Headers["x-ms-client-principal-name"] = api ? "11111111-2222-3333-4444-555555555555" : "user@contoso.com";
        ctx.Response.Body = new MemoryStream();
        return ctx;
    }

    private sealed class Held
    {
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls;
        public Task Next(HttpContext _) { Interlocked.Increment(ref Calls); return Release.Task; }
    }

    private static ConnectionBudgetMiddleware Mw(RequestDelegate next, int shared, int api) =>
        new(next, NullLoggerFactory.Instance, shared, api, HealthPath, retryAfterSeconds: 10);

    [Fact]
    public async Task Api_OverItsBudget_Gets429_WhileUiStillGetsIn()
    {
        var held = new Held();
        var mw = Mw(held.Next, shared: 10, api: 2);

        var inFlight = new[] { mw.InvokeAsync(Ctx("/api/ListThings", api: true)), mw.InvokeAsync(Ctx("/api/ListThings", api: true)) };
        var rejected = Ctx("/api/ListThings", api: true);
        await mw.InvokeAsync(rejected);
        var ui = mw.InvokeAsync(Ctx("/api/ListThings", api: false));

        Assert.Equal(429, rejected.Response.StatusCode);
        Assert.Equal("10", rejected.Response.Headers.RetryAfter.ToString());
        Assert.Equal(3, held.Calls);

        held.Release.SetResult();
        await Task.WhenAll([.. inFlight, ui]);
    }

    [Fact]
    public async Task SharedBudget_CoversUiAndApi_AndHealthProbesStillPass()
    {
        var held = new Held();
        var mw = Mw(held.Next, shared: 2, api: 5);

        var inFlight = new[] { mw.InvokeAsync(Ctx("/api/ListThings", api: false)), mw.InvokeAsync(Ctx("/.craft/events", api: false)) };
        var ui = Ctx("/", api: false);
        var api = Ctx("/api/ListThings", api: true);
        await mw.InvokeAsync(ui);
        await mw.InvokeAsync(api);
        var probes = new[] { mw.InvokeAsync(Ctx(HealthPath, api: false)), mw.InvokeAsync(Ctx("/API/setup/health", api: false)) };

        Assert.Equal(429, ui.Response.StatusCode);
        Assert.Equal(429, api.Response.StatusCode);
        Assert.Equal(4, held.Calls);

        held.Release.SetResult();
        await Task.WhenAll([.. inFlight, .. probes]);
    }

    [Fact]
    public async Task Slots_ComeBack_AfterSuccessFailureAndRejection()
    {
        Func<HttpContext, Task> next = _ => Task.CompletedTask;
        var mw = Mw(ctx => next(ctx), shared: 1, api: 1);

        await mw.InvokeAsync(Ctx("/api/ListThings", api: true));

        next = _ => throw new InvalidOperationException();
        await Assert.ThrowsAsync<InvalidOperationException>(() => mw.InvokeAsync(Ctx("/api/ListThings", api: true)));

        // An API request turned away by the shared cap must give back the API slot it took first.
        var held = new Held();
        next = held.Next;
        var ui = mw.InvokeAsync(Ctx("/api/ListThings", api: false));
        var bounced = Ctx("/api/ListThings", api: true);
        await mw.InvokeAsync(bounced);
        Assert.Equal(429, bounced.Response.StatusCode);
        held.Release.SetResult();
        await ui;

        next = _ => Task.CompletedTask;
        var after = Ctx("/api/ListThings", api: true);
        await mw.InvokeAsync(after);
        Assert.Equal(200, after.Response.StatusCode);
    }
}
