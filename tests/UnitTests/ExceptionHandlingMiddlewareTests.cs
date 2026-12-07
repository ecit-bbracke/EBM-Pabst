using System;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using DocumentRagSystem.WebApi.Middleware;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace DocumentRagSystem.UnitTests;

public class ExceptionHandlingMiddlewareTests
{
    private readonly Mock<IHostEnvironment> _environmentMock;

    public ExceptionHandlingMiddlewareTests()
    {
        _environmentMock = new Mock<IHostEnvironment>();
        _environmentMock.Setup(e => e.EnvironmentName).Returns(Environments.Production);
    }

    [Fact]
    public async Task exceptionHandlingMiddleware_whenNoExceptionThrown_shouldCallNextMiddleware()
    {
        // GIVEN a normal pipeline execution with no exceptions:
        var context = new DefaultHttpContext();
        var nextInvoked = false;

        var middleware = new ExceptionHandlingMiddleware(
            next: (ctx) =>
            {
                nextInvoked = true;
                return Task.CompletedTask;
            },
            logger: NullLogger<ExceptionHandlingMiddleware>.Instance,
            environment: _environmentMock.Object);

        // WHEN executed:
        await middleware.InvokeAsync(context);

        // THEN next middleware should have run without incident:
        nextInvoked.Should().BeTrue();
    }

    [Fact]
    public async Task exceptionHandlingMiddleware_whenHttpRequestExceptionThrown_shouldReturn502BadGatewayWithProblemDetails()
    {
        // GIVEN a downstream call to an external service (e.g., Gemini or Qdrant) that fails:
        var context = new DefaultHttpContext();
        context.Request.Path = "/api/query";
        context.Response.Body = new MemoryStream();

        var middleware = new ExceptionHandlingMiddleware(
            next: (ctx) => throw new HttpRequestException("Gemini upstream endpoint refused connection"),
            logger: NullLogger<ExceptionHandlingMiddleware>.Instance,
            environment: _environmentMock.Object);

        // WHEN the exception is caught by middleware:
        await middleware.InvokeAsync(context);

        // THEN it should map to 502 Bad Gateway and emit standard RFC 7807 problem+json:
        context.Response.StatusCode.Should().Be(StatusCodes.Status502BadGateway);
        context.Response.ContentType.Should().StartWith("application/problem+json");
        context.Response.Headers.Should().ContainKey("X-Trace-Id");

        context.Response.Body.Position = 0;
        using var doc = await JsonDocument.ParseAsync(context.Response.Body);
        var root = doc.RootElement;

        // RFC 7807 core fields
        root.GetProperty("status").GetInt32().Should().Be(502);
        root.GetProperty("title").GetString().Should().Be("Bad Gateway");
        root.GetProperty("detail").GetString().Should().Contain("upstream service");
        root.GetProperty("instance").GetString().Should().Be("/api/query");
        root.GetProperty("type").GetString().Should().Be("https://httpstatuses.io/502");

        // Extensions
        root.GetProperty("traceId").GetString().Should().NotBeNullOrWhiteSpace();
        root.GetProperty("statusCode").GetInt32().Should().Be(502);
        root.GetProperty("error").GetString().Should().Be("Bad Gateway");
    }

    [Fact]
    public async Task exceptionHandlingMiddleware_whenTimeoutExceptionThrown_shouldReturn504GatewayTimeout()
    {
        // GIVEN a timeout during LLM inference:
        var context = new DefaultHttpContext();
        context.Request.Path = "/api/query";
        context.Response.Body = new MemoryStream();

        var middleware = new ExceptionHandlingMiddleware(
            next: (ctx) => throw new TimeoutException("Inference exceeded maximum allowed time"),
            logger: NullLogger<ExceptionHandlingMiddleware>.Instance,
            environment: _environmentMock.Object);

        // WHEN the timeout occurs:
        await middleware.InvokeAsync(context);

        // THEN status code 504 Gateway Timeout must be returned:
        context.Response.StatusCode.Should().Be(StatusCodes.Status504GatewayTimeout);

        context.Response.Body.Position = 0;
        using var doc = await JsonDocument.ParseAsync(context.Response.Body);
        var root = doc.RootElement;

        root.GetProperty("status").GetInt32().Should().Be(504);
        root.GetProperty("title").GetString().Should().Be("Gateway Timeout");
        root.GetProperty("type").GetString().Should().Be("https://httpstatuses.io/504");
    }

    [Fact]
    public async Task exceptionHandlingMiddleware_whenUnhandledGenericExceptionThrown_shouldReturn500InternalServerErrorWithTraceId()
    {
        // GIVEN an unforeseen exception:
        var context = new DefaultHttpContext();
        context.Request.Path = "/api/query";
        context.Response.Body = new MemoryStream();

        var middleware = new ExceptionHandlingMiddleware(
            next: (ctx) => throw new InvalidOperationException("Completely unexpected internal failure"),
            logger: NullLogger<ExceptionHandlingMiddleware>.Instance,
            environment: _environmentMock.Object);

        // WHEN processed:
        await middleware.InvokeAsync(context);

        // THEN standard 500 error is returned with correlation trace ID:
        context.Response.StatusCode.Should().Be(StatusCodes.Status500InternalServerError);

        context.Response.Body.Position = 0;
        using var doc = await JsonDocument.ParseAsync(context.Response.Body);
        var root = doc.RootElement;

        root.GetProperty("status").GetInt32().Should().Be(500);
        root.GetProperty("title").GetString().Should().Be("Internal Server Error");
        root.GetProperty("traceId").GetString().Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task exceptionHandlingMiddleware_whenHttpRequestExceptionContainsApiKey_shouldRedactApiKeyFromMessage()
    {
        // GIVEN an error message containing an exposed API key parameter:
        var context = new DefaultHttpContext();
        context.Request.Path = "/api/query";
        context.Response.Body = new MemoryStream();

        var middleware = new ExceptionHandlingMiddleware(
            next: (ctx) => throw new HttpRequestException("Call failed for https://generativelanguage.googleapis.com?key=AIzaSySecretApiKey123"),
            logger: NullLogger<ExceptionHandlingMiddleware>.Instance,
            environment: _environmentMock.Object);

        // WHEN handled:
        await middleware.InvokeAsync(context);

        // THEN the sensitive key parameter must be completely sanitized in the message:
        context.Response.Body.Position = 0;
        using var doc = await JsonDocument.ParseAsync(context.Response.Body);
        var detail = doc.RootElement.GetProperty("detail").GetString();

        detail.Should().NotContain("AIzaSySecretApiKey123");
        detail.Should().Contain("key=[REDACTED]");
    }
}
