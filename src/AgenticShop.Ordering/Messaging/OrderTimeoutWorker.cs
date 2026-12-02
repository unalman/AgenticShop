using System.Text.Json;
using AgenticShop.Ordering.Data;
using AgenticShop.Ordering.Domain;
using Microsoft.EntityFrameworkCore;

namespace AgenticShop.Ordering.Messaging;

/// <summary>
/// Re-offers orders that were accepted and never settled with no dead-lettered evidence anywhere,
/// so a lost outcome does not strand an order forever.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why it exists — the residual O21/O23 cannot reach.</b> The outbox guarantees Ordering wrote the
/// event, the consumer's nack path guarantees a delivery it *received* and could not settle lands in
/// the dead-letter queue, and the replay worker (O23) advances those. But an outcome lost between
/// Stock's broker and its consumer's inbox — or a message discarded before any of this service's
/// queues ever saw it — leaves nothing here to inspect: the order stays <c>Pending</c>,
/// <see cref="Order.UpdatedAtUtc"/> stays null, and every mechanism keyed on a dead letter is silent
/// because there is no dead letter. This loop is the backstop for exactly that shape: it works from
/// the database alone, which is the only place the stranding is visible.
/// </para>
/// <para>
/// <b>A re-offer is a new <see cref="OrderPlaced"/> under a new message id.</b> The original outcome
/// may have been lost in transit, so the re-offer must not be swallowed by Stock's inbox dedup — a
/// fresh id is what gets it past it. That is safe on Stock's side because of decision D19: if Stock
/// in fact processed the first offer and committed, the new delivery collides with the existing
/// holds' unique constraint and <c>RecoverExistingHoldsAsync</c> republishes <c>StockCommitted</c>
/// from those rows without moving a counter; if Stock never processed it, the delivery is handled as
/// a normal first offer. Either way the order gets answered, and stock is never taken twice.
/// </para>
/// <para>
/// <b>Age multiples, and one column.</b> An order is eligible when it is still <c>Pending</c>, has
/// never changed state, sits below the bound, and was placed more than
/// <c>TimeoutSeconds * (ReofferCount + 1)</c> ago — so the attempts fall at T, 2T, 3T after placement
/// and then stop. The count doubles as the spacing term, which is why there is no "last re-offered
/// at" column: T, 2T, 3T is what a fixed per-order interval would produce anyway, expressed with one
/// integer instead of two. A young order is not a failure waiting to be retried; it is an order whose
/// fulfilment may still arrive normally, and re-offering early would spend broker traffic and outbox
/// rows on a race nobody needs to force.
/// </para>
/// <para>
/// <b>The pass query is deliberately loose, and the refinement happens in memory.</b> SQL can express
/// <c>placed_at_utc &lt; now - T</c> with a constant, but the age-*multiple* depends on the row's own
/// <see cref="Order.ReofferCount"/>, and <c>AddSeconds</c> with a column-dependent argument may not
/// translate. So the query takes everything older than one timeout — a superset, since the count is
/// never negative — and each candidate is re-checked against its exact threshold in a fresh scope
/// before anything is written. The re-check also catches the case the token alone would turn into a
/// 500-shaped skip: an order that settled between the pass query and the write.
/// </para>
/// <para>
/// <b>Outbox row and count move in one <c>SaveChangesAsync</c>.</b> EF wraps them in one transaction
/// (§4.5), so there is no window in which an order has been counted but not re-offered, or re-offered
/// but not counted. The second would let the next pass re-offer it again and defeat the bound; the
/// first would strand it as surely as no worker at all. <c>xmin</c> on <see cref="Order"/> guards the
/// concurrent settlement: a conflict means the order settled underneath us, which is the good outcome,
/// so the pass skips it and moves on.
/// </para>
/// <para>
/// <b>It touches only the database, never the broker.</b> Publishing is <see cref="OutboxPublisher"/>'s
/// job, and routing the re-offer through it buys the whole outbox guarantee — atomicity with the
/// count, publisher confirms, retry across a broker outage — for free. A direct publish here would
/// either double-write outside the count's transaction or need a second copy of that machinery.
/// Consequence worth knowing: while the broker is down the re-offer rows accumulate unpublished, and
/// <c>mandatory: true</c> means they return until something is bound to <c>order.placed</c>; both are
/// the publisher's problem, not this loop's.
/// </para>
/// <para>
/// The hosted-service containment rules, restated as <see cref="DeadLetterReplay"/> gives them:
/// nothing may escape <see cref="ExecuteAsync"/>, because an unhandled exception stops the host and a
/// database blip must not take down an API that still serves every read and accepts every placement;
/// there is no ambient <c>Activity</c>, so the outbox row carries no traceparent — a re-offer starts
/// its own story rather than pretending to continue one five minutes old; and settings are validated
/// at startup (<see cref="RequireOrderTimeoutSettings"/>), not defaulted, because a worker silently
/// configured never to re-offer is indistinguishable from one that was never deployed.
/// </para>
/// </remarks>
public sealed class OrderTimeoutWorker(
    IServiceScopeFactory scopeFactory,
    IConfiguration configuration,
    ILogger<OrderTimeoutWorker> logger) : BackgroundService
{
    /// <summary>How many eligible orders one pass takes. Bounds the work a single iteration can hold.</summary>
    internal const int BatchSize = 20;

    /// <summary>Pause after a failure. Fixed rather than exponential, for the reason the publisher gives.</summary>
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = RequireOrderTimeoutSettings(configuration);

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await ReofferStrandedOrdersAsync(settings, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception exception)
                {
                    // Warning without the exception object: a database that is briefly unreachable is
                    // an operational condition this loop exists to survive, and the orders say what is
                    // pending. Same severity split the replay worker and the exception handler use.
                    logger.LogWarning(
                        "Order timeout pass failed; stranded orders stay untouched and will be retried. {ExceptionType}: {Message}",
                        exception.GetType().Name,
                        exception.Message);

                    await Task.Delay(RetryDelay, stoppingToken)
                        .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

                    continue;
                }

                await Task.Delay(settings.Interval, stoppingToken)
                    .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // RequireOrderTimeoutSettings throwing here is the other exit: a host that refuses to
            // boot with bad bounds, rather than one that boots and does nothing.
        }
    }

    /// <summary>
    /// Finds the orders stranded beyond their next age-multiple threshold and re-offers each one.
    /// </summary>
    /// <remarks>
    /// Two scopes by design. The scan reads up to <see cref="BatchSize"/> candidates older than one
    /// timeout — the loose superset described in the class remarks — and tracks nothing afterwards.
    /// Each re-offer then re-reads the order in a fresh scope, so the eligibility decision and the
    /// write see the same committed state, and so one order's tracked entities cannot contaminate the
    /// next order's save.
    /// </remarks>
    private async Task ReofferStrandedOrdersAsync(OrderTimeoutSettings settings, CancellationToken stoppingToken)
    {
        List<Guid> candidates;

        using (var scope = scopeFactory.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrderingDbContext>();

            var cutoff = DateTimeOffset.UtcNow;

            // Constant arithmetic translates; the age-multiple refinement does not, and is applied
            // per order in ReofferAsync against the freshly-read row.
            candidates = await db.Orders
                .Where(order => order.Status == OrderStatus.Pending
                                && order.UpdatedAtUtc == null
                                && order.ReofferCount < settings.MaxReoffers
                                && order.PlacedAtUtc < cutoff.AddSeconds(-settings.Timeout.TotalSeconds))
                .OrderBy(order => order.PlacedAtUtc)
                .Select(order => order.Id)
                .Take(BatchSize)
                .ToListAsync(stoppingToken);
        }

        foreach (var orderId in candidates)
        {
            await ReofferAsync(orderId, settings, stoppingToken);
        }
    }

    /// <summary>
    /// Re-offers one order, if it is still eligible at the moment of writing. Returns whether it did.
    /// </summary>
    /// <remarks>
    /// The outbox row and <see cref="Order.RecordReoffer"/> share one <c>SaveChangesAsync</c>; see
    /// the class remarks for why that is the whole point. <c>traceParent: null</c> because there is no
    /// ambient activity in a background loop — unlike the placement path, which captures the request's.
    /// </remarks>
    private async Task<bool> ReofferAsync(Guid orderId, OrderTimeoutSettings settings, CancellationToken stoppingToken)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OrderingDbContext>();

        var order = await db.Orders
            .Include(o => o.Lines)
            .FirstOrDefaultAsync(o => o.Id == orderId, stoppingToken);

        // Settled, exhausted or simply not yet due between the scan and now — including by this very
        // loop's earlier passes if a restart raced one. Re-checking here is what makes the loose SQL
        // filter safe, and it is a skip, not a failure.
        if (order is null
            || order.Status != OrderStatus.Pending
            || order.UpdatedAtUtc is not null
            || order.ReofferCount >= settings.MaxReoffers
            || order.PlacedAtUtc >= DateTimeOffset.UtcNow
                .AddSeconds(-settings.Timeout.TotalSeconds * (order.ReofferCount + 1)))
        {
            return false;
        }

        var messageId = Guid.NewGuid();

        db.OutboxMessages.Add(OutboxMessage.Create(
            messageId,
            OrderEventTopology.Exchange,
            OrderEventTopology.OrderPlacedRoutingKey,
            JsonSerializer.Serialize(OrderPlaced.From(order, messageId), OrderPlaced.JsonOptions),
            traceParent: null,
            DateTimeOffset.UtcNow));

        order.RecordReoffer();

        try
        {
            await db.SaveChangesAsync(stoppingToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            // The order settled concurrently — the outcome consumer won, which is the good outcome and
            // exactly what xmin exists to detect. Skip; the next pass will not see it.
            logger.LogDebug(
                "Order {OrderId} settled while being re-offered; skipping",
                orderId);

            return false;
        }
        catch (DbUpdateException exception)
        {
            // Anything else the database rejects — a CHECK violation, a lost connection mid-write —
            // means the row and the count disagreed with something. Neither the order nor the count
            // changed (one transaction, rolled back), so the next pass retries it. A poison order
            // costs one warning per pass, bounded like everything else here.
            logger.LogWarning(
                "Re-offering order {OrderId} failed; it stays Pending and the next pass will retry. {ExceptionType}: {Message}",
                orderId,
                exception.GetType().Name,
                exception.Message);

            return false;
        }

        logger.LogInformation(
            "Re-offered stranded order {OrderId} as message {MessageId}, re-offer {Attempt} of {Max}",
            orderId,
            messageId,
            order.ReofferCount,
            settings.MaxReoffers);

        return true;
    }

    /// <summary>The three bounds this loop runs under.</summary>
    internal sealed record OrderTimeoutSettings(TimeSpan Interval, TimeSpan Timeout, int MaxReoffers);

    /// <summary>
    /// Reads and validates the timeout settings, throwing at startup rather than on the first pass.
    /// </summary>
    /// <remarks>
    /// Required rather than defaulted, for the reason <c>AGENTS.md</c> §7 gives: a missing value should
    /// fail the boot, not produce a loop that silently never re-offers. A <c>MaxReoffers</c> of zero is
    /// that loop — every order permanently ineligible — so it is rejected too, unlike the replay
    /// worker's minimum age, where zero is a legitimate policy ("no waiting").
    /// </remarks>
    internal static OrderTimeoutSettings RequireOrderTimeoutSettings(IConfiguration configuration)
    {
        var interval = configuration.GetValue<int?>("OrderTimeout:IntervalSeconds");
        var timeout = configuration.GetValue<int?>("OrderTimeout:TimeoutSeconds");
        var maxReoffers = configuration.GetValue<int?>("OrderTimeout:MaxReoffers");

        if (interval is null || interval <= 0)
        {
            throw new InvalidOperationException(
                "OrderTimeout:IntervalSeconds is required and must be a positive integer. Set it in " +
                "configuration or as OrderTimeout__IntervalSeconds.");
        }

        if (timeout is null || timeout <= 0)
        {
            throw new InvalidOperationException(
                "OrderTimeout:TimeoutSeconds is required and must be a positive integer. Zero would make " +
                "every order eligible the instant it was placed. Set it in configuration or as " +
                "OrderTimeout__TimeoutSeconds.");
        }

        if (maxReoffers is null || maxReoffers <= 0)
        {
            throw new InvalidOperationException(
                "OrderTimeout:MaxReoffers is required and must be a positive integer. Zero would leave " +
                "every order permanently ineligible — a worker that never re-offers. Set it in " +
                "configuration or as OrderTimeout__MaxReoffers.");
        }

        return new OrderTimeoutSettings(
            TimeSpan.FromSeconds(interval.Value),
            TimeSpan.FromSeconds(timeout.Value),
            maxReoffers.Value);
    }
}
