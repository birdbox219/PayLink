namespace PayLink.Application.BillerIntegration;

public sealed record BillerCallbackEvidence(string BillerCode, string EventId, string PaymentReference,
    string ExternalReference, decimal Principal, string Currency, bool Succeeded);

public enum BillerCallbackReceipt { Received, Duplicate, Conflict }

public interface IBillerCallbackInbox
{
    Task<BillerCallbackReceipt> RecordAsync(BillerCallbackEvidence evidence, CancellationToken cancellationToken);
}
