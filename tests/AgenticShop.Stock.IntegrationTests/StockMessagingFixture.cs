using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using AgenticShop.Stock.Data;
using AgenticShop.Stock.Domain;
using AgenticShop.Stock.Messaging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

// See the note on Ordering's messaging fixture: the package id is Testcontainers.RabbitMQ but the
// assembly and namespace are Testcontainers.RabbitMq.
using Testcontainers.PostgreSql;
using Testcontainers.RabbitMq;

using System.Net.Http.Headers;

namespace AgenticShop.Stock.IntegrationTests;

/// <summary>
/// PostgreSQL and RabbitMQ, one of each, running Stock with the consumer and publisher registered.
/// </summary>
/// <remarks>
/// <para>
/// <b>These two registrations are load-bearing.</b> <c>Program.cs</c> registers both loops and
/// <see cref="StockApiFactory"/> removes them before running this callback, so the API collection runs
/// neither and this fixture is what puts them back. The isolation is explicit rather than depending on
/// the broker being unreachable, which is what it rested on before.
/// </para>
/// <para>
/// Exactly one of each runs, and that matters: two consumers on one queue would race each other on
/// <c>stock_items</c> and break the serial-dispatch property the contention test relies on.
/// <c>AddHostedService&lt;T&gt;</c> uses <c>TryAddEnumerable</c>, so even a repeated registration could
/// not start a second one.
/// </para>
/// <para>
/// A separate fixture from <see cref="StockApiFixture"/> rather than extra containers on it, for the
/// reason Ordering's equivalent gives: the API fixture must not have a background loop mutating
/// <c>stock_items</c> while its tests assert on counters, and its <c>ResetDatabaseAsync</c> deleting
/// rows mid-flight would turn a clean reset into a race.
/// </para>
/// </remarks>
public sealed class StockMessagingFixture : IAsyncLifetime
{
    /// <summary>Its own database name, so a leaked connection cannot quietly reach the API suite's.</summary>
    public const string TestDatabaseName = "agenticshop_stock_messaging_tests";

    /// <summary>
    /// Bound to <c>stock.#</c>, so both outcome event types arrive on one queue and a test chooses what
    /// to expect rather than the fixture choosing for it.
    /// </summary>
    public const string OutcomeQueueName = "stock.integration-tests.outcomes";

    private static readonly TimeSpan BrokerTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The header <c>DeadLetterReplay</c> owns. Literal rather than <c>DeadLetterReplay.ReplayCountHeader</c>
    /// because that const is <c>internal</c> to the product assembly and this test assembly has no
    /// <c>InternalsVisibleTo</c>; a drift shows up as every replay test failing at once, not as silence.
    /// </summary>
    internal const string ReplayCountHeaderName = "x-replay-count";

    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder(TestPostgreSql.Image)
        .WithDatabase(TestDatabaseName)
        .WithUsername("agenticshop")
        .WithPassword("agenticshop_test")
        .Build();

    private readonly RabbitMqContainer _rabbit = new RabbitMqBuilder(TestRabbitMq.Image).Build();

    private StockApiFactory? _factory;

    public HttpClient Client { get; private set; } = null!;

    /// <summary>The broker the host consumes from and publishes to, and the one tests use.</summary>
    public string BrokerUrl { get; private set; } = null!;

    /// <summary>
    /// Exposed so a test can build a second host against the same database with different
    /// configuration — which is how the publisher's broker-outage behaviour is exercised without
    /// pointing the whole collection at an unreachable broker.
    /// </summary>
    public string ConnectionString { get; private set; } = null!;

    public IServiceScope CreateScope() => _factory!.Services.CreateScope();

    public async Task InitializeAsync()
    {
        await _postgres.StartAsync();
        await _rabbit.StartAsync();

        BrokerUrl = _rabbit.GetConnectionString();
        ConnectionString = _postgres.GetConnectionString();

        _factory = new StockApiFactory(
            ConnectionString,
            services =>
            {
                services.AddHostedService<OrderPlacedConsumer>();
                services.AddHostedService<OutboxPublisher>();
            },
            brokerUrl: BrokerUrl);

        // Creating the client starts the host, and with it both hosted services.
        Client = _factory.CreateClient();

        // Every Stock endpoint is administrator-only now; this client provisions stock over HTTP.
        Client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", TestTokens.Mint(admin: true));

        await DeclareTopologyAsync();
    }

    /// <summary>
    /// Declares the exchanges, Stock's work queue and the outcome queue, with exactly the parameters
    /// <see cref="OrderPlacedConsumer"/> uses.
    /// </summary>
    /// <remarks>
    /// Declared here as well as in the consumer for two reasons. It removes a startup race — a message
    /// published before the consumer connects is queued rather than discarded, because the binding
    /// already exists. And it is a check: AMQP answers a redeclaration with different parameters as
    /// <c>PRECONDITION_FAILED</c> and closes the channel, so a consumer that drifted from durable, or
    /// from topic, fails here rather than passing silently.
    /// </remarks>
    private async Task DeclareTopologyAsync() => await WithChannelAsync(async channel =>
    {
        foreach (var exchange in new[]
                 {
                     StockEventTopology.OrdersExchange,
                     StockEventTopology.StockExchange
                 })
        {
            await channel.ExchangeDeclareAsync(
                exchange: exchange,
                type: ExchangeType.Topic,
                durable: true,
                autoDelete: false,
                arguments: null);
        }

        // The dead-letter queue, and the work queue's dead-letter arguments, are written out literally
        // here rather than shared with the consumer. That duplication is the guard described above: if
        // the consumer's arguments drift, this redeclaration answers PRECONDITION_FAILED and the suite
        // fails instead of quietly dead-lettering nowhere.
        await channel.QueueDeclareAsync(
            queue: StockEventTopology.OrderPlacedDeadLetterQueue,
            durable: true,
            exclusive: false,
            autoDelete: false,
            arguments: null);

        await channel.QueueDeclareAsync(
            queue: StockEventTopology.OrderPlacedQueue,
            durable: true,
            exclusive: false,
            autoDelete: false,
            arguments: new Dictionary<string, object?>
            {
                ["x-dead-letter-exchange"] = "",
                ["x-dead-letter-routing-key"] = StockEventTopology.OrderPlacedDeadLetterQueue
            });

        await channel.QueueBindAsync(
            queue: StockEventTopology.OrderPlacedQueue,
            exchange: StockEventTopology.OrdersExchange,
            routingKey: StockEventTopology.OrderPlacedRoutingKey,
            arguments: null);

        await channel.QueueDeclareAsync(
            queue: OutcomeQueueName,
            durable: true,
            exclusive: false,
            autoDelete: false,
            arguments: null);

        await channel.QueueBindAsync(
            queue: OutcomeQueueName,
            exchange: StockEventTopology.StockExchange,
            routingKey: "stock.#",
            arguments: null);
    });

    /// <summary>
    /// Empties every table the host writes, and the three queues.
    /// </summary>
    /// <remarks>
    /// The queues matter as much as the tables: a leftover outcome event would be consumed by the next
    /// test and read as its own, which looks like a duplicated message rather than a missed cleanup. The
    /// dead-letter queue is purged for the same reason — a leftover poison delivery would be counted by
    /// the next test's conservation assertion.
    /// </remarks>
    public async Task ResetAsync()
    {
        using (var scope = CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<StockDbContext>();

            // Reservations first: the foreign key to stock_items is RESTRICT.
            await db.StockReservations.ExecuteDeleteAsync();
            await db.StockItems.ExecuteDeleteAsync();
            await db.InboxMessages.ExecuteDeleteAsync();
            await db.OutboxMessages.ExecuteDeleteAsync();
        }

        await WithChannelAsync(async channel =>
        {
            await channel.QueuePurgeAsync(StockEventTopology.OrderPlacedQueue);
            await channel.QueuePurgeAsync(OutcomeQueueName);
            await channel.QueuePurgeAsync(StockEventTopology.OrderPlacedDeadLetterQueue);
        });
    }

    /// <summary>
    /// Publishes an <see cref="OrderPlaced"/> as Ordering's outbox would, including the AMQP properties
    /// it sets. Deliberately not a shortcut around the real producer's shape: a consumer that only ever
    /// saw messages built by its own test would not notice a producer change.
    /// </summary>
    public async Task PublishOrderPlacedAsync(
        Guid messageId,
        Guid orderId,
        string orderNumber,
        IReadOnlyList<OrderPlacedLine> lines,
        string? traceParent = null)
    {
        var payload = new OrderPlaced(
            messageId,
            orderId,
            orderNumber,
            "USD",
            DateTimeOffset.UtcNow,
            lines);

        var body = JsonSerializer.Serialize(payload, StockMessageJson.Options);

        await WithChannelAsync(async channel =>
        {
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
                exchange: StockEventTopology.OrdersExchange,
                routingKey: StockEventTopology.OrderPlacedRoutingKey,
                mandatory: true,
                basicProperties: properties,
                body: Encoding.UTF8.GetBytes(body));
        });
    }

    /// <summary>
    /// Publishes an arbitrary body to the work queue, with an optional AMQP <c>messageId</c>.
    /// </summary>
    /// <remarks>
    /// The escape hatch the typed publisher deliberately is not: a malformed delivery cannot be built
    /// from <see cref="OrderPlaced"/>, and passing <c>null</c> for the message id reproduces the one
    /// failure the consumer cannot deduplicate. Everything else about the delivery matches the real
    /// producer, so the only difference is the defect under test.
    /// </remarks>
    public async Task PublishRawOrderPlacedAsync(string body, string? messageId)
    {
        await WithChannelAsync(async channel =>
        {
            var properties = new BasicProperties
            {
                MessageId = messageId,
                ContentType = "application/json",
                DeliveryMode = DeliveryModes.Persistent
            };

            await channel.BasicPublishAsync(
                exchange: StockEventTopology.OrdersExchange,
                routingKey: StockEventTopology.OrderPlacedRoutingKey,
                mandatory: true,
                basicProperties: properties,
                body: Encoding.UTF8.GetBytes(body));
        });
    }

    /// <summary>
    /// Waits for one dead-lettered delivery and returns its body and AMQP message id.
    /// </summary>
    /// <remarks>
    /// A timeout here is a failure, not an absence: the caller has published something it expects to be
    /// dead-lettered, so "nothing arrived" means the delivery was discarded or is still being processed.
    /// Use <see cref="DeadLetterCountAsync"/> to assert that nothing was dead-lettered.
    /// </remarks>
    public async Task<(string Body, string? MessageId)> ConsumeDeadLetterAsync()
    {
        var delivered = new TaskCompletionSource<(string, string?)>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        await WithChannelAsync(async channel =>
        {
            var consumer = new AsyncEventingBasicConsumer(channel);

            consumer.ReceivedAsync += (_, args) =>
            {
                // The body memory belongs to the library and is only valid inside the callback.
                delivered.TrySetResult((
                    Encoding.UTF8.GetString(args.Body.ToArray()),
                    args.BasicProperties.MessageId));

                return Task.CompletedTask;
            };

            await channel.BasicConsumeAsync(
                queue: StockEventTopology.OrderPlacedDeadLetterQueue,
                autoAck: true,
                consumer: consumer);

            using var cts = new CancellationTokenSource(BrokerTimeout);
            await using var registration = cts.Token.Register(() => delivered.TrySetCanceled(cts.Token));

            await delivered.Task.WaitAsync(cts.Token);
        });

        return await delivered.Task;
    }

    /// <summary>
    /// Places a delivery directly in the dead-letter queue with a <b>crafted</b> <c>x-death</c> header,
    /// as if the consumer had just nack'd it, so the replay worker can be tested without first driving
    /// a real failure through the work queue.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The crafted entry carries <c>count</c>, <c>reason</c>, <c>queue</c>, <c>time</c>, <c>exchange</c>
    /// and <c>routing-keys</c> — exactly the fields <c>DeadLetterReplay</c> reads. <c>time</c> is an
    /// <see cref="AmqpTimestamp"/>, not a <c>DateTime</c>: measured against a real broker, that is the
    /// shape the arriving header has, and a <c>DateTime</c> here would let the test pass against a parse
    /// the production code cannot perform.
    /// </para>
    /// <para>
    /// <b>A crafted <c>x-death</c> is only valid where no real dead-lettering follows.</b> Measured
    /// against a real broker: on dead-lettering it <i>replaces</i> an <c>x-death</c> entry whose
    /// <c>queue</c> does not match the queue being dead-lettered from, so anything asserted about these
    /// values after such a hop describes the broker's entry, not this one. Where a test does trigger a
    /// real dead-lettering, assert on <c>x-replay-count</c> (which the worker owns and which survives)
    /// and on the broker's own resulting <c>x-death</c>.
    /// </para>
    /// <para>
    /// <c>x-replay-count</c> is set only when supplied; absent means "never replayed", which is the state
    /// of a first real dead-lettering.
    /// </para>
    /// </remarks>
    public async Task InjectDeadLetterAsync(
        string body,
        string? messageId,
        string exchange,
        string routingKey,
        DateTimeOffset deathTime,
        long? replayCount = null)
    {
        await WithChannelAsync(async channel =>
        {
            var death = new Dictionary<string, object?>
            {
                ["count"] = 1L,
                ["reason"] = "rejected",
                ["queue"] = StockEventTopology.OrderPlacedDeadLetterQueue,
                ["time"] = new AmqpTimestamp(deathTime.ToUnixTimeSeconds()),
                ["exchange"] = exchange,
                ["routing-keys"] = new List<object?> { routingKey }
            };

            var headers = new Dictionary<string, object?>
            {
                ["x-death"] = new List<object?> { death }
            };

            if (replayCount is not null)
            {
                headers[ReplayCountHeaderName] = replayCount.Value;
            }

            var properties = new BasicProperties
            {
                MessageId = messageId,
                ContentType = "application/json",
                DeliveryMode = DeliveryModes.Persistent,
                Headers = headers
            };

            // The default exchange routes by queue name — the same mechanism that put a real
            // dead-lettered delivery here.
            await channel.BasicPublishAsync(
                exchange: "",
                routingKey: StockEventTopology.OrderPlacedDeadLetterQueue,
                mandatory: true,
                basicProperties: properties,
                body: Encoding.UTF8.GetBytes(body));
        });
    }

    /// <summary>
    /// Waits for one dead-lettered delivery and returns its body, AMQP message id and headers.
    /// </summary>
    /// <remarks>
    /// Same contract as <see cref="ConsumeDeadLetterAsync"/> plus the headers, which is what lets a test
    /// read <c>x-replay-count</c> and the broker's own <c>x-death</c> after a real dead-lettering. Left
    /// as a separate helper rather than changing the existing one, because three suites already call it.
    /// </remarks>
    public async Task<(string Body, string? MessageId, IDictionary<string, object?>? Headers)>
        ConsumeDeadLetterWithHeadersAsync()
    {
        var delivered = new TaskCompletionSource<(string, string?, IDictionary<string, object?>?)>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        await WithChannelAsync(async channel =>
        {
            var consumer = new AsyncEventingBasicConsumer(channel);

            consumer.ReceivedAsync += (_, args) =>
            {
                // The body memory belongs to the library and is only valid inside the callback.
                delivered.TrySetResult((
                    Encoding.UTF8.GetString(args.Body.ToArray()),
                    args.BasicProperties.MessageId,
                    args.BasicProperties.Headers));

                return Task.CompletedTask;
            };

            await channel.BasicConsumeAsync(
                queue: StockEventTopology.OrderPlacedDeadLetterQueue,
                autoAck: true,
                consumer: consumer);

            using var cts = new CancellationTokenSource(BrokerTimeout);
            await using var registration = cts.Token.Register(() => delivered.TrySetCanceled(cts.Token));

            await delivered.Task.WaitAsync(cts.Token);
        });

        return await delivered.Task;
    }

    /// <summary>
    /// How many deliveries are sitting in the dead-letter queue, without consuming any.
    /// </summary>
    /// <remarks>
    /// Non-destructive so a conservation assertion can count what is there and a later assertion can
    /// still read the bodies. The dead-letter queue has no consumer of its own, so the count is stable
    /// once the work queue has drained.
    /// <para>
    /// A passive declare is also an existence check: if the consumer never declared the dead-letter
    /// queue this throws instead of returning zero, so a test cannot pass vacuously on a missing queue.
    /// </para>
    /// </remarks>
    public async Task<uint> DeadLetterCountAsync()
    {
        uint count = 0;

        await WithChannelAsync(async channel =>
        {
            var declared = await channel.QueueDeclarePassiveAsync(StockEventTopology.OrderPlacedDeadLetterQueue);
            count = declared.MessageCount;
        });

        return count;
    }

    /// <summary>
    /// Waits for one outcome event and returns it with the routing key that carried it.
    /// </summary>
    public async Task<(string RoutingKey, string Body, string? MessageId, string? TraceParent)>
        ConsumeOutcomeAsync()
    {
        var delivered = new TaskCompletionSource<(string, string, string?, string?)>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        await WithChannelAsync(async channel =>
        {
            var consumer = new AsyncEventingBasicConsumer(channel);

            consumer.ReceivedAsync += (_, args) =>
            {
                // The body memory belongs to the library and is only valid inside the callback, so it
                // is copied before the task completes.
                var headers = args.BasicProperties.Headers;

                string? traceParent = null;

                if (headers is not null
                    && headers.TryGetValue("traceparent", out var value)
                    && value is not null)
                {
                    traceParent = value is byte[] bytes
                        ? Encoding.UTF8.GetString(bytes)
                        : value.ToString();
                }

                delivered.TrySetResult((
                    args.RoutingKey,
                    Encoding.UTF8.GetString(args.Body.ToArray()),
                    args.BasicProperties.MessageId,
                    traceParent));

                return Task.CompletedTask;
            };

            await channel.BasicConsumeAsync(queue: OutcomeQueueName, autoAck: true, consumer: consumer);

            using var cts = new CancellationTokenSource(BrokerTimeout);
            await using var registration = cts.Token.Register(() => delivered.TrySetCanceled(cts.Token));

            await delivered.Task.WaitAsync(cts.Token);
        });

        return await delivered.Task;
    }

    public async Task<List<StockReservation>> ReadReservationsAsync()
    {
        using var scope = CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<StockDbContext>();

        return await db.StockReservations.AsNoTracking().ToListAsync();
    }

    public async Task<List<InboxMessage>> ReadInboxAsync()
    {
        using var scope = CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<StockDbContext>();

        return await db.InboxMessages.AsNoTracking().ToListAsync();
    }

    public async Task<List<OutboxMessage>> ReadOutboxAsync()
    {
        using var scope = CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<StockDbContext>();

        return await db.OutboxMessages.AsNoTracking().ToListAsync();
    }

    public async Task<StockItem?> ReadItemAsync(Guid productId)
    {
        using var scope = CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<StockDbContext>();

        return await db.StockItems.AsNoTracking().FirstOrDefaultAsync(item => item.ProductId == productId);
    }

    /// <summary>Provisions stock through the real endpoint, so the counter starts from a real write.</summary>
    public async Task SeedStockAsync(Guid productId, int quantityOnHand)
    {
        var response = await Client.PostAsJsonAsync(
            "/api/v1/stock",
            new AgenticShop.Stock.Contracts.SetStockRequest(productId, quantityOnHand));

        response.EnsureSuccessStatusCode();
    }

    private async Task WithChannelAsync(Func<IChannel, Task> action)
    {
        var factory = new ConnectionFactory { Uri = new Uri(BrokerUrl) };

        await using var connection = await factory.CreateConnectionAsync();
        await using var channel = await connection.CreateChannelAsync();

        await action(channel);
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
