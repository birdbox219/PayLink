using PayLink.Domain.SharedKernel;

namespace PayLink.Domain.Payments;

public enum PaymentChannel
{
    Direct,
    RetailAgent
}

public sealed record PaymentTransition(
    PaymentStateKind From,
    PaymentStateKind To,
    string EvidenceReference,
    string Reason,
    DateTimeOffset OccurredAtUtc);

/// <summary>Authoritative payment aggregate delegating lifecycle rules to its current IPaymentState.</summary>
public sealed class Payment
{
    private readonly List<PaymentTransition> _transitions = [];
    private IPaymentState _state;

    public string Reference { get; }
    public long Version { get; private set; }
    public DateOnly BusinessDate { get; }
    public PaymentChannel Channel { get; }
    public string PayerId { get; }
    public string FundingWalletId { get; }
    public string BillerCode { get; }
    public string ServiceCode { get; }
    public string AccountReference { get; }
    public string? InvoiceId { get; }
    public string? BillingPeriod { get; }
    public string QuoteId { get; }
    public string? RecipientPhone { get; }
    public decimal Principal { get; }
    public decimal Fee { get; }
    public decimal Total { get; }
    public decimal Commission { get; private set; }
    public string Currency { get; }
    public string PricingVersion { get; }
    public string RuleVersion { get; }
    public string? ExternalReference { get; private set; }
    public string? FailureReason { get; private set; }
    public DateTimeOffset CreatedAtUtc { get; }
    public DateTimeOffset? FirstUncertainAtUtc { get; private set; }

    public PaymentStateKind StateKind => _state.Kind;
    public bool IsTerminal => _state.IsTerminal;
    public bool BlocksFixedInvoiceRepayment => StateKind is PaymentStateKind.FundsHeld
        or PaymentStateKind.SentToBiller
        or PaymentStateKind.Unknown
        or PaymentStateKind.Completed;
    public IReadOnlyList<PaymentTransition> Transitions => _transitions;

    private Payment(
        string reference,
        long version,
        DateOnly businessDate,
        PaymentChannel channel,
        string payerId,
        string fundingWalletId,
        string billerCode,
        string serviceCode,
        string accountReference,
        string? invoiceId,
        string? billingPeriod,
        string quoteId,
        string? recipientPhone,
        decimal principal,
        decimal fee,
        decimal total,
        decimal commission,
        string currency,
        string pricingVersion,
        string ruleVersion,
        string? externalReference,
        string? failureReason,
        DateTimeOffset createdAtUtc,
        DateTimeOffset? firstUncertainAtUtc,
        IPaymentState state,
        IEnumerable<PaymentTransition>? transitions = null)
    {
        Reference = reference;
        Version = version;
        BusinessDate = businessDate;
        Channel = channel;
        PayerId = payerId;
        FundingWalletId = fundingWalletId;
        BillerCode = billerCode;
        ServiceCode = serviceCode;
        AccountReference = accountReference;
        InvoiceId = invoiceId;
        BillingPeriod = billingPeriod;
        QuoteId = quoteId;
        RecipientPhone = recipientPhone;
        Principal = principal;
        Fee = fee;
        Total = total;
        Commission = commission;
        Currency = currency;
        PricingVersion = pricingVersion;
        RuleVersion = ruleVersion;
        ExternalReference = externalReference;
        FailureReason = failureReason;
        CreatedAtUtc = createdAtUtc;
        FirstUncertainAtUtc = firstUncertainAtUtc;
        _state = state;
        if (transitions is not null)
            _transitions.AddRange(transitions);
    }

    public static Payment Initiate(
        string reference,
        PaymentChannel channel,
        string payerId,
        string fundingWalletId,
        string billerCode,
        string serviceCode,
        string accountReference,
        string? invoiceId,
        string? billingPeriod,
        string quoteId,
        string? recipientPhone,
        decimal principal,
        decimal fee,
        string currency,
        string pricingVersion,
        string ruleVersion,
        DateTimeOffset createdAtUtc)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reference);
        ArgumentException.ThrowIfNullOrWhiteSpace(payerId);
        ArgumentException.ThrowIfNullOrWhiteSpace(fundingWalletId);
        ArgumentException.ThrowIfNullOrWhiteSpace(billerCode);
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceCode);
        ArgumentException.ThrowIfNullOrWhiteSpace(accountReference);
        ArgumentException.ThrowIfNullOrWhiteSpace(quoteId);
        ArgumentException.ThrowIfNullOrWhiteSpace(pricingVersion);
        ArgumentException.ThrowIfNullOrWhiteSpace(ruleVersion);

        var validatedPrincipal = EgpMoney.Create(principal, currency, allowZero: false);
        var validatedFee = EgpMoney.Create(fee, currency, allowZero: true);
        var total = validatedPrincipal + validatedFee;

        string? normalizedPhone = null;
        if (channel == PaymentChannel.RetailAgent)
        {
            normalizedPhone = EgyptianPhoneNormalizer.Normalize(recipientPhone ?? string.Empty);
        }
        else if (!string.IsNullOrWhiteSpace(recipientPhone))
        {
            normalizedPhone = EgyptianPhoneNormalizer.Normalize(recipientPhone);
        }

        return new Payment(
            reference.Trim(),
            0,
            CairoBusinessDate.FromUtc(createdAtUtc),
            channel,
            payerId.Trim(),
            fundingWalletId.Trim(),
            billerCode.Trim(),
            serviceCode.Trim(),
            accountReference.Trim(),
            string.IsNullOrWhiteSpace(invoiceId) ? null : invoiceId.Trim(),
            string.IsNullOrWhiteSpace(billingPeriod) ? null : billingPeriod.Trim(),
            quoteId.Trim(),
            normalizedPhone,
            validatedPrincipal.Amount,
            validatedFee.Amount,
            total.Amount,
            0.00m,
            EgpMoney.DefaultCurrency,
            pricingVersion.Trim(),
            ruleVersion.Trim(),
            null,
            null,
            createdAtUtc,
            null,
            InitiatedState.Instance);
    }

    public static Payment Rehydrate(
        string reference,
        long version,
        DateOnly businessDate,
        PaymentChannel channel,
        string payerId,
        string fundingWalletId,
        string billerCode,
        string serviceCode,
        string accountReference,
        string? invoiceId,
        string? billingPeriod,
        string quoteId,
        string? recipientPhone,
        decimal principal,
        decimal fee,
        decimal total,
        decimal commission,
        string currency,
        string pricingVersion,
        string ruleVersion,
        string? externalReference,
        string? failureReason,
        DateTimeOffset createdAtUtc,
        DateTimeOffset? firstUncertainAtUtc,
        PaymentStateKind state,
        IEnumerable<PaymentTransition> transitions) => new(
            reference, version, businessDate, channel, payerId, fundingWalletId,
            billerCode, serviceCode, accountReference, invoiceId, billingPeriod, quoteId,
            recipientPhone, principal, fee, total, commission, currency, pricingVersion,
            ruleVersion, externalReference, failureReason, createdAtUtc, firstUncertainAtUtc,
            PaymentStateFactory.FromKind(state), transitions);

    public void Reject(string reason, string evidenceReference, DateTimeOffset occurredAtUtc)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        ArgumentException.ThrowIfNullOrWhiteSpace(evidenceReference);
        FailureReason = reason.Trim();
        Apply(_state.OnReject(), evidenceReference, reason.Trim(), occurredAtUtc);
    }

    public void HoldFunds(string holdReference, DateTimeOffset occurredAtUtc)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(holdReference);
        Apply(_state.OnHoldFunds(), holdReference, "Funds reserved for payment authorization.", occurredAtUtc);
    }

    public void MarkSentToBiller(string dispatchReference, DateTimeOffset occurredAtUtc)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dispatchReference);
        Apply(_state.OnSendToBiller(), dispatchReference, "Dispatched principal to biller.", occurredAtUtc);
    }

    public void MarkUnknown(string reason, string evidenceReference, DateTimeOffset occurredAtUtc)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        ArgumentException.ThrowIfNullOrWhiteSpace(evidenceReference);
        var next = _state.OnTimeoutOrAmbiguous();
        FirstUncertainAtUtc ??= occurredAtUtc;
        Apply(next, evidenceReference, reason.Trim(), occurredAtUtc);
    }

    public void Complete(string? externalReference, string evidenceReference, decimal commission, DateTimeOffset occurredAtUtc)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(evidenceReference);
        var validatedCommission = EgpMoney.Create(commission, Currency, allowZero: true);
        if (Channel == PaymentChannel.Direct && validatedCommission.Amount > 0m)
            throw new InvalidOperationException("Direct customer payments cannot earn agent commission.");

        var next = _state.OnConfirm();
        if (!string.IsNullOrWhiteSpace(externalReference))
            ExternalReference = externalReference.Trim();
        Commission = validatedCommission.Amount;
        Apply(next, evidenceReference, "Confirmed biller success; captured held funds.", occurredAtUtc);
    }

    public void MarkFailed(string reason, string evidenceReference, DateTimeOffset occurredAtUtc)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        ArgumentException.ThrowIfNullOrWhiteSpace(evidenceReference);
        var next = _state.OnRefuse();
        FailureReason = reason.Trim();
        Commission = 0.00m;
        Apply(next, evidenceReference, reason.Trim(), occurredAtUtc);
    }

    public void ReleaseHold(string releaseReference, DateTimeOffset occurredAtUtc)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(releaseReference);
        Apply(_state.OnReleaseHold(), releaseReference, "Released full hold to funding wallet.", occurredAtUtc);
    }

    /// <summary>
    /// Validates both SentToBiller/Unknown -> Failed and Failed -> Refunded before mutating,
    /// matching SRS §3.1's requirement to persist failure and release in one transaction.
    /// </summary>
    public void FailAndRelease(string reason, string evidenceReference, string releaseReference, DateTimeOffset occurredAtUtc)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        ArgumentException.ThrowIfNullOrWhiteSpace(evidenceReference);
        ArgumentException.ThrowIfNullOrWhiteSpace(releaseReference);

        var failedState = _state.OnRefuse();
        var refundedState = failedState.OnReleaseHold();

        FailureReason = reason.Trim();
        Commission = 0.00m;
        Apply(failedState, evidenceReference, reason.Trim(), occurredAtUtc);
        Apply(refundedState, releaseReference, "Released full hold to funding wallet.", occurredAtUtc);
    }

    private void Apply(IPaymentState nextState, string evidenceReference, string reason, DateTimeOffset occurredAtUtc)
    {
        var previous = _state.Kind;
        _state = nextState;
        Version++;
        _transitions.Add(new PaymentTransition(previous, nextState.Kind, evidenceReference.Trim(), reason, occurredAtUtc));
    }
}
