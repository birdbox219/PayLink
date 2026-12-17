using System.Buffers.Text;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using PayLink.Domain.Accounts;

namespace PayLink.Application.Accounts;

public interface IWalletReadStore
{
    Task<WalletSummary?> GetWalletByOwnerAsync(Guid ownerId, CancellationToken cancellationToken);
    Task<WalletSummary?> GetWalletByIdAsync(Guid walletId, CancellationToken cancellationToken);
    Task<IReadOnlyList<LedgerEntryView>> ListLedgerEntriesByWalletAsync(Guid walletId, CancellationToken cancellationToken);
    Task<LedgerEntriesPage> ListLedgerEntriesPageAsync(
        Guid walletId,
        LedgerCursor? afterCursor,
        int limit,
        CancellationToken cancellationToken);
}

public interface IPaymentReadStore
{
    Task<IReadOnlyList<PaymentSummaryView>> ListPaymentsByOwnerAsync(Guid ownerId, CancellationToken cancellationToken, int limit, Guid? after);
    Task<PaymentSummaryView?> GetPaymentByReferenceAsync(string reference, CancellationToken cancellationToken);
}

public sealed record AuditFilter(DateTimeOffset? FromUtc, DateTimeOffset? ToUtc, string? EntityType,
    string? EntityRef, string? CorrelationId, DateTimeOffset? BeforeUtc, Guid? BeforeId);

public interface IAuditReadStore
{
    Task<IReadOnlyList<AuditEventView>> ListAuditEventsAsync(int limit, CancellationToken cancellationToken, AuditFilter? filter = null);
}

public sealed record WalletSummary(
    Guid WalletId,
    Guid OwnerId,
    string Currency,
    decimal AvailableBalance,
    decimal HeldBalance,
    DateTimeOffset CreatedAt);

public sealed record LedgerEntryView(
    Guid JournalId,
    int LineNo,
    string EventReference,
    string JournalKind,
    string AccountBucket,
    decimal SignedAmount,
    string Currency,
    Guid? PaymentId,
    DateTimeOffset PostedAt)
{
    public string Id => WalletLedgerPosting.FormatId(JournalId, LineNo);
}

public sealed record LedgerEntriesPage(
    IReadOnlyList<LedgerEntryView> Items,
    string? NextCursor,
    bool HasMore);

public sealed record WalletLedgerPage(
    WalletSummary Wallet,
    IReadOnlyList<LedgerEntryView> Items,
    string? NextCursor,
    bool HasMore,
    int Limit);

public sealed record LedgerCursor(DateTimeOffset TimestampUtc, Guid JournalId, int LineNo)
{
    public string Encode()
    {
        var payload = string.Create(
            CultureInfo.InvariantCulture,
            $"{TimestampUtc.ToUniversalTime().Ticks}|{JournalId:N}|{LineNo}");
        return Base64Url.EncodeToString(Encoding.UTF8.GetBytes(payload));
    }

    public static bool TryDecode(string? raw, [NotNullWhen(true)] out LedgerCursor? cursor)
    {
        cursor = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        byte[] bytes;
        try
        {
            bytes = Base64Url.DecodeFromChars(raw.Trim());
        }
        catch (FormatException)
        {
            return false;
        }

        var parts = Encoding.UTF8.GetString(bytes).Split('|');
        if (parts.Length != 3
            || !long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
            || ticks < DateTimeOffset.MinValue.UtcTicks
            || ticks > DateTimeOffset.MaxValue.UtcTicks
            || !Guid.TryParseExact(parts[1], "N", out var journalId)
            || journalId == Guid.Empty
            || !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var lineNo)
            || lineNo < 0)
        {
            return false;
        }

        cursor = new LedgerCursor(new DateTimeOffset(ticks, TimeSpan.Zero), journalId, lineNo);
        return true;
    }
}

public sealed record PaymentSummaryView(
    Guid PaymentId,
    string Reference,
    Guid OwnerId,
    Guid PayerId,
    Guid? AgentId,
    Guid FundingWalletId,
    string Channel,
    string State,
    DateOnly BusinessDate,
    decimal Principal,
    decimal Fee,
    decimal Total,
    decimal Commission,
    DateTimeOffset CreatedAt, string? ExternalReference = null);

public sealed record AuditEventView(
    Guid Id,
    Guid? ActorUserId,
    string? ActorJob,
    string EntityType,
    string EntityRef,
    string Action,
    string? Reason,
    string? CorrelationId,
    string? MaskedBefore,
    string? MaskedAfter,
    DateTimeOffset AtUtc);
