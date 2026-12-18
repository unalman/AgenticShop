using AgenticShop.Ordering.Domain;
using AgenticShop.Ordering.Messaging;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace AgenticShop.Ordering.IntegrationTests;

/// <summary>
/// The order-timeout worker (O24): which stranded orders it re-offers, which it leaves alone, and what
/// the re-offer actually is.
/// </summary>
/// <remarks>
/// <para>
/// The subject is entirely conditional — Pending, never updated, under the bound, older than
/// <c>T * (count + 1)</c> — so the negative branches carry as much weight as the positive one, exactly
/// as in the replay suite. Each is pinned by an observation, not by reading the code.
/// </para>
/// <para>
/// <b>The non-vacuity rule that governs every "it was NOT re-offered" test here.</b> A skipped order
/// with no event on the test queue is also exactly what a worker that never ran produces. Every
/// negative test therefore ages a SECOND order beyond T and waits for ITS re-offer event via
/// <see cref="OrderingMessagingFixture.ConsumeOrderPlacedAsync"/> before asserting absence for the
/// subject: the canary's arrival proves passes ran and reached the database at all. Assertions are
/// scoped per order id because events are unordered relative to each other — a whole-queue count would
/// be a race, not an invariant. Same discipline as <see cref="DeadLetterReplayTests"/>.
/// </para>
/// <para>
/// <b>Why the wait-for-absence is bounded rather than instantaneous.</b> After the canary's event the
/// subject gets a short additional window: the scan reads ids in placement order, but a canary aged
/// further back than the subject could legitimately be re-offered first, and the subject's own pass may
/// land slightly after the canary's event appears. The window bounds that race instead of pretending it
/// cannot happen; a re-offer arriving inside it fails the test, which is the correct verdict for a
/// worker that ignored its schedule.
/// </para>
/// <para>
/// <b>Host construction follows the replay suite's measured rules:</b> the worker goes into
/// <see cref="OrderingApiFactory"/>'s <c>configureServices</c> callback (a service added to
/// <c>factory.Services</c> afterwards lands in a provider the running host never reads), and
/// <c>WithWebHostBuilder</c>'s RETURN value is what the test uses — discarding it leaves the shipped
/// 30/300/3 bounds and turns every test into a timeout. Canaries are aged by minutes so their
/// eligibility is unambiguous; the happy-path subject is aged to just past its FIRST threshold, so
/// exactly one re-offer is due and the exact-count assertion is pinned by the schedule rather than by
/// read timing — measured on CI: a minutes-old subject under a two-second timeout was legitimately
/// re-offered on consecutive passes before a slow runner could read it. Nothing sleeps as proof.
/// </para>
/// <para>
/// <b>The absence assertions read the order's count, not the queue.</b> A canary consumed through
/// <see cref="OrderingMessagingFixture.ConsumeOrderPlacedAsync"/> removes only its own event, so an
/// unexpected event for the subject would sit unread on the shared queue and a queue-based "nothing
/// arrived" check would pass while the worker had in fact re-offered. The count moves in the same
/// transaction as the outbox row, so it is the reliable half of the pair; where a test seeds a
/// mid-schedule count, the assertion is that it did not grow.
/// </para>
/// </remarks>
[Collection("Ordering Messaging")]
public sealed class OrderTimeoutWorkerTests(OrderingMessagingFixture fixture) : IAsyncLifetime
{
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(30);

    /// <summary>How long to watch for an event that must NOT arrive, after the canary proved liveness.</summary>
    private static readonly TimeSpan AbsenceWindow = TimeSpan.FromSeconds(3);

    /// <summary>Minutes old against any TimeoutSeconds used here — eligibility is never borderline.</summary>
    private static readonly DateTimeOffset LongAgo = DateTimeOffset.UtcNow.AddMinutes(-10);

    /// <summary>
    /// The timeout the settled-order and bound tests run under: short enough that a pass finds an aged
    /// canary immediately. Their subjects' counts cannot move — settled, or already at the bound — so
    /// further passes on the canary are harmless. The happy path is different: its exact-count
    /// assertion needs the schedule to pin the count, so it runs under <see cref="ScheduleTimeout"/>.
    /// </summary>
    private const int ShortTimeout = 2;

    /// <summary>
    /// The timeout the schedule tests run under, and it has to be this coarse: an order seeded at the
    /// start of a test is already a second or two old by the time the worker's first pass runs, so with
    /// T = 2 an un-aged order is "young" only ambiguously and a count-1 order is within a whisker of its
    /// 2T threshold. Measured: at T = 2 both schedules fired inside the absence window and the tests
    /// failed on real elapsed time rather than on worker behaviour. Thirty seconds puts the subject's
    /// boundary a world away from the seeding delay, while the canary — aged ten minutes — still proves
    /// liveness on the very first pass, so the suite costs nothing extra.
    /// </summary>
    private const int ScheduleTimeout = 30;

    public Task InitializeAsync() => fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    /// <summary>
    /// The happy path, and the reason the message id is new: a stranded order gets a fresh
    /// <see cref="OrderPlaced"/> outbox row, published through the collection's real publisher onto the
    /// bound test queue, and its count moves to 1 while everything else about it stays exactly as
    /// written.
    /// </summary>
    [Fact]
    public async Task AStrandedOrderIsReofferedUnderANewMessageId()
    {
        var productId = Guid.NewGuid();
        var order = await fixture.SeedPendingOrderAsync(productId, quantity: 2);

        // Due for exactly ONE re-offer within this test's lifetime: past T, comfortably short of
        // 2T. Measured on CI (2026-12-18): aged ten minutes under T = 2, the order was past every
        // threshold at once, so the worker legitimately re-offered on consecutive one-second passes
        // and a slow runner read the count as 2 before the assertion ran. The count must be pinned
        // by the schedule, not by winning a race against the next pass — the same reasoning as
        // ScheduleTimeout below.
        await fixture.AgeOrderAsync(
            order.Id,
            DateTimeOffset.UtcNow.AddSeconds(-(ScheduleTimeout + ScheduleTimeout / 2)));

        // No canary needed: the awaited event IS the observable effect of a pass having run.
        await using var factory = BuildTimeoutHost(timeoutSeconds: ScheduleTimeout);

        factory.CreateClient();

        var reoffer = await fixture.ConsumeOrderPlacedAsync(order.Id);

        reoffer.Should().NotBeNull(
            "an aged Pending order must reach the broker as a fresh OrderPlaced — the whole point of O24 " +
            "is that a lost outcome does not strand the order forever");

        reoffer!.OrderId.Should().Be(order.Id);
        reoffer.OrderNumber.Should().Be(order.OrderNumber);
        reoffer.Currency.Should().Be("USD");
        reoffer.Lines.Should().ContainSingle(line => line.ProductId == productId && line.Quantity == 2,
            "the re-offer describes the same basket; Stock's D19 recovery matches holds against these lines");
        reoffer.MessageId.Should().NotBeEmpty(
            "the inbox must not swallow the re-offer, which requires an id Stock has never seen");

        var settled = await fixture.ReadOrderAsync(order.Id);

        settled.Should().NotBeNull();
        settled!.ReofferCount.Should().Be(1,
            "the outbox row and the count move in one transaction, so an event on the queue means the " +
            "order was counted");
        settled.Status.Should().Be(OrderStatus.Pending, "a re-offer asks for fulfilment, it does not perform it");
        settled.UpdatedAtUtc.Should().BeNull(
            "the column means 'settled or changed state'; stamping it on a re-offer would make the order " +
            "permanently ineligible for its next one");
    }

    /// <summary>
    /// A young order is not a failure waiting to be retried — it is an order whose outcome may still
    /// arrive normally, and re-offering early would spend broker traffic on a race nobody needs to force.
    /// </summary>
    [Fact]
    public async Task AYoungOrderIsNotReoffered()
    {
        var young = await fixture.SeedPendingOrderAsync(Guid.NewGuid(), quantity: 1);
        var canary = await fixture.SeedPendingOrderAsync(Guid.NewGuid(), quantity: 1);

        // Only the canary is aged; `young` sits at UtcNow, a few seconds into a thirty-second timeout.
        await fixture.AgeOrderAsync(canary.Id, LongAgo);

        await using var factory = BuildTimeoutHost(timeoutSeconds: ScheduleTimeout);

        factory.CreateClient();

        await WaitForCanaryAsync(canary.Id);

        await AssertNoNewReofferAsync(young.Id, seededCount: 0, "the order was placed moments ago");

        var untouched = await fixture.ReadOrderAsync(young.Id);

        untouched.Should().NotBeNull();
        untouched!.ReofferCount.Should().Be(0, "nothing spent a re-offer on an order that is not yet due");
        untouched.Status.Should().Be(OrderStatus.Pending);
        untouched.UpdatedAtUtc.Should().BeNull();
    }

    /// <summary>
    /// A settled order is never re-offered, however old it is — the status and timestamp checks are
    /// what keep the backstop from answering orders that have already been answered.
    /// </summary>
    [Fact]
    public async Task ASettledOrderIsNotReoffered()
    {
        var productId = Guid.NewGuid();
        var settled = await fixture.SeedPendingOrderAsync(productId, quantity: 1);
        var canary = await fixture.SeedPendingOrderAsync(Guid.NewGuid(), quantity: 1);

        // Settle through the domain, exactly as the outcome consumer does — Confirm is what writes
        // UpdatedAtUtc, so this seeds the real shape of a settled row rather than a hand-written one.
        using (var scope = fixture.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<Data.OrderingDbContext>();

            var tracked = await db.Orders.Include(o => o.Lines).SingleAsync(o => o.Id == settled.Id);

            tracked.Confirm();
            await db.SaveChangesAsync();
        }

        await fixture.AgeOrderAsync(settled.Id, LongAgo);
        await fixture.AgeOrderAsync(canary.Id, LongAgo);

        await using var factory = BuildTimeoutHost(timeoutSeconds: ShortTimeout);

        factory.CreateClient();

        await WaitForCanaryAsync(canary.Id);

        // Ageing the settled order AFTER it settled removes every innocent explanation: it is old, it
        // is Confirmed, and the only thing standing between it and an event is the status check.
        await AssertNoNewReofferAsync(settled.Id, seededCount: 0, "a Confirmed order has been answered");

        var unchanged = await fixture.ReadOrderAsync(settled.Id);

        unchanged.Should().NotBeNull();
        unchanged!.Status.Should().Be(OrderStatus.Confirmed);
        unchanged.ReofferCount.Should().Be(0,
            "re-offering a settled order could take stock a second time for goods already committed");
    }

    /// <summary>
    /// The bound fires: an order at MaxReoffers stops costing outbox rows, however old it gets. Without
    /// it an unanswerable order cycles re-offers forever, the same failure Replay's MaxAttempts bounds
    /// on the broker side.
    /// </summary>
    [Fact]
    public async Task ReoffersAreBoundedByMaxReoffers()
    {
        const int MaxReoffers = 2;

        var bound = await fixture.SeedPendingOrderAsync(Guid.NewGuid(), quantity: 1);
        var canary = await fixture.SeedPendingOrderAsync(Guid.NewGuid(), quantity: 1);

        await fixture.SetReofferCountAsync(bound.Id, MaxReoffers);

        // Older than even the final threshold T * (Max + 1), so only the bound can be stopping it.
        await fixture.AgeOrderAsync(bound.Id, LongAgo);
        await fixture.AgeOrderAsync(canary.Id, LongAgo);

        await using var factory = BuildTimeoutHost(timeoutSeconds: ShortTimeout, maxReoffers: MaxReoffers);

        factory.CreateClient();

        await WaitForCanaryAsync(canary.Id);

        await AssertNoNewReofferAsync(bound.Id, MaxReoffers, $"its count is already at the limit of {MaxReoffers}");

        var stillBound = await fixture.ReadOrderAsync(bound.Id);

        stillBound.Should().NotBeNull();
        stillBound!.ReofferCount.Should().Be(MaxReoffers, "the bound caps the count as well as the attempts");
        stillBound.Status.Should().Be(OrderStatus.Pending,
            "exhaustion leaves the order exactly as stranded as before — visible to a human, which is " +
            "what the CHECK-readable status column is for");
    }

    /// <summary>
    /// <b>Pins the T * (count + 1) spacing.</b> An order already re-offered once is due again at 2T,
    /// not at T: aged past T but not past 2T, it waits. With one column doing both jobs — bound and
    /// schedule — this is the assertion that the schedule half exists.
    /// </summary>
    [Fact]
    public async Task AgeMultiplesSpaceTheReoffers()
    {
        var order = await fixture.SeedPendingOrderAsync(Guid.NewGuid(), quantity: 1);
        var canary = await fixture.SeedPendingOrderAsync(Guid.NewGuid(), quantity: 1);

        await fixture.SetReofferCountAsync(order.Id, 1);

        // Past T, comfortably short of 2T: eligible under a naive age check, ineligible under the
        // multiple. If the worker ever drops the spacing term this order gets an event and fails.
        // Halfway between the thresholds so neither the seeding delay nor the absence window can carry
        // it across 2T — see ScheduleTimeout for why a finer T cannot make that claim.
        await fixture.AgeOrderAsync(
            order.Id,
            DateTimeOffset.UtcNow.AddSeconds(-(ScheduleTimeout + ScheduleTimeout / 2)));
        await fixture.AgeOrderAsync(canary.Id, LongAgo);

        await using var factory = BuildTimeoutHost(timeoutSeconds: ScheduleTimeout);

        factory.CreateClient();

        await WaitForCanaryAsync(canary.Id);

        await AssertNoNewReofferAsync(order.Id, 1, "one re-offer happened at T and the next is not due until 2T");

        var spaced = await fixture.ReadOrderAsync(order.Id);

        spaced.Should().NotBeNull();
        spaced!.ReofferCount.Should().Be(1, "the pass saw the order, applied the schedule, and wrote nothing");
    }

    // ---------------------------------------------------------------------------------------------
    // Host construction
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// A host running only the timeout worker against the collection's reachable broker and database;
    /// the collection's own host supplies the publisher that drains the rows it writes. See the class
    /// remarks for why the composed factory — not the original — is what callers use.
    /// </summary>
    private WebApplicationFactory<Program> BuildTimeoutHost(
        int timeoutSeconds, int intervalSeconds = 1, int maxReoffers = 3) =>
        new OrderingApiFactory(
                fixture.ConnectionString,
                services => services.AddHostedService<OrderTimeoutWorker>(),
                brokerUrl: fixture.BrokerUrl)
            .WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["OrderTimeout:IntervalSeconds"] = intervalSeconds.ToString(),
                    ["OrderTimeout:TimeoutSeconds"] = timeoutSeconds.ToString(),
                    ["OrderTimeout:MaxReoffers"] = maxReoffers.ToString()
                })));

    // ---------------------------------------------------------------------------------------------
    // Waiting and reading
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// Waits for the aged canary's re-offer event — the liveness signal every absence assertion needs.
    /// </summary>
    private async Task WaitForCanaryAsync(Guid canaryId)
    {
        var canaryEvent = await fixture.ConsumeOrderPlacedAsync(canaryId);

        canaryEvent.Should().NotBeNull(
            "the aged canary must have been re-offered within the wait — it is the only proof the passes " +
            "ran and the subject below was evaluated rather than merely left untouched. Non-vacuity for " +
            "every absence assertion in this suite; see the class remarks.");
    }

    /// <summary>
    /// Asserts no re-offer event for <paramref name="orderId"/> beyond the count it was seeded with,
    /// bounded by <see cref="AbsenceWindow"/> after the canary already proved liveness.
    /// </summary>
    /// <remarks>
    /// The expected value is a parameter rather than 0 because two tests seed a non-zero count through
    /// <see cref="OrderingMessagingFixture.SetReofferCountAsync"/> to reach a mid-schedule state; "no
    /// <i>new</i> re-offer" is what those tests claim, and hard-coding 0 there would assert the
    /// fixture's own setup away — which is a bug in the assertion, not in the worker. The count is read
    /// rather than the queue because the worker writes row and count in one transaction: a row that
    /// exists means an event will follow once the publisher drains it.
    /// </remarks>
    private async Task AssertNoNewReofferAsync(Guid orderId, int seededCount, string because)
    {
        var deadline = DateTimeOffset.UtcNow.Add(AbsenceWindow);

        while (DateTimeOffset.UtcNow < deadline)
        {
            (await fixture.ReadOrderAsync(orderId))!
                .ReofferCount.Should().Be(seededCount,
                    $"no further re-offer was expected {because}, and the count moves in the same " +
                    "transaction as the outbox row");

            await Task.Delay(TimeSpan.FromMilliseconds(250));
        }

        // Final read after the window closes: an event published microseconds before the last count
        // check would otherwise slip through.
        (await fixture.ReadOrderAsync(orderId))!
            .ReofferCount.Should().Be(seededCount, $"no further re-offer was expected {because}");
    }
}
