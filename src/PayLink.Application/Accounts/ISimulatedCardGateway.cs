namespace PayLink.Application.Accounts;

public enum CardConfirmationStatus
{
    Confirmed,
    Declined,
    Unknown
}

public sealed record CardGatewayRequest(
    string TopUpReference,
    Guid WalletId,
    decimal Amount,
    string Currency,
    string CardToken);

public sealed record CardGatewayConfirmation(
    CardConfirmationStatus Status,
    string? GatewayReference = null,
    string? FailureReason = null);

/// <summary>
/// Simulated external card payment gateway for confirming or declining card top-ups.
/// </summary>
public interface ISimulatedCardGateway
{
    Task<CardGatewayConfirmation> ConfirmAsync(
        CardGatewayRequest request,
        CancellationToken cancellationToken);
}
