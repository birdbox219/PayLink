using PayLink.Domain.Accounts;
using Xunit;

namespace PayLink.Domain.Tests;

public sealed class WalletTopUpTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 16, 15, 0, 0, TimeSpan.Zero);

    [Fact]
    public void CardTopUpJournalBalancesFundingClearingAndRecipientAvailable()
    {
        var walletId = Guid.NewGuid();
        var journal = WalletTopUpPolicy.CreateCardTopUpJournal(
            Guid.NewGuid(),
            walletId,
            350.00m,
            "TOP-CARD-001",
            Now);

        Assert.Equal("EGP", journal.Currency);
        Assert.Equal(2, journal.Lines.Count);
        Assert.Equal(0m, journal.Lines.Sum(line => line.SignedAmount));

        var clearing = journal.Lines[0];
        var recipient = journal.Lines[1];
        Assert.Equal(WalletTopUpPolicy.FundingClearingAccountCode, clearing.AccountCode);
        Assert.Null(clearing.WalletId);
        Assert.Equal(-350.00m, clearing.SignedAmount);

        Assert.Equal(WalletTopUpPolicy.WalletAvailableCode(walletId), recipient.AccountCode);
        Assert.Equal(walletId, recipient.WalletId);
        Assert.Equal(WalletTopUpPolicy.AvailableKind, recipient.AccountKind);
        Assert.Equal(350.00m, recipient.SignedAmount);
    }

    [Fact]
    public void AgentCashInDebitsAgentAvailableAndCreditsCustomerAvailableOrRejectsInsufficientFloat()
    {
        var agentWalletId = Guid.NewGuid();
        var customerWalletId = Guid.NewGuid();

        var insufficient = WalletTopUpPolicy.CreateAgentCashInJournal(
            Guid.NewGuid(),
            agentWalletId,
            agentAvailableBalance: 100.00m,
            customerWalletId,
            amount: 150.00m,
            "CSH-001",
            Now);
        Assert.Equal(AgentCashInPlanStatus.InsufficientFloat, insufficient.Status);
        Assert.Null(insufficient.Journal);

        var sameWallet = WalletTopUpPolicy.CreateAgentCashInJournal(
            Guid.NewGuid(),
            agentWalletId,
            agentAvailableBalance: 500.00m,
            agentWalletId,
            amount: 100.00m,
            "CSH-002",
            Now);
        Assert.Equal(AgentCashInPlanStatus.SameWalletNotAllowed, sameWallet.Status);
        Assert.Null(sameWallet.Journal);

        var ok = WalletTopUpPolicy.CreateAgentCashInJournal(
            Guid.NewGuid(),
            agentWalletId,
            agentAvailableBalance: 500.00m,
            customerWalletId,
            amount: 200.00m,
            "CSH-003",
            Now);
        Assert.Equal(AgentCashInPlanStatus.Ready, ok.Status);
        Assert.NotNull(ok.Journal);
        Assert.Equal(0m, ok.Journal.Lines.Sum(l => l.SignedAmount));
        Assert.Equal(-200.00m, ok.Journal.Lines[0].SignedAmount);
        Assert.Equal(agentWalletId, ok.Journal.Lines[0].WalletId);
        Assert.Equal(200.00m, ok.Journal.Lines[1].SignedAmount);
        Assert.Equal(customerWalletId, ok.Journal.Lines[1].WalletId);
    }

    [Fact]
    public void BalancedJournalRejectsUnbalancedLinesAndFundingPolicyBlocksRestrictedInitiator()
    {
        var walletId = Guid.NewGuid();

        Assert.Throws<InvalidOperationException>(() => new BalancedJournal(
            Guid.NewGuid(),
            "UNBALANCED",
            "Funding",
            "EGP",
            Now,
            [
                new JournalLine(WalletTopUpPolicy.FundingClearingAccountCode, WalletTopUpPolicy.SystemClearingKind, null, -100m, "EGP"),
                new JournalLine(WalletTopUpPolicy.WalletAvailableCode(walletId), WalletTopUpPolicy.AvailableKind, walletId, 99m, "EGP")
            ]));

        Assert.True(WalletTopUpPolicy.CanInitiateFunding(AccountStatus.Active, hasActiveRestriction: false));
        Assert.False(WalletTopUpPolicy.CanInitiateFunding(AccountStatus.Active, hasActiveRestriction: true));
        Assert.False(WalletTopUpPolicy.CanInitiateFunding(AccountStatus.Suspended, hasActiveRestriction: false));
    }
}
