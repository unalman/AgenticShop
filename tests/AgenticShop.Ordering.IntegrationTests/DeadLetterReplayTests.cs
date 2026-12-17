using System.Net;
using System.Text;
using System.Text.Json;
using AgenticShop.Ordering.Domain;
using AgenticShop.Ordering.Messaging;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using RabbitMQ.Client;

using System.Net.Http.Headers;

namespace AgenticShop.Ordering.IntegrationTests;

/// <summary>
/// The replay worker: what it moves back to the origin, what it leaves in the dead-letter queue, and
/// which counter actually bounds the attempts.
/// </summary>
/// <remarks>
/// <para>
/// O21 stopped outcomes being discarded; this loop is what advances them. Its interesting behaviour is
/// all conditional — replay only when there is an origin, under the attempt limit and older than the
/// minimum age — so the negative branches carry as much weight as the positive one, and each is pinned by
/// a measurement rather than by reading the code.
/// </para>
/// <para>
/// <b>The non-vacuity rule that governs every "it was NOT replayed" test here.</b> A skipped delivery
/// surviving in the dead-letter queue is also exactly what a worker that never ran produces, so on its
/// own the assertion passes against a host with no loop at all. Each negative test therefore injects a
/// second, <i>eligible</i> message alongside the skipped one and waits on that message's observable
/// effect — its inbox row, or for the attempt-limit test a count-bearing return to the queue (see its
/// remarks). The collection's own host runs <c>StockOutcomeConsumer</c> against the same
/// database, so the canary's row is proof the pass ran and the skipped message stayed. Dead letters are
/// unordered relative to each other, hence per-message-id assertions everywhere: a whole-table inbox count
/// would be a race, not an invariant.
/// </para>
/// <para>
/// <b>Two measurements made false by a real broker shape these tests</b> (taken once under Stock's D18,
/// on the same broker version). First, <c>x-death.count</c> does <i>not</i> increment across a manual
/// republish — after a replay and a second real dead-lettering it stayed at 1 while <c>time</c> did
/// update — so the broker's count cannot bound attempts and the worker owns <c>x-replay-count</c> instead;
/// <see cref="AReplayIncrementsTheWorkerCountAndNotTheBrokersCount"/> pins both numbers so nobody silently
/// re-adopts the wrong counter. Second, the broker <i>replaces</i> a crafted <c>x-death</c> entry whose
/// <c>queue</c> does not match the queue being dead-lettered from, so only that test triggers a real
/// dead-lettering, and it asserts on the surviving header plus the broker's own resulting entry, never on
/// crafted values.
/// </para>
/// <para>
/// <b>How a skipped delivery is proven skipped, and what does not prove it.</b> Never by the dead-letter
/// queue's depth: a worker that never started leaves an injected message sitting exactly where a rotating
/// one does. Liveness comes from an <i>eligible canary's inbox row</i>, which is the only row the batch can
/// produce because every other message is ineligible under the specific bound under test. Keeping those
/// dispositions different is what makes rows attributable, because dead letters are unordered relative to
/// each other and the worker holds its own unacked take — while it runs, neither an external
/// <c>BasicGet</c> nor a pushed consumer can read that message at all. Preservation itself is therefore
/// pinned by <see cref="ARotationPreservesTheMessageAndItsHeadersAcrossPasses"/>, which performs the
/// rotation sequence directly instead of racing the loop for it.
/// </para>
/// <para>
/// Ordering's canaries differ from Stock's in kind rather than in name. There is no inventory table here
/// to make a message eligible-but-unsatisfiable, so a canary is a valid <c>StockCommitted</c> for a seeded
/// <c>Pending</c> order: replaying it settles that order and writes the awaited inbox row, and no other
/// message in the batch can produce that row because each has its own order id. The absent order is used
/// the other way round in the attempt-limit test, where the consumer's missing-order path is what returns
/// the probe to the queue carrying the worker's count.
/// </para>
/// <para>
/// Every host here sets <c>Replay:IntervalSeconds=1</c> against the shipped 30, and its own bounds — the
/// appsettings defaults (30 / 3 / 60) would make any of this untestable inside a timeout.
/// </para>
/// </remarks>
[Collection("Ordering Messaging")]
public sealed class DeadLetterReplayTests(OrderingMessagingFixture fixture) : IAsyncLifetime
{
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Old enough that no MinAge in any test here can consider a delivery young.</summary>
    private static readonly DateTimeOffset LongAgo = DateTimeOffset.UtcNow.AddDays(-1);

    public Task InitializeAsync() => fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    /// <summary>
    /// The happy path, and the reason the original message id is load-bearing.
    /// </summary>
    /// <remarks>
    /// No canary is needed: the awaited inbox row is itself the observable effect of a pass having run.
    /// The DLQ emptying is the same fact seen from the broker.
    /// <para>
    /// <b>Why asserting the <i>original</i> id matters:</b> the consumer's inbox keys on the AMQP
    /// <c>MessageId</c>. If the replay regenerated one, this test would still see an inbox row and a
    /// confirmed order — and an outcome applied twice would settle work Stock had already done once. The
    /// id assertion is what distinguishes "replayed" from "re-published".
    /// </para>
    /// </remarks>
    [Fact]
    public async Task AReplayedDeliveryIsProcessedUnderItsOriginalMessageId()
    {
        var productId = Guid.NewGuid();
        var order = await fixture.SeedPendingOrderAsync(productId, quantity: 2);

        var messageId = Guid.NewGuid();

        var payload = new StockCommitted(
            messageId,
            order.Id,
            DateTimeOffset.UtcNow,
            [new StockCommittedLine(productId, 2)]);

        await using var factory = BuildReplayHost(minAgeSeconds: 0, maxAttempts: 5);

        // Injected directly into the DLQ with a crafted x-death naming the real origin, so the worker
        // has somewhere to replay to. Nothing here triggers a further dead-lettering, so the crafted
        // entry survives to be read — see the note on OrderingMessagingFixture.InjectDeadLetterAsync.
        await fixture.InjectDeadLetterAsync(
            JsonSerializer.Serialize(payload, OrderPlaced.JsonOptions),
            messageId.ToString(),
            StockEventTopology.StockExchange,
            StockEventTopology.CommittedRoutingKey,
            deathTime: LongAgo);

        factory.CreateClient();

        await WaitUntilAsync(async () => (await fixture.ReadInboxAsync())
                .Any(m => m.MessageId == messageId),
            "the replay worker should have moved the delivery back to agenticshop.stock/stock.committed " +
            "and the collection's consumer should have processed it under its original message id");

        var settled = await fixture.ReadOrderAsync(order.Id);

        settled.Should().NotBeNull();
        settled!.Status.Should().Be(OrderStatus.Confirmed,
            "the consumer commits and writes the inbox row in one transaction, so a replay that worked " +
            "left a Confirmed order and nothing else");

        settled.UpdatedAtUtc.Should().NotBeNull(
            "settlement is a state change, and the timestamp is what distinguishes a settled order from " +
            "one that was written terminal");

        (await fixture.DeadLetterCountAsync()).Should().Be(0u,
            "a replay is acknowledged only after the broker accepted the republish, so the dead-letter " +
            "copy must be gone — one left behind invites a second replay of settled work");
    }

    /// <summary>
    /// <b>The measurement-pinning test.</b> Which counter increments after a real round trip, and which
    /// does not.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A malformed body with a valid origin is injected, the worker replays it, and the consumer — unable
    /// to parse it — nacks it for real, so it comes back to the DLQ through the broker's own
    /// dead-lettering. That makes this the one test where a crafted <c>x-death</c> is overwritten, which
    /// is why the assertions below are on the two counters rather than on anything injected.
    /// </para>
    /// <para>
    /// <b>These two numbers are measured, not inferred, and they contradict the obvious design.</b>
    /// Against a real RabbitMQ 4, <c>x-death.count</c> stayed at <b>1</b> across a manual republish and a
    /// second dead-lettering while <c>x-death.time</c> did update. So the broker's count is a record of
    /// how many times <i>this queue</i> rejected the message in one continuous life, not a bound on
    /// replays — a limit read from it would never fire and the loop would replay a poison delivery
    /// forever. The attempt counter is therefore <c>x-replay-count</c>, which the worker owns, increments
    /// on each replay and preserves across rotation. Asserting <b>both</b> values is the point: if anyone
    /// "fixes" the worker back to <c>x-death.count</c>, or assumes the broker starts counting and deletes
    /// the header, this test fails rather than leaving an unbounded replay loop in production.
    /// </para>
    /// </remarks>
    [Fact]
    public async Task AReplayIncrementsTheWorkerCountAndNotTheBrokersCount()
    {
        var messageId = Guid.NewGuid().ToString();

        await using var factory = BuildReplayHost(minAgeSeconds: 0, maxAttempts: 5);

        await fixture.InjectDeadLetterAsync(
            "{ not json",
            messageId,
            StockEventTopology.StockExchange,
            StockEventTopology.CommittedRoutingKey,
            deathTime: LongAgo);

        factory.CreateClient();

        var back = await fixture.ConsumeDeadLetterWithHeadersAsync();

        back.Body.Should().Be("{ not json",
            "the poison delivery survived the replay, the failed parse and the dead-lettering intact");

        back.MessageId.Should().Be(messageId,
            "the identity travels with the delivery, or the operator reading the DLQ cannot tell which " +
            "message keeps failing");

        ReadLong(back.Headers!, ReplayCountHeader).Should().Be(1L,
            "the worker owns the attempt counter and incremented it on the way out — measured: this is " +
            "the only header that grows, because the broker's does not survive a manual republish");

        var deaths = ReadDeathEntries(back.Headers);

        deaths.Should().HaveCountGreaterThanOrEqualTo(1,
            "the consumer's nack produced a real broker-written x-death");

        ReadLong(deaths[0], "count").Should().Be(1L,
            "measured against a real broker: x-death.count stays at 1 across a manual republish and a " +
            "second dead-lettering, so it is NOT the attempt counter and the worker must not bound on it");
    }

    /// <summary>
    /// The attempt limit fires, and fires on the worker's counter.
    /// </summary>
    /// <remarks>
    /// A delivery already at the limit is rotated, never replayed: without this bound a poison message
    /// whose body can never parse cycles between the dead-letter queue and the outcome queue forever,
    /// spending a publish and a nack per pass.
    /// <para>
    /// <b>Liveness here is a count-bearing copy appearing in the queue, not an inbox row.</b> The probe
    /// is injected first and without a count, so while it sits at the queue head the predicate below is
    /// false; it can only turn true once the worker has replayed the probe off the head. The probe names
    /// an order that does not exist, so the collection's consumer dead-letters it straight back — the
    /// replay path's own round trip is what puts a worker-written count in this queue. Depth alone cannot
    /// serve: a rotation republishes a byte-identical copy, so an unstarted loop leaves the same number.
    /// The exhausted delivery's inbox row staying absent is then bounded by evidence rather than by hope.
    /// </para>
    /// </remarks>
    [Fact]
    public async Task ADeliveryAtTheReplayLimitIsRotatedNotReplayed()
    {
        const int MaxAttempts = 2;

        var probeId = Guid.NewGuid();
        var exhaustedId = Guid.NewGuid();

        await using var factory = BuildReplayHost(minAgeSeconds: 0, maxAttempts: MaxAttempts);

        // The liveness probe first, so the worker takes it before the message under test. Injected with
        // no count at all, so a count appearing on it is the worker's writing. It names an order that does
        // not exist, so the consumer cannot settle it and dead-letters it back rather than leaving it
        // consumed — which is what makes this signal observable in the queue at all.
        await fixture.InjectDeadLetterAsync(
            BodyFor(probeId, Guid.NewGuid(), [new StockCommittedLine(Guid.NewGuid(), 1)]),
            probeId.ToString(),
            StockEventTopology.StockExchange,
            StockEventTopology.CommittedRoutingKey,
            deathTime: LongAgo);

        // Already at the limit, and for a seeded order so that a leak past the bound would be visible as
        // a settled order rather than only as a missing inbox row.
        var exhaustedOrder = await fixture.SeedPendingOrderAsync(Guid.NewGuid(), quantity: 1);

        await fixture.InjectDeadLetterAsync(
            BodyFor(exhaustedId, exhaustedOrder.Id, [new StockCommittedLine(Guid.NewGuid(), 1)]),
            exhaustedId.ToString(),
            StockEventTopology.StockExchange,
            StockEventTopology.CommittedRoutingKey,
            deathTime: LongAgo,
            replayCount: MaxAttempts);

        factory.CreateClient();

        await WaitUntilAsync(
            async () => await AnyCountBearingCopyAsync(countGreaterThan: 0),
            "the probe should come back to the dead-letter queue carrying an x-replay-count, which nothing " +
            "but the worker's replay path writes — it was injected without one");

        (await fixture.ReadInboxAsync()).Should().NotContain(m => m.MessageId == exhaustedId,
            "a delivery at the attempt limit must never be offered again — without the bound a poison " +
            "message cycles publish/nack forever");

        var stillStranded = await fixture.ReadOrderAsync(exhaustedOrder.Id);

        stillStranded.Should().NotBeNull();
        stillStranded!.Status.Should().Be(OrderStatus.Pending,
            "the bounded delivery was never offered to the consumer, so the order it would have settled " +
            "is exactly as it was left — the bound protects the order as well as the broker");

        await StopWorkerAsync(factory);
    }

    /// <summary>
    /// Whether any dead-lettered delivery currently carries a replay count above <paramref name="countGreaterThan"/>.
    /// </summary>
    /// <remarks>
    /// Takes with <c>autoAck: false</c> and closes the channel without acking, so the read does not consume
    /// what it found. The probe is injected first and without a count, so while it sits at the head this
    /// returns false; a true result means the worker has moved the probe off the head — replayed it —
    /// which is the liveness signal the caller waits on.
    /// </remarks>
    private async Task<bool> AnyCountBearingCopyAsync(int countGreaterThan)
    {
        var found = false;

        await fixture.WithChannelAsync(async channel =>
        {
            var delivery = await channel.BasicGetAsync(
                StockEventTopology.OutcomeDeadLetterQueue,
                autoAck: false);

            if (delivery?.BasicProperties.Headers is null
                || !delivery.BasicProperties.Headers.TryGetValue(ReplayCountHeader, out var raw)
                || raw is null)
            {
                return;
            }

            found = Convert.ToInt64(raw) > countGreaterThan;
        });

        return found;
    }

    /// <summary>
    /// The minimum-age bound fires, and it fires because the timestamp was decoded correctly.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Too-young deliveries wait: a transient condition — a broker restart, a consumer still reconnecting
    /// — may clear on its own, and replaying immediately spends an attempt finding that out.
    /// </para>
    /// <para>
    /// <b>This is the test that would have caught the <c>AmqpTimestamp</c> bug.</b> Measured against a
    /// real broker, <c>x-death.time</c> arrives as <c>AmqpTimestamp</c>, not <c>DateTime</c>. A parse that
    /// matched only <c>DateTime</c> yielded <see cref="DateTimeOffset.MinValue"/>, which made every
    /// delivery look infinitely old, so the age bound was silently dead: a fresh poison delivery was
    /// replayed on every pass until it hit the attempt limit. With <c>MinAgeSeconds=3600</c> and a
    /// <c>deathTime</c> of now, that bug shows up immediately as this test failing — the young delivery
    /// would be replayed and would grow an inbox row.
    /// </para>
    /// <para>
    /// <b>Liveness is a replayed canary's inbox row.</b> The queue's depth cannot serve — an unstarted
    /// worker leaves an injected message exactly where a rotating one does. So the paired delivery is a
    /// commit for a different seeded order, eligible on both bounds, which the consumer settles and whose
    /// row therefore proves passes ran. The young delivery is ineligible by construction — its order has
    /// its own distinct id, so its row cannot be the canary's — and its order staying <c>Pending</c> is
    /// the same fact from the domain side.
    /// </para>
    /// </remarks>
    [Fact]
    public async Task ADeliveryYoungerThanTheMinimumAgeIsRotatedNotReplayed()
    {
        const int MaxAttempts = 3;

        var canaryOrder = await fixture.SeedPendingOrderAsync(Guid.NewGuid(), quantity: 1);
        var youngOrder = await fixture.SeedPendingOrderAsync(Guid.NewGuid(), quantity: 1);

        var canaryId = Guid.NewGuid();
        var youngId = Guid.NewGuid();

        // One hour of minimum age, so a delivery stamped now is unambiguously too young.
        await using var factory = BuildReplayHost(minAgeSeconds: 3600, maxAttempts: MaxAttempts);

        // The liveness probe: eligible on both bounds, injected first so the worker takes it before the
        // subject. Its inbox row cannot be self-generated because this host's MinAgeSeconds excludes
        // anything stamped now — only an aged message can be replayed at all.
        await fixture.InjectDeadLetterAsync(
            BodyFor(canaryId, canaryOrder.Id, [new StockCommittedLine(Guid.NewGuid(), 1)]),
            canaryId.ToString(),
            StockEventTopology.StockExchange,
            StockEventTopology.CommittedRoutingKey,
            deathTime: LongAgo);

        await fixture.InjectDeadLetterAsync(
            BodyFor(youngId, youngOrder.Id, [new StockCommittedLine(Guid.NewGuid(), 1)]),
            youngId.ToString(),
            StockEventTopology.StockExchange,
            StockEventTopology.CommittedRoutingKey,
            deathTime: DateTimeOffset.UtcNow);

        factory.CreateClient();

        await WaitForCanaryAsync(canaryId);

        var inbox = await fixture.ReadInboxAsync();

        inbox.Should().ContainSingle(m => m.MessageId == canaryId,
            "exactly one inbox row, for the aged probe — proof a pass ran and evaluated the young message " +
            "sitting behind it");

        inbox.Should().NotContain(m => m.MessageId == youngId,
            "an un-aged delivery must not reach the consumer — had x-death.time been parsed as a DateTime " +
            "only it would have read as infinitely old and this row would exist");

        var untouched = await fixture.ReadOrderAsync(youngOrder.Id);

        untouched.Should().NotBeNull();
        untouched!.Status.Should().Be(OrderStatus.Pending,
            "the young outcome was never offered, so the order it answers is still stranded");
        untouched.UpdatedAtUtc.Should().BeNull(
            "no state change happened at all, which a timestamp distinguishes from a settlement that " +
            "happened to land at the same instant");

        await StopWorkerAsync(factory);
    }

    /// <summary>
    /// Rotation is a preservation mechanism, not a parking lot that slowly rewrites the message.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Pins the fourth measurement: republishing to the DLQ via the default exchange and acking the
    /// original keeps the message present and every header verbatim. Run over several passes deliberately
    /// — one pass cannot distinguish "unchanged" from "rewritten once", whereas a rotation that crept the
    /// count or lost the timestamp shows up by the third.
    /// </para>
    /// <para>
    /// <b>The worker is never started here, and that is the point.</b> A running worker holds its own
    /// <c>BasicGet(autoAck: false)</c> result, so while it lives the delivery it took cannot be read by
    /// anyone else; and stopping it does not return the message, because disposing a
    /// <c>WebApplicationFactory</c> child leaves the shared host's channel open (measured under Stock's
    /// D18, where depth stayed at zero for the full timeout after disposal). So this test proves the
    /// mechanism rather than the loop: it performs exactly the rotation the worker performs — publish to
    /// the dead-letter queue through the default exchange with the headers unchanged, then ack the
    /// original — and asserts the message and all its headers survived. The worker's own repeated passes
    /// are covered by the two bound tests, which assert the effect they can observe: no inbox row for the
    /// skipped id. That gap is recorded, not closed.
    /// </para>
    /// </remarks>
    [Fact]
    public async Task ARotationPreservesTheMessageAndItsHeadersAcrossPasses()
    {
        var productId = Guid.NewGuid();
        var order = await fixture.SeedPendingOrderAsync(productId, quantity: 1);

        // Whole seconds: AmqpTimestamp carries second resolution, so a sub-second value would assert on
        // precision the broker cannot deliver.
        var deathTime = DateTimeOffset.UtcNow.AddMinutes(-10).ToUnixTimeSeconds();
        var deathTimeUtc = DateTimeOffset.FromUnixTimeSeconds(deathTime);

        const long OriginalCount = 2;

        var survivorId = Guid.NewGuid();

        await fixture.InjectDeadLetterAsync(
            BodyFor(survivorId, order.Id, [new StockCommittedLine(productId, 1)]),
            survivorId.ToString(),
            StockEventTopology.StockExchange,
            StockEventTopology.CommittedRoutingKey,
            deathTimeUtc,
            replayCount: OriginalCount);

        (await fixture.DeadLetterCountAsync()).Should().Be(1u,
            "the delivery should be sitting in the dead-letter queue before anything rotates it, which is " +
            "what makes the comparison afterwards mean something");

        // Three rotations, each one the worker's own sequence: take unacked, republish with headers
        // unchanged, ack the original.
        for (var pass = 1; pass <= 3; pass++)
        {
            await RotateDeadLetterOnceAsync();

            (await fixture.DeadLetterCountAsync()).Should().Be(1u,
                $"after {pass} rotation(s) the queue holds exactly one delivery again — publish-before-ack " +
                "means depth returns to its previous value instead of doubling or draining");
        }

        var survivor = await ReadDeadLetterWithoutConsumingAsync();

        survivor.MessageId.Should().Be(survivorId.ToString(),
            "identity is what makes a preserved message actionable years later");

        survivor.Headers.Should().NotBeNull();
        ReadLong(survivor.Headers!, ReplayCountHeader).Should().Be(OriginalCount,
            "three rotations changed nothing: rotation passes no count, so the limit stays where the " +
            "worker left it instead of creeping toward it on its own");

        var deaths = ReadDeathEntries(survivor.Headers!);
        deaths.Should().HaveCount(1, "the entry is untouched because no real dead-lettering followed");
        ReadTimestampSeconds(deaths[0], "time").Should().Be(deathTime,
            "the dead-lettering time survives rotation verbatim, so the age bound keeps reading the " +
            "original failure rather than the last rotation");
        ReadText(deaths[0], "queue").Should().Be(StockEventTopology.OutcomeDeadLetterQueue);
        ReadText(deaths[0], "exchange").Should().Be(StockEventTopology.StockExchange);

        survivor.Body.Should().StartWith("{\"",
            "the payload survived every rotation byte for byte");
    }

    /// <summary>
    /// A delivery with no origin is kept, not guessed at.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Nothing in the message says where it came from, so the only safe dispositions are discarding it or
    /// preserving it, and the worker preserves it: guessing an exchange could re-offer an outcome that
    /// never existed and settle an order against stock nobody held. The Error log is the signal that
    /// something wrote here by a route other than dead-lettering; what is assertable is that the consumer
    /// never saw it.
    /// </para>
    /// <para>
    /// Published raw rather than through
    /// <see cref="OrderingMessagingFixture.InjectDeadLetterAsync"/>, because that helper always crafts an
    /// <c>x-death</c> and this test needs its absence.
    /// </para>
    /// <para>
    /// <b>Liveness is a replayed canary's inbox row.</b> The queue's depth cannot serve: a worker that
    /// never started leaves an injected message exactly where a rotating one does. So the paired message is
    /// an eligible commit for its own seeded order, whose row proves passes ran; the orphan's own row
    /// staying absent — and its order staying <c>Pending</c> — then means rotation rather than idleness.
    /// </para>
    /// </remarks>
    [Fact]
    public async Task AMissingXDeathHeaderIsRotatedNotReplayed()
    {
        const int MaxAttempts = 2;

        var canaryOrder = await fixture.SeedPendingOrderAsync(Guid.NewGuid(), quantity: 1);
        var orphanOrder = await fixture.SeedPendingOrderAsync(Guid.NewGuid(), quantity: 1);

        var orphanId = Guid.NewGuid();
        var canaryId = Guid.NewGuid();

        await using var factory = BuildReplayHost(minAgeSeconds: 0, maxAttempts: MaxAttempts);

        // The liveness probe first, so the worker takes it before the orphan. Its inbox row cannot appear
        // without a replay, and a replay only happens when this host's pass moves the message out of the
        // dead-letter queue.
        await fixture.InjectDeadLetterAsync(
            BodyFor(canaryId, canaryOrder.Id, [new StockCommittedLine(Guid.NewGuid(), 1)]),
            canaryId.ToString(),
            StockEventTopology.StockExchange,
            StockEventTopology.CommittedRoutingKey,
            deathTime: LongAgo);

        await PublishToDeadLetterQueueDirectlyAsync(
            BodyFor(orphanId, orphanOrder.Id, [new StockCommittedLine(Guid.NewGuid(), 1)]),
            orphanId.ToString());

        factory.CreateClient();

        await WaitForCanaryAsync(canaryId);

        (await fixture.ReadInboxAsync()).Should().NotContain(m => m.MessageId == orphanId,
            "a delivery with no origin must never reach the consumer — there is nowhere known to replay it " +
            "to, and guessing one could settle an order no outcome ever answered");

        var orphanStillStranded = await fixture.ReadOrderAsync(orphanOrder.Id);

        orphanStillStranded.Should().NotBeNull();
        orphanStillStranded!.Status.Should().Be(OrderStatus.Pending,
            "nothing consumed the orphan, so the order its body names is untouched");

        await StopWorkerAsync(factory);
    }

    /// <summary>
    /// A broker outage costs a replay pass, not the API.
    /// </summary>
    /// <remarks>
    /// Pins the property Stock's publisher safety suite asserts for its own loop: an exception escaping
    /// <c>ExecuteAsync</c> stops the host by default, so the failure mode is not "replays are late" but
    /// "a broker outage took down a service that can still accept placements and serve every read it
    /// owns". Ordering's publisher suite does not yet assert this property — the asymmetric guard
    /// recorded in <c>docs/KNOWN-ISSUES.md</c> — so this is the first test in this assembly to pin it.
    /// Copy rather than shared base class, because the three integration assemblies must not reference
    /// each other.
    /// </remarks>
    [Fact]
    public async Task AnUnreachableBrokerDoesNotStopTheReplayHost()
    {
        await using var factory = new OrderingApiFactory(
            fixture.ConnectionString,
            services => services.AddHostedService<DeadLetterReplay>(),
            brokerUrl: "amqp://guest:guest@rabbitmq.invalid:5672/");

        using var client = factory.CreateClient();

        // Reading an order needs a signed-in user now; the token is what lets the probe below
        // reach the database instead of stopping at the authorization middleware.
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", TestTokens.Mint());

        // Non-vacuity: "the host still answers" passes just as happily if the worker was never
        // registered, because then nothing ever threw.
        factory.Services
            .GetServices<IHostedService>()
            .Should()
            .Contain(service => service.GetType() == typeof(DeadLetterReplay),
                "the property under test is what the replay loop does when it cannot connect, so it has " +
                "to be in the host for this test to exercise anything");

        await Task.Delay(TimeSpan.FromSeconds(3));

        var health = await client.GetAsync("/health");

        health.StatusCode.Should().Be(HttpStatusCode.OK,
            "a broker outage must not make Ordering report itself down; /health checks only the database " +
            "this service owns, and the worker's failure is contained inside its own loop");

        // A read that reaches the database, so "up" is not satisfied by middleware that never touches
        // the parts a stopped host would have broken.
        var missing = await client.GetAsync($"/api/v1/orders/{Guid.NewGuid()}");

        missing.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    // ---------------------------------------------------------------------------------------------
    // Host construction
    // ---------------------------------------------------------------------------------------------

    /// <remarks>
    /// A host running only the replay worker against the collection's reachable broker.
    /// </remarks>
    /// <remarks>
    /// <para>
    /// <see cref="OrderingApiFactory"/> removes all three messaging loops before invoking this callback,
    /// so the one added back is exactly this one; the collection's own host supplies the consumer that
    /// processes a replayed delivery. Configuration is applied via <c>WithWebHostBuilder</c> so each test
    /// chooses its own bounds — the shipped appsettings values (30 / 3 / 60) are production defaults, not
    /// test ones.
    /// </para>
    /// <para>
    /// <b>The worker must be handed to the factory's <c>configureServices</c> callback, not added with
    /// <c>AddHostedService</c> on <c>factory.Services</c> after construction.</b> The callback runs inside
    /// <c>ConfigureWebHost</c>, which the host executes during <c>CreateClient()</c>; a service added
    /// afterwards lands in a disposable provider that the running host never reads, so the loop silently
    /// does not run and every assertion degenerates into "nothing happened". Measured under Stock's D18.
    /// </para>
    /// <para>
    /// <b><c>WithWebHostBuilder</c> returns a new factory and the original must not be used.</b> The
    /// configuration override applies to the returned instance only; discarding it leaves a host running
    /// the shipped 30-second interval and 60-second minimum age, which makes every test here time out
    /// rather than fail. That mistake cost a full suite of minutes-long runs before it was corrected.
    /// </para>
    /// </remarks>
    private WebApplicationFactory<Program> BuildReplayHost(int minAgeSeconds, int maxAttempts) =>
        new OrderingApiFactory(
                fixture.ConnectionString,
                services => services.AddHostedService<DeadLetterReplay>(),
                brokerUrl: fixture.BrokerUrl)
            .WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Replay:IntervalSeconds"] = "1",
                    ["Replay:MaxAttempts"] = maxAttempts.ToString(),
                    ["Replay:MinAgeSeconds"] = minAgeSeconds.ToString()
                })));

    /// <summary>
    /// Builds a valid <see cref="StockCommitted"/> body, byte-compatible with what Stock's outbox sends.
    /// </summary>
    private static string BodyFor(Guid messageId, Guid orderId, IReadOnlyList<StockCommittedLine> lines)
        => JsonSerializer.Serialize(
            new StockCommitted(messageId, orderId, DateTimeOffset.UtcNow, lines),
            OrderPlaced.JsonOptions);

    /// <summary>
    /// Publishes straight to the dead-letter queue with no <c>x-death</c> at all.
    /// </summary>
    /// <remarks>
    /// Not expressed through <see cref="OrderingMessagingFixture.InjectDeadLetterAsync"/>, which always
    /// crafts the header — and adding an opt-out flag to it would change an existing member's signature,
    /// which is out of scope. Local for the same reason the helpers are copied per assembly.
    /// </remarks>
    private async Task PublishToDeadLetterQueueDirectlyAsync(string body, string messageId)
        => await fixture.WithChannelAsync(async channel => await channel.BasicPublishAsync(
            exchange: "",
            routingKey: StockEventTopology.OutcomeDeadLetterQueue,
            mandatory: true,
            basicProperties: new BasicProperties
            {
                MessageId = messageId,
                ContentType = "application/json",
                DeliveryMode = DeliveryModes.Persistent
            },
            body: Encoding.UTF8.GetBytes(body)));

    // ---------------------------------------------------------------------------------------------
    // Waiting and reading
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// Waits for the eligible canary's inbox row.
    /// </summary>
    /// <remarks>
    /// The canary is injected <i>before</i> the message under test, and the worker reads from the queue
    /// head, so the canary's appearance proves a pass ran and reached the queue at all. Without it,
    /// "nothing happened downstream" is indistinguishable from "the worker never started". Only sound when
    /// the two messages have <b>different dispositions</b> — one replayed, one not — because otherwise an
    /// inbox row cannot be attributed to a particular id: dead letters are unordered relative to each
    /// other.
    /// </remarks>
    private async Task WaitForCanaryAsync(Guid canaryId) => await WaitUntilAsync(
        async () => (await fixture.ReadInboxAsync()).Any(m => m.MessageId == canaryId),
        "the eligible canary should have been replayed and processed, which is what proves the pass ran " +
        "and therefore that the message under test was skipped rather than merely left untouched");

    /// <summary>
    /// Performs exactly one rotation, in the order the worker uses.
    /// </summary>
    /// <remarks>
    /// Take with <c>autoAck: false</c>, republish to the dead-letter queue through the default exchange
    /// with the headers unchanged, ack the original — the body of <c>DeadLetterReplay.RotateAsync</c>,
    /// reproduced here rather than reached through the loop, because a running loop holds its own
    /// <c>BasicGet</c> result and leaves nothing readable to the test that wants to verify what it did. The
    /// properties copied are the four the worker copies, so a divergence in either list shows up as this
    /// test or the count assertions failing.
    /// </remarks>
    private async Task RotateDeadLetterOnceAsync()
    {
        await fixture.WithChannelAsync(async channel =>
        {
            var delivery = await channel.BasicGetAsync(
                StockEventTopology.OutcomeDeadLetterQueue,
                autoAck: false);

            delivery.Should().NotBeNull("a rotation needs a delivery to rotate");

            var copy = new BasicProperties
            {
                MessageId = delivery!.BasicProperties.MessageId,
                ContentType = delivery.BasicProperties.ContentType,
                DeliveryMode = delivery.BasicProperties.DeliveryMode,
                Headers = delivery.BasicProperties.Headers is null
                    ? new Dictionary<string, object?>()
                    : new Dictionary<string, object?>(delivery.BasicProperties.Headers)
            };

            await channel.BasicPublishAsync(
                exchange: "",
                routingKey: StockEventTopology.OutcomeDeadLetterQueue,
                mandatory: true,
                basicProperties: copy,
                body: delivery.Body.ToArray());

            await channel.BasicAckAsync(delivery.DeliveryTag, multiple: false);
        });
    }

    /// <remarks>
    /// <para>
    /// Stops the worker and waits, bounded, for the broker to return whatever it held. Disposal does not
    /// reliably do that on its own: <c>WebApplicationFactory</c> shares one server across its children, so
    /// the worker's channel may outlive the disposed host — measured under Stock's D18, where a depth wait
    /// timed out after disposal. Callers use it only so the next test in the collection is not racing a
    /// loop that has already been asked to stop, never as an assertion.
    /// </para>
    /// </remarks>
    private async Task StopWorkerAsync(WebApplicationFactory<Program> factory)
    {
        await factory.DisposeAsync();

        try
        {
            await WaitUntilAsync(
                async () => await DeadLetterDepthAsync() > 0u,
                "the broker should return the worker's unacked delivery once nothing holds it",
                TimeSpan.FromSeconds(5));
        }
        catch (TimeoutException)
        {
            // Expected whenever the worker was mid-rotation with nothing else queued. Not a failure.
        }
    }

    /// <summary>
    /// The dead-letter queue's depth, read straight from the broker.
    /// </summary>
    private async Task<uint> DeadLetterDepthAsync()
    {
        uint count = 0;

        await fixture.WithChannelAsync(async channel =>
        {
            var declared = await channel.QueueDeclarePassiveAsync(StockEventTopology.OutcomeDeadLetterQueue);
            count = declared.MessageCount;
        });

        return count;
    }

    /// <summary>
    /// Reads the delivery sitting in the dead-letter queue without consuming it.
    /// </summary>
    /// <remarks>
    /// Only sound after <see cref="StopWorkerAsync"/>; see that method for why. Takes with
    /// <c>autoAck: false</c> and closes the channel without acking, so the message goes back to the queue
    /// rather than being destroyed by the test that asserts on it.
    /// </remarks>
    private async Task<(string Body, string? MessageId, IDictionary<string, object?>? Headers)>
        ReadDeadLetterWithoutConsumingAsync()
    {
        (string, string?, IDictionary<string, object?>?) read = default;

        await fixture.WithChannelAsync(async channel =>
        {
            var delivery = await channel.BasicGetAsync(
                StockEventTopology.OutcomeDeadLetterQueue,
                autoAck: false);

            delivery.Should().NotBeNull(
                "the worker was stopped and its unacked delivery returned to the queue, so the surviving " +
                "message must be readable here");

            // Left unacked on purpose: closing the channel puts it back.
            read = (
                Encoding.UTF8.GetString(delivery!.Body.ToArray()),
                delivery.BasicProperties.MessageId,
                delivery.BasicProperties.Headers);
        });

        return read;
    }

    /// <summary>
    /// Polls a condition rather than sleeping a guessed duration. Copied per assembly for the same
    /// reason as the sibling suites: the integration projects must not reference each other.
    /// </summary>
    private static async Task WaitUntilAsync(Func<Task<bool>> condition, string because) =>
        await WaitUntilAsync(condition, because, WaitTimeout);

    private static async Task WaitUntilAsync(
        Func<Task<bool>> condition, string because, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow.Add(timeout);

        while (DateTimeOffset.UtcNow < deadline)
        {
            if (await condition())
            {
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100));
        }

        throw new TimeoutException($"Timed out after {timeout.TotalSeconds:F0}s: {because}.");
    }

    // ---------------------------------------------------------------------------------------------
    // Header decoding
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// The header the replay worker owns. Referenced by literal rather than by
    /// <c>DeadLetterReplay.ReplayCountHeader</c>: that const is <c>internal</c> to the product assembly
    /// and this test assembly has no <c>InternalsVisibleTo</c>. A drift here fails
    /// <see cref="AReplayIncrementsTheWorkerCountAndNotTheBrokersCount"/> loudly.
    /// </summary>
    private const string ReplayCountHeader = "x-replay-count";

    /// <summary>
    /// The first <c>x-death</c> entry, as AMQP tables.
    /// </summary>
    private static IReadOnlyList<IDictionary<string, object?>> ReadDeathEntries(
        IDictionary<string, object?>? headers)
    {
        headers.Should().NotBeNull("the delivery was expected to carry headers");

        var raw = headers![DeadLetterHeader];

        raw.Should().BeOfType<List<object?>>(
            $"{DeadLetterHeader} arrives as an AMQP array; anything else means the shape the worker " +
            "parses is not the shape the broker sends");

        var entries = ((List<object?>)raw!).OfType<IDictionary<string, object?>>().ToList();

        entries.Should().NotBeEmpty();

        return entries;
    }

    private const string DeadLetterHeader = "x-death";

    /// <summary>
    /// Reads a numeric header field, accepting either AMQP shape.
    /// </summary>
    private static long ReadLong(IDictionary<string, object?> headers, string key)
    {
        headers.ContainsKey(key).Should().BeTrue($"header '{key}' was expected on the delivery");

        var value = headers[key];

        return value switch
        {
            long number => number,
            int number => number,
            short number => number,
            byte[] bytes when long.TryParse(Encoding.UTF8.GetString(bytes), out var parsed) => parsed,
            string text when long.TryParse(text, out var parsed) => parsed,
            _ => throw new InvalidCastException(
                $"header '{key}' was {(value is null ? "null" : value.GetType().Name)}, not a number")
        };
    }

    /// <summary>
    /// Reads a timestamp field as whole seconds since the epoch, whichever shape it arrived in.
    /// </summary>
    private static long ReadTimestampSeconds(IDictionary<string, object?> headers, string key)
    {
        var value = headers[key];

        return value switch
        {
            AmqpTimestamp stamp => stamp.UnixTime,
            DateTime dateTime => new DateTimeOffset(DateTime.SpecifyKind(dateTime, DateTimeKind.Utc))
                .ToUnixTimeSeconds(),
            _ => throw new InvalidCastException(
                $"header '{key}' was {(value is null ? "null" : value.GetType().Name)}, not a timestamp — " +
                "measured: the broker sends AmqpTimestamp here")
        };
    }

    /// <summary>
    /// Reads a string field, which AMQP tables deliver as UTF-8 bytes.
    /// </summary>
    private static string ReadText(IDictionary<string, object?> headers, string key)
    {
        var value = headers[key];

        return value switch
        {
            byte[] bytes => Encoding.UTF8.GetString(bytes),
            string text => text,
            null => throw new InvalidCastException($"header '{key}' was absent"),
            _ => value.ToString() ?? ""
        };
    }
}
