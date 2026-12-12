namespace PayLink.Application.Payments;

/// <summary>The stable HTTP creation result saved for safe idempotent replay.</summary>
public sealed record PaymentCreationResponse(
    int StatusCode,
    string PaymentReference,
    string Location,
    string ResponseBody = "",
    string ContentType = "application/json");
