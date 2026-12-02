using AgenticShop.Ordering.Domain;
using AgenticShop.Ordering.Messaging;
using FluentAssertions;

namespace AgenticShop.Ordering.IntegrationTests;

/// <summary>
/// That the dead-letter queue keeps the outcomes Ordering cannot settle, and only those.
/// </summary>
/// <remarks>
/// <para>
/// Before this change every unprocessable delivery was <b>acknowledged</b>: the broker forgot it and the
/// only surviving copy was an Error line in a log. That is a worse loss here than it is in Stock. By the
/// time a <see cref="StockCommitted"/> exists the units have already left Stock's
/// <c>quantity_on_hand</c>, so discarding the outcome leaves goods shipped against an order that stays
/// <c>Pending</c> forever, with nothing on either side saying which order. Nacking with
/// <c>requeue: false</c> moves that from invisible to inspectable.
/// </para>
/// <para>
/// <b>The negative tests are as load-bearing as the positive ones.</b> A nack bolted onto every failure
/// path would pass both positive tests below, and it would be worse than no DLQ at all: a settled order
/// whose message also sits in <c>ordering.stock-outcomes.dlq</c> invites an operator to replay it. The
/// subtlest part of the change is that two branches live inside the same <c>if (order.IsTerminal)</c>
/// block and are split only by the inbox lookup — a redelivery is acknowledged, a <i>different</i> message
/// for a settled order is dead-lettered. <see cref="ARedeliveredOutcomeIsAcknowledgedRatherThanDeadLettered"/>
/// is what protects that split, and it is the reason its assertions are scoped per message id rather than
/// counted across the inbox table: the canary it publishes writes an inbox row of its own.
/// </para>
/// <para>
/// <b>What these tests do not reach, stated rather than implied:</b> of the five paths that now
/// dead-letter, three are exercised directly (malformed, missing order, contradiction) and the negative
/// pair covers two of the three that must stay acknowledged. The double-loss concurrency path and the
/// generic-fault path cannot be provoked deterministically without a seam in the consumer; they are
/// covered by sharing the disposition, and <see cref="EveryOutcomeIsEitherAppliedOrDeadLettered"/> would
/// catch a loss on either but only proves nothing vanished, not that the path ran. Same caveat Stock
/// records for its half.
/// </para>
/// <para>
/// Completion is observed, never slept on: the positive cases wait on
/// <see cref="OrderingMessagingFixture.ConsumeDeadLetterAsync"/>, which fails on timeout rather than
/// passing on absence, and the negative cases prove the work queue drained by ordering (a later distinct
/// message) rather than by a guessed delay.
/// </para>
/// <para>
/// <b>What the dead-letter hop costs, and what it does not.</b> Because the work queue sets an explicit
/// <c>x-dead-letter-routing-key</c>, the delivery arrives on the DLQ named
/// <c>ordering.stock-outcomes.dlq</c> rather than under its original <c>stock.committed</c> key. The
/// original is <i>not</i> lost: the broker records it in the <c>x-death</c> header, alongside the exchange,
/// the queue and the reason, and <see cref="AnOutcomeForAnOrderThatDoesNotExistIsDeadLettered"/> asserts
/// it survives. A dead-lettered outcome is therefore still classifiable as a commit or a rejection — the
/// type is in a header rather than on the delivery.
/// </para>
/// <para>
/// <b>The override is not optional, which is worth stating because removing it looks like a fix.</b> With
/// the default exchange, routing is by queue name. Leaving the original key in place would route the
/// dead-lettered message to a queue called <c>stock.committed</c>, which does not exist, and the broker
/// would drop it — restoring exactly the silent loss this queue exists to prevent. Preserving the key on
/// the delivery itself would need a declared dead-letter exchange instead, which is the topology this
/// increment deliberately did not build (Ordering O21, Stock D17).
/// </para>
/// </remarks>
[Collection("Ordering Messaging")]
public sealed class StockOutcomeDeadLetterTests(OrderingMessagingFixture fixture) : IAsyncLifetime
{
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(30);

    public Task InitializeAsync() => fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    /// <summary>
    /// An outcome for an order that does not exist is kept, not discarded.
    /// </summary>
    /// <remarks>
    /// The order row and the <c>OrderPlaced</c> outbox row commit in one transaction, so an outcome
    /// arriving for a missing order means one of the two writers is broken. Redelivery cannot make the row
    /// appear, so requeueing buys nothing; acknowledging it away destroys the only evidence of <i>which</i>
    /// writer failed. The body in the DLQ names the order id, and the empty inbox says the delivery was
    /// never treated as processed — no key occupied, so a corrected replay of the same id still works.
    /// </remarks>
    [Fact]
    public async Task AnOutcomeForAnOrderThatDoesNotExistIsDeadLettered()
    {
        var productId = Guid.NewGuid();
        var orderId = Guid.NewGuid();
        var messageId = Guid.NewGuid();

        // Deliberately no SeedPendingOrderAsync: the order must not exist when this is consumed.
        await fixture.PublishStockCommittedAsync(
            messageId, orderId, [new StockCommittedLine(productId, 2)]);

        var deadLettered = await fixture.ConsumeDeadLetterAsync();

        deadLettered.MessageId.Should().Be(messageId.ToString(),
            "the AMQP identity has to survive the hop to the dead-letter queue, or whoever inspects this " +
            "cannot tell which outcome it was");

        deadLettered.RoutingKey.Should().Be(StockEventTopology.OutcomeDeadLetterQueue,
            "the work queue declares an explicit x-dead-letter-routing-key, so the delivery is re-routed " +
            "under it and arrives named after the DLQ — the original key survives in x-death, asserted next");

        deadLettered.OriginalRoutingKeys.Should().Contain(StockEventTopology.CommittedRoutingKey,
            "the delivery's own routing key is the DLQ's, but the broker records the original in its " +
            "x-death header — so the event type IS recoverable after the hop, from a header rather than " +
            "from the payload's shape");

        deadLettered.Body.Should().Contain(orderId.ToString(),
            "the surviving body must name the order whose row is missing — that id is the whole point of " +
            "keeping it, since it tells us which of the two writers is broken");

        // The body is the other surviving copy of the event type, and the one an operator reads without
        // decoding headers. A rejection body would have "reason" and "failedProductId" and no "lines".
        deadLettered.Body.Should().Contain("\"lines\"",
            "the surviving body still describes a StockCommitted, so the payload is readable on its own " +
            "even though the event type is also recoverable from the x-death header");

        (await fixture.ReadInboxAsync()).Should().BeEmpty(
            "nothing was processed, so no inbox key may be occupied by a delivery that never settled an " +
            "order — a replay of this message id must still be applicable once the row exists");
    }

    /// <summary>
    /// A body that cannot ever parse is dead-lettered byte for byte.
    /// </summary>
    /// <remarks>
    /// Malformed input is deterministic: redelivery cannot make it parse, so the old ack destroyed the
    /// only copy for no benefit. Asserting the returned body equals what was published is the point of the
    /// exercise — the payload survives intact and replayable. The AMQP message id is asserted separately
    /// because the consumer reads its identity from the payload, which here does not parse: if the broker
    /// did not carry the property across the dead-letter hop, this delivery would arrive with no identity
    /// at all and could not be deduplicated on replay.
    /// </remarks>
    [Fact]
    public async Task AMalformedOutcomeIsDeadLetteredWithItsBodyIntact()
    {
        const string Body = "{ this is not json";

        var messageId = Guid.NewGuid();

        await fixture.PublishRawOutcomeAsync(
            StockEventTopology.CommittedRoutingKey, Body, messageId.ToString());

        var deadLettered = await fixture.ConsumeDeadLetterAsync();

        deadLettered.Body.Should().Be(Body,
            "dead-lettering exists to preserve an undeliverable payload verbatim — a rewritten or truncated " +
            "body restores the loss the ack caused");

        deadLettered.MessageId.Should().Be(messageId.ToString(),
            "the body carries no readable id, so the AMQP property is the only surviving identity and it " +
            "must not be dropped by the hop");

        (await fixture.ReadInboxAsync()).Should().BeEmpty(
            "an unparseable delivery was never processed and must not occupy the inbox key a corrected " +
            "replay of the same message id would otherwise be deduplicated against");
    }

    /// <summary>
    /// The first negative test: a delivery that succeeded leaves nothing in the DLQ.
    /// </summary>
    /// <remarks>
    /// A consumer changed to nack everything would still pass both positive tests above — a poison delivery
    /// and a healthy one both land in the DLQ. This is what distinguishes them. The assertions run after
    /// the order is provably terminal, so the count of zero is a completed fact rather than a race with a
    /// slow consumer, and a healthy settlement parked in the queue would be an invitation to replay it.
    /// </remarks>
    [Fact]
    public async Task ASuccessfulSettlementIsNotDeadLettered()
    {
        var productId = Guid.NewGuid();
        var order = await fixture.SeedPendingOrderAsync(productId, quantity: 2);

        var messageId = Guid.NewGuid();

        await fixture.PublishStockCommittedAsync(
            messageId, order.Id, [new StockCommittedLine(productId, 2)]);

        await WaitUntilAsync(
            async () => (await fixture.ReadOrderAsync(order.Id))!.IsTerminal,
            "the outcome should have settled the order, which means its ack has already happened and any " +
            "dead-letter entry would already exist");

        (await fixture.DeadLetterCountAsync()).Should().Be(0u,
            "a delivery that settled its order must be acknowledged, never dead-lettered — one healthy " +
            "message in the DLQ is an invitation to replay it, and replaying a settlement is how an operator " +
            "comes to believe stock was double-taken");

        var settled = await fixture.ReadOrderAsync(order.Id);

        settled!.Status.Should().Be(OrderStatus.Confirmed,
            "a StockCommitted confirms the order; anything else means the ack and the transition disagree");

        (await fixture.ReadInboxAsync())
            .Should().ContainSingle(m => m.MessageId == messageId,
                "exactly one inbox row for exactly one processed delivery");
    }

    /// <summary>
    /// The second negative test, and the one that guards the <c>alreadyProcessed</c> split.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Inside <c>if (order.IsTerminal)</c> two cases sit adjacent and differ only by whether the inbox
    /// recognises the message id: a redelivery is acknowledged as recognised work, a different message is
    /// dead-lettered as a producer bug. A nack attached to the wrong side of that lookup sends answered work
    /// to the DLQ, which is precisely the state an operator must not be able to replay. Publishing the same
    /// id again after the order settled reproduces the redelivery without needing the broker to lose an ack.
    /// </para>
    /// <para>
    /// Knowing the duplicate was <i>handled</i> cannot come from a delay, nor from its own inbox row, which
    /// already exists. It comes from ordering: the canary is a later distinct message, polled until its
    /// order settles. With <c>prefetchCount: 1</c> and serial dispatch the broker hands over one unacked
    /// delivery at a time, so reaching the canary proves the duplicate ahead of it was settled too.
    /// </para>
    /// <para>
    /// Inbox assertions are scoped <b>per message id</b>, never as a whole-table count: the canary writes an
    /// inbox row of its own and settles an order of its own. This repository has been bitten by that twice.
    /// </para>
    /// </remarks>
    [Fact]
    public async Task ARedeliveredOutcomeIsAcknowledgedRatherThanDeadLettered()
    {
        var productId = Guid.NewGuid();
        var order = await fixture.SeedPendingOrderAsync(productId, quantity: 2);

        var messageId = Guid.NewGuid();
        var lines = new[] { new StockCommittedLine(productId, 2) };

        await fixture.PublishStockCommittedAsync(messageId, order.Id, lines);

        await WaitUntilAsync(
            async () => (await fixture.ReadOrderAsync(order.Id))!.IsTerminal,
            "the first delivery should have settled the order");

        var settled = (await fixture.ReadOrderAsync(order.Id))!;

        // Same message id, same body: what a publisher whose outbox row survived a broker ack sends again.
        await fixture.PublishStockCommittedAsync(messageId, order.Id, lines);

        await PublishCanaryAndWaitAsync();

        (await fixture.DeadLetterCountAsync()).Should().Be(0u,
            "a redelivery is recognised work, not a failure: dead-lettering it parks an already-settled " +
            "order's outcome where an operator might replay it");

        var after = await fixture.ReadOrderAsync(order.Id);

        after!.UpdatedAtUtc.Should().Be(settled.UpdatedAtUtc,
            "the duplicate must not even touch the timestamp — an update here means the terminal branch " +
            "applied the outcome a second time instead of acknowledging it");

        var inbox = await fixture.ReadInboxAsync();

        inbox.Should().ContainSingle(m => m.MessageId == messageId,
            "two deliveries of one message id collapse to one inbox row, which is the entire purpose of " +
            "keying the inbox on the message id");
    }

    /// <summary>
    /// The conservation law: every outcome published is either applied or kept.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Four messages go in: two valid settlements for separately seeded orders, one malformed body and one
    /// outcome for an order that does not exist. Then the canary adds a fifth message and a fifth
    /// disposition of its own. <c>inbox.Count + DeadLetterCountAsync()</c> must equal that total, because
    /// the sum is the invariant that actually matters — <b>nothing vanished</b>. Any path that acknowledges
    /// without applying and without dead-lettering drops a message out of both sides and leaves the sum
    /// short, which is the regression this test exists to catch.
    /// </para>
    /// <para>
    /// The <i>split</i> — three inbox rows, two dead letters — is pinnable only because nothing here races.
    /// This test is sequential and deterministic: one message at a time, prefetch 1, serial dispatch, and
    /// every completion observed before the next publish. Under a real race the exact counts would be
    /// meaningless and §6's rule applies instead (assert inequalities, never exact counts). Here the script
    /// fixes the outcome, so asserting it is strictly more informative than asserting the sum alone.
    /// </para>
    /// </remarks>
    [Fact]
    public async Task EveryOutcomeIsEitherAppliedOrDeadLettered()
    {
        var firstProduct = Guid.NewGuid();
        var secondProduct = Guid.NewGuid();

        var firstOrder = await fixture.SeedPendingOrderAsync(firstProduct, quantity: 2);
        var secondOrder = await fixture.SeedPendingOrderAsync(secondProduct, quantity: 3);

        var firstMessageId = Guid.NewGuid();
        var secondMessageId = Guid.NewGuid();
        var malformedMessageId = Guid.NewGuid();
        var missingOrderMessageId = Guid.NewGuid();

        await fixture.PublishStockCommittedAsync(
            firstMessageId, firstOrder.Id, [new StockCommittedLine(firstProduct, 2)]);
        await fixture.PublishStockCommittedAsync(
            secondMessageId, secondOrder.Id, [new StockCommittedLine(secondProduct, 3)]);
        await fixture.PublishRawOutcomeAsync(
            StockEventTopology.CommittedRoutingKey, "{ this is not json", malformedMessageId.ToString());
        await fixture.PublishStockCommittedAsync(
            missingOrderMessageId, Guid.NewGuid(), [new StockCommittedLine(Guid.NewGuid(), 1)]);

        await WaitUntilAsync(
            async () => (await fixture.ReadOrderAsync(firstOrder.Id))!.IsTerminal
                      && (await fixture.ReadOrderAsync(secondOrder.Id))!.IsTerminal,
            "both seeded orders should have settled, which drains the four deliveries queued ahead of the " +
            "canary");

        // Fifth message, and its own disposition: applied. With serial dispatch it also proves the four
        // ahead of it are settled, so the counts below are finished facts rather than a mid-flight read.
        await PublishCanaryAndWaitAsync();

        var inbox = await fixture.ReadInboxAsync();
        var deadLetters = await fixture.DeadLetterCountAsync();

        (inbox.Count + (int)deadLetters).Should().Be(5,
            "five messages were published and every one of them must be either applied or kept — a " +
            "delivery that disappears from both sides is the silent loss this consumer used to have by " +
            "default, and the sum is what catches it whatever the split turns out to be");

        inbox.Should().HaveCount(3,
            "three deliveries settled an order: the two valid outcomes and the canary. Deterministic and " +
            "sequential, so the exact number is meaningful here");

        ((int)deadLetters).Should().Be(2,
            "exactly the malformed body and the outcome for a nonexistent order reached the dead-letter " +
            "queue, and no healthy delivery came with them");
    }

    /// <summary>
    /// Settles a throwaway order and waits for it, which proves every delivery published before this one
    /// has been processed. Cheaper and more reliable than sleeping. Copied from
    /// <c>StockOutcomeConsumerTests</c> rather than shared: the integration assemblies must not reference
    /// each other, and a helper pulled into a common file would be a fourth thing to keep in step.
    /// </summary>
    private async Task PublishCanaryAndWaitAsync()
    {
        var canaryProduct = Guid.NewGuid();
        var canary = await fixture.SeedPendingOrderAsync(canaryProduct, quantity: 1);

        await fixture.PublishStockCommittedAsync(
            Guid.NewGuid(), canary.Id, [new StockCommittedLine(canaryProduct, 1)]);

        await WaitUntilAsync(
            async () => (await fixture.ReadOrderAsync(canary.Id))!.IsTerminal,
            "the canary outcome should have settled, which with prefetch 1 and serial dispatch means every " +
            "delivery published before it was processed too");
    }

    /// <summary>
    /// Polls a condition rather than sleeping a guessed duration. Fails with the caller's reason, so a
    /// timeout names what did not happen instead of only that something did not.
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
