using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Companion.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddExtractionOcrEngine : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_expense_extractions_expense_id_image_set_hash",
                table: "expense_extractions");

            migrationBuilder.DropIndex(
                name: "ix_expense_extractions_expense_public_id",
                table: "expense_extractions");

            migrationBuilder.AddColumn<string>(
                name: "ocr_engine",
                table: "expense_extractions",
                type: "character varying(50)",
                maxLength: 50,
                nullable: false,
                defaultValue: "Tesseract");

            migrationBuilder.Sql("""
                DO $$
                BEGIN
                    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'extraction_svc') THEN
                        GRANT INSERT (ocr_engine) ON public.expense_extractions TO extraction_svc;
                    END IF;
                END $$;
                """);

            migrationBuilder.CreateIndex(
                name: "ix_expense_extractions_expense_id_image_set_hash_ocr_engine",
                table: "expense_extractions",
                columns: new[] { "expense_id", "image_set_hash", "ocr_engine" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_expense_extractions_expense_public_id_ocr_engine_image_set_",
                table: "expense_extractions",
                columns: new[] { "expense_public_id", "ocr_engine", "image_set_hash" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_expense_extractions_expense_id_image_set_hash_ocr_engine",
                table: "expense_extractions");

            migrationBuilder.DropIndex(
                name: "ix_expense_extractions_expense_public_id_ocr_engine_image_set_",
                table: "expense_extractions");

            migrationBuilder.DropColumn(
                name: "ocr_engine",
                table: "expense_extractions");

            migrationBuilder.CreateIndex(
                name: "ix_expense_extractions_expense_id_image_set_hash",
                table: "expense_extractions",
                columns: new[] { "expense_id", "image_set_hash" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_expense_extractions_expense_public_id",
                table: "expense_extractions",
                column: "expense_public_id",
                unique: true);
        }
    }
}
