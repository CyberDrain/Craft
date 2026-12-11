using System.Collections;
using Craft.Services;
using Microsoft.AspNetCore.Http;

namespace Craft.Tests;

/// <summary>
/// Handlers build links and stored addresses from <c>$Request.Headers.'x-ms-original-url'</c>, so Craft
/// always builds it from the request's Host, path and query with an https scheme, and a header of that
/// name sent with the request never reaches them.
/// </summary>
public class RequestOriginalUrlTests
{
    private static async Task<Hashtable> Snapshot(Action<HttpRequest> configure)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "GET";
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("cipp.example.com");
        context.Request.Path = "/api/ListTenants";
        context.Request.QueryString = new QueryString("?a=1");
        configure(context.Request);
        return await PowerShellRunnerService.SnapshotRequest(context);
    }

    private static string? OriginalUrl(Hashtable request) =>
        ((Hashtable)request["Headers"]!)["x-ms-original-url"] as string;

    [Fact]
    public async Task NoHeaderSent_IsBuiltFromTheRequest()
    {
        var request = await Snapshot(_ => { });

        Assert.Equal("https://cipp.example.com/api/ListTenants?a=1", OriginalUrl(request));
        Assert.Equal(OriginalUrl(request), request["Url"]);
    }

    [Theory]
    [InlineData("X-MS-Original-URL")]
    [InlineData("x-ms-original-url")]
    public async Task HeaderSentWithTheRequest_IsReplaced(string name)
    {
        var request = await Snapshot(r => r.Headers[name] = "https://other.example.net/api/ListTenants");

        Assert.Equal("https://cipp.example.com/api/ListTenants?a=1", OriginalUrl(request));
    }

    [Theory]
    [InlineData("https")]
    [InlineData("HTTPS")]
    [InlineData("http")]
    [InlineData("https,http")]
    [InlineData("https://other.example.net/")]
    public async Task ForwardedProto_OnlyEverGivesHttps(string forwardedProto)
    {
        var request = await Snapshot(r => r.Headers["X-Forwarded-Proto"] = forwardedProto);

        Assert.Equal("https://cipp.example.com/api/ListTenants?a=1", OriginalUrl(request));
    }

    [Fact]
    public async Task HttpBehindAProxy_IsReportedAsHttps()
    {
        var request = await Snapshot(r => r.Scheme = "http");

        Assert.Equal("https://cipp.example.com/api/ListTenants?a=1", OriginalUrl(request));
    }
}
