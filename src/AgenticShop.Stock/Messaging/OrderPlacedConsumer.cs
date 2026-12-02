using System.Diagnostics;
using System.Text;
using System.Text.Json;
using AgenticShop.Stock.Data;
using AgenticShop.Stock.Domain;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace AgenticShop.Stock.Messaging;

/// <summary>
/// Consumes <see cref="OrderPlaced"/>, holds the stock, and publishes the outcome.
/// </summary>
/// <remarks>
/// <para>
/// <b>This is the only way stock moves.</b> The synchronous <c>POST /api/v1/stock/{productId}/reservations</c>
/// path is gone, so there is no second writer that could double-hold an order, and the only other
/// writer of <c>stock_items</c> is <c>PUT /api/v1/stock/{productId}</c> replacing the physical count —
/// a race this consumer's <c>xmin</c> token resolves, covered by <c>ConsumerStockContentionTests</c>.
/// </para>
/// <para>
/// <b>Everything is one transaction or nothing.</b> The inbox row, the reservations, the counter
/// mutations and the outcome event are written in a single <c>SaveChangesAsync</c>, which is what makes
/// "processed" and "answered" one fact instead of two. Splitting them reopens the hole the inbox exists
/// to close: a first attempt that was refused writes no reservation, so a redelivery has nothing to
/// collide with — and if stock arrived in between, it succeeds and publishes <c>StockCommitted</c> for
/// an order already answered with <c>StockReservationRejected</c>.
/// </para>
/// <para>
/// <b>It commits, not merely holds.</b> Each line is reserved and confirmed inside the one
/// transaction, so the units leave <c>quantity_on_hand</c> before the outcome event exists and the
/// reservation row is written <c>Confirmed</c>. An earlier revision of this design held in
/// <c>Pending</c> and left confirmation to a saga, reasoning that a <c>Confirmed</c> reservation is
/// terminal (D3) and confirming early would destroy the only compensation available. That reasoning
/// answered a question this design does not have: the two-phase split existed so Ordering could undo a
/// <i>partial</i> hold, and an all-or-nothing hold has no partial state to undo. The cost is real and
/// recorded — if cancellation ever arrives there is nothing to release — and
/// <see cref="StockItem.ReleaseReservation"/> is kept for that conversation.
/// </para>
/// </remarks>
public sealed class OrderPlacedConsumer(
    IServiceScopeFactory scopeFactory,
    IConfiguration configuration,
    ILogger<OrderPlacedConsumer> logger) : BackgroundService
{
    /// <summary>
    /// Named for the activity rather than for a listener. See <see cref="StartActivity"/> for why this
    /// creates an <see cref="Activity"/> directly instead of going through an <c>ActivitySource</c>.
    /// </summary>
    private const string ActivityName = "stock.order-placed.consume";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        IConnection? connection = null;
        IChannel? channel = null;

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    (connection, channel) = await OpenChannelAsync(stoppingToken);

                    var consumer = new AsyncEventingBasicConsumer(channel);

                    consumer.ReceivedAsync += async (_, args) =>
                    {
                        // The handler must never throw. With prefetch 1 an exception here leaves the
                        // delivery unacknowledged and the consumer stalls forever holding it, which
                        // turns one bad message into an outage.
                        await HandleAsync(channel, args, stoppingToken);
                    };

                    await channel.BasicConsumeAsync(
                        queue: StockEventTopology.OrderPlacedQueue,
                        autoAck: false,
                        consumer: consumer,
                        cancellationToken: stoppingToken);

                    // The subscription lives as long as the channel, so the loop waits here rather
                    // than returning and disposing it.
                    await Task.Delay(Timeout.Infinite, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception exception)
                {
                    logger.LogWarning(
                        "OrderPlaced consumer lost its connection; unacknowledged deliveries will be redelivered. {ExceptionType}: {Message}",
                        exception.GetType().Name,
                        exception.Message);

                    await DisposeAsync(connection, channel);
                    connection = null;
                    channel = null;

                    // Unacknowledged messages go back on the queue when the connection drops, so a
                    // reconnect resumes rather than loses work. Waiting before retrying keeps a broker
                    // that is down from being hammered once per loop iteration.
                    await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken)
                        .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                }
            }
        }
        finally
        {
            await DisposeAsync(connection, channel);
        }
    }

    /// <summary>
    /// Processes one delivery and settles its acknowledgement. Every path ends in an ack or a nack;
    /// none throws.
    /// </summary>
    private async Task HandleAsync(IChannel channel, BasicDeliverEventArgs args, CancellationToken stoppingToken)
    {
        var body = Encoding.UTF8.GetString(args.Body.ToArray());

        // A malformed delivery is deterministic: redelivering it cannot make it parse, so it is
        // dead-lettered rather than requeued. The body survives in the dead-letter queue, which is what
        // makes it inspectable and replayable — the Error line is the alert, not the only copy.
        if (!TryReadMessage(args, body, out var messageId, out var traceParent, out var payload))
        {
            await NackAsync(channel, args.DeliveryTag, requeue: false, stoppingToken);
            return;
        }

        using var activity = StartActivity(traceParent);

        try
        {
            var outcome = await ReserveAsync(messageId, traceParent, payload, stoppingToken);

            if (outcome == Outcome.Duplicate)
            {
                // Already processed, and its outcome was already published — the inbox row and the
                // outbox row committed together. Acknowledging is correct, not a lost event.
                logger.LogInformation(
                    "OrderPlaced {MessageId} was already processed; acknowledging the redelivery", messageId);
            }

            await AckAsync(channel, args.DeliveryTag, stoppingToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            // An xmin conflict on stock_items: another writer moved the counter underneath this
            // decision. Transient, so it is worth one more attempt — but bounded, because a nack that
            // requeues forever is a spin loop. Redelivered is the broker's own flag, so the second
            // failure dead-letters rather than vanishing. The order stays Pending, but the message is
            // kept and can be replayed; nothing here resolves it, which is Phase 3's worker.
            if (args.Redelivered)
            {
                logger.LogError(
                    "OrderPlaced {MessageId} lost the stock_items concurrency race twice; dead-lettering it to {DeadLetterQueue}. Body: {Body}",
                    messageId,
                    StockEventTopology.OrderPlacedDeadLetterQueue,
                    body);

                await NackAsync(channel, args.DeliveryTag, requeue: false, stoppingToken);
            }
            else
            {
                logger.LogWarning(
                    "OrderPlaced {MessageId} lost the stock_items concurrency race; requeueing once", messageId);

                await NackAsync(channel, args.DeliveryTag, requeue: true, stoppingToken);
            }
        }
        catch (Exception exception)
        {
            logger.LogError(
                exception,
                "OrderPlaced {MessageId} failed in a way redelivery cannot fix; dead-lettering it to {DeadLetterQueue}. Body: {Body}",
                messageId,
                StockEventTopology.OrderPlacedDeadLetterQueue,
                body);

            await NackAsync(channel, args.DeliveryTag, requeue: false, stoppingToken);
        }
    }

    /// <summary>What happened to one delivery.</summary>
    private enum Outcome
    {
        Reserved,
        Rejected,
        Duplicate
    }

    /// <summary>
    /// Holds every line of one order, or none of them, and writes the outcome in the same transaction.
    /// </summary>
    /// <remarks>
    /// <para>
    /// All the stock items are read in <b>one statement</b>. Reading them one per line would give each
    /// its own READ COMMITTED snapshot, which is the shape that produced Stock's read-skew 500 (D15):
    /// a decision computed from rows of mixed vintage is not a decision about any state that existed.
    /// Here each line's decision spans only its own item, so the failure mode is narrower than D15's —
    /// but one snapshot for the whole order is strictly safer and costs one query.
    /// </para>
    /// <para>
    /// The duplicate check is the database's, not a pre-flight <c>AnyAsync</c>. §4.5 is explicit that a
    /// SELECT-then-INSERT test has a race window and the constraint does not, and the inbox primary key
    /// is that constraint.
    /// </para>
    /// </remarks>
    private async Task<Outcome> ReserveAsync(
        Guid messageId,
        string? traceParent,
        OrderPlaced payload,
        CancellationToken stoppingToken)
    {
        var now = DateTimeOffset.UtcNow;

        // Hoisted out of the scope below because the rejection path deliberately runs in a *fresh*
        // context, and it has to know why the first one was discarded.
        RejectionReason? reason = null;
        var failedProductId = Guid.Empty;

        // Captured by the reservation-uniqueness catch inside the first scope's SaveChangesAsync, for
        // the same reason `reason` is hoisted: the recovery must read only durably committed rows, and
        // the failed context cannot do that. A non-null value is the flag; it is kept as the exception
        // itself so the coverage check can rethrow the real collision rather than a reconstruction.
        DbUpdateException? reservationCollision = null;

        using (var scope = scopeFactory.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<StockDbContext>();

            var productIds = payload.Lines.Select(line => line.ProductId).ToList();

            var items = await db.StockItems
                .Where(item => productIds.Contains(item.ProductId))
                .ToListAsync(stoppingToken);

            var byProduct = items.ToDictionary(item => item.ProductId);

            var reservations = new List<StockReservation>(payload.Lines.Count);
            var committedLines = new List<StockCommittedLine>(payload.Lines.Count);

            foreach (var line in payload.Lines)
            {
                if (!byProduct.TryGetValue(line.ProductId, out var item))
                {
                    reason = RejectionReason.UnknownProduct;
                    failedProductId = line.ProductId;
                    break;
                }

                try
                {
                    // Guards before mutation, so a refusal leaves the entity byte-identical.
                    item.Reserve(line.Quantity);

                    // Confirmed in the same transaction. The net effect on the counters is that the
                    // units leave quantity_on_hand and reserved ends where it started: this is a
                    // shipment, not a hold. Reserve-then-confirm rather than decrementing directly,
                    // because both guards live in the entity and reaching past them to move a counter
                    // would put the invariant in two places.
                    item.ConfirmReservation(line.Quantity);
                }
                catch (InsufficientStockException)
                {
                    reason = RejectionReason.InsufficientStock;
                    failedProductId = line.ProductId;
                    break;
                }

                var reservation = StockReservation.Create(item.Id, payload.OrderId, line.Quantity);

                // Through the state machine rather than constructed already-Confirmed: the transition
                // is strict, so a row that arrived here by any other route throws instead of being
                // written in a state nothing decided on. Pending is therefore never persisted from
                // this path, which is the same shape Order.Pending had in Phase 0.
                reservation.Confirm();

                reservations.Add(reservation);

                // Built from the requested line rather than read back off the reservation, because a
                // reservation carries the *stock item's* id and the product id lives on StockItem. The
                // event speaks in product ids: Ordering reads Catalog's products, not Stock's internal
                // rows, and handing it a stock item id would invite a cross-service key.
                committedLines.Add(new StockCommittedLine(line.ProductId, line.Quantity));
            }

            if (reason is null)
            {
                var committed = new StockCommitted(
                    Guid.NewGuid(),
                    payload.OrderId,
                    now,
                    committedLines);

                db.InboxMessages.Add(InboxMessage.Create(
                    messageId, StockEventTopology.OrderPlacedRoutingKey, now));

                db.StockReservations.AddRange(reservations);

                db.OutboxMessages.Add(OutboxMessage.Create(
                    committed.MessageId,
                    StockEventTopology.StockExchange,
                    StockEventTopology.CommittedRoutingKey,
                    JsonSerializer.Serialize(committed, StockMessageJson.Options),
                    traceParent,
                    now));

                try
                {
                    await db.SaveChangesAsync(stoppingToken);

                    return Outcome.Reserved;
                }
                catch (DbUpdateException exception)
                    when (ConstraintName(exception) == InboxMessageConfiguration.PrimaryKeyName)
                {
                    // A concurrent delivery of the same message won. Its transaction carried the
                    // inbox row, the holds and the outcome event together, so nothing is missing.
                    return Outcome.Duplicate;
                }
                catch (DbUpdateException exception)
                    when (ConstraintName(exception) == StockReservationConfiguration.UniqueOrderStockItemIndexName)
                {
                    // Why this arm exists (D19): Ordering's timeout worker re-offers a stranded order
                    // under a *new* message id, because the original outcome may have been lost in
                    // transit and the inbox must not swallow the re-offer. A new id gets past the inbox
                    // and then hits UNIQUE(order_id, stock_item_id) against the holds the first
                    // processing already committed. That collision is not a failure — it is evidence
                    // this order was answered once — so the answer is republished from those rows
                    // instead of stock being taken a second time. Coverage is verified, never assumed,
                    // by RecoverExistingHoldsAsync: duplicate lines from a producer bug collide inside
                    // the insert and roll the whole transaction back, leaving nothing to recover from,
                    // and a quantity mismatch means the re-offer is not the same order. Either way the
                    // collision propagates and HandleAsync's generic catch dead-letters it.
                    //
                    // Nothing is written or published from here. This context's writes are all rolled
                    // back but its tracked entities still carry the counter mutations, so recovery runs
                    // in a fresh scope after the `using` below disposes this one — the same reason the
                    // rejection path gives.
                    logger.LogDebug(
                        "OrderPlaced {MessageId} collided with existing holds for order {OrderId}; recovering from them in a fresh context",
                        messageId,
                        payload.OrderId);

                    reservationCollision = exception;
                }
            }

            // The rejection has to be written without the mutations this context is already carrying
            // from the lines that succeeded before the failure. Discarding it and opening a fresh one
            // is what keeps the domain's availability rule in the domain: re-checking `Available` here
            // to avoid the mutations would be a second copy of a guard the entity owns.
        }

        if (reservationCollision is not null)
        {
            return await RecoverExistingHoldsAsync(
                messageId, traceParent, payload, now, reservationCollision, stoppingToken);
        }

        var rejected = new StockReservationRejected(
            Guid.NewGuid(),
            payload.OrderId,
            reason!.Value,
            failedProductId,
            now);

        using (var scope = scopeFactory.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<StockDbContext>();

            db.InboxMessages.Add(InboxMessage.Create(
                messageId, StockEventTopology.OrderPlacedRoutingKey, now));

            db.OutboxMessages.Add(OutboxMessage.Create(
                rejected.MessageId,
                StockEventTopology.StockExchange,
                StockEventTopology.ReservationRejectedRoutingKey,
                JsonSerializer.Serialize(rejected, StockMessageJson.Options),
                traceParent,
                now));

            try
            {
                await db.SaveChangesAsync(stoppingToken);

                logger.LogInformation(
                    "OrderPlaced {MessageId} rejected for order {OrderId}: {Reason} on product {ProductId}",
                    messageId,
                    payload.OrderId,
                    rejected.Reason,
                    failedProductId);

                return Outcome.Rejected;
            }
            catch (DbUpdateException exception)
                when (ConstraintName(exception) == InboxMessageConfiguration.PrimaryKeyName)
            {
                return Outcome.Duplicate;
            }
        }
    }

    /// <summary>
    /// Answers a re-offer that arrived under a new message id by republishing the outcome of the holds
    /// this order already has, moving no counter.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Why it exists (D19).</b> The inbox deduplicates a delivery that carries an id Stock has seen;
    /// that covers a redelivery and the dead-letter replay's retry under the <i>same</i> id (D18).
    /// Ordering's timeout worker re-offers a stranded order under a <b>new</b> id precisely because the
    /// original outcome may have been lost in transit, so the inbox must not swallow it. What must not
    /// happen is that the new id takes stock twice. The reservation uniqueness constraint is what tells
    /// us the first processing committed, and this method turns that collision into the answer the
    /// order was already given.
    /// </para>
    /// <para>
    /// <b>Coverage is verified, not assumed.</b> The existing holds must account for every line of the
    /// payload: one row per line, all <c>Confirmed</c>, matching on product id and quantity. Anything
    /// else means data damage or a producer bug, and guessing an outcome from a partial or absent set of
    /// rows would publish a claim about inventory this service never committed — so the original
    /// <see cref="DbUpdateException"/> is rethrown instead and the generic catch dead-letters the
    /// delivery, where the replay worker can surface it. Two shapes reach that rethrow: duplicate
    /// product lines in one payload, which collide with <i>each other</i> inside the insert and roll the
    /// whole transaction back so that nothing exists to recover from, and a re-offered quantity that
    /// differs from what was held.
    /// </para>
    /// <para>
    /// <b>A fresh context</b> for the same reason the rejection path gives: the failed scope's writes are
    /// rolled back but its tracked entities still carry the mutations, and recovery must read only what
    /// is durably committed. The existing holds are read in <b>one statement</b> (the D15 rule) — a
    /// decision spanning several rows read across two snapshots is a decision about state that never
    /// existed — ordered by product id so the republished lines are deterministic.
    /// </para>
    /// <para>
    /// <b>No counter moves here.</b> The units already left <c>quantity_on_hand</c> when the first
    /// processing committed, and the lines come from the existing rows rather than from the payload
    /// because those rows are the truth of what was held. The event's own id is fresh: it is a different
    /// message answering a different delivery, and a consumer that deduplicated on it would treat the
    /// republished answer as the one it may have missed.
    /// </para>
    /// </remarks>
    private async Task<Outcome> RecoverExistingHoldsAsync(
        Guid messageId,
        string? traceParent,
        OrderPlaced payload,
        DateTimeOffset now,
        DbUpdateException collision,
        CancellationToken stoppingToken)
    {
        using var scope = scopeFactory.CreateScope();

        var db = scope.ServiceProvider.GetRequiredService<StockDbContext>();

        // One snapshot for the whole order, joined so the product id — which lives on StockItem, not on
        // the reservation — arrives with the hold that carries it.
        var existing = await db.StockReservations
            .Where(reservation => reservation.OrderId == payload.OrderId)
            .Join(db.StockItems, reservation => reservation.StockItemId, item => item.Id, (reservation, item) => new
            {
                item.ProductId,
                reservation.Quantity,
                reservation.Status
            })
            .OrderBy(row => row.ProductId)
            .ToListAsync(stoppingToken);

        // A bijection, not "every line finds some row": with duplicate product lines in the payload a
        // loose Any would let two lines match one hold while another hold goes unmatched, and the
        // republished answer would describe holds the re-offer never asked for. Ordering combines
        // duplicates, so this shape is a producer bug — exactly what the coverage check exists to catch.
        var wanted = payload.Lines
            .Select(line => (line.ProductId, line.Quantity))
            .OrderBy(pair => pair.ProductId)
            .ToList();

        var held = existing
            .Select(row => (row.ProductId, row.Quantity))
            .OrderBy(pair => pair.ProductId)
            .ToList();

        var coversThePayload =
            existing.All(row => row.Status == ReservationStatus.Confirmed)
            && wanted.SequenceEqual(held);

        if (!coversThePayload)
        {
            logger.LogError(
                "OrderPlaced {MessageId} collided with existing holds for order {OrderId} that do not cover it: {ExistingRows} row(s) against {PayloadLines} line(s). Republishing would be guessing, so the delivery is being dead-lettered.",
                messageId,
                payload.OrderId,
                existing.Count,
                payload.Lines.Count);

            throw collision;
        }

        var committed = new StockCommitted(
            Guid.NewGuid(),
            payload.OrderId,
            now,
            existing.Select(row => new StockCommittedLine(row.ProductId, row.Quantity)).ToList());

        db.InboxMessages.Add(InboxMessage.Create(messageId, StockEventTopology.OrderPlacedRoutingKey, now));

        db.OutboxMessages.Add(OutboxMessage.Create(
            committed.MessageId,
            StockEventTopology.StockExchange,
            StockEventTopology.CommittedRoutingKey,
            JsonSerializer.Serialize(committed, StockMessageJson.Options),
            traceParent,
            now));

        try
        {
            await db.SaveChangesAsync(stoppingToken);
        }
        catch (DbUpdateException exception)
            when (ConstraintName(exception) == InboxMessageConfiguration.PrimaryKeyName)
        {
            // A concurrent delivery of this same message id won the race to record it. Its transaction
            // carried the inbox row and the republished outcome together, so acknowledging is correct.
            return Outcome.Duplicate;
        }

        logger.LogInformation(
            "OrderPlaced {MessageId} re-offered order {OrderId} under a new message id; found {HoldCount} existing confirmed hold(s) and republished StockCommitted {CommittedMessageId} without moving any counter",
            messageId,
            payload.OrderId,
            existing.Count,
            committed.MessageId);

        return Outcome.Reserved;
    }

    /// <summary>
    /// Declares the topology this consumer needs, then subscribes.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Both exchanges are declared here, including Ordering's. Declaration is idempotent, and a
    /// consumer that starts before its producer must not fail on a binding to an exchange that does
    /// not exist yet — which is a real ordering, not a hypothetical one, since nothing pins which
    /// service boots first.
    /// </para>
    /// <para>
    /// The queue is <b>durable</b>, and not by preference: RabbitMQ 4 rejects a transient
    /// non-exclusive queue outright with <c>code=541, "Feature `transient_nonexcl_queues` is
    /// deprecated"</c>, and exclusive is not available to a consumer that must survive a restart.
    /// </para>
    /// <para>
    /// <c>consumerDispatchConcurrency: 1</c> is set explicitly rather than left to the library
    /// default. Serial dispatch is what keeps this consumer from racing itself on
    /// <c>stock_items</c>, and the default is a library decision nobody here pinned — the channel-level
    /// option does not inherit the factory value unless it is passed as <c>null</c>, so relying on
    /// either is relying on something that can change underneath.
    /// </para>
    /// </remarks>
    private async Task<(IConnection Connection, IChannel Channel)> OpenChannelAsync(
        CancellationToken stoppingToken)
    {
        var url = OutboxPublisher.RequireBrokerUrl(configuration);

        var factory = new ConnectionFactory { Uri = new Uri(url) };

        var connection = await factory.CreateConnectionAsync(stoppingToken);

        try
        {
            var channel = await connection.CreateChannelAsync(
                new CreateChannelOptions(
                    publisherConfirmationsEnabled: false,
                    publisherConfirmationTrackingEnabled: false,
                    consumerDispatchConcurrency: 1),
                stoppingToken);

            try
            {
                await channel.ExchangeDeclareAsync(
                    exchange: StockEventTopology.OrdersExchange,
                    type: ExchangeType.Topic,
                    durable: true,
                    autoDelete: false,
                    arguments: null,
                    noWait: false,
                    cancellationToken: stoppingToken);

                await channel.ExchangeDeclareAsync(
                    exchange: StockEventTopology.StockExchange,
                    type: ExchangeType.Topic,
                    durable: true,
                    autoDelete: false,
                    arguments: null,
                    noWait: false,
                    cancellationToken: stoppingToken);

                // Declared before the work queue, so the first dead-lettering has somewhere to land.
                await channel.QueueDeclareAsync(
                    queue: StockEventTopology.OrderPlacedDeadLetterQueue,
                    durable: true,
                    exclusive: false,
                    autoDelete: false,
                    arguments: null,
                    noWait: false,
                    cancellationToken: stoppingToken);

                // The default exchange rather than a declared dead-letter exchange: it always exists and
                // routes by queue name, so one extra queue is the whole topology. The routing key must
                // equal the dead-letter queue's name exactly. These arguments are immutable once the
                // queue exists — changing them needs the queue deleted, not a redeclaration.
                await channel.QueueDeclareAsync(
                    queue: StockEventTopology.OrderPlacedQueue,
                    durable: true,
                    exclusive: false,
                    autoDelete: false,
                    arguments: new Dictionary<string, object?>
                    {
                        ["x-dead-letter-exchange"] = "",
                        ["x-dead-letter-routing-key"] = StockEventTopology.OrderPlacedDeadLetterQueue
                    },
                    noWait: false,
                    cancellationToken: stoppingToken);

                await channel.QueueBindAsync(
                    queue: StockEventTopology.OrderPlacedQueue,
                    exchange: StockEventTopology.OrdersExchange,
                    routingKey: StockEventTopology.OrderPlacedRoutingKey,
                    arguments: null,
                    noWait: false,
                    cancellationToken: stoppingToken);

                await channel.BasicQosAsync(
                    prefetchSize: 0,
                    prefetchCount: StockEventTopology.PrefetchCount,
                    global: false,
                    cancellationToken: stoppingToken);

                return (connection, channel);
            }
            catch
            {
                await channel.DisposeAsync();
                throw;
            }
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// Reads the delivery's identity and payload. Returns false for anything malformed.
    /// </summary>
    /// <remarks>
    /// The message id comes from the AMQP property rather than the body, because that is the identity a
    /// broker redelivers unchanged and the one an inbox is documented to key on. The producer sets both
    /// from one value and a test pins that they agree.
    /// </remarks>
    private bool TryReadMessage(
        BasicDeliverEventArgs args,
        string body,
        out Guid messageId,
        out string? traceParent,
        out OrderPlaced payload)
    {
        messageId = Guid.Empty;
        payload = null!;
        traceParent = ReadTraceParent(args);

        var propertyMessageId = args.BasicProperties.MessageId;

        if (propertyMessageId is null || !Guid.TryParse(propertyMessageId, out messageId))
        {
            logger.LogError(
                "Delivery arrived with no parseable AMQP messageId, so it cannot be deduplicated; dead-lettering it. Body: {Body}",
                body);

            return false;
        }

        try
        {
            var deserialized = JsonSerializer.Deserialize<OrderPlaced>(body, StockMessageJson.Options);

            if (deserialized is null || deserialized.Lines is null || deserialized.Lines.Count == 0)
            {
                logger.LogError(
                    "OrderPlaced {MessageId} deserialised to nothing usable; dead-lettering it. Body: {Body}",
                    messageId,
                    body);

                return false;
            }

            payload = deserialized;

            return true;
        }
        catch (JsonException exception)
        {
            logger.LogError(
                "OrderPlaced {MessageId} is not valid JSON, so redelivery cannot help; dead-lettering it. {Message} Body: {Body}",
                messageId,
                exception.Message,
                body);

            return false;
        }
    }

    /// <summary>
    /// The inbound <c>traceparent</c>, in whichever of the two shapes a broker may deliver a header
    /// value. That encoding is the broker's choice rather than ours, so this is a boundary and both are
    /// handled.
    /// </summary>
    private static string? ReadTraceParent(BasicDeliverEventArgs args)
    {
        if (args.BasicProperties.Headers is not { } headers
            || !headers.TryGetValue("traceparent", out var value)
            || value is null)
        {
            return null;
        }

        return value is byte[] bytes ? Encoding.UTF8.GetString(bytes) : value.ToString();
    }

    /// <summary>
    /// Makes the inbound trace ambient, so every log line this delivery writes carries the producer's
    /// trace id rather than a fresh one.
    /// </summary>
    /// <remarks>
    /// An <see cref="Activity"/> is created directly rather than through an <c>ActivitySource</c>,
    /// because <c>ActivitySource.StartActivity</c> returns null when nothing is listening — and the
    /// source this would use is not registered with the tracer provider, since
    /// <c>AgenticShop.Shared/Tracing</c> configures instrumentation for all three services and a
    /// Stock-specific source name does not belong there. Creating the activity directly means
    /// correlation works unconditionally. The cost is recorded in <c>docs/KNOWN-ISSUES.md</c>: these
    /// spans are not exported to OTLP until the source is registered, so the consumer's work is
    /// correctly correlated in logs but absent from the trace tree.
    /// </remarks>
    private static Activity? StartActivity(string? traceParent)
    {
        var activity = new Activity(ActivityName);

        // No IdFormat assignment: the property is read-only, and SetParentId parses a W3C
        // traceparent and sets the format from it. Activity.DefaultIdFormat is already W3C on .NET 5+,
        // so an activity with no parent is W3C too.
        if (traceParent is not null)
        {
            activity.SetParentId(traceParent);
        }

        activity.Start();

        return activity;
    }

    private static string? ConstraintName(DbUpdateException exception)
        => (exception.InnerException as PostgresException)?.ConstraintName;

    private static async Task AckAsync(IChannel channel, ulong deliveryTag, CancellationToken stoppingToken)
        => await channel.BasicAckAsync(deliveryTag, multiple: false, cancellationToken: stoppingToken);

    private static async Task NackAsync(
        IChannel channel,
        ulong deliveryTag,
        bool requeue,
        CancellationToken stoppingToken)
        => await channel.BasicNackAsync(deliveryTag, multiple: false, requeue: requeue, cancellationToken: stoppingToken);

    private static async ValueTask DisposeAsync(IConnection? connection, IChannel? channel)
    {
        if (channel is not null)
        {
            await channel.DisposeAsync();
        }

        if (connection is not null)
        {
            await connection.DisposeAsync();
        }
    }
}
