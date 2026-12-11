using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Companion.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddReceiptExtractionReferences : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "invoice_reference",
                table: "expense_extractions",
                type: "varchar(255)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "suggested_document_type",
                table: "expense_extractions",
                type: "varchar(20)",
                nullable: true);

            migrationBuilder.Sql("""
                DO $$
                BEGIN
                    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'extraction_svc') THEN
                        GRANT INSERT (invoice_reference, suggested_document_type),
                              UPDATE (invoice_reference, suggested_document_type)
                        ON public.expense_extractions TO extraction_svc;
                    END IF;
                END $$;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "invoice_reference",
                table: "expense_extractions");

            migrationBuilder.DropColumn(
                name: "suggested_document_type",
                table: "expense_extractions");
        }
    }
}
