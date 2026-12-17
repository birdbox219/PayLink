using PayLink.Application.Accounts;

namespace PayLink.Infrastructure.Accounts;

/// <summary>
/// Deterministic simulated card gateway for local development and verification.
/// Tokens containing "decline" are declined; tokens containing "unknown" or "timeout"
/// return an unconfirmed status; all other non-empty tokens confirm with a unique reference.
/// </summary>
public sealed class SimulatedCardGateway : ISimulatedCardGateway
{
    public Task<CardGatewayConfirmation> ConfirmAsync(
        CardGatewayRequest request,
        CancellationToken cancellationToken)
    {
        var token = request.CardToken;

        if (token.Contains("decline", StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(new CardGatewayConfirmation(
                CardConfirmationStatus.Declined,
                FailureReason: "Simulated card issuer declined the funding authorization."));
        }

        if (token.Contains("unknown", StringComparison.OrdinalIgnoreCase)
            || token.Contains("timeout", StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(new CardGatewayConfirmation(
                CardConfirmationStatus.Unknown,
                FailureReason: "Simulated card gateway did not confirm the transaction."));
        }

        var gatewayRef = $"CGW-{Guid.NewGuid():N}"[..20].ToUpperInvariant();
        return Task.FromResult(new CardGatewayConfirmation(
            CardConfirmationStatus.Confirmed,
            GatewayReference: gatewayRef));
    }
}
