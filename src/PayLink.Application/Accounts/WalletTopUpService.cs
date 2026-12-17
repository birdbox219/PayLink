using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PayLink.Domain.Accounts;
using PayLink.Domain.SharedKernel;

namespace PayLink.Application.Accounts;

public interface IWalletTopUpService
{
    Task<TopUpOperationResult> TopUpByCardAsync(
        CardTopUpCommand command,
        CancellationToken cancellationToken);

    Task<TopUpOperationResult> AgentCashInAsync(
        AgentCashInCommand command,
        CancellationToken cancellationToken);

    Task<ResourceReadResult<TopUpRecordView>> GetMyTopUpAsync(
        Guid callerUserId,
        string reference,
        CancellationToken cancellationToken);
}

public sealed record CardTopUpCommand(
    Guid ActorUserId,
    string? IdempotencyKey,
    string? Amount,
    string? Currency,
    string? CardToken,
    string? CorrelationId);

public sealed record AgentCashInCommand(
    Guid AgentUserId,
    string? IdempotencyKey,
    string? CustomerPhone,
    string? Amount,
    string? Currency,
    string? CorrelationId);

public sealed record TopUpOperationResult(
    int StatusCode,
    string? Location,
    string? ResponseBodyJson,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    IReadOnlyDictionary<string, string[]>? FieldErrors = null);

/// <summary>
/// Orchestrates idempotent simulated card funding and atomic agent cash-in transfers.
/// </summary>
public sealed class WalletTopUpService(
    IWalletTopUpStore store,
    ISimulatedCardGateway cardGateway,
    TimeProvider clock) : IWalletTopUpService
{
    public const string CardTopUpOperation = "wallet-topup-card";
    public const string AgentCashInOperation = "wallet-topup-agent-cash";
    public const int MaxKeyLength = 128;
    public const int MaxCardTokenLength = 128;

    public async Task<TopUpOperationResult> TopUpByCardAsync(
        CardTopUpCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);

        if (!TryValidateKey(command.IdempotencyKey, out var key, out var keyError))
        {
            return keyError!;
        }

        var fieldErrors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (!TryParsePositiveEgpString(command.Amount, command.Currency, out var validatedAmount, out var amountError))
        {
            fieldErrors["amount"] = [amountError!];
        }

        var cardToken = command.CardToken?.Trim();
        if (string.IsNullOrWhiteSpace(cardToken) || cardToken.Length > MaxCardTokenLength)
        {
            fieldErrors["cardToken"] = [$"Card token is required and must be at most {MaxCardTokenLength} characters."];
        }

        if (fieldErrors.Count > 0)
        {
            return ValidationError("Invalid card top-up request.", fieldErrors);
        }

        var fingerprint = ComputeFingerprint(
            $"{CardTopUpOperation}|{validatedAmount.Amount.ToString("F2", CultureInfo.InvariantCulture)}|{CurrencyCodes.Egp}|{cardToken}");

        // 1. Resolve idempotency before initiating any gateway call or balance mutation.
        var existing = await store.FindIdempotencyAsync(command.ActorUserId, CardTopUpOperation, key!, cancellationToken);
        if (existing is not null)
        {
            return MapExistingIdempotency(existing, fingerprint);
        }

        var now = clock.GetUtcNow();
        var initiator = await store.GetInitiatorStateAsync(command.ActorUserId, now, cancellationToken);
        if (initiator is null)
        {
            return ProblemResult(404, "wallet_not_found", "Recipient wallet was not found.");
        }

        if (!WalletTopUpPolicy.CanInitiateFunding(initiator.AccountStatus, initiator.HasActiveRestriction))
        {
            return ProblemResult(422, "account_blocked", "Account is blocked or suspended and cannot fund wallets.");
        }

        // 2. Confirm with simulated card gateway outside any database lock.
        var topUpId = Guid.NewGuid();
        var reference = $"TOP-{Guid.NewGuid():N}"[..16].ToUpperInvariant();
        var gatewayResult = await cardGateway.ConfirmAsync(
            new CardGatewayRequest(reference, initiator.WalletId, validatedAmount.Amount, CurrencyCodes.Egp, cardToken!),
            cancellationToken);

        BalancedJournal? journal = null;
        TopUpStatus topUpStatus;
        int responseStatus;

        switch (gatewayResult.Status)
        {
            case CardConfirmationStatus.Confirmed:
                if (string.IsNullOrWhiteSpace(gatewayResult.GatewayReference))
                {
                    topUpStatus = TopUpStatus.Unknown;
                    responseStatus = 503;
                }
                else
                {
                    topUpStatus = TopUpStatus.Confirmed;
                    responseStatus = 201;
                    journal = WalletTopUpPolicy.CreateCardTopUpJournal(
                        journalId: Guid.NewGuid(),
                        recipientWalletId: initiator.WalletId,
                        amount: validatedAmount.Amount,
                        eventReference: reference,
                        nowUtc: clock.GetUtcNow());
                }
                break;

            case CardConfirmationStatus.Declined:
                topUpStatus = TopUpStatus.Declined;
                responseStatus = 422;
                break;

            default:
                topUpStatus = TopUpStatus.Unknown;
                responseStatus = 503;
                break;
        }

        var commitTimestamp = journal?.PostedAtUtc ?? clock.GetUtcNow();
        var commit = new CardTopUpCommitRequest(
            TopUpId: topUpId,
            Reference: reference,
            ActorUserId: command.ActorUserId,
            TargetWalletId: initiator.WalletId,
            Amount: validatedAmount.Amount,
            Currency: CurrencyCodes.Egp,
            Status: topUpStatus,
            GatewayReference: topUpStatus == TopUpStatus.Confirmed ? gatewayResult.GatewayReference : null,
            FailureReason: gatewayResult.FailureReason,
            Journal: journal,
            IdempotencyKey: key!,
            IntentHash: fingerprint,
            CorrelationId: command.CorrelationId,
            OccurredAtUtc: commitTimestamp,
            ResponseStatus: responseStatus,
            BuildResponseJson: availableAfter =>
            {
                if (topUpStatus == TopUpStatus.Confirmed)
                {
                    return JsonSerializer.Serialize(new
                    {
                        reference,
                        walletId = initiator.WalletId,
                        method = nameof(TopUpMethod.Card),
                        amount = validatedAmount.Amount.ToString("F2", CultureInfo.InvariantCulture),
                        currency = CurrencyCodes.Egp,
                        status = nameof(TopUpStatus.Confirmed),
                        gatewayReference = gatewayResult.GatewayReference,
                        journalId = journal!.Id,
                        availableBalance = availableAfter.ToString("F2", CultureInfo.InvariantCulture),
                        createdAt = commitTimestamp
                    });
                }

                var code = topUpStatus == TopUpStatus.Declined ? "card_declined" : "gateway_confirmation_unknown";
                var title = gatewayResult.FailureReason
                    ?? (topUpStatus == TopUpStatus.Declined
                        ? "Card top-up was declined."
                        : "Card confirmation status is unknown; no funds were posted.");
                return JsonSerializer.Serialize(new
                {
                    status = responseStatus,
                    title,
                    code,
                    reference
                });
            });

        var outcome = await store.ExecuteCardTopUpCommitAsync(commit, cancellationToken);
        return MapCommitOutcome(outcome);
    }

    public async Task<TopUpOperationResult> AgentCashInAsync(
        AgentCashInCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);

        if (!TryValidateKey(command.IdempotencyKey, out var key, out var keyError))
        {
            return keyError!;
        }

        var fieldErrors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (!PhoneNumber.TryParse(command.CustomerPhone, out var normalizedCustomerPhone))
        {
            fieldErrors["customerPhone"] = ["A valid Egyptian mobile number is required."];
        }

        if (!TryParsePositiveEgpString(command.Amount, command.Currency, out var validatedAmount, out var amountError))
        {
            fieldErrors["amount"] = [amountError!];
        }

        if (fieldErrors.Count > 0)
        {
            return ValidationError("Invalid agent cash-in request.", fieldErrors);
        }

        var fingerprint = ComputeFingerprint(
            $"{AgentCashInOperation}|{normalizedCustomerPhone!.Value}|{validatedAmount.Amount.ToString("F2", CultureInfo.InvariantCulture)}|{CurrencyCodes.Egp}");

        var existing = await store.FindIdempotencyAsync(command.AgentUserId, AgentCashInOperation, key!, cancellationToken);
        if (existing is not null)
        {
            return MapExistingIdempotency(existing, fingerprint);
        }

        var now = clock.GetUtcNow();
        var reference = $"CSH-{Guid.NewGuid():N}"[..16].ToUpperInvariant();
        var commit = new AgentCashInCommitRequest(
            TopUpId: Guid.NewGuid(),
            Reference: reference,
            AgentUserId: command.AgentUserId,
            CustomerPhone: normalizedCustomerPhone,
            Amount: validatedAmount.Amount,
            Currency: CurrencyCodes.Egp,
            IdempotencyKey: key!,
            IntentHash: fingerprint,
            CorrelationId: command.CorrelationId,
            OccurredAtUtc: now,
            BuildResponseJson: (agentWalletId, customerWalletId, journalId) => JsonSerializer.Serialize(new
            {
                reference,
                method = nameof(TopUpMethod.AgentCashIn),
                sourceFloatWalletId = agentWalletId,
                targetWalletId = customerWalletId,
                amount = validatedAmount.Amount.ToString("F2", CultureInfo.InvariantCulture),
                commission = "0.00",
                currency = CurrencyCodes.Egp,
                status = nameof(TopUpStatus.Confirmed),
                journalId,
                createdAt = now
            }));

        var outcome = await store.ExecuteAgentCashInCommitAsync(commit, cancellationToken);
        return MapCommitOutcome(outcome);
    }

    public async Task<ResourceReadResult<TopUpRecordView>> GetMyTopUpAsync(
        Guid callerUserId,
        string reference,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(reference))
        {
            return new ResourceReadResult<TopUpRecordView>(
                ResourceReadStatus.NotFound,
                ErrorCode: "topup_not_found",
                ErrorMessage: "Top-up was not found.");
        }

        var record = await store.GetTopUpByReferenceAsync(reference.Trim(), cancellationToken);
        if (record is null)
        {
            return new ResourceReadResult<TopUpRecordView>(
                ResourceReadStatus.NotFound,
                ErrorCode: "topup_not_found",
                ErrorMessage: "Top-up was not found.");
        }

        if (ResourceOwnershipPolicy.AuthorizeOwner(callerUserId, record.OwnerId) != ResourceAccessDecision.Allowed)
        {
            return new ResourceReadResult<TopUpRecordView>(
                ResourceReadStatus.Forbidden,
                ErrorCode: "forbidden_resource",
                ErrorMessage: "You do not have permission to access this top-up.");
        }

        return new ResourceReadResult<TopUpRecordView>(ResourceReadStatus.Succeeded, Value: record);
    }

    private static TopUpOperationResult MapExistingIdempotency(TopUpIdempotencyRecord existing, string fingerprint)
    {
        if (!string.Equals(existing.IntentHash, fingerprint, StringComparison.Ordinal))
        {
            return ProblemResult(409, "idempotency_conflict",
                "Idempotency-Key was already used with a different request intent.");
        }

        var location = existing.ResponseStatus == 201 && !string.IsNullOrWhiteSpace(existing.TopUpReference)
            ? $"/api/wallets/me/topups/{existing.TopUpReference}"
            : null;
        return new TopUpOperationResult(existing.ResponseStatus, location, existing.ResponseBody);
    }

    private static TopUpOperationResult MapCommitOutcome(TopUpCommitOutcome outcome) =>
        outcome.Status switch
        {
            TopUpCommitStatus.Committed or TopUpCommitStatus.Replayed => new TopUpOperationResult(
                outcome.ResponseStatus,
                outcome.ResponseStatus == 201 && !string.IsNullOrWhiteSpace(outcome.TopUpReference)
                    ? $"/api/wallets/me/topups/{outcome.TopUpReference}"
                    : null,
                outcome.ResponseBody),

            TopUpCommitStatus.IdempotencyConflict => ProblemResult(409, "idempotency_conflict",
                "Idempotency-Key was already used with a different request intent."),

            TopUpCommitStatus.DuplicateGatewayConfirmation => ProblemResult(409, "duplicate_gateway_confirmation",
                "This card gateway confirmation reference has already been posted."),

            TopUpCommitStatus.InitiatorBlocked => ProblemResult(422, "account_blocked",
                "Account is blocked or suspended and cannot perform funding."),

            TopUpCommitStatus.InsufficientFloat => ProblemResult(422, "insufficient_float",
                "Agent float balance is insufficient for this cash-in transfer."),

            TopUpCommitStatus.SameWalletNotAllowed => ProblemResult(422, "same_wallet_not_allowed",
                "Agent cannot perform cash-in to their own wallet."),

            TopUpCommitStatus.CustomerNotFound => ProblemResult(404, "customer_not_found",
                "Customer wallet was not found."),

            _ => ProblemResult(404, "wallet_not_found", "Wallet was not found.")
        };

    private static bool TryValidateKey(
        string? rawKey,
        out string? key,
        out TopUpOperationResult? error)
    {
        key = rawKey?.Trim();
        error = null;
        if (string.IsNullOrWhiteSpace(key) || key.Length > MaxKeyLength)
        {
            error = ProblemResult(400, "missing_idempotency_key",
                $"A valid Idempotency-Key header (1-{MaxKeyLength} characters) is required.");
            return false;
        }

        return true;
    }

    private static bool TryParsePositiveEgpString(
        string? rawAmount,
        string? rawCurrency,
        out EgpMoney money,
        out string? error)
    {
        money = default;
        error = null;

        var currency = string.IsNullOrWhiteSpace(rawCurrency) ? CurrencyCodes.Egp : rawCurrency.Trim();
        if (!string.Equals(currency, CurrencyCodes.Egp, StringComparison.Ordinal))
        {
            error = "Currency must be EGP.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(rawAmount)
            || !decimal.TryParse(rawAmount.Trim(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var parsed))
        {
            error = "Amount must be a positive decimal string in EGP with at most two decimal places.";
            return false;
        }

        try
        {
            money = EgpMoney.Create(parsed, currency, allowZero: false);
            return true;
        }
        catch (ArgumentException)
        {
            error = "Amount must be a positive EGP value with at most two decimal places.";
            return false;
        }
    }

    private static string ComputeFingerprint(string canonical) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));

    private static TopUpOperationResult ValidationError(
        string message,
        IReadOnlyDictionary<string, string[]> fieldErrors) =>
        new(400, null, null, "validation_failed", message, fieldErrors);

    private static TopUpOperationResult ProblemResult(int statusCode, string code, string message) =>
        new(statusCode, null, null, code, message);
}
