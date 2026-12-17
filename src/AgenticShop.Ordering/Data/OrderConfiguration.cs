using AgenticShop.Ordering.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace AgenticShop.Ordering.Data;

public sealed class OrderConfiguration : IEntityTypeConfiguration<Order>
{
    /// <summary>
    /// Named explicitly rather than left to EF's convention, because the exception handler
    /// branches on it to produce an accurate conflict message.
    /// </summary>
    public const string UniqueOrderNumberIndexName = "ix_orders_order_number";

    /// <summary>
    /// Named explicitly for the same reason, and declared here rather than in
    /// <see cref="OrderLineConfiguration"/> because the relationship is navigated from this side:
    /// <see cref="Order.Lines"/> is a real collection, unlike Stock's reservation → stock item key,
    /// which deliberately has no navigation property at all.
    /// </summary>
    public const string LinesForeignKeyName = "fk_order_lines_orders";

    /// <summary>
    /// Wider than the longest current member (<c>PartiallyConfirmed</c>, 18) on purpose. Stock uses
    /// 20 for a 9-character vocabulary and would have to be migrated to add a longer member; the
    /// extra bytes cost nothing and the alignment guard asserts the longest name still fits.
    /// </summary>
    private const int StatusMaxLength = 30;

    public void Configure(EntityTypeBuilder<Order> builder)
    {
        // CHECK constraint SQL is passed through verbatim, so it must name the columns as they
        // exist after snake_case naming.
        builder.ToTable("orders", table =>
        {
            // Defence in depth. Order already guards both, and xmin closes the concurrent-write
            // path, so a violation here means this assembly has a bug — which is why the handler
            // reports it as a 500 rather than a client error.
            table.HasCheckConstraint("ck_orders_total_amount_non_negative", "total_amount >= 0");

            // Adding a member to OrderStatus without extending this list makes inserts fail
            // loudly, which is the intended behaviour: the schema and the enum are one vocabulary.
            table.HasCheckConstraint(
                "ck_orders_status_known",
                "status IN ('Pending', 'Confirmed', 'Failed', 'PartiallyConfirmed')");

            // Defence in depth for O24's counter, same reasoning as total_amount: RecordReoffer only
            // ever increments, so a negative value means this assembly has a bug — which is why the
            // handler reports 23514 as a 500 rather than translating it to a client error.
            table.HasCheckConstraint("ck_orders_reoffer_count_non_negative", "reoffer_count >= 0");
        });

        builder.HasKey(o => o.Id);

        // The owner's sub. No database default: the migration backfills existing rows with
        // 'legacy-unowned' and then drops the default, so every row written afterwards carries a
        // real customer — a default here would let an INSERT that forgot the column silently
        // create an unowned order.
        builder.Property(o => o.CustomerId)
            .HasMaxLength(Order.CustomerIdMaxLength)
            .IsRequired();

        builder.Property(o => o.OrderNumber)
            .HasMaxLength(Order.OrderNumberMaxLength)
            .IsRequired();

        builder.HasIndex(o => o.OrderNumber)
            .HasDatabaseName(UniqueOrderNumberIndexName)
            .IsUnique();

        builder.Property(o => o.Status)
            .HasConversion<string>()
            .HasMaxLength(StatusMaxLength)
            .IsRequired();

        builder.Property(o => o.Currency)
            .HasMaxLength(Order.CurrencyLength)
            .IsRequired();

        builder.Property(o => o.TotalAmount)
            .HasPrecision(18, 2);

        builder.Property(o => o.PlacedAtUtc)
            .IsRequired();

        // Nullable, and deliberately not defaulted to placed_at_utc: null means the row has never
        // been updated, which is a fact worth being able to read off a stranded Pending order.
        builder.Property(o => o.UpdatedAtUtc);

        // O24's re-offer counter. HasDefaultValue(0) so existing rows — every order placed before this
        // migration — start eligible rather than null, and so an INSERT that omits the column (none of
        // ours does; EF always writes mapped properties) still lands on zero. Not nullable: "never
        // re-offered" and "no count recorded" are the same fact here, unlike UpdatedAtUtc, where the
        // distinction is the point.
        builder.Property(o => o.ReofferCount)
            .HasDefaultValue(0)
            .IsRequired();

        // Derived from Status; not a column.
        builder.Ignore(o => o.IsTerminal);

        // Cascade, not Restrict: a line is part of the order aggregate and cannot outlive it.
        // Stock's reservation → stock item key is Restrict for the opposite reason — a reservation
        // is an audit trail that must survive whatever happens to the counter it was taken against.
        builder.HasMany(o => o.Lines)
            .WithOne()
            .HasForeignKey(l => l.OrderId)
            .HasConstraintName(LinesForeignKeyName)
            .OnDelete(DeleteBehavior.Cascade);

        // Lines is exposed as IReadOnlyCollection over a readonly List<OrderLine>, so EF must
        // materialise through the field rather than the property.
        builder.Navigation(o => o.Lines)
            .UsePropertyAccessMode(PropertyAccessMode.Field);

        // Mandatory on every entity, and no longer inert. Phase 0 wrote an order once and already
        // terminal, so nothing could conflict on it; Phase 2's outcome consumer updates the row it
        // transitions, which makes a concurrent write reachable for the first time. The inbox catches
        // the ordinary case — a redelivery of the same message — but the token is the last line of
        // defence against two deliveries racing, and it costs nothing to keep.
        builder.Property<uint>("xmin")
            .IsConcurrencyToken()
            .ValueGeneratedOnAddOrUpdate();
    }
}
