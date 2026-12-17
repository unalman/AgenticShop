using AgenticShop.Ordering.Domain;
using FluentAssertions;

namespace AgenticShop.Ordering.UnitTests;

/// <summary>
/// <see cref="Order.RecordReoffer"/> (O24): the counter moves, the state does not.
/// </summary>
/// <remarks>
/// <para>
/// The method has exactly two behaviours worth pinning: it only applies to a still-<c>Pending</c>
/// order — a settled one must never be re-offered, and the throw is what stops a worker bug from
/// silently counting an answered order — and it leaves <see cref="Order.UpdatedAtUtc"/> null, because
/// the timeout worker's eligibility query reads that column as "still waiting to be settled". A
/// future change that stamps the timestamp would disable the backstop after its first attempt while
/// every integration test still saw the *first* re-offer working; this file is where that regression
/// dies.
/// </para>
/// <para>
/// Domain-level only, per §6: no EF Core, no HTTP. The transactional coupling of count and outbox row
/// is pinned by <c>OrderTimeoutWorkerTests</c>, which needs both real tables.
/// </para>
/// </remarks>
public class OrderReofferTests
{
    private static readonly Guid OrderId = Guid.NewGuid();

    private static Order NewPendingOrder() => Order.Create(
        OrderId,
        "test-customer",
        "USD",
        [OrderLine.Create(OrderId, Guid.NewGuid(), "Widget", 10.00m, 1)]);

    private static Order ConfirmedOrder()
    {
        var order = NewPendingOrder();
        order.Confirm();
        return order;
    }

    private static Order FailedOrder()
    {
        var order = NewPendingOrder();
        order.Fail();
        return order;
    }

    [Fact]
    public void RecordReoffer_IncrementsFromZeroAndCanRepeat()
    {
        var order = NewPendingOrder();

        order.ReofferCount.Should().Be(0, "a freshly placed order has never been re-offered");

        order.RecordReoffer();
        order.ReofferCount.Should().Be(1);

        // Not one-shot: the age-multiple schedule T, 2T, 3T needs the count to climb until the bound
        // — which the worker enforces, not the aggregate.
        order.RecordReoffer();
        order.ReofferCount.Should().Be(2);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RecordReoffer_ThrowsOnASettledOrder(bool confirmed)
    {
        var order = confirmed ? ConfirmedOrder() : FailedOrder();

        var act = () => order.RecordReoffer();

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*only a Pending order can be re-offered*",
                "a settled order was answered; counting a re-offer against it would let a worker bug " +
                "re-ask Stock about goods already committed or refused");

        order.ReofferCount.Should().Be(0, "the guard runs before the mutation (§4.2)");
    }

    [Fact]
    public void RecordReoffer_PreservesStatusAndPlacedAt()
    {
        var order = NewPendingOrder();
        var placedAt = order.PlacedAtUtc;

        order.RecordReoffer();

        order.Status.Should().Be(OrderStatus.Pending, "a re-offer asks for fulfilment, it does not perform it");
        order.PlacedAtUtc.Should().Be(placedAt,
            "the age-multiple schedule measures from placement; moving it would postpone the next attempt");
    }

    [Fact]
    public void RecordReoffer_LeavesUpdatedAtNullBecauseEligibilityDependsOnIt()
    {
        var order = NewPendingOrder();

        order.UpdatedAtUtc.Should().BeNull();

        order.RecordReoffer();

        order.UpdatedAtUtc.Should().BeNull(
            "the worker's eligibility query is UpdatedAtUtc IS NULL — stamping a re-offer there would " +
            "make the order invisible to its own next attempt and silently reduce the backstop to one shot");
    }

    [Fact]
    public void ARejectedRecordReofferLeavesTheEntityByteIdentical()
    {
        // §4.2's rule stated for this method: a rejected call changes nothing at all, so a caller that
        // catches the throw can move on without wondering what the failed call half-applied.
        var order = ConfirmedOrder();
        var countBefore = order.ReofferCount;
        var updatedBefore = order.UpdatedAtUtc;

        var act = () => order.RecordReoffer();

        act.Should().Throw<InvalidOperationException>();

        order.ReofferCount.Should().Be(countBefore);
        order.UpdatedAtUtc.Should().Be(updatedBefore);
        order.Status.Should().Be(OrderStatus.Confirmed);
    }
}
