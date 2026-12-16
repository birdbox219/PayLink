using PayLink.Domain.SharedKernel;

namespace PayLink.Domain.Accounts;

public enum TopUpMethod
{
    Card,
    AgentCashIn
}

public enum TopUpStatus
{
    Confirmed,
    Declined,
    Unknown
}

public sealed record JournalLine(
    string AccountCode,
    string AccountKind,
    Guid? WalletId,
    decimal SignedAmount,
    string Currency);

/// <summary>
/// Balanced, append-only accounting journal whose signed lines always sum to zero.
/// </summary>
public sealed class BalancedJournal
{
    public BalancedJournal(
        Guid id,
        string eventReference,
        string kind,
        string currency,
        DateTimeOffset postedAtUtc,
        IReadOnlyList<JournalLine> lines)
    {
        if (id == Guid.Empty)
        {
            throw new ArgumentException("Journal id cannot be empty.", nameof(id));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(eventReference);
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);

        if (!string.Equals(currency, CurrencyCodes.Egp, StringComparison.Ordinal))
        {
            throw new ArgumentException("Journals support EGP only.", nameof(currency));
        }

        if (lines is null || lines.Count < 2)
        {
            throw new ArgumentException("A balanced journal requires at least two lines.", nameof(lines));
        }

        decimal sum = 0m;
        foreach (var line in lines)
        {
            if (!string.Equals(line.Currency, currency, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("All journal lines must share the journal currency.");
            }

            if (EgpMoney.GetScale(Math.Abs(line.SignedAmount)) > 2)
            {
                throw new InvalidOperationException("Journal line amounts cannot exceed two decimal places.");
            }

            sum += line.SignedAmount;
        }

        if (sum != 0m)
        {
            throw new InvalidOperationException($"Journal '{eventReference}' is unbalanced (sum={sum:F2}).");
        }

        Id = id;
        EventReference = eventReference;
        Kind = kind;
        Currency = currency;
        PostedAtUtc = postedAtUtc;
        Lines = lines;
    }

    public Guid Id { get; }
    public string EventReference { get; }
    public string Kind { get; }
    public string Currency { get; }
    public DateTimeOffset PostedAtUtc { get; }
    public IReadOnlyList<JournalLine> Lines { get; }
}

/// <summary>
/// Builds balanced journals for confirmed simulated card/float funding and funded agent cash-in.
/// </summary>
public static class WalletTopUpPolicy
{
    public const string FundingClearingAccountCode = "system:funding_clearing";
    public const string SystemClearingKind = "SystemClearing";
    public const string AvailableKind = "Available";
    public const string HeldKind = "Held";

    public static string WalletAvailableCode(Guid walletId) => $"wallet:{walletId:N}:available";
    public static string WalletHeldCode(Guid walletId) => $"wallet:{walletId:N}:held";

    public static bool CanInitiateFunding(AccountStatus status, bool hasActiveRestriction) =>
        status.CanAuthenticate() && !hasActiveRestriction;

    public static BalancedJournal CreateCardTopUpJournal(
        Guid journalId,
        Guid recipientWalletId,
        decimal amount,
        string eventReference,
        DateTimeOffset nowUtc)
    {
        if (recipientWalletId == Guid.Empty)
        {
            throw new ArgumentException("Recipient wallet id cannot be empty.", nameof(recipientWalletId));
        }

        var validated = EgpMoney.Create(amount, CurrencyCodes.Egp, allowZero: false);

        return new BalancedJournal(
            id: journalId,
            eventReference: eventReference,
            kind: "Funding",
            currency: CurrencyCodes.Egp,
            postedAtUtc: nowUtc,
            lines:
            [
                new JournalLine(FundingClearingAccountCode, SystemClearingKind, null, -validated.Amount, CurrencyCodes.Egp),
                new JournalLine(WalletAvailableCode(recipientWalletId), AvailableKind, recipientWalletId, validated.Amount, CurrencyCodes.Egp)
            ]);
    }

    public static AgentCashInPlan CreateAgentCashInJournal(
        Guid journalId,
        Guid agentWalletId,
        decimal agentAvailableBalance,
        Guid customerWalletId,
        decimal amount,
        string eventReference,
        DateTimeOffset nowUtc)
    {
        if (agentWalletId == Guid.Empty)
        {
            throw new ArgumentException("Agent wallet id cannot be empty.", nameof(agentWalletId));
        }

        if (customerWalletId == Guid.Empty)
        {
            throw new ArgumentException("Customer wallet id cannot be empty.", nameof(customerWalletId));
        }

        if (agentWalletId == customerWalletId)
        {
            return new AgentCashInPlan(AgentCashInPlanStatus.SameWalletNotAllowed);
        }

        var validated = EgpMoney.Create(amount, CurrencyCodes.Egp, allowZero: false);

        if (agentAvailableBalance < validated.Amount)
        {
            return new AgentCashInPlan(AgentCashInPlanStatus.InsufficientFloat);
        }

        var journal = new BalancedJournal(
            id: journalId,
            eventReference: eventReference,
            kind: "AgentCashIn",
            currency: CurrencyCodes.Egp,
            postedAtUtc: nowUtc,
            lines:
            [
                new JournalLine(WalletAvailableCode(agentWalletId), AvailableKind, agentWalletId, -validated.Amount, CurrencyCodes.Egp),
                new JournalLine(WalletAvailableCode(customerWalletId), AvailableKind, customerWalletId, validated.Amount, CurrencyCodes.Egp)
            ]);

        return new AgentCashInPlan(AgentCashInPlanStatus.Ready, journal);
    }
}

public enum AgentCashInPlanStatus
{
    Ready,
    InsufficientFloat,
    SameWalletNotAllowed
}

public sealed record AgentCashInPlan(
    AgentCashInPlanStatus Status,
    BalancedJournal? Journal = null);
