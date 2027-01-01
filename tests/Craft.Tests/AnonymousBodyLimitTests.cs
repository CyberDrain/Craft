using Craft.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace Craft.Tests;

public class AnonymousBodyLimitTests
{
    private sealed class BodyLimit : IHttpMaxRequestBodySizeFeature
    {
        public bool IsReadOnly => false;
        public long? MaxRequestBodySize { get; set; } = 100L * 1024 * 1024;
    }

    private static DefaultHttpContext Request(long? length, bool signedIn = false)
    {
        var context = new DefaultHttpContext();
        context.Features.Set<IHttpMaxRequestBodySizeFeature>(new BodyLimit());
        context.Request.ContentLength = length;
        if (signedIn) context.Request.Headers["x-ms-client-principal"] = "eyJ1c2VyRGV0YWlscyI6ImEifQ==";
        return context;
    }

    [Fact]
    public void AnonymousBodyOverTheCap_IsRefusedBeforeItIsRead()
    {
        var context = Request(2048);

        Assert.False(AnonymousBodyLimit.Apply(context, 1024));
        Assert.Equal(StatusCodes.Status413PayloadTooLarge, context.Response.StatusCode);
    }

    [Fact]
    public void AnonymousBodyWithoutALength_IsHeldToTheCapWhileRead()
    {
        var context = Request(null);

        Assert.True(AnonymousBodyLimit.Apply(context, 1024));
        Assert.Equal(1024, context.Features.Get<IHttpMaxRequestBodySizeFeature>()!.MaxRequestBodySize);
    }

    [Fact]
    public void SignedInCaller_KeepsTheGlobalLimit()
    {
        var context = Request(2048, signedIn: true);

        Assert.True(AnonymousBodyLimit.Apply(context, 1024));
        Assert.Equal(100L * 1024 * 1024, context.Features.Get<IHttpMaxRequestBodySizeFeature>()!.MaxRequestBodySize);
    }
}
