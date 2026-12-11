using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace GarageOS.Infrastructure.Data.Migrations.App
{
    /// <summary>
    /// Security re-verification (LOW): an invoice is never negative -- CHECK constraints on
    /// subtotal/discount_amount/total/total_paid &gt;= 0, the database backstop behind
    /// InvoiceService's DiscountExceedsTotal refusal. Adding them validates existing rows: on a
    /// database that already holds a negative invoice this migration fails (by design) and
    /// that row must be corrected first.
    /// </summary>
    public partial class AddInvoiceAmountChecks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddCheckConstraint(
                name: "ck_invoices_discount_nonnegative",
                table: "invoices",
                sql: "discount_amount >= 0");

            migrationBuilder.AddCheckConstraint(
                name: "ck_invoices_subtotal_nonnegative",
                table: "invoices",
                sql: "subtotal >= 0");

            migrationBuilder.AddCheckConstraint(
                name: "ck_invoices_total_nonnegative",
                table: "invoices",
                sql: "total >= 0");

            migrationBuilder.AddCheckConstraint(
                name: "ck_invoices_total_paid_nonnegative",
                table: "invoices",
                sql: "total_paid >= 0");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_invoices_discount_nonnegative",
                table: "invoices");

            migrationBuilder.DropCheckConstraint(
                name: "ck_invoices_subtotal_nonnegative",
                table: "invoices");

            migrationBuilder.DropCheckConstraint(
                name: "ck_invoices_total_nonnegative",
                table: "invoices");

            migrationBuilder.DropCheckConstraint(
                name: "ck_invoices_total_paid_nonnegative",
                table: "invoices");
        }
    }
}
