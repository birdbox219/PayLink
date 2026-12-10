namespace PayLink.Application.BillerIntegration;

public interface IBillerAdapter
{
    Task<BillInquiry?> InquireAsync(string accountReference, CancellationToken cancellationToken);
    Task<BillerOutcome> PayAsync(BillerPayment payment, CancellationToken cancellationToken);
    Task<BillerOutcome> GetStatusAsync(string paymentReference, CancellationToken cancellationToken);
}

public sealed record BillInquiry(string InvoiceId, string BillingPeriod, decimal Principal, string Currency);

public sealed record BillerPayment(string PaymentReference, string AccountReference, string? InvoiceId,
    string? BillingPeriod, decimal Principal, string Currency);

public enum BillerOutcomeKind { Confirmed, Refused, Pending, Unknown }

public sealed record BillerOutcome(BillerOutcomeKind Kind, string? ExternalReference = null, string? Reason = null)
{
    public static BillerOutcome Unknown { get; } = new(BillerOutcomeKind.Unknown);
}
