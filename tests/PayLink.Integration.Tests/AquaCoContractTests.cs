using System.Text;
using System.Xml.Linq;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using PayLink.Application.BillerIntegration;
using PayLink.Infrastructure.BillerIntegration.AquaCo;
using PayLink.MockBillerHost;
using Xunit;

namespace PayLink.Integration.Tests;

public sealed class AquaCoContractTests
{
    [Fact]
    public async Task OverpaymentReturnsBusinessRefusalAndPersistsTheResultByReference()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Configuration["BILLER_MODE"] = "AquaCo";
        builder.Configuration["AquaCo:PaymentDelayMilliseconds"] = "0";
        await using var app = builder.Build();
        MockBillerRoutes.Map(app);
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        var inquiry = await PostAsync(client, "<inquire><account>WATER-001</account></inquire>");
        Assert.Equal("125.00", inquiry.Element("amount")?.Value);
        using var content = new StringContent("""
            <Envelope><Body><pay><account>WATER-001</account><invoice>WATER-DEC-001</invoice>
            <period>2026-12</period><amount>125.01</amount><currency>EGP</currency>
            <reference>PL-W1</reference></pay></Body></Envelope>
            """, Encoding.UTF8, "text/xml");
        using var paymentResponse = await client.PostAsync("soap", content);
        paymentResponse.EnsureSuccessStatusCode();
        var payment = XElement.Parse(await paymentResponse.Content.ReadAsStringAsync())
            .Element("Body")!.Elements().Single();
        var status = await PostAsync(client, "<status><reference>PL-W1</reference></status>");

        Assert.Equal("OVERPAYMENT", payment.Element("code")?.Value);
        Assert.Equal("AQ-PL-W1", payment.Element("externalReference")?.Value);
        Assert.True(XNode.DeepEquals(payment, status));

        var adapter = new AquaCoAdapter(client);
        var invoice = Assert.IsType<BillInquiry>(await adapter.InquireAsync("WATER-001", default));
        Assert.Equal(125m, invoice.Principal);
        Assert.Equal(new BillerOutcome(BillerOutcomeKind.Refused, "AQ-PL-W1", "overpayment"),
            await adapter.GetStatusAsync("PL-W1", default));
    }

    private static async Task<XElement> PostAsync(HttpClient client, string operation)
    {
        using var content = new StringContent($"<Envelope><Body>{operation}</Body></Envelope>",
            Encoding.UTF8, "text/xml");
        using var response = await client.PostAsync("soap", content);
        response.EnsureSuccessStatusCode();
        return XElement.Parse(await response.Content.ReadAsStringAsync())
            .Element("Body")!.Elements().Single();
    }
}
