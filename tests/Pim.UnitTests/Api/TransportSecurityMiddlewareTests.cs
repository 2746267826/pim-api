using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Pim.Api.Infrastructure.Http;
using Xunit;

namespace Pim.UnitTests.Api;

public class TransportSecurityMiddlewareTests
{
    [Fact]
    public async Task RemoteCleartextRequestIsRejectedBeforeNextMiddleware()
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.10");
        context.Request.Scheme = Uri.UriSchemeHttp;
        context.Request.Path = "/api/v1/auth/login";
        context.Response.Body = new MemoryStream();
        var nextCalled = false;

        var middleware = CreateMiddleware(_ =>
        {
            nextCalled = true;
            return Task.CompletedTask;
        });

        await middleware.InvokeAsync(context);

        Assert.False(nextCalled);
        Assert.Equal(StatusCodes.Status426UpgradeRequired, context.Response.StatusCode);
        Assert.Equal(
            TransportSecurityMiddleware.HttpsRequiredValue,
            context.Response.Headers[TransportSecurityMiddleware.TransportHeaderName]);
        context.Response.Body.Position = 0;
        var body = await new StreamReader(context.Response.Body, Encoding.UTF8).ReadToEndAsync();
        Assert.Contains("42600", body);
        Assert.Contains("HTTPS", body);
    }

    [Fact]
    public async Task LoopbackHealthAndVersionRemainUsableOverHttp()
    {
        foreach (var path in new[] { "/health", "/health/ready", "/api/version" })
        {
            var context = new DefaultHttpContext();
            context.Connection.RemoteIpAddress = IPAddress.Loopback;
            context.Request.Scheme = Uri.UriSchemeHttp;
            context.Request.Path = path;
            var nextCalled = false;

            var middleware = CreateMiddleware(_ =>
            {
                nextCalled = true;
                return Task.CompletedTask;
            });

            await middleware.InvokeAsync(context);

            Assert.True(nextCalled, path);
            Assert.Equal(
                TransportSecurityMiddleware.CleartextValue,
                context.Response.Headers[TransportSecurityMiddleware.TransportHeaderName]);
        }
    }

    [Fact]
    public async Task MetricsCleartextReachesEndpointAndKeepsCleartextMarker()
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.10");
        context.Request.Scheme = Uri.UriSchemeHttp;
        context.Request.Path = "/metrics";
        var nextCalled = false;

        var middleware = CreateMiddleware(_ =>
        {
            nextCalled = true;
            return Task.CompletedTask;
        });

        await middleware.InvokeAsync(context);

        Assert.True(nextCalled);
        Assert.Equal(
            TransportSecurityMiddleware.CleartextValue,
            context.Response.Headers[TransportSecurityMiddleware.TransportHeaderName]);
    }

    [Fact]
    public async Task HttpsResponseGetsHstsHeader()
    {
        var context = new DefaultHttpContext();
        context.Request.Scheme = Uri.UriSchemeHttps;
        context.Request.Path = "/api/v1/notes";
        var nextCalled = false;

        var middleware = CreateMiddleware(_ =>
        {
            nextCalled = true;
            return Task.CompletedTask;
        });

        await middleware.InvokeAsync(context);

        Assert.True(nextCalled);
        Assert.Equal(
            $"max-age={TransportSecurityOptions.DefaultHstsMaxAgeSeconds}",
            context.Response.Headers["Strict-Transport-Security"]);
        Assert.False(context.Response.Headers.ContainsKey(
            TransportSecurityMiddleware.TransportHeaderName));
    }

    [Fact]
    public async Task EnforcementCanBeDisabledForLocalDevelopment()
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.10");
        context.Request.Scheme = Uri.UriSchemeHttp;
        context.Request.Path = "/api/v1/notes";
        var nextCalled = false;

        var middleware = CreateMiddleware(
            _ =>
            {
                nextCalled = true;
                return Task.CompletedTask;
            },
            new TransportSecurityOptions
            {
                EnforceHttps = false,
                AllowLoopbackCleartext = true,
                HstsMaxAgeSeconds = 0,
            });

        await middleware.InvokeAsync(context);

        Assert.True(nextCalled);
        Assert.False(context.Response.Headers.ContainsKey(
            TransportSecurityMiddleware.TransportHeaderName));
    }

    [Fact]
    public async Task LoopbackCleartextIsRejectedWhenDevelopmentExceptionIsOff()
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Loopback;
        context.Request.Scheme = Uri.UriSchemeHttp;
        context.Request.Path = "/api/v1/auth/login";
        context.Response.Body = new MemoryStream();
        var nextCalled = false;
        var middleware = CreateMiddleware(
            _ =>
            {
                nextCalled = true;
                return Task.CompletedTask;
            },
            new TransportSecurityOptions
            {
                EnforceHttps = true,
                AllowLoopbackCleartext = false,
                HstsMaxAgeSeconds = TransportSecurityOptions.DefaultHstsMaxAgeSeconds,
            });

        await middleware.InvokeAsync(context);

        Assert.False(nextCalled);
        Assert.Equal(StatusCodes.Status426UpgradeRequired, context.Response.StatusCode);
        Assert.Equal(
            TransportSecurityMiddleware.HttpsRequiredValue,
            context.Response.Headers[TransportSecurityMiddleware.TransportHeaderName]);
    }

    [Fact]
    public async Task TransportSecurityBoundary_Ipv4MappedAddressesFollowConfiguredLoopbackPolicy()
    {
        // 1. IPv4-mapped loopback reaches the next middleware with the cleartext marker.
        var loopbackContext = new DefaultHttpContext();
        loopbackContext.Connection.RemoteIpAddress = IPAddress.Parse("::ffff:127.0.0.1");
        loopbackContext.Request.Scheme = Uri.UriSchemeHttp;
        loopbackContext.Request.Path = "/api/v1/auth/login";
        var loopbackNextCalled = false;
        var loopbackMiddleware = CreateMiddleware(_ =>
        {
            loopbackNextCalled = true;
            return Task.CompletedTask;
        });

        await loopbackMiddleware.InvokeAsync(loopbackContext);

        Assert.True(loopbackNextCalled);
        Assert.Equal("cleartext", loopbackContext.Response.Headers["X-Pim-Transport"]);

        // 2. IPv4-mapped remote address is rejected with the fail-closed 426 contract.
        var remoteContext = new DefaultHttpContext();
        remoteContext.Connection.RemoteIpAddress = IPAddress.Parse("::ffff:203.0.113.10");
        remoteContext.Request.Scheme = Uri.UriSchemeHttp;
        remoteContext.Request.Path = "/api/v1/auth/login";
        remoteContext.Response.Body = new MemoryStream();
        var remoteNextCalled = false;
        var remoteMiddleware = CreateMiddleware(_ =>
        {
            remoteNextCalled = true;
            return Task.CompletedTask;
        });

        await remoteMiddleware.InvokeAsync(remoteContext);

        Assert.False(remoteNextCalled);
        Assert.Equal(StatusCodes.Status426UpgradeRequired, remoteContext.Response.StatusCode);
        Assert.Equal("https-required", remoteContext.Response.Headers["X-Pim-Transport"]);
        Assert.Equal("TLS/1.2", remoteContext.Response.Headers["Upgrade"]);
        Assert.Equal("no-store", remoteContext.Response.Headers["Cache-Control"]);
        Assert.StartsWith("application/json", remoteContext.Response.ContentType);
        remoteContext.Response.Body.Position = 0;
        var remoteBody = await new StreamReader(remoteContext.Response.Body, Encoding.UTF8).ReadToEndAsync();
        using var remoteJson = JsonDocument.Parse(remoteBody);
        var remoteCode = remoteJson.RootElement.GetProperty("code");
        Assert.Equal(JsonValueKind.Number, remoteCode.ValueKind);
        Assert.Equal(42600, remoteCode.GetInt32());

        // 3. Missing remote address fails closed with the same 426 contract.
        var missingContext = new DefaultHttpContext();
        missingContext.Request.Scheme = Uri.UriSchemeHttp;
        missingContext.Request.Path = "/api/v1/auth/login";
        missingContext.Response.Body = new MemoryStream();
        var missingNextCalled = false;
        var missingMiddleware = CreateMiddleware(_ =>
        {
            missingNextCalled = true;
            return Task.CompletedTask;
        });

        await missingMiddleware.InvokeAsync(missingContext);

        Assert.False(missingNextCalled);
        Assert.Equal(StatusCodes.Status426UpgradeRequired, missingContext.Response.StatusCode);
        Assert.Equal("https-required", missingContext.Response.Headers["X-Pim-Transport"]);
        Assert.Equal("TLS/1.2", missingContext.Response.Headers["Upgrade"]);
        Assert.Equal("no-store", missingContext.Response.Headers["Cache-Control"]);
        Assert.StartsWith("application/json", missingContext.Response.ContentType);
        missingContext.Response.Body.Position = 0;
        var missingBody = await new StreamReader(missingContext.Response.Body, Encoding.UTF8).ReadToEndAsync();
        using var missingJson = JsonDocument.Parse(missingBody);
        var missingCode = missingJson.RootElement.GetProperty("code");
        Assert.Equal(JsonValueKind.Number, missingCode.ValueKind);
        Assert.Equal(42600, missingCode.GetInt32());
    }

    private static TransportSecurityMiddleware CreateMiddleware(
        RequestDelegate next,
        TransportSecurityOptions? options = null)
        => new(
            next,
            options ?? new TransportSecurityOptions
            {
                EnforceHttps = true,
                AllowLoopbackCleartext = true,
                HstsMaxAgeSeconds = TransportSecurityOptions.DefaultHstsMaxAgeSeconds,
            },
            NullLogger<TransportSecurityMiddleware>.Instance);
}
