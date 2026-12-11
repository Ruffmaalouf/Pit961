using GarageOS.Tests.Integration.TestSupport;
using Microsoft.EntityFrameworkCore;

namespace GarageOS.Tests.Integration.Schema;

/// <summary>
/// KI-5 / KI-9: catalog-level proof that the indexes and constraints the model declares
/// actually exist in the migrated database with the right shape -- so an index silently
/// collapsing (KI-9: two HasIndex calls on one column merging into one) or a migration
/// dropping a filter/uniqueness/check is caught, rather than inferred from the model.
/// </summary>
[Collection("Integration")]
public class SchemaCatalogTests(IntegrationTestFixture fixture)
{
    private async Task<Dictionary<string, string>> IndexDefinitionsAsync(string table)
    {
        await using var db = fixture.CreateAppDbContext(new FakeCurrentTenant());
        var rows = await db.Database
            .SqlQuery<IndexRow>($"SELECT indexname AS \"Name\", indexdef AS \"Definition\" FROM pg_indexes WHERE schemaname = 'public' AND tablename = {table}")
            .ToListAsync();
        return rows.ToDictionary(r => r.Name, r => r.Definition);
    }

    private async Task<Dictionary<string, string>> ConstraintDefinitionsAsync(string table)
    {
        await using var db = fixture.CreateAppDbContext(new FakeCurrentTenant());
        var rows = await db.Database
            .SqlQuery<IndexRow>($"""
                SELECT c.conname AS "Name", pg_get_constraintdef(c.oid) AS "Definition"
                FROM pg_constraint c JOIN pg_class t ON t.oid = c.conrelid
                JOIN pg_namespace n ON n.oid = t.relnamespace
                WHERE n.nspname = 'public' AND t.relname = {table}
                """)
            .ToListAsync();
        return rows.ToDictionary(r => r.Name, r => r.Definition);
    }

    private async Task<string?> ColumnDefaultAsync(string table, string column)
    {
        await using var db = fixture.CreateAppDbContext(new FakeCurrentTenant());
        return (await db.Database
            .SqlQuery<string?>($"SELECT column_default AS \"Value\" FROM information_schema.columns WHERE table_schema = 'public' AND table_name = {table} AND column_name = {column}")
            .ToListAsync()).SingleOrDefault();
    }

    [Fact]
    public async Task Invoices_HaveAllDeclaredIndexes_WithCorrectShape()
    {
        var idx = await IndexDefinitionsAsync("invoices");

        Assert.Contains("UNIQUE", idx["invoices_number_idx"]);
        Assert.Contains("(garage_id, invoice_number)", idx["invoices_number_idx"]);
        Assert.DoesNotContain("UNIQUE", idx["invoices_job_idx"]);
        Assert.Contains("(job_id)", idx["invoices_job_idx"]);
        // KI-9: the second job_id index must exist separately and keep uniqueness + filter.
        Assert.Contains("UNIQUE", idx["invoices_job_active_idx"]);
        Assert.Contains("(job_id)", idx["invoices_job_active_idx"]);
        Assert.Contains("voided", idx["invoices_job_active_idx"]);
        Assert.Contains("(garage_id, status)", idx["invoices_garage_status_idx"]);
        Assert.Contains("(garage_id, job_id)", idx["invoices_garage_job_idx"]);
        Assert.Contains("(estimate_id)", idx["invoices_estimate_idx"]);
        Assert.Contains("IS NOT NULL", idx["invoices_estimate_idx"]);
    }

    [Fact]
    public async Task Invoices_HaveCheckConstraints_ForeignKeys_AndDefaults()
    {
        var cons = await ConstraintDefinitionsAsync("invoices");

        Assert.Contains("void_reason IS NOT NULL", cons["ck_invoices_void_reason"]);
        Assert.Contains("voided_at IS NULL", cons["ck_invoices_void_reason"]);
        Assert.Contains("unpaid", cons["ck_invoices_status"]);
        Assert.Contains("total >= ", cons["ck_invoices_total_nonnegative"]);
        Assert.Contains("subtotal >= ", cons["ck_invoices_subtotal_nonnegative"]);
        Assert.Contains("discount_amount >= ", cons["ck_invoices_discount_nonnegative"]);
        Assert.Contains("total_paid >= ", cons["ck_invoices_total_paid_nonnegative"]);
        Assert.Contains("REFERENCES estimates(id)", cons["fk_invoices_estimates_estimate_id"]);

        Assert.Contains("unpaid", await ColumnDefaultAsync("invoices", "status"));
        Assert.StartsWith("0", (await ColumnDefaultAsync("invoices", "total_paid"))?.TrimStart('(', '\''));
        Assert.NotNull(await ColumnDefaultAsync("invoices", "tax_amount"));
        Assert.NotNull(await ColumnDefaultAsync("invoices", "discount_amount"));
    }

    [Fact]
    public async Task Payments_HaveIdempotencyUniqueIndex_AndRecordedAtDefault()
    {
        var idx = await IndexDefinitionsAsync("payments");

        Assert.Contains("UNIQUE", idx["payments_idempotency_idx"]);
        Assert.Contains("(garage_id, idempotency_key)", idx["payments_idempotency_idx"]);
        Assert.Contains("(invoice_id)", idx["payments_invoice_idx"]);
        Assert.Contains("now()", await ColumnDefaultAsync("payments", "recorded_at"));
    }

    [Fact]
    public async Task PaymentIntents_TableIndexesAndForeignKeys_Exist()
    {
        var idx = await IndexDefinitionsAsync("payment_intents");
        var cons = await ConstraintDefinitionsAsync("payment_intents");

        Assert.Contains("UNIQUE", idx["payment_intents_key_idx"]);
        Assert.Contains("(garage_id, idempotency_key)", idx["payment_intents_key_idx"]);
        Assert.Contains("(invoice_id)", idx["payment_intents_invoice_idx"]);
        Assert.Contains("REFERENCES garages(id)", cons["fk_payment_intents_garages_garage_id"]);
        Assert.Contains("REFERENCES invoices(id)", cons["fk_payment_intents_invoices_invoice_id"]);
        Assert.Contains("REFERENCES users(id)", cons["fk_payment_intents_users_created_by"]);
        Assert.Contains("now()", await ColumnDefaultAsync("payment_intents", "created_at"));
    }

    [Fact]
    public async Task Garages_KeepBothAccountIndexes_Ki9()
    {
        var idx = await IndexDefinitionsAsync("garages");

        Assert.True(idx.ContainsKey("garages_account_idx"), "garages_account_idx missing (KI-9 collapse).");
        Assert.True(idx.ContainsKey("garages_account_active_idx"), "garages_account_active_idx missing (KI-9 collapse).");
        Assert.Contains("(account_id)", idx["garages_account_idx"]);
        Assert.Contains("(account_id)", idx["garages_account_active_idx"]);
    }

    private sealed class IndexRow
    {
        public string Name { get; set; } = string.Empty;
        public string Definition { get; set; } = string.Empty;
    }
}
