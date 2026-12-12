using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using PayLink.Domain.Payments;
using PayLink.Domain.SharedKernel;

namespace PayLink.Application.Payments;

/// <summary>Produces a deterministic hash over normalized payment inputs before idempotency checks.</summary>
public static class CanonicalPaymentIntent
{
    public static string ComputeFingerprint(
        PaymentChannel channel,
        string quoteId,
        decimal authorizedTotal,
        string currency,
        string? buyerPhone = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(quoteId);
        var money = EgpMoney.Create(authorizedTotal, currency, allowZero: false);
        var normalizedPhone = channel == PaymentChannel.RetailAgent
            ? EgyptianPhoneNormalizer.Normalize(buyerPhone ?? string.Empty)
            : string.IsNullOrWhiteSpace(buyerPhone) ? string.Empty : EgyptianPhoneNormalizer.Normalize(buyerPhone);

        var canonical = string.Join('|',
            channel.ToString(),
            quoteId.Trim(),
            money.Amount.ToString("F2", CultureInfo.InvariantCulture),
            money.Currency,
            normalizedPhone);

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }
}
