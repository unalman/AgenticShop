using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace AgenticShop.Gateway.IntegrationTests;

/// <summary>
/// A stand-in for one service: a real Kestrel minimal API on a loopback ephemeral port that echoes
/// what arrived. The gateway's contract with the outside world is entirely about what it forwards —
/// path, method, and the headers that carry identity and trace — so the stub's whole job is to
/// report those back faithfully.
/// </summary>
/// <remarks>
/// A path ending in <c>/boom</c> answers 500 with a plain-text body, which is what lets the tests
/// assert that a downstream failure passes through the gateway byte-for-byte instead of being
/// reclassified. No logging providers: the stub's lines would be noise in test output.
/// </remarks>
internal sealed class StubDownstream(string name)
{
    private WebApplication? _app;

    /// <summary>Absolute address with a trailing slash, valid as a YARP destination.</summary>
    public string BaseUrl { get; private set; } = string.Empty;

    public async Task StartAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");

        var app = builder.Build();

        app.Map("/{**path}", async (HttpContext context) =>
        {
            var path = context.Request.Path.Value ?? "/";

            if (path.EndsWith("/boom", StringComparison.Ordinal))
            {
                context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                await context.Response.WriteAsync($"{name} said boom");
                return;
            }

            context.Response.ContentType = "application/json";
            await context.Response.WriteAsJsonAsync(new
            {
                destination = name,
                method = context.Request.Method,
                path,
                query = context.Request.QueryString.Value,
                headers = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
                {
                    ["authorization"] = context.Request.Headers["Authorization"].ToString(),
                    ["traceparent"] = context.Request.Headers["traceparent"].ToString(),
                    ["x-forwarded-for"] = context.Request.Headers["X-Forwarded-For"].ToString(),
                    ["x-forwarded-proto"] = context.Request.Headers["X-Forwarded-Proto"].ToString(),
                    ["x-forwarded-host"] = context.Request.Headers["X-Forwarded-Host"].ToString(),
                },
            });
        });

        await app.StartAsync();

        _app = app;
        BaseUrl = app.Urls.First().TrimEnd('/') + "/";
    }

    public async Task StopAsync()
    {
        if (_app is not null)
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }
}
