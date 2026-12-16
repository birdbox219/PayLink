using Microsoft.EntityFrameworkCore;
using PayLink.Application.BillerIntegration;
using PayLink.Application.Payments;
using PayLink.Domain.Fees;
using PayLink.Domain.Payments;
using PayLink.Infrastructure.Persistence;

namespace PayLink.Infrastructure.Payments;

public sealed class PostgresServiceCatalogReader(PayLinkDbContext database) : IServiceCatalogReader
{
    public async Task<ServiceCatalogOffer?> FindServiceAsync(
        string billerCode,
        string serviceCode,
        CancellationToken cancellationToken = default)
    {
        var normalizedBiller = billerCode.Trim().ToLowerInvariant();
        var normalizedService = serviceCode.Trim().ToLowerInvariant();

        var row = await (
            from biller in database.Billers.AsNoTracking()
            join service in database.Services.AsNoTracking() on biller.Code equals service.BillerCode
            where biller.Code == normalizedBiller && service.Code == normalizedService
            select new
            {
                biller.Code,
                ServiceCode = service.Code,
                BillerActive = biller.Active,
                ServiceActive = service.Active,
                service.InquiryMode,
                service.Minimum,
                service.Maximum,
                biller.Adapter
            })
            .SingleOrDefaultAsync(cancellationToken);

        if (row is null)
        {
            return null;
        }

        return new ServiceCatalogOffer(
            BillerCode: row.Code,
            ServiceCode: row.ServiceCode,
            BillerActive: row.BillerActive,
            ServiceActive: row.ServiceActive,
            RequiresLiveInquiry: string.Equals(row.InquiryMode, "live", StringComparison.OrdinalIgnoreCase),
            MinPrincipal: row.Minimum,
            MaxPrincipal: row.Maximum,
            AdapterName: row.Adapter,
            InquiryMode: row.InquiryMode);
    }
}

public sealed class SrsPricingRuleReader : IPricingRuleReader
{
    public const string CurrentPricingVersion = "srs-v1";
    public const string CurrentRuleVersion = "2026-11";

    public Task<FeeQuoteCalculation> CalculateAsync(
        string billerCode,
        string serviceCode,
        decimal principal,
        PaymentChannel channel,
        DateTimeOffset atUtc,
        CancellationToken cancellationToken = default)
    {
        var normalizedService = serviceCode.Trim().ToLowerInvariant();
        var fee = normalizedService switch
        {
            "electricity" or "water" => 2.50m,
            "mobile" => PercentageFee.Calculate(principal, 0.015m, 1.00m),
            "internet" => principal <= 200.00m ? 2.00m : 4.00m,
            _ => 2.50m
        };

        var commission = channel == PaymentChannel.RetailAgent
            ? decimal.Round(fee * 0.40m, 2, MidpointRounding.AwayFromZero)
            : 0.00m;

        return Task.FromResult(new FeeQuoteCalculation(
            Fee: fee,
            Commission: commission,
            PricingVersion: CurrentPricingVersion,
            RuleVersion: CurrentRuleVersion,
            PromotionEndsAtUtc: null));
    }
}

public sealed class AdapterBillerGatewayPort(
    IBillerAdapterFactory adapters,
    PayLinkDbContext database) : IBillerGatewayPort
{
    public async Task<BillerBillInquiry?> InquireAsync(
        string billerCode,
        string accountReference,
        CancellationToken cancellationToken = default)
    {
        var adapter = await ResolveAdapterAsync(billerCode, cancellationToken);
        var inquiry = await adapter.InquireAsync(accountReference, cancellationToken);
        return inquiry is null
            ? null
            : new BillerBillInquiry(inquiry.InvoiceId, inquiry.BillingPeriod, inquiry.Principal, inquiry.Currency);
    }

    public async Task<BillerDispatchOutcome> PayAsync(
        BillerPayInstruction instruction,
        CancellationToken cancellationToken = default)
    {
        var adapter = await ResolveAdapterAsync(instruction.BillerCode, cancellationToken);
        var outcome = await adapter.PayAsync(
            new BillerPayment(
                instruction.PaymentReference,
                instruction.AccountReference,
                instruction.InvoiceId,
                instruction.BillingPeriod,
                instruction.Principal,
                instruction.Currency),
            cancellationToken);

        return MapOutcome(outcome);
    }

    public async Task<BillerDispatchOutcome> GetStatusAsync(
        string billerCode,
        string paymentReference,
        CancellationToken cancellationToken = default)
    {
        var adapter = await ResolveAdapterAsync(billerCode, cancellationToken);
        var outcome = await adapter.GetStatusAsync(paymentReference, cancellationToken);
        return MapOutcome(outcome);
    }

    private async Task<IBillerAdapter> ResolveAdapterAsync(string billerCodeOrAdapter, CancellationToken cancellationToken)
    {
        if (adapters.IsRegistered(billerCodeOrAdapter))
        {
            return adapters.Create(billerCodeOrAdapter);
        }

        var normalized = billerCodeOrAdapter.Trim().ToLowerInvariant();
        var adapterName = await database.Billers.AsNoTracking()
            .Where(row => row.Code == normalized)
            .Select(row => row.Adapter)
            .SingleOrDefaultAsync(cancellationToken);

        if (string.IsNullOrWhiteSpace(adapterName))
        {
            throw new KeyNotFoundException($"No registered adapter found for biller '{billerCodeOrAdapter}'.");
        }

        return adapters.Create(adapterName);
    }

    private static BillerDispatchOutcome MapOutcome(BillerOutcome outcome) =>
        new(
            outcome.Kind switch
            {
                BillerOutcomeKind.Confirmed => BillerDispatchOutcomeKind.Confirmed,
                BillerOutcomeKind.Refused => BillerDispatchOutcomeKind.Refused,
                BillerOutcomeKind.Pending => BillerDispatchOutcomeKind.Pending,
                _ => BillerDispatchOutcomeKind.Unknown
            },
            outcome.ExternalReference,
            outcome.Reason);
}
