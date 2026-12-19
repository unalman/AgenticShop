using AgenticShop.Shared.Logging;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Serilog;
using Serilog.Context;
using Serilog.Core;
using Serilog.Events;

namespace AgenticShop.Gateway.UnitTests;

/// <summary>
/// That <b>this process's</b> shipped <c>appsettings.json</c> produces the logging behaviour the
/// shared design depends on. The shared policy is specified once, in
/// <c>AgenticShop.Shared.UnitTests</c>; what is asserted here is the configuration file, which is
/// per host and can be wrong on its own.
/// </summary>
/// <remarks>
/// The gateway's file is deliberately smaller than the services': it has no DbContext, so the two
/// EF Core categories the services silence at <c>Fatal</c> cannot log in this process, and it has
/// no health checks to fail, so the polled-health category has nothing to silence either. What must
/// hold is the default level and the one override every host shares.
/// </remarks>
public class LoggingConfigurationTests
{
    [Fact]
    public void TheDefaultLevelAdmitsOrdinaryInformation()
    {
        // The access log writes one Information line per request, and the handler writes Warnings
        // and Errors; a default above Information would drop the access log entirely.
        Run("AgenticShop.Gateway", logger => logger.Information("forwarded a request"))
            .Events.Should().ContainSingle()
            .Which.Level.Should().Be(LogEventLevel.Information);
    }

    [Fact]
    public void TheFrameworkCategoryIsHeldAtWarningButStillAdmitsFailures()
    {
        // Same override as the three services: the framework's Information chatter (hosting
        // lifetime lines, per-request diagnostics) is noise next to the access log, but a genuine
        // framework Error must still surface.
        Run("Microsoft.AspNetCore.Hosting", logger => logger.Information("Request starting."))
            .Events.Should().BeEmpty();

        Run("Microsoft.AspNetCore.Diagnostics", logger => logger.Error("An unhandled failure."))
            .Events.Should().ContainSingle()
            .Which.Level.Should().Be(LogEventLevel.Error);
    }

    [Fact]
    public void TheForwardersPerRequestChatterIsSilencedButItsWarningsSurvive()
    {
        // YARP writes "Proxying to ..." and "Received HTTP response ..." at Information for every
        // request — measured, not predicted — duplicating the access-log line. Warning keeps the
        // forwarder's own ForwardingError entry (unreachable downstream, timeout) visible.
        Run("Yarp.ReverseProxy.Forwarder.HttpForwarder", logger => logger.Information("Proxying to {Url}.", "http://catalog:8080/"))
            .Events.Should().BeEmpty();

        Run("Yarp.ReverseProxy.Forwarder.HttpForwarder", logger => logger.Warning("An error was encountered before receiving a response."))
            .Events.Should().ContainSingle()
            .Which.Level.Should().Be(LogEventLevel.Warning);
    }

    // --- Helpers ------------------------------------------------------------------------

    private static CollectingSink Run(string sourceContext, Action<ILogger> log)
    {
        var sink = new CollectingSink();

        var configuration = new ConfigurationBuilder()
            .AddJsonFile("appsettings.json", optional: false, reloadOnChange: false)
            .Build();

        log(new LoggerConfiguration()
            .AddServiceLogging(configuration)
            .WriteTo.Sink(sink)
            .CreateLogger()
            .ForContext(Constants.SourceContextPropertyName, sourceContext));

        return sink;
    }

    private sealed class CollectingSink : ILogEventSink
    {
        public List<LogEvent> Events { get; } = [];

        public void Emit(LogEvent logEvent) => Events.Add(logEvent);
    }
}
