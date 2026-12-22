namespace Companion.Data.Models;
using Microsoft.EntityFrameworkCore;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

[Table("audit_log")]
public sealed class AuditLog
{
    [Key]
    [Column("id")]
    public int Id { get; set; }

    [Column("actor")]
    [MaxLength(255)]
    public string Actor { get; set; } = null!;

    [Column("target")]
    [MaxLength(255)]
    public string? Target { get; set; }

    [Column("action")]
    [MaxLength(100)]
    public string Action { get; set; } = null!;

    [Column("created_at")]
    public DateTimeOffset CreatedAt { get; set; }
}