using PayLink.Domain.Payments;
using System.Text.Json.Serialization;
using PayLink.Domain.SharedKernel;

namespace PayLink.Application.Payments;

public sealed record LinkedPostingSummary(string JournalReference, string Bucket, decimal SignedAmount, DateTimeOffset OccurredAtUtc);
public sealed record ReceiptDeliverySummary(string Channel, string MaskedDestination, string Status, int Attempts);
public sealed record OpenDiscrepancySummary(string ConflictKey, string ConflictType, string SourceReference, string Reason, string Status);

public sealed record PaymentTimelineView(
    string Reference,
    [property: JsonConverter(typeof(JsonStringEnumConverter))]
    PaymentStateKind State,
    PaymentChannel Channel,
    string? MaskedRecipientPhone,
    decimal Principal,
    decimal Fee,
    decimal Total,
    decimal Commission,
    string Currency,
    string BillerCode,
    string ServiceCode,
    string? ExternalReference,
    DateOnly BusinessDate,
    DateTimeOffset CreatedAtUtc,
    IReadOnlyList<PaymentTransition> Transitions,
    IReadOnlyList<LinkedPostingSummary> LinkedPostings,
    IReadOnlyList<ReceiptDeliverySummary> Receipts,
    IReadOnlyList<OpenDiscrepancySummary> OpenDiscrepancies);

public interface IPaymentTimelineReader
{
    Task<PaymentTimelineView?> GetTimelineAsync(string paymentReference, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<Payment>> GetPayerHistoryAsync(string payerId, int limit = 25, CancellationToken cancellationToken = default);
}

public enum RefundFunding { BillerReversal, PayLinkRedress }
public enum DisputeStatus { Pending, Approved, Declined }
public enum CashReturnStatus { NotApplicable, AwaitingCashReturn, CashReturned }

public sealed record CompletedDisputeCase(
    string DisputeId,
    string PaymentReference,
    string RequestedByActorId,
    PaymentChannel Channel,
    decimal RefundAmount,
    string Reason,
    DisputeStatus Status,
    CashReturnStatus CashReturnStatus,
    string? RefundReference,
    string? DecidedByActorId,
    string? DecisionReason,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset? DecidedAtUtc,
    string? FundingBasis = null,
    string? CashReturnReference = null);

/// <summary>Yehia's Accounts & Wallet compensation boundary called once per approved post-completion dispute.</summary>
public interface IPaymentCompensationPort
{
    Task<string> PostCompletedRefundAsync(
        string disputeId,
        string paymentReference,
        string fundingWalletId,
        decimal principal,
        decimal fee,
        decimal commission,
        string approvedByActorId,
        string reason,
        RefundFunding funding,
        CancellationToken cancellationToken = default);
}

public sealed record RefundCommand(string Actor, string Operation, string Key, string Resource, string Evidence, RefundFunding? Funding = null);

public interface IRefundQueries
{
    Task<IReadOnlyList<CompletedDisputeCase>> ListAsync(string? paymentReference, string? owner, int offset, CancellationToken ct);
}

public interface IDisputeCaseStore
{
    Task<CompletedDisputeCase> ExecuteExclusiveAsync(RefundCommand command, Func<Task<CompletedDisputeCase>> operation, CancellationToken ct);
    Task<Payment?> FindPaymentAsync(string paymentReference, CancellationToken cancellationToken = default);
    Task<CompletedDisputeCase?> FindByIdAsync(string disputeId, CancellationToken cancellationToken = default);
    Task<CompletedDisputeCase?> FindActiveOrApprovedForPaymentAsync(string paymentReference, CancellationToken cancellationToken = default);
    Task SaveAsync(CompletedDisputeCase dispute, CancellationToken cancellationToken = default);
}

public sealed class DisputeWorkflowException(string message) : InvalidOperationException(message);

/// <summary>
/// Support payment timeline and completed-payment dispute workflow (US-20, US-24).
/// Approved disputes post a separate compensating journal while preserving Payment.State == Completed.
/// </summary>
public sealed class PaymentTimelineAndDisputeService(
    IPaymentTimelineReader timelineReader,
    IDisputeCaseStore disputeStore,
    IPaymentCompensationPort compensationPort,
    TimeProvider clock)
{
    public async Task<PaymentTimelineView?> GetSupportTimelineAsync(string paymentReference, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(paymentReference);
        var view = await timelineReader.GetTimelineAsync(paymentReference.Trim(), cancellationToken);
        if (view is null)
            return null;

        // Ensure recipient phone is always masked before returning to support views.
        var masked = view.MaskedRecipientPhone is { Length: > 0 } phone && !phone.Contains('*')
            ? EgyptianPhoneNormalizer.Mask(phone)
            : view.MaskedRecipientPhone;

        return view with { MaskedRecipientPhone = masked };
    }

    public Task<CompletedDisputeCase> RequestDisputeAsync(
        string payerId, string paymentReference, string reason, string key, CancellationToken cancellationToken = default) =>
        disputeStore.ExecuteExclusiveAsync(new RefundCommand(payerId, "RefundRequest", key, paymentReference.Trim(), reason.Trim()),
            () => RequestCoreAsync(payerId, paymentReference, reason, cancellationToken), cancellationToken);

    private async Task<CompletedDisputeCase> RequestCoreAsync(
        string payerId,
        string paymentReference,
        string reason,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(payerId);
        ArgumentException.ThrowIfNullOrWhiteSpace(paymentReference);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);

        var payment = await disputeStore.FindPaymentAsync(paymentReference.Trim(), cancellationToken)
            ?? throw new DisputeWorkflowException("Payment was not found.");

        if (!string.Equals(payment.PayerId, payerId, StringComparison.Ordinal))
            throw new DisputeWorkflowException("Only the original payer or agent may request a dispute.");

        if (payment.StateKind != PaymentStateKind.Completed)
            throw new DisputeWorkflowException("Only Completed payments can enter the post-completion dispute workflow.");

        var existing = await disputeStore.FindActiveOrApprovedForPaymentAsync(payment.Reference, cancellationToken);
        if (existing is not null)
            return existing;

        var dispute = new CompletedDisputeCase(
            $"DSP-{Guid.NewGuid():N}".ToUpperInvariant(),
            payment.Reference,
            payerId,
            payment.Channel,
            payment.Total,
            reason.Trim(),
            DisputeStatus.Pending,
            payment.Channel == PaymentChannel.RetailAgent ? CashReturnStatus.AwaitingCashReturn : CashReturnStatus.NotApplicable,
            null,
            null,
            null,
            clock.GetUtcNow(),
            null);

        await disputeStore.SaveAsync(dispute, cancellationToken);
        return dispute;
    }

    public Task<CompletedDisputeCase> ApproveDisputeAsync(
        string disputeId, string supportActorId, string evidenceReason,
        RefundFunding funding, string key, CancellationToken cancellationToken = default) =>
        disputeStore.ExecuteExclusiveAsync(new RefundCommand(supportActorId, "RefundApprove", key, disputeId.Trim(), evidenceReason.Trim(), funding),
            () => ApproveCoreAsync(disputeId, supportActorId, evidenceReason, funding, cancellationToken), cancellationToken);

    private async Task<CompletedDisputeCase> ApproveCoreAsync(
        string disputeId,
        string supportActorId,
        string evidenceReason,
        RefundFunding funding,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(disputeId);
        ArgumentException.ThrowIfNullOrWhiteSpace(supportActorId);
        ArgumentException.ThrowIfNullOrWhiteSpace(evidenceReason);

        var dispute = await disputeStore.FindByIdAsync(disputeId.Trim(), cancellationToken)
            ?? throw new DisputeWorkflowException("Dispute case was not found.");

        if (dispute.Status == DisputeStatus.Approved)
        {
            if (dispute.FundingBasis != funding.ToString())
                throw new DisputeWorkflowException("An approved refund cannot change funding basis.");
            return dispute;
        }

        if (dispute.Status == DisputeStatus.Declined)
            throw new DisputeWorkflowException("A declined dispute cannot be approved.");

        var payment = await disputeStore.FindPaymentAsync(dispute.PaymentReference, cancellationToken)
            ?? throw new DisputeWorkflowException("Associated payment was not found.");

        if (payment.StateKind != PaymentStateKind.Completed)
            throw new DisputeWorkflowException("Payment must remain in Completed state for a post-completion refund.");

        if (payment.PayerId != dispute.RequestedByActorId || payment.Total != dispute.RefundAmount || payment.Channel != dispute.Channel)
            throw new DisputeWorkflowException("Dispute does not match the original payment.");

        var refundRef = await compensationPort.PostCompletedRefundAsync(
            dispute.DisputeId,
            payment.Reference,
            payment.FundingWalletId,
            payment.Principal,
            payment.Fee,
            payment.Commission,
            supportActorId,
            evidenceReason.Trim(),
            funding,
            cancellationToken);

        var updated = dispute with
        {
            Status = DisputeStatus.Approved,
            RefundReference = refundRef,
            FundingBasis = funding.ToString(),
            DecidedByActorId = supportActorId,
            DecisionReason = evidenceReason.Trim(),
            DecidedAtUtc = clock.GetUtcNow()
        };

        await disputeStore.SaveAsync(updated, cancellationToken);
        return updated;
    }

    public Task<CompletedDisputeCase> DeclineDisputeAsync(
        string disputeId, string supportActorId, string reason, string key, CancellationToken cancellationToken = default) =>
        disputeStore.ExecuteExclusiveAsync(new RefundCommand(supportActorId, "RefundDecline", key, disputeId.Trim(), reason.Trim()),
            () => DeclineCoreAsync(disputeId, supportActorId, reason, cancellationToken), cancellationToken);

    private async Task<CompletedDisputeCase> DeclineCoreAsync(
        string disputeId,
        string supportActorId,
        string reason,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(disputeId);
        ArgumentException.ThrowIfNullOrWhiteSpace(supportActorId);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);

        var dispute = await disputeStore.FindByIdAsync(disputeId.Trim(), cancellationToken)
            ?? throw new DisputeWorkflowException("Dispute case was not found.");

        if (dispute.Status == DisputeStatus.Approved)
            throw new DisputeWorkflowException("An approved refund cannot be declined.");
        if (dispute.Status != DisputeStatus.Pending)
            return dispute;

        var updated = dispute with
        {
            Status = DisputeStatus.Declined,
            CashReturnStatus = CashReturnStatus.NotApplicable,
            DecidedByActorId = supportActorId,
            DecisionReason = reason.Trim(),
            DecidedAtUtc = clock.GetUtcNow()
        };

        await disputeStore.SaveAsync(updated, cancellationToken);
        return updated;
    }

    public Task<CompletedDisputeCase> AcknowledgeRetailCashReturnAsync(
        string disputeId, string agentActorId, string cashReference, string key, CancellationToken cancellationToken = default) =>
        disputeStore.ExecuteExclusiveAsync(new RefundCommand(agentActorId, "RefundCash", key, disputeId.Trim(), cashReference.Trim()),
            () => CashCoreAsync(disputeId, agentActorId, cashReference, cancellationToken), cancellationToken);

    private async Task<CompletedDisputeCase> CashCoreAsync(
        string disputeId,
        string agentActorId,
        string cashReference,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(disputeId);
        ArgumentException.ThrowIfNullOrWhiteSpace(agentActorId);

        var dispute = await disputeStore.FindByIdAsync(disputeId.Trim(), cancellationToken)
            ?? throw new DisputeWorkflowException("Dispute case was not found.");

        if (dispute.Channel != PaymentChannel.RetailAgent || dispute.Status != DisputeStatus.Approved)
            throw new DisputeWorkflowException("Cash return acknowledgement applies only to approved retail disputes.");

        if (!string.Equals(dispute.RequestedByActorId, agentActorId, StringComparison.Ordinal))
            throw new DisputeWorkflowException("Only the original retail agent may acknowledge cash return.");

        if (dispute.CashReturnStatus == CashReturnStatus.CashReturned)
        {
            if (dispute.CashReturnReference != cashReference.Trim())
                throw new DisputeWorkflowException("Cash return already recorded with another reference.");
            return dispute;
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(cashReference);
        var updated = dispute with { CashReturnStatus = CashReturnStatus.CashReturned, CashReturnReference = cashReference.Trim() };
        await disputeStore.SaveAsync(updated, cancellationToken);
        return updated;
    }
}
