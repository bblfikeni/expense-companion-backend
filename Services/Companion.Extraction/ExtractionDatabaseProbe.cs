using Npgsql;

namespace Companion.Extraction;

internal static class ExtractionDatabaseProbe
{
    // Keep the required privileges aligned with infra/sql/extraction-role.sql.
    private const string Query = """
        WITH extraction_column AS (
            SELECT unnest(ARRAY[
                'expense_id', 'expense_public_id', 'image_set_hash', 'status', 'overall_confidence',
                'review_required', 'started_at', 'attempt_count', 'next_attempt_at', 'completed_at',
                'rejection_reason', 'vendor', 'invoice_reference', 'suggested_document_type',
                'expense_date', 'total_amount_cents', 'vat_amount_cents', 'vat_number',
                'vendor_confidence', 'date_confidence', 'total_confidence', 'vat_amount_confidence',
                'vat_number_confidence', 'document_validity_confidence', 'vat_classification', 'is_valid_tax_invoice'
            ]) AS name
        ), result_column AS (
            SELECT unnest(ARRAY[
                'extraction_id', 'page_no', 'document_type', 'ocr_engine', 'ocr_mean_confidence',
                'proof_amount_cents', 'proof_date', 'failure_reason'
            ]) AS name
        )
        SELECT has_schema_privilege('public', 'USAGE')
            AND has_table_privilege('public.expenses', 'SELECT')
            AND has_table_privilege('public.expense_images', 'SELECT')
            AND has_table_privilege('public.expense_image_blobs', 'SELECT')
            AND has_table_privilege('public.expense_extractions', 'SELECT')
            AND has_table_privilege('public.published_receipt_events', 'SELECT')
            AND has_function_privilege('public.lock_extraction_expense(integer)', 'EXECUTE')
            AND has_column_privilege('public.expense_image_results', 'id', 'SELECT')
            AND NOT EXISTS (
                SELECT FROM extraction_column
                WHERE has_column_privilege('public.expense_extractions', name, 'INSERT') IS NOT TRUE
                    OR (name NOT IN ('expense_id', 'expense_public_id', 'image_set_hash', 'rejection_reason')
                        AND has_column_privilege('public.expense_extractions', name, 'UPDATE') IS NOT TRUE)
            )
            AND NOT EXISTS (
                SELECT FROM result_column
                WHERE has_column_privilege('public.expense_image_results', name, 'INSERT') IS NOT TRUE
            );
        """;

    public static async Task<int> CheckAsync(string connectionString)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        try
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(timeout.Token);
            await using var command = new NpgsqlCommand(Query, connection);
            if (await command.ExecuteScalarAsync(timeout.Token) is true)
                return 0;
        }
        catch (Exception exception) when (exception is NpgsqlException or OperationCanceledException or ArgumentException)
        {
            // Connection strings and server diagnostics stay out of probe output.
        }

        Console.Error.WriteLine("Extraction PostgreSQL access check failed or timed out.");
        return 1;
    }
}
