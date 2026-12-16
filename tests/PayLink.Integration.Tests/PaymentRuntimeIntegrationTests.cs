using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.Tokens;
using Npgsql;
using PayLink.Api.Controllers;
using PayLink.Api.Payments;
using PayLink.Application.Payments;
using PayLink.Application.Reconciliation;
using PayLink.MockBillerHost;
using Xunit;

namespace PayLink.Integration.Tests;

public sealed class PaymentRuntimeIntegrationTests
{
    private const string Issuer = "paylink-payment-runtime-tests";
    private const string Audience = "paylink-test-api";
    private const string Key = "integration-test-only-paylink-payment-runtime-signing-key";

    [Fact]
    public async Task PaymentAndReconciliationEndpointsEnforceRolesAndInputGuardsBeforeDatabaseAccess()
    {
        using var app = CreateApp(new Dictionary<string, string?>
        {
            ["Payments:EnableBackgroundWorker"] = "false",
            ["Outbox:EnablePublisherWorker"] = "false",
            ["RabbitMq:Enabled"] = "false"
        });
        using var client = app.CreateClient();

        // Anonymous rejected
        using var anonInquire = await client.PostAsJsonAsync("/api/bills/inquire", new { billerCode = "electroco", serviceCode = "electricity", accountReference = "METER-001" });
        Assert.Equal(HttpStatusCode.Unauthorized, anonInquire.StatusCode);

        // Staff cannot inquire or pay
        client.DefaultRequestHeaders.Authorization = Bearer(Guid.NewGuid(), "Support");
        using var supportInquire = await client.PostAsJsonAsync("/api/bills/inquire", new { billerCode = "electroco", serviceCode = "electricity", accountReference = "METER-001" });
        Assert.Equal(HttpStatusCode.Forbidden, supportInquire.StatusCode);

        // Customer cannot hit agent payment or admin reconciliation or support discrepancies
        client.DefaultRequestHeaders.Authorization = Bearer(Guid.NewGuid(), "Customer");
        using var custAgentPay = await client.PostAsJsonAsync("/api/agent/payments", new { quoteId = "Q-1", authorizedTotal = "10.00", currency = "EGP", buyerPhone = "01012345678" });
        Assert.Equal(HttpStatusCode.Forbidden, custAgentPay.StatusCode);

        using var custRecon = await client.PostAsJsonAsync("/api/admin/reconciliation/electroco", new { });
        Assert.Equal(HttpStatusCode.Forbidden, custRecon.StatusCode);

        using var custDiscrepancies = await client.GetAsync("/api/support/discrepancies");
        Assert.Equal(HttpStatusCode.Forbidden, custDiscrepancies.StatusCode);

        // Missing Idempotency-Key returns 400
        using var missingKey = await client.PostAsJsonAsync("/api/payments", new { quoteId = "Q-1", authorizedTotal = "352.50", currency = "EGP" });
        Assert.Equal(HttpStatusCode.BadRequest, missingKey.StatusCode);

        // Over-precise EGP input returns 400
        using var overPreciseReq = new HttpRequestMessage(HttpMethod.Post, "/api/payments")
        {
            Content = JsonContent.Create(new { quoteId = "Q-1", authorizedTotal = "352.501", currency = "EGP" })
        };
        overPreciseReq.Headers.Add("Idempotency-Key", "k-overprecise");
        using var overPrecise = await client.SendAsync(overPreciseReq);
        Assert.Equal(HttpStatusCode.BadRequest, overPrecise.StatusCode);

        // Agent missing BuyerPhone returns 400
        client.DefaultRequestHeaders.Authorization = Bearer(Guid.NewGuid(), "Agent");
        using var agentMissingPhoneReq = new HttpRequestMessage(HttpMethod.Post, "/api/agent/payments")
        {
            Content = JsonContent.Create(new { quoteId = "Q-1", authorizedTotal = "352.50", currency = "EGP" })
        };
        agentMissingPhoneReq.Headers.Add("Idempotency-Key", "k-agent-phone");
        using var agentMissingPhone = await client.SendAsync(agentMissingPhoneReq);
        Assert.Equal(HttpStatusCode.BadRequest, agentMissingPhone.StatusCode);
    }

    [PostgresFact]
    public async Task Hc01FullStackPaymentInquiryHoldCaptureAndReplayAgainstPostgresAndElectroCo()
    {
        var mockBuilder = WebApplication.CreateBuilder();
        mockBuilder.WebHost.UseUrls("http://127.0.0.1:0");
        mockBuilder.Configuration["BILLER_MODE"] = "ElectroCo";
        await using var mockApp = mockBuilder.Build();
        MockBillerRoutes.Map(mockApp);
        await mockApp.StartAsync();
        var mockUrl = mockApp.Urls.Single();

        var userId = Guid.NewGuid();
        var walletId = Guid.NewGuid();
        await SeedFundedWalletAsync(userId, walletId, 1000.00m);

        using var app = CreateApp(new Dictionary<string, string?>
        {
            ["Payments:EnableBackgroundWorker"] = "false",
            ["Outbox:EnablePublisherWorker"] = "false",
            ["RabbitMq:Enabled"] = "false",
            ["Billers:ElectroCo:BaseUrl"] = mockUrl,
            ["Billers:ElectroCo:Version"] = "1"
        });
        using var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = Bearer(userId, "Customer");

        // 1. Inquire ElectroCo bill
        using var inquireResponse = await client.PostAsJsonAsync("/api/bills/inquire", new
        {
            billerCode = "electroco",
            serviceCode = "electricity",
            accountReference = "METER-001"
        });
        Assert.Equal(HttpStatusCode.OK, inquireResponse.StatusCode);
        var quote = await inquireResponse.Content.ReadFromJsonAsync<JsonElement>();
        var quoteId = quote.GetProperty("quoteId").GetString()!;
        Assert.Equal("350.00", quote.GetProperty("principal").GetString());
        Assert.Equal("2.50", quote.GetProperty("fee").GetString());
        Assert.Equal("352.50", quote.GetProperty("total").GetString());

        // 2. Authorize payment -> 202 Accepted with hold committed
        var idempotencyKey = $"hc01-{Guid.NewGuid():N}";
        using var authReq = new HttpRequestMessage(HttpMethod.Post, "/api/payments")
        {
            Content = JsonContent.Create(new { quoteId, authorizedTotal = "352.50", currency = "EGP" })
        };
        authReq.Headers.Add("Idempotency-Key", idempotencyKey);
        using var authResponse = await client.SendAsync(authReq);
        Assert.Equal(HttpStatusCode.Accepted, authResponse.StatusCode);
        var authBody = await authResponse.Content.ReadAsStringAsync();
        var authJson = JsonSerializer.Deserialize<JsonElement>(authBody);
        var paymentRef = authJson.GetProperty("reference").GetString()!;
        Assert.Equal("FundsHeld", authJson.GetProperty("state").GetString());

        // Verify wallet hold before dispatch
        var walletBeforeDispatch = await client.GetFromJsonAsync<JsonElement>("/api/wallets/me");
        Assert.Equal("647.50", walletBeforeDispatch.GetProperty("availableBalance").GetString());
        Assert.Equal("352.50", walletBeforeDispatch.GetProperty("heldBalance").GetString());

        // 3. Run durable dispatch cycle -> Completed & captured
        var worker = app.Services.GetRequiredService<PaymentDispatchWorker>();
        await worker.RunCycleAsync(CancellationToken.None);

        var paymentAfter = await client.GetFromJsonAsync<JsonElement>($"/api/payments/{paymentRef}");
        Assert.Equal("Completed", paymentAfter.GetProperty("state").GetString());

        var walletAfterDispatch = await client.GetFromJsonAsync<JsonElement>("/api/wallets/me");
        Assert.Equal("647.50", walletAfterDispatch.GetProperty("availableBalance").GetString());
        Assert.Equal("0.00", walletAfterDispatch.GetProperty("heldBalance").GetString());

        // 4. HC-01 replay with same key & normalized "352.5" -> returns ORIGINAL 202 response
        using var replayReq = new HttpRequestMessage(HttpMethod.Post, "/api/payments")
        {
            Content = JsonContent.Create(new { quoteId, authorizedTotal = "352.5", currency = "EGP" })
        };
        replayReq.Headers.Add("Idempotency-Key", idempotencyKey);
        using var replayResponse = await client.SendAsync(replayReq);
        Assert.Equal(HttpStatusCode.Accepted, replayResponse.StatusCode);
        Assert.Equal(authBody, await replayResponse.Content.ReadAsStringAsync());

        // 5. Same key with changed intent -> 409 Conflict
        using var conflictReq = new HttpRequestMessage(HttpMethod.Post, "/api/payments")
        {
            Content = JsonContent.Create(new { quoteId, authorizedTotal = "355.00", currency = "EGP" })
        };
        conflictReq.Headers.Add("Idempotency-Key", idempotencyKey);
        using var conflictResponse = await client.SendAsync(conflictReq);
        Assert.Equal(HttpStatusCode.Conflict, conflictResponse.StatusCode);
    }

    [PostgresFact]
    public async Task Hc03AndHc07RefusalReleasesHoldAndConflictingSettlementOpensDiscrepancyWithoutSecondDebit()
    {
        var userId = Guid.NewGuid();
        var walletId = Guid.NewGuid();
        await SeedFundedWalletAsync(userId, walletId, 1000.00m);

        var refusingGateway = new StubRefusingGateway();
        using var app = CreateApp(
            new Dictionary<string, string?>
            {
                ["Payments:EnableBackgroundWorker"] = "false",
                ["Outbox:EnablePublisherWorker"] = "false",
                ["RabbitMq:Enabled"] = "false"
            },
            services =>
            {
                services.RemoveAll<IBillerGatewayPort>();
                services.AddSingleton<IBillerGatewayPort>(refusingGateway);
            });
        using var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = Bearer(userId, "Customer");

        // 1. Inquire & authorize
        using var inquire = await client.PostAsJsonAsync("/api/bills/inquire", new
        {
            billerCode = "electroco",
            serviceCode = "electricity",
            accountReference = "METER-001"
        });
        Assert.Equal(HttpStatusCode.OK, inquire.StatusCode);
        var quoteId = (await inquire.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("quoteId").GetString()!;

        using var payReq = new HttpRequestMessage(HttpMethod.Post, "/api/payments")
        {
            Content = JsonContent.Create(new { quoteId, authorizedTotal = "352.50", currency = "EGP" })
        };
        payReq.Headers.Add("Idempotency-Key", $"hc03-{Guid.NewGuid():N}");
        using var payResp = await client.SendAsync(payReq);
        Assert.Equal(HttpStatusCode.Accepted, payResp.StatusCode);
        var paymentRef = (await payResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("reference").GetString()!;

        // 2. Dispatch refusal -> Failed -> Refunded, full hold returned
        var worker = app.Services.GetRequiredService<PaymentDispatchWorker>();
        await worker.RunCycleAsync(CancellationToken.None);

        var walletAfterRefusal = await client.GetFromJsonAsync<JsonElement>("/api/wallets/me");
        Assert.Equal("1000.00", walletAfterRefusal.GetProperty("availableBalance").GetString());
        Assert.Equal("0.00", walletAfterRefusal.GetProperty("heldBalance").GetString());

        var paymentAfterRefusal = await client.GetFromJsonAsync<JsonElement>($"/api/payments/{paymentRef}");
        Assert.Equal("Refunded", paymentAfterRefusal.GetProperty("state").GetString());

        // 3. HC-07: Admin submits settlement CSV claiming the refunded payment was 'paid'
        var csv = $"paymentRef,externalRef,principal,currency,outcome\n{paymentRef},EC-{paymentRef},350.00,EGP,paid\n";
        var sha = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(csv)));
        var fileId = $"file-hc07-{Guid.NewGuid():N}";

        client.DefaultRequestHeaders.Authorization = Bearer(Guid.NewGuid(), "Admin");
        using var reconResp = await client.PostAsJsonAsync("/api/admin/reconciliation/electroco", new
        {
            fileId,
            schemaVersion = "1",
            businessDate = DateOnly.FromDateTime(DateTime.UtcNow),
            coveredFrom = DateTimeOffset.UtcNow.AddHours(-1),
            coveredUntil = DateTimeOffset.UtcNow.AddHours(1),
            isComplete = true,
            rowCount = 1,
            principalControlTotal = 350.00m,
            sha256Digest = sha,
            csvContent = csv,
            sourceAuthenticated = true
        });
        Assert.Equal(HttpStatusCode.OK, reconResp.StatusCode);
        var summary = await reconResp.Content.ReadFromJsonAsync<SettlementRunSummary>();
        Assert.NotNull(summary);
        Assert.Equal(1, summary.DiscrepancyCount);
        Assert.Equal(0, summary.AppliedCount);

        // Wallet still 1000.00 and state still Refunded (terminal state never overwritten!)
        client.DefaultRequestHeaders.Authorization = Bearer(userId, "Customer");
        var walletAfterHc07 = await client.GetFromJsonAsync<JsonElement>("/api/wallets/me");
        Assert.Equal("1000.00", walletAfterHc07.GetProperty("availableBalance").GetString());
        var paymentAfterHc07 = await client.GetFromJsonAsync<JsonElement>($"/api/payments/{paymentRef}");
        Assert.Equal("Refunded", paymentAfterHc07.GetProperty("state").GetString());

        // Support sees timeline & resolves discrepancy without mutating money
        var supportId = Guid.NewGuid();
        client.DefaultRequestHeaders.Authorization = Bearer(supportId, "Support");
        var timeline = await client.GetFromJsonAsync<JsonElement>($"/api/support/payments/{paymentRef}/timeline");
        Assert.Equal("Refunded", timeline.GetProperty("state").GetString());
        var conflictKey = $"electroco:{paymentRef}:terminal-outcome";
        using var resolveResp = await client.PostAsJsonAsync(
            $"/api/support/discrepancies/{Uri.EscapeDataString(conflictKey)}/resolution",
            new
            {
                disposition = DiscrepancyResolutionDisposition.ConfirmedExternalMismatch,
                reason = "Confirmed biller file conflict; payment remains refunded."
            });
        Assert.Equal(HttpStatusCode.OK, resolveResp.StatusCode);
    }

    private static async Task SeedFundedWalletAsync(Guid userId, Guid walletId, decimal amount)
    {
        await using var conn = new NpgsqlConnection(Environment.GetEnvironmentVariable("PAYLINK_TEST_DB_OWNER"));
        await conn.OpenAsync();

        var availableAccId = Guid.NewGuid();
        var clearingAccId = Guid.NewGuid();
        var journalId = Guid.NewGuid();
        var phone = $"+2010{Random.Shared.Next(10_000_000, 99_999_999)}";
        var email = $"pay-{userId:N}@example.com";

        await using var cmd = new NpgsqlCommand("""
            INSERT INTO users ("Id", "Name", "NormalizedPhone", "NormalizedEmail", "PasswordHash", "Role", "KycLevel", "Status", "CreatedAt")
            VALUES (@u, 'Pay User', @phone, @email, 'hash', 'Customer', 'Basic', 'Active', now());
            INSERT INTO wallets ("Id", "OwnerId", "Currency", "CreatedAt")
            VALUES (@w, @u, 'EGP', now());
            INSERT INTO posting_accounts ("Id", "WalletId", "Kind", "Code", "Currency")
            VALUES
                (@avail, @w, 'Available', @availCode, 'EGP'),
                (@clear, NULL, 'FundingClearing', @clearCode, 'EGP');
            INSERT INTO journals ("Id", "EventReference", "Kind", "PaymentId", "ReversesId", "Currency", "PostedAt")
            VALUES (@j, @jref, 'Funding', NULL, NULL, 'EGP', now());
            INSERT INTO ledger_entries ("JournalId", "LineNo", "PostingAccountId", "SignedAmount")
            VALUES
                (@j, 1, @clear, -@amt),
                (@j, 2, @avail, @amt);
            """, conn);

        cmd.Parameters.AddWithValue("u", userId);
        cmd.Parameters.AddWithValue("phone", phone);
        cmd.Parameters.AddWithValue("email", email);
        cmd.Parameters.AddWithValue("w", walletId);
        cmd.Parameters.AddWithValue("avail", availableAccId);
        cmd.Parameters.AddWithValue("availCode", $"wallet:{walletId:D}:available");
        cmd.Parameters.AddWithValue("clear", clearingAccId);
        cmd.Parameters.AddWithValue("clearCode", $"system:test-clearing:{walletId:D}");
        cmd.Parameters.AddWithValue("j", journalId);
        cmd.Parameters.AddWithValue("jref", $"FUND-{walletId:N}");
        cmd.Parameters.AddWithValue("amt", amount);
        await cmd.ExecuteNonQueryAsync();
    }

    private static WebApplicationFactory<PaymentsController> CreateApp(
        Dictionary<string, string?> extraConfig,
        Action<IServiceCollection>? configureServices = null) =>
        new WebApplicationFactory<PaymentsController>().WithWebHostBuilder(host =>
        {
            host.ConfigureAppConfiguration((_, configuration) =>
            {
                var settings = new Dictionary<string, string?>
                {
                    ["Authentication:Issuer"] = Issuer,
                    ["Authentication:Audience"] = Audience,
                    ["Authentication:SigningKey"] = Key,
                    ["Database:Host"] = "127.0.0.1",
                    ["Database:Port"] = Environment.GetEnvironmentVariable("PAYLINK_TEST_DB_PORT") ?? "5432",
                    ["Database:Password"] = Environment.GetEnvironmentVariable("PAYLINK_TEST_DB_API_PASSWORD") ?? "unused"
                };
                foreach (var pair in extraConfig)
                {
                    settings[pair.Key] = pair.Value;
                }

                configuration.AddInMemoryCollection(settings);
            });
            if (configureServices is not null)
            {
                host.ConfigureServices(configureServices);
            }
        });

    private static AuthenticationHeaderValue Bearer(Guid userId, string role)
    {
        var credentials = new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(Key)), SecurityAlgorithms.HmacSha256);
        var token = new JwtSecurityToken(
            Issuer,
            Audience,
            [new Claim("sub", userId.ToString("D")), new Claim("role", role)],
            expires: DateTime.UtcNow.AddMinutes(5),
            signingCredentials: credentials);
        return new AuthenticationHeaderValue("Bearer", new JwtSecurityTokenHandler().WriteToken(token));
    }

    private sealed class StubRefusingGateway : IBillerGatewayPort
    {
        public Task<BillerBillInquiry?> InquireAsync(string billerCode, string accountReference, CancellationToken cancellationToken = default) =>
            Task.FromResult<BillerBillInquiry?>(new BillerBillInquiry($"INV-{accountReference}", "2026-12", 350.00m, "EGP"));

        public Task<BillerDispatchOutcome> PayAsync(BillerPayInstruction instruction, CancellationToken cancellationToken = default) =>
            Task.FromResult(new BillerDispatchOutcome(BillerDispatchOutcomeKind.Refused, $"EC-{instruction.PaymentReference}", "account_refused"));

        public Task<BillerDispatchOutcome> GetStatusAsync(string billerCode, string paymentReference, CancellationToken cancellationToken = default) =>
            Task.FromResult(BillerDispatchOutcome.Unknown);
    }

    private sealed class PostgresFactAttribute : FactAttribute
    {
        public PostgresFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("PAYLINK_TEST_DB_OWNER")))
            {
                Skip = "Provide a disposable migrated PostgreSQL database via PAYLINK_TEST_DB_OWNER.";
            }
        }
    }
}
