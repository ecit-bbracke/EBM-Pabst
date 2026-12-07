using System;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DocumentRagSystem.WebApi.Middleware;

/// <summary>
/// Defensive exception-handling middleware providing RFC 7807 / RFC 9457 compliant ProblemDetails,
/// TraceId correlation, and upstream gateway failure categorization.
/// </summary>
public class ExceptionHandlingMiddleware
{
    private const string ProblemJsonContentType = "application/problem+json; charset=utf-8";
    private readonly RequestDelegate _next;
    private readonly ILogger<ExceptionHandlingMiddleware> _logger;
    private readonly IHostEnvironment _environment;

    public ExceptionHandlingMiddleware(
        RequestDelegate next,
        ILogger<ExceptionHandlingMiddleware> logger,
        IHostEnvironment environment)
    {
        _next = next;
        _logger = logger;
        _environment = environment;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await _next(context);
        }
        catch (Exception ex)
        {
            await HandleExceptionAsync(context, ex);
        }
    }

    private async Task HandleExceptionAsync(HttpContext context, Exception exception)
    {
        // Why check HasStarted? If headers/bytes have already been dispatched down the wire,
        // attempting to rewrite status code or headers will throw an InvalidOperationException.
        if (context.Response.HasStarted)
        {
            _logger.LogWarning(
                exception,
                "Unhandled exception occurred, but HTTP response has already started for {Method} {Path}.",
                context.Request.Method,
                context.Request.Path);
            return;
        }

        var (statusCode, errorTitle, userMessage) = CategorizeException(context, exception);
        var traceId = context.TraceIdentifier;

        _logger.LogError(
            exception,
            "HTTP {StatusCode} ({ErrorTitle}) on {Method} {Path} [TraceId: {TraceId}]: {Message}",
            statusCode,
            errorTitle,
            context.Request.Method,
            context.Request.Path,
            traceId,
            exception.Message);

        context.Response.Clear();
        context.Response.StatusCode = statusCode;
        context.Response.ContentType = ProblemJsonContentType;
        context.Response.Headers["X-Trace-Id"] = traceId;

        // Construct standard RFC 7807 ProblemDetails object
        var problemDetails = new ProblemDetails
        {
            Status = statusCode,
            Title = errorTitle,
            Detail = userMessage,
            Instance = context.Request.Path.Value,
            Type = $"https://httpstatuses.io/{statusCode}"
        };

        // Attach operational metadata and backward-compatible extensions
        problemDetails.Extensions["traceId"] = traceId;
        problemDetails.Extensions["timestamp"] = DateTime.UtcNow;
        problemDetails.Extensions["error"] = errorTitle;
        problemDetails.Extensions["statusCode"] = statusCode;
        problemDetails.Extensions["message"] = userMessage;

        if (_environment.IsDevelopment())
        {
            problemDetails.Extensions["exceptionDetails"] = exception.ToString();
        }

        var jsonOptions = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = false
        };

        await context.Response.WriteAsync(JsonSerializer.Serialize(problemDetails, jsonOptions));
    }

    private static (int StatusCode, string ErrorTitle, string UserMessage) CategorizeException(
        HttpContext context,
        Exception exception)
    {
        return exception switch
        {
            // Upstream HTTP client failures (Gemini, Local LLM, Qdrant REST)
            HttpRequestException httpEx => (
                StatusCodes.Status502BadGateway,
                "Bad Gateway",
                $"An error occurred communicating with an upstream service: {SanitizeErrorMessage(httpEx.Message)}"
            ),

            // Timeouts on LLM inferences or long-running searches
            TimeoutException => (
                StatusCodes.Status504GatewayTimeout,
                "Gateway Timeout",
                "The operation timed out waiting for upstream LLM or vector database responses."
            ),

            // Client aborted or internal cancellation token triggered
            OperationCanceledException when !context.RequestAborted.IsCancellationRequested => (
                StatusCodes.Status504GatewayTimeout,
                "Gateway Timeout",
                "The request processing exceeded the configured execution deadline."
            ),

            OperationCanceledException when context.RequestAborted.IsCancellationRequested => (
                499, // Client Closed Request
                "Client Closed Request",
                "The client disconnected before processing could complete."
            ),

            // Malformed inputs or bad payloads that bypassed initial validation
            BadHttpRequestException badHttpEx => (
                StatusCodes.Status400BadRequest,
                "Bad Request",
                badHttpEx.Message
            ),

            JsonException jsonEx => (
                StatusCodes.Status400BadRequest,
                "Invalid JSON",
                $"Malformed JSON payload: {jsonEx.Message}"
            ),

            ArgumentException argEx => (
                StatusCodes.Status400BadRequest,
                "Invalid Arguments",
                argEx.Message
            ),

            UnauthorizedAccessException => (
                StatusCodes.Status401Unauthorized,
                "Unauthorized",
                "Access is denied."
            ),

            // Standard fallback for unexpected crashes
            _ => (
                StatusCodes.Status500InternalServerError,
                "Internal Server Error",
                "An unexpected internal error occurred. Please contact the administrator with the provided TraceId."
            )
        };
    }

    private static string SanitizeErrorMessage(string message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return "Upstream request failed.";

        // Strip anything resembling an API key to avoid accidental disclosure in error payloads
        return System.Text.RegularExpressions.Regex.Replace(
            message,
            @"key=([a-zA-Z0-9_\-]+)",
            "key=[REDACTED]",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    }
}

public static class ExceptionHandlingMiddlewareExtensions
{
    public static IApplicationBuilder UseApiExceptionHandling(this IApplicationBuilder app)
    {
        return app.UseMiddleware<ExceptionHandlingMiddleware>();
    }
}
