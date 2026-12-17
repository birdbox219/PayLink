using Microsoft.EntityFrameworkCore;
using PayLink.Application.Payments;
using PayLink.Domain.Payments;
using PayLink.Infrastructure.Persistence;

namespace PayLink.Infrastructure.Payments;

public sealed class PostgresQuoteStore(PayLinkDbContext database) : IQuoteStore
{
    public async Task SaveAsync(Quote quote, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(quote);
        if (!Guid.TryParse(quote.PayerId, out var payerGuid))
        {
            throw new ArgumentException("Quote PayerId must be a valid user UUID.", nameof(quote));
        }

        var row = new QuoteRow
        {
            QuoteId = quote.QuoteId,
            PayerId = payerGuid,
            Channel = quote.Channel.ToString(),
            BillerCode = quote.BillerCode,
            ServiceCode = quote.ServiceCode,
            AccountReference = quote.AccountReference,
            InvoiceId = quote.InvoiceId,
            BillingPeriod = quote.BillingPeriod,
            Principal = quote.Principal,
            Fee = quote.Fee,
            Total = quote.Total,
            Commission = quote.Commission,
            Currency = quote.Currency,
            PricingVersion = quote.PricingVersion,
            RuleVersion = quote.RuleVersion,
            CreatedAtUtc = quote.CreatedAtUtc,
            ExpiresAtUtc = quote.ExpiresAtUtc,
            ConsumedAtUtc = quote.ConsumedAtUtc
        };

        database.Quotes.Add(row);
        await database.SaveChangesAsync(cancellationToken);
        database.Entry(row).State = EntityState.Detached;
    }

    public async Task<Quote?> FindAsync(string quoteId, CancellationToken cancellationToken = default)
    {
        var row = await database.Quotes.AsNoTracking()
            .SingleOrDefaultAsync(item => item.QuoteId == quoteId, cancellationToken);

        return row is null ? null : MapQuote(row);
    }

    internal static Quote MapQuote(QuoteRow row) =>
        Quote.Rehydrate(
            quoteId: row.QuoteId,
            payerId: row.PayerId.ToString("D"),
            channel: Enum.Parse<PaymentChannel>(row.Channel),
            billerCode: row.BillerCode,
            serviceCode: row.ServiceCode,
            accountReference: row.AccountReference,
            invoiceId: row.InvoiceId,
            billingPeriod: row.BillingPeriod,
            principal: row.Principal,
            fee: row.Fee,
            total: row.Total,
            commission: row.Commission,
            currency: row.Currency.Trim(),
            pricingVersion: row.PricingVersion,
            ruleVersion: row.RuleVersion,
            createdAtUtc: row.CreatedAtUtc,
            expiresAtUtc: row.ExpiresAtUtc,
            consumedAtUtc: row.ConsumedAtUtc);
}
