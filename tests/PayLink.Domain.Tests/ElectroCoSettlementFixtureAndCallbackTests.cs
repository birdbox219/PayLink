using System.Text;
using PayLink.Application.Reconciliation;
using Xunit;

namespace PayLink.Domain.Tests;

public sealed class ElectroCoSettlementFixtureAndCallbackTests
{
    private const string ElectroCoCsvFixture =
        "paymentRef,externalRef,principal,currency,outcome\n" +
        "PL-SETTLE-001,EC-PL-SETTLE-001,350.00,EGP,paid\n" +
        "PL-SETTLE-002,EC-PL-SETTLE-002,125.00,EGP,refused\n";

    private const string ElectroCoManifestFixture = """
        {
          "biller": "electroco",
          "fileId": "electroco-test-2026-12-10",
          "schemaVersion": 1,
          "businessDate": "2026-12-10",
          "coveredFromUtc": "2026-12-09T22:00:00Z",
          "coveredUntilUtc": "2026-12-10T22:00:00Z",
          "complete": true,
          "rowCount": 2,
          "principalControlTotal": "475.00",
          "sha256": "56d977f46f61e6a3b66db7b691fe7232ddc58ad8bd902d78ede7b4e14d78da31"
        }
        """;

    [Fact]
    public async Task UpstreamElectroCoFixtureTriggersHc07DiscrepancyWithoutSecondDebitAndReleasesUnknownRefusal()
    {
        var manifest = SettlementManifestParser.ParseJson(Encoding.UTF8.GetBytes(ElectroCoManifestFixture));
        var csvBytes = Encoding.UTF8.GetBytes(ElectroCoCsvFixture);
        var store = new FixtureSettlementStore();
        var service = new SettlementFileReconciliationService(
            new SettlementFileValidator(),
            new PaymentEvidenceProcessor(store),
            store,
            store);

        var summary = await service.ReconcileAsync(csvBytes, manifest, sourceAuthenticated: true);

        Assert.Equal(2, summary.PhysicalRowCount);
        Assert.Equal(2, summary.UniquePaymentCount);
        Assert.Equal(1, summary.AppliedCount);       // PL-SETTLE-002 (Unknown -> Failed -> Refunded)
        Assert.Equal(1, summary.DiscrepancyCount);   // PL-SETTLE-001 (Paid vs local Refunded => HC-07)
        Assert.Equal(0, store.CaptureCalls);
        Assert.Equal(1, store.ReleaseCalls);
        var discrepancy = Assert.Single(store.Discrepancies);
        Assert.Equal("PL-SETTLE-001", discrepancy.PaymentReference);
        Assert.Equal("electroco-test-2026-12-10:2", discrepancy.SourceReference);
    }

    [Fact]
    public async Task TopUpNetCallbackBridgeAppliesFirstSuccessIgnoresDuplicateAndFlagsConflict()
    {
        var store = new FixtureSettlementStore();
        store.Seed(new PaymentForSettlement("PL-CB-1", "topupnet", 50.00m, "EGP", PaymentSettlementState.Unknown, null));
        var bridge = new BillerCallbackSettlementBridge(new PaymentEvidenceProcessor(store));

        var first = await bridge.ApplyCallbackAsync(new IncomingCallbackEvidence(
            "topupnet", "evt-1", "PL-CB-1", "TN-1", 50.00m, "EGP", Succeeded: true));
        var duplicate = await bridge.ApplyCallbackAsync(new IncomingCallbackEvidence(
            "topupnet", "evt-1", "PL-CB-1", "TN-1", 50.00m, "EGP", Succeeded: true));
        var conflicting = await bridge.ApplyCallbackAsync(new IncomingCallbackEvidence(
            "topupnet", "evt-2", "PL-CB-1", "TN-1", 50.00m, "EGP", Succeeded: false));

        Assert.Equal(PaymentEvidenceDecision.Applied, first);
        Assert.Equal(PaymentEvidenceDecision.Duplicate, duplicate);
        Assert.Equal(PaymentEvidenceDecision.DiscrepancyOpened, conflicting);
        Assert.Equal(1, store.CaptureCalls);
        Assert.Equal(0, store.ReleaseCalls);
    }

    private sealed class FixtureSettlementStore : IPaymentSettlementStore, ISettlementRunStore, IPaymentAbsenceQuery
    {
        private readonly Dictionary<string, PaymentForSettlement> _payments = new(StringComparer.Ordinal)
        {
            ["PL-SETTLE-001"] = new("PL-SETTLE-001", "electroco", 350.00m, "EGP", PaymentSettlementState.Refunded, "EC-PL-SETTLE-001",
                StateEvidenceReference: "aquaco-or-electroco-refusal", StateEvidenceSummary: "Released earlier"),
            ["PL-SETTLE-002"] = new("PL-SETTLE-002", "electroco", 125.00m, "EGP", PaymentSettlementState.Unknown, "EC-PL-SETTLE-002")
        };

        private readonly HashSet<string> _seenEvidence = [];
        public int CaptureCalls { get; private set; }
        public int ReleaseCalls { get; private set; }
        public List<SettlementDiscrepancy> Discrepancies { get; } = [];

        public void Seed(PaymentForSettlement payment) => _payments[payment.PaymentReference] = payment;

        public Task<PaymentForSettlement?> FindPaymentAsync(string paymentReference, CancellationToken cancellationToken = default)
            => Task.FromResult(_payments.GetValueOrDefault(paymentReference));

        public Task<bool> HasEvidenceAsync(SettlementEvidence evidence, CancellationToken cancellationToken = default)
            => Task.FromResult(_seenEvidence.Contains($"{evidence.FileId}:{evidence.RowNumber}:{evidence.PaymentReference}"));

        public Task<bool> ApplyCaptureAsync(PaymentForSettlement current, SettlementEvidence evidence, CancellationToken cancellationToken = default)
        {
            CaptureCalls++;
            _payments[current.PaymentReference] = current with { State = PaymentSettlementState.Completed, ExternalReference = evidence.ExternalReference, Version = current.Version + 1 };
            _seenEvidence.Add($"{evidence.FileId}:{evidence.RowNumber}:{evidence.PaymentReference}");
            return Task.FromResult(true);
        }

        public Task<bool> ApplyFailureAndReleaseAsync(PaymentForSettlement current, SettlementEvidence evidence, CancellationToken cancellationToken = default)
        {
            ReleaseCalls++;
            _payments[current.PaymentReference] = current with { State = PaymentSettlementState.Refunded, Version = current.Version + 1 };
            _seenEvidence.Add($"{evidence.FileId}:{evidence.RowNumber}:{evidence.PaymentReference}");
            return Task.FromResult(true);
        }

        public Task RecordDiscrepancyAsync(SettlementDiscrepancy discrepancy, CancellationToken cancellationToken = default)
        {
            Discrepancies.Add(discrepancy);
            return Task.CompletedTask;
        }

        public Task RecordEvidenceAsync(SettlementEvidence evidence, CancellationToken cancellationToken = default)
        {
            _seenEvidence.Add($"{evidence.FileId}:{evidence.RowNumber}:{evidence.PaymentReference}");
            return Task.CompletedTask;
        }

        public Task<SettlementRunStart> BeginAsync(string billerCode, string fileId, string sha256Digest, CancellationToken cancellationToken = default)
            => Task.FromResult(new SettlementRunStart(SettlementRunDisposition.Started, "run-1"));

        public Task CompleteAsync(SettlementRunSummary summary, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<IReadOnlyList<PaymentForSettlement>> FindOmittedPaymentsAsync(string billerCode, DateTimeOffset coveredFrom, DateTimeOffset coveredUntil, IReadOnlySet<string> includedPaymentReferences, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<PaymentForSettlement>>([]);
    }
}
