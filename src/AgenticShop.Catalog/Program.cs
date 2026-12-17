using AgenticShop.Catalog.Data;
using AgenticShop.Catalog.Endpoints;
using AgenticShop.Catalog.Errors;
using AgenticShop.Shared.Authentication;
using AgenticShop.Shared.Health;
using AgenticShop.Shared.Logging;
using AgenticShop.Shared.Middleware;
using AgenticShop.Shared.Tracing;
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
// collector running, and over OTLP whenever OTEL_EXPORTER_OTLP_ENDPOINT is set. Registering this is
// also what makes the correlation id a trace id: CorrelationIdMiddleware reads Activity.Current, and
// without an instrumentation source there is no activity to read.
builder.Services.AddServiceTracing(
    builder.Configuration,
    serviceName: "AgenticShop.Catalog",
    exportToConsole: builder.Environment.IsDevelopment());

// Resolved lazily, inside the options callback, so that configuration sources the host
// adds after Program.cs has run are visible — notably the override that
// WebApplicationFactory.ConfigureAppConfiguration applies in the integration tests.
// Capturing the value into a local here instead would freeze it before those overrides
// exist, and the tests would silently run against the developer's own database.
builder.Services.AddDbContext<CatalogDbContext>(options => options
    .UseNpgsql(RequireConnectionString(builder.Configuration))
    .UseSnakeCaseNamingConvention());

builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<CatalogExceptionHandler>();

// JWT bearer with a deny-by-default fallback policy; the traps it handles (no aud on Cognito
// access tokens, MapInboundClaims, cognito:groups) are specified once in Shared.
builder.Services.AddServiceAuthentication(builder.Configuration);

// Liveness: can this process serve requests? Answered by the one dependency it owns, its database —
// which is the gap this closes, since an empty AddHealthChecks() reported Healthy with PostgreSQL
// down. A leaf service has no downstream to be unready for, so it maps /health and not /health/ready;
// a second endpoint returning the same thing would be ceremony.
builder.Services
    .AddHealthChecks()
    .AddDbContextCheck<CatalogDbContext>(name: HealthEndpoint.DatabaseCheckName);

builder.Services.AddOpenApi();

var app = builder.Build();

// Fail at startup rather than on the first request. Without this a missing or mistyped
// ConnectionStrings__Catalog yields a service that boots cleanly, reports healthy, and
// then returns 500 on every request that touches the database. Deliberately called after
// Build() so it validates the same merged configuration the DbContext will resolve.
RequireConnectionString(app.Configuration);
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

// JSON, with per-check status and duration. Descriptions appear only in Development; the exception
// object is never written in any environment. Both rules and the evidence behind them are on
// HealthEndpoint. Anonymous: Kubernetes probes it, and Ordering's readiness check calls it.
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
        .GetRequiredService<CatalogDbContext>()
        .Database
        .MigrateAsync();
}

app.MapProductEndpoints();

app.Run();

static string RequireConnectionString(IConfiguration configuration)
{
    var connectionString = configuration.GetConnectionString("Catalog");

    if (string.IsNullOrWhiteSpace(connectionString))
    {
        throw new InvalidOperationException(
            "Connection string 'Catalog' is required. Set ConnectionStrings:Catalog in " +
            "configuration or ConnectionStrings__Catalog as an environment variable.");
    }

    return connectionString;
}

/// <summary>Anchor for WebApplicationFactory in the integration tests.</summary>
public partial class Program;
