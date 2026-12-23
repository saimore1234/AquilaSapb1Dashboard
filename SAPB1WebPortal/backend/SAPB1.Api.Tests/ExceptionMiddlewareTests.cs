using Xunit;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SAPB1.Api.Middleware;
using Serilog.Events;

namespace SAPB1.Api.Tests;

/// <summary>D-04: an expected business rejection is an answer, not a fault. It keeps its HTTP status and message, is logged as one Information line without a stack trace,
/// and a refused request stays a warning; a genuine fault is still an Error with its exception.</summary>
public sealed class ExceptionMiddlewareTests
{
    private sealed record Entry(LogLevel Level, string Message, Exception? Error);
    private sealed class Capture : ILogger<ExceptionMiddleware>
    {
        public List<Entry> Entries { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => Entries.Add(new Entry(logLevel, formatter(state, exception), exception));
    }
    private sealed class Env : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = "test";
        public string ContentRootPath { get; set; } = "";
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;
    }

    private static async Task<(int Status, string Body, Capture Log)> Run(Exception thrown)
    {
        var log = new Capture(); var context = new DefaultHttpContext(); context.Response.Body = new MemoryStream();
        context.Request.Method = "PUT"; context.Request.Path = "/api/ppc/test";
        await new ExceptionMiddleware(_ => throw thrown, log, new Env()).InvokeAsync(context);
        context.Response.Body.Position = 0;
        return (context.Response.StatusCode, await new StreamReader(context.Response.Body).ReadToEndAsync(), log);
    }

    [Theory]
    [InlineData(typeof(ArgumentException), 400)]
    [InlineData(typeof(KeyNotFoundException), 404)]
    public async Task A_validation_or_not_found_answer_keeps_its_status_and_message_and_logs_one_quiet_line(Type type, int status)
    {
        var (code, body, log) = await Run((Exception)Activator.CreateInstance(type, "Batch quantity must be more than zero.")!);
        Assert.Equal(status, code);
        Assert.Contains("Batch quantity must be more than zero.", body);
        var entry = Assert.Single(log.Entries);
        Assert.Equal(LogLevel.Information, entry.Level);
        Assert.Null(entry.Error);                              // no exception object, so no stack trace in the log
        Assert.DoesNotContain("   at ", body);                 // and none in the response, even in Development
        Assert.DoesNotContain("ArgumentException", body);
    }

    [Fact]
    public async Task A_refused_request_stays_a_warning_because_it_is_a_security_event()
    {
        var (code, _, log) = await Run(new UnauthorizedAccessException("Not signed in."));
        Assert.Equal(401, code);
        var entry = Assert.Single(log.Entries);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Null(entry.Error);
    }

    [Fact]
    public async Task A_genuine_fault_is_still_an_error_with_its_exception_and_a_generic_message()
    {
        var (code, body, log) = await Run(new InvalidOperationException("Disk exploded"));
        Assert.Equal(500, code);
        Assert.Contains("An unexpected error occurred", body);   // the message to the user is generic
        var entry = Assert.Single(log.Entries);
        Assert.Equal(LogLevel.Error, entry.Level);
        Assert.IsType<InvalidOperationException>(entry.Error);
    }

    [Theory]
    [InlineData(typeof(ArgumentException), 400, LogEventLevel.Information)]
    [InlineData(typeof(KeyNotFoundException), 404, LogEventLevel.Information)]
    [InlineData(typeof(InvalidOperationException), 500, LogEventLevel.Error)]
    [InlineData(null, 200, LogEventLevel.Information)]
    [InlineData(null, 409, LogEventLevel.Information)]
    [InlineData(null, 503, LogEventLevel.Error)]
    public void The_request_line_is_an_error_only_for_a_real_fault_or_a_5xx(Type? type, int status, LogEventLevel expected)
    {
        var context = new DefaultHttpContext(); context.Response.StatusCode = status;
        Assert.Equal(expected, ExceptionMiddleware.RequestLogLevel(context, 1, type is null ? null : (Exception)Activator.CreateInstance(type)!));
    }
}
