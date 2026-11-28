namespace Companion.Api.Dtos;

/// <summary>Payload for <c>POST /api/auth/linkedin</c>.</summary>
public sealed class LinkedInLoginRequest
{
    /// <summary>LinkedIn ID token.</summary>
    public required string Token { get; init; }

    /// <summary>Required only when LinkedIn sign-in creates a new account.</summary>
    public bool PopiaConsent { get; init; }
}