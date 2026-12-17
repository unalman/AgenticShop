using System.Globalization;

namespace AgenticShop.Ordering.Domain;

/// <summary>
/// A customer order. Owned exclusively by Ordering; <see cref="OrderLine.ProductId"/> is a plain
/// <see cref="Guid"/> because the product lives in Catalog's database, and the reservations that
/// cover it live in Stock's.
/// </summary>
/// <remarks>
/// <para>
/// <b>The id is supplied by the caller, not generated here.</b> Stock's reservations carry an
/// <c>order_id</c> and are created before the order row exists, so the id has to be known before
/// <see cref="Create"/> runs. It is also the seed for <see cref="OrderNumber"/>, which is why the
/// number needs no sequence.
/// </para>
/// <para>
/// <b>An order is written once and settled once.</b> A placement writes it as <c>Pending</c> in one
/// <c>SaveChangesAsync</c>, and the outcome consumer updates it to <c>Confirmed</c> or <c>Failed</c>.
/// It used to be write-once with the status decided before the save; Phase 2 split that, which is why
/// <see cref="UpdatedAtUtc"/> exists and is nullable — its own remarks carry the reasoning.
/// </para>
/// <para>
/// For the same reason the <c>xmin</c> token is no longer inert: the settle is an UPDATE, so two
/// deliveries racing on one row is a real conflict rather than a hypothetical one. It is declared on
/// every entity regardless, because optimistic concurrency is mandatory here.
/// </para>
/// </remarks>
public class Order
{
    /// <summary>
    /// Sized for <c>ORD-yyyyMMdd-xxxxxxxx</c> (21 characters) with room for the format to grow.
    /// A generated number that no longer fits is a schema drift, so
    /// <c>ContractSchemaAlignmentTests</c> measures a real one against this.
    /// </summary>
    public const int OrderNumberMaxLength = 32;

    /// <summary>Bounds one order so a single request cannot produce unbounded work or an unbounded row.</summary>
    public const int MaxLines = 50;

    /// <summary>Mirrors Catalog's <c>Product.CurrencyLength</c>; declared here rather than shared.</summary>
    public const int CurrencyLength = 3;

    /// <summary>
    /// Room for a Cognito <c>sub</c> (a GUID) with headroom, while bounding how much of an
    /// identifier reaches the column. Referenced by <see cref="OrderIdempotencyKey"/> too, so the
    /// two customer columns cannot drift apart.
    /// </summary>
    public const int CustomerIdMaxLength = 128;

    /// <summary>
    /// The largest total that fits <c>numeric(18, 2)</c>. Checked in the domain rather than left
    /// to PostgreSQL, because a database <c>22003</c> would report the failure as a bad value
    /// without saying which order caused it.
    /// </summary>
    public const decimal MaxTotalAmount = 9_999_999_999_999_999m;

    private const string OrderNumberPrefix = "ORD";
    private const string OrderNumberDateFormat = "yyyyMMdd";
    private const int OrderNumberSuffixLength = 8;

    private readonly List<OrderLine> _lines = [];

    /// <summary>EF Core materialisation only.</summary>
    private Order()
    {
    }

    public Guid Id { get; private set; }

    /// <summary>
    /// The owner: the authenticated caller's <c>sub</c> claim, set once at creation. Deliberately
    /// absent from <c>OrderResponse</c> and from every event — the customer is an HTTP concern,
    /// and Stock has no use for it. <c>GET /orders/{id}</c> filters on it beside the id, so
    /// another customer's order answers 404 rather than 403 and its existence is not revealed.
    /// </summary>
    public string CustomerId { get; private set; } = string.Empty;

    /// <summary>
    /// The public reference. Immutable, and unique in the schema: a collision is a 23505 that the
    /// handler reports as a 409 rather than a silently duplicated reference.
    /// </summary>
    public string OrderNumber { get; private set; } = string.Empty;

    public OrderStatus Status { get; private set; }

    /// <summary>One currency per order, snapshotted from Catalog and agreed across every line.</summary>
    public string Currency { get; private set; } = string.Empty;

    /// <summary>
    /// Stored rather than derived. Every line total is already rounded, so this is their exact
    /// sum, and it cannot drift: an order is write-once, so the inputs never change after
    /// construction. Storing it is what lets the headline number be read without materialising
    /// the collection.
    /// </summary>
    public decimal TotalAmount { get; private set; }

    public DateTimeOffset PlacedAtUtc { get; private set; }

    /// <summary>
    /// When the order last changed state, or null while it is still exactly as it was written.
    /// </summary>
    /// <remarks>
    /// Added in Phase 2 because an order stopped being write-once: the outcome consumer drives
    /// <c>Pending</c> to <c>Confirmed</c> or <c>Failed</c>, and an UPDATE carrying no timestamp is
    /// unauditable — there would be no way to tell when an order settled, or whether it settled at
    /// all. O13 anticipated exactly this column. It is nullable rather than defaulted to
    /// <see cref="PlacedAtUtc"/> so that "never updated" stays distinguishable from "updated at the
    /// instant it was placed", which is a difference that matters when reading a stranded order.
    /// <para>
    /// <b>A re-offer does not touch it.</b> <see cref="RecordReoffer"/> deliberately leaves this
    /// null, because "settled or otherwise changed state" is what the column means, and the timeout
    /// worker's eligibility query reads <c>UpdatedAtUtc IS NULL</c> as "still waiting to be settled".
    /// Stamping it on a re-offer would make the order permanently ineligible for its next one and
    /// silently disable the backstop for exactly the orders it exists for.
    /// </para>
    /// </remarks>
    public DateTimeOffset? UpdatedAtUtc { get; private set; }

    /// <summary>
    /// How many times the timeout worker has re-offered this order for fulfilment.
    /// </summary>
    /// <remarks>
    /// Added by O24 as the single column the worker needs. It serves two jobs at once: it is the
    /// bound (<c>ReofferCount &lt; MaxReoffers</c>) and it is the spacing term — a re-offer happens at
    /// <c>PlacedAtUtc + TimeoutSeconds * (ReofferCount + 1)</c>, so the attempts fall at T, 2T, 3T
    /// rather than clustering after each pass. A second column storing the last re-offer time would
    /// carry the same information less directly and cost a migration for nothing the count cannot say.
    /// Like the replay worker's <c>x-replay-count</c> (O23), this is the worker's own counter, not
    /// anything borrowed from the broker.
    /// </remarks>
    public int ReofferCount { get; private set; }

    public IReadOnlyCollection<OrderLine> Lines => _lines;

    /// <summary>Derived from <see cref="Status"/>; not a column.</summary>
    public bool IsTerminal => Status != OrderStatus.Pending;

    public static Order Create(Guid id, string customerId, string currency, IReadOnlyList<OrderLine> lines)
    {
        if (id == Guid.Empty)
        {
            throw new ArgumentException("Order id is required.", nameof(id));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(customerId);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(customerId.Length, CustomerIdMaxLength, nameof(customerId));

        ArgumentException.ThrowIfNullOrWhiteSpace(currency);
        ArgumentNullException.ThrowIfNull(lines);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(lines.Count, nameof(lines));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(lines.Count, MaxLines, nameof(lines));

        // Normalised before it is measured, so the bound applies to the value that will be stored
        // rather than to whatever spacing the caller happened to send. Catalog normalises in the
        // same order; a snapshot that disagreed with its source by a trim would be a second truth.
        var normalizedCurrency = currency.Trim().ToUpperInvariant();
        ArgumentOutOfRangeException.ThrowIfGreaterThan(normalizedCurrency.Length, CurrencyLength, nameof(currency));

        // Guards complete before anything is constructed, so a rejected call leaves no partial
        // aggregate behind.
        var seen = new HashSet<Guid>(lines.Count);
        var total = 0m;

        foreach (var line in lines)
        {
            ArgumentNullException.ThrowIfNull(line, nameof(lines));

            if (line.OrderId != id)
            {
                throw new ArgumentException(
                    $"Line {line.Id} belongs to order {line.OrderId}, not {id}.", nameof(lines));
            }

            // One line per product. The placement path combines duplicates before getting here,
            // because Stock's UNIQUE(order_id, stock_item_id) would reject the second hold.
            if (!seen.Add(line.ProductId))
            {
                throw new ArgumentException(
                    $"Product {line.ProductId} appears on more than one line.", nameof(lines));
            }

            total += line.LineTotal;
        }

        ArgumentOutOfRangeException.ThrowIfGreaterThan(total, MaxTotalAmount, nameof(lines));

        var placedAtUtc = DateTimeOffset.UtcNow;

        var order = new Order
        {
            Id = id,
            CustomerId = customerId,
            OrderNumber = NewOrderNumber(id, placedAtUtc),
            Status = OrderStatus.Pending,
            Currency = normalizedCurrency,
            TotalAmount = total,
            PlacedAtUtc = placedAtUtc
        };

        order._lines.AddRange(lines);

        return order;
    }

    /// <summary>Settles the order as fulfilled: every line was reserved and confirmed.</summary>
    public void Confirm() => TransitionTo(OrderStatus.Confirmed);

    /// <summary>Settles the order as unfulfilled: nothing was confirmed.</summary>
    public void Fail() => TransitionTo(OrderStatus.Failed);

    /// <summary>
    /// Settles the order as needing reconciliation: some lines were confirmed and could not be
    /// undone, or the outcome is unknown because the reconciliation read failed.
    /// </summary>
    public void MarkPartiallyConfirmed() => TransitionTo(OrderStatus.PartiallyConfirmed);

    /// <summary>
    /// Records that the timeout worker has re-offered this still-<see cref="OrderStatus.Pending"/>
    /// order for fulfilment under a new message id (O24).
    /// </summary>
    /// <remarks>
    /// <para>
    /// The guard runs before the mutation, per §4.2: a rejected call leaves the entity byte-identical,
    /// which matters here because the caller commits the increment in the same transaction as the
    /// outbox row — an order that had already settled must not spend a count it will never use.
    /// Reaching the throw means the worker's eligibility check and this write disagreed, i.e. the
    /// order settled between the two, and the caller treats it as a skip rather than a failure.
    /// </para>
    /// <para>
    /// <b><see cref="UpdatedAtUtc"/> is deliberately not set.</b> The column means "settled or
    /// otherwise changed state", and the worker's eligibility query depends on it staying null for a
    /// stranded order; stamping it here would end the order's eligibility after its first re-offer
    /// and turn a bounded backstop into a single-shot one. A re-offer is not a state change — the
    /// order is exactly as it was written, only asked again.
    /// </para>
    /// </remarks>
    public void RecordReoffer()
    {
        if (Status != OrderStatus.Pending)
        {
            throw new InvalidOperationException(
                $"Order {Id} is {Status}; only a Pending order can be re-offered for fulfilment.");
        }

        ReofferCount++;
    }

    /// <summary>
    /// <c>ORD-yyyyMMdd-xxxxxxxx</c>: sortable by day, human-referenceable, and derived entirely
    /// from immutable values, so it needs no sequence and no database round trip. A sequence
    /// would also make the test fixture order-dependent, because truncating rows does not reset
    /// one — see <c>../../../docs/KNOWN-ISSUES.md</c>.
    /// </summary>
    /// <remarks>
    /// <see cref="CultureInfo.InvariantCulture"/> is not optional. This host is Turkish-locale and
    /// a culture-sensitive format has already leaked a server-formatted value into a response once.
    /// </remarks>
    private static string NewOrderNumber(Guid id, DateTimeOffset placedAtUtc)
        => $"{OrderNumberPrefix}-{placedAtUtc.ToString(OrderNumberDateFormat, CultureInfo.InvariantCulture)}" +
           $"-{id.ToString("N")[..OrderNumberSuffixLength]}";

    /// <summary>
    /// Strict, and only from <see cref="OrderStatus.Pending"/>.
    /// </summary>
    /// <remarks>
    /// Reaching the throw used to mean this assembly had a bug, because nothing mutated a persisted
    /// order and no endpoint exposed a way to. Phase 2 changed the first half: the outcome consumer
    /// transitions orders, so a late or contradictory event can now arrive for an order that has
    /// already settled. That is still not caller input, but it is no longer necessarily our fault,
    /// and there is no HTTP request to answer — so the consumer checks <see cref="IsTerminal"/> before
    /// calling and logs an already-settled order at Warning rather than letting this throw surface as
    /// an Error.
    /// <para>
    /// What the strictness still buys is the original guarantee: an order settles once. A second
    /// attempt is refused rather than silently overwriting the first outcome, which is the difference
    /// between a saga that can be reasoned about and one that cannot.
    /// </para>
    /// </remarks>
    private void TransitionTo(OrderStatus target)
    {
        if (Status != OrderStatus.Pending)
        {
            throw new InvalidOperationException(
                $"Order {Id} is already {Status} and cannot become {target}.");
        }

        Status = target;
        UpdatedAtUtc = DateTimeOffset.UtcNow;
    }
}
