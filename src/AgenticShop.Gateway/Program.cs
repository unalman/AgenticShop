using AgenticShop.Gateway;
using AgenticShop.Gateway.Errors;
using AgenticShop.Shared.Health;
using AgenticShop.Shared.Logging;
using AgenticShop.Shared.Middleware;
using AgenticShop.Shared.Tracing;
using Microsoft.AspNetCore.HttpOverrides;
using Serilog;
using System.Globalization;
using System.Threading.RateLimiting;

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

// The front door's rate limit: one fixed window per resolved client IP (the owner's Task 7
// decisions — per-IP partition, fixed window, one policy for every route). The section is
// required and validated; see RateLimitingOptions for why an empty trust list is a shape, not
// an oversight.
var rateLimiting = RateLimitingOptions.Load(builder.Configuration);

// X-Forwarded-For is the only forwarded header with a consumer — the limiter's partition key.
// Proto and Host stay disabled: enabling what nothing reads would misstate the intent. The
// framework defaults (which trust loopback) are CLEARED and replaced with exactly what the
// configuration names, so a spoofed XFF from outside those networks can neither mint a fresh
// bucket nor escape one. Behind nginx/ALB the socket peer is the proxy, and its appended XFF —
// not the raw peer — names the client.
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    // With no trusted network configured, X-Forwarded-For processing is switched OFF entirely
    // rather than left to the middleware's empty-list behaviour: an empty trust list was measured
    // to still honour the header, which would let any direct client pick its own partition. None
    // means the socket peer is the client — the compose and `dotnet watch` shapes, where there is
    // no proxy to name anyone. This is the spoof-proof-by-construction end of the spectrum; the
    // configured end is exercised by the rate-limiting tests.
    options.ForwardedHeaders = rateLimiting.KnownNetworks.Count > 0
        ? ForwardedHeaders.XForwardedFor
        : ForwardedHeaders.None;

    options.KnownProxies.Clear();

    // KnownIPNetworks, not the deprecated KnownNetworks: .NET 11 flags the old property with
    // ASPDEPR005 (System.Net.IPNetwork replacing the ASP.NET-specific type), and
    // TreatWarningsAsErrors turns the deprecation into a build failure — measured, not predicted.
    options.KnownIPNetworks.Clear();

    foreach (var network in rateLimiting.KnownNetworks)
    {
        options.KnownIPNetworks.Add(System.Net.IPNetwork.Parse(network));
    }
});

builder.Services.AddRateLimiter(options =>
{
    // 429, explicitly: the framework default is 503 (measured — the tests caught it), which would
    // read as a dependency failure (§4.7's bucket for "a downstream said no"). A rejected request
    // is the client's own doing, and 429 is the status that says "back off and retry".
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

    // Retry-After is not emitted by the middleware on its own (measured: absent) — the documented
    // pattern is this callback, reading the window's own remaining time off the rejected lease.
    options.OnRejected = async (context, cancellationToken) =>
    {
        if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
        {
            context.HttpContext.Response.Headers.RetryAfter =
                ((int)Math.Ceiling(retryAfter.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
        }

        await Task.CompletedTask;
    };

    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
        // Probes and the compose healthcheck must never be rejected: a 429 on /health would pull
        // the pod from Service endpoints under load — one client's burst becoming an outage (the
        // §8 rule). The exemption lives here rather than in the ingress because Kubernetes probes
        // the pod directly, whatever the ingress routes.
        context.Request.Path.StartsWithSegments(HealthEndpoint.Path)
            ? RateLimitPartition.GetNoLimiter("health")
            : RateLimitPartition.GetFixedWindowLimiter(
                // The limiter state is in-memory and per pod: at replicas: 1 that is one honest
                // bucket per client for the whole front door. A replica bump multiplies the
                // effective capacity; a distributed limiter needs a shared store, which §8
                // declines. The ?? arm is unreachable in practice — a null would otherwise become
                // an exception inside the limiter rather than a partition.
                context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = rateLimiting.PermitLimit,
                    Window = TimeSpan.FromSeconds(rateLimiting.WindowSeconds),
                }));
});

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

// The merged configuration — including the environment variables a deployment adds after
// Program.cs has read its files — is held to the same contract the registration was.
RateLimitingOptions.Load(app.Configuration);

// Forwarded headers first: this rewrites the identity every later component logs, partitions and
// forwards on. Then the services' pipeline order: correlation so every later line and failure
// carries the id, request logging, the exception handler, and the limiter — a 429 is a normal
// short-circuited response the access log records like any other status.
app.UseForwardedHeaders();
app.UseCorrelationId();
app.UseSerilogRequestLogging(options => options.GetLevel = ServiceLogging.RequestLogLevel);
app.UseExceptionHandler();
app.UseRateLimiter();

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
