using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using System.Net;

namespace AgenticShop.Gateway.IntegrationTests;

/// <summary>
/// The real gateway host, with the three cluster destinations pointed at whatever addresses the
/// caller supplies — normally the stubs, in one test a closed port to prove the 502.
/// </summary>
/// <remarks>
/// The environment is declared explicitly rather than inherited (§7): <c>Testing</c>, never
/// <c>Development</c>, because Development would load the localhost destinations this factory is
/// overriding anyway and turn on the console span exporter, whose dump buries assertion output.
/// </remarks>
internal sealed class GatewayApiFactory(IReadOnlyDictionary<string, string> destinations)
    : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");

        // The in-memory test server has no socket, so Connection.RemoteIpAddress is null and YARP's
        // X-Forwarded-For transform would have nothing to append — the header would be absent for a
        // reason that cannot occur in production, where every connection has a remote address.
        // Supplied through a StartupFilter, which PREPENDS to the app's pipeline: the obvious
        // builder.Configure(...) was measured to REPLACE the minimal-hosting pipeline entirely —
        // every endpoint, /health included, answered 404.
        builder.ConfigureServices(services =>
            services.AddTransient<IStartupFilter, LoopbackAddressFilter>());

        foreach (var (cluster, address) in destinations)
        {
            builder.UseSetting(
                $"ReverseProxy:Clusters:{cluster}:Destinations:main:Address", address);
        }
    }

    private sealed class LoopbackAddressFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, nxt) =>
            {
                context.Connection.RemoteIpAddress ??= IPAddress.Loopback;
                return nxt(context);
            });

            next(app);
        };
    }
}
