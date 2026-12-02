using System.Text;
using System.Text.Json;
using AgenticShop.Ordering.Clients;
using AgenticShop.Ordering.Data;
using AgenticShop.Ordering.Domain;
using AgenticShop.Ordering.IntegrationTests.Fakes;
using AgenticShop.Ordering.Messaging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Testcontainers.PostgreSql;

// The package id is Testcontainers.RabbitMQ but the assembly and its namespace are
// Testcontainers.RabbitMq — a lower-case q. The PackageReference has to use the id and this using
// has to use the namespace, and the two disagreeing is not a typo to "fix" in either direction.
using Testcontainers.RabbitMq;

namespace AgenticShop.Ordering.IntegrationTests;

/// <summary>
/// PostgreSQL and RabbitMQ, one of each, for the two properties only a real broker can prove: that a
/// committed outbox row actually leaves the process, and that what arrives carries the identity and
/// trace context it was written with.
/// </summary>
/// <remarks>
/// <para>
/// A separate fixture rather than a second container on <see cref="OrderingApiFixture"/>, and the
/// reason is interference rather than tidiness. That fixture points the publisher at an unresolvable
/// host on purpose, so its 78 tests can assert on placement with nothing publishing behind their
/// back. Give it a real broker and <see cref="OrderingApiFixture.ResetAsync"/> starts deleting rows a
/// background loop is mid-flight on — a reset that races the publisher is not a reset.
/// </para>
/// <para>
/// Both containers are disposed in a <c>finally</c>, following the harness rule that a throw from the
/// factory must not leave a container running until Ryuk reaps it.
/// </para>
/// </remarks>
public sealed class OrderingMessagingFixture : IAsyncLifetime
{
    /// <summary>Its own database name, so a leaked connection cannot quietly reach the API suite's.</summary>
    public const string TestDatabaseName = "agenticshop_ordering_messaging_tests";

    private static readonly TimeSpan BrokerTimeout = TimeSpan.FromSeconds(30);

    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder(TestPostgreSql.Image)
        .WithDatabase(TestDatabaseName)
        .WithUsername("agenticshop")
        .WithPassword("agenticshop_test")
        .Build();

    private readonly RabbitMqContainer _rabbit = new RabbitMqBuilder(TestRabbitMq.Image).Build();

    private OrderingApiFactory? _factory;

    /// <summary>Stand-in for Catalog, reset per test.</summary>
    public FakeCatalogClient Catalog { get; } = new();

    public HttpClient Client { get; private set; } = null!;

    /// <summary>The broker the host publishes to and the test consumes from — the same one.</summary>
    public string BrokerUrl { get; private set; } = null!;

    public IServiceScope CreateScope() => _factory!.Services.CreateScope();

    public async Task InitializeAsync()
    {
        await _postgres.StartAsync();
        await _rabbit.StartAsync();

        BrokerUrl = _rabbit.GetConnectionString();

        _factory = new OrderingApiFactory(
            _postgres.GetConnectionString(),
            services =>
            {
                services.RemoveAll<ICatalogClient>();
                services.AddSingleton<ICatalogClient>(Catalog);

                // Both loops are load-bearing here. Program.cs registers them and OrderingApiFactory
                // removes them before this callback runs, so the API collection runs neither and this
                // fixture is what puts them back. The publisher matters as much as the consumer:
                // OutboxPublisherTests asserts a committed row actually reaches the broker, and nothing
                // would publish it if the publisher were absent.
                //
                // Exactly one of each, which matters: two consumers on one queue would race each other on
                // the order row and break the serial-dispatch property these tests rely on.
                // AddHostedService<T> uses TryAddEnumerable, so a repeated registration could not start a
                // second one anyway.
                services.AddHostedService<OutboxPublisher>();
                services.AddHostedService<StockOutcomeConsumer>();
            },
            brokerUrl: BrokerUrl);

        Client = _factory.CreateClient();

        await DeclareOutcomeTopologyAsync();
    }

    /// <summary>
    /// Declares Stock's exchange, Ordering's outcome queue and the two bindings, with exactly the
    /// parameters <see cref="StockOutcomeConsumer"/> uses.
    /// </summary>
    /// <remarks>
    /// Declared here as well as in the consumer for two reasons. It removes a startup race, so an
    /// outcome published before the consumer connects is queued rather than discarded. And it is a
    /// check: AMQP answers a redeclaration with different parameters as <c>PRECONDITION_FAILED</c> and
    /// closes the channel, so a consumer that drifted from durable, or from topic, fails here rather
    /// than passing silently.
    /// </remarks>
    private async Task DeclareOutcomeTopologyAsync()
    {
        var factory = new ConnectionFactory { Uri = new Uri(BrokerUrl) };

        await using var connection = await factory.CreateConnectionAsync();
        await using var channel = await connection.CreateChannelAsync();

        await channel.ExchangeDeclareAsync(
            exchange: StockEventTopology.StockExchange,
            type: ExchangeType.Topic,
            durable: true,
            autoDelete: false,
            arguments: null);

        // The dead-letter queue and the work queue's dead-letter arguments are written out literally here
        // rather than shared with the consumer. That duplication is the guard described above: if the
        // consumer's arguments drift, this redeclaration answers PRECONDITION_FAILED and the suite fails
        // instead of quietly dead-lettering nowhere.
        await channel.QueueDeclareAsync(
            queue: StockEventTopology.OutcomeDeadLetterQueue,
            durable: true,
            exclusive: false,
            autoDelete: false,
            arguments: null);

        await channel.QueueDeclareAsync(
            queue: StockEventTopology.OutcomeQueue,
            durable: true,
            exclusive: false,
            autoDelete: false,
            arguments: new Dictionary<string, object?>
            {
                ["x-dead-letter-exchange"] = "",
                ["x-dead-letter-routing-key"] = StockEventTopology.OutcomeDeadLetterQueue
            });

        foreach (var routingKey in new[]
                 {
                     StockEventTopology.CommittedRoutingKey,
                     StockEventTopology.ReservationRejectedRoutingKey
                 })
        {
            await channel.QueueBindAsync(
                queue: StockEventTopology.OutcomeQueue,
                exchange: StockEventTopology.StockExchange,
                routingKey: routingKey,
                arguments: null);
        }
    }

    /// <summary>
    /// Empties every table the host writes. The outbox is included, and it matters more here than in
    /// the API fixture: a row left behind would be republished into the queue the next test consumes
    /// from, and the failure would look like a duplicated message rather than a missed cleanup.
    /// </summary>
    public async Task ResetAsync()
    {
        using (var scope = CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrderingDbContext>();

            await db.IdempotencyKeys.ExecuteDeleteAsync();
            await db.InboxMessages.ExecuteDeleteAsync();
            await db.OutboxMessages.ExecuteDeleteAsync();
            await db.OrderLines.ExecuteDeleteAsync();
            await db.Orders.ExecuteDeleteAsync();
        }

        // The queues matter as much as the tables: an outcome left behind would be consumed by the
        // next test and read as its own, which looks like a duplicated message rather than a missed
        // cleanup. The dead-letter queue is purged for the same reason — a leftover poison delivery
        // would be counted by the next test's dead-letter assertions.
        var factory = new ConnectionFactory { Uri = new Uri(BrokerUrl) };

        await using var connection = await factory.CreateConnectionAsync();
        await using var channel = await connection.CreateChannelAsync();

        await channel.QueuePurgeAsync(StockEventTopology.OutcomeQueue);
        await channel.QueuePurgeAsync(StockEventTopology.OutcomeDeadLetterQueue);

        Catalog.Reset();
    }

    /// <summary>
    /// Writes a <c>Pending</c> order straight to the database, bypassing the endpoint.
    /// </summary>
    /// <remarks>
    /// Convenient rather than necessary, and it used to be the other way round: before the flip
    /// <c>POST /orders</c> settled an order before saving it, so the API could not produce a
    /// <c>Pending</c> row at all. It can now. Seeding directly is still what these tests want, because
    /// it isolates the consumer under test from the placement path — no Catalog fake to script and no
    /// <c>OrderPlaced</c> published into a broker this fixture has no Stock on the other end of. The
    /// order goes through <see cref="Order.Create"/>, so the domain's own guards still run and the row
    /// is shaped exactly as the endpoint would have written it.
    /// </remarks>
    public async Task<Order> SeedPendingOrderAsync(
        Guid productId,
        int quantity,
        decimal unitPrice = 10.00m)
    {
        var orderId = Guid.NewGuid();

        using var scope = CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OrderingDbContext>();

        var order = Order.Create(
            orderId,
            "USD",
            [OrderLine.Create(orderId, productId, "Seeded Widget", unitPrice, quantity)]);

        db.Orders.Add(order);
        await db.SaveChangesAsync();

        return order;
    }

    /// <summary>Publishes an outcome as Stock's outbox would, properties and header included.</summary>
    public Task PublishStockCommittedAsync(
        Guid messageId,
        Guid orderId,
        IReadOnlyList<StockCommittedLine> lines,
        string? traceParent = null)
        => PublishOutcomeAsync(
            StockEventTopology.CommittedRoutingKey,
            new StockCommitted(messageId, orderId, DateTimeOffset.UtcNow, lines),
            messageId,
            traceParent);

    public Task PublishStockReservationRejectedAsync(
        Guid messageId,
        Guid orderId,
        RejectionReason reason,
        Guid failedProductId,
        string? traceParent = null)
        => PublishOutcomeAsync(
            StockEventTopology.ReservationRejectedRoutingKey,
            new StockReservationRejected(
                messageId, orderId, reason, failedProductId, DateTimeOffset.UtcNow),
            messageId,
            traceParent);

    private async Task PublishOutcomeAsync<TOutcome>(
        string routingKey,
        TOutcome payload,
        Guid messageId,
        string? traceParent)
    {
        var factory = new ConnectionFactory { Uri = new Uri(BrokerUrl) };

        await using var connection = await factory.CreateConnectionAsync();
        await using var channel = await connection.CreateChannelAsync();

        var properties = new BasicProperties
        {
            MessageId = messageId.ToString(),
            ContentType = "application/json",
            DeliveryMode = DeliveryModes.Persistent
        };

        if (traceParent is not null)
        {
            properties.Headers = new Dictionary<string, object?>
            {
                ["traceparent"] = traceParent
            };
        }

        await channel.BasicPublishAsync(
            exchange: StockEventTopology.StockExchange,
            routingKey: routingKey,
            mandatory: true,
            basicProperties: properties,
            body: Encoding.UTF8.GetBytes(
                JsonSerializer.Serialize(payload, OrderPlaced.JsonOptions)));
    }

    /// <summary>
    /// Publishes an arbitrary body on an outcome routing key, with an optional AMQP <c>messageId</c>.
    /// </summary>
    /// <remarks>
    /// The escape hatch the typed publishers deliberately are not: a malformed outcome cannot be built
    /// from <see cref="StockCommitted"/>, and passing <c>null</c> for the message id reproduces the one
    /// failure the consumer cannot deduplicate. The routing key is a parameter so a test can also publish
    /// on a key this queue is not bound to — which the broker routes nowhere, so that case is asserted by
    /// absence rather than by a dead-letter entry.
    /// </remarks>
    public async Task PublishRawOutcomeAsync(string routingKey, string body, string? messageId)
    {
        var factory = new ConnectionFactory { Uri = new Uri(BrokerUrl) };

        await using var connection = await factory.CreateConnectionAsync();
        await using var channel = await connection.CreateChannelAsync();

        var properties = new BasicProperties
        {
            MessageId = messageId,
            ContentType = "application/json",
            DeliveryMode = DeliveryModes.Persistent
        };

        await channel.BasicPublishAsync(
            exchange: StockEventTopology.StockExchange,
            routingKey: routingKey,
            mandatory: false,
            basicProperties: properties,
            body: Encoding.UTF8.GetBytes(body));
    }

    /// <summary>
    /// Waits for one dead-lettered delivery and returns its body, AMQP message id and routing key.
    /// </summary>
    /// <remarks>
    /// A timeout here is a failure, not an absence: the caller has published something it expects to be
    /// dead-lettered, so "nothing arrived" means the delivery was discarded or is still being processed.
    /// Use <see cref="DeadLetterCountAsync"/> to assert that nothing was dead-lettered.
    /// </remarks>
    public async Task<(string Body, string? MessageId, string RoutingKey, IReadOnlyList<string> OriginalRoutingKeys)>
        ConsumeDeadLetterAsync()
    {
        var delivered = new TaskCompletionSource<(string, string?, string, IReadOnlyList<string>)>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        var factory = new ConnectionFactory { Uri = new Uri(BrokerUrl) };

        await using var connection = await factory.CreateConnectionAsync();
        await using var channel = await connection.CreateChannelAsync();

        var consumer = new AsyncEventingBasicConsumer(channel);

        consumer.ReceivedAsync += (_, args) =>
        {
            // The body memory belongs to the library and is only valid inside the callback.
            delivered.TrySetResult((
                Encoding.UTF8.GetString(args.Body.ToArray()),
                args.BasicProperties.MessageId,
                args.RoutingKey,
                OriginalRoutingKeys(args)));

            return Task.CompletedTask;
        };

        await channel.BasicConsumeAsync(
            queue: StockEventTopology.OutcomeDeadLetterQueue,
            autoAck: true,
            consumer: consumer);

        using var cts = new CancellationTokenSource(BrokerTimeout);
        await using var registration = cts.Token.Register(() => delivered.TrySetCanceled(cts.Token));

        return await delivered.Task.WaitAsync(cts.Token);
    }

    /// <summary>
    /// The routing keys the delivery had <i>before</i> it was dead-lettered, read from the broker's own
    /// <c>x-death</c> header.
    /// </summary>
    /// <remarks>
    /// The work queue sets an explicit <c>x-dead-letter-routing-key</c>, so the delivery arrives on the DLQ
    /// named after the queue and its own routing key is the DLQ's. That does not lose the original: the
    /// broker records it in <c>x-death</c>, alongside the exchange, the queue and the reason. This is what
    /// makes a dead-lettered outcome classifiable as a commit or a rejection without guessing from the
    /// payload's shape — the event type is recoverable, it is simply in a header rather than on the
    /// delivery. Returns empty if the header is absent, so a caller can assert on it rather than trust it.
    /// </remarks>
    private static IReadOnlyList<string> OriginalRoutingKeys(BasicDeliverEventArgs args)
    {
        var headers = args.BasicProperties.Headers;

        if (headers is null
            || !headers.TryGetValue("x-death", out var deaths)
            || deaths is not IEnumerable<object?> entries)
        {
            return [];
        }

        foreach (var entry in entries)
        {
            if (entry is not IDictionary<string, object?> table
                || !table.TryGetValue("routing-keys", out var keys)
                || keys is not IEnumerable<object?> keyList)
            {
                continue;
            }

            return keyList
                .Select(key => key is byte[] bytes ? Encoding.UTF8.GetString(bytes) : key?.ToString() ?? "")
                .ToArray();
        }

        return [];
    }

    /// <summary>
    /// How many deliveries are sitting in the dead-letter queue, without consuming any.
    /// </summary>
    /// <remarks>
    /// Non-destructive, so a count assertion and a later body assertion can both run. A passive declare is
    /// also an existence check: if the consumer never declared the dead-letter queue this throws instead
    /// of returning zero, so a test cannot pass vacuously on a missing queue.
    /// </remarks>
    public async Task<uint> DeadLetterCountAsync()
    {
        var factory = new ConnectionFactory { Uri = new Uri(BrokerUrl) };

        await using var connection = await factory.CreateConnectionAsync();
        await using var channel = await connection.CreateChannelAsync();

        var declared = await channel.QueueDeclarePassiveAsync(StockEventTopology.OutcomeDeadLetterQueue);

        return declared.MessageCount;
    }

    public async Task<Order?> ReadOrderAsync(Guid orderId)
    {
        using var scope = CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OrderingDbContext>();

        return await db.Orders
            .AsNoTracking()
            .Include(order => order.Lines)
            .FirstOrDefaultAsync(order => order.Id == orderId);
    }

    public async Task<List<InboxMessage>> ReadInboxAsync()
    {
        using var scope = CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OrderingDbContext>();

        return await db.InboxMessages.AsNoTracking().ToListAsync();
    }

    public async Task DisposeAsync()
    {
        try
        {
            Client.Dispose();

            if (_factory is not null)
            {
                await _factory.DisposeAsync();
            }
        }
        finally
        {
            await _rabbit.DisposeAsync();
            await _postgres.DisposeAsync();
        }
    }
}
