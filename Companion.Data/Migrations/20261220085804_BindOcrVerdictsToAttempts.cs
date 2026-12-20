using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Companion.Data.Migrations
{
    /// <inheritdoc />
    public partial class BindOcrVerdictsToAttempts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "primary_attempt_id",
                table: "benchmark_verdicts",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "shadow_attempt_id",
                table: "benchmark_verdicts",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "attempt_id",
                table: "benchmark_engine_results",
                type: "uuid",
                nullable: true);

            migrationBuilder.Sql("UPDATE benchmark_engine_results SET attempt_id = gen_random_uuid()");
            migrationBuilder.AlterColumn<Guid>(
                name: "attempt_id",
                table: "benchmark_engine_results",
                type: "uuid",
                nullable: false,
                oldClrType: typeof(Guid),
                oldType: "uuid",
                oldNullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "primary_attempt_id",
                table: "benchmark_verdicts");

            migrationBuilder.DropColumn(
                name: "shadow_attempt_id",
                table: "benchmark_verdicts");

            migrationBuilder.DropColumn(
                name: "attempt_id",
                table: "benchmark_engine_results");
        }
    }
}
