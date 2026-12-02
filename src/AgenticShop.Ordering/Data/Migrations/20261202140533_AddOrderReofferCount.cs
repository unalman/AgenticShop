using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AgenticShop.Ordering.Data.Migrations;

/// <inheritdoc />
public partial class _20261202140533_AddOrderReofferCount : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "reoffer_count",
            table: "orders",
            type: "integer",
            nullable: false,
            defaultValue: 0);

        migrationBuilder.AddCheckConstraint(
            name: "ck_orders_reoffer_count_non_negative",
            table: "orders",
            sql: "reoffer_count >= 0");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropCheckConstraint(
            name: "ck_orders_reoffer_count_non_negative",
            table: "orders");

        migrationBuilder.DropColumn(
            name: "reoffer_count",
            table: "orders");
    }
}
