namespace Companion.Data.Models;
using Microsoft.EntityFrameworkCore;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

[Table("message_log")]
public sealed class MessageLog
{
    [Key]
    [Column("id")]
    public int Id { get; set; }

    [Column("type")]
    [MaxLength(100)]
    public string Type { get; set; } = null!;

    [Column("channel")]
    [MaxLength(100)]
    public string Channel { get; set; } = null!;

    [Column("recipient")]
    [MaxLength(255)]
    public string Recipient { get; set; } = null!;

    [Column("status")]
    [MaxLength(50)]
    public string Status { get; set; } = null!;

    [Column("created_at")]
    public DateTimeOffset CreatedAt { get; set; }
}