using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using PayLink.Application.Payments;
using PayLink.Domain.Payments;
using PayLink.Infrastructure.Accounts;
using PayLink.Infrastructure.Persistence;
using Xunit;

namespace PayLink.Integration.Tests;

public sealed partial class PaymentRuntimeIntegrationTests
{
    private static async Task<HttpResponseMessage> CommandAsync(HttpClient client, string url, object body, string key)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body) };
        request.Headers.Add("Idempotency-Key", key);
        return await client.SendAsync(request);
    }

    [PostgresFact]
    public async Task Us31ReportsEveryViolationAndCleanCairoDate()
    {
        var user = Guid.NewGuid();
        var wallet = Guid.NewGuid();
        await SeedFundedWalletAsync(user, wallet, 100);
        using var app = CreateApp(new() { ["RabbitMq:Enabled"] = "false" });
        using var client = app.CreateClient();
        const string url = "/api/admin/reports/ledger-integrity?businessDate=2001-01-02";
        client.DefaultRequestHeaders.Authorization = Bearer(user, "Customer");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(url)).StatusCode);
        client.DefaultRequestHeaders.Authorization = Bearer(user, "Admin");
        var clean = await client.GetFromJsonAsync<JsonElement>(url);
        Assert.True(clean.GetProperty("isClean").GetBoolean());
        Assert.Equal(0m, clean.GetProperty("variance").GetDecimal());

        // Read deliberately malformed rows in this transaction only. Deferred constraints
        // remain enabled, and the fixture is rolled back without committing invalid money.
        var options = new DbContextOptionsBuilder<PayLinkDbContext>()
            .UseNpgsql(Environment.GetEnvironmentVariable("PAYLINK_TEST_DB_OWNER")).Options;
        await using var db = new PayLinkDbContext(options);
        await using var tx = await db.Database.BeginTransactionAsync();
        var journal = Guid.NewGuid();
        var held = Guid.NewGuid();
        var reference = $"bad-{wallet:N}";
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO posting_accounts ("Id","WalletId","Kind","Code","Currency")
            VALUES ({held},{wallet},'Held',{reference},'EGP');
            INSERT INTO journals ("Id","EventReference","Kind","Currency","PostedAt")
            VALUES ({journal},{reference},'Hold','EGP','2001-01-01 22:00:00+00');
            INSERT INTO ledger_entries ("JournalId","LineNo","PostingAccountId","SignedAmount")
            SELECT {journal},1,"Id",-10 FROM posting_accounts WHERE "WalletId"={wallet} AND "Kind"='Available';
            INSERT INTO ledger_entries ("JournalId","LineNo","PostingAccountId","SignedAmount")
            VALUES ({journal},2,{held},9);
            """);
        var job = new PostgresLedgerIntegrityJob(db);
        var report = await job.RunAsync(new DateOnly(2001, 1, 2), CancellationToken.None);
        Assert.Equal(4, report.Findings.Count);
        Assert.Contains(report.Findings, f => f.Issue == "JournalImbalance" && f.Reference == reference && f.Actual == -1);
        Assert.Contains(report.Findings, f => f.Issue == "NegativeBucket" && f.Reference == wallet.ToString() && f.Actual == -10);
        Assert.Contains(report.Findings, f => f.Issue == "HoldMismatch" && f.Actual == 9 && f.Expected == 0);
        Assert.Contains(report.Findings, f => f.Issue == "MissingAudit" && f.Reference == reference);
        Assert.True((await job.RunAsync(new DateOnly(2001, 1, 1), CancellationToken.None)).IsClean);
        // Balance the journal and supply the independent obligation and audit trail.
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO ledger_entries ("JournalId","LineNo","PostingAccountId","SignedAmount")
            SELECT {journal},3,"Id",10 FROM posting_accounts WHERE "WalletId"={wallet} AND "Kind"='Available';
            INSERT INTO ledger_entries ("JournalId","LineNo","PostingAccountId","SignedAmount")
            SELECT {journal},4,"Id",-9 FROM posting_accounts WHERE "Code"={$"system:test-clearing:{wallet:D}"};
            INSERT INTO audit_logs ("Id","ActorUserId","EntityType","EntityRef","AtUtc","Action","Reason")
            VALUES (gen_random_uuid(),{user},'Journal',{reference},now(),'verified','test hold');
            INSERT INTO payments ("Id","Reference","PayerId","FundingWalletId","Channel","State","Version",
                "BusinessDate","CreatedAt","Principal","Fee","Total","Commission","Currency")
            VALUES (gen_random_uuid(),{reference},{user},{wallet},'Direct','Unknown',3,
                '2001-01-02','2001-01-01 22:00:00+00',9,0,9,0,'EGP');
            """);
        var balanced = await job.RunAsync(new DateOnly(2001, 1, 2), CancellationToken.None);
        Assert.True(balanced.IsClean);
        Assert.Equal(0m, balanced.Variance);
        await tx.RollbackAsync();
    }

    [PostgresFact]
    public Task Us24DirectBillerReversal() => VerifyRefundAsync(false);

    [PostgresFact]
    public Task Us24AgentRedressAndRecovery() => VerifyRefundAsync(true, true);

    [PostgresFact]
    public Task Us24AgentReversesFullCommissionFromFloat() => VerifyRefundAsync(true);

    private static async Task VerifyRefundAsync(bool retail, bool spentCommission = false)
    {
        var payer = Guid.NewGuid();
        var wallet = Guid.NewGuid();
        var support = Guid.NewGuid();
        await SeedFundedWalletAsync(payer, wallet, retail ? 352.50m : 362.50m);
        await SeedFundedWalletAsync(support, Guid.NewGuid(), 1);
        await using var conn = new NpgsqlConnection(Environment.GetEnvironmentVariable("PAYLINK_TEST_DB_OWNER"));
        await conn.OpenAsync();
        await using var seed = new NpgsqlCommand("""
            UPDATE users SET "Role"='Support' WHERE "Id"=@support;
            UPDATE users SET "KycLevel"=CASE WHEN @retail THEN 'Verified' ELSE 'Basic' END, "Role"=CASE WHEN @retail THEN 'Agent' ELSE 'Customer' END WHERE "Id"=@payer;
            """, conn);
        seed.Parameters.AddWithValue("retail", retail);
        seed.Parameters.AddWithValue("payer", payer);
        seed.Parameters.AddWithValue("support", support);
        await seed.ExecuteNonQueryAsync();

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
        using var owner = app.CreateClient();
        using var staff = app.CreateClient();
        staff.DefaultRequestHeaders.Authorization = Bearer(support, "Support");
        owner.DefaultRequestHeaders.Authorization = Bearer(payer, retail ? "Agent" : "Customer");
        using var inquiry = await owner.PostAsJsonAsync("/api/bills/inquire", new
        {
            billerCode = "electroco",
            serviceCode = "electricity",
            accountReference = retail ? "METER-023" : "METER-024"
        });
        Assert.Equal(HttpStatusCode.OK, inquiry.StatusCode);
        var quote = await inquiry.Content.ReadFromJsonAsync<JsonElement>();
        using var payment = await CommandAsync(owner, retail ? "/api/agent/payments" : "/api/payments", new
        {
            quoteId = quote.GetProperty("quoteId").GetString(),
            authorizedTotal = "352.50",
            currency = "EGP",
            buyerPhone = retail ? "01012345678" : null
        }, "pay");
        Assert.Equal(HttpStatusCode.Accepted, payment.StatusCode);
        var reference = (await payment.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("reference").GetString()!;
        Assert.Equal(HttpStatusCode.Conflict, (await CommandAsync(owner, $"/api/payments/{reference}/refund-requests",
            new { reason = "Premature" }, "early")).StatusCode);
        using var scope = app.Services.CreateScope();
        var dispatch = scope.ServiceProvider.GetRequiredService<PaymentDispatchService>();
        Assert.Equal(PaymentStateKind.Completed, await dispatch.DispatchAsync(reference));
        await using var lookup = new NpgsqlCommand("""SELECT "Id" FROM journals WHERE "EventReference"=@ref""", conn);
        lookup.Parameters.AddWithValue("ref", $"CAP-{reference}");
        var capture = (Guid)(await lookup.ExecuteScalarAsync())!;
        if (spentCommission)
        {
            // The agent spends 75 piasters of the earned pound before the refund.
            await using var spent = new NpgsqlCommand("""
                INSERT INTO journals ("Id","EventReference","Kind","Currency","PostedAt")
                VALUES (@j,@ref,'Spend','EGP',now());
                INSERT INTO ledger_entries ("JournalId","LineNo","PostingAccountId","SignedAmount")
                SELECT @j,1,"Id",-0.75 FROM posting_accounts WHERE "WalletId"=@w AND "Kind"='Available'
                UNION ALL SELECT @j,2,"Id",0.75 FROM posting_accounts WHERE "Code"=@clear;
                """, conn);
            spent.Parameters.AddWithValue("j", Guid.NewGuid());
            spent.Parameters.AddWithValue("ref", $"SPEND-{reference}");
            spent.Parameters.AddWithValue("w", wallet);
            spent.Parameters.AddWithValue("clear", $"system:test-clearing:{wallet:D}");
            await spent.ExecuteNonQueryAsync();
        }
        var url = $"/api/payments/{reference}/refund-requests";
        var body = new { reason = "Wrong meter" };
        owner.DefaultRequestHeaders.Authorization = Bearer(support, "Customer");
        Assert.Equal(HttpStatusCode.Conflict, (await CommandAsync(owner, url, body, "other")).StatusCode);
        owner.DefaultRequestHeaders.Authorization = Bearer(payer, retail ? "Agent" : "Customer");
        using var first = await CommandAsync(owner, url, body, "first");
        var declinedId = (await first.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("disputeId").GetString();
        var declinedUrl = $"/api/support/refund-requests/{declinedId}";
        using var declined = await CommandAsync(staff, declinedUrl + "/decline", new { evidence = "No reversal" }, "decline");
        Assert.Equal("Declined", (await declined.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("status").GetString());
        var decision = new { evidence = "signed confirmation #123", fundingBasis = retail ? "PayLinkRedress" : "BillerReversal" };
        Assert.Equal(HttpStatusCode.Conflict, (await CommandAsync(staff, declinedUrl + "/approve", decision, "late")).StatusCode);

        using var requested = await CommandAsync(owner, url, body, "second");
        var id = (await requested.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("disputeId").GetString();
        var queue = await staff.GetFromJsonAsync<JsonElement[]>("/api/support/refund-requests");
        Assert.Contains(queue!, item => item.GetProperty("disputeId").GetString() == id);
        var approve = $"/api/support/refund-requests/{id}/approve";
        Assert.Equal(HttpStatusCode.Forbidden, (await CommandAsync(owner, approve, decision, "bad")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await CommandAsync(staff, approve, new { evidence = "", decision.fundingBasis }, "empty")).StatusCode);
        var responses = await Task.WhenAll(CommandAsync(staff, approve, decision, "a"),
            CommandAsync(staff, approve, decision, "b"), CommandAsync(staff, approve, decision, "a"));
        var refs = new HashSet<string>();
        foreach (var response in responses)
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var result = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("Approved", result.GetProperty("status").GetString());
            refs.Add(result.GetProperty("refundReference").GetString()!);
        }
        var refund = Assert.Single(refs);
        Assert.NotEqual(reference, refund);
        var history = await owner.GetFromJsonAsync<JsonElement[]>(url);
        Assert.Contains(history!, item => item.GetProperty("refundReference").GetString() == refund);
        Assert.Equal(HttpStatusCode.BadRequest, (await staff.PostAsJsonAsync(approve, decision)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await CommandAsync(staff, approve, new { evidence = "changed", decision.fundingBasis }, "a")).StatusCode);
        await using var check = new NpgsqlCommand("""
            SELECT a."Kind",sum(e."SignedAmount") FROM ledger_entries e
            JOIN posting_accounts a ON a."Id"=e."PostingAccountId"
            JOIN journals j ON j."Id"=e."JournalId" JOIN payments p ON p."Id"=j."PaymentId"
            WHERE j."ReversesId"=@capture AND p."State"='Completed' AND j."EventReference"=@refund
            AND EXISTS (SELECT 1 FROM audit_logs WHERE "EntityRef"=@refund)
            GROUP BY a."Kind"
            """, conn);
        check.Parameters.AddWithValue("capture", capture);
        check.Parameters.AddWithValue("refund", refund);
        var lines = new Dictionary<string, decimal>();
        await using (var reader = await check.ExecuteReaderAsync())
            while (await reader.ReadAsync()) lines.Add(reader.GetString(0), reader.GetDecimal(1));
        Assert.Equal(-350m, lines[retail ? "PayLinkRedress" : "BillerPayable"]);
        Assert.Equal(-2.50m, lines["FeeIncome"]);
        Assert.Equal(spentCommission ? 352.25m : retail ? 351.50m : 352.50m, lines["Available"]);
        Assert.Equal(0m, lines.Values.Sum());
        if (retail)
        {
            Assert.Equal(1m, lines["CommissionExpense"]);
            if (spentCommission) Assert.Equal(-0.75m, lines["AgentReceivable"]);
            else Assert.DoesNotContain("AgentReceivable", lines.Keys);
            using var receipt = await CommandAsync(owner, $"/api/agent/refund-requests/{id}/cash-return",
                new { cashReturnReference = "receipt-42" }, "cash");
            Assert.Equal(HttpStatusCode.OK, receipt.StatusCode);
        }
        if (spentCommission)
        {
            using var topup = await CommandAsync(owner, "/api/wallets/topup/card",
                new { amount = "5.00", currency = "EGP", cardToken = "tok_pg_float" }, "fund");
            Assert.Equal(HttpStatusCode.Created, topup.StatusCode);
            await using var debt = new NpgsqlCommand("""
                SELECT sum(e."SignedAmount") FROM ledger_entries e JOIN posting_accounts a ON a."Id"=e."PostingAccountId"
                WHERE a."Code"=@code
                """, conn);
            debt.Parameters.AddWithValue("code", $"system:agent-receivable:{wallet:D}");
            Assert.Equal(0m, (decimal)(await debt.ExecuteScalarAsync())!);
        }
        var balance = await owner.GetFromJsonAsync<JsonElement>("/api/wallets/me");
        Assert.Equal(spentCommission ? "356.75" : retail ? "352.50" : "362.50", balance.GetProperty("availableBalance").GetString());
    }

    private sealed class ConfirmingGateway : IBillerGatewayPort
    {
        public Task<BillerBillInquiry?> InquireAsync(string billerCode, string accountReference, CancellationToken cancellationToken = default) =>
            Task.FromResult<BillerBillInquiry?>(new BillerBillInquiry($"INV-{Guid.NewGuid():N}", "2026-12", 350.00m, "EGP"));

        public Task<BillerDispatchOutcome> PayAsync(BillerPayInstruction instruction, CancellationToken cancellationToken = default) =>
            Task.FromResult(new BillerDispatchOutcome(BillerDispatchOutcomeKind.Confirmed, $"EC-{instruction.PaymentReference}", null));

        public Task<BillerDispatchOutcome> GetStatusAsync(string billerCode, string paymentReference, CancellationToken cancellationToken = default) =>
            Task.FromResult(BillerDispatchOutcome.Unknown);
    }
}
