using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PayLink.Application.BillerIntegration;
using PayLink.Application.Payments;
using PayLink.Domain.Fees;
using PayLink.Domain.Payments;
using PayLink.Infrastructure.Persistence;

namespace PayLink.Infrastructure.Payments;

public sealed class CatalogServiceReader(PayLinkDbContext database) : IServiceCatalogReader
{
    public async Task<ServiceCatalogOffer?> FindServiceAsync(
        string billerCode,
        string serviceCode,
        CancellationToken cancellationToken = default)
    {
        var row = await (
            from service in database.Services.AsNoTracking()
            join biller in database.Billers.AsNoTracking() on service.BillerCode equals biller.Code
            where service.BillerCode == billerCode && service.Code == serviceCode
            select new { biller, service })
            .SingleOrDefaultAsync(cancellationToken);

        if (row is null)
        {
            return null;
        }

        return new ServiceCatalogOffer(
            row.biller.Code,
            row.service.Code,
            row.biller.Active,
            row.service.Active,
            string.Equals(row.service.InquiryMode, "live", StringComparison.OrdinalIgnoreCase),
            row.service.Minimum,
            row.service.Maximum,
            row.biller.Adapter,
            row.service.InquiryMode);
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
        var adapterName = await ResolveAdapterNameAsync(billerCode, cancellationToken);
        var adapter = adapters.Create(adapterName);
        var inquiry = await adapter.InquireAsync(accountReference, cancellationToken);
        return inquiry is null
            ? null
            : new BillerBillInquiry(inquiry.InvoiceId, inquiry.BillingPeriod, inquiry.Principal, inquiry.Currency);
    }

    public async Task<BillerDispatchOutcome> PayAsync(
        BillerPayInstruction instruction,
        CancellationToken cancellationToken = default)
    {
        var adapterName = await ResolveAdapterNameAsync(instruction.BillerCode, cancellationToken);
        var adapter = adapters.Create(adapterName);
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
        var adapterName = await ResolveAdapterNameAsync(billerCode, cancellationToken);
        var adapter = adapters.Create(adapterName);
        var outcome = await adapter.GetStatusAsync(paymentReference, cancellationToken);
        return MapOutcome(outcome);
    }

    private async Task<string> ResolveAdapterNameAsync(string billerOrAdapter, CancellationToken cancellationToken)
    {
        if (adapters.IsRegistered(billerOrAdapter))
        {
            return billerOrAdapter;
        }

        var adapter = await database.Billers.AsNoTracking()
            .Where(row => row.Code == billerOrAdapter)
            .Select(row => row.Adapter)
            .SingleOrDefaultAsync(cancellationToken);

        return string.IsNullOrWhiteSpace(adapter) ? billerOrAdapter : adapter;
    }

    private static BillerDispatchOutcome MapOutcome(BillerOutcome outcome) =>
        outcome.Kind switch
        {
            BillerOutcomeKind.Confirmed => new BillerDispatchOutcome(BillerDispatchOutcomeKind.Confirmed, outcome.ExternalReference, outcome.Reason),
            BillerOutcomeKind.Refused => new BillerDispatchOutcome(BillerDispatchOutcomeKind.Refused, outcome.ExternalReference, outcome.Reason),
            BillerOutcomeKind.Pending => new BillerDispatchOutcome(BillerDispatchOutcomeKind.Pending, outcome.ExternalReference, outcome.Reason),
            _ => new BillerDispatchOutcome(BillerDispatchOutcomeKind.Unknown, outcome.ExternalReference, outcome.Reason)
        };
}

public sealed class PostgresPricingRuleReader(PayLinkDbContext database) : IPricingRuleReader
{
    public async Task<FeeQuoteCalculation> CalculateAsync(
        string billerCode,
        string serviceCode,
        decimal principal,
        PaymentChannel channel,
        DateTimeOffset atUtc,
        CancellationToken cancellationToken = default)
    {
        var activePromo = await database.FeeAndLimitConfigs.AsNoTracking()
            .Where(row =>
                row.Scope == "Promotion" &&
                row.RuleKey == billerCode &&
                row.EffectiveFrom <= atUtc &&
                (row.EffectiveUntil == null || atUtc < row.EffectiveUntil))
            .OrderByDescending(row => row.Version)
            .FirstOrDefaultAsync(cancellationToken);

        if (activePromo is not null)
        {
            return new FeeQuoteCalculation(
                Fee: 0.00m,
                Commission: 0.00m,
                PricingVersion: $"promo-v{activePromo.Version}",
                RuleVersion: $"rules-v{activePromo.Version}",
                PromotionEndsAtUtc: activePromo.EffectiveUntil);
        }

        var serviceConfig = await database.FeeAndLimitConfigs.AsNoTracking()
            .Where(row =>
                row.Scope == "ServiceFee" &&
                row.RuleKey == $"{billerCode}/{serviceCode}" &&
                row.EffectiveFrom <= atUtc &&
                (row.EffectiveUntil == null || atUtc < row.EffectiveUntil))
            .OrderByDescending(row => row.Version)
            .FirstOrDefaultAsync(cancellationToken);

        decimal fee;
        string pricingVersion;
        if (serviceConfig is not null && TryReadFeeConfig(serviceConfig.ConfigJson, principal, out var configuredFee))
        {
            fee = configuredFee;
            pricingVersion = $"cfg-v{serviceConfig.Version}";
        }
        else
        {
            fee = CalculateDefaultFee(serviceCode, principal);
            pricingVersion = "srs-v1";
        }

        var commission = channel == PaymentChannel.RetailAgent && fee > 0m
            ? decimal.Round(fee * 0.40m, 2, MidpointRounding.AwayFromZero)
            : 0.00m;

        return new FeeQuoteCalculation(
            Fee: fee,
            Commission: commission,
            PricingVersion: pricingVersion,
            RuleVersion: "rules-v1",
            PromotionEndsAtUtc: null);
    }

    private static decimal CalculateDefaultFee(string serviceCode, decimal principal) =>
        serviceCode.ToLowerInvariant() switch
        {
            "electricity" or "water" => 2.50m,
            "mobile" => PercentageFee.Calculate(principal, 0.015m, 1.00m),
            "internet" => principal <= 200.00m ? 2.00m : 4.00m,
            _ => principal <= 200.00m ? 2.00m : 4.00m
        };

    private static bool TryReadFeeConfig(string json, decimal principal, out decimal fee)
    {
        fee = 0m;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.TryGetProperty("fixedFee", out var fixedProp) && fixedProp.TryGetDecimal(out var fixedFee))
            {
                fee = decimal.Round(fixedFee, 2, MidpointRounding.AwayFromZero);
                return true;
            }

            if (root.TryGetProperty("rate", out var rateProp) && rateProp.TryGetDecimal(out var rate))
            {
                var minimum = root.TryGetProperty("minimum", out var minProp) && minProp.TryGetDecimal(out var minVal)
                    ? minVal
                    : 0m;
                fee = PercentageFee.Calculate(principal, rate, minimum);
                return true;
            }

            return false;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
