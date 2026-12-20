namespace Companion.Data.Models;

public sealed class BenchmarkImage
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Sha256 { get; set; } = null!;
    public string Name { get; set; } = null!;
    public string Category { get; set; } = null!;
    public string Language { get; set; } = null!;
    public string Source { get; set; } = null!;
    public bool IsBenchmark { get; set; }
    public byte[] Jpeg { get; set; } = null!;
    public DateTimeOffset AddedAt { get; set; }
    public BenchmarkGroundTruth? GroundTruth { get; set; }
    public BenchmarkVerdict? Verdict { get; set; }
    public List<BenchmarkEngineResult> Results { get; set; } = [];
}

public sealed class BenchmarkGroundTruth
{
    public Guid ImageId { get; set; }
    public string Fields { get; set; } = null!;
    public string Labeller { get; set; } = null!;
    public DateTimeOffset LabelledAt { get; set; }
    public string? Notes { get; set; }
}

public sealed class BenchmarkVerdict
{
    public Guid ImageId { get; set; }
    public string Choice { get; set; } = null!;
    public Guid Reviewer { get; set; }
    public DateTimeOffset ReviewedAt { get; set; }
    public string? Notes { get; set; }
    public Guid? PrimaryAttemptId { get; set; }
    public Guid? ShadowAttemptId { get; set; }
}

public sealed class BenchmarkEngineResult
{
    public Guid ImageId { get; set; }
    public string Engine { get; set; } = null!;
    public Guid AttemptId { get; set; } = Guid.NewGuid();
    public string? Version { get; set; }
    public string? Fields { get; set; }
    public string? RawText { get; set; }
    public string? Boxes { get; set; }
    public string? Error { get; set; }
    public double LatencyMs { get; set; }
    public double? CpuMs { get; set; }
    public long? PeakRssKiB { get; set; }
    public DateTimeOffset StartedAt { get; set; }
}
