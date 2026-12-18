namespace Companion.Data;

public sealed record BillingEnvironment(bool Sandbox);

public sealed class EntitlementOptions
{
    public const string SectionName = "Entitlements";
    public int TrialDays { get; set; } = 14;
    public int DunningDays { get; set; } = 5;

    public void Validate()
    {
        if (TrialDays is < 0 or > 365 || DunningDays is < 0 or > 30)
            throw new InvalidOperationException("Entitlements:TrialDays must be between 0 and 365 and Entitlements:DunningDays between 0 and 30.");
    }
}
