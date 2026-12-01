using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Companion.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddSessionsAndExpenseLedger : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "business_type",
                table: "workspaces",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "vat_number",
                table: "workspaces",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "phone_number_verified_at",
                table: "profiles",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "category_code",
                table: "expenses",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "document_type",
                table: "expenses",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<DateOnly>(
                name: "expense_date",
                table: "expenses",
                type: "date",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "invoice_reference",
                table: "expenses",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "notes",
                table: "expenses",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "supplier_name",
                table: "expenses",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "supplier_vat_number",
                table: "expenses",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "total_amount_cents",
                table: "expenses",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "vat_amount_cents",
                table: "expenses",
                type: "bigint",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "refresh_tokens",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    profile_id = table.Column<int>(type: "integer", nullable: false),
                    token = table.Column<string>(type: "varchar(256)", maxLength: 256, nullable: false),
                    security_stamp = table.Column<string>(type: "text", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    consumed = table.Column<bool>(type: "boolean", nullable: false),
                    consumed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_refresh_tokens", x => x.id);
                    table.ForeignKey(
                        name: "fk_refresh_tokens_users_profile_id",
                        column: x => x.profile_id,
                        principalTable: "profiles",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_refresh_tokens_profile_id",
                table: "refresh_tokens",
                column: "profile_id");

            migrationBuilder.CreateIndex(
                name: "ix_refresh_tokens_token",
                table: "refresh_tokens",
                column: "token",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "refresh_tokens");

            migrationBuilder.DropColumn(
                name: "business_type",
                table: "workspaces");

            migrationBuilder.DropColumn(
                name: "vat_number",
                table: "workspaces");

            migrationBuilder.DropColumn(
                name: "phone_number_verified_at",
                table: "profiles");

            migrationBuilder.DropColumn(
                name: "category_code",
                table: "expenses");

            migrationBuilder.DropColumn(
                name: "document_type",
                table: "expenses");

            migrationBuilder.DropColumn(
                name: "expense_date",
                table: "expenses");

            migrationBuilder.DropColumn(
                name: "invoice_reference",
                table: "expenses");

            migrationBuilder.DropColumn(
                name: "notes",
                table: "expenses");

            migrationBuilder.DropColumn(
                name: "supplier_name",
                table: "expenses");

            migrationBuilder.DropColumn(
                name: "supplier_vat_number",
                table: "expenses");

            migrationBuilder.DropColumn(
                name: "total_amount_cents",
                table: "expenses");

            migrationBuilder.DropColumn(
                name: "vat_amount_cents",
                table: "expenses");
        }
    }
}
