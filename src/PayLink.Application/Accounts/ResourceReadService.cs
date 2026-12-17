using PayLink.Domain.Accounts;

namespace PayLink.Application.Accounts;

public interface IResourceReadService
{
    Task<ResourceReadResult<WalletSummary>> GetMyWalletAsync(Guid callerUserId, CancellationToken cancellationToken);
    Task<ResourceReadResult<IReadOnlyList<LedgerEntryView>>> GetMyLedgerAsync(Guid callerUserId, CancellationToken cancellationToken);
    Task<ResourceReadResult<IReadOnlyList<LedgerEntryView>>> GetWalletLedgerByIdAsync(Guid callerUserId, Guid walletId, CancellationToken cancellationToken);
    Task<ResourceReadResult<WalletLedgerPage>> GetMyLedgerPageAsync(
        Guid callerUserId,
        string? cursor,
        int? limit,
        CancellationToken cancellationToken);
    Task<ResourceReadResult<WalletLedgerPage>> GetWalletLedgerPageByIdAsync(
        Guid callerUserId,
        Guid walletId,
        string? cursor,
        int? limit,
        CancellationToken cancellationToken);
    Task<IReadOnlyList<PaymentSummaryView>> ListMyPaymentsAsync(Guid callerUserId, CancellationToken cancellationToken, int limit, Guid? after);
    Task<ResourceReadResult<PaymentSummaryView>> GetMyPaymentByReferenceAsync(Guid callerUserId, string reference, CancellationToken cancellationToken);
    Task<ResourceReadResult<PaymentSummaryView>> GetSupportPaymentByReferenceAsync(string reference, CancellationToken cancellationToken);
    Task<IReadOnlyList<AuditEventView>> ListAuditEventsAsync(int limit, CancellationToken cancellationToken, AuditFilter? filter = null);
}

public enum ResourceReadStatus
{
    Succeeded,
    NotFound,
    Forbidden,
    ValidationFailed
}

public sealed record ResourceReadResult<T>(
    ResourceReadStatus Status,
    T? Value = default,
    string? ErrorCode = null,
    string? ErrorMessage = null);

/// <summary>
/// Enforces US-29 resource ownership and US-03 derived-balance / cursor-paged ledger reads.
/// </summary>
public sealed class ResourceReadService(
    IWalletReadStore walletStore,
    IPaymentReadStore paymentStore,
    IAuditReadStore auditStore) : IResourceReadService
{
    public const int DefaultLedgerPageSize = 25;
    public const int MaxLedgerPageSize = 100;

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

    public async Task<ResourceReadResult<WalletLedgerPage>> GetMyLedgerPageAsync(
        Guid callerUserId,
        string? cursor,
        int? limit,
        CancellationToken cancellationToken)
    {
        if (!TryValidatePagination(cursor, limit, out var parsedCursor, out var pageSize, out var error))
        {
            return error!;
        }

        var wallet = await walletStore.GetWalletByOwnerAsync(callerUserId, cancellationToken);
        return await ReadLedgerPageForWalletAsync(callerUserId, wallet, parsedCursor, pageSize, cancellationToken);
    }

    public async Task<ResourceReadResult<WalletLedgerPage>> GetWalletLedgerPageByIdAsync(
        Guid callerUserId,
        Guid walletId,
        string? cursor,
        int? limit,
        CancellationToken cancellationToken)
    {
        if (!TryValidatePagination(cursor, limit, out var parsedCursor, out var pageSize, out var error))
        {
            return error!;
        }

        var wallet = await walletStore.GetWalletByIdAsync(walletId, cancellationToken);
        return await ReadLedgerPageForWalletAsync(callerUserId, wallet, parsedCursor, pageSize, cancellationToken);
    }

    public Task<IReadOnlyList<PaymentSummaryView>> ListMyPaymentsAsync(
        Guid callerUserId,
        CancellationToken cancellationToken, int limit, Guid? after) =>
        paymentStore.ListPaymentsByOwnerAsync(callerUserId, cancellationToken, limit, after);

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

    public Task<IReadOnlyList<AuditEventView>> ListAuditEventsAsync(int limit, CancellationToken cancellationToken, AuditFilter? filter = null)
    {
        var bounded = Math.Clamp(limit <= 0 ? 25 : limit, 1, 100);
        return auditStore.ListAuditEventsAsync(bounded, cancellationToken, filter);
    }

    private async Task<ResourceReadResult<WalletLedgerPage>> ReadLedgerPageForWalletAsync(
        Guid callerUserId,
        WalletSummary? wallet,
        LedgerCursor? afterCursor,
        int pageSize,
        CancellationToken cancellationToken)
    {
        if (wallet is null)
        {
            return NotFound<WalletLedgerPage>("wallet_not_found", "Wallet was not found.");
        }

        if (ResourceOwnershipPolicy.AuthorizeOwner(callerUserId, wallet.OwnerId) != ResourceAccessDecision.Allowed)
        {
            return Forbidden<WalletLedgerPage>("You do not have permission to access this wallet ledger.");
        }

        var page = await walletStore.ListLedgerEntriesPageAsync(wallet.WalletId, afterCursor, pageSize, cancellationToken);
        return Succeeded(new WalletLedgerPage(wallet, page.Items, page.NextCursor, page.HasMore, pageSize));
    }

    private static bool TryValidatePagination(
        string? cursor,
        int? limit,
        out LedgerCursor? parsedCursor,
        out int pageSize,
        out ResourceReadResult<WalletLedgerPage>? error)
    {
        parsedCursor = null;
        pageSize = limit ?? DefaultLedgerPageSize;
        error = null;

        if (pageSize is < 1 or > MaxLedgerPageSize)
        {
            error = ValidationFailed<WalletLedgerPage>(
                "invalid_limit",
                $"Limit must be between 1 and {MaxLedgerPageSize}.");
            return false;
        }

        if (!string.IsNullOrWhiteSpace(cursor) && !LedgerCursor.TryDecode(cursor, out parsedCursor))
        {
            error = ValidationFailed<WalletLedgerPage>(
                "invalid_cursor",
                "Cursor is invalid.");
            return false;
        }

        return true;
    }

    private static ResourceReadResult<T> Succeeded<T>(T value) =>
        new(ResourceReadStatus.Succeeded, Value: value);

    private static ResourceReadResult<T> NotFound<T>(string code, string message) =>
        new(ResourceReadStatus.NotFound, ErrorCode: code, ErrorMessage: message);

    private static ResourceReadResult<T> Forbidden<T>(string message) =>
        new(ResourceReadStatus.Forbidden, ErrorCode: "forbidden_resource", ErrorMessage: message);

    private static ResourceReadResult<T> ValidationFailed<T>(string code, string message) =>
        new(ResourceReadStatus.ValidationFailed, ErrorCode: code, ErrorMessage: message);
}
