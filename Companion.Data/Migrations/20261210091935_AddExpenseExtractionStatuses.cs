using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Companion.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddExpenseExtractionStatuses : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "expense_extraction_statuses",
                columns: table => new
                {
                    code = table.Column<string>(type: "varchar(20)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_expense_extraction_statuses", x => x.code);
                });

            migrationBuilder.InsertData(
                table: "expense_extraction_statuses",
                column: "code",
                values: new object[]
                {
                    "Failed",
                    "NeedsReview",
                    "None",
                    "Processing",
                    "Qualified",
                    "Rejected",
                    "RetryPending"
                });

            migrationBuilder.CreateIndex(
                name: "ix_expense_extractions_status",
                table: "expense_extractions",
                column: "status");

            migrationBuilder.AddForeignKey(
                name: "fk_expense_extractions_expense_extraction_statuses_status",
                table: "expense_extractions",
                column: "status",
                principalTable: "expense_extraction_statuses",
                principalColumn: "code",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "fk_expense_extractions_expense_extraction_statuses_status",
                table: "expense_extractions");

            migrationBuilder.DropTable(
                name: "expense_extraction_statuses");

            migrationBuilder.DropIndex(
                name: "ix_expense_extractions_status",
                table: "expense_extractions");
        }
    }
}
