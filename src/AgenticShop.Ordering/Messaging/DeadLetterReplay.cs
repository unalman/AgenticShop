using System.Text;
using RabbitMQ.Client;

namespace AgenticShop.Ordering.Messaging;

/// <summary>
/// Replays deliveries this service could not settle, so a dead-lettered outcome is recovered and not
/// merely preserved.
/// </summary>
/// <remarks>
/// <para>
/// <b>What it recovers.</b> The dead-letter queues (O21) stopped outcomes being discarded, but nothing
/// advanced them: an order whose <c>StockCommitted</c> was dead-lettered stayed <c>Pending</c> until a
/// human republished the body — and for a committed outcome that means goods left Stock's
/// <c>quantity_on_hand</c> against an order nobody settled. This loop is that human, bounded. It is
/// deliberately not a retry policy on the consumer: the consumer's one bounded requeue is unchanged, and
/// backoff inside a delivery would hold the queue's single prefetch slot.
/// </para>
/// <para>
/// <b>The origin comes from the broker; the attempt count does not.</b> RabbitMQ records an
/// <c>x-death</c> header on every dead-lettered delivery, carrying <c>time</c>, <c>exchange</c> and
/// <c>routing-keys</c>, and this loop reads those to know where to replay and how old the failure is.
/// Here the origin is Stock's exchange rather than Ordering's own queue, which is what makes the replay
/// correct rather than merely convenient: re-offering the outcome through <c>agenticshop.stock</c> puts
/// it back on the path <see cref="StockOutcomeConsumer"/> listens on, with the routing key deciding
/// whether it is read as a commit or a rejection. No column, no table, no in-memory map that a restart
/// would lose.
/// </para>
/// <para>
/// <b>Measured against a real broker, and the measurements contradicted the first design.</b> The
/// broker's <c>x-death.count</c> was assumed to be an attempt counter. It is not: after a manual
/// republish and a second real dead-lettering it stayed at <b>1</b>, while <c>time</c> did update. A
/// limit read from it would therefore never fire and the loop would replay a poison delivery forever.
/// The count now travels in <see cref="ReplayCountHeader"/>, which this loop owns and increments —
/// measured to survive dead-lettering intact, as <c>Int64</c>. Two further measurements shaped the code:
/// the broker sends <c>time</c> as <c>AmqpTimestamp</c>, not <c>DateTime</c> (matching only the latter
/// made the age bound silently dead), and it <i>replaces</i> an <c>x-death</c> entry whose <c>queue</c>
/// does not match the queue being dead-lettered from, so a crafted header is only trustworthy in a test
/// that never triggers a real dead-lettering. Those are broker facts, not service facts; they were taken
/// once, under Stock's decision D18, and Ordering's decision record is O23.
/// </para>
/// <para>
/// <b>The original message id is preserved, and that is load-bearing.</b> The consumer's inbox keys on
/// the AMQP <c>MessageId</c>. Replaying under a fresh id would defeat the dedup and let an outcome that
/// had in fact been applied take effect twice — for a <c>StockCommitted</c> that means settling an order
/// a second time against stock held once. A replay is the same message being offered again, not a new
/// event, so the id, the body and the origin headers travel unchanged and only the replay count is added.
/// </para>
/// <para>
/// <b>Skipped deliveries are rotated to the tail of the same queue, not parked and not discarded.</b> A
/// message over the attempt limit, or younger than the minimum age, is republished to the dead-letter
/// queue itself and its delivery acknowledged. That keeps it preserved and inspectable, keeps it out of
/// the replay path, and avoids the hot spin a nack-with-requeue would cause on a queue this loop is
/// polling. The alternative — a second parking queue — would add topology to say something the attempt
/// count already says. The cost is that an exhausted message cycles through the queue once per pass,
/// bounded by <see cref="BatchSize"/>; the queue's unbounded growth is the retention residual O21 already
/// records, not a new one.
/// </para>
/// <para>
/// <b>Publish before acknowledging.</b> A replayed message is accepted by the broker before the
/// dead-letter delivery is acked, so a failure between the two leaves the original unacked and it is
/// redelivered rather than lost. The reverse order would lose an outcome that has already moved goods.
/// </para>
/// <para>
/// The three rules that make a hosted service safe here, restated so this file reads on its own:
/// nothing may escape <see cref="ExecuteAsync"/>, because an unhandled exception stops the host and a
/// broker outage would take down an API that still serves every read and accepts every placement; there
/// is no ambient <c>Activity</c>, so the traceparent travels in the preserved headers; and the broker URL
/// is read per connection attempt, never captured at registration, because a test host's override applies
/// after registration.
/// </para>
/// <para>
/// A copy per service rather than a shared one, for the reason <see cref="OutboxPublisher"/> gives:
/// extracting it into <c>AgenticShop.Shared</c> would widen what that assembly may hold. What keeps the
/// copies honest is each service's own suite asserting the same properties.
/// </para>
/// </remarks>
public sealed class DeadLetterReplay(
    IConfiguration configuration,
    ILogger<DeadLetterReplay> logger) : BackgroundService
{
    /// <summary>How many deliveries one pass takes. Bounds the work a single iteration can hold.</summary>
    internal const int BatchSize = 20;

    /// <summary>
    /// The header this loop owns and increments on each replay. Absent means never replayed.
    /// </summary>
    /// <remarks>
    /// Not the broker's <c>x-death.count</c>: measured against a real broker, that stays at 1 across a
    /// manual republish and a second dead-lettering, so it cannot bound attempts. This one was measured
    /// to survive dead-lettering intact.
    /// </remarks>
    internal const string ReplayCountHeader = "x-replay-count";

    /// <summary>Pause after a failure. Fixed rather than exponential, for the reason the publisher gives.</summary>
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = RequireReplaySettings(configuration);

        IConnection? connection = null;
        IChannel? channel = null;

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    if (channel is null)
                    {
                        (connection, channel) = await OpenChannelAsync(stoppingToken);
                    }

                    await ReplayBatchAsync(channel, settings, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception exception)
                {
                    // Warning without the exception object: a broker that is down is an operational
                    // condition this loop exists to survive, and the dead-letter queue says what is
                    // pending. Same severity split the exception handler uses.
                    logger.LogWarning(
                        "Dead-letter replay failed; deliveries stay queued and will be retried. {ExceptionType}: {Message}",
                        exception.GetType().Name,
                        exception.Message);

                    await DisposeAsync(connection, channel);
                    connection = null;
                    channel = null;

                    await Task.Delay(RetryDelay, stoppingToken)
                        .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

                    continue;
                }

                await Task.Delay(settings.Interval, stoppingToken)
                    .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
        finally
        {
            await DisposeAsync(connection, channel);
        }
    }

    /// <summary>
    /// Takes up to <see cref="BatchSize"/> deliveries and settles each one.
    /// </summary>
    /// <remarks>
    /// <c>BasicGet</c> rather than a pushed consumer: the dead-letter queue then has no long-lived
    /// subscriber, which is what lets a test assert on its depth without racing this loop, and what
    /// keeps a pass bounded instead of driven by the broker's push rate.
    /// </remarks>
    private async Task ReplayBatchAsync(
        IChannel channel,
        ReplaySettings settings,
        CancellationToken stoppingToken)
    {
        for (var taken = 0; taken < BatchSize; taken++)
        {
            var delivery = await channel.BasicGetAsync(
                queue: StockEventTopology.OutcomeDeadLetterQueue,
                autoAck: false,
                cancellationToken: stoppingToken);

            if (delivery is null)
            {
                return;
            }

            await SettleAsync(channel, delivery, settings, stoppingToken);
        }
    }

    private async Task SettleAsync(
        IChannel channel,
        BasicGetResult delivery,
        ReplaySettings settings,
        CancellationToken stoppingToken)
    {
        var body = delivery.Body.ToArray();
        var death = ReadDeath(delivery.BasicProperties.Headers);

        if (death is null)
        {
            // Nothing says where this came from, so there is no origin to replay it to. Rotating keeps
            // it rather than guessing an exchange, and the Error is the signal that something put a
            // message here by a route other than dead-lettering.
            logger.LogError(
                "Dead-letter delivery {MessageId} carries no x-death header; rotating it without replay",
                delivery.BasicProperties.MessageId);

            await RotateAsync(channel, delivery, body, stoppingToken);
            return;
        }

        var attempts = ReadReplayCount(delivery.BasicProperties.Headers);

        if (attempts >= settings.MaxAttempts)
        {
            logger.LogWarning(
                "Dead-letter delivery {MessageId} has been replayed {Count} times, at the limit of {Max}; leaving it queued",
                delivery.BasicProperties.MessageId,
                attempts,
                settings.MaxAttempts);

            await RotateAsync(channel, delivery, body, stoppingToken);
            return;
        }

        if (DateTimeOffset.UtcNow - death.Time < settings.MinAge)
        {
            // Too young. A transient condition — a broker restart, a consumer still reconnecting — may
            // clear on its own, and replaying immediately would spend an attempt finding that out.
            await RotateAsync(channel, delivery, body, stoppingToken);
            return;
        }

        // The count travels in the message, incremented here, so the next pass reads one more. Measured
        // against a real broker: the broker's own x-death.count does NOT increment across a manual
        // republish, so it cannot serve as the attempt counter. See the class remarks.
        var properties = CopyProperties(delivery.BasicProperties, attempts + 1);

        await channel.BasicPublishAsync(
            exchange: death.Exchange,
            routingKey: death.RoutingKey,
            mandatory: true,
            basicProperties: properties,
            body: body,
            cancellationToken: stoppingToken);

        await channel.BasicAckAsync(delivery.DeliveryTag, multiple: false, stoppingToken);

        logger.LogInformation(
            "Replayed dead-letter delivery {MessageId} to {Exchange}/{RoutingKey}, attempt {Attempt} of {Max}",
            delivery.BasicProperties.MessageId,
            death.Exchange,
            death.RoutingKey,
            attempts + 1,
            settings.MaxAttempts);
    }

    /// <summary>
    /// Republishes a delivery to the dead-letter queue itself, then acknowledges the original.
    /// </summary>
    /// <remarks>
    /// The default exchange routes by queue name, which is the same mechanism that put the message here.
    /// Headers travel unchanged, so the attempt count and the dead-lettering time survive the rotation
    /// and the next pass reads the same values.
    /// </remarks>
    private static async Task RotateAsync(
        IChannel channel,
        BasicGetResult delivery,
        byte[] body,
        CancellationToken stoppingToken)
    {
        await channel.BasicPublishAsync(
            exchange: "",
            routingKey: StockEventTopology.OutcomeDeadLetterQueue,
            mandatory: true,
            basicProperties: CopyProperties(delivery.BasicProperties),
            body: body,
            cancellationToken: stoppingToken);

        await channel.BasicAckAsync(delivery.DeliveryTag, multiple: false, stoppingToken);
    }

    /// <summary>
    /// The fields the producers set, copied so a replay is the same message rather than a new one.
    /// </summary>
    /// <remarks>
    /// <c>Headers</c> is the important one: it carries the <c>traceparent</c> the consumer reads, the
    /// <c>x-death</c> this loop reads the origin from, and the replay count. A rotation passes no count,
    /// so the headers travel unchanged and the next pass reads the same attempt number; a replay passes
    /// the incremented one.
    /// </remarks>
    private static BasicProperties CopyProperties(IReadOnlyBasicProperties source, long? replayCount = null)
    {
        var headers = source.Headers is null
            ? new Dictionary<string, object?>()
            : new Dictionary<string, object?>(source.Headers);

        if (replayCount is not null)
        {
            headers[ReplayCountHeader] = replayCount.Value;
        }

        return new BasicProperties
        {
            MessageId = source.MessageId,
            ContentType = source.ContentType,
            DeliveryMode = source.DeliveryMode,
            Headers = headers
        };
    }

    /// <summary>What the broker's own <c>x-death</c> header says about where a delivery came from.</summary>
    /// <remarks>
    /// Deliberately does not carry the broker's <c>count</c>: measured against a real broker, it stays at
    /// 1 across a manual republish and a second dead-lettering, so it cannot bound attempts. The count
    /// this loop uses is <see cref="ReplayCountHeader"/>, which it owns and increments itself.
    /// </remarks>
    private sealed record Death(DateTimeOffset Time, string Exchange, string RoutingKey);

    /// <summary>
    /// Reads the first <c>x-death</c> entry, or null when the header is absent or unreadable.
    /// </summary>
    /// <remarks>
    /// The header is a list of AMQP tables, most recent first. Values arrive as <c>byte[]</c> for strings
    /// and <c>AmqpTimestamp</c> for the timestamp, so both are decoded rather than assumed. Returning null on
    /// anything unexpected keeps a malformed header from throwing out of the loop: the caller rotates the
    /// delivery and logs, which preserves it.
    /// </remarks>
    private static Death? ReadDeath(IDictionary<string, object?>? headers)
    {
        if (headers is null
            || !headers.TryGetValue("x-death", out var deaths)
            || deaths is not IEnumerable<object?> entries)
        {
            return null;
        }

        foreach (var entry in entries)
        {
            if (entry is not IDictionary<string, object?> table)
            {
                continue;
            }

            var time = table.TryGetValue("time", out var rawTime) ? ToUtc(rawTime) : DateTimeOffset.MinValue;

            var exchange = table.TryGetValue("exchange", out var rawExchange) ? Text(rawExchange) : "";

            var routingKey = table.TryGetValue("routing-keys", out var rawKeys)
                             && rawKeys is IEnumerable<object?> keys
                ? keys.Select(Text).FirstOrDefault() ?? ""
                : "";

            return new Death(time, exchange, routingKey);
        }

        return null;
    }

    /// <summary>
    /// How many times this loop has already replayed a delivery, from the header it owns.
    /// </summary>
    /// <remarks>
    /// Absent means zero, which is the state of a delivery the broker dead-lettered for the first time.
    /// Measured against a real broker: an arbitrary header survives dead-lettering intact and arrives as
    /// <c>Int64</c>, so the count is durable across both a replay and a rotation without any database row.
    /// </remarks>
    private static long ReadReplayCount(IDictionary<string, object?>? headers)
        => headers is not null
           && headers.TryGetValue(ReplayCountHeader, out var raw)
           && raw is not null
            ? Convert.ToInt64(raw)
            : 0L;

    /// <summary>
    /// Decodes an AMQP timestamp to UTC.
    /// </summary>
    /// <remarks>
    /// <b>The broker sends <see cref="AmqpTimestamp"/>, not <see cref="DateTime"/>.</b> Measured against a
    /// real broker: matching only <c>DateTime</c> silently yielded <see cref="DateTimeOffset.MinValue"/>,
    /// which made every delivery look infinitely old and the minimum-age bound never fire. Both shapes
    /// are accepted so a client version that normalises differently cannot reintroduce that failure.
    /// </remarks>
    private static DateTimeOffset ToUtc(object? value) => value switch
    {
        AmqpTimestamp stamp => DateTimeOffset.FromUnixTimeSeconds(stamp.UnixTime),
        DateTime dateTime => new DateTimeOffset(DateTime.SpecifyKind(dateTime, DateTimeKind.Utc)),
        _ => DateTimeOffset.MinValue
    };

    private static string Text(object? value) => value switch
    {
        byte[] bytes => Encoding.UTF8.GetString(bytes),
        null => "",
        _ => value.ToString() ?? ""
    };

    /// <summary>
    /// Opens a channel to the broker, declaring nothing.
    /// </summary>
    /// <remarks>
    /// The dead-letter queue and the outcome queue's dead-letter arguments belong to
    /// <see cref="StockOutcomeConsumer"/>, which declares them on connect. This loop only reads and
    /// publishes, so declaring here would be a second copy of a topology guard that already exists — and
    /// the consumer's declaration is the one the fixture checks against.
    /// </remarks>
    private async Task<(IConnection Connection, IChannel Channel)> OpenChannelAsync(
        CancellationToken stoppingToken)
    {
        var url = OutboxPublisher.RequireBrokerUrl(configuration);

        var factory = new ConnectionFactory { Uri = new Uri(url) };

        var connection = await factory.CreateConnectionAsync(stoppingToken);

        try
        {
            var channel = await connection.CreateChannelAsync(cancellationToken: stoppingToken);

            return (connection, channel);
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private static async Task DisposeAsync(IConnection? connection, IChannel? channel)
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

    /// <summary>The three bounds this loop runs under.</summary>
    internal sealed record ReplaySettings(TimeSpan Interval, int MaxAttempts, TimeSpan MinAge);

    /// <summary>
    /// Reads and validates the replay settings, throwing at startup rather than on the first pass.
    /// </summary>
    /// <remarks>
    /// Required rather than defaulted, for the reason <c>AGENTS.md</c> §7 gives: a missing value should
    /// fail the boot, not produce a loop that silently never replays. <c>MaxAttempts</c> of zero would
    /// be that loop — every delivery rotated, nothing ever replayed — so it is rejected too.
    /// </remarks>
    internal static ReplaySettings RequireReplaySettings(IConfiguration configuration)
    {
        var interval = configuration.GetValue<int?>("Replay:IntervalSeconds");
        var maxAttempts = configuration.GetValue<int?>("Replay:MaxAttempts");
        var minAge = configuration.GetValue<int?>("Replay:MinAgeSeconds");

        if (interval is null || interval <= 0)
        {
            throw new InvalidOperationException(
                "Replay:IntervalSeconds is required and must be a positive integer. Set it in " +
                "configuration or as Replay__IntervalSeconds.");
        }

        if (maxAttempts is null || maxAttempts <= 0)
        {
            throw new InvalidOperationException(
                "Replay:MaxAttempts is required and must be a positive integer. Zero would rotate every " +
                "delivery and replay none. Set it in configuration or as Replay__MaxAttempts.");
        }

        if (minAge is null || minAge < 0)
        {
            throw new InvalidOperationException(
                "Replay:MinAgeSeconds is required and must be zero or greater. Set it in configuration " +
                "or as Replay__MinAgeSeconds.");
        }

        return new ReplaySettings(
            TimeSpan.FromSeconds(interval.Value),
            maxAttempts.Value,
            TimeSpan.FromSeconds(minAge.Value));
    }
}
