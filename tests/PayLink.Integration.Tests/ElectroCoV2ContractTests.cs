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

public sealed class ElectroCoV2ContractTests
{
    [Fact]
    public async Task VersionTwoRequiresSignaturesAndUsesRenamedIntegerPiasterFields()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Configuration["BILLER_MODE"] = "ElectroCo";
        builder.Configuration["ElectroCo:V2SigningSecret"] = "electroco-v2-contract-secret";
        await using var app = builder.Build();
        MockBillerRoutes.Map(app);
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        using var unsigned = await client.GetAsync("v2/bills/METER-001");
        Assert.Equal(HttpStatusCode.Unauthorized, unsigned.StatusCode);

        using var request = new HttpRequestMessage(HttpMethod.Get, "v2/bills/METER-001");
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture);
        var signature = System.Security.Cryptography.HMACSHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes("electroco-v2-contract-secret"),
            System.Text.Encoding.UTF8.GetBytes($"GET\n/v2/bills/METER-001\n{timestamp}\n"));
        request.Headers.Add("X-ElectroCo-Timestamp", timestamp);
        request.Headers.Add("X-ElectroCo-Signature", Convert.ToHexStringLower(signature));
        using var signed = await client.SendAsync(request);
        signed.EnsureSuccessStatusCode();
        var body = await signed.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("ELEC-001", body.GetProperty("billCode").GetString());
        Assert.Equal(35000, body.GetProperty("amountPiasters").GetInt64());
        Assert.False(body.TryGetProperty("amount", out _));

        var adapter = new ElectroCoV2Adapter(client, "electroco-v2-contract-secret", TimeProvider.System);
        var invoice = Assert.IsType<BillInquiry>(await adapter.InquireAsync("METER-001", default));
        var payment = new BillerPayment("PL-V2", "METER-001", invoice.InvoiceId, invoice.BillingPeriod,
            invoice.Principal, invoice.Currency);
        var outcome = await adapter.PayAsync(payment, default);
        Assert.Equal(new BillerOutcome(BillerOutcomeKind.Confirmed, "EC-PL-V2"), outcome);
        Assert.Equal(outcome, await adapter.GetStatusAsync(payment.PaymentReference, default));
        Assert.Equal(outcome, await new ElectroCoV1Adapter(client).GetStatusAsync(payment.PaymentReference, default));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            adapter.PayAsync(payment with { Principal = 350.001m }, default));
    }
}
