using System.Net;
using System.Text.Json;
using SAPB1.Api.DTOs.Common;

namespace SAPB1.Api.Middleware;

/// <summary>
/// Catches unhandled exceptions, logs full details server-side (never including
/// connection strings, passwords or tokens), and returns a generic ApiResponse
/// to the client so internal details are never leaked (spec sections 16 & 22).
/// </summary>
public class ExceptionMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ILogger<ExceptionMiddleware> _logger;
    private readonly IHostEnvironment _env;

    public ExceptionMiddleware(RequestDelegate next, ILogger<ExceptionMiddleware> logger, IHostEnvironment env)
    {
        _next = next;
        _logger = logger;
        _env = env;
    }

    /// <summary>Exceptions that are an expected business answer (validation, not found, unauthorised), mapped to 4xx.</summary>
    public static bool IsExpected(Exception ex) => ex is ArgumentException or KeyNotFoundException or UnauthorizedAccessException;

    /// <summary>Level of Serilog's per-request line: an expected rejection is Information; a real fault or a 5xx is Error; everything else is Information.</summary>
    public static Serilog.Events.LogEventLevel RequestLogLevel(HttpContext context, double elapsedMs, Exception? ex) =>
        ex is not null && IsExpected(ex) ? Serilog.Events.LogEventLevel.Information
        : ex is not null || context.Response.StatusCode > 499 ? Serilog.Events.LogEventLevel.Error
        : Serilog.Events.LogEventLevel.Information;

    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await _next(context);
        }
        catch (Exception ex)
        {
            var expected = IsExpected(ex);
            var status = ex switch
            {
                UnauthorizedAccessException => (int)HttpStatusCode.Unauthorized,
                KeyNotFoundException => (int)HttpStatusCode.NotFound,
                ArgumentException => (int)HttpStatusCode.BadRequest,
                _ => (int)HttpStatusCode.InternalServerError
            };

            // A business rule saying no (bad input, not found, not signed in) is an answer, not a fault: one line, no stack trace, no error level.
            // A refused sign-in stays a warning because it is a security event. Anything else is a genuine fault and keeps its full details.
            if (!expected) _logger.LogError(ex, "Unhandled exception on {Method} {Path}", context.Request.Method, context.Request.Path);
            else if (ex is UnauthorizedAccessException) _logger.LogWarning("Access refused on {Method} {Path}: {Reason}", context.Request.Method, context.Request.Path, ex.Message);
            else _logger.LogInformation("Request rejected on {Method} {Path} ({Status}): {Reason}", context.Request.Method, context.Request.Path, status, ex.Message);

            context.Response.ContentType = "application/json";
            context.Response.StatusCode = status;

            var message = status == (int)HttpStatusCode.InternalServerError
                ? "An unexpected error occurred. Please try again or contact support."
                : ex.Message;

            // the stack trace is only for a genuine fault, and only in Development
            var response = ApiResponse<object>.Fail(message,
                !expected && _env.IsDevelopment() ? new List<string> { ex.ToString() } : null);

            await context.Response.WriteAsync(JsonSerializer.Serialize(response));
        }
    }
}
