using AgenticShop.Ordering.Messaging;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace AgenticShop.Ordering.IntegrationTests;

/// <summary>
/// Boots the real Ordering API in-process, overriding the environment, the connection string and
/// the downstream client.
/// </summary>
/// <remarks>
/// <para>
/// The environment is declared rather than inherited from WebApplicationFactory's implicit
/// "Development" default, because the tests depend on that value: Program.cs runs
/// <c>MigrateAsync()</c> only when <c>IsDevelopment()</c>, and without it the schema would not
/// exist.
/// </para>
/// <para>
/// The downstream base address points at <c>.invalid</c>, a TLD RFC 2606 reserves so it can never
/// resolve. The real client is replaced, so nothing should ever dial it; if a replacement ever
/// stops applying, a test fails on an unresolvable host instead of quietly writing to a Catalog
/// running on this machine. Program.cs validates the URL at startup, so it has to be present and
/// absolute even though it is never used.
/// </para>
/// </remarks>
internal sealed class OrderingApiFactory(
    string connectionString,
    Action<IServiceCollection>? configureServices = null,
    string catalogBaseUrl = OrderingApiFactory.CatalogBaseUrl,
    string brokerUrl = OrderingApiFactory.BrokerUrl) : WebApplicationFactory<Program>
{
    /// <summary>The environment the suite requires; see remarks.</summary>
    internal const string TestEnvironmentName = "Development";

    internal const string CatalogBaseUrl = "http://catalog.invalid";

    /// <summary>
    /// Unresolvable for the same reason the base address is, and it has to be present at all
    /// because Program.cs validates the broker URL at startup. Nothing in the suite should reach a
    /// real broker by accident; the one test that wants a real one — the outbox publisher — supplies
    /// its own and starts a container for it.
    /// </summary>
    /// <remarks>
    /// A backstop, not the mechanism. The four messaging hosted services are removed below, so the API
    /// collection never connects at all. Were one ever left running — or were this default changed to a
    /// reachable broker — it would fail loudly here rather than quietly reaching a broker on the
    /// developer's machine.
    /// </remarks>
    internal const string BrokerUrl = "amqp://guest:guest@rabbitmq.invalid:5672/";

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment(TestEnvironmentName);

        // Both keys are always set, so an in-memory override beats appsettings.Development.json
        // rather than merely failing to replace it — which is what lets a test supply an empty or
        // relative value and prove the startup validation actually rejects it.
        builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["ConnectionStrings:Ordering"] = connectionString,
                ["Services:Catalog:BaseUrl"] = catalogBaseUrl,
                ["RabbitMq:Url"] = brokerUrl
            }));

        // ConfigureTestServices, not ConfigureServices: this runs after Program.cs has registered
        // everything, so removing and re-adding actually replaces the typed clients instead of leaving
        // two competing registrations behind — and is what makes the removal below possible at all.
        builder.ConfigureTestServices(services =>
        {
            // Program.cs registers all four messaging loops, and the API collection must run none of
            // them. A publisher draining outbox rows behind these tests' back changes what they assert
            // on, a consumer settling orders mid-test is the same problem in the other direction, a
            // replay worker republishing dead letters would move outcomes nothing here expects to move,
            // and a timeout worker re-offering stranded orders would write rows these tests never placed.
            // Until this was explicit the isolation depended on the broker being unreachable — which
            // holds by accident, logs a warning per loop every five seconds, and would silently stop
            // holding the moment anyone gave this fixture a real broker. Same fix as StockApiFactory.
            //
            // Removed BEFORE the caller's callback, so a fixture that wants these loops adds them back
            // deliberately and gets exactly one of each. OrderingMessagingFixture depends on that: it
            // re-adds the publisher and the consumer, and OutboxPublisherTests needs the publisher
            // running. The replay worker is not re-added there — the replay suite builds its own host.
            // Neither is the timeout worker; OrderTimeoutWorkerTests builds its own for the same reason.
            foreach (var descriptor in services
                         .Where(d => d.ServiceType == typeof(IHostedService)
                                     && (d.ImplementationType == typeof(OutboxPublisher)
                                         || d.ImplementationType == typeof(StockOutcomeConsumer)
                                         || d.ImplementationType == typeof(DeadLetterReplay)
                                         || d.ImplementationType == typeof(OrderTimeoutWorker)))
                         .ToList())
            {
                services.Remove(descriptor);
            }

            configureServices?.Invoke(services);
        });
    }
}
