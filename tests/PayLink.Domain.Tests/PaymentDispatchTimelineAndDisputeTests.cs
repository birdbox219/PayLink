using System.Security.Cryptography;
using System.Text;
using PayLink.Application.Payments;
using PayLink.Application.Reconciliation;
using PayLink.Domain.Payments;
using Xunit;

namespace PayLink.Domain.Tests;

public sealed class PaymentDispatchTimelineAndDisputeTests
{
    [Fact]
    public async Task LiveTimeoutSchedulesStatusChecksAt1_5_15MinutesAndExhaustionKeepsHoldInUnknown()
    {
        var clock = new TestClock(DateTimeOffset.Parse("2026-12-10T10:00:00Z"));
        var harness = new PaymentTestHarness(clock, availableBalance: 500.00m);
        var quote = await harness.Inquiry.InquireAsync(new BillInquiryCommand("cust-1", PaymentChannel.Direct, "electroco", "electricity", "MTR-100"));
        var auth = await harness.Authorization.AuthorizeAsync(new AuthorizePaymentCommand("cust-1", PaymentChannel.Direct, "k-timeout", quote.QuoteId, quote.Total, "EGP"));

        harness.Gateway.NextPayOutcome = BillerDispatchOutcome.Unknown;
        var stateAfterDispatch = await harness.Dispatch.DispatchAsync(auth.PaymentReference);

        Assert.Equal(PaymentStateKind.Unknown, stateAfterDispatch);
        Assert.Equal(352.50m, harness.Store.HeldBalance);
        Assert.Equal([clock.UtcNow.AddMinutes(1), clock.UtcNow.AddMinutes(5), clock.UtcNow.AddMinutes(15)],
            harness.Store.ScheduledChecks.Select(c => c.DueAtUtc).ToArray());

        // Three inconclusive read-only status checks never release funds or issue another PayAsync.
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            var s = await harness.Dispatch.RunStatusCheckAsync(auth.PaymentReference, attempt);
            Assert.Equal(PaymentStateKind.Unknown, s);
        }

        Assert.Equal(1, harness.Gateway.PayCalls);
        Assert.Equal(3, harness.Gateway.StatusCalls);
        Assert.Equal(352.50m, harness.Store.HeldBalance);
        Assert.Empty(harness.Store.ScheduledChecks);
    }

    [Theory]
    [InlineData(BillerDispatchOutcomeKind.Confirmed, PaymentStateKind.Completed)]
    [InlineData(BillerDispatchOutcomeKind.Refused, PaymentStateKind.Refunded)]
    public async Task UncommittedSettlementLeavesStatusChecksRetryable(
        BillerDispatchOutcomeKind outcome, PaymentStateKind expectedState)
    {
        var clock = new TestClock(DateTimeOffset.Parse("2026-12-10T10:00:00Z"));
        var harness = new PaymentTestHarness(clock, availableBalance: 500.00m);
        var quote = await harness.Inquiry.InquireAsync(new BillInquiryCommand("cust-1", PaymentChannel.Direct, "electroco", "electricity", "MTR-100"));
        var auth = await harness.Authorization.AuthorizeAsync(new AuthorizePaymentCommand("cust-1", PaymentChannel.Direct, "k-retry", quote.QuoteId, quote.Total, "EGP"));

        harness.Gateway.NextPayOutcome = BillerDispatchOutcome.Unknown;
        Assert.Equal(PaymentStateKind.Unknown, await harness.Dispatch.DispatchAsync(auth.PaymentReference));
        harness.Gateway.NextStatusOutcome = new BillerDispatchOutcome(outcome, "EC-1");
        harness.Store.RejectSettlementWrite = true;

        Assert.Equal(PaymentStateKind.Unknown, await harness.Dispatch.RunStatusCheckAsync(auth.PaymentReference, 1));
        Assert.Equal([1, 2, 3], harness.Store.ScheduledChecks.Select(check => check.AttemptNumber).ToArray());
        Assert.Equal(quote.Total, harness.Store.HeldBalance);

        harness.Store.RejectSettlementWrite = false;
        Assert.Equal(expectedState, await harness.Dispatch.RunStatusCheckAsync(auth.PaymentReference, 1));
        Assert.Empty(harness.Store.ScheduledChecks);
        Assert.Equal(0.00m, harness.Store.HeldBalance);
        Assert.Equal(1, harness.Gateway.PayCalls);
    }

    [Fact]
    public async Task PendingTopUpNetDeadlineExpiryMovesToUnknownAndSchedulesChecks()
    {
        var clock = new TestClock(DateTimeOffset.Parse("2026-12-10T10:00:00Z"));
        var harness = new PaymentTestHarness(clock, availableBalance: 500.00m);
        var quote = await harness.Inquiry.InquireAsync(new BillInquiryCommand("cust-1", PaymentChannel.Direct, "topupnet", "mobile", "01012345678", DeclaredPrincipal: 50.00m));
        var auth = await harness.Authorization.AuthorizeAsync(new AuthorizePaymentCommand("cust-1", PaymentChannel.Direct, "k-topup", quote.QuoteId, quote.Total, "EGP"));

        harness.Gateway.NextPayOutcome = new BillerDispatchOutcome(BillerDispatchOutcomeKind.Pending, "TN-1");
        Assert.Equal(PaymentStateKind.SentToBiller, await harness.Dispatch.DispatchAsync(auth.PaymentReference));

        clock.Advance(TimeSpan.FromMinutes(15));
        Assert.Equal(PaymentStateKind.Unknown, await harness.Dispatch.HandlePendingDeadlineExpiredAsync(auth.PaymentReference));
        Assert.Equal(3, harness.Store.ScheduledChecks.Count);
    }

    [Fact]
    public async Task SupportTimelineMasksPhoneAndCompletedDisputePostsCompensationOnce()
    {
        var clock = new TestClock(DateTimeOffset.Parse("2026-12-10T10:00:00Z"));
        var payment = Payment.Initiate("PL-DISP-1", PaymentChannel.RetailAgent, "agent-1", "wal-agent", "electroco", "electricity",
            "MTR-1", "INV-1", "2026-12", "Q-1", "+201012345678", 350.00m, 2.50m, "EGP", "pv-1", "rv-1", clock.UtcNow);
        payment.HoldFunds("HOLD-1", clock.UtcNow);
        payment.MarkSentToBiller("DISP-1", clock.UtcNow.AddSeconds(1));
        payment.Complete("EC-1", "CB-1", 1.00m, clock.UtcNow.AddSeconds(2));

        var disputeStore = new InMemoryDisputeAndTimelineStore(payment);
        var compensation = new FakeCompensationPort();
        var service = new PaymentTimelineAndDisputeService(disputeStore, disputeStore, compensation, clock);

        var timeline = await service.GetSupportTimelineAsync(payment.Reference);
        Assert.NotNull(timeline);
        Assert.Equal("+2010****78", timeline.MaskedRecipientPhone);

        var dispute = await service.RequestDisputeAsync("agent-1", payment.Reference, "Customer paid wrong meter", "request");
        Assert.Equal(CashReturnStatus.AwaitingCashReturn, dispute.CashReturnStatus);

        var approved1 = await service.ApproveDisputeAsync(dispute.DisputeId, "support-1", "Verified biller reversal", RefundFunding.BillerReversal, "approve");
        var approved2 = await service.ApproveDisputeAsync(dispute.DisputeId, "support-2", "Duplicate click", RefundFunding.BillerReversal, "retry");

        Assert.Equal(DisputeStatus.Approved, approved1.Status);
        Assert.Equal(approved1.RefundReference, approved2.RefundReference);
        Assert.Equal(1, compensation.Calls);
        Assert.Equal(PaymentStateKind.Completed, payment.StateKind); // Terminal state never changes.

        await Assert.ThrowsAsync<DisputeWorkflowException>(() => service.AcknowledgeRetailCashReturnAsync(dispute.DisputeId, "other-agent", "cash-1", "cash-return"));
        var cashReturned = await service.AcknowledgeRetailCashReturnAsync(dispute.DisputeId, "agent-1", "cash-1", "cash-return");
        Assert.Equal(CashReturnStatus.CashReturned, cashReturned.CashReturnStatus);
    }

    [Fact]
    public async Task DiscrepancyResolutionRequiresReasonAndWorkerInboxDeduplicatesRedelivery()
    {
        var clock = new TestClock(DateTimeOffset.Parse("2026-12-10T10:00:00Z"));
        var discrepancyStore = new InMemoryDiscrepancyStore();
        await discrepancyStore.SaveAsync(new DiscrepancyCase(
            "electroco:PL-1:terminal-outcome", "terminal-outcome", "electroco", "PL-1",
            "Conflicting paid row for Refunded payment.", DiscrepancyResolutionDisposition.Open,
            ["file-1:2"], null, null, clock.UtcNow, null));

        var resolutionService = new DiscrepancyResolutionService(discrepancyStore, clock);
        var open = await resolutionService.ListAsync(DiscrepancyResolutionDisposition.Open);
        Assert.Single(open);

        var resolved = await resolutionService.ResolveAsync(
            "electroco:PL-1:terminal-outcome", "finance-1",
            DiscrepancyResolutionDisposition.ConfirmedExternalMismatch, "Escalated to ElectroCo ops; no ledger edit.");
        Assert.Equal(DiscrepancyResolutionDisposition.ConfirmedExternalMismatch, resolved.Status);
        Assert.Equal("finance-1", resolved.AssigneeActorId);

        const string csv = "paymentRef,externalRef,principal,currency,outcome\nPL-1,EC-1,350.00,EGP,paid\n";
        var bytes = Encoding.UTF8.GetBytes(csv);
        var manifest = new SettlementManifest("electroco", "file-1", "1", new DateOnly(2026, 12, 10),
            clock.UtcNow.AddHours(-2), clock.UtcNow, true, 1, 350.00m, Convert.ToHexString(SHA256.HashData(bytes)));

        var workerStub = new WorkerTestHarness();
        var consumer = new ReconciliationWorkerConsumer(workerStub, workerStub.ReconciliationService);

        var evt = new SettlementFileReadyEvent("evt-1", bytes, manifest, SourceAuthenticated: true);
        var firstRun = await consumer.HandleAsync(evt);
        var redeliveredRun = await consumer.HandleAsync(evt);

        Assert.NotNull(firstRun);
        Assert.Null(redeliveredRun);
        Assert.Equal(1, workerStub.BeginCalls);
    }

    private sealed class InMemoryDisputeAndTimelineStore(Payment payment) : IPaymentTimelineReader, IDisputeCaseStore
    {
        public Task<CompletedDisputeCase> ExecuteExclusiveAsync(RefundCommand command, Func<Task<CompletedDisputeCase>> operation, CancellationToken ct) => operation();

        private readonly Dictionary<string, CompletedDisputeCase> _cases = [];

        public Task<PaymentTimelineView?> GetTimelineAsync(string paymentReference, CancellationToken cancellationToken = default)
            => Task.FromResult<PaymentTimelineView?>(payment.Reference == paymentReference
                ? new PaymentTimelineView(payment.Reference, payment.StateKind, payment.Channel, payment.RecipientPhone,
                    payment.Principal, payment.Fee, payment.Total, payment.Commission, payment.Currency, payment.BillerCode,
                    payment.ServiceCode, payment.ExternalReference, payment.BusinessDate, payment.CreatedAtUtc,
                    payment.Transitions, [], [], [])
                : null);

        public Task<IReadOnlyList<Payment>> GetPayerHistoryAsync(string payerId, int limit = 25, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<Payment>>(payment.PayerId == payerId ? [payment] : []);

        public Task<Payment?> FindPaymentAsync(string paymentReference, CancellationToken cancellationToken = default)
            => Task.FromResult<Payment?>(payment.Reference == paymentReference ? payment : null);

        public Task<CompletedDisputeCase?> FindByIdAsync(string disputeId, CancellationToken cancellationToken = default)
            => Task.FromResult(_cases.GetValueOrDefault(disputeId));

        public Task<CompletedDisputeCase?> FindActiveOrApprovedForPaymentAsync(string paymentReference, CancellationToken cancellationToken = default)
            => Task.FromResult(_cases.Values.FirstOrDefault(c => c.PaymentReference == paymentReference && c.Status != DisputeStatus.Declined));

        public Task SaveAsync(CompletedDisputeCase dispute, CancellationToken cancellationToken = default)
        {
            _cases[dispute.DisputeId] = dispute;
            return Task.CompletedTask;
        }
    }

    private sealed class FakeCompensationPort : IPaymentCompensationPort
    {
        public int Calls { get; private set; }
        public Task<string> PostCompletedRefundAsync(string disputeId, string paymentReference, string fundingWalletId,
            decimal principal, decimal fee, decimal commission, string approvedByActorId, string reason, RefundFunding funding, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult($"REF-{disputeId}");
        }
    }

    private sealed class InMemoryDiscrepancyStore : IDiscrepancyCaseStore
    {
        private readonly Dictionary<string, DiscrepancyCase> _cases = [];
        public Task<IReadOnlyList<DiscrepancyCase>> ListAsync(DiscrepancyResolutionDisposition? status = null, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<DiscrepancyCase>>(_cases.Values.Where(c => status is null || c.Status == status).ToArray());
        public Task<DiscrepancyCase?> FindAsync(string conflictKey, CancellationToken cancellationToken = default)
            => Task.FromResult(_cases.GetValueOrDefault(conflictKey));
        public Task SaveAsync(DiscrepancyCase discrepancy, CancellationToken cancellationToken = default)
        {
            _cases[discrepancy.ConflictKey] = discrepancy;
            return Task.CompletedTask;
        }
    }

    private sealed class WorkerTestHarness : IReconciliationConsumerInbox, IPaymentSettlementStore, ISettlementRunStore, IPaymentAbsenceQuery
    {
        private readonly HashSet<(string Consumer, string EventId)> _seen = [];
        public int BeginCalls { get; private set; }
        public SettlementFileReconciliationService ReconciliationService { get; }

        public WorkerTestHarness()
        {
            ReconciliationService = new SettlementFileReconciliationService(
                new SettlementFileValidator(), new PaymentEvidenceProcessor(this), this, this);
        }

        public Task<bool> TryBeginEventAsync(string consumerName, string eventId, CancellationToken cancellationToken = default)
            => Task.FromResult(_seen.Add((consumerName, eventId)));
        public Task MarkCompletedAsync(string consumerName, string eventId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<SettlementRunStart> BeginAsync(string billerCode, string fileId, string sha256Digest, CancellationToken cancellationToken = default)
        { BeginCalls++; return Task.FromResult(new SettlementRunStart(SettlementRunDisposition.Started, "run-1")); }
        public Task CompleteAsync(SettlementRunSummary summary, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<PaymentForSettlement?> FindPaymentAsync(string paymentReference, CancellationToken cancellationToken = default)
            => Task.FromResult<PaymentForSettlement?>(new PaymentForSettlement("PL-1", "electroco", 350m, "EGP", PaymentSettlementState.Unknown, "EC-1"));
        public Task<bool> HasEvidenceAsync(SettlementEvidence evidence, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task<bool> ApplyCaptureAsync(PaymentForSettlement current, SettlementEvidence evidence, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<bool> ApplyFailureAndReleaseAsync(PaymentForSettlement current, SettlementEvidence evidence, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task RecordDiscrepancyAsync(SettlementDiscrepancy discrepancy, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RecordEvidenceAsync(SettlementEvidence evidence, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<PaymentForSettlement>> FindOmittedPaymentsAsync(string billerCode, DateTimeOffset coveredFrom, DateTimeOffset coveredUntil, IReadOnlySet<string> includedPaymentReferences, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<PaymentForSettlement>>([]);
    }
}
