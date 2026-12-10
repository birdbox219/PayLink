using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using PayLink.Application.BillerIntegration;
using PayLink.Infrastructure.BillerIntegration.ElectroCo;
using PayLink.MockBillerHost;
using Xunit;

namespace PayLink.Integration.Tests;

public sealed class ElectroCoContractTests : IAsyncLifetime
{
    private WebApplication app = null!;
    private HttpClient client = null!;

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Configuration["BILLER_MODE"] = "ElectroCo";
        app = builder.Build();
        MockBillerRoutes.Map(app);
        await app.StartAsync();
        client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
    }

    [Fact]
    public async Task InquiryReturnsFixedInvoiceAndDoesNotCreateAPayment()
    {
        var inquiry = await client.GetFromJsonAsync<JsonElement>("v1/invoices/METER-001");

        Assert.Equal("ELEC-001", inquiry.GetProperty("invoiceId").GetString());
        Assert.Equal("2026-12", inquiry.GetProperty("billingPeriod").GetString());
        Assert.Equal(350m, inquiry.GetProperty("amount").GetDecimal());
        Assert.Equal("EGP", inquiry.GetProperty("currency").GetString());
        using var status = await client.GetAsync("v1/payments/not-submitted");
        Assert.Equal(HttpStatusCode.NotFound, status.StatusCode);
    }

    [Fact]
    public async Task StableReferenceReplaysOriginalOutcomeAndRejectsChangedAmount()
    {
        var request = new
        {
            reference = "PL-100",
            meter = "METER-001",
            invoiceId = "ELEC-001",
            billingPeriod = "2026-12",
            amount = 350m,
            currency = "EGP"
        };

        using var first = await client.PostAsJsonAsync("v1/payments", request);
        using var replay = await client.PostAsJsonAsync("v1/payments", request);
        using var conflict = await client.PostAsJsonAsync("v1/payments", request with { amount = 352.50m });
        var status = await client.GetFromJsonAsync<JsonElement>("v1/payments/PL-100");

        first.EnsureSuccessStatusCode();
        replay.EnsureSuccessStatusCode();
        Assert.Equal(await first.Content.ReadAsStringAsync(), await replay.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.Equal("paid", status.GetProperty("status").GetString());
        Assert.Equal("EC-PL-100", status.GetProperty("externalReference").GetString());
    }

    [Fact]
    public async Task AdapterPaysExactPrincipalAndReadsTheSameProviderReference()
    {
        var adapter = new ElectroCoV1Adapter(client);
        var invoice = Assert.IsType<BillInquiry>(await adapter.InquireAsync("METER-001", default));
        var payment = new BillerPayment("PL-101", "METER-001", invoice.InvoiceId, invoice.BillingPeriod,
            invoice.Principal, invoice.Currency);

        var outcome = await adapter.PayAsync(payment, default);
        Assert.Equal(new BillerOutcome(BillerOutcomeKind.Confirmed, "EC-PL-101"), outcome);
        Assert.Equal(outcome, await adapter.GetStatusAsync("PL-101", default));
    }

    [Fact]
    public async Task AdapterSeparatesExplicitRefusalFromUnknownStatus()
    {
        var adapter = new ElectroCoV1Adapter(client);
        var wrongAmount = new BillerPayment("PL-102", "METER-001", "ELEC-001", "2026-12", 352.50m, "EGP");

        Assert.Equal(new BillerOutcome(BillerOutcomeKind.Refused, "EC-PL-102", "invoice_mismatch"),
            await adapter.PayAsync(wrongAmount, default));
        Assert.Equal(BillerOutcome.Unknown, await adapter.GetStatusAsync("not-submitted", default));
    }

    [Fact]
    public async Task LostPayResponseDoesNotLoseProviderOutcomeOrRequireAnotherPayCall()
    {
        var transport = new LosePayResponseHandler();
        using var faultedClient = new HttpClient(transport) { BaseAddress = client.BaseAddress };
        var adapter = new ElectroCoV1Adapter(faultedClient);
        var invoice = Assert.IsType<BillInquiry>(await adapter.InquireAsync("METER-001", default));
        var payment = new BillerPayment("PL-DELAY", "METER-001", invoice.InvoiceId, invoice.BillingPeriod,
            invoice.Principal, invoice.Currency);

        Assert.Equal(BillerOutcome.Unknown, await adapter.PayAsync(payment, default));
        Assert.Equal(new BillerOutcome(BillerOutcomeKind.Confirmed, "EC-PL-DELAY"),
            await adapter.GetStatusAsync(payment.PaymentReference, default));
        Assert.Equal(1, transport.PayCalls);
    }

    private sealed class LosePayResponseHandler() : DelegatingHandler(new SocketsHttpHandler())
    {
        public int PayCalls { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method != HttpMethod.Post)
            {
                return await base.SendAsync(request, cancellationToken);
            }

            PayCalls++;
            using var response = await base.SendAsync(request, cancellationToken);
            response.EnsureSuccessStatusCode();
            // The provider accepted the real HTTP request; simulate losing its reply at the client.
            throw new TaskCanceledException("The payment response timed out.", new TimeoutException());
        }
    }

    public async Task DisposeAsync()
    {
        client.Dispose();
        await app.DisposeAsync();
    }
}
