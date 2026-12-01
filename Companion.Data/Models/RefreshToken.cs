namespace Companion.Data.Models;

/// <summary>
/// A persistent, single-use token for browser session renewal.
/// </summary>
public sealed class RefreshToken
{
    /// <summary>Primary key.</summary>
    public int Id { get; set; }

    /// <summary>Foreign key to the user profile.</summary>
    public int ProfileId { get; set; }
    public Guid SessionId { get; set; }

    /// <summary>The user.</summary>
    public Profile? Profile { get; set; }

    /// <summary>SHA-256 digest of the random cookie value.</summary>
    public required string Token { get; set; }
    public required string SecurityStamp { get; set; }

    /// <summary>When the token was created.</summary>
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>When the token expires.</summary>
    public DateTimeOffset ExpiresAt { get; set; }

    /// <summary>True if the token has been consumed/revoked.</summary>
    public bool Consumed { get; set; }

    /// <summary>When the token was consumed/revoked.</summary>
    public DateTimeOffset? ConsumedAt { get; set; }
}
