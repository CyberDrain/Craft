using Craft.Configuration;
using Craft.Hosting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Logging;

namespace Craft.Tests;

public class SecurityHeadersTests
{
    private static async Task<HttpResponseMessage> GetAsync(string? csp)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        var app = builder.Build();
        var settings = new CraftSettings();
        settings.Frontend.ContentSecurityPolicy = csp!;
        app.UseCraftContentSecurityPolicy(settings);
        app.MapGet("/echo", () => Results.Text("<h1>echoed</h1>", "text/plain"));
        await app.StartAsync();
        var response = await app.GetTestClient().GetAsync("/echo");
        await app.StopAsync();
        return response;
    }

    [Theory]
    [InlineData("default-src 'self'")]
    [InlineData("")]
    public async Task EveryResponse_IsMarkedNosniff(string csp)
    {
        // Text an endpoint echoes back must never be sniffed into HTML
        using var response = await GetAsync(csp);

        Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal(csp.Length > 0, response.Headers.Contains("Content-Security-Policy"));
    }
}
