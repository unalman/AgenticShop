using System.Text.Json;
using AgenticShop.Stock.Domain;
using AgenticShop.Stock.Messaging;
using FluentAssertions;

namespace AgenticShop.Stock.IntegrationTests;

/// <summary>
/// That the dead-letter queue keeps what the consumer cannot process, and only that.
/// </summary>
/// <remarks>
/// <para>
/// Before this change an unprocessable delivery was <b>acknowledged</b>: the broker forgot it, and the
/// only surviving copy was an Error line in a log that no one reads on purpose. Nacking with
/// <c>requeue: false</c> moves the failure from invisible to inspectable — the body is still on the
/// broker afterwards, and replaying it is possible. These tests assert on the surviving artefact rather
/// than on the log, because a log line is not evidence anything is left.
/// </para>
/// <para>
/// The shape of the guarantee has two halves, and the negative tests are as load-bearing as the
/// positive ones. A dead-letter path that catches too much is worse than none at all: a successful
/// reservation whose message also sits in the DLQ invites an operator to replay it, which double-takes
/// stock. So each malformed case is paired with a case that must <i>not</i> dead-letter — a processed
/// delivery (<see cref="ASuccessfulDeliveryIsNotDeadLettered"/>) and an acknowledged duplicate
/// (<see cref="ADuplicateDeliveryIsAcknowledgedRatherThanDeadLettered"/>). Together they pin that the
/// nack is attached to the unprocessable paths and to nothing else.
/// </para>
/// <para>
/// <b>What these tests do not force, stated rather than implied:</b> of the three paths that now
/// dead-letter, only the malformed one is reached directly here. The double-loss concurrency path and
/// the generic-fault path cannot be provoked deterministically without a seam in the consumer, so they
/// are covered by sharing the same disposition rather than by a test that reaches them. The conservation
/// assertion in <see cref="ConsumerStockContentionTests"/> would catch a loss on either, but in a run
/// where no message loses the race twice its dead-letter term is zero — so it proves nothing vanished,
/// not that the path was exercised. Recorded in <c>../../../docs/KNOWN-ISSUES.md</c>.
/// </para>
/// <para>
/// Completion is observed rather than slept on, same rule as the sibling suites: the positive cases wait
/// on <see cref="StockMessagingFixture.ConsumeDeadLetterAsync"/>, which fails on timeout rather than
/// passing on absence, and the negative cases prove the work queue drained by ordering (a later distinct
/// message) instead of by a guessed delay.
/// </para>
/// </remarks>
[Collection("Stock Messaging")]
public sealed class OrderPlacedDeadLetterTests(StockMessagingFixture fixture) : IAsyncLifetime
{
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(30);

    public Task InitializeAsync() => fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    /// <summary>
    /// A body that cannot ever parse is kept rather than discarded, byte for byte.
    /// </summary>
    /// <remarks>
    /// Stock is seeded first so insufficient stock cannot be the reason this delivery failed: the only
    /// defect under test is the JSON. Asserting the returned body equals what was published is the whole
    /// point — the payload survives intact and is inspectable, which is precisely what the old ack
    /// destroyed. The inbox, the reservations and the outbox are all empty because nothing was processed
    /// and no outcome was answered, so the order stays Pending upstream rather than being falsely settled.
    /// </remarks>
    [Fact]
    public async Task AMalformedBodyIsDeadLetteredWithItsBodyIntact()
    {
        var productId = Guid.NewGuid();
        await fixture.SeedStockAsync(productId, quantityOnHand: 100);

        const string Body = "{ this is not json";

        var messageId = Guid.NewGuid().ToString();

        await fixture.PublishRawOrderPlacedAsync(Body, messageId);

        var deadLettered = await fixture.ConsumeDeadLetterAsync();

        deadLettered.Body.Should().Be(Body,
            "the point of dead-lettering is that the undeliverable payload survives to be inspected and " +
            "replayed — a truncated or rewritten body would restore the loss the ack caused");

        deadLettered.MessageId.Should().Be(messageId,
            "the AMQP identity has to survive the hop to the dead-letter queue, or the operator replaying " +
            "it cannot tell which message this was");

        // Nothing downstream happened: no dedup record, no hold, no answer. A rejection would have been
        // legitimate processing; this delivery never reached a decision at all.
        (await fixture.ReadInboxAsync()).Should().BeEmpty(
            "an unparseable delivery was never processed, so it must not occupy an inbox key that a " +
            "corrected replay of the same message id would then be deduplicated against");

        (await fixture.ReadReservationsAsync()).Should().BeEmpty(
            "nothing was held for a message that never deserialised");

        (await fixture.ReadOutboxAsync()).Should().BeEmpty(
            "no outcome was published, so Ordering's order stays Pending rather than being answered " +
            "for a message we could not read");
    }

    /// <summary>
    /// A well-formed body with no AMQP <c>messageId</c> is dead-lettered rather than guessed at.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The body is deliberately valid, which isolates the failure to the missing AMQP property rather
    /// than to the JSON check — otherwise this test would pass for the wrong reason, alongside
    /// <see cref="AMalformedBodyIsDeadLetteredWithItsBodyIntact"/>.
    /// </para>
    /// <para>
    /// <b>Why the AMQP property and not the body field is the identity that matters:</b> the broker
    /// redelivers <c>BasicProperties.MessageId</c> unchanged across every attempt, and it is what the
    /// inbox keys on. The body's <c>MessageId</c> is a field inside a payload that may not parse at all
    /// — trusting it would mean deduplicating on data the consumer had to successfully interpret first,
    /// which is exactly the case where deduplication is unavailable. Without a usable AMQP id this
    /// delivery cannot be deduplicated, so a requeue would risk taking stock twice; keeping it (rather
    /// than acknowledging it away) is the safe disposition, and the body in the DLQ carries the id a
    /// human can restore.
    /// </para>
    /// </remarks>
    [Fact]
    public async Task ADeliveryWithNoAmqpMessageIdIsDeadLettered()
    {
        var productId = Guid.NewGuid();
        await fixture.SeedStockAsync(productId, quantityOnHand: 100);

        var messageId = Guid.NewGuid();

        var payload = new OrderPlaced(
            messageId,
            Guid.NewGuid(),
            "ORD-DLQ-NOID",
            "USD",
            DateTimeOffset.UtcNow,
            [new OrderPlacedLine(productId, 2)]);

        var body = JsonSerializer.Serialize(payload, StockMessageJson.Options);

        // Valid body, no AMQP messageId: the only defect is the missing broker-level identity.
        await fixture.PublishRawOrderPlacedAsync(body, messageId: null);

        var deadLettered = await fixture.ConsumeDeadLetterAsync();

        deadLettered.MessageId.Should().BeNull(
            "dead-lettering must not invent an identity — the default exchange copies the delivery's own " +
            "properties, and a synthesised id here would make a replay look deduplicable when it is not");

        deadLettered.Body.Should().Be(body,
            "the payload is valid and carries the producer's own message id, so it is exactly what an " +
            "operator needs in order to re-publish this delivery with the AMQP property restored");

        Roundtrip(deadLettered.Body).OrderId.Should().Be(payload.OrderId,
            "the surviving body must still describe the same order, or inspection is meaningless");

        (await fixture.ReadInboxAsync()).Should().BeEmpty(
            "there was no key to record a delivery against, so nothing may claim it was processed");
    }

    /// <summary>
    /// The negative test, and the most important one here.
    /// </summary>
    /// <remarks>
    /// A change that nacks everything instead of only the unprocessable paths would still pass both
    /// positive tests above — a poison delivery and a healthy one both land in the DLQ. This is what
    /// distinguishes them: a delivery that succeeded must leave no trace in the dead-letter queue, because
    /// a healthy message sitting there invites a replay, and replaying a committed order double-takes stock.
    /// The assertions run after the outcome event was consumed, so the delivery is provably settled — the
    /// count of zero is a completed fact, not a race with a slow consumer.
    /// </remarks>
    [Fact]
    public async Task ASuccessfulDeliveryIsNotDeadLettered()
    {
        var productId = Guid.NewGuid();
        await fixture.SeedStockAsync(productId, quantityOnHand: 10);

        var messageId = Guid.NewGuid();

        await fixture.PublishOrderPlacedAsync(
            messageId,
            Guid.NewGuid(),
            "ORD-DLQ-OK",
            [new OrderPlacedLine(productId, 2)]);

        // Consuming the outcome proves the transaction committed; the ack happened before it was published.
        var outcome = await fixture.ConsumeOutcomeAsync();

        outcome.RoutingKey.Should().Be(StockEventTopology.CommittedRoutingKey,
            "stock was seeded and sufficient, so this delivery took the units");

        await WaitUntilAsync(
            async () => (await fixture.ReadOutboxAsync()).Single().IsPublished,
            "the publisher should have drained the outcome row, so the delivery is fully settled and any " +
            "dead-letter entry would already exist");

        (await fixture.DeadLetterCountAsync()).Should().Be(0u,
            "a delivery that was processed successfully must be acknowledged, never dead-lettered — one " +
            "healthy message in the DLQ is an invitation to replay it, which takes the stock a second time");

        (await fixture.ReadInboxAsync())
            .Should().ContainSingle(m => m.MessageId == messageId,
                "exactly one inbox row for exactly one processed delivery");

        var reservations = await fixture.ReadReservationsAsync();

        reservations.Should().ContainSingle(r => r.Status == ReservationStatus.Confirmed,
            "reserve-and-confirm is one transaction, so a processed delivery leaves a Confirmed row and " +
            "nothing else");
    }

    /// <summary>
    /// A redelivery that finds its inbox row is acknowledged as a duplicate, not dead-lettered.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is the third unchanged path, and the easiest to break: the duplicate arrives as a
    /// <c>DbUpdateException</c> on the inbox primary key, and a nack added anywhere near that catch — or a
    /// broadened arm — sends already-processed work to the DLQ. It must not be there. The first delivery's
    /// transaction carried the inbox row, the holds and the outcome together, so acknowledging the second is
    /// correct rather than a lost event; dead-lettering it would put a resolved message in the queue an
    /// operator replays.
    /// </para>
    /// <para>
    /// Knowing the duplicate was <i>handled</i> cannot come from a delay, and cannot come from its own inbox
    /// row either, because that row already exists. So it comes from ordering: a third, distinct message
    /// published afterwards, polled until its inbox row appears. With <c>prefetchCount: 1</c> and
    /// <c>consumerDispatchConcurrency: 1</c> the broker hands over one unacked delivery at a time, so if the
    /// canary was reached, everything queued before it — including the duplicate — was settled too. Same
    /// completion-by-ordering trick the sibling suites use. Afterwards the DLQ is provably empty and the
    /// inbox holds exactly the original plus the canary: two rows for three deliveries, because the
    /// duplicate is not a message.
    /// </para>
    /// </remarks>
    [Fact]
    public async Task ADuplicateDeliveryIsAcknowledgedRatherThanDeadLettered()
    {
        var productId = Guid.NewGuid();
        await fixture.SeedStockAsync(productId, quantityOnHand: 10);

        var messageId = Guid.NewGuid();
        var orderId = Guid.NewGuid();
        var lines = new[] { new OrderPlacedLine(productId, 2) };

        await fixture.PublishOrderPlacedAsync(messageId, orderId, "ORD-DLQ-DUP", lines);

        await fixture.ConsumeOutcomeAsync();

        // Same message id, same body: what a publisher whose outbox row survived a broker ack would send again.
        await fixture.PublishOrderPlacedAsync(messageId, orderId, "ORD-DLQ-DUP", lines);

        var canaryId = Guid.NewGuid();

        await fixture.PublishOrderPlacedAsync(
            canaryId, Guid.NewGuid(), "ORD-DLQ-CANARY", [new OrderPlacedLine(productId, 1)]);

        await WaitUntilAsync(
            async () => (await fixture.ReadInboxAsync()).Any(m => m.MessageId == canaryId),
            "the canary should have been processed, which — with serial dispatch — proves the duplicate " +
            "queued before it was settled too");

        (await fixture.DeadLetterCountAsync()).Should().Be(0u,
            "a duplicate is recognised work, not a failure: dead-lettering it would park an already-" +
            "answered message where an operator might replay it and take stock twice");

        var inbox = await fixture.ReadInboxAsync();

        inbox.Should().HaveCount(2,
            "three deliveries produced two inbox rows — the duplicate is not a message, which is the entire " +
            "purpose of keying the inbox on the AMQP message id");

        inbox.Should().ContainSingle(m => m.MessageId == messageId,
            "the original and its redelivery collapse to one row");

        inbox.Should().ContainSingle(m => m.MessageId == canaryId);

        (await fixture.ReadReservationsAsync())
            .Should().HaveCount(2, "one per distinct message, and the duplicate held nothing extra");
    }

    /// <summary>
    /// Parses a dead-lettered body back into the contract, so an assertion can speak about the order
    /// rather than about a string.
    /// </summary>
    private static OrderPlaced Roundtrip(string body) =>
        JsonSerializer.Deserialize<OrderPlaced>(body, StockMessageJson.Options)
        ?? throw new InvalidOperationException($"dead-lettered body did not deserialise: {body}");

    /// <summary>
    /// Polls a condition rather than sleeping a guessed duration, and fails with the caller's reason so a
    /// timeout names what did not happen. Copied from the sibling consumer suite: the three integration
    /// assemblies must not reference each other, and a shared helper would be a fourth thing to keep in
    /// step for one twelve-line method.
    /// </summary>
    private static async Task WaitUntilAsync(Func<Task<bool>> condition, string because)
    {
        var deadline = DateTimeOffset.UtcNow.Add(WaitTimeout);

        while (DateTimeOffset.UtcNow < deadline)
        {
            if (await condition())
            {
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100));
        }

        throw new TimeoutException($"Timed out after {WaitTimeout.TotalSeconds:F0}s: {because}.");
    }
}
