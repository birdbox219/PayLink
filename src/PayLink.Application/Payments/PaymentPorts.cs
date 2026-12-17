using PayLink.Domain.Fees;
using PayLink.Domain.FraudChecks;
using PayLink.Domain.Payments;

namespace PayLink.Application.Payments;

public sealed record ServiceCatalogOffer(
    string BillerCode,
    string ServiceCode,
    bool BillerActive,
    bool ServiceActive,
    bool RequiresLiveInquiry,
    decimal MinPrincipal,
    decimal MaxPrincipal,
    string AdapterName = "",
    string InquiryMode = "");

public sealed record FeeQuoteCalculation(
    decimal Fee,
    decimal Commission,
    string PricingVersion,
    string RuleVersion,
    DateTimeOffset? PromotionEndsAtUtc, TransactionLimits Limits);

public sealed record BillerBillInquiry(
    string InvoiceId,
    string BillingPeriod,
    decimal Principal,
    string Currency);

public enum BillerDispatchOutcomeKind
{
    Confirmed,
    Refused,
    Pending,
    Unknown
}

public sealed record BillerDispatchOutcome(
    BillerDispatchOutcomeKind Kind,
    string? ExternalReference = null,
    string? Reason = null)
{
    public static BillerDispatchOutcome Unknown { get; } = new(BillerDispatchOutcomeKind.Unknown);
}

public sealed record BillerPayInstruction(
    string PaymentReference,
    string BillerCode,
    string AccountReference,
    string? InvoiceId,
    string? BillingPeriod,
    decimal Principal,
    string Currency);

public sealed record WalletRiskSnapshot(
    string WalletId,
    KycTier KycTier,
    decimal AvailableBalance,
    IReadOnlyList<AccountRestriction> ActiveRestrictions,
    int RecentDistinctAttemptCount,
    decimal DailyExposureUsed, bool IsAgent);

public interface IServiceCatalogReader
{
    Task<ServiceCatalogOffer?> FindServiceAsync(string billerCode, string serviceCode, CancellationToken cancellationToken = default);
}

public interface IPricingRuleReader
{
    Task<FeeQuoteCalculation> CalculateAsync(
        string billerCode,
        string serviceCode,
        decimal principal,
        PaymentChannel channel,
        DateTimeOffset atUtc,
        CancellationToken cancellationToken = default);
}

public interface IBillerGatewayPort
{
    Task<BillerBillInquiry?> InquireAsync(string billerCode, string accountReference, CancellationToken cancellationToken = default);
    Task<BillerDispatchOutcome> PayAsync(BillerPayInstruction instruction, CancellationToken cancellationToken = default);
    Task<BillerDispatchOutcome> GetStatusAsync(string billerCode, string paymentReference, CancellationToken cancellationToken = default);
}

public interface IQuoteStore
{
    Task SaveAsync(Quote quote, CancellationToken cancellationToken = default);
    Task<Quote?> FindAsync(string quoteId, CancellationToken cancellationToken = default);
}

public static class SettlementCommission
{
    public static async Task<decimal> ForAsync(IQuoteStore quotes, Payment payment, CancellationToken ct)
    {
        if (payment.Channel != PaymentChannel.RetailAgent) return 0m;
        var quote = await quotes.FindAsync(payment.QuoteId, ct);
        if (quote is null || !quote.IsConsumed || quote.Channel != payment.Channel ||
            quote.PayerId != payment.PayerId || quote.BillerCode != payment.BillerCode || quote.ServiceCode != payment.ServiceCode ||
            quote.Principal != payment.Principal || quote.Fee != payment.Fee || quote.PricingVersion != payment.PricingVersion)
            throw new InvalidOperationException("Missing or inconsistent agent quote.");
        return quote.Commission;
    }
}

public sealed record PaymentAuthorizationCommit(
    Payment Payment,
    Quote ConsumedQuote,
    string HoldReference,
    DateTimeOffset OccurredAtUtc,
    PaymentCreationResponse Response,
    string CorrelationId);

public sealed record PaymentRejectionRecord(
    Payment? RejectedPayment,
    string ActorId,
    string WalletId,
    string Reason,
    string RejectionCode,
    bool TriggerVelocityBlock,
    DateTimeOffset? VelocityBlockExpiresAtUtc,
    DateTimeOffset OccurredAtUtc,
    string CorrelationId);

/// <summary>
/// Serialized funding-wallet authorization boundary owned by Payment Processing and implemented
/// in Infrastructure using one PostgreSQL transaction (wallet lock, quote, fraud, hold, dispatch, audit, outbox).
/// </summary>
public interface IPaymentAuthorizationTransaction
{
    Task LockWalletAsync(string payerId, CancellationToken cancellationToken);

    Task<WalletRiskSnapshot> ReadSnapshotAsync(
        DateOnly cairoDate, DateTimeOffset nowUtc, int windowSeconds, CancellationToken cancellationToken);

    Task<Quote?> FindQuoteForUpdateAsync(string quoteId, CancellationToken cancellationToken = default);

    Task<bool> HasActiveOrCompletedFixedInvoiceAsync(
        string billerCode,
        string invoiceId,
        string billingPeriod,
        CancellationToken cancellationToken = default);

    Task CommitAuthorizationAsync(PaymentAuthorizationCommit commit, CancellationToken cancellationToken = default);

    Task RecordRejectionAttemptAsync(PaymentRejectionRecord rejection, CancellationToken cancellationToken = default);
}

public interface IPaymentAuthorizationUnitOfWork
{
    Task<T> ExecuteInWalletTransactionAsync<T>(
        string payerId,
        Func<IPaymentAuthorizationTransaction, Task<T>> work,
        CancellationToken cancellationToken = default);
}

public sealed record ScheduledStatusCheck(
    string PaymentReference,
    string BillerCode,
    int AttemptNumber,
    DateTimeOffset DueAtUtc);

public interface IPaymentDispatchStore
{
    Task<Payment?> FindForDispatchAsync(string paymentReference, CancellationToken cancellationToken = default);
    Task<bool> TryMarkSentToBillerAsync(Payment payment, string dispatchReference, DateTimeOffset atUtc, CancellationToken cancellationToken = default);
    Task<bool> TryApplyCompletionAsync(Payment payment, string? externalReference, string evidenceReference, DateTimeOffset atUtc, CancellationToken cancellationToken = default);
    Task<bool> TryApplyRefusalAndReleaseAsync(Payment payment, string reason, string evidenceReference, string releaseReference, DateTimeOffset atUtc, CancellationToken cancellationToken = default);
    Task<bool> TryMarkUnknownAndScheduleChecksAsync(
        Payment payment,
        string reason,
        string evidenceReference,
        IReadOnlyList<ScheduledStatusCheck> statusChecks,
        DateTimeOffset atUtc,
        CancellationToken cancellationToken = default);
    Task CompleteStatusCheckAttemptAsync(string paymentReference, int attemptNumber, bool cancelRemaining, CancellationToken cancellationToken = default);
}
