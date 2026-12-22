using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using System.Net;

namespace AgenticShop.Gateway.IntegrationTests;

/// <summary>
/// The real gateway host, with the three cluster destinations pointed at whatever addresses the
/// caller supplies — normally the stubs, in one test a closed port to prove the 502 — and optional
/// extra configuration, which the rate-limiting tests use for small windows and trust lists.
/// </summary>
/// <remarks>
/// The environment is declared explicitly rather than inherited (§7): <c>Testing</c>, never
/// <c>Development</c>, because Development would load the localhost destinations this factory is
/// overriding anyway and turn on the console span exporter, whose dump buries assertion output.
/// </remarks>
internal sealed class GatewayApiFactory(
    IReadOnlyDictionary<string, string> destinations,
    IReadOnlyDictionary<string, string>? settings = null,
    IPAddress? peerAddress = null)
    : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");

        // The in-memory test server has no socket, so Connection.RemoteIpAddress is null and both
        // YARP's X-Forwarded-For transform and the rate limiter's partition key would see nothing.
        // The filter below supplies the peer address — loopback by default, but parameterised,
        // because ForwardedHeadersMiddleware trusts a LOOPBACK peer implicitly (measured: the
        // trust list is not consulted at all). Simulating "an untrusted client sent XFF" therefore
        // requires a peer that is not loopback; the spoofing test passes a TEST-NET address.
        // Supplied through a StartupFilter, which PREPENDS to the app's pipeline: the obvious
        // builder.Configure(...) was measured to REPLACE the minimal-hosting pipeline entirely —
        // every endpoint, /health included, answered 404.
        var peer = peerAddress ?? IPAddress.Loopback;
        builder.ConfigureServices(services =>
            services.AddTransient<IStartupFilter>(_ => new PeerAddressFilter(peer)));

        foreach (var (cluster, address) in destinations)
        {
            builder.UseSetting(
                $"ReverseProxy:Clusters:{cluster}:Destinations:main:Address", address);
        }

        foreach (var (key, value) in settings ?? new Dictionary<string, string>())
        {
            builder.UseSetting(key, value);
        }
    }

    private sealed class PeerAddressFilter(IPAddress peer) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, nxt) =>
            {
                context.Connection.RemoteIpAddress ??= peer;
                return nxt(context);
            });

            next(app);
        };
    }
}
