using PayLink.Domain.SharedKernel;

namespace PayLink.Domain.Accounts;

public enum PostingAccountKind
{
    Available,
    Held,
    SystemClearing,
    BillerPayable,
    FeeIncome,
    CommissionExpense,
    PayLinkRedress,
    AgentReceivable
}

public sealed record LedgerPostingLine
{
    public string AccountCode { get; }
    public PostingAccountKind AccountKind { get; }
    public Guid? WalletId { get; }
    public decimal SignedAmount { get; }
    public string Currency { get; }

    public LedgerPostingLine(
        string accountCode,
        PostingAccountKind accountKind,
        Guid? walletId,
        decimal signedAmount,
        string currency = CurrencyCodes.Egp)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountCode);
        if (!string.Equals(currency, CurrencyCodes.Egp, StringComparison.Ordinal))
        {
            throw new ArgumentException("Ledger entries support EGP only.", nameof(currency));
        }

        if (EgpMoney.GetScale(Math.Abs(signedAmount)) > 2)
        {
            throw new ArgumentOutOfRangeException(
                nameof(signedAmount),
                "Ledger entry amounts cannot exceed two decimal places.");
        }

        if (signedAmount == 0m)
        {
            throw new ArgumentOutOfRangeException(
                nameof(signedAmount),
                "Ledger entry signed amount cannot be zero.");
        }

        var isWalletBucket = accountKind is PostingAccountKind.Available or PostingAccountKind.Held;
        if (isWalletBucket && (walletId is null || walletId.Value == Guid.Empty))
        {
            throw new ArgumentException(
                $"Posting account kind '{accountKind}' requires a non-empty wallet id.",
                nameof(walletId));
        }

        if (!isWalletBucket && walletId is not null)
        {
            throw new ArgumentException(
                $"System posting account kind '{accountKind}' cannot belong to a wallet.",
                nameof(walletId));
        }

        AccountCode = accountCode.Trim();
        AccountKind = accountKind;
        WalletId = walletId;
        SignedAmount = decimal.Round(signedAmount, 2);
        Currency = currency;
    }

    public static string WalletAvailableCode(Guid walletId) => $"wallet:{walletId:N}:available";
    public static string WalletHeldCode(Guid walletId) => $"wallet:{walletId:N}:held";
}

/// <summary>
/// Represents an immutable, balanced double-entry accounting journal whose signed lines always sum to zero.
/// </summary>
public sealed class LedgerJournal
{
    public const int MaxEventReferenceLength = 128;
    public const int MaxKindLength = 64;

    public LedgerJournal(
        Guid id,
        string eventReference,
        string kind,
        string currency,
        DateTimeOffset postedAtUtc,
        IReadOnlyList<LedgerPostingLine> lines,
        Guid? paymentId = null,
        Guid? reversesId = null)
    {
        if (id == Guid.Empty)
        {
            throw new ArgumentException("Journal id cannot be empty.", nameof(id));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(eventReference);
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);

        var trimmedRef = eventReference.Trim();
        var trimmedKind = kind.Trim();
        if (trimmedRef.Length > MaxEventReferenceLength)
        {
            throw new ArgumentOutOfRangeException(nameof(eventReference));
        }

        if (trimmedKind.Length > MaxKindLength)
        {
            throw new ArgumentOutOfRangeException(nameof(kind));
        }

        if (!string.Equals(currency, CurrencyCodes.Egp, StringComparison.Ordinal))
        {
            throw new ArgumentException("Journals support EGP only.", nameof(currency));
        }

        if (lines is null || lines.Count < 2)
        {
            throw new ArgumentException("A balanced journal requires at least two posting lines.", nameof(lines));
        }

        foreach (var line in lines)
        {
            if (line is null)
            {
                throw new ArgumentException("Journal lines cannot contain null.", nameof(lines));
            }

            if (!string.Equals(line.Currency, currency, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("All journal lines must share the journal currency.");
            }
        }

        Id = id;
        EventReference = trimmedRef;
        Kind = trimmedKind;
        Currency = currency;
        PostedAtUtc = postedAtUtc;
        PaymentId = paymentId;
        ReversesId = reversesId;
        Lines = lines.ToArray();

        AssertBalanced();
    }

    public Guid Id { get; }
    public string EventReference { get; }
    public string Kind { get; }
    public string Currency { get; }
    public DateTimeOffset PostedAtUtc { get; }
    public Guid? PaymentId { get; }
    public Guid? ReversesId { get; }
    public IReadOnlyList<LedgerPostingLine> Lines { get; }

    public void AssertBalanced()
    {
        decimal sum = 0m;
        foreach (var line in Lines)
        {
            sum += line.SignedAmount;
        }

        if (sum != 0m)
        {
            throw new InvalidOperationException(
                $"Journal '{EventReference}' does not balance: sum of signed entries is {sum:F2} {Currency}.");
        }
    }
}

public sealed record ReconstructedWalletBalance(decimal Available, decimal Held, string Currency)
{
    public decimal Total => Available + Held;
}

/// <summary>
/// Reconstructs wallet and posting-account balances strictly as the sum of committed ledger entries.
/// </summary>
public static class LedgerBalanceReconstructor
{
    public static ReconstructedWalletBalance ReconstructWallet(
        Guid walletId,
        IEnumerable<LedgerPostingLine> committedLines,
        string expectedCurrency = CurrencyCodes.Egp)
    {
        if (walletId == Guid.Empty)
        {
            throw new ArgumentException("Wallet id cannot be empty.", nameof(walletId));
        }

        ArgumentNullException.ThrowIfNull(committedLines);

        decimal available = 0m;
        decimal held = 0m;

        foreach (var line in committedLines)
        {
            if (line.WalletId != walletId)
            {
                continue;
            }

            if (!string.Equals(line.Currency, expectedCurrency, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Committed entry '{line.AccountCode}' currency '{line.Currency}' does not match '{expectedCurrency}'.");
            }

            switch (line.AccountKind)
            {
                case PostingAccountKind.Available:
                    available += line.SignedAmount;
                    break;
                case PostingAccountKind.Held:
                    held += line.SignedAmount;
                    break;
                default:
                    throw new InvalidOperationException(
                        $"Wallet entry '{line.AccountCode}' has invalid wallet bucket kind '{line.AccountKind}'.");
            }
        }

        if (available < 0m || held < 0m)
        {
            throw new InvalidOperationException(
                $"Wallet '{walletId}' has a negative reconstructed bucket (Available={available:F2}, Held={held:F2}).");
        }

        return new ReconstructedWalletBalance(
            decimal.Round(available, 2),
            decimal.Round(held, 2),
            expectedCurrency);
    }

    public static decimal SumEntries(IEnumerable<decimal> signedAmounts)
    {
        ArgumentNullException.ThrowIfNull(signedAmounts);
        decimal sum = 0m;
        foreach (var amount in signedAmounts)
        {
            if (EgpMoney.GetScale(Math.Abs(amount)) > 2)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(signedAmounts),
                    "Ledger entry amounts cannot exceed two decimal places.");
            }

            sum += amount;
        }

        return decimal.Round(sum, 2);
    }
}
