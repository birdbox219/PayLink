using PayLink.Domain.SharedKernel;

namespace PayLink.Domain.Accounts;

public enum WalletBucket
{
    Available,
    Held
}

/// <summary>
/// Derived, immutable wallet balances calculated strictly from committed ledger postings.
/// </summary>
public sealed record WalletBalances(decimal Available, decimal Held, string Currency)
{
    public decimal Total => Available + Held;

    public static WalletBalances DeriveFrom(
        IEnumerable<WalletLedgerPosting> postings,
        string expectedCurrency = CurrencyCodes.Egp)
    {
        ArgumentNullException.ThrowIfNull(postings);
        if (!string.Equals(expectedCurrency, CurrencyCodes.Egp, StringComparison.Ordinal))
        {
            throw new ArgumentException("PayLink wallets support EGP only.", nameof(expectedCurrency));
        }

        decimal available = 0m;
        decimal held = 0m;

        foreach (var posting in postings)
        {
            if (!string.Equals(posting.Currency, expectedCurrency, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Ledger posting '{posting.Id}' has currency '{posting.Currency}', expected '{expectedCurrency}'.");
            }

            if (EgpMoney.GetScale(Math.Abs(posting.SignedAmount)) > 2)
            {
                throw new InvalidOperationException(
                    $"Ledger posting '{posting.Id}' exceeds two decimal places.");
            }

            switch (posting.Bucket)
            {
                case WalletBucket.Available:
                    available += posting.SignedAmount;
                    break;
                case WalletBucket.Held:
                    held += posting.SignedAmount;
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(postings), $"Unsupported wallet bucket '{posting.Bucket}'.");
            }
        }

        if (available < 0m || held < 0m)
        {
            throw new InvalidOperationException(
                $"Derived wallet balances cannot be negative (Available={available:F2}, Held={held:F2}).");
        }

        return new WalletBalances(decimal.Round(available, 2), decimal.Round(held, 2), expectedCurrency);
    }

    public bool ReconcilesWith(IEnumerable<WalletLedgerPosting> postings)
    {
        var derived = DeriveFrom(postings, Currency);
        return derived.Available == Available
            && derived.Held == Held
            && derived.Total == Total;
    }
}

/// <summary>
/// Single signed ledger posting against a wallet's Available or Held bucket.
/// </summary>
public sealed record WalletLedgerPosting(
    string Id,
    Guid JournalId,
    int LineNo,
    DateTimeOffset TimestampUtc,
    string Type,
    WalletBucket Bucket,
    decimal SignedAmount,
    string Currency,
    string Reference,
    Guid? PaymentId = null)
{
    public static string FormatId(Guid journalId, int lineNo) => $"{journalId:N}:{lineNo}";
}
