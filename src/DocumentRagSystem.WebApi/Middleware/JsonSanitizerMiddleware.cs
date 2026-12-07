using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.IO;

namespace DocumentRagSystem.WebApi.Middleware;

/// <summary>
/// Intercepts inbound application/json HTTP requests to sanitize rogue whitespace
/// and unwrap double-serialized JSON before model binding takes place.
/// Uses RecyclableMemoryStreamManager to avoid LOH fragmentations under heavy bombardment.
/// </summary>
public class JsonSanitizerMiddleware
{
    private const int MaxSanitizableBodySizeBytes = 10 * 1024 * 1024; // 10 MB defensive ceiling to prevent memory DOS
    private readonly RequestDelegate _next;
    private readonly ILogger<JsonSanitizerMiddleware> _logger;
    private readonly RecyclableMemoryStreamManager _streamManager;

    public JsonSanitizerMiddleware(
        RequestDelegate next,
        ILogger<JsonSanitizerMiddleware> logger,
        RecyclableMemoryStreamManager? streamManager = null)
    {
        _next = next;
        _logger = logger;
        // Why fallback to a new instance? To allow effortless testing without mandatory DI ceremony.
        _streamManager = streamManager ?? new RecyclableMemoryStreamManager();
    }

    public async Task InvokeAsync(HttpContext context)
    {
        if (ShouldProcessRequest(context))
        {
            await SanitizeRequestBodyAsync(context);
        }

        await _next(context);
    }

    private static bool ShouldProcessRequest(HttpContext context)
    {
        var request = context.Request;
        if (!HttpMethods.IsPost(request.Method) &&
            !HttpMethods.IsPut(request.Method) &&
            !HttpMethods.IsPatch(request.Method))
        {
            return false;
        }

        var contentType = request.ContentType;
        if (string.IsNullOrWhiteSpace(contentType) ||
            !contentType.Contains("application/json", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (request.ContentLength is 0)
        {
            return false;
        }

        if (request.ContentLength > MaxSanitizableBodySizeBytes)
        {
            return false;
        }

        return true;
    }

    private async Task SanitizeRequestBodyAsync(HttpContext context)
    {
        context.Request.EnableBuffering();

        string rawBody;
        using (var reader = new StreamReader(
            context.Request.Body,
            Encoding.UTF8,
            detectEncodingFromByteOrderMarks: true,
            leaveOpen: true))
        {
            rawBody = await reader.ReadToEndAsync();
        }

        if (JsonPayloadSanitizer.TrySanitize(rawBody, out var sanitizedBody))
        {
            _logger.LogInformation(
                "Sanitized malformed JSON payload for {Method} {Path}: neutralized rogue Unicode spaces or unwrapped double-serialized JSON.",
                context.Request.Method,
                context.Request.Path);

            var sanitizedBytes = Encoding.UTF8.GetBytes(sanitizedBody);

            // Why RecyclableMemoryStream? Under high concurrency, allocating tons of standard MemoryStream
            // instances causes GC pauses and Large Object Heap (LOH) fragmentation. Pooled buffers stay frosty.
            var pooledStream = _streamManager.GetStream("JsonSanitizerMiddleware", sanitizedBytes, 0, sanitizedBytes.Length);

            // Ensure the pooled stream is returned safely to the memory pool once the response completes
            context.Response.RegisterForDispose(pooledStream);

            context.Request.Body = pooledStream;
            context.Request.ContentLength = sanitizedBytes.Length;
        }
        else
        {
            // Why rewind? Because reading the stream advances the pointer to EOF,
            // and downstream endpoint model binders will otherwise read an empty body.
            context.Request.Body.Position = 0;
        }
    }
}

public static class JsonSanitizerMiddlewareExtensions
{
    public static IApplicationBuilder UseJsonSanitizer(this IApplicationBuilder app)
    {
        return app.UseMiddleware<JsonSanitizerMiddleware>();
    }
}
