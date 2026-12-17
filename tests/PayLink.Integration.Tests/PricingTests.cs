using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using PayLink.Application.Payments;
using PayLink.Domain.Payments;
using Xunit;

namespace PayLink.Integration.Tests;

public sealed partial class PaymentRuntimeIntegrationTests
{
    private const string ConfigUrl = "/api/admin/configs";

    private static async Task<HttpResponseMessage> PutRule(HttpClient admin, RuleConfiguration rule, object value)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, $"{ConfigUrl}/{rule.RuleKey}")
        {
            Content = JsonContent.Create(new { value, reason = "Review new tariff" })
        };
        request.Headers.Add("If-Match", $"\"{rule.Version}\"");
        return await admin.SendAsync(request);
    }

    private static async Task<RuleConfiguration> ReadRule(HttpClient admin, string key) =>
        (await admin.GetFromJsonAsync<RuleConfiguration[]>(ConfigUrl))!.Single(r => r.RuleKey == key);

    private static async Task RestoreRule(HttpClient admin, RuleConfiguration original)
    {
        var active = await ReadRule(admin, original.RuleKey);
        if (active.Version != original.Version)
            (await PutRule(admin, active, original.Value)).EnsureSuccessStatusCode();
    }

    private static Task<HttpResponseMessage> MobileInquiry(HttpClient client, string amount) =>
        client.PostAsJsonAsync("/api/bills/inquire", new
        {
            billerCode = "topupnet",
            serviceCode = "mobile",
            accountReference = "01012345678",
            declaredPrincipal = amount
        });

    [PostgresFact]
    public async Task Us22RejectsInvalidAndStaleRulesAndPreservesBothVersions()
    {
        var actor = Guid.NewGuid();
        await SeedFundedWalletAsync(actor, Guid.NewGuid(), 100);
        using var app = CreateApp(new() { ["RabbitMq:Enabled"] = "false" });
        using var admin = app.CreateClient();
        using var buyer = app.CreateClient();
        buyer.DefaultRequestHeaders.Authorization = Bearer(actor, "Customer");
        admin.DefaultRequestHeaders.Authorization = Bearer(actor, "Admin");
        Assert.Equal(HttpStatusCode.Forbidden, (await buyer.GetAsync(ConfigUrl)).StatusCode);
        var limits = await ReadRule(admin, "limits");
        var promos = await ReadRule(admin, "promotions");
        var fee = await ReadRule(admin, "fees.water");
        Assert.Equal(HttpStatusCode.Forbidden, (await PutRule(buyer, fee, fee.Value)).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await PutRule(admin, fee, new { amount = 1.001m })).StatusCode);
        object Limits(decimal maximum) => new
        {
            minimum = 5,
            maximum,
            basicDaily = 5000,
            verifiedDaily = 30000,
            velocityLimit = 5,
            windowSeconds = 60,
            blockSeconds = 600
        };
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await PutRule(admin, limits, Limits(4))).StatusCode);
        var startUtc = DateTimeOffset.UtcNow.AddMinutes(-1);
        var endUtc = startUtc.AddMinutes(3);
        var window = new { billerCode = "topupnet", startUtc, endUtc };
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await PutRule(admin, promos, new
        {
            windows = new[] { window, new { billerCode = "electroco", startUtc, endUtc } }
        })).StatusCode);
        try
        {
            var edits = await Task.WhenAll(PutRule(admin, limits, Limits(60)), PutRule(admin, limits, Limits(61)));
            Assert.Single(edits, e => e.StatusCode == HttpStatusCode.OK);
            Assert.Single(edits, e => e.StatusCode == HttpStatusCode.PreconditionFailed);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, (await MobileInquiry(buyer, "67.00")).StatusCode);
            var history = await admin.GetFromJsonAsync<RuleConfiguration[]>(ConfigUrl + "?history=true");
            Assert.Contains(history!, r => r.RuleKey == "limits" && r.Version == limits.Version &&
                JsonElement.DeepEquals(limits.Value, r.Value));
            Assert.Contains(history!, r => r.RuleKey == "limits" && r.Version == limits.Version + 1 && r.ActorId == actor
                && r.Reason == "Review new tariff");
            await using var db = new NpgsqlConnection(Environment.GetEnvironmentVariable("PAYLINK_TEST_DB_OWNER"));
            await db.OpenAsync();
            await using var audit = new NpgsqlCommand("""
                SELECT count(*) FROM audit_logs WHERE "ActorUserId"=@actor AND "Action"='pricing_rule_updated'
                    AND "EntityRef"='limits' AND "Reason"=@reason
                    AND ("MaskedBefore"::jsonb->>'version')::int=@previous
                    AND ("MaskedAfter"::jsonb->>'version')::int=@next
                """, db);
            var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData("Review new tariff"u8))[..24];
            audit.Parameters.AddWithValue("reason", $"pricing_rule_updated evidence {digest}");
            audit.Parameters.AddWithValue("previous", limits.Version);
            audit.Parameters.AddWithValue("next", limits.Version + 1);
            audit.Parameters.AddWithValue("actor", actor);
            Assert.Equal(1L, (long)(await audit.ExecuteScalarAsync())!);
            (await PutRule(admin, promos, new { windows = new[] { window } })).EnsureSuccessStatusCode();
            var quote = await (await MobileInquiry(buyer, "50.00")).Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("0.00", quote.GetProperty("fee").GetString());
            Assert.Equal(endUtc, quote.GetProperty("expiresAtUtc").GetDateTimeOffset());
        }
        finally
        {
            await RestoreRule(admin, limits);
            await RestoreRule(admin, promos);
        }
    }

    [PostgresFact]
    public async Task Us16Us17ChangedFeesRequireConsentAndHeldAgentSaleSettlesOriginalQuoteOnce()
    {
        var agentId = Guid.NewGuid();
        var wallet = Guid.NewGuid();
        await SeedFundedWalletAsync(agentId, wallet, 100);
        await using var conn = new NpgsqlConnection(Environment.GetEnvironmentVariable("PAYLINK_TEST_DB_OWNER"));
        await conn.OpenAsync();
        using var app = CreateApp(new()
        {
            ["RabbitMq:Enabled"] = "false",
            ["Payments:EnableBackgroundWorker"] = "false",
            ["Outbox:EnablePublisherWorker"] = "false"
        }, services =>
        {
            services.RemoveAll<IBillerGatewayPort>();
            services.AddSingleton<IBillerGatewayPort>(new ConfirmingGateway());
        });
        using var agent = app.CreateClient();
        using var admin = app.CreateClient();
        agent.DefaultRequestHeaders.Authorization = Bearer(agentId, "Agent");
        admin.DefaultRequestHeaders.Authorization = Bearer(Guid.NewGuid(), "Admin");
        var fee = await ReadRule(admin, "fees.mobile");
        var commission = await ReadRule(admin, "commission");
        Task<HttpResponseMessage> Sell(JsonElement quote, string key) => CommandAsync(agent, "/api/agent/payments", new
        {
            quoteId = quote.GetProperty("quoteId"),
            authorizedTotal = quote.GetProperty("total"),
            currency = "EGP",
            buyerPhone = "01012345678"
        }, key);
        Assert.Equal(HttpStatusCode.BadRequest, (await MobileInquiry(agent, "67.000")).StatusCode);
        var first = await (await MobileInquiry(agent, "67.00")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("1.01", first.GetProperty("fee").GetString());
        Assert.Equal(HttpStatusCode.Forbidden, (await Sell(first, "unverified")).StatusCode);
        await using var seed = new NpgsqlCommand("""
            UPDATE users SET "Role"='Agent', "KycLevel"='Verified' WHERE "Id"=@id
            """, conn);
        seed.Parameters.AddWithValue("id", agentId);
        await seed.ExecuteNonQueryAsync();
        try
        {
            (await PutRule(admin, fee, new { rate = .02m, minimum = 1m })).EnsureSuccessStatusCode();
            Assert.Equal(HttpStatusCode.Conflict, (await Sell(first, "changed")).StatusCode);
            var quote = await (await MobileInquiry(agent, "67.00")).Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("1.34", quote.GetProperty("fee").GetString());
            Assert.Equal("0.54", quote.GetProperty("commission").GetString());
            var sale = await Sell(quote, "confirmed");
            Assert.Equal(HttpStatusCode.Accepted, sale.StatusCode);
            var reference = (await sale.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("reference").GetString()!;
            (await PutRule(admin, commission, new { rate = .1m })).EnsureSuccessStatusCode();
            using var scope = app.Services.CreateScope();
            var dispatch = scope.ServiceProvider.GetRequiredService<PaymentDispatchService>();
            Assert.Equal(PaymentStateKind.Completed, await dispatch.DispatchAsync(reference));
            Assert.Equal(PaymentStateKind.Completed, await dispatch.DispatchAsync(reference));
            var payment = await agent.GetFromJsonAsync<JsonElement>($"/api/payments/{reference}");
            Assert.Equal(reference, payment.GetProperty("reference").GetString());
            Assert.Equal($"EC-{reference}", payment.GetProperty("externalReference").GetString());
            Assert.Equal("1.34", payment.GetProperty("fee").GetString());
            Assert.Equal("0.54", payment.GetProperty("commission").GetString());
            await using var balance = new NpgsqlCommand("""
                SELECT sum(e."SignedAmount") FROM ledger_entries e JOIN posting_accounts a ON a."Id"=e."PostingAccountId"
                WHERE a."WalletId"=@wallet AND a."Kind"='Available'
                """, conn);
            balance.Parameters.AddWithValue("wallet", wallet);
            Assert.Equal(32.20m, (decimal)(await balance.ExecuteScalarAsync())!);
        }
        finally
        {
            await RestoreRule(admin, fee);
            await RestoreRule(admin, commission);
        }
    }
}
