using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace GarageOS.Infrastructure.Data.Migrations.App
{
    /// <inheritdoc />
    public partial class FixRoundDiscountPercentAndOpenIntentIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "discount_percent",
                table: "estimates",
                type: "numeric(7,4)",
                precision: 7,
                scale: 4,
                nullable: false,
                defaultValue: 0m);

            // Hand-added: backfill the percent behind existing discounts (4 dp, capped to the
            // column's 0..100 range) so a partially approved legacy estimate can still be
            // invoiced with the same percent on its approved lines.
            migrationBuilder.Sql("""
                UPDATE estimates
                SET discount_percent = LEAST(100, GREATEST(0, ROUND(discount_amount * 100 / subtotal, 4)))
                WHERE discount_amount > 0 AND subtotal > 0;
                """);

            // Hand-added: the unique partial index below allows ONE unconsumed intent per
            // (garage, invoice, user). Older data may hold several (intents were unbounded);
            // keep the newest open one per triple and drop the other never-used keys.
            migrationBuilder.Sql("""
                DELETE FROM payment_intents p
                USING payment_intents q
                WHERE p.consumed_at IS NULL AND q.consumed_at IS NULL
                  AND p.garage_id = q.garage_id AND p.invoice_id = q.invoice_id AND p.created_by = q.created_by
                  AND (p.created_at < q.created_at OR (p.created_at = q.created_at AND p.id < q.id));
                """);

            migrationBuilder.CreateIndex(
                name: "payment_intents_open_per_user_idx",
                table: "payment_intents",
                columns: new[] { "garage_id", "invoice_id", "created_by" },
                unique: true,
                filter: "consumed_at IS NULL");

            migrationBuilder.AddCheckConstraint(
                name: "ck_estimates_discount_percent",
                table: "estimates",
                sql: "discount_percent >= 0 AND discount_percent <= 100");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "payment_intents_open_per_user_idx",
                table: "payment_intents");

            migrationBuilder.DropCheckConstraint(
                name: "ck_estimates_discount_percent",
                table: "estimates");

            migrationBuilder.DropColumn(
                name: "discount_percent",
                table: "estimates");
        }
    }
}
