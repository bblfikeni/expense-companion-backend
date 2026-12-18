using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Companion.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddImageDraftRetention : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "draft_last_activity_at",
                table: "expenses",
                type: "timestamp with time zone",
                nullable: false,
                defaultValueSql: "CURRENT_TIMESTAMP");

            migrationBuilder.CreateIndex(
                name: "ix_expenses_draft_last_activity_at_id",
                table: "expenses",
                columns: new[] { "draft_last_activity_at", "id" },
                filter: "status IN ('None', 'Uploaded')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_expenses_draft_last_activity_at_id",
                table: "expenses");

            migrationBuilder.DropColumn(
                name: "draft_last_activity_at",
                table: "expenses");
        }
    }
}
