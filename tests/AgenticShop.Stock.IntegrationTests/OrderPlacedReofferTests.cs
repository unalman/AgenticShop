using System.Text;
using System.Text.Json;
using AgenticShop.Stock.Domain;
using AgenticShop.Stock.Messaging;
using FluentAssertions;
using RabbitMQ.Client;

namespace AgenticShop.Stock.IntegrationTests;

/// <summary>
/// That a re-offer of an order Stock already committed, arriving under a <b>new</b> message id, gets the
/// same answer without taking stock twice.
/// </summary>
/// <remarks>
/// <para>
/// <b>The mechanism this covers (Stock decision D19).</b> The inbox deduplicates a delivery whose id
/// Stock has seen, which is what makes a redelivery — and the dead-letter replay's retry under the same
/// id (D18) — safe. Ordering's forthcoming timeout worker needs the other half: it re-offers a stranded
/// order under a fresh id precisely because the original outcome may have been lost in transit, so the
/// inbox must not swallow it. A new id therefore reaches the reservation write and collides with
/// <c>UNIQUE(order_id, stock_item_id)</c>. This suite pins what happens on that collision: the committed
/// answer is republished from the existing holds, and no counter moves.
/// </para>
/// <para>
/// <b>Coverage is verified rather than assumed</b>, and the negative tests here are the point of that
/// verification. A re-offer whose quantities differ from what was held is not the same order, and a
/// payload with duplicate product lines collides with <i>itself</i> inside the insert, leaving nothing
/// to recover from. Both dead-letter rather than get a guessed outcome, because publishing an answer
/// about inventory Stock never committed is worse than admitting the delivery cannot be settled.
/// </para>
/// <para>
/// Completion is observed, never slept on. Where a test needs an <i>answer</i> it waits on the outcome
/// event for its own order id; where it needs to prove a delivery was settled without producing an answer
/// — the dead-letter cases — it uses a distinct canary message and waits on that message's inbox row, so
/// with prefetch 1 and serial dispatch reaching the canary proves everything queued before it settled.
/// Every assertion is scoped to a message id or an order id, because the collection shares one broker and
/// one database: whole-table counts would be racing other tests' work, and reading "the next" queue entry
/// would be reading someone else's evidence.
/// </para>
/// <para>
/// <b>The dead-letter queue in particular is not ours.</b> <see cref="DeadLetterReplayTests"/> starts its
/// own replay worker against this same fixture, and that loop rotates anything left in the queue back onto
/// the work queue. Each test here therefore drains its own poison delivery, matched by message id, before
/// releasing anything else — measured: leaving them in place made one of those tests fail in 3 of 5 runs.
/// </para>
/// </remarks>
[Collection("Stock Messaging")]
public sealed class OrderPlacedReofferTests(StockMessagingFixture fixture) : IAsyncLifetime
{
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(30);

    public Task InitializeAsync() => fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    /// <summary>
    /// The timeout worker's core requirement: a new message id for an order that was already committed
    /// republishes the answer and leaves the inventory exactly where the first processing put it.
    /// </summary>
    [Fact]
    public async Task AReofferUnderANewMessageIdRepublishesTheOutcomeWithoutMovingStock()
    {
        var productId = Guid.NewGuid();
        await fixture.SeedStockAsync(productId, quantityOnHand: 10);

        var firstMessageId = Guid.NewGuid();
        var orderId = Guid.NewGuid();

        await fixture.PublishOrderPlacedAsync(
            firstMessageId, orderId, "ORD-REOFFER-1", [new OrderPlacedLine(productId, 2)]);

        // Drained by order id rather than "the next outcome". The outcome queue is shared across the
        // collection and every test's canary publishes there too, so an unfiltered read can return another
        // test's event — which is exactly how this test once passed without reaching the code under test.
        var firstOutcome = await ConsumeOutcomeForOrderAsync(orderId);

        firstOutcome.RoutingKey.Should().Be(StockEventTopology.CommittedRoutingKey);

        var item = await fixture.ReadItemAsync(productId);

        item.Should().NotBeNull();
        item!.QuantityOnHand.Should().Be(8, "two units shipped on the first processing");
        item.Reserved.Should().Be(0);

        (await fixture.ReadReservationsAsync())
            .Should().ContainSingle(r => r.OrderId == orderId)
            .Which.Status.Should().Be(ReservationStatus.Confirmed);

        // The re-offer: a brand-new message id for an order Stock already answered. Nothing distinguishes
        // it at the inbox, so it reaches the reservation write.
        var secondMessageId = Guid.NewGuid();

        secondMessageId.Should().NotBe(firstMessageId, "the timeout worker deliberately mints a new id");

        await fixture.PublishOrderPlacedAsync(
            secondMessageId, orderId, "ORD-REOFFER-1", [new OrderPlacedLine(productId, 2)]);

        // The proof that the catch arm ran, and the only assertion in this file that cannot be satisfied by
        // its absence: an answer for this order, published after the first one. Without the recovery the
        // delivery dies in the generic catch, nothing is written to the outbox, and this wait times out.
        var outcome = await ConsumeOutcomeForOrderAsync(orderId);

        outcome.RoutingKey.Should().Be(StockEventTopology.CommittedRoutingKey,
            "the order was answered once and the re-offer must repeat that answer, not a refusal");

        var committed = JsonSerializer.Deserialize<StockCommitted>(outcome.Body, StockMessageJson.Options);

        committed.Should().NotBeNull();
        committed!.OrderId.Should().Be(orderId);
        committed.Lines.Should().ContainSingle();
        committed.Lines[0].ProductId.Should().Be(productId);
        committed.Lines[0].Quantity.Should().Be(2, "the event speaks from the rows that were actually held");
        committed.MessageId.Should().NotBe(Guid.Empty,
            "the republished event carries its own identity, not the inbox key of either delivery");

        var firstCommitted = JsonSerializer.Deserialize<StockCommitted>(
            firstOutcome.Body, StockMessageJson.Options)!;

        committed.MessageId.Should().NotBe(firstCommitted.MessageId,
            "the republished answer is a distinct event answering a distinct delivery; reusing the first " +
            "event's id would let a consumer that had already processed it drop this one as a duplicate, " +
            "which is the failure this whole path exists to avoid");

        outcome.MessageId.Should().Be(committed.MessageId.ToString(),
            "the AMQP property and the payload are set from one value on this path too");

        // The state the whole decision exists to protect.
        item = await fixture.ReadItemAsync(productId);

        item!.QuantityOnHand.Should().Be(8,
            "this is the timeout worker's mechanism: a new id must republish the answer, not take stock " +
            "twice — 6 here would mean the re-offer shipped two more units of a product that only left " +
            "the shelf once");
        item.Reserved.Should().Be(0, "no counter moved at all, so nothing was held and then released");

        var reservations = await fixture.ReadReservationsAsync();

        reservations.Should().ContainSingle(r => r.OrderId == orderId,
            "UNIQUE(order_id, stock_item_id) is what detected the re-offer, so by construction it cannot " +
            "have added a second hold for this order");
        reservations.Count(r => r.OrderId == orderId).Should().Be(1);

        var inbox = await fixture.ReadInboxAsync();

        inbox.Should().ContainSingle(m => m.MessageId == firstMessageId);
        inbox.Should().ContainSingle(m => m.MessageId == secondMessageId,
            "the re-offer is a distinct message and must be recorded as processed, or a third delivery " +
            "under the same new id would run the recovery again");
    }

    /// <summary>
    /// A re-offer that is not the same order is a producer bug, and the catch arm must not guess.
    /// </summary>
    [Fact]
    public async Task AReofferWithDifferentQuantitiesIsDeadLettered()
    {
        var productId = Guid.NewGuid();
        await fixture.SeedStockAsync(productId, quantityOnHand: 10);

        var firstMessageId = Guid.NewGuid();
        var orderId = Guid.NewGuid();

        await fixture.PublishOrderPlacedAsync(
            firstMessageId, orderId, "ORD-REOFFER-2", [new OrderPlacedLine(productId, 2)]);

        (await ConsumeOutcomeForOrderAsync(orderId)).RoutingKey.Should()
            .Be(StockEventTopology.CommittedRoutingKey);

        (await fixture.ReadItemAsync(productId))!.QuantityOnHand.Should().Be(8);

        var secondMessageId = Guid.NewGuid();

        await fixture.PublishOrderPlacedAsync(
            secondMessageId, orderId, "ORD-REOFFER-2", [new OrderPlacedLine(productId, 3)]);

        // Read before the canary, and that order is not cosmetic. A dead-lettered delivery sits in a queue
        // the collection does not own: DeadLetterReplayTests starts its own replay worker against this same
        // fixture, and it will pick up anything of ours still there and rotate it back onto the work queue
        // — which both races this test's assertions and makes one of those tests fail. Draining our own
        // delivery before releasing anything else is the only isolation available without editing the
        // shared fixture.
        var deadLettered = await ConsumeDeadLetteredAsync(secondMessageId);

        Roundtrip(deadLettered.Body).OrderId.Should().Be(orderId);

        await WaitForCanaryAsync("the mismatched re-offer should have been settled before the canary");

        (await fixture.ReadItemAsync(productId))!.QuantityOnHand.Should().Be(8,
            "a rejected re-offer moves nothing — not even the three units it asked for");

        (await fixture.ReadReservationsAsync())
            .Should().ContainSingle(r => r.OrderId == orderId)
            .Which.Quantity.Should().Be(2, "the original hold is untouched");

        (await fixture.ReadInboxAsync()).Should().NotContain(m => m.MessageId == secondMessageId,
            "nothing was processed, so the delivery must not occupy an inbox key that a corrected replay " +
            "of the same id would then be deduplicated against");

        (await fixture.DeadLetterCountAsync()).Should().Be(0u,
            "and once the collision is recognised the delivery leaves no trace behind — what remains in " +
            "the dead-letter queue is only ever another test's, never ours");
    }

    /// <summary>
    /// The counterpart to <see cref="OrderPlacedConsumerTests.ARejectedMessageStaysRejectedAfterStockArrives"/>:
    /// the same message id stays rejected forever, but a new id is a genuinely new offer.
    /// </summary>
    [Fact]
    public async Task AReofferAfterARejectionIsANewOffer()
    {
        var productId = Guid.NewGuid();
        var firstMessageId = Guid.NewGuid();
        var orderId = Guid.NewGuid();

        // Deliberately unseeded: the first delivery is refused, and a refusal writes no reservation row.
        await fixture.PublishOrderPlacedAsync(
            firstMessageId, orderId, "ORD-REOFFER-3", [new OrderPlacedLine(productId, 4)]);

        var rejection = await ConsumeOutcomeForOrderAsync(orderId);

        rejection.RoutingKey.Should().Be(StockEventTopology.ReservationRejectedRoutingKey);

        (await fixture.ReadInboxAsync()).Should().ContainSingle(m => m.MessageId == firstMessageId);
        (await fixture.ReadReservationsAsync()).Should().NotContain(r => r.OrderId == orderId,
            "a refusal holds nothing, which is why the reservation index cannot be the dedup key here");

        // Stock arrives, and the order comes back under a new id — the timeout worker's case for an order
        // that was answered with a refusal it may never have received.
        await fixture.SeedStockAsync(productId, quantityOnHand: 10);

        var secondMessageId = Guid.NewGuid();

        await fixture.PublishOrderPlacedAsync(
            secondMessageId, orderId, "ORD-REOFFER-3", [new OrderPlacedLine(productId, 4)]);

        var outcome = await ConsumeOutcomeForOrderAsync(orderId);

        outcome.RoutingKey.Should().Be(StockEventTopology.CommittedRoutingKey,
            "a new id is a new offer: the order was never successfully answered, so this is a first " +
            "attempt rather than a re-offer over committed holds");

        var committed = JsonSerializer.Deserialize<StockCommitted>(outcome.Body, StockMessageJson.Options);

        committed!.OrderId.Should().Be(orderId);
        committed.Lines.Should().ContainSingle();
        committed.Lines[0].ProductId.Should().Be(productId);
        committed.Lines[0].Quantity.Should().Be(4);

        (await fixture.ReadItemAsync(productId))!.QuantityOnHand.Should().Be(6,
            "four units shipped on the successful attempt, and the earlier refusal took none");

        (await fixture.ReadReservationsAsync())
            .Should().ContainSingle(r => r.OrderId == orderId)
            .Which.Status.Should().Be(ReservationStatus.Confirmed);

        var inbox = await fixture.ReadInboxAsync();

        inbox.Should().ContainSingle(m => m.MessageId == firstMessageId);
        inbox.Should().ContainSingle(m => m.MessageId == secondMessageId);
    }

    /// <summary>
    /// Duplicate product lines in one payload collide with themselves, so there is nothing to recover
    /// from — and the coverage check is what stops the catch arm inventing an outcome anyway.
    /// </summary>
    [Fact]
    public async Task AnOrderWithDuplicateProductLinesIsDeadLetteredNotRecovered()
    {
        var productId = Guid.NewGuid();
        await fixture.SeedStockAsync(productId, quantityOnHand: 10);

        var messageId = Guid.NewGuid();
        var orderId = Guid.NewGuid();

        // Ordering combines duplicates before publishing, so this shape is a producer bug rather than an
        // order that exists.
        await fixture.PublishOrderPlacedAsync(
            messageId,
            orderId,
            "ORD-REOFFER-4",
            [new OrderPlacedLine(productId, 1), new OrderPlacedLine(productId, 1)]);

        await WaitForCanaryAsync("the duplicate-line order should have been settled before the canary");

        var deadLettered = await ConsumeDeadLetteredAsync(messageId);

        Roundtrip(deadLettered.Body).OrderId.Should().Be(orderId);

        (await fixture.ReadItemAsync(productId))!.QuantityOnHand.Should().Be(10,
            "the insert collided with itself and the whole transaction rolled back, so no unit left the " +
            "shelf — a partial hold would be worse than none");

        (await fixture.ReadReservationsAsync()).Should().NotContain(r => r.OrderId == orderId,
            "the collision is between this payload's own two rows, not against a previously committed " +
            "hold, so recovery finds nothing to republish an answer from and must not pretend otherwise");

        (await fixture.ReadInboxAsync()).Should().NotContain(m => m.MessageId == messageId,
            "the delivery failed, so it keeps no inbox key a corrected replay would be deduplicated " +
            "against");

        (await fixture.DeadLetterCountAsync()).Should().Be(0u,
            "the failure is recorded and then consumed, leaving nothing in the queue for anyone else to " +
            "find or replay");
    }

    /// <summary>
    /// Waits for this test's own dead-lettered delivery, identified by its AMQP message id.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The dead-letter queue is shared across the collection and deliveries arrive on it out of order, so
    /// taking "the next" one would let another test's poison be read as ours. Each entry is matched on its
    /// id instead, which is what makes these tests independent of who else is dead-lettering.
    /// </para>
    /// <para>
    /// It also means this test's delivery is off the queue before the method returns. That matters beyond
    /// attribution: <see cref="DeadLetterReplayTests"/> starts its own replay worker against this same
    /// fixture, and a leftover delivery of ours gets rotated back onto the work queue by a loop no one in
    /// this suite asked for. Measured — with the entries left in place, one of those tests failed in 3 of
    /// 5 runs; draining them first is the isolation available without editing the shared fixture.
    /// </para>
    /// </remarks>
    private async Task<(string Body, string? MessageId, IDictionary<string, object?>? Headers)>
        ConsumeDeadLetteredAsync(Guid expectedMessageId)
    {
        var factory = new ConnectionFactory { Uri = new Uri(fixture.BrokerUrl) };

        await using var connection = await factory.CreateConnectionAsync();
        await using var channel = await connection.CreateChannelAsync();

        var deadline = DateTimeOffset.UtcNow.Add(WaitTimeout);

        while (true)
        {
            var got = await channel.BasicGetAsync(
                StockEventTopology.OrderPlacedDeadLetterQueue, autoAck: false);

            if (got is not null)
            {
                if (got.BasicProperties.MessageId == expectedMessageId.ToString())
                {
                    // Acknowledged only once it is identified as ours, so the entry leaves the queue and no
                    // replay worker can find it later.
                    await channel.BasicAckAsync(got.DeliveryTag, multiple: false);

                    return (
                        Encoding.UTF8.GetString(got.Body.ToArray()),
                        got.BasicProperties.MessageId,
                        got.BasicProperties.Headers);
                }

                // Not ours. Requeued rather than consumed, because taking someone else's evidence would
                // break their test; requeue:false here would discard it outright.
                await channel.BasicNackAsync(got.DeliveryTag, multiple: false, requeue: true);
            }

            if (DateTimeOffset.UtcNow >= deadline)
            {
                throw new TimeoutException(
                    $"Timed out after {WaitTimeout.TotalSeconds:F0}s waiting for dead-lettered message {expectedMessageId}.");
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100));
        }
    }

    /// <summary>
    /// Waits for an outcome event about one order, skipping events about any other.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The outcome queue is bound to <c>stock.#</c> and shared by the whole collection, so a plain "next
    /// message" read returns whichever test's event happens to be at the front. Matching on the order id
    /// inside the payload is what makes an assertion like
    /// <see cref="AReofferUnderANewMessageIdRepublishesTheOutcomeWithoutMovingStock"/>'s second read
    /// actually about this order. Events that get skipped are requeued, not discarded, because they are
    /// another test's evidence.
    /// </para>
    /// <para>
    /// <b>This replaces the canary rather than adding to it.</b> Waiting on the event names the exact fact
    /// being asserted — that Stock answered <i>this</i> order — whereas a canary only proves the consumer
    /// reached the delivery before it. Both are ordered proofs of completion under prefetch 1 and serial
    /// dispatch; this one is stronger, and it needs no extra mutation of the counters these tests read.
    /// </para>
    /// </remarks>
    private async Task<(string RoutingKey, string Body, string? MessageId)> ConsumeOutcomeForOrderAsync(
        Guid orderId)
    {
        var factory = new ConnectionFactory { Uri = new Uri(fixture.BrokerUrl) };

        await using var connection = await factory.CreateConnectionAsync();
        await using var channel = await connection.CreateChannelAsync();

        var deadline = DateTimeOffset.UtcNow.Add(WaitTimeout);

        while (true)
        {
            var got = await channel.BasicGetAsync(StockMessagingFixture.OutcomeQueueName, autoAck: false);

            if (got is not null)
            {
                var body = Encoding.UTF8.GetString(got.Body.ToArray());

                if (RefersToOrder(body, orderId))
                {
                    await channel.BasicAckAsync(got.DeliveryTag, multiple: false);

                    return (got.RoutingKey, body, got.BasicProperties.MessageId);
                }

                await channel.BasicNackAsync(got.DeliveryTag, multiple: false, requeue: true);
            }

            if (DateTimeOffset.UtcNow >= deadline)
            {
                throw new TimeoutException(
                    $"Timed out after {WaitTimeout.TotalSeconds:F0}s waiting for an outcome event about order {orderId}.");
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100));
        }
    }

    /// <summary>
    /// Whether an outcome body names this order. Both event types carry <c>orderId</c> as their second
    /// property, so one probe covers committed and rejected without deserialising into either type.
    /// </summary>
    private static bool RefersToOrder(string body, Guid orderId)
    {
        using var document = JsonDocument.Parse(body);

        return document.RootElement.TryGetProperty("orderId", out var value)
            && value.TryGetGuid(out var parsed)
            && parsed == orderId;
    }

    /// <summary>
    /// Publishes one distinct message for its own brand-new product and waits for its inbox row. With
    /// prefetch 1 and serial dispatch, reaching it proves every delivery queued before it was settled —
    /// the ordered substitute for a timeout, and the only way to prove something was <i>not</i> processed.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The canary holds one unit of a product nothing else in the test touches, which is what makes it
    /// usable in a suite whose assertions are about counters. A canary that shared the order's product
    /// would move <c>quantity_on_hand</c> by its own amount and every quantity assertion downstream would
    /// be off by exactly one — measured, not theorised. The unseeded-product variant fails the other way:
    /// an <c>UnknownProduct</c> refusal writes no reservation, so the canary settles without ever proving
    /// the path under test was reached.
    /// </para>
    /// <para>
    /// It still writes its own inbox row and its own hold, so every assertion above stays scoped to a
    /// message id or an order id rather than counting tables.
    /// </para>
    /// </remarks>
    private async Task WaitForCanaryAsync(string because)
    {
        var canaryMessageId = Guid.NewGuid();
        var canaryProductId = Guid.NewGuid();

        await fixture.SeedStockAsync(canaryProductId, quantityOnHand: 5);

        await fixture.PublishOrderPlacedAsync(
            canaryMessageId,
            Guid.NewGuid(),
            "ORD-REOFFER-CANARY",
            [new OrderPlacedLine(canaryProductId, 1)]);

        var deadline = DateTimeOffset.UtcNow.Add(WaitTimeout);

        while (DateTimeOffset.UtcNow < deadline)
        {
            if ((await fixture.ReadInboxAsync()).Any(message => message.MessageId == canaryMessageId))
            {
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100));
        }

        throw new TimeoutException($"Timed out after {WaitTimeout.TotalSeconds:F0}s: {because}.");
    }

    /// <summary>Parses a dead-lettered body back into the contract so an assertion can speak about the order.</summary>
    private static OrderPlaced Roundtrip(string body) =>
        JsonSerializer.Deserialize<OrderPlaced>(body, StockMessageJson.Options)
        ?? throw new InvalidOperationException($"dead-lettered body did not deserialise: {body}");
}
