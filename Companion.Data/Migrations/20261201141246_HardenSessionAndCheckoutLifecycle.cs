using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Companion.Data.Migrations
{
    /// <inheritdoc />
    public partial class HardenSessionAndCheckoutLifecycle : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "session_id",
                table: "refresh_tokens",
                type: "uuid",
                nullable: false,
                defaultValueSql: "gen_random_uuid()");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "reconciled_at",
                table: "billing_checkouts",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "reconciled_by",
                table: "billing_checkouts",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "reconciliation_reference",
                table: "billing_checkouts",
                type: "text",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_refresh_tokens_session_id",
                table: "refresh_tokens",
                column: "session_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_refresh_tokens_session_id",
                table: "refresh_tokens");

            migrationBuilder.DropColumn(
                name: "session_id",
                table: "refresh_tokens");

            migrationBuilder.DropColumn(
                name: "reconciled_at",
                table: "billing_checkouts");

            migrationBuilder.DropColumn(
                name: "reconciled_by",
                table: "billing_checkouts");

            migrationBuilder.DropColumn(
                name: "reconciliation_reference",
                table: "billing_checkouts");
        }
    }
}
