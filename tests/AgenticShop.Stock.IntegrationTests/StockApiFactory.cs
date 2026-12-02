using AgenticShop.Stock.Messaging;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace AgenticShop.Stock.IntegrationTests;

/// <summary>
/// Boots the real Stock API in-process, overriding only the environment and the connection
/// string so it points at the throwaway Testcontainers database.
/// </summary>
/// <remarks>
/// The environment is declared rather than inherited from WebApplicationFactory's implicit
/// "Development" default, because the tests depend on that value: Program.cs runs
/// <c>MigrateAsync()</c> only when <c>IsDevelopment()</c>, and without it the schema would not
/// exist. TestHostIsolationTests fails loudly if the connection-string override stops applying.
/// </remarks>
internal sealed class StockApiFactory(
    string connectionString,
    Action<IServiceCollection>? configureServices = null,
    string brokerUrl = StockApiFactory.BrokerUrl) : WebApplicationFactory<Program>
{
    /// <summary>The environment the suite requires; see remarks.</summary>
    internal const string TestEnvironmentName = "Development";

    /// <summary>
    /// Unresolvable on purpose. <c>Program.cs</c> validates <c>RabbitMq:Url</c> at startup, so the key
    /// has to be present and well-formed even for a fixture that runs no messaging loop; this value
    /// satisfies that check without being able to reach anything.
    /// </summary>
    /// <remarks>
    /// It is a backstop, not the mechanism. The two messaging hosted services are removed below, so the
    /// API collection never connects at all. Were one ever left running — or were this default changed to
    /// a reachable broker — it would fail loudly here rather than quietly reaching a broker on the
    /// developer's machine, which is the failure the harness isolation rules exist to prevent.
    /// </remarks>
    internal const string BrokerUrl = "amqp://guest:guest@rabbitmq.invalid:5672/";

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment(TestEnvironmentName);

        builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["ConnectionStrings:Stock"] = connectionString,
                ["RabbitMq:Url"] = brokerUrl
            }));

        // ConfigureTestServices, not ConfigureServices: this runs after Program.cs has registered
        // everything, which is what makes the removal below possible at all.
        builder.ConfigureTestServices(services =>
        {
            // Program.cs registers both messaging loops, and the API collection must run neither. A
            // background consumer mutating stock_items while these tests assert on counters is a race,
            // and a publisher draining outbox rows behind their back is the same problem in the other
            // direction. Until this was explicit, the isolation depended on the broker being
            // unreachable — which holds by accident, logs a warning per loop every five seconds, and
            // would silently stop holding the moment anyone gave this fixture a real broker.
            //
            // The replay loop is removed for a sharper reason: it *drains the dead-letter queue*, which
            // is exactly what the dead-letter tests assert on. Left running it would turn every count
            // assertion into a race with a background worker.
            //
            // Removed BEFORE the caller's callback, so a fixture that wants these loops adds them back
            // deliberately and gets exactly one of each. OutboxPublisherSafetyTests depends on that
            // ordering: it re-adds the publisher and then asserts it is present.
            foreach (var descriptor in services
                         .Where(d => d.ServiceType == typeof(IHostedService)
                                     && (d.ImplementationType == typeof(OrderPlacedConsumer)
                                         || d.ImplementationType == typeof(OutboxPublisher)
                                         || d.ImplementationType == typeof(DeadLetterReplay)))
                         .ToList())
            {
                services.Remove(descriptor);
            }

            configureServices?.Invoke(services);
        });
    }
}
