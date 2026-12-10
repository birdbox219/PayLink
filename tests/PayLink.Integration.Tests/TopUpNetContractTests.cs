using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using PayLink.Application.BillerIntegration;
using PayLink.Infrastructure.BillerIntegration.TopUpNet;
using PayLink.MockBillerHost;
using Xunit;

namespace PayLink.Integration.Tests;

public sealed class TopUpNetContractTests
{
    [Fact]
    public async Task AcceptanceIsPendingAndDuplicateCallbacksCarryOneEventIdentity()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var events = System.Threading.Channels.Channel.CreateUnbounded<(string Body, string Timestamp, string Signature)>();
        var receiverBuilder = WebApplication.CreateBuilder();
        receiverBuilder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var receiver = receiverBuilder.Build();
        receiver.MapPost("/callback", async (HttpRequest request, CancellationToken cancellationToken) =>
        {
            using var reader = new StreamReader(request.Body);
            await events.Writer.WriteAsync((await reader.ReadToEndAsync(cancellationToken),
                request.Headers["X-TopUpNet-Timestamp"].ToString(),
                request.Headers["X-TopUpNet-Signature"].ToString()), cancellationToken);
            return Results.Ok();
        });
        await receiver.StartAsync(deadline.Token);

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Configuration["BILLER_MODE"] = "TopUpNet";
        builder.Configuration["TopUpNet:CallbackUrl"] = $"{receiver.Urls.Single()}/callback";
        builder.Configuration["TopUpNet:SigningSecret"] = "contract-test-secret";
        builder.Configuration["TopUpNet:DuplicateCallback"] = "true";
        builder.Configuration["TopUpNet:CallbackDelayMilliseconds"] = "0";
        MockBillerRoutes.Configure(builder);
        await using var app = builder.Build();
        MockBillerRoutes.Map(app);
        await app.StartAsync(deadline.Token);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        using var response = await client.PostAsJsonAsync("recharges",
            new { reference = "PL-T1", phone = "+201001234567", amount = 50m, currency = "EGP" }, deadline.Token);
        var accepted = await response.Content.ReadFromJsonAsync<JsonElement>(deadline.Token);
        var first = await events.Reader.ReadAsync(deadline.Token);
        var duplicate = await events.Reader.ReadAsync(deadline.Token);

        Assert.Equal(System.Net.HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal("accepted", accepted.GetProperty("status").GetString());
        Assert.Equal(first.Body, duplicate.Body);
        using var payload = JsonDocument.Parse(first.Body);
        Assert.Equal("TN-PL-T1", payload.RootElement.GetProperty("eventId").GetString());
        Assert.Equal("success", payload.RootElement.GetProperty("outcome").GetString());
        var verifier = new TopUpNetCallbackVerifier("contract-test-secret", TimeProvider.System);
        Assert.True(verifier.Verify(first.Timestamp, first.Signature, Encoding.UTF8.GetBytes(first.Body)));
        Assert.True(verifier.Verify(duplicate.Timestamp, duplicate.Signature, Encoding.UTF8.GetBytes(duplicate.Body)));
        Assert.False(verifier.Verify(first.Timestamp, first.Signature, Encoding.UTF8.GetBytes(first.Body + " ")));
        Assert.False(new TopUpNetCallbackVerifier("different-test-secret", TimeProvider.System)
            .Verify(first.Timestamp, first.Signature, Encoding.UTF8.GetBytes(first.Body)));
        var lateVerifier = new TopUpNetCallbackVerifier("contract-test-secret",
            new FixedClock(DateTimeOffset.FromUnixTimeSeconds(long.Parse(first.Timestamp)).AddMinutes(6)));
        Assert.False(lateVerifier.Verify(first.Timestamp, first.Signature, Encoding.UTF8.GetBytes(first.Body)));

        var adapter = new TopUpNetAdapter(client);
        Assert.Equal(new BillerOutcome(BillerOutcomeKind.Pending, "TN-PL-T1"),
            await adapter.PayAsync(new BillerPayment("PL-T1", "+201001234567", null, null, 50m, "EGP"),
                deadline.Token));
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
