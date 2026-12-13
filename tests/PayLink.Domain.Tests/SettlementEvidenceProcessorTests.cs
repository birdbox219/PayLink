using PayLink.Application.Reconciliation;
using Xunit;

namespace PayLink.Domain.Tests;

public sealed class SettlementEvidenceProcessorTests
{
    [Fact]
    public async Task PaidSettlementAgainstReleasedPaymentOpensDiscrepancyWithoutPostingAgain()
    {
        var store = new FakeSettlementStore(new PaymentForSettlement(
            "pay-1", "ELECTRO", 350.00m, "EGP", PaymentSettlementState.Refunded, "biller-1",
            StateEvidenceReference: "callback-refusal-9", StateEvidenceSummary: "Refusal confirmed; hold released."));
        var processor = new PaymentEvidenceProcessor(store);
        var evidence = new SettlementEvidence("ELECTRO", "file-1", 2, "pay-1", "biller-1", 350.00m, "EGP", SettlementOutcome.Paid);

        var result = await processor.ProcessAsync(evidence);

        Assert.Equal(PaymentEvidenceDecision.DiscrepancyOpened, result);
        Assert.Single(store.Discrepancies);
        Assert.Equal("pay-1", store.Discrepancies[0].PaymentReference);
        Assert.Equal("file-1:2", store.Discrepancies[0].SourceReference);
        Assert.Equal(PaymentSettlementState.Refunded, store.Discrepancies[0].LocalPayment?.State);
        Assert.Equal("callback-refusal-9", store.Discrepancies[0].LocalPayment?.StateEvidenceReference);
        Assert.Equal(SettlementOutcome.Paid, store.Discrepancies[0].Evidence.Outcome);
        Assert.Equal(0, store.CaptureCalls);
        Assert.Equal(0, store.ReleaseCalls);
    }

    [Fact]
    public async Task MatchingPaidEvidenceForUnknownPaymentRequestsOneCapture()
    {
        var store = new FakeSettlementStore(new PaymentForSettlement(
            "pay-1", "ELECTRO", 350.00m, "EGP", PaymentSettlementState.Unknown, "biller-1"));
        var processor = new PaymentEvidenceProcessor(store);
        var evidence = new SettlementEvidence("ELECTRO", "file-1", 2, "pay-1", "biller-1", 350.00m, "EGP", SettlementOutcome.Paid);

        var result = await processor.ProcessAsync(evidence);

        Assert.Equal(PaymentEvidenceDecision.Applied, result);
        Assert.Equal(1, store.CaptureCalls);
        Assert.Equal(0, store.ReleaseCalls);
        Assert.Empty(store.Discrepancies);
    }

    [Fact]
    public async Task MismatchedPrincipalOpensDiscrepancyWithoutPosting()
    {
        var store = new FakeSettlementStore(new PaymentForSettlement(
            "pay-1", "ELECTRO", 350.00m, "EGP", PaymentSettlementState.Unknown, "biller-1"));
        var processor = new PaymentEvidenceProcessor(store);
        var evidence = new SettlementEvidence("ELECTRO", "file-1", 2, "pay-1", "biller-1", 351.00m, "EGP", SettlementOutcome.Paid);

        var result = await processor.ProcessAsync(evidence);

        Assert.Equal(PaymentEvidenceDecision.DiscrepancyOpened, result);
        Assert.Equal(0, store.CaptureCalls);
        Assert.Equal(0, store.ReleaseCalls);
    }

    [Fact]
    public async Task ConcurrentCallbackWinnerIsReReadInsteadOfCapturingTwice()
    {
        var store = new FakeSettlementStore(new PaymentForSettlement(
            "pay-1", "ELECTRO", 350m, "EGP", PaymentSettlementState.Unknown, "biller-1"), simulateCallbackWinner: true);
        var processor = new PaymentEvidenceProcessor(store);
        var evidence = new SettlementEvidence("ELECTRO", "file-1", 2, "pay-1", "biller-1", 350m, "EGP", SettlementOutcome.Paid);

        var result = await processor.ProcessAsync(evidence);

        Assert.Equal(PaymentEvidenceDecision.Duplicate, result);
        Assert.Equal(1, store.CaptureCalls);
        Assert.Equal(0, store.ReleaseCalls);
    }

    private sealed class FakeSettlementStore(PaymentForSettlement payment, bool simulateCallbackWinner = false) : IPaymentSettlementStore
    {
        private PaymentForSettlement _payment = payment;
        private int _captureAttempts;
        public int CaptureCalls { get; private set; }
        public int ReleaseCalls { get; private set; }
        public List<SettlementDiscrepancy> Discrepancies { get; } = [];

        public Task<PaymentForSettlement?> FindPaymentAsync(string paymentReference, CancellationToken cancellationToken = default)
            => Task.FromResult(_payment.PaymentReference == paymentReference ? _payment : null);

        public Task<bool> HasEvidenceAsync(SettlementEvidence evidence, CancellationToken cancellationToken = default)
            => Task.FromResult(false);

        public Task<bool> ApplyCaptureAsync(PaymentForSettlement current, SettlementEvidence evidence, CancellationToken cancellationToken = default)
        {
            _captureAttempts++;
            if (simulateCallbackWinner && _captureAttempts == 1)
            {
                CaptureCalls++;
                _payment = _payment with { State = PaymentSettlementState.Completed, Version = _payment.Version + 1 };
                return Task.FromResult(false);
            }
            CaptureCalls++;
            return Task.FromResult(true);
        }

        public Task<bool> ApplyFailureAndReleaseAsync(PaymentForSettlement current, SettlementEvidence evidence, CancellationToken cancellationToken = default)
        {
            ReleaseCalls++;
            return Task.FromResult(true);
        }

        public Task RecordDiscrepancyAsync(SettlementDiscrepancy discrepancy, CancellationToken cancellationToken = default)
        {
            Discrepancies.Add(discrepancy);
            return Task.CompletedTask;
        }

        public Task RecordEvidenceAsync(SettlementEvidence evidence, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }
}
