using System.Security.Cryptography;
using System.Text;
using PayLink.Application.Reconciliation;
using Xunit;

namespace PayLink.Domain.Tests;

public sealed class SettlementFileReconciliationTests
{
    [Fact]
    public async Task ValidFileMatchesRowsThroughPaymentProcessingAndSavesSummary()
    {
        const string csv = "paymentRef,externalRef,principal,currency,outcome\npay-1,ext-1,350.00,EGP,paid\n";
        var content = Encoding.UTF8.GetBytes(csv);
        var paymentStore = new FakePaymentStore();
        var runStore = new FakeRunStore();
        var service = new SettlementFileReconciliationService(new SettlementFileValidator(), new PaymentEvidenceProcessor(paymentStore), runStore, paymentStore);

        var summary = await service.ReconcileAsync(content, Manifest(content), sourceAuthenticated: true);

        Assert.Equal(1, summary.PhysicalRowCount);
        Assert.Equal(1, summary.UniquePaymentCount);
        Assert.Equal(1, summary.AppliedCount);
        Assert.Equal(1, paymentStore.CaptureCalls);
        Assert.Equal(summary, runStore.Completed);
    }

    [Fact]
    public async Task InvalidFileIsRejectedBeforeRunOrPaymentProcessing()
    {
        const string csv = "wrong,header\npay-1,ext-1\n";
        var content = Encoding.UTF8.GetBytes(csv);
        var paymentStore = new FakePaymentStore();
        var runStore = new FakeRunStore();
        var service = new SettlementFileReconciliationService(new SettlementFileValidator(), new PaymentEvidenceProcessor(paymentStore), runStore, paymentStore);

        await Assert.ThrowsAsync<SettlementFileValidationException>(() => service.ReconcileAsync(content, Manifest(content), true));

        Assert.Equal(0, runStore.BeginCalls);
        Assert.Equal(0, paymentStore.CaptureCalls);
    }

    [Fact]
    public async Task PartialFileNeverQueriesAbsenceOrReleasesOmittedPayment()
    {
        const string csv = "paymentRef,externalRef,principal,currency,outcome\n";
        var content = Encoding.UTF8.GetBytes(csv);
        var paymentStore = new FakePaymentStore();
        var runStore = new FakeRunStore();
        var manifest = Manifest(content) with { IsComplete = false, RowCount = 0, PrincipalControlTotal = 0 };
        var service = new SettlementFileReconciliationService(new SettlementFileValidator(), new PaymentEvidenceProcessor(paymentStore), runStore, paymentStore, billerAbsenceIsDefinitive: true);

        await service.ReconcileAsync(content, manifest, sourceAuthenticated: true);

        Assert.Equal(0, paymentStore.AbsenceQueries);
        Assert.Equal(0, paymentStore.ReleaseCalls);
    }

    [Fact]
    public async Task FinalExhaustiveFileCanReleaseOnlyAnOmittedCoveredPayment()
    {
        const string csv = "paymentRef,externalRef,principal,currency,outcome\n";
        var content = Encoding.UTF8.GetBytes(csv);
        var paymentStore = new FakePaymentStore(includeOmittedPayment: true);
        var runStore = new FakeRunStore();
        var manifest = Manifest(content) with { RowCount = 0, PrincipalControlTotal = 0 };
        var service = new SettlementFileReconciliationService(new SettlementFileValidator(), new PaymentEvidenceProcessor(paymentStore), runStore, paymentStore, billerAbsenceIsDefinitive: true);

        var summary = await service.ReconcileAsync(content, manifest, sourceAuthenticated: true);

        Assert.Equal(1, paymentStore.AbsenceQueries);
        Assert.Equal(1, paymentStore.ReleaseCalls);
        Assert.Equal(1, summary.DefinitiveAbsenceCount);
    }

    [Fact]
    public async Task ChangedContentUnderPreviouslyUsedFileIdIsQuarantined()
    {
        const string csv = "paymentRef,externalRef,principal,currency,outcome\npay-1,ext-1,351.00,EGP,paid\n";
        var content = Encoding.UTF8.GetBytes(csv);
        var paymentStore = new FakePaymentStore();
        var runStore = new FakeRunStore(SettlementRunDisposition.FileIdentityConflict);
        var service = new SettlementFileReconciliationService(new SettlementFileValidator(), new PaymentEvidenceProcessor(paymentStore), runStore, paymentStore);

        await Assert.ThrowsAsync<SettlementFileIdentityConflictException>(() => service.ReconcileAsync(
            content, Manifest(content) with { PrincipalControlTotal = 351m }, sourceAuthenticated: true));

        Assert.Equal(0, paymentStore.CaptureCalls);
    }

    private static SettlementManifest Manifest(byte[] bytes) => new(
        "ELECTRO", "file-1", "1", new DateOnly(2026, 12, 10), DateTimeOffset.Parse("2026-12-10T00:00:00Z"),
        DateTimeOffset.Parse("2026-12-11T00:00:00Z"), true, 1, 350m, Convert.ToHexString(SHA256.HashData(bytes)));

    private sealed class FakePaymentStore(bool includeOmittedPayment = false) : IPaymentSettlementStore, IPaymentAbsenceQuery
    {
        public int CaptureCalls { get; private set; }
        public int ReleaseCalls { get; private set; }
        public int AbsenceQueries { get; private set; }
        private readonly PaymentForSettlement _payment = new("pay-1", "ELECTRO", 350m, "EGP", PaymentSettlementState.Unknown, "ext-1");
        public Task<PaymentForSettlement?> FindPaymentAsync(string reference, CancellationToken cancellationToken = default)
            => Task.FromResult<PaymentForSettlement?>(reference == _payment.PaymentReference ? _payment : null);
        public Task<bool> HasEvidenceAsync(SettlementEvidence evidence, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task<bool> ApplyCaptureAsync(PaymentForSettlement current, SettlementEvidence evidence, CancellationToken cancellationToken = default)
        { CaptureCalls++; return Task.FromResult(true); }
        public Task<bool> ApplyFailureAndReleaseAsync(PaymentForSettlement current, SettlementEvidence evidence, CancellationToken cancellationToken = default)
        { ReleaseCalls++; return Task.FromResult(true); }
        public Task RecordDiscrepancyAsync(SettlementDiscrepancy discrepancy, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RecordEvidenceAsync(SettlementEvidence evidence, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<PaymentForSettlement>> FindOmittedPaymentsAsync(string billerCode, DateTimeOffset coveredFrom,
            DateTimeOffset coveredUntil, IReadOnlySet<string> includedPaymentReferences, CancellationToken cancellationToken = default)
        {
            AbsenceQueries++;
            IReadOnlyList<PaymentForSettlement> rows = includeOmittedPayment && !includedPaymentReferences.Contains(_payment.PaymentReference)
                ? [_payment]
                : [];
            return Task.FromResult(rows);
        }
    }

    private sealed class FakeRunStore(SettlementRunDisposition disposition = SettlementRunDisposition.Started) : ISettlementRunStore
    {
        public int BeginCalls { get; private set; }
        public SettlementRunSummary? Completed { get; private set; }
        public Task<SettlementRunStart> BeginAsync(string billerCode, string fileId, string digest, CancellationToken cancellationToken = default)
        { BeginCalls++; return Task.FromResult(new SettlementRunStart(disposition, "run-1")); }
        public Task CompleteAsync(SettlementRunSummary summary, CancellationToken cancellationToken = default)
        { Completed = summary; return Task.CompletedTask; }
    }
}
