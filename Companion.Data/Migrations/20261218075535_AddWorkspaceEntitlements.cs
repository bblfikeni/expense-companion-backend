using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Companion.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddWorkspaceEntitlements : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_expenses_workspace_id",
                table: "expenses");

            migrationBuilder.AddColumn<int>(
                name: "billing_profile_id",
                table: "workspaces",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "trial_started_at",
                table: "profiles",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "created_at",
                table: "expenses",
                type: "timestamp with time zone",
                nullable: false,
                defaultValueSql: "CURRENT_TIMESTAMP");

            migrationBuilder.AddColumn<string>(
                name: "protected_subscription_token",
                table: "billing_checkouts",
                type: "text",
                nullable: true);

            // Historical workspaces had membership records but no recorded owner or capture time.
            migrationBuilder.Sql("""
                UPDATE workspaces w
                SET billing_profile_id = members.first_profile
                FROM (
                    SELECT workspace_id, MIN(profile_id) AS first_profile
                    FROM workspace_memberships GROUP BY workspace_id
                ) members
                WHERE members.workspace_id = w.id;

                UPDATE expenses e
                SET created_at = COALESCE(
                    (SELECT MIN(i.created_at) FROM expense_images i WHERE i.expense_id = e.id),
                    e.expense_date::timestamp AT TIME ZONE 'Africa/Johannesburg',
                    TIMESTAMPTZ '2000-01-01 00:00:00+02'
                );
                """);

            migrationBuilder.CreateIndex(
                name: "ix_workspaces_billing_profile_id",
                table: "workspaces",
                column: "billing_profile_id");

            migrationBuilder.CreateIndex(
                name: "ix_expenses_workspace_id_created_at_id",
                table: "expenses",
                columns: new[] { "workspace_id", "created_at", "id" });

            migrationBuilder.CreateIndex(
                name: "ix_billing_checkouts_sandbox_subscription_digest",
                table: "billing_checkouts",
                columns: new[] { "sandbox", "subscription_digest" },
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "fk_workspaces_users_billing_profile_id",
                table: "workspaces",
                column: "billing_profile_id",
                principalTable: "profiles",
                principalColumn: "id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "fk_workspaces_users_billing_profile_id",
                table: "workspaces");

            migrationBuilder.DropIndex(
                name: "ix_workspaces_billing_profile_id",
                table: "workspaces");

            migrationBuilder.DropIndex(
                name: "ix_expenses_workspace_id_created_at_id",
                table: "expenses");

            migrationBuilder.DropIndex(
                name: "ix_billing_checkouts_sandbox_subscription_digest",
                table: "billing_checkouts");

            migrationBuilder.DropColumn(
                name: "billing_profile_id",
                table: "workspaces");

            migrationBuilder.DropColumn(
                name: "trial_started_at",
                table: "profiles");

            migrationBuilder.DropColumn(
                name: "created_at",
                table: "expenses");

            migrationBuilder.DropColumn(
                name: "protected_subscription_token",
                table: "billing_checkouts");

            migrationBuilder.CreateIndex(
                name: "ix_expenses_workspace_id",
                table: "expenses",
                column: "workspace_id");
        }
    }
}
