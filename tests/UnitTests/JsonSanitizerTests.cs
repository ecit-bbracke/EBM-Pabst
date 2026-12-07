using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using DocumentRagSystem.WebApi.Middleware;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DocumentRagSystem.UnitTests;

public class JsonSanitizerTests
{
    [Fact]
    public void trySanitize_withNullOrEmptyInput_shouldReturnFalseAndLeaveInputUnchanged()
    {
        // GIVEN an empty or null input:
        var input = string.Empty;

        // WHEN we attempt to sanitize:
        var result = JsonPayloadSanitizer.TrySanitize(input, out var sanitized);

        // THEN it should indicate no modification and preserve the original input:
        result.Should().BeFalse();
        sanitized.Should().Be(input);
    }

    [Fact]
    public void trySanitize_withStandardCleanJson_shouldReturnFalseAndNotModify()
    {
        // GIVEN a pristine, perfectly valid JSON document:
        const string cleanJson = "{\"question\": \"Er K3G560PC0401 kompatibel med 400V?\", \"mode\": \"json\"}";

        // WHEN we attempt sanitization:
        var result = JsonPayloadSanitizer.TrySanitize(cleanJson, out var sanitized);

        // THEN it should recognize perfection and leave it untouched:
        result.Should().BeFalse();
        sanitized.Should().Be(cleanJson);
    }

    [Fact]
    public void trySanitize_withNonBreakingSpacesOutsideAndInsideStrings_shouldNormalizeToStandardSpacesAndReturnTrue()
    {
        // GIVEN a payload contaminated with non-breaking spaces (\u00A0) from an enthusiastic copy-paste operation:
        const string contaminatedJson = "{\u00a0\u00a0\"question\":\u00a0\"Er\u00a0K3G560PC0401\u00a0kompatibel\u00a0med\u00a0400V?\",\u00a0\u00a0\"mode\":\u00a0\"json\"\u00a0}";

        // WHEN sanitizing the corrupted JSON:
        var result = JsonPayloadSanitizer.TrySanitize(contaminatedJson, out var sanitized);

        // THEN rogue non-breaking spaces must be eliminated in favor of standard 0x20 spaces:
        result.Should().BeTrue();
        sanitized.Should().NotContain("\u00a0");
        sanitized.Should().Be("{  \"question\": \"Er K3G560PC0401 kompatibel med 400V?\",  \"mode\": \"json\" }");
    }

    [Fact]
    public void trySanitize_withVariousUnicodeSpacesAndBOM_shouldNormalizeOrRemoveAndReturnTrue()
    {
        // GIVEN a JSON string laced with zero-width spaces (\u200B), narrow no-break spaces (\u202F), and a BOM (\uFEFF):
        const string nastyJson = "\uFEFF{\u202F\"question\":\u200B\"Test\u3000Value\"}";

        // WHEN sanitized:
        var result = JsonPayloadSanitizer.TrySanitize(nastyJson, out var sanitized);

        // THEN zero-width gremlins must be erased and wide spaces converted to standard spaces:
        result.Should().BeTrue();
        sanitized.Should().NotContain("\uFEFF");
        sanitized.Should().NotContain("\u200B");
        sanitized.Should().NotContain("\u202F");
        sanitized.Should().NotContain("\u3000");
        sanitized.Should().Be("{ \"question\":\"Test Value\"}");
    }

    [Fact]
    public void trySanitize_withDoubleSerializedJsonObject_shouldUnwrapToCleanJsonAndReturnTrue()
    {
        // GIVEN a payload where someone accidentally double-encoded JSON into a quoted string:
        const string doubleSerialized = "\"{\\r\\n  \\\"question\\\": \\\"Er K3G560PC0401 kompatibel med 400V?\\\",\\r\\n  \\\"mode\\\": \\\"json\\\"\\r\\n}\"";

        // WHEN sanitizing:
        var result = JsonPayloadSanitizer.TrySanitize(doubleSerialized, out var sanitized);

        // THEN it should be unwrapped to the raw JSON object:
        result.Should().BeTrue();
        sanitized.Trim().Should().StartWith("{");
        sanitized.Trim().Should().EndWith("}");
        sanitized.Should().Contain("\"question\": \"Er K3G560PC0401 kompatibel med 400V?\"");
    }

    [Fact]
    public void trySanitize_withDoubleSerializedJsonAndEmbeddedUnicodeSpaces_shouldUnwrapAndNormalizeSpaces()
    {
        // GIVEN a double-serialized string that also contains non-breaking spaces inside:
        const string doubleSerializedWithNbsp = "\"{\\\"question\\\":\\\"Er\\u00a0K3G560PC0401\\u00a0kompatibel\\\"}\"";

        // WHEN sanitizing:
        var result = JsonPayloadSanitizer.TrySanitize(doubleSerializedWithNbsp, out var sanitized);

        // THEN it should both unwrap the string and replace the non-breaking spaces:
        result.Should().BeTrue();
        sanitized.Should().Be("{\"question\":\"Er K3G560PC0401 kompatibel\"}");
    }

    [Fact]
    public void trySanitize_withInvalidJsonString_shouldReturnFalseAndNotUnwrap()
    {
        // GIVEN an ordinary quoted string that is NOT serialized JSON:
        const string regularQuotedString = "\"Just an ordinary string without JSON inside\"";

        // WHEN attempting to sanitize:
        var result = JsonPayloadSanitizer.TrySanitize(regularQuotedString, out var sanitized);

        // THEN it should remain untouched:
        result.Should().BeFalse();
        sanitized.Should().Be(regularQuotedString);
    }

    [Fact]
    public async Task jsonSanitizerMiddleware_withMalformedNbspPayload_shouldReplaceRequestBodyWithSanitizedStream()
    {
        // GIVEN an HTTP POST request containing non-breaking spaces in its JSON body:
        const string inputWithNbsp = "{\u00a0\"question\":\u00a0\"Test\"\u00a0}";
        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Post;
        context.Request.ContentType = "application/json";

        var bodyBytes = Encoding.UTF8.GetBytes(inputWithNbsp);
        context.Request.Body = new MemoryStream(bodyBytes);
        context.Request.ContentLength = bodyBytes.Length;

        var nextCalled = false;
        var middleware = new JsonSanitizerMiddleware(
            next: (ctx) =>
            {
                nextCalled = true;
                return Task.CompletedTask;
            },
            logger: NullLogger<JsonSanitizerMiddleware>.Instance);

        // WHEN the middleware processes the request:
        await middleware.InvokeAsync(context);

        // THEN downstream middleware is invoked, and the request body stream contains sanitized JSON:
        nextCalled.Should().BeTrue();
        context.Request.Body.Position = 0;
        using var reader = new StreamReader(context.Request.Body, Encoding.UTF8);
        var resultingBody = await reader.ReadToEndAsync();

        resultingBody.Should().Be("{ \"question\": \"Test\" }");
        resultingBody.Should().NotContain("\u00a0");
    }

    [Fact]
    public async Task jsonSanitizerMiddleware_withCustomStreamManager_shouldUsePooledStreamAndRegisterForDispose()
    {
        // GIVEN a custom RecyclableMemoryStreamManager instance and a request needing sanitization:
        var streamManager = new Microsoft.IO.RecyclableMemoryStreamManager();
        const string inputWithNbsp = "{\u00a0\"key\":\u00a0\"val\"\u00a0}";
        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Post;
        context.Request.ContentType = "application/json";

        var bodyBytes = Encoding.UTF8.GetBytes(inputWithNbsp);
        context.Request.Body = new MemoryStream(bodyBytes);
        context.Request.ContentLength = bodyBytes.Length;

        var middleware = new JsonSanitizerMiddleware(
            next: (ctx) => Task.CompletedTask,
            logger: NullLogger<JsonSanitizerMiddleware>.Instance,
            streamManager: streamManager);

        // WHEN the middleware processes the request:
        await middleware.InvokeAsync(context);

        // THEN the replacement stream should be an instance of RecyclableMemoryStream:
        context.Request.Body.Should().BeAssignableTo<Microsoft.IO.RecyclableMemoryStream>();
        context.Request.Body.Position = 0;
        using var reader = new StreamReader(context.Request.Body, Encoding.UTF8);
        var text = await reader.ReadToEndAsync();
        text.Should().Be("{ \"key\": \"val\" }");
    }

    [Fact]
    public async Task jsonSanitizerMiddleware_withNonJsonContentType_shouldPassThroughWithoutTouchingBody()
    {
        // GIVEN an HTTP POST request with a non-JSON content type (e.g., text/plain):
        const string rawText = "Some raw text \u00a0 not JSON";
        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Post;
        context.Request.ContentType = "text/plain";

        var bodyBytes = Encoding.UTF8.GetBytes(rawText);
        context.Request.Body = new MemoryStream(bodyBytes);
        context.Request.ContentLength = bodyBytes.Length;

        var nextCalled = false;
        var middleware = new JsonSanitizerMiddleware(
            next: (ctx) =>
            {
                nextCalled = true;
                return Task.CompletedTask;
            },
            logger: NullLogger<JsonSanitizerMiddleware>.Instance);

        // WHEN the middleware processes the request:
        await middleware.InvokeAsync(context);

        // THEN it passes through without modifying the stream:
        nextCalled.Should().BeTrue();
        context.Request.Body.Position = 0;
        using var reader = new StreamReader(context.Request.Body, Encoding.UTF8);
        var resultingBody = await reader.ReadToEndAsync();
        resultingBody.Should().Be(rawText);
    }

    [Fact]
    public async Task jsonSanitizerMiddleware_withGetMethod_shouldPassThroughWithoutTouchingBody()
    {
        // GIVEN an HTTP GET request (which typically carries no body):
        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Get;
        context.Request.ContentType = "application/json";

        var nextCalled = false;
        var middleware = new JsonSanitizerMiddleware(
            next: (ctx) =>
            {
                nextCalled = true;
                return Task.CompletedTask;
            },
            logger: NullLogger<JsonSanitizerMiddleware>.Instance);

        // WHEN processed:
        await middleware.InvokeAsync(context);

        // THEN it passes right through to next:
        nextCalled.Should().BeTrue();
    }
}
