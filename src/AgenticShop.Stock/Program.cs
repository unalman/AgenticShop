using AgenticShop.Shared.Authentication;
using AgenticShop.Shared.Health;
using AgenticShop.Shared.Logging;
using AgenticShop.Shared.Middleware;
using AgenticShop.Shared.Tracing;
using AgenticShop.Stock.Data;
using AgenticShop.Stock.Endpoints;
using AgenticShop.Stock.Errors;
using AgenticShop.Stock.Messaging;
using Microsoft.EntityFrameworkCore;
using Scalar.AspNetCore;
using Serilog;

var builder = WebApplication.CreateBuilder(args);

// Levels and category overrides come from appsettings.json, where each one is justified; ambient
// enrichment, the console format and the access-log severity policy are in ServiceLogging.
builder.Host.UseSerilog((context, configuration) => configuration
    .AddServiceLogging(context.Configuration)
    .WriteToServiceConsole(context.HostingEnvironment));

// One span per inbound request, exported to the console here so the span tree is visible with no
// collector running, and over OTLP whenever OTEL_EXPORTER_OTLP_ENDPOINT is set. No HttpClient
// instrumentation: Stock still makes no outbound *HTTP* call, which is what LeafServiceBoundaryTests
// pins. It does now publish, over AMQP, and those spans are not exported — the consumer creates an
// Activity directly because its source is not registered with the tracer provider, and a
// Stock-specific source name does not belong in the shared tracing configuration. Recorded in
// docs/KNOWN-ISSUES.md.
builder.Services.AddServiceTracing(
    builder.Configuration,
    serviceName: "AgenticShop.Stock",
    exportToConsole: builder.Environment.IsDevelopment());

// Resolved lazily, inside the options callback, so that configuration sources the host
// adds after Program.cs has run are visible — notably the override that
// WebApplicationFactory.ConfigureAppConfiguration applies in the integration tests.
// Capturing the value into a local here instead would freeze it before those overrides
// exist, and the tests would silently run against the developer's own database.
builder.Services.AddDbContext<StockDbContext>(options => options
    .UseNpgsql(RequireConnectionString(builder.Configuration))
    .UseSnakeCaseNamingConvention());

builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<StockExceptionHandler>();

// JWT bearer with a deny-by-default fallback policy; every Stock endpoint is administrator-only.
// The Cognito traps are specified once in Shared.
builder.Services.AddServiceAuthentication(builder.Configuration);

// Both halves of the messaging path, registered together because neither works alone: the consumer
// writes outcome rows that only the publisher drains, and a publisher with nothing writing rows is
// idle. The consumer is the only way stock moves now — the synchronous reserve endpoint is gone, so
// there is no second path that could double-hold an order.
//
// Neither may let an exception escape ExecuteAsync. An unhandled exception in a hosted service stops
// the host, so a broker outage would take down an API that can still answer every read and still
// serve the HTTP endpoints it keeps.
builder.Services.AddHostedService<OrderPlacedConsumer>();
builder.Services.AddHostedService<OutboxPublisher>();

// Recovery for what the consumer could not process. Separate from the consumer's own bounded requeue:
// that one retries a transient conflict inside a delivery, this one replays a delivery that already
// exhausted it and was dead-lettered. Same rule as the other two — nothing may escape ExecuteAsync.
builder.Services.AddHostedService<DeadLetterReplay>();

// Liveness, answered by the one dependency this service owns. Same shape as Catalog, which carries
// the full reasoning; see docs/ARCHITECTURE.md §4.10.
builder.Services
    .AddHealthChecks()
    .AddDbContextCheck<StockDbContext>(name: HealthEndpoint.DatabaseCheckName);

builder.Services.AddOpenApi();

var app = builder.Build();

// Fail at startup rather than on the first request. Without this a missing or mistyped
// ConnectionStrings__Stock yields a service that boots cleanly, reports healthy, and then
// returns 500 on every request that touches the database. Deliberately called after Build()
// so it validates the same merged configuration the DbContext will resolve.
RequireConnectionString(app.Configuration);

// Same reasoning, for the broker: a missing or malformed URL would otherwise surface as a warning
// from two background loops every five seconds rather than as a startup failure naming the key that
// is wrong. This validates the configuration, not the connection — Stock must still start with the
// broker down, because unacknowledged deliveries are redelivered and unpublished rows wait.
OutboxPublisher.RequireBrokerUrl(app.Configuration);

// And for the replay bounds. A missing MaxAttempts would otherwise default to something that rotates
// every delivery and replays none — a loop that looks alive and recovers nothing.
DeadLetterReplay.RequireReplaySettings(app.Configuration);

ServiceAuthentication.RequireAuthSettings(
    app.Configuration, app.Environment, app.Services.GetRequiredService<ILoggerFactory>());

// Correlation id first so failures raised by later middleware still carry it. The middleware also
// makes the id ambient for every log line of the request, which is why it has to be out here.
app.UseCorrelationId();

// One structured line per completed request, at Information whatever the status: severity belongs to
// the exception handler alone. This is what makes a validation rejection visible, because the filter
// returns a result rather than throwing and so never reaches the handler.
app.UseSerilogRequestLogging(options => options.GetLevel = ServiceLogging.RequestLogLevel);

app.UseExceptionHandler();

// After correlation, request logging and the exception handler, before the endpoints: the
// framework otherwise inserts them first, and a rejected request would lose its correlation id.
app.UseAuthentication();
app.UseAuthorization();

app.MapHealthChecks(
    HealthEndpoint.Path,
    HealthEndpoint.Liveness(app.Environment.IsDevelopment()))
    .AllowAnonymous();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi().AllowAnonymous();
    app.MapScalarApiReference().AllowAnonymous();

    using var scope = app.Services.CreateScope();
    await scope.ServiceProvider
        .GetRequiredService<StockDbContext>()
        .Database
        .MigrateAsync();
}

app.MapStockEndpoints();

app.Run();

static string RequireConnectionString(IConfiguration configuration)
{
    var connectionString = configuration.GetConnectionString("Stock");

    if (string.IsNullOrWhiteSpace(connectionString))
    {
        throw new InvalidOperationException(
            "Connection string 'Stock' is required. Set ConnectionStrings:Stock in " +
            "configuration or ConnectionStrings__Stock as an environment variable.");
    }

    return connectionString;
}

/// <summary>Anchor for WebApplicationFactory in the integration tests.</summary>
public partial class Program;
