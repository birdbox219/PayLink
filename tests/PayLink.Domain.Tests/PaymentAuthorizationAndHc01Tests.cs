using PayLink.Application.Payments;
using PayLink.Domain.FraudChecks;
using PayLink.Domain.Payments;
using Xunit;

namespace PayLink.Domain.Tests;

public sealed class PaymentAuthorizationAndHc01Tests
{
    [Fact]
    public async Task Hc01ReplayingSameKeyReturnsOriginal202EvenAfterSettlementAndCountsVelocityOnce()
    {
        var clock = new TestClock(DateTimeOffset.Parse("2026-12-10T10:00:00Z"));
        var harness = new PaymentTestHarness(clock, availableBalance: 1000.00m);

        var quote = await harness.Inquiry.InquireAsync(new BillInquiryCommand(
            "cust-1", PaymentChannel.Direct, "electroco", "electricity", "MTR-100"));

        var first = await harness.Authorization.AuthorizeAsync(new AuthorizePaymentCommand(
            "cust-1", PaymentChannel.Direct, "key-hc01", quote.QuoteId, 352.50m, "EGP"));

        Assert.Equal(202, first.StatusCode);
        Assert.StartsWith("PL-", first.PaymentReference);

        // Settle the payment to Completed before the client retries the lost 202 response.
        var stateAfterDispatch = await harness.Dispatch.DispatchAsync(first.PaymentReference);
        Assert.Equal(PaymentStateKind.Completed, stateAfterDispatch);

        // Replay uses "352.5" (same canonical EGP amount) and same key.
        var replay = await harness.Authorization.AuthorizeAsync(new AuthorizePaymentCommand(
            "cust-1", PaymentChannel.Direct, "key-hc01", quote.QuoteId, 352.5m, "EGP"));

        Assert.Equal(first, replay);
        Assert.Equal(1, harness.Store.CommittedHolds);
        Assert.Equal(1, harness.Gateway.PayCalls);
        Assert.Equal(350.00m, harness.Gateway.LastPaidPrincipal); // Sent principal only, never 352.50.
        Assert.Equal(1000.00m - 352.50m, harness.Store.AvailableBalance);
    }

    [Fact]
    public async Task DifferentIntentWithSameKeyReturnsConflictWithoutCreatingPayment()
    {
        var clock = new TestClock(DateTimeOffset.Parse("2026-12-10T10:00:00Z"));
        var harness = new PaymentTestHarness(clock, availableBalance: 1000.00m);
        var q1 = await harness.Inquiry.InquireAsync(new BillInquiryCommand("cust-1", PaymentChannel.Direct, "electroco", "electricity", "MTR-100"));
        var q2 = await harness.Inquiry.InquireAsync(new BillInquiryCommand("cust-1", PaymentChannel.Direct, "electroco", "electricity", "MTR-200"));

        await harness.Authorization.AuthorizeAsync(new AuthorizePaymentCommand(
            "cust-1", PaymentChannel.Direct, "same-key", q1.QuoteId, q1.Total, "EGP"));

        await Assert.ThrowsAsync<IdempotencyConflictException>(() => harness.Authorization.AuthorizeAsync(
            new AuthorizePaymentCommand("cust-1", PaymentChannel.Direct, "same-key", q2.QuoteId, q2.Total, "EGP")));

        Assert.Equal(1, harness.Store.CommittedHolds);
    }

    [Fact]
    public async Task FixedInvoiceCannotBePaidTwiceAcrossDifferentKeysOrWalletsUntilRefused()
    {
        var clock = new TestClock(DateTimeOffset.Parse("2026-12-10T10:00:00Z"));
        var harness = new PaymentTestHarness(clock, availableBalance: 2000.00m);

        var q1 = await harness.Inquiry.InquireAsync(new BillInquiryCommand("cust-1", PaymentChannel.Direct, "electroco", "electricity", "MTR-100"));
        var q2 = await harness.Inquiry.InquireAsync(new BillInquiryCommand("cust-2", PaymentChannel.Direct, "electroco", "electricity", "MTR-100"));

        var first = await harness.Authorization.AuthorizeAsync(new AuthorizePaymentCommand(
            "cust-1", PaymentChannel.Direct, "key-a", q1.QuoteId, q1.Total, "EGP"));
        Assert.Equal(202, first.StatusCode);

        var second = await harness.Authorization.AuthorizeAsync(new AuthorizePaymentCommand(
            "cust-2", PaymentChannel.Direct, "key-b", q2.QuoteId, q2.Total, "EGP"));
        Assert.Equal(409, second.StatusCode);
        Assert.Equal(1, harness.Store.CommittedHolds);

        // Once the first payment is definitively refused and refunded, a fresh quote can pay the invoice.
        harness.Gateway.NextPayOutcome = new BillerDispatchOutcome(BillerDispatchOutcomeKind.Refused, Reason: "Retry later");
        var settled = await harness.Dispatch.DispatchAsync(first.PaymentReference);
        Assert.Equal(PaymentStateKind.Refunded, settled);

        var retryAfterRefusal = await harness.Authorization.AuthorizeAsync(new AuthorizePaymentCommand(
            "cust-2", PaymentChannel.Direct, "key-c", q2.QuoteId, q2.Total, "EGP"));
        Assert.Equal(202, retryAfterRefusal.StatusCode);
    }

    [Fact]
    public async Task ExpiredQuotePriceMismatchAndTimeoutInquiryNeverHoldFunds()
    {
        var clock = new TestClock(DateTimeOffset.Parse("2026-12-10T10:00:00Z"));
        var harness = new PaymentTestHarness(clock, availableBalance: 1000.00m);
        harness.Pricing.PromoEnd = clock.UtcNow.AddMinutes(2); // Truncates 5m quote to 2m.

        var quote = await harness.Inquiry.InquireAsync(new BillInquiryCommand("cust-1", PaymentChannel.Direct, "electroco", "electricity", "MTR-100"));
        Assert.Equal(clock.UtcNow.AddMinutes(2), quote.ExpiresAtUtc);

        var mismatch = await harness.Authorization.AuthorizeAsync(new AuthorizePaymentCommand(
            "cust-1", PaymentChannel.Direct, "k-mismatch", quote.QuoteId, quote.Total + 1.00m, "EGP"));
        Assert.Equal(409, mismatch.StatusCode);

        clock.Advance(TimeSpan.FromMinutes(2));
        var expired = await harness.Authorization.AuthorizeAsync(new AuthorizePaymentCommand(
            "cust-1", PaymentChannel.Direct, "k-expired", quote.QuoteId, quote.Total, "EGP"));
        Assert.Equal(409, expired.StatusCode);

        harness.Gateway.ThrowTimeoutOnInquire = true;
        await Assert.ThrowsAsync<ServiceUnavailableForInquiryException>(() => harness.Inquiry.InquireAsync(
            new BillInquiryCommand("cust-1", PaymentChannel.Direct, "electroco", "electricity", "MTR-100")));

        Assert.Equal(0, harness.Store.CommittedHolds);
    }

    [Fact]
    public async Task RetailAgentSaleUsesNormalizedBuyerPhoneAndCreditsCommissionOnCompletion()
    {
        var clock = new TestClock(DateTimeOffset.Parse("2026-12-10T10:00:00Z"));
        var harness = new PaymentTestHarness(clock, availableBalance: 500.00m);

        var quote = await harness.Inquiry.InquireAsync(new BillInquiryCommand(
            "agent-1", PaymentChannel.RetailAgent, "electroco", "electricity", "MTR-100"));
        Assert.Equal(1.00m, quote.Commission); // 40% of 2.50 fee

        var auth = await harness.Authorization.AuthorizeAsync(new AuthorizePaymentCommand(
            "agent-1", PaymentChannel.RetailAgent, "agent-sale-1", quote.QuoteId, 352.50m, "EGP", BuyerPhone: "01012345678"));
        Assert.Equal(202, auth.StatusCode);

        // Replay with +20 format resolves to identical canonical intent.
        var replay = await harness.Authorization.AuthorizeAsync(new AuthorizePaymentCommand(
            "agent-1", PaymentChannel.RetailAgent, "agent-sale-1", quote.QuoteId, 352.50m, "EGP", BuyerPhone: "+201012345678"));
        Assert.Equal(auth, replay);

        var finalState = await harness.Dispatch.DispatchAsync(auth.PaymentReference);
        Assert.Equal(PaymentStateKind.Completed, finalState);
        Assert.Equal(500.00m - 352.50m + 1.00m, harness.Store.AvailableBalance); // 148.50 per SRS §3.2 worked example!
    }
}

internal sealed class TestClock(DateTimeOffset start) : TimeProvider
{
    public DateTimeOffset UtcNow { get; private set; } = start;
    public override DateTimeOffset GetUtcNow() => UtcNow;
    public void Advance(TimeSpan delta) => UtcNow += delta;
}

internal sealed class PaymentTestHarness
{
    public InMemoryPaymentStore Store { get; }
    public FakeBillerGateway Gateway { get; }
    public FakeCatalogAndPricing Pricing { get; }
    public BillInquiryService Inquiry { get; }
    public PaymentAuthorizationService Authorization { get; }
    public PaymentDispatchService Dispatch { get; }

    public PaymentTestHarness(TestClock clock, decimal availableBalance)
    {
        Store = new InMemoryPaymentStore(availableBalance);
        Gateway = new FakeBillerGateway();
        Pricing = new FakeCatalogAndPricing();
        Inquiry = new BillInquiryService(Pricing, Gateway, Pricing, Store, clock);
        Authorization = new PaymentAuthorizationService(new IdempotentPaymentCreator(Store), Store, Pricing, Pricing, clock);
        Dispatch = new PaymentDispatchService(Store, Gateway, clock, Store);
    }
}

internal sealed class FakeCatalogAndPricing : IServiceCatalogReader, IPricingRuleReader
{
    public bool ServiceActive { get; set; } = true;
    public DateTimeOffset? PromoEnd { get; set; }

    public Task<ServiceCatalogOffer?> FindServiceAsync(string billerCode, string serviceCode, CancellationToken cancellationToken = default)
        => Task.FromResult<ServiceCatalogOffer?>(new ServiceCatalogOffer(billerCode, serviceCode, true, ServiceActive, billerCode == "electroco", 5.00m, 10_000.00m));

    public Task<FeeQuoteCalculation> CalculateAsync(string billerCode, string serviceCode, decimal principal, PaymentChannel channel, DateTimeOffset atUtc, CancellationToken cancellationToken = default)
    {
        var fee = 2.50m;
        var commission = channel == PaymentChannel.RetailAgent ? decimal.Round(fee * 0.40m, 2, MidpointRounding.AwayFromZero) : 0.00m;
        return Task.FromResult(new FeeQuoteCalculation(fee, commission, "pv-1", "rv-1", PromoEnd, new(5m, 10000m, 5000m, 30000m, 5, 60, 600)));
    }
}

internal sealed class FakeBillerGateway : IBillerGatewayPort
{
    public bool ThrowTimeoutOnInquire { get; set; }
    public int PayCalls { get; private set; }
    public int StatusCalls { get; private set; }
    public decimal LastPaidPrincipal { get; private set; }
    public BillerDispatchOutcome NextPayOutcome { get; set; } = new(BillerDispatchOutcomeKind.Confirmed, "EC-001");
    public BillerDispatchOutcome NextStatusOutcome { get; set; } = BillerDispatchOutcome.Unknown;

    public Task<BillerBillInquiry?> InquireAsync(string billerCode, string accountReference, CancellationToken cancellationToken = default)
    {
        if (ThrowTimeoutOnInquire) throw new OperationCanceledException("Simulated timeout");
        return Task.FromResult<BillerBillInquiry?>(new BillerBillInquiry($"INV-{accountReference}", "2026-12", 350.00m, "EGP"));
    }

    public Task<BillerDispatchOutcome> PayAsync(BillerPayInstruction instruction, CancellationToken cancellationToken = default)
    {
        PayCalls++;
        LastPaidPrincipal = instruction.Principal;
        return Task.FromResult(NextPayOutcome);
    }

    public Task<BillerDispatchOutcome> GetStatusAsync(string billerCode, string paymentReference, CancellationToken cancellationToken = default)
    {
        StatusCalls++;
        return Task.FromResult(NextStatusOutcome);
    }
}

internal sealed class InMemoryPaymentStore(decimal initialBalance)
    : IPaymentIdempotencyStore, IQuoteStore, IPaymentAuthorizationUnitOfWork, IPaymentAuthorizationTransaction, IPaymentDispatchStore
{
    private readonly Dictionary<IdempotencyScope, (string Intent, PaymentCreationResponse Response)> _idempotency = [];
    private readonly Dictionary<string, Quote> _quotes = [];
    private readonly Dictionary<string, Payment> _payments = [];
    private readonly List<AccountRestriction> _restrictions = [];
    private readonly List<ScheduledStatusCheck> _checks = [];

    public decimal AvailableBalance { get; private set; } = initialBalance;
    public decimal HeldBalance { get; private set; }
    public int CommittedHolds { get; private set; }
    public bool RejectSettlementWrite { get; set; }
    public int AttemptCount { get; private set; }
    public IReadOnlyList<ScheduledStatusCheck> ScheduledChecks => _checks;

    public async Task<PaymentCreationResponse> GetOrCreateAsync(IdempotencyScope scope, string intentFingerprint, Func<Task<PaymentCreationResponse>> create, CancellationToken cancellationToken = default)
    {
        if (_idempotency.TryGetValue(scope, out var existing))
        {
            if (existing.Intent != intentFingerprint) throw new IdempotencyConflictException();
            return existing.Response;
        }
        var response = await create();
        _idempotency[scope] = (intentFingerprint, response);
        return response;
    }

    public Task SaveAsync(Quote quote, CancellationToken cancellationToken = default)
    {
        _quotes[quote.QuoteId] = quote;
        return Task.CompletedTask;
    }

    public Task<Quote?> FindAsync(string quoteId, CancellationToken cancellationToken = default)
        => Task.FromResult(_quotes.GetValueOrDefault(quoteId));

    public Task<T> ExecuteInWalletTransactionAsync<T>(string payerId, Func<IPaymentAuthorizationTransaction, Task<T>> work, CancellationToken cancellationToken = default)
        => work(this);

    private string? _payerId;

    public Task LockWalletAsync(string payerId, CancellationToken cancellationToken)
    {
        _payerId = payerId;
        return Task.CompletedTask;
    }

    public Task<WalletRiskSnapshot> ReadSnapshotAsync(DateOnly cairoDate, DateTimeOffset nowUtc,
        int windowSeconds, CancellationToken cancellationToken)
    {
        var agent = _payerId!.StartsWith("agent", StringComparison.Ordinal);
        return Task.FromResult(new WalletRiskSnapshot($"wal-{_payerId}", agent ? KycTier.Verified : KycTier.Basic,
            AvailableBalance, _restrictions, AttemptCount, 0m, agent));
    }

    public Task<Quote?> FindQuoteForUpdateAsync(string quoteId, CancellationToken cancellationToken = default)
        => Task.FromResult(_quotes.GetValueOrDefault(quoteId));

    public Task<bool> HasActiveOrCompletedFixedInvoiceAsync(string billerCode, string invoiceId, string billingPeriod, CancellationToken cancellationToken = default)
        => Task.FromResult(_payments.Values.Any(p =>
            p.BillerCode == billerCode && p.InvoiceId == invoiceId && p.BillingPeriod == billingPeriod && p.BlocksFixedInvoiceRepayment));

    public Task CommitAuthorizationAsync(PaymentAuthorizationCommit commit, CancellationToken cancellationToken = default)
    {
        AttemptCount++;
        AvailableBalance -= commit.Payment.Total;
        HeldBalance += commit.Payment.Total;
        CommittedHolds++;
        _quotes[commit.ConsumedQuote.QuoteId] = commit.ConsumedQuote;
        _payments[commit.Payment.Reference] = commit.Payment;
        return Task.CompletedTask;
    }

    public Task RecordRejectionAttemptAsync(PaymentRejectionRecord rejection, CancellationToken cancellationToken = default)
    {
        AttemptCount++;
        if (rejection.TriggerVelocityBlock)
            _restrictions.Add(new AccountRestriction(AccountRestrictionKind.VelocityBlock, rejection.Reason, rejection.VelocityBlockExpiresAtUtc));
        if (rejection.RejectedPayment is not null)
            _payments[rejection.RejectedPayment.Reference] = rejection.RejectedPayment;
        return Task.CompletedTask;
    }

    public Task<Payment?> FindForDispatchAsync(string paymentReference, CancellationToken cancellationToken = default)
    {
        var payment = _payments.GetValueOrDefault(paymentReference);
        if (payment is null || !RejectSettlementWrite)
            return Task.FromResult(payment);

        // Return a detached copy so a rejected write cannot change the persisted payment in this test.
        return Task.FromResult<Payment?>(Payment.Rehydrate(
            payment.Reference, payment.Version, payment.BusinessDate, payment.Channel, payment.PayerId,
            payment.FundingWalletId, payment.BillerCode, payment.ServiceCode, payment.AccountReference,
            payment.InvoiceId, payment.BillingPeriod, payment.QuoteId, payment.RecipientPhone,
            payment.Principal, payment.Fee, payment.Total, payment.Commission, payment.Currency,
            payment.PricingVersion, payment.RuleVersion, payment.ExternalReference, payment.FailureReason,
            payment.CreatedAtUtc, payment.FirstUncertainAtUtc, payment.StateKind, payment.Transitions));
    }

    public Task<bool> TryMarkSentToBillerAsync(Payment payment, string dispatchReference, DateTimeOffset atUtc, CancellationToken cancellationToken = default)
        => Task.FromResult(true);

    public Task<bool> TryApplyCompletionAsync(Payment payment, string? externalReference, string evidenceReference, DateTimeOffset atUtc, CancellationToken cancellationToken = default)
    {
        if (RejectSettlementWrite)
            return Task.FromResult(false);

        HeldBalance -= payment.Total;
        AvailableBalance += payment.Commission;
        return Task.FromResult(true);
    }

    public Task<bool> TryApplyRefusalAndReleaseAsync(Payment payment, string reason, string evidenceReference, string releaseReference, DateTimeOffset atUtc, CancellationToken cancellationToken = default)
    {
        if (RejectSettlementWrite)
            return Task.FromResult(false);

        HeldBalance -= payment.Total;
        AvailableBalance += payment.Total;
        return Task.FromResult(true);
    }

    public Task<bool> TryMarkUnknownAndScheduleChecksAsync(Payment payment, string reason, string evidenceReference, IReadOnlyList<ScheduledStatusCheck> statusChecks, DateTimeOffset atUtc, CancellationToken cancellationToken = default)
    {
        _checks.AddRange(statusChecks);
        return Task.FromResult(true);
    }

    public Task CompleteStatusCheckAttemptAsync(string paymentReference, int attemptNumber, bool cancelRemaining, CancellationToken cancellationToken = default)
    {
        if (cancelRemaining) _checks.RemoveAll(c => c.PaymentReference == paymentReference);
        else _checks.RemoveAll(c => c.PaymentReference == paymentReference && c.AttemptNumber == attemptNumber);
        return Task.CompletedTask;
    }
}
