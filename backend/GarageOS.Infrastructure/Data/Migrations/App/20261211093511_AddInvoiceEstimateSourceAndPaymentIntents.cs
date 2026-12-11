using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace GarageOS.Infrastructure.Data.Migrations.App
{
    /// <inheritdoc />
    public partial class AddInvoiceEstimateSourceAndPaymentIntents : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<DateTimeOffset>(
                name: "recorded_at",
                table: "payments",
                type: "timestamp with time zone",
                nullable: false,
                defaultValueSql: "now()",
                oldClrType: typeof(DateTimeOffset),
                oldType: "timestamp with time zone");

            migrationBuilder.AddColumn<Guid>(
                name: "estimate_id",
                table: "invoices",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "payment_intents",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    garage_id = table.Column<Guid>(type: "uuid", nullable: false),
                    invoice_id = table.Column<Guid>(type: "uuid", nullable: false),
                    idempotency_key = table.Column<Guid>(type: "uuid", nullable: false),
                    created_by = table.Column<Guid>(type: "uuid", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
                    consumed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_payment_intents", x => x.id);
                    table.ForeignKey(
                        name: "fk_payment_intents_garages_garage_id",
                        column: x => x.garage_id,
                        principalTable: "garages",
                        principalColumn: "id");
                    table.ForeignKey(
                        name: "fk_payment_intents_invoices_invoice_id",
                        column: x => x.invoice_id,
                        principalTable: "invoices",
                        principalColumn: "id");
                    table.ForeignKey(
                        name: "fk_payment_intents_users_created_by",
                        column: x => x.created_by,
                        principalTable: "users",
                        principalColumn: "id");
                });

            migrationBuilder.CreateIndex(
                name: "invoices_estimate_idx",
                table: "invoices",
                column: "estimate_id",
                filter: "estimate_id IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ix_payment_intents_created_by",
                table: "payment_intents",
                column: "created_by");

            migrationBuilder.CreateIndex(
                name: "payment_intents_invoice_idx",
                table: "payment_intents",
                column: "invoice_id");

            migrationBuilder.CreateIndex(
                name: "payment_intents_key_idx",
                table: "payment_intents",
                columns: new[] { "garage_id", "idempotency_key" },
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "fk_invoices_estimates_estimate_id",
                table: "invoices",
                column: "estimate_id",
                principalTable: "estimates",
                principalColumn: "id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "fk_invoices_estimates_estimate_id",
                table: "invoices");

            migrationBuilder.DropTable(
                name: "payment_intents");

            migrationBuilder.DropIndex(
                name: "invoices_estimate_idx",
                table: "invoices");

            migrationBuilder.DropColumn(
                name: "estimate_id",
                table: "invoices");

            migrationBuilder.AlterColumn<DateTimeOffset>(
                name: "recorded_at",
                table: "payments",
                type: "timestamp with time zone",
                nullable: false,
                oldClrType: typeof(DateTimeOffset),
                oldType: "timestamp with time zone",
                oldDefaultValueSql: "now()");
        }
    }
}
