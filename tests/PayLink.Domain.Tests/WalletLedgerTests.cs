using PayLink.Domain.Accounts;
using Xunit;

namespace PayLink.Domain.Tests;

public sealed class WalletLedgerTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 16, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void DerivesAvailableAndHeldFromFundingHoldReleaseAndCapturePostings()
    {
        var j1 = Guid.NewGuid();
        var j2 = Guid.NewGuid();
        var j3 = Guid.NewGuid();
        var j4 = Guid.NewGuid();

        var postings = new List<WalletLedgerPosting>
        {
            new(WalletLedgerPosting.FormatId(j1, 1), j1, 1, T0, "Funding", WalletBucket.Available, 1000.00m, "EGP", "TOPUP-001"),
            // First bill held then released
            new(WalletLedgerPosting.FormatId(j2, 1), j2, 1, T0.AddMinutes(1), "Hold", WalletBucket.Available, -352.50m, "EGP", "PAY-001-HOLD"),
            new(WalletLedgerPosting.FormatId(j2, 2), j2, 2, T0.AddMinutes(1), "Hold", WalletBucket.Held, 352.50m, "EGP", "PAY-001-HOLD"),
            new(WalletLedgerPosting.FormatId(j3, 1), j3, 1, T0.AddMinutes(2), "Release", WalletBucket.Available, 352.50m, "EGP", "PAY-001-REL"),
            new(WalletLedgerPosting.FormatId(j3, 2), j3, 2, T0.AddMinutes(2), "Release", WalletBucket.Held, -352.50m, "EGP", "PAY-001-REL"),
            // Second bill currently held
            new(WalletLedgerPosting.FormatId(j4, 1), j4, 1, T0.AddMinutes(3), "Hold", WalletBucket.Available, -101.00m, "EGP", "PAY-002-HOLD"),
            new(WalletLedgerPosting.FormatId(j4, 2), j4, 2, T0.AddMinutes(3), "Hold", WalletBucket.Held, 101.00m, "EGP", "PAY-002-HOLD")
        };

        var balances = WalletBalances.DeriveFrom(postings);

        Assert.Equal("EGP", balances.Currency);
        Assert.Equal(899.00m, balances.Available);
        Assert.Equal(101.00m, balances.Held);
        Assert.Equal(1000.00m, balances.Total);
        Assert.True(balances.ReconcilesWith(postings));
    }

    [Fact]
    public void RejectsNegativeDerivedBalancesNonEgpAndOverPrecisePostings()
    {
        var j1 = Guid.NewGuid();

        Assert.Throws<InvalidOperationException>(() => WalletBalances.DeriveFrom(
            [new(WalletLedgerPosting.FormatId(j1, 1), j1, 1, T0, "Hold", WalletBucket.Available, -10.00m, "EGP", "OVER")]));

        Assert.Throws<InvalidOperationException>(() => WalletBalances.DeriveFrom(
            [new(WalletLedgerPosting.FormatId(j1, 1), j1, 1, T0, "Funding", WalletBucket.Available, 10.00m, "USD", "FX")]));

        Assert.Throws<InvalidOperationException>(() => WalletBalances.DeriveFrom(
            [new(WalletLedgerPosting.FormatId(j1, 1), j1, 1, T0, "Funding", WalletBucket.Available, 10.001m, "EGP", "PREC")]));
    }

    [Fact]
    public void ReconcilesWithReturnsFalseWhenReportedBalancesDivergeFromPostings()
    {
        var j1 = Guid.NewGuid();
        var postings = new[]
        {
            new WalletLedgerPosting(WalletLedgerPosting.FormatId(j1, 1), j1, 1, T0, "Funding", WalletBucket.Available, 250.00m, "EGP", "TOPUP-1")
        };

        var tampered = new WalletBalances(200.00m, 50.00m, "EGP");
        Assert.False(tampered.ReconcilesWith(postings));
    }
}
