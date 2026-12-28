using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Companion.Data.Migrations;

public partial class RenameProfileForeignKeys : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // The original OTP migration created the "profiles" name in PostgreSQL.
        migrationBuilder.Sql("""
            ALTER TABLE billing_checkouts RENAME CONSTRAINT fk_billing_checkouts_users_profile_id TO fk_billing_checkouts_profile_profile_id;
            ALTER TABLE expense_images RENAME CONSTRAINT fk_expense_images_users_uploaded_by_profile_id TO fk_expense_images_profile_uploaded_by_profile_id;
            ALTER TABLE otp_codes RENAME CONSTRAINT fk_otp_codes_profiles_profile_id TO fk_otp_codes_profile_profile_id;
            ALTER TABLE refresh_tokens RENAME CONSTRAINT fk_refresh_tokens_users_profile_id TO fk_refresh_tokens_profile_profile_id;
            ALTER TABLE workspace_memberships RENAME CONSTRAINT fk_workspace_memberships_users_profile_id TO fk_workspace_memberships_profile_profile_id;
            ALTER TABLE workspaces RENAME CONSTRAINT fk_workspaces_users_billing_profile_id TO fk_workspaces_profile_billing_profile_id;
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            ALTER TABLE billing_checkouts RENAME CONSTRAINT fk_billing_checkouts_profile_profile_id TO fk_billing_checkouts_users_profile_id;
            ALTER TABLE expense_images RENAME CONSTRAINT fk_expense_images_profile_uploaded_by_profile_id TO fk_expense_images_users_uploaded_by_profile_id;
            ALTER TABLE otp_codes RENAME CONSTRAINT fk_otp_codes_profile_profile_id TO fk_otp_codes_profiles_profile_id;
            ALTER TABLE refresh_tokens RENAME CONSTRAINT fk_refresh_tokens_profile_profile_id TO fk_refresh_tokens_users_profile_id;
            ALTER TABLE workspace_memberships RENAME CONSTRAINT fk_workspace_memberships_profile_profile_id TO fk_workspace_memberships_users_profile_id;
            ALTER TABLE workspaces RENAME CONSTRAINT fk_workspaces_profile_billing_profile_id TO fk_workspaces_users_billing_profile_id;
            """);
    }
}
