using PayLink.Domain.FraudChecks;
using PayLink.Domain.Payments;
using PayLink.Domain.SharedKernel;

namespace PayLink.Application.Payments;

public sealed record BillInquiryCommand(
    string PayerId,
    PaymentChannel Channel,
    string BillerCode,
    string ServiceCode,
    string AccountReference,
    decimal? DeclaredPrincipal = null);

public sealed class ServiceUnavailableForInquiryException(string message) : Exception(message);
public sealed class InvalidInquiryInputException(string message) : Exception(message);

/// <summary>Produces bound, expiring price quotes without reserving funds or creating a payment on inquiry timeout.</summary>
public sealed class BillInquiryService(
    IServiceCatalogReader catalog,
    IBillerGatewayPort billerGateway,
    IPricingRuleReader pricing,
    IQuoteStore quotes,
    TimeProvider clock)
{
    public async Task<Quote> InquireAsync(BillInquiryCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentException.ThrowIfNullOrWhiteSpace(command.PayerId);
        ArgumentException.ThrowIfNullOrWhiteSpace(command.BillerCode);
        ArgumentException.ThrowIfNullOrWhiteSpace(command.ServiceCode);
        ArgumentException.ThrowIfNullOrWhiteSpace(command.AccountReference);

        var offer = await catalog.FindServiceAsync(command.BillerCode, command.ServiceCode, cancellationToken)
            ?? throw new InvalidInquiryInputException("Requested biller service was not found.");

        if (!offer.BillerActive || !offer.ServiceActive)
            throw new InvalidInquiryInputException("Requested biller service is disabled.");

        decimal principal;
        string? invoiceId = null;
        string? billingPeriod = null;

        var usesLiveInquiry = string.Equals(offer.InquiryMode, "live", StringComparison.OrdinalIgnoreCase)
            || (string.IsNullOrWhiteSpace(offer.InquiryMode) && offer.RequiresLiveInquiry);
        var adapterKey = string.IsNullOrWhiteSpace(offer.AdapterName) ? offer.BillerCode : offer.AdapterName;

        if (usesLiveInquiry)
        {
            BillerBillInquiry? bill;
            try
            {
                bill = await billerGateway.InquireAsync(adapterKey, command.AccountReference.Trim(), cancellationToken);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new ServiceUnavailableForInquiryException("Live biller inquiry timed out; no quote was issued.");
            }
            catch (HttpRequestException)
            {
                throw new ServiceUnavailableForInquiryException("Live biller inquiry failed; no quote was issued.");
            }

            if (bill is null)
                throw new ServiceUnavailableForInquiryException("Live biller returned no payable bill.");

            if (!string.Equals(bill.Currency, EgpMoney.DefaultCurrency, StringComparison.OrdinalIgnoreCase))
                throw new InvalidInquiryInputException("Biller inquiry currency is not supported.");

            principal = bill.Principal;
            invoiceId = bill.InvoiceId;
            billingPeriod = bill.BillingPeriod;
        }
        else
        {
            if (command.DeclaredPrincipal is null)
                throw new InvalidInquiryInputException("Principal is required for declared-amount services.");

            principal = command.DeclaredPrincipal.Value;
        }

        var validatedPrincipal = EgpMoney.Create(principal, EgpMoney.DefaultCurrency, allowZero: false);
        var min = Math.Max(PrincipalBoundsCheckHandler.GlobalMinPrincipal, offer.MinPrincipal);
        var max = Math.Min(PrincipalBoundsCheckHandler.GlobalMaxPrincipal, offer.MaxPrincipal);
        if (validatedPrincipal.Amount < min || validatedPrincipal.Amount > max)
            throw new InvalidInquiryInputException($"Principal must be between {min:F2} and {max:F2} EGP.");

        var now = clock.GetUtcNow();
        var price = await pricing.CalculateAsync(
            offer.BillerCode,
            offer.ServiceCode,
            validatedPrincipal.Amount,
            command.Channel,
            now,
            cancellationToken);

        var quoteId = $"Q-{Guid.NewGuid():N}"[..14].ToUpperInvariant();
        var quote = Quote.Create(
            quoteId,
            command.PayerId,
            command.Channel,
            offer.BillerCode,
            offer.ServiceCode,
            command.AccountReference,
            invoiceId,
            billingPeriod,
            validatedPrincipal.Amount,
            price.Fee,
            price.Commission,
            EgpMoney.DefaultCurrency,
            price.PricingVersion,
            price.RuleVersion,
            now,
            price.PromotionEndsAtUtc);

        await quotes.SaveAsync(quote, cancellationToken);
        return quote;
    }
}
