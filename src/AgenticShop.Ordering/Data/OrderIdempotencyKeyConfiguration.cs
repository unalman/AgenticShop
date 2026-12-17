using AgenticShop.Ordering.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace AgenticShop.Ordering.Data;

public sealed class OrderIdempotencyKeyConfiguration : IEntityTypeConfiguration<OrderIdempotencyKey>
{
    /// <summary>
    /// Named explicitly rather than left to EF's convention, because the exception handler branches
    /// on it. A lost race for the same key surfaces as a <c>23505</c> on this name and is reported
    /// as "already in use" rather than as a generic conflict.
    /// </summary>
    public const string PrimaryKeyName = "pk_order_idempotency_keys";

    public void Configure(EntityTypeBuilder<OrderIdempotencyKey> builder)
    {
        builder.ToTable("order_idempotency_keys");

        // The identity is the customer and the key together. There is no surrogate id, because the
        // whole point of the row is that a given customer's key resolves to at most one order — and
        // the customer is part of that identity, or a second customer sending the same key text
        // would be shown the first customer's order. The constraint name is unchanged: the handler
        // branches on it, and a lost race is still "already in use".
        builder.HasKey(k => new { k.CustomerId, k.Key })
            .HasName(PrimaryKeyName);

        builder.Property(k => k.Key)
            .HasMaxLength(OrderIdempotencyKey.MaxKeyLength)
            .ValueGeneratedNever();

        builder.Property(k => k.CustomerId)
            .HasMaxLength(Order.CustomerIdMaxLength)
            .IsRequired()
            .ValueGeneratedNever();

        // Nullable on purpose: null is the "claimed but not completed" state, and it is load-bearing
        // rather than merely absent. See OrderIdempotencyKey's remarks.
        builder.Property(k => k.OrderId);

        builder.Property(k => k.StatusCode);

        builder.Property(k => k.CreatedAtUtc)
            .IsRequired();

        // Derived from OrderId; not a column.
        builder.Ignore(k => k.IsCompleted);

        // Mandatory on every entity. This is the one row in Ordering with a real update path — the
        // claim is inserted, then completed — so unlike Order's the token is not inert. Only the
        // request that won the claim can complete it, but the token is what turns a bug in that
        // reasoning into a 409 rather than a silently overwritten status code.
        builder.Property<uint>("xmin")
            .IsConcurrencyToken()
            .ValueGeneratedOnAddOrUpdate();
    }
}
