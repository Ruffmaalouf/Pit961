using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace GarageOS.Infrastructure.Data.Migrations.App
{
    /// <inheritdoc />
    public partial class AddInvoicePaymentIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "invoices_garage_job_idx",
                table: "invoices",
                columns: new[] { "garage_id", "job_id" });

            migrationBuilder.CreateIndex(
                name: "invoices_garage_status_idx",
                table: "invoices",
                columns: new[] { "garage_id", "status" });

            migrationBuilder.CreateIndex(
                name: "invoices_job_active_idx",
                table: "invoices",
                column: "job_id",
                unique: true,
                filter: "status <> 'voided'");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "invoices_garage_job_idx",
                table: "invoices");

            migrationBuilder.DropIndex(
                name: "invoices_garage_status_idx",
                table: "invoices");

            migrationBuilder.DropIndex(
                name: "invoices_job_active_idx",
                table: "invoices");
        }
    }
}
