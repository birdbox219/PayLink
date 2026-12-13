using PayLink.Domain.Accounts;

namespace PayLink.Application.Accounts;

public interface IResourceReadService
{
    Task<ResourceReadResult<WalletSummary>> GetMyWalletAsync(Guid callerUserId, CancellationToken cancellationToken);
    Task<ResourceReadResult<IReadOnlyList<LedgerEntryView>>> GetMyLedgerAsync(Guid callerUserId, CancellationToken cancellationToken);
    Task<ResourceReadResult<IReadOnlyList<LedgerEntryView>>> GetWalletLedgerByIdAsync(Guid callerUserId, Guid walletId, CancellationToken cancellationToken);
    Task<IReadOnlyList<PaymentSummaryView>> ListMyPaymentsAsync(Guid callerUserId, CancellationToken cancellationToken);
    Task<ResourceReadResult<PaymentSummaryView>> GetMyPaymentByReferenceAsync(Guid callerUserId, string reference, CancellationToken cancellationToken);
    Task<ResourceReadResult<PaymentSummaryView>> GetSupportPaymentByReferenceAsync(string reference, CancellationToken cancellationToken);
    Task<IReadOnlyList<AuditEventView>> ListAuditEventsAsync(int limit, CancellationToken cancellationToken);
}

public enum ResourceReadStatus
{
    Succeeded,
    NotFound,
    Forbidden
}

public sealed record ResourceReadResult<T>(
    ResourceReadStatus Status,
    T? Value = default,
    string? ErrorCode = null,
    string? ErrorMessage = null);

/// <summary>
/// Enforces US-29 resource ownership on owner-scoped wallet, ledger, and payment reads,
/// while exposing role-gated privileged reads for Support, Admin, and Auditor.
/// </summary>
public sealed class ResourceReadService(
    IWalletReadStore walletStore,
    IPaymentReadStore paymentStore,
    IAuditReadStore auditStore) : IResourceReadService
{
    public async Task<ResourceReadResult<WalletSummary>> GetMyWalletAsync(
        Guid callerUserId,
        CancellationToken cancellationToken)
    {
        var wallet = await walletStore.GetWalletByOwnerAsync(callerUserId, cancellationToken);
        return wallet is null
            ? NotFound<WalletSummary>("wallet_not_found", "Wallet was not found.")
            : Succeeded(wallet);
    }

    public async Task<ResourceReadResult<IReadOnlyList<LedgerEntryView>>> GetMyLedgerAsync(
        Guid callerUserId,
        CancellationToken cancellationToken)
    {
        var wallet = await walletStore.GetWalletByOwnerAsync(callerUserId, cancellationToken);
        if (wallet is null)
        {
            return NotFound<IReadOnlyList<LedgerEntryView>>("wallet_not_found", "Wallet was not found.");
        }

        if (ResourceOwnershipPolicy.AuthorizeOwner(callerUserId, wallet.OwnerId) != ResourceAccessDecision.Allowed)
        {
            return Forbidden<IReadOnlyList<LedgerEntryView>>("You do not have permission to access this wallet ledger.");
        }

        var entries = await walletStore.ListLedgerEntriesByWalletAsync(wallet.WalletId, cancellationToken);
        return Succeeded(entries);
    }

    public async Task<ResourceReadResult<IReadOnlyList<LedgerEntryView>>> GetWalletLedgerByIdAsync(
        Guid callerUserId,
        Guid walletId,
        CancellationToken cancellationToken)
    {
        var wallet = await walletStore.GetWalletByIdAsync(walletId, cancellationToken);
        if (wallet is null)
        {
            return NotFound<IReadOnlyList<LedgerEntryView>>("wallet_not_found", "Wallet was not found.");
        }

        if (ResourceOwnershipPolicy.AuthorizeOwner(callerUserId, wallet.OwnerId) != ResourceAccessDecision.Allowed)
        {
            return Forbidden<IReadOnlyList<LedgerEntryView>>("You do not have permission to access this wallet ledger.");
        }

        var entries = await walletStore.ListLedgerEntriesByWalletAsync(wallet.WalletId, cancellationToken);
        return Succeeded(entries);
    }

    public Task<IReadOnlyList<PaymentSummaryView>> ListMyPaymentsAsync(
        Guid callerUserId,
        CancellationToken cancellationToken) =>
        paymentStore.ListPaymentsByOwnerAsync(callerUserId, cancellationToken);

    public async Task<ResourceReadResult<PaymentSummaryView>> GetMyPaymentByReferenceAsync(
        Guid callerUserId,
        string reference,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(reference))
        {
            return NotFound<PaymentSummaryView>("payment_not_found", "Payment was not found.");
        }

        var payment = await paymentStore.GetPaymentByReferenceAsync(reference.Trim(), cancellationToken);
        if (payment is null)
        {
            return NotFound<PaymentSummaryView>("payment_not_found", "Payment was not found.");
        }

        if (ResourceOwnershipPolicy.AuthorizeOwner(callerUserId, payment.OwnerId) != ResourceAccessDecision.Allowed)
        {
            return Forbidden<PaymentSummaryView>("You do not have permission to access this payment.");
        }

        return Succeeded(payment);
    }

    public async Task<ResourceReadResult<PaymentSummaryView>> GetSupportPaymentByReferenceAsync(
        string reference,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(reference))
        {
            return NotFound<PaymentSummaryView>("payment_not_found", "Payment was not found.");
        }

        var payment = await paymentStore.GetPaymentByReferenceAsync(reference.Trim(), cancellationToken);
        return payment is null
            ? NotFound<PaymentSummaryView>("payment_not_found", "Payment was not found.")
            : Succeeded(payment);
    }

    public Task<IReadOnlyList<AuditEventView>> ListAuditEventsAsync(int limit, CancellationToken cancellationToken)
    {
        var bounded = Math.Clamp(limit <= 0 ? 25 : limit, 1, 100);
        return auditStore.ListAuditEventsAsync(bounded, cancellationToken);
    }

    private static ResourceReadResult<T> Succeeded<T>(T value) =>
        new(ResourceReadStatus.Succeeded, Value: value);

    private static ResourceReadResult<T> NotFound<T>(string code, string message) =>
        new(ResourceReadStatus.NotFound, ErrorCode: code, ErrorMessage: message);

    private static ResourceReadResult<T> Forbidden<T>(string message) =>
        new(ResourceReadStatus.Forbidden, ErrorCode: "forbidden_resource", ErrorMessage: message);
}
