using PayLink.Infrastructure.Messaging;
using PayLink.Infrastructure.Persistence;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using PayLink.Application.Payments;
using PayLink.Domain.Payments;
using PayLink.Infrastructure.Accounts;
using PayLink.Infrastructure.Payments;
using Xunit;

namespace PayLink.Integration.Tests;

public sealed partial class PaymentRuntimeIntegrationTests
{
    private sealed class BatchClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static Dictionary<string, string?> BackendConfig() => new()
    {
        ["RabbitMq:Enabled"] = "false",
        ["Outbox:EnablePublisherWorker"] = "false",
        ["Payments:EnableBackgroundWorker"] = "false",
        ["Settlement:SigningKeys:netco"] = SettlementKey
    };

    [PostgresFact]
    public async Task OperatorStaffLoginAndPrivatePreferences()
    {
        using var app = CreateApp(BackendConfig());
        using var scope = app.Services.CreateScope();
        var staff = scope.ServiceProvider.GetRequiredService<StaffProvisioning>();
        using var client = app.CreateClient();
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(20));
        var email = $"{Guid.NewGuid():N}@example.org";
        var phone = $"011{Random.Shared.Next(10000000, 99999999)}";
        await Assert.ThrowsAsync<ArgumentException>(() => staff.CreateAsync("Customer", "Operator", email, phone, password));
        var id = await staff.CreateAsync("Admin", "Operator", email, phone, password);
        await Assert.ThrowsAsync<DbUpdateException>(() => staff.CreateAsync("Support", "Operator", email, phone, password));
        var login = await client.PostAsJsonAsync("/api/auth/login", new { email, password });
        login.EnsureSuccessStatusCode();
        var token = (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("accessToken").GetString();
        client.DefaultRequestHeaders.Authorization = new("Bearer", token);
        (await client.GetAsync("/api/admin/operations")).EnsureSuccessStatusCode();
        await using var conn = new NpgsqlConnection(Environment.GetEnvironmentVariable("PAYLINK_TEST_DB_OWNER"));
        await conn.OpenAsync();
        await using var audit = new NpgsqlCommand("""
            SELECT count(*) FROM audit_logs WHERE "Action"='staff_provisioned' AND "EntityRef"=@id
            """, conn);
        audit.Parameters.AddWithValue("id", id.ToString());
        Assert.Equal(1L, (long)(await audit.ExecuteScalarAsync())!);

        const string url = "/api/accounts/me/notification-preferences";
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync(url, new { emailOptIn = true })).StatusCode);
        var customer = Guid.NewGuid();
        await SeedFundedWalletAsync(customer, Guid.NewGuid(), 500);
        client.DefaultRequestHeaders.Authorization = Bearer(customer, "Customer");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/admin/operations")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/admin/reports/daily?businessDate=2032-01-05")).StatusCode);
        (await client.PutAsJsonAsync(url, new { emailOptIn = true, mandatorySms = false })).EnsureSuccessStatusCode();
        var settings = await client.GetFromJsonAsync<JsonElement>(url);
        Assert.True(settings.GetProperty("emailOptIn").GetBoolean());
        Assert.True(settings.GetProperty("mandatorySms").GetBoolean());
        var other = Guid.NewGuid();
        await SeedFundedWalletAsync(other, Guid.NewGuid(), 100);
        client.DefaultRequestHeaders.Authorization = Bearer(other, "Agent");
        Assert.False((await client.GetFromJsonAsync<JsonElement>(url)).GetProperty("emailOptIn").GetBoolean());
    }

    private static async Task<HttpResponseMessage> InternetSale(HttpClient client, string key, string account = "NET-123")
    {
        using var inquiry = await client.PostAsJsonAsync("/api/bills/inquire", new
        {
            billerCode = "netco",
            serviceCode = "internet",
            accountReference = account,
            declaredPrincipal = "200.01"
        });
        inquiry.EnsureSuccessStatusCode();
        var quote = await inquiry.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(quote.GetProperty("unverified").GetBoolean());
        Assert.Equal("4.00", quote.GetProperty("fee").GetString());
        return await CommandAsync(client, "/api/payments", new
        {
            quoteId = quote.GetProperty("quoteId"),
            authorizedTotal = "204.01",
            currency = "EGP"
        }, key);
    }

    [PostgresFact]
    public async Task NetCoCutoffOverdueSignedImportAndDailyReport()
    {
        var cutoff = new DateTimeOffset(2032, 1, 5, 16, 0, 0, TimeSpan.Zero);
        var clock = new BatchClock(cutoff.AddSeconds(-1));
        var user = Guid.NewGuid();
        await SeedFundedWalletAsync(user, Guid.NewGuid(), 1000);
        using var app = CreateApp(BackendConfig(), services =>
        {
            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(clock);
        });
        using var owner = app.CreateClient();
        owner.DefaultRequestHeaders.Authorization = Bearer(user, "Customer");
        using var admin = app.CreateClient();
        admin.DefaultRequestHeaders.Authorization = Bearer(Guid.NewGuid(), "Admin");
        async Task<string> Buy(string key)
        {
            using var sale = await InternetSale(owner, key);
            Assert.Equal(HttpStatusCode.Accepted, sale.StatusCode);
            return (await sale.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("reference").GetString()!;
        }
        async Task Run()
        {
            using var scope = app.Services.CreateScope();
            await scope.ServiceProvider.GetRequiredService<NetCoBatches>().RunAsync(default);
        }
        async Task<string?> State(string reference) =>
            (await owner.GetFromJsonAsync<JsonElement>($"/api/payments/{reference}")).GetProperty("state").GetString();

        var before = await Buy("before");
        using (var scope = app.Services.CreateScope())
            Assert.Equal(PaymentStateKind.FundsHeld, await scope.ServiceProvider.GetRequiredService<PaymentDispatchService>().DispatchAsync(before));
        await Run();
        const string export = "/api/admin/batches/netco/2032-01-05";
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync(export)).StatusCode);
        clock.Now = cutoff;
        var after = await Buy("after");
        await Task.WhenAll(Run(), Run());
        var bytes = await admin.GetByteArrayAsync(export);
        Assert.Contains(before, Encoding.UTF8.GetString(bytes));
        Assert.DoesNotContain(after, Encoding.UTF8.GetString(bytes));
        Assert.Equal("SentToBiller", await State(before));
        Assert.Equal("FundsHeld", await State(after));
        Assert.Equal(HttpStatusCode.Forbidden, (await owner.GetAsync(export)).StatusCode);
        var first = await owner.GetAsync("/api/payments?pageSize=1");
        var cursor = first.Headers.GetValues("X-Next-Cursor").Single();
        Assert.Equal(after, (await first.Content.ReadFromJsonAsync<JsonElement>())[0].GetProperty("reference").GetString());
        var next = await owner.GetFromJsonAsync<JsonElement>($"/api/payments?pageSize=1&cursor={cursor}");
        Assert.Equal(before, next[0].GetProperty("reference").GetString());

        clock.Now = cutoff.AddHours(16);
        await Run();
        Assert.Equal("Unknown", await State(before));
        Assert.Equal(bytes, await admin.GetByteArrayAsync(export));
        var status = await admin.GetFromJsonAsync<JsonElement>("/api/admin/operations");
        Assert.True(status.GetProperty("degraded").GetBoolean());
        Assert.True(status.GetProperty("backlog").GetProperty("overdueBatches").GetInt32() >= 1);
        async Task<HttpResponseMessage> Import(string reference)
        {
            var fileId = "NET-" + reference;
            var csv = $"paymentRef,externalRef,principal,currency,outcome\n{reference},EX-{reference},200.01,EGP,paid\n";
            var sha = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(csv)));
            var text = $"paylink-settlement-v1\nnetco\n{Convert.ToBase64String(Encoding.UTF8.GetBytes(fileId))}\nMQ==\n2032-01-05\n2032-01-04T16:00:00.0000000Z\n2032-01-05T16:00:00.0000000Z\n1\n1\n200.01\n{sha}";
            using var req = new HttpRequestMessage(HttpMethod.Post, "/api/admin/reconciliation/netco")
            {
                Content = JsonContent.Create(new
                {
                    fileId,
                    schemaVersion = "1",
                    businessDate = "2032-01-05",
                    coveredFrom = cutoff.AddDays(-1),
                    coveredUntil = cutoff,
                    isComplete = true,
                    rowCount = 1,
                    principalControlTotal = 200.01m,
                    sha256Digest = sha,
                    csvContent = csv
                })
            };
            req.Headers.Add("X-PayLink-Settlement-Signature", Convert.ToHexString(HMACSHA256.HashData(
                Encoding.UTF8.GetBytes(SettlementKey), Encoding.UTF8.GetBytes(text))));
            return await admin.SendAsync(req);
        }
        Assert.Equal(HttpStatusCode.BadRequest, (await Import(after)).StatusCode);
        (await Import(before)).EnsureSuccessStatusCode();
        (await Import(before)).EnsureSuccessStatusCode();
        Assert.Equal("Completed", await State(before));
        Assert.Equal("FundsHeld", await State(after));
        clock.Now = cutoff.AddDays(1);
        await Run();
        var second = await admin.GetStringAsync("/api/admin/batches/netco/2032-01-06");
        Assert.Contains(after, second);
        Assert.DoesNotContain(before, second);
        async Task<JsonElement> Report(string day) =>
            (await admin.GetFromJsonAsync<JsonElement>("/api/admin/reports/daily?businessDate=" + day))
            .GetProperty("billers").EnumerateArray().Single(x => x.GetProperty("billerCode").GetString() == "netco");
        Assert.Equal(408.02m, (await Report("2032-01-05")).GetProperty("pendingTotal").GetDecimal());
        var report = await Report("2032-01-06");
        Assert.Equal(1, report.GetProperty("completedCount").GetInt32());
        Assert.Equal(200.01m, report.GetProperty("completedPrincipal").GetDecimal());
        Assert.Equal(4m, report.GetProperty("netFeeIncome").GetDecimal());
        Assert.Equal(204.01m, report.GetProperty("pendingTotal").GetDecimal());
    }

    [PostgresFact]
    public async Task VelocityRejectionIncludesRetryAfterOnReplay()
    {
        using var app = CreateApp(BackendConfig());
        var user = Guid.NewGuid();
        await SeedFundedWalletAsync(user, Guid.NewGuid(), 1);
        using var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = Bearer(user, "Customer");
        for (var i = 0; i < 5; i++)
            Assert.Equal(HttpStatusCode.UnprocessableEntity, (await InternetSale(client, $"attempt-{i}")).StatusCode);
        var inquiry = await client.PostAsJsonAsync("/api/bills/inquire", new
        {
            billerCode = "netco",
            serviceCode = "internet",
            accountReference = "ACC-1",
            declaredPrincipal = "200.00"
        });
        var body = new
        {
            quoteId = (await inquiry.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("quoteId"),
            authorizedTotal = "202.00",
            currency = "EGP"
        };
        for (var i = 0; i < 2; i++)
        {
            var result = await CommandAsync(client, "/api/payments", body, "repeat");
            Assert.Equal(HttpStatusCode.TooManyRequests, result.StatusCode);
            Assert.Equal(TimeSpan.FromMinutes(10), result.Headers.RetryAfter!.Delta);
        }
    }
    [PostgresFact]
    public async Task BrokerOutageDegradesDeliveryButNotLiveness()
    {
        using var app = CreateApp(BackendConfig());
        using var scope = app.Services.CreateScope();
        var options = new RabbitMqOptions { Enabled = true, Host = "127.0.0.1", Port = 1 };
        await using var connections = new RabbitMqConnectionProvider(options);
        var reader = new OperationsReader(scope.ServiceProvider.GetRequiredService<PayLinkDbContext>(),
            connections, options, TimeProvider.System);
        var status = await reader.ReadAsync(default);
        Assert.True(status.Degraded);
        Assert.Equal("Unavailable", status.Broker);
        Assert.Null(status.Queued);
        using var client = app.CreateClient();
        (await client.GetAsync("/health/live")).EnsureSuccessStatusCode();
    }

    [PostgresFact]
    public async Task DailyCloseSeparatesCaptureFromLaterCommissionReversalAndCountsOneRelease()
    {
        var clock = new BatchClock(DateTimeOffset.Parse("2033-03-01T12:00:00Z"));
        var agent = Guid.NewGuid();
        var support = Guid.NewGuid();
        await SeedFundedWalletAsync(agent, Guid.NewGuid(), 1000);
        await SeedFundedWalletAsync(support, Guid.NewGuid(), 1);
        await using var conn = new NpgsqlConnection(Environment.GetEnvironmentVariable("PAYLINK_TEST_DB_OWNER"));
        await conn.OpenAsync();
        await using var seed = new NpgsqlCommand("""
            UPDATE users SET "Role"='Agent', "KycLevel"='Verified' WHERE "Id"=@agent;
            UPDATE users SET "Role"='Support' WHERE "Id"=@support;
            """, conn);
        seed.Parameters.AddWithValue("agent", agent);
        seed.Parameters.AddWithValue("support", support);
        await seed.ExecuteNonQueryAsync();
        using var app = CreateApp(BackendConfig(), services =>
        {
            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(clock);
            services.RemoveAll<IBillerGatewayPort>();
            services.AddSingleton<IBillerGatewayPort>(new ConfirmingGateway());
        });
        using var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = Bearer(agent, "Agent");
        async Task<string> Pay(string key)
        {
            var inquiry = await client.PostAsJsonAsync("/api/bills/inquire", new
            {
                billerCode = "electroco",
                serviceCode = "electricity",
                accountReference = key
            });
            var quote = await inquiry.Content.ReadFromJsonAsync<JsonElement>();
            var sale = await CommandAsync(client, "/api/agent/payments", new
            {
                quoteId = quote.GetProperty("quoteId"),
                authorizedTotal = "352.50",
                currency = "EGP",
                buyerPhone = "01012345678"
            }, key);
            sale.EnsureSuccessStatusCode();
            return (await sale.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("reference").GetString()!;
        }
        var paid = await Pay("daily-1");
        var refused = await Pay("daily-2");
        using var scope = app.Services.CreateScope();
        var services = scope.ServiceProvider;
        await services.GetRequiredService<PaymentDispatchService>().DispatchAsync(paid);
        using var other = app.Services.CreateScope();
        var sp = other.ServiceProvider;
        var declining = new PaymentDispatchService(sp.GetRequiredService<IPaymentDispatchStore>(),
            new StubRefusingGateway(), clock, sp.GetRequiredService<IQuoteStore>());
        await declining.DispatchAsync(refused);
        var failed = await client.GetFromJsonAsync<JsonElement>($"/api/payments/{refused}");
        Assert.Equal("Refunded", failed.GetProperty("state").GetString());
        Assert.Contains("released", failed.GetProperty("failureReason").GetString());
        clock.Now = clock.Now.AddDays(1);
        var request = await CommandAsync(client, $"/api/payments/{paid}/refund-requests", new { reason = "Wrong account" }, "request");
        var id = (await request.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("disputeId").GetString();
        client.DefaultRequestHeaders.Authorization = Bearer(support, "Support");
        var decision = await CommandAsync(client, $"/api/support/refund-requests/{id}/approve",
            new { evidence = "Verified reversal", fundingBasis = "BillerReversal" }, "approve");
        decision.EnsureSuccessStatusCode();
        var finance = services.GetRequiredService<DailyFinance>();
        var first = (await finance.ReadAsync(new DateOnly(2033, 3, 1), default)).Single(b => b.BillerCode == "electroco");
        Assert.Equal(1, first.CompletedCount);
        Assert.Equal(1, first.FailedCount);
        Assert.Equal(2.50m, first.GrossFees);
        Assert.Equal(1m, first.Commissions);
        Assert.Equal(1.50m, first.NetFeeIncome);
        Assert.Equal(0, first.RefundCount);
        var next = (await finance.ReadAsync(new DateOnly(2033, 3, 2), default)).Single(b => b.BillerCode == "electroco");
        Assert.Equal(1, next.RefundCount);
        Assert.Equal(352.50m, next.Refunds);
        Assert.Equal(-1.50m, next.NetFeeIncome);
    }
}
