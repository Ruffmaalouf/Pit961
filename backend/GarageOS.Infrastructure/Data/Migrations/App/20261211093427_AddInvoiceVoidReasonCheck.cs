using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace GarageOS.Infrastructure.Data.Migrations.App
{
    /// <inheritdoc />
    /// <remarks>
    /// P2-WP6 (+ P2-WP10 KI-5 rider): adds ck_invoices_void_reason
    /// (voided_at IS NULL OR void_reason IS NOT NULL) and explicit column defaults on
    /// invoices.status ('unpaid'), total_paid/tax_amount/discount_amount (0). Also registers
    /// the EF Core "xmin" shadow property (IsRowVersion) on InvoiceConfiguration as the
    /// optimistic-concurrency token; `dotnet ef migrations add` scaffolds a spurious
    /// AddColumn/DropColumn for it which is hand-removed here, exactly as
    /// AddRepairTaskJobPartConcurrencyTokens/AddEstimateConcurrencyToken document --
    /// Postgres's built-in "xmin" system column already exists on every table and Postgres
    /// rejects adding a column by that name.
    /// </remarks>
    public partial class AddInvoiceVoidReasonCheck : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<decimal>(
                name: "total_paid",
                table: "invoices",
                type: "numeric(12,2)",
                precision: 12,
                scale: 2,
                nullable: false,
                defaultValue: 0m,
                oldClrType: typeof(decimal),
                oldType: "numeric(12,2)",
                oldPrecision: 12,
                oldScale: 2);

            migrationBuilder.AlterColumn<decimal>(
                name: "tax_amount",
                table: "invoices",
                type: "numeric(12,2)",
                precision: 12,
                scale: 2,
                nullable: false,
                defaultValue: 0m,
                oldClrType: typeof(decimal),
                oldType: "numeric(12,2)",
                oldPrecision: 12,
                oldScale: 2);

            migrationBuilder.AlterColumn<string>(
                name: "status",
                table: "invoices",
                type: "character varying(32)",
                maxLength: 32,
                nullable: false,
                defaultValue: "unpaid",
                oldClrType: typeof(string),
                oldType: "character varying(32)",
                oldMaxLength: 32);

            migrationBuilder.AlterColumn<decimal>(
                name: "discount_amount",
                table: "invoices",
                type: "numeric(12,2)",
                precision: 12,
                scale: 2,
                nullable: false,
                defaultValue: 0m,
                oldClrType: typeof(decimal),
                oldType: "numeric(12,2)",
                oldPrecision: 12,
                oldScale: 2);

            // xmin AddColumn hand-removed -- see remarks above.

            migrationBuilder.AddCheckConstraint(
                name: "ck_invoices_void_reason",
                table: "invoices",
                sql: "voided_at IS NULL OR void_reason IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_invoices_void_reason",
                table: "invoices");

            // xmin DropColumn hand-removed -- see remarks above.

            migrationBuilder.AlterColumn<decimal>(
                name: "total_paid",
                table: "invoices",
                type: "numeric(12,2)",
                precision: 12,
                scale: 2,
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "numeric(12,2)",
                oldPrecision: 12,
                oldScale: 2,
                oldDefaultValue: 0m);

            migrationBuilder.AlterColumn<decimal>(
                name: "tax_amount",
                table: "invoices",
                type: "numeric(12,2)",
                precision: 12,
                scale: 2,
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "numeric(12,2)",
                oldPrecision: 12,
                oldScale: 2,
                oldDefaultValue: 0m);

            migrationBuilder.AlterColumn<string>(
                name: "status",
                table: "invoices",
                type: "character varying(32)",
                maxLength: 32,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "character varying(32)",
                oldMaxLength: 32,
                oldDefaultValue: "unpaid");

            migrationBuilder.AlterColumn<decimal>(
                name: "discount_amount",
                table: "invoices",
                type: "numeric(12,2)",
                precision: 12,
                scale: 2,
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "numeric(12,2)",
                oldPrecision: 12,
                oldScale: 2,
                oldDefaultValue: 0m);
        }
    }
}
