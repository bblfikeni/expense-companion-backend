using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Companion.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddOcrBenchmark : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "benchmark_images",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    sha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    name = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: false),
                    category = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    language = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    source = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    is_benchmark = table.Column<bool>(type: "boolean", nullable: false),
                    jpeg = table.Column<byte[]>(type: "bytea", nullable: false),
                    added_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_benchmark_images", x => x.id);
                    table.CheckConstraint("ck_benchmark_images_source", "source = 'synthetic'");
                });

            migrationBuilder.CreateTable(
                name: "benchmark_engine_results",
                columns: table => new
                {
                    image_id = table.Column<Guid>(type: "uuid", nullable: false),
                    engine = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    version = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    fields = table.Column<string>(type: "jsonb", nullable: true),
                    raw_text = table.Column<string>(type: "text", nullable: true),
                    boxes = table.Column<string>(type: "jsonb", nullable: true),
                    error = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    latency_ms = table.Column<double>(type: "double precision", nullable: false),
                    cpu_ms = table.Column<double>(type: "double precision", nullable: true),
                    peak_rss_ki_b = table.Column<long>(type: "bigint", nullable: true),
                    started_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_benchmark_engine_results", x => new { x.image_id, x.engine });
                    table.CheckConstraint("ck_benchmark_engine_results_engine", "engine IN ('Tesseract', 'PaddleOCR-PP-OCRv5')");
                    table.ForeignKey(
                        name: "fk_benchmark_engine_results_benchmark_images_image_id",
                        column: x => x.image_id,
                        principalTable: "benchmark_images",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "benchmark_verdicts",
                columns: table => new
                {
                    image_id = table.Column<Guid>(type: "uuid", nullable: false),
                    choice = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    reviewer = table.Column<Guid>(type: "uuid", nullable: false),
                    reviewed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    notes = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_benchmark_verdicts", x => x.image_id);
                    table.CheckConstraint("ck_benchmark_verdicts_choice", "choice IN ('Tesseract', 'PaddleOCR-PP-OCRv5', 'tie', 'neither')");
                    table.ForeignKey(
                        name: "fk_benchmark_verdicts_benchmark_images_image_id",
                        column: x => x.image_id,
                        principalTable: "benchmark_images",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "ground_truth",
                columns: table => new
                {
                    image_id = table.Column<Guid>(type: "uuid", nullable: false),
                    fields = table.Column<string>(type: "jsonb", nullable: false),
                    labeller = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    labelled_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    notes = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_ground_truth", x => x.image_id);
                    table.ForeignKey(
                        name: "fk_ground_truth_benchmark_images_image_id",
                        column: x => x.image_id,
                        principalTable: "benchmark_images",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_benchmark_images_is_benchmark_name_id",
                table: "benchmark_images",
                columns: new[] { "is_benchmark", "name", "id" });

            migrationBuilder.CreateIndex(
                name: "ix_benchmark_images_sha256",
                table: "benchmark_images",
                column: "sha256",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "benchmark_engine_results");

            migrationBuilder.DropTable(
                name: "benchmark_verdicts");

            migrationBuilder.DropTable(
                name: "ground_truth");

            migrationBuilder.DropTable(
                name: "benchmark_images");
        }
    }
}
