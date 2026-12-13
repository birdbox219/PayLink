using PayLink.Domain.Payments;
using Xunit;

namespace PayLink.Domain.Tests;

public sealed class PaymentStateMachineTests
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-12-10T10:00:00Z");

    [Fact]
    public void LegalLifecycleToCompletedTracksTransitionsAndVersion()
    {
        var payment = NewDirectPayment();
        Assert.Equal(PaymentStateKind.Initiated, payment.StateKind);
        Assert.Equal(0, payment.Version);

        payment.HoldFunds("HOLD-1", T0.AddSeconds(1));
        payment.MarkSentToBiller("DISP-1", T0.AddSeconds(2));
        payment.Complete("EC-99", "CB-1", 0.00m, T0.AddSeconds(3));

        Assert.Equal(PaymentStateKind.Completed, payment.StateKind);
        Assert.True(payment.IsTerminal);
        Assert.True(payment.BlocksFixedInvoiceRepayment);
        Assert.Equal(3, payment.Version);
        Assert.Equal("EC-99", payment.ExternalReference);
        Assert.Collection(
            payment.Transitions,
            t => Assert.Equal((PaymentStateKind.Initiated, PaymentStateKind.FundsHeld), (t.From, t.To)),
            t => Assert.Equal((PaymentStateKind.FundsHeld, PaymentStateKind.SentToBiller), (t.From, t.To)),
            t => Assert.Equal((PaymentStateKind.SentToBiller, PaymentStateKind.Completed), (t.From, t.To)));
    }

    [Fact]
    public void UnknownCanResolveToCompletedOrAtomicFailAndRelease()
    {
        var unknownToPaid = NewDirectPayment();
        unknownToPaid.HoldFunds("HOLD-1", T0);
        unknownToPaid.MarkSentToBiller("DISP-1", T0.AddSeconds(1));
        unknownToPaid.MarkUnknown("10s timeout", "TO-1", T0.AddSeconds(11));

        Assert.Equal(PaymentStateKind.Unknown, unknownToPaid.StateKind);
        Assert.Equal(T0.AddSeconds(11), unknownToPaid.FirstUncertainAtUtc);

        unknownToPaid.Complete("EC-100", "SETTLE-1", 0.00m, T0.AddMinutes(5));
        Assert.Equal(PaymentStateKind.Completed, unknownToPaid.StateKind);

        var unknownToRefunded = NewDirectPayment();
        unknownToRefunded.HoldFunds("HOLD-2", T0);
        unknownToRefunded.MarkSentToBiller("DISP-2", T0.AddSeconds(1));
        unknownToRefunded.MarkUnknown("10s timeout", "TO-2", T0.AddSeconds(11));
        unknownToRefunded.FailAndRelease("Biller refused", "STAT-2", "REL-2", T0.AddMinutes(2));

        Assert.Equal(PaymentStateKind.Refunded, unknownToRefunded.StateKind);
        Assert.True(unknownToRefunded.IsTerminal);
        Assert.False(unknownToRefunded.BlocksFixedInvoiceRepayment);
        Assert.Equal(PaymentStateKind.Failed, unknownToRefunded.Transitions[^2].To);
        Assert.Equal(PaymentStateKind.Refunded, unknownToRefunded.Transitions[^1].To);
    }

    [Fact]
    public void RejectedIsTerminalAndDoesNotBlockFixedInvoice()
    {
        var payment = NewDirectPayment();
        payment.Reject("Daily limit exceeded", "RISK-1", T0);

        Assert.Equal(PaymentStateKind.Rejected, payment.StateKind);
        Assert.True(payment.IsTerminal);
        Assert.False(payment.BlocksFixedInvoiceRepayment);
        Assert.Throws<InvalidPaymentTransitionException>(() => payment.HoldFunds("HOLD-1", T0.AddSeconds(1)));
    }

    [Fact]
    public void TerminalAndIllegalTransitionsLeaveStateVersionAndHistoryUnchanged()
    {
        var completed = NewDirectPayment();
        completed.HoldFunds("HOLD-1", T0);
        completed.MarkSentToBiller("DISP-1", T0.AddSeconds(1));
        completed.Complete("EC-1", "CB-1", 0.00m, T0.AddSeconds(2));

        var versionBefore = completed.Version;
        var transitionsBefore = completed.Transitions.Count;

        Assert.Throws<InvalidPaymentTransitionException>(() => completed.FailAndRelease("late", "E", "R", T0.AddMinutes(1)));
        Assert.Throws<InvalidPaymentTransitionException>(() => completed.MarkUnknown("late", "E", T0.AddMinutes(1)));
        Assert.Throws<InvalidPaymentTransitionException>(() => completed.ReleaseHold("R", T0.AddMinutes(1)));
        Assert.Throws<InvalidPaymentTransitionException>(() => completed.Complete("EC-2", "CB-2", 0.00m, T0.AddMinutes(1)));

        Assert.Equal(PaymentStateKind.Completed, completed.StateKind);
        Assert.Equal(versionBefore, completed.Version);
        Assert.Equal(transitionsBefore, completed.Transitions.Count);

        var initiated = NewDirectPayment();
        Assert.Throws<InvalidPaymentTransitionException>(() => initiated.MarkSentToBiller("D", T0));
        Assert.Throws<InvalidPaymentTransitionException>(() => initiated.Complete("E", "C", 0m, T0));

        var held = NewDirectPayment();
        held.HoldFunds("H", T0);
        Assert.Throws<InvalidPaymentTransitionException>(() => held.Complete("E", "C", 0m, T0));
        Assert.Throws<InvalidPaymentTransitionException>(() => held.ReleaseHold("R", T0));
    }

    [Fact]
    public void DirectPaymentCannotCarryCommission()
    {
        var payment = NewDirectPayment();
        payment.HoldFunds("H", T0);
        payment.MarkSentToBiller("D", T0.AddSeconds(1));

        Assert.Throws<InvalidOperationException>(() => payment.Complete("EC-1", "CB-1", 1.00m, T0.AddSeconds(2)));
    }

    private static Payment NewDirectPayment() => Payment.Initiate(
        "PL-TEST-001",
        PaymentChannel.Direct,
        "cust-1",
        "wal-1",
        "electroco",
        "electricity",
        "MTR-100",
        "INV-100",
        "2026-12",
        "Q-1",
        null,
        350.00m,
        2.50m,
        "EGP",
        "v1",
        "rule-v1",
        T0);
}
