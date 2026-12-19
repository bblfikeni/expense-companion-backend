using Companion.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Companion.Data;

internal static class OcrBenchmarkModel
{
    public static void Configure(ModelBuilder builder)
    {
        builder.Entity<BenchmarkImage>(entity =>
        {
            entity.ToTable("benchmark_images", table => table.HasCheckConstraint(
                "ck_benchmark_images_source", "source = 'synthetic'"));
            entity.HasKey(row => row.Id);
            entity.HasIndex(row => row.Sha256).IsUnique();
            entity.HasIndex(row => new { row.IsBenchmark, row.Name, row.Id });
            entity.Property(row => row.Sha256).HasMaxLength(64);
            entity.Property(row => row.Name).HasMaxLength(150);
            entity.Property(row => row.Category).HasMaxLength(40);
            entity.Property(row => row.Language).HasMaxLength(10);
            entity.Property(row => row.Source).HasMaxLength(20);
            entity.HasOne(row => row.GroundTruth).WithOne().HasForeignKey<BenchmarkGroundTruth>(row => row.ImageId);
            entity.HasOne(row => row.Verdict).WithOne().HasForeignKey<BenchmarkVerdict>(row => row.ImageId);
            entity.HasMany(row => row.Results).WithOne().HasForeignKey(row => row.ImageId);
        });
        builder.Entity<BenchmarkGroundTruth>(entity =>
        {
            entity.ToTable("ground_truth");
            entity.HasKey(row => row.ImageId);
            entity.Property(row => row.Fields).HasColumnType("jsonb");
            entity.Property(row => row.Labeller).HasMaxLength(64);
            entity.Property(row => row.Notes).HasMaxLength(2000);
        });
        builder.Entity<BenchmarkVerdict>(entity =>
        {
            entity.ToTable("benchmark_verdicts", table => table.HasCheckConstraint(
                "ck_benchmark_verdicts_choice", "choice IN ('Tesseract', 'PaddleOCR-PP-OCRv5', 'tie', 'neither')"));
            entity.HasKey(row => row.ImageId);
            entity.Property(row => row.Choice).HasMaxLength(50);
            entity.Property(row => row.Notes).HasMaxLength(2000);
        });
        builder.Entity<BenchmarkEngineResult>(entity =>
        {
            entity.ToTable("benchmark_engine_results", table => table.HasCheckConstraint(
                "ck_benchmark_engine_results_engine", "engine IN ('Tesseract', 'PaddleOCR-PP-OCRv5')"));
            entity.HasKey(row => new { row.ImageId, row.Engine });
            entity.Property(row => row.Engine).HasMaxLength(50);
            entity.Property(row => row.Version).HasMaxLength(200);
            entity.Property(row => row.Fields).HasColumnType("jsonb");
            entity.Property(row => row.Boxes).HasColumnType("jsonb");
            entity.Property(row => row.Error).HasMaxLength(100);
        });
    }
}
