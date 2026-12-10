using PayLink.Application.BillerIntegration;
using PayLink.Infrastructure.BillerIntegration;
using Xunit;

namespace PayLink.Integration.Tests;

public sealed class BillerAdapterFactoryTests
{
    [Fact]
    public async Task ExtraProviderUsesTheExistingContractThroughRegistration()
    {
        IBillerAdapterFactory factory = new BillerAdapterFactory([new("TestPower", () => new TestPowerAdapter())]);

        Assert.True(factory.IsRegistered("testpower"));
        Assert.False(factory.IsRegistered("unconfigured"));
        Assert.Throws<KeyNotFoundException>(() => factory.Create("unconfigured"));
        var adapter = factory.Create("TestPower");
        var invoice = Assert.IsType<BillInquiry>(await adapter.InquireAsync("meter-1", default));
        Assert.Equal(new BillInquiry("invoice-1", "2026-12", 200m, "EGP"), invoice);
        var payment = new BillerPayment("PL-TEST", "meter-1", invoice.InvoiceId, invoice.BillingPeriod,
            invoice.Principal, invoice.Currency);
        Assert.Equal(new BillerOutcome(BillerOutcomeKind.Confirmed, "TEST-PL-TEST"),
            await adapter.PayAsync(payment, default));
    }

    private sealed class TestPowerAdapter : IBillerAdapter
    {
        public Task<BillInquiry?> InquireAsync(string accountReference, CancellationToken cancellationToken) =>
            Task.FromResult<BillInquiry?>(new("invoice-1", "2026-12", 200m, "EGP"));

        public Task<BillerOutcome> PayAsync(BillerPayment payment, CancellationToken cancellationToken) =>
            GetStatusAsync(payment.PaymentReference, cancellationToken);

        public Task<BillerOutcome> GetStatusAsync(string paymentReference, CancellationToken cancellationToken) =>
            Task.FromResult(new BillerOutcome(BillerOutcomeKind.Confirmed, $"TEST-{paymentReference}"));
    }
}
