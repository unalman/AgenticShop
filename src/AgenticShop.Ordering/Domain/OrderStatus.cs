namespace AgenticShop.Ordering.Domain;

/// <summary>
/// Persisted as a string with a CHECK constraint, so order state is readable directly in psql.
/// That is what makes a stranded order findable by query rather than by joining two databases.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Pending"/> is the state every order is <b>persisted in</b>. Placement writes the row at
/// acceptance, in the same transaction as the <c>OrderPlaced</c> outbox row, and Stock's outcome
/// settles it later — so a reader can observe an order whose work is not finished, and that is the
/// point: the row exists before the work does, and a crash after the commit leaves an order that can
/// still be fulfilled. Phase 0 had the opposite rule (write once, at the end, already terminal)
/// because nothing could advance a <c>Pending</c> row. The outcome consumer is what removed that
/// reason — not a saga, which is still absent.
/// </para>
/// <para>
/// <see cref="PartiallyConfirmed"/> is unreachable from the event path and is kept for rows the
/// deleted synchronous path wrote. Stock's <c>Confirmed</c> is terminal and confirm decrements
/// on-hand, so an order whose confirms failed part-way through could not be rolled back, only
/// recorded; calling it <see cref="Failed"/> would have invited a re-order that ships the confirmed
/// lines a second time. Stock now takes every line or none, so there is no partial outcome to
/// classify. See <c>../docs/ARCHITECTURE.md</c> §5, marked historical, and decision O14.
/// </para>
/// </remarks>
public enum OrderStatus
{
    /// <summary>
    /// Persisted at acceptance, and the normal case: Stock's outcome has not arrived yet. The outcome
    /// consumer settles it to <see cref="Confirmed"/> or <see cref="Failed"/>.
    /// </summary>
    Pending = 0,

    /// <summary>Terminal. Every line was reserved and confirmed: the goods have left stock.</summary>
    Confirmed = 1,

    /// <summary>
    /// Terminal. Stock refused the order and held nothing: it takes every line or none, so a refusal
    /// leaves no hold to release. Rows the deleted synchronous path wrote could strand a hold when a
    /// release call itself failed; nothing on this path can.
    /// </summary>
    Failed = 2,

    /// <summary>
    /// Terminal, and requires reconciliation. At least one line was confirmed and at least one
    /// was not, or the reconciliation read failed and the outcome is unknown. Stock moved for
    /// part of this order and cannot be asked to move it back. <b>Unreachable from the event path</b>
    /// — Stock takes every line or none — and kept for rows the deleted synchronous path wrote.
    /// </summary>
    PartiallyConfirmed = 3
}
