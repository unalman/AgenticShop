using System.Text.Json;
using AgenticShop.Shared.Logging;
using AgenticShop.Shared.Middleware;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Serilog;
using Serilog.Context;
using Serilog.Core;
using Serilog.Events;

namespace AgenticShop.Shared.UnitTests;

/// <summary>
/// The shared logging policy: what the access log is allowed to claim, that the correlation id
/// becomes ambient for everything written inside the middleware, and what each environment's
/// console output looks like.
/// </summary>
/// <remarks>
/// Each service's own level overrides are asserted in that service's unit tests, from its own
/// <c>appsettings.json</c>. What is here is specified once because it is shared once.
/// </remarks>
public class ServiceLoggingTests
{
    [Fact]
    public void AccessLoggingMakesNoSeverityClaim()
    {
        // The library default returns Error for a status above 499 or a non-null exception. That
        // would put a second Error beside the one the exception handler already writes — and the
        // handler is the component that classified the failure and chose the status, so its level is
        // the authoritative one. Verified against a real dependency failure in Ordering, where the
        // default produced three Error lines for a single classified 502.
        var context = new DefaultHttpContext();
        context.Response.StatusCode = StatusCodes.Status502BadGateway;

        var level = ServiceLogging.RequestLogLevel(
            context,
            elapsedMs: 12.5,
            new InvalidOperationException("downstream failed"));

        level.Should().Be(LogEventLevel.Information);
    }

    [Fact]
    public async Task TheMiddlewareMakesTheIdAmbientForLinesWrittenInsideIt()
    {
        // This is what makes "written to every log line for the request" true rather than
        // aspirational. EF Core's lines carry no correlation id of their own, and neither does the
        // request logger's completion event; both pick it up from the ambient context instead.
        //
        // The logger is built through AddServiceLogging rather than configured by hand, which also
        // makes this the only assertion keeping .Enrich.FromLogContext() honest. Delete that call and
        // the middleware still pushes, the property simply never reaches the event, and every other
        // test here still passes — because the one below builds its own enrichment. An empty
        // configuration is enough: there is no Serilog section to read, and the level defaults to
        // Information, which is what this logs at.
        var sink = new CollectingSink();

        var logger = new LoggerConfiguration()
            .AddServiceLogging(new ConfigurationBuilder().Build())
            .WriteTo.Sink(sink)
            .CreateLogger();

        var context = new DefaultHttpContext();

        // No inbound header is set on purpose. X-Correlation-Id is response-only now, so whatever the
        // middleware resolves is what must appear in the log — asserting a specific inbound value here
        // would be testing a contract that no longer exists. The resolution itself is covered by
        // CorrelationIdMiddlewareTests; the invariant this test owns is that the two agree.
        var middleware = new CorrelationIdMiddleware(_ =>
        {
            logger.Information("written from inside the pipeline");
            return Task.CompletedTask;
        });

        await middleware.InvokeAsync(context);

        var logEvent = sink.Events.Should().ContainSingle().Subject;

        logEvent.Properties.Should()
            .ContainKey(ServiceLogging.CorrelationIdProperty, "the push is what puts it there");

        logEvent.Properties[ServiceLogging.CorrelationIdProperty]
            .ToString()
            .Should()
            .Contain(context.GetCorrelationId(), "a log line must be joinable to its request");
    }

    [Fact]
    public async Task TheAmbientIdIsPoppedWhenTheRequestEnds()
    {
        // A push that is never popped leaks into unrelated work on the same async context, which
        // would attribute one request's log lines to another's id.
        var sink = new CollectingSink();

        var logger = new LoggerConfiguration()
            .MinimumLevel.Verbose()
            .Enrich.FromLogContext()
            .WriteTo.Sink(sink)
            .CreateLogger();

        var context = new DefaultHttpContext();

        await new CorrelationIdMiddleware(_ => Task.CompletedTask).InvokeAsync(context);

        logger.Information("written after the request completed");

        sink.Events.Should().ContainSingle()
            .Which.Properties.Should()
            .NotContainKey(ServiceLogging.CorrelationIdProperty);
    }

    [Fact]
    public void TheCorrelationPropertyMatchesTheHandlersPlaceholder()
    {
        // The shared handler hardcodes {CorrelationId} in its message templates. If this constant
        // drifts from it, handler lines and EF Core's lines would carry the same value under two
        // different property names.
        ServiceLogging.CorrelationIdProperty.Should().Be("CorrelationId");

        ServiceLogging.ConsoleOutputTemplate
            .Should()
            .Contain("{" + ServiceLogging.CorrelationIdProperty, "or the template would render it empty");
    }

    [Fact]
    public void ProductionWritesOneJsonObjectCarryingServiceLevelAndCorrelationId()
    {
        // A log aggregator queries fields, not prose: a metric filter on the level and a search on
        // one correlation id across services only work when the line is a JSON object. The
        // formatter names the level @l and omits it at Information; the shipping agent renames it
        // to level, because CloudWatch metric filters reject @ in a field name.
        const string correlationId = "0af7651916cd43dd8448eb211c80319c";

        var output = CaptureConsole("Production", environment =>
        {
            // Built through AddServiceLogging, as Program.cs does: its Enrich.FromLogContext is
            // what carries the pushed correlation id onto the line.
            using var logger = new LoggerConfiguration()
                .AddServiceLogging(new ConfigurationBuilder().Build())
                .WriteToServiceConsole(environment)
                .CreateLogger();

            using (LogContext.PushProperty(ServiceLogging.CorrelationIdProperty, correlationId))
            {
                logger.Error("the database refused the write");
            }
        });

        var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        lines.Should().ContainSingle("one event must be one physical line, or the aggregator splits it");

        using var document = JsonDocument.Parse(lines[0]);
        var root = document.RootElement;
        root.GetProperty("Service").GetString().Should().Be(TestHostEnvironment.Application);
        root.GetProperty("@l").GetString().Should().Be("Error");
        root.GetProperty("@m").GetString().Should().Be("the database refused the write");
        root.GetProperty(ServiceLogging.CorrelationIdProperty).GetString().Should().Be(correlationId);
    }

    [Fact]
    public void AnExceptionStaysInsideTheOneJsonLine()
    {
        // A stack trace spans many lines as text. Inside JSON it is one escaped string (@x), so a
        // failure stays a single queryable entry instead of dozens of orphaned lines.
        var output = CaptureConsole("Production", environment =>
        {
            using var logger = new LoggerConfiguration()
                .AddServiceLogging(new ConfigurationBuilder().Build())
                .WriteToServiceConsole(environment)
                .CreateLogger();

            logger.Error(
                new InvalidOperationException("the connection was lost", new IOException("socket closed")),
                "the write failed");
        });

        var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        lines.Should().ContainSingle("the stack trace belongs inside the JSON string, not on extra lines");

        using var document = JsonDocument.Parse(lines[0]);
        var exception = document.RootElement.GetProperty("@x").GetString();
        exception.Should().Contain("InvalidOperationException").And.Contain("socket closed");
    }

    [Fact]
    public void DevelopmentKeepsTheTextTemplate()
    {
        var output = CaptureConsole("Development", environment =>
        {
            using var logger = new LoggerConfiguration()
                .AddServiceLogging(new ConfigurationBuilder().Build())
                .WriteToServiceConsole(environment)
                .CreateLogger();

            logger.Information("still the readable template");
        });

        output.Should().Contain("still the readable template");
        output.Should().Contain("INF]", "the template renders the level as three letters in brackets");
        output.Should().NotStartWith("{", "Development output is for a developer, not an aggregator");
    }

    // The console sink captures Console.Out when the logger is built, so the redirect must be in
    // place before CreateLogger — hence the callback rather than a logger built out here.
    private static string CaptureConsole(string environmentName, Action<IHostEnvironment> log)
    {
        var environment = new TestHostEnvironment { EnvironmentName = environmentName };

        var original = Console.Out;
        var writer = new StringWriter();
        Console.SetOut(writer);
        try
        {
            log(environment);
        }
        finally
        {
            Console.SetOut(original);
        }

        return writer.ToString();
    }

    private sealed class TestHostEnvironment : IHostEnvironment
    {
        public const string Application = "AgenticShop.Catalog";

        public string EnvironmentName { get; set; } = string.Empty;
        public string ApplicationName { get; set; } = Application;
        public string ContentRootPath { get; set; } = string.Empty;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class CollectingSink : ILogEventSink
    {
        public List<LogEvent> Events { get; } = [];

        public void Emit(LogEvent logEvent) => Events.Add(logEvent);
    }
}
