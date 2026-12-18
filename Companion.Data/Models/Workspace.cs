namespace Companion.Data.Models;

public class Workspace
{
    public int Id { get; set; }
    public Guid PublicId { get; set; }
    public required string Name { get; set; }
    public string? BusinessType { get; set; }
    public string? VatNumber { get; set; }
    public int? BillingProfileId { get; set; }
    public Profile? BillingProfile { get; set; }
}
