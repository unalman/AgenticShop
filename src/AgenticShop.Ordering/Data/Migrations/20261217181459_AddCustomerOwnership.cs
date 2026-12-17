using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AgenticShop.Ordering.Data.Migrations;

/// <inheritdoc />
public partial class _20261217181459_AddCustomerOwnership : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // Existing orders predate ownership. The column arrives nullable with a sentinel default,
        // which backfills every existing row with 'legacy-unowned'; it is then tightened to NOT
        // NULL and the default dropped, so the database has no default afterwards and every row
        // written from here on carries a real customer. A lingering default would let an INSERT
        // that forgot the column silently create an unowned order.
        migrationBuilder.AddColumn<string>(
            name: "customer_id",
            table: "orders",
            type: "character varying(128)",
            maxLength: 128,
            nullable: true,
            defaultValue: "legacy-unowned");

        migrationBuilder.AlterColumn<string>(
            name: "customer_id",
            table: "orders",
            type: "character varying(128)",
            maxLength: 128,
            nullable: false,
            oldClrType: typeof(string),
            oldType: "character varying(128)",
            oldMaxLength: 128,
            oldNullable: true);

        migrationBuilder.Sql("ALTER TABLE orders ALTER COLUMN customer_id DROP DEFAULT;");

        // The primary key becomes (customer_id, key): the same key text from two customers is two
        // claims, not one shared order. Dropped and re-added under the unchanged name — the
        // exception handler branches on it — and no row is lost: the backfill gives every existing
        // claim a customer before the composite key is built, and (legacy-unowned, key) is unique
        // wherever (key) was.
        migrationBuilder.DropPrimaryKey(
            name: "pk_order_idempotency_keys",
            table: "order_idempotency_keys");

        migrationBuilder.AddColumn<string>(
            name: "customer_id",
            table: "order_idempotency_keys",
            type: "character varying(128)",
            maxLength: 128,
            nullable: true,
            defaultValue: "legacy-unowned");

        migrationBuilder.AlterColumn<string>(
            name: "customer_id",
            table: "order_idempotency_keys",
            type: "character varying(128)",
            maxLength: 128,
            nullable: false,
            oldClrType: typeof(string),
            oldType: "character varying(128)",
            oldMaxLength: 128,
            oldNullable: true);

        migrationBuilder.Sql("ALTER TABLE order_idempotency_keys ALTER COLUMN customer_id DROP DEFAULT;");

        migrationBuilder.AddPrimaryKey(
            name: "pk_order_idempotency_keys",
            table: "order_idempotency_keys",
            columns: new[] { "customer_id", "key" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropPrimaryKey(
            name: "pk_order_idempotency_keys",
            table: "order_idempotency_keys");

        migrationBuilder.DropColumn(
            name: "customer_id",
            table: "orders");

        migrationBuilder.DropColumn(
            name: "customer_id",
            table: "order_idempotency_keys");

        migrationBuilder.AddPrimaryKey(
            name: "pk_order_idempotency_keys",
            table: "order_idempotency_keys",
            column: "key");
    }
}
