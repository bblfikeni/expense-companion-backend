namespace Companion.Api.Dtos;

/// <summary>Payload for <c>POST /api/auth/microsoft</c>.</summary>
public sealed class MicrosoftLoginRequest
{
    /// <summary>Microsoft ID token.</summary>
    public required string Token { get; init; }

    /// <summary>Required only when Microsoft sign-in creates a new account.</summary>
    public bool PopiaConsent { get; init; }
}