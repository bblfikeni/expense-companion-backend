namespace Companion.Api.Features.Expenses;

public sealed record InitializeExpenseCaptureRequest(Guid RequestId, Guid? WorkspaceId = null);
