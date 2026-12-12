using PayLink.Domain.SharedKernel;

namespace PayLink.Domain.Payments;

public enum QuoteValidationErrorCode
{
    OwnershipMismatch,
    ChannelMismatch,
    ServiceDisabled,
    AlreadyConsumed,
    Expired,
    PriceConsentMismatch
}

public sealed class QuoteValidationException(QuoteValidationErrorCode code, string message) : Exception(message)
{
    public QuoteValidationErrorCode ErrorCode { get; } = code;
}

/// <summary>Expiring, single-use price quote bound to payer, channel, bill, amounts and pricing version.</summary>
public sealed class Quote
{
    public static readonly TimeSpan DefaultValidity = TimeSpan.FromMinutes(5);

    public string QuoteId { get; }
    public string PayerId { get; }
    public PaymentChannel Channel { get; }
    public string BillerCode { get; }
    public string ServiceCode { get; }
    public string AccountReference { get; }
    public string? InvoiceId { get; }
    public string? BillingPeriod { get; }
    public decimal Principal { get; }
    public decimal Fee { get; }
    public decimal Total { get; }
    public decimal Commission { get; }
    public string Currency { get; }
    public string PricingVersion { get; }
    public string RuleVersion { get; }
    public DateTimeOffset CreatedAtUtc { get; }
    public DateTimeOffset ExpiresAtUtc { get; }
    public DateTimeOffset? ConsumedAtUtc { get; private set; }

    public bool IsConsumed => ConsumedAtUtc is not null;

    private Quote(
        string quoteId,
        string payerId,
        PaymentChannel channel,
        string billerCode,
        string serviceCode,
        string accountReference,
        string? invoiceId,
        string? billingPeriod,
        decimal principal,
        decimal fee,
        decimal total,
        decimal commission,
        string currency,
        string pricingVersion,
        string ruleVersion,
        DateTimeOffset createdAtUtc,
        DateTimeOffset expiresAtUtc,
        DateTimeOffset? consumedAtUtc = null)
    {
        QuoteId = quoteId;
        PayerId = payerId;
        Channel = channel;
        BillerCode = billerCode;
        ServiceCode = serviceCode;
        AccountReference = accountReference;
        InvoiceId = invoiceId;
        BillingPeriod = billingPeriod;
        Principal = principal;
        Fee = fee;
        Total = total;
        Commission = commission;
        Currency = currency;
        PricingVersion = pricingVersion;
        RuleVersion = ruleVersion;
        CreatedAtUtc = createdAtUtc;
        ExpiresAtUtc = expiresAtUtc;
        ConsumedAtUtc = consumedAtUtc;
    }

    public static Quote Create(
        string quoteId,
        string payerId,
        PaymentChannel channel,
        string billerCode,
        string serviceCode,
        string accountReference,
        string? invoiceId,
        string? billingPeriod,
        decimal principal,
        decimal fee,
        decimal commission,
        string currency,
        string pricingVersion,
        string ruleVersion,
        DateTimeOffset createdAtUtc,
        DateTimeOffset? promotionEndsAtUtc = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(quoteId);
        ArgumentException.ThrowIfNullOrWhiteSpace(payerId);
        ArgumentException.ThrowIfNullOrWhiteSpace(billerCode);
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceCode);
        ArgumentException.ThrowIfNullOrWhiteSpace(accountReference);
        ArgumentException.ThrowIfNullOrWhiteSpace(pricingVersion);
        ArgumentException.ThrowIfNullOrWhiteSpace(ruleVersion);

        var p = EgpMoney.Create(principal, currency, allowZero: false);
        var f = EgpMoney.Create(fee, currency, allowZero: true);
        var c = EgpMoney.Create(commission, currency, allowZero: true);
        if (channel == PaymentChannel.Direct && c.Amount > 0m)
            throw new ArgumentException("Direct quotes cannot include agent commission.", nameof(commission));

        var defaultExpiry = createdAtUtc + DefaultValidity;
        var expiresAt = promotionEndsAtUtc is { } promoEnd && promoEnd < defaultExpiry
            ? promoEnd
            : defaultExpiry;

        return new Quote(
            quoteId.Trim(),
            payerId.Trim(),
            channel,
            billerCode.Trim(),
            serviceCode.Trim(),
            accountReference.Trim(),
            string.IsNullOrWhiteSpace(invoiceId) ? null : invoiceId.Trim(),
            string.IsNullOrWhiteSpace(billingPeriod) ? null : billingPeriod.Trim(),
            p.Amount,
            f.Amount,
            (p + f).Amount,
            c.Amount,
            EgpMoney.DefaultCurrency,
            pricingVersion.Trim(),
            ruleVersion.Trim(),
            createdAtUtc,
            expiresAt);
    }

    public static Quote Rehydrate(
        string quoteId, string payerId, PaymentChannel channel, string billerCode, string serviceCode,
        string accountReference, string? invoiceId, string? billingPeriod,
        decimal principal, decimal fee, decimal total, decimal commission, string currency,
        string pricingVersion, string ruleVersion, DateTimeOffset createdAtUtc,
        DateTimeOffset expiresAtUtc, DateTimeOffset? consumedAtUtc) => new(
            quoteId, payerId, channel, billerCode, serviceCode, accountReference,
            invoiceId, billingPeriod, principal, fee, total, commission, currency,
            pricingVersion, ruleVersion, createdAtUtc, expiresAtUtc, consumedAtUtc);

    public void ValidateForAuthorization(
        string payerId,
        PaymentChannel channel,
        decimal authorizedTotal,
        string currency,
        bool serviceActive,
        DateTimeOffset atUtc)
    {
        if (!string.Equals(PayerId, payerId, StringComparison.Ordinal))
            throw new QuoteValidationException(QuoteValidationErrorCode.OwnershipMismatch, "Quote belongs to a different payer.");

        if (Channel != channel)
            throw new QuoteValidationException(QuoteValidationErrorCode.ChannelMismatch, "Quote channel does not match payment channel.");

        if (!serviceActive)
            throw new QuoteValidationException(QuoteValidationErrorCode.ServiceDisabled, "The service is disabled for new payments.");

        if (IsConsumed)
            throw new QuoteValidationException(QuoteValidationErrorCode.AlreadyConsumed, "Quote has already been used.");

        if (atUtc >= ExpiresAtUtc)
            throw new QuoteValidationException(QuoteValidationErrorCode.Expired, "Quote has expired; request a new inquiry.");

        if (!string.Equals(currency?.Trim(), Currency, StringComparison.OrdinalIgnoreCase)
            || EgpMoney.GetScale(authorizedTotal) > 2
            || authorizedTotal != Total)
        {
            throw new QuoteValidationException(QuoteValidationErrorCode.PriceConsentMismatch, "Authorized total does not match the quoted total.");
        }
    }

    public void Consume(DateTimeOffset atUtc)
    {
        if (IsConsumed)
            throw new QuoteValidationException(QuoteValidationErrorCode.AlreadyConsumed, "Quote has already been consumed.");
        ConsumedAtUtc = atUtc;
    }
}
