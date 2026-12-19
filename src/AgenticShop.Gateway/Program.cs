using AgenticShop.Gateway.Errors;
using AgenticShop.Shared.Health;
using AgenticShop.Shared.Logging;
using AgenticShop.Shared.Middleware;
using AgenticShop.Shared.Tracing;
using Serilog;

var builder = WebApplication.CreateBuilder(args);

// Levels come from appsettings.json; ambient enrichment, the console format and the access-log
// severity policy are shared (ServiceLogging), exactly as in the three services.
builder.Host.UseSerilog((context, configuration) => configuration
    .AddServiceLogging(context.Configuration)
    .WriteToServiceConsole(context.HostingEnvironment));

// instrumentHttpClient: true — the gateway is the second host with an outbound hop (after Ordering),
// and this is what carries traceparent onto the forwarded request: the W3C propagation §4.8 expects
// is done by the HttpClient instrumentation, not by the bare runtime. The forwarding call YARP makes
// goes through the same System.Net.Http diagnostics the instrumentation listens to, which
// GatewayProxyTests asserts rather than assumes.
builder.Services.AddServiceTracing(
    builder.Configuration,
    serviceName: "AgenticShop.Gateway",
    exportToConsole: builder.Environment.IsDevelopment(),
    instrumentHttpClient: true);

builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<GatewayExceptionHandler>();

// Deliberately absent: AddServiceAuthentication, UseAuthentication, UseAuthorization and the
// RequireAuthSettings startup check. Authentication is pass-through (the owner's Task 6 decision):
// the Authorization header forwards verbatim and the three services keep validating it, so every
// route into a service — the NodePort side door, a port-forward, an east-west call — meets the same
// deny-by-default policy whether or not it passed through here. A 401 from this process would mean
// the gateway had become the authentication point the decision says it must not be; the
// integration tests hold that line.
builder.Services
    .AddReverseProxy()
    .LoadFromConfig(builder.Configuration.GetSection("ReverseProxy"));

// No dependency checks, and this is load-bearing rather than an omission: the gateway owns no
// database and must not probe the services it routes to, or one downstream outage would mark the
// front door unready and turn a partial failure into a total one (the §8 health-check rule). An
// empty report is honest: "this process can serve requests" is exactly what it claims.
builder.Services.AddHealthChecks();

var app = builder.Build();

// The same pipeline order as the services: correlation first so every later component's lines and
// failures carry the id, then request logging, then the exception handler.
app.UseCorrelationId();
app.UseSerilogRequestLogging(options => options.GetLevel = ServiceLogging.RequestLogLevel);
app.UseExceptionHandler();

// Anonymous because Kubernetes probes it and the ingress deliberately does not route it: /health is
// cluster-internal on both legs (path rules start at /api/v1).
app.MapHealthChecks(HealthEndpoint.Path, HealthEndpoint.Liveness(app.Environment.IsDevelopment()))
    .AllowAnonymous();

// One front door for north-south traffic. East-west traffic does not pass through here: Ordering
// still calls http://catalog:8080 directly, and nothing in this process is on that path.
app.MapReverseProxy();

app.Run();

/// <summary>Anchor for WebApplicationFactory in the integration tests.</summary>
public partial class Program;
