using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using PayLink.Application.Accounts;
using PayLink.Domain.Accounts;
using PayLink.Infrastructure.Accounts;
using PayLink.Infrastructure.Payments;
using PayLink.Infrastructure.Persistence;
using Xunit;

namespace PayLink.Integration.Tests;

public sealed partial class PaymentRuntimeIntegrationTests
{
    [PostgresFact]
    public async Task Us23AuditorCanFilterAndPageMaskedPrivilegedAndFinancialEvidence()
    {
        var actor = Guid.NewGuid();
        var subject = Guid.NewGuid();
        await SeedFundedWalletAsync(actor, Guid.NewGuid(), 10);
        await SeedFundedWalletAsync(subject, Guid.NewGuid(), 10);
        using var app = CreateApp(new() { ["RabbitMq:Enabled"] = "false" });
        using var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = Bearer(actor, "Admin");
        var code = $"audit-{Guid.NewGuid():N}";
        using var create = await client.PostAsJsonAsync("/api/admin/billers",
            new { code, name = "Private catalog name", adapter = "ElectroCo", active = true });
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        using var edit = new HttpRequestMessage(HttpMethod.Put, $"/api/admin/billers/{code}")
        {
            Content = JsonContent.Create(new { code, name = "Private catalog name", adapter = "ElectroCo", active = false })
        };
        edit.Headers.Add("If-Match", "\"1\"");
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(edit)).StatusCode);

        client.DefaultRequestHeaders.Authorization = Bearer(actor, "Support");
        const string secret = "password=DoNotLog! token=abc 01012345678";
        using var block = await client.PostAsJsonAsync($"/api/support/accounts/{subject}/block", new { reason = secret });
        Assert.Equal(HttpStatusCode.OK, block.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/audit/events")).StatusCode);

        client.DefaultRequestHeaders.Authorization = Bearer(actor, "Customer");
        using var credit = await CommandAsync(client, "/api/wallets/topup/card",
            new { amount = "15.00", currency = "EGP", cardToken = "tok_private" }, $"audit-{actor:N}");
        Assert.Equal(HttpStatusCode.Created, credit.StatusCode);

        client.DefaultRequestHeaders.Authorization = Bearer(Guid.NewGuid(), "Auditor");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync($"/api/support/accounts/{subject}/unblock",
            new { reason = "Not authorized" })).StatusCode);
        var url = $"/api/audit/events?entityType=Biller&entityRef={code}&limit=1";
        using var page = await client.GetAsync(url);
        var update = Assert.Single((await page.Content.ReadFromJsonAsync<AuditEventView[]>())!);
        Assert.Equal(actor, update.ActorUserId);
        Assert.Equal("catalog_update", update.Action);
        Assert.Equal(TimeSpan.Zero, update.AtUtc.Offset);
        Assert.True(JsonDocument.Parse(update.MaskedBefore!).RootElement.GetProperty("active").GetBoolean());
        Assert.False(JsonDocument.Parse(update.MaskedAfter!).RootElement.GetProperty("active").GetBoolean());
        Assert.DoesNotContain("Private catalog", update.MaskedAfter);
        var cursor = Assert.Single(page.Headers.GetValues("X-Next-Cursor"));
        var prior = Assert.Single((await client.GetFromJsonAsync<AuditEventView[]>(url + "&cursor=" + cursor))!);
        Assert.Equal("catalog_create", prior.Action);
        Assert.NotEqual(update.Id, prior.Id);
        Assert.Empty((await client.GetFromJsonAsync<AuditEventView[]>(url + "&toUtc=2000-01-01T00:00:00Z"))!);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync(url + "&cursor=invalid")).StatusCode);
        var restriction = Assert.Single((await client.GetFromJsonAsync<AuditEventView[]>(
            $"/api/audit/events?entityType=UserAccount&entityRef={subject}"))!);
        Assert.Equal(actor, restriction.ActorUserId);
        Assert.Equal("account_blocked", restriction.Action);
        Assert.DoesNotContain("DoNotLog", JsonSerializer.Serialize(restriction));
        Assert.False(string.IsNullOrWhiteSpace(restriction.Reason));
        Assert.False(string.IsNullOrWhiteSpace(restriction.CorrelationId));

        var events = await client.GetFromJsonAsync<AuditEventView[]>("/api/audit/events?entityType=TopUp");
        var funding = Assert.Single(events!, e => e.ActorUserId == actor);
        Assert.DoesNotContain("tok_private", JsonSerializer.Serialize(funding));
        var journalId = JsonDocument.Parse(funding.MaskedAfter!).RootElement.GetProperty("journalId").GetGuid();
        await using var db = await app.Services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync();
        await using var check = new NpgsqlCommand("""
            SELECT count(*) FROM journals j JOIN audit_logs a ON a."EntityRef"=j."EventReference"
            WHERE j."Id"=@journal AND a."Id"=@audit AND a."PostingTransaction" IS NOT NULL
            """, db);
        check.Parameters.AddWithValue("journal", journalId);
        check.Parameters.AddWithValue("audit", funding.Id);
        Assert.Equal(1L, await check.ExecuteScalarAsync());
        foreach (var sql in new[] { """UPDATE audit_logs SET "Reason"='changed' WHERE "Id"=@audit""",
            """DELETE FROM audit_logs WHERE "Id"=@audit""", "TRUNCATE audit_logs" })
        {
            await using var tx = await db.BeginTransactionAsync();
            await using var mutation = new NpgsqlCommand(sql, db, tx);
            mutation.Parameters.AddWithValue("audit", funding.Id);
            var ex = await Assert.ThrowsAsync<PostgresException>(() => mutation.ExecuteNonQueryAsync());
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, ex.SqlState);
            await tx.RollbackAsync();
        }
    }

    [PostgresFact]
    public async Task Us23DatabaseAuditFailureRollsBackJournalAndSupportMutation()
    {
        var actor = Guid.NewGuid();
        var wallet = Guid.NewGuid();
        await SeedFundedWalletAsync(actor, wallet, 10);
        using var app = CreateApp(new() { ["RabbitMq:Enabled"] = "false" });
        await using var owner = new NpgsqlConnection(Environment.GetEnvironmentVariable("PAYLINK_TEST_DB_OWNER"));
        await owner.OpenAsync();
        // Fail only this actor's evidence in the disposable database after the business writes are staged.
        var constraint = $"audit_test_{actor:N}";
        await using var reject = new NpgsqlCommand($"""
            ALTER TABLE audit_logs ADD CONSTRAINT {constraint} CHECK ("ActorUserId" <> '{actor:D}') NOT VALID
            """, owner);
        await reject.ExecuteNonQueryAsync();
        try
        {
            using (var scope = app.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<PayLinkDbContext>();
                var store = new PostgresAccountRestrictionStore(db, TimeProvider.System);
                var error = await Assert.ThrowsAsync<DbUpdateException>(() =>
                    store.BlockAsync(actor, actor, "Fraud review", null, "audit-failure"));
                Assert.Equal(constraint, Assert.IsType<PostgresException>(error.InnerException).ConstraintName);
            }
            using (var scope = app.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<PayLinkDbContext>();
                var journal = new LedgerJournal(Guid.NewGuid(), $"US23-{actor:N}", "Funding", "EGP", DateTimeOffset.UtcNow,
                    [new($"audit:{actor:N}", PostingAccountKind.SystemClearing, null, -1m),
                     new($"wallet:{wallet:D}:available", PostingAccountKind.Available, wallet, 1m)]);
                var audit = new JournalAuditRecord(Guid.NewGuid(), actor, null, "journal_posted", "Funding", "audit-failure");
                var error = await Assert.ThrowsAsync<DbUpdateException>(() =>
                    new PostgresLedgerJournalStore(db).AppendAtomicAsync(journal, audit, CancellationToken.None));
                Assert.Equal(constraint, Assert.IsType<PostgresException>(error.InnerException).ConstraintName);
            }
            await using var residue = new NpgsqlCommand("""
                SELECT (SELECT count(*) FROM account_restrictions WHERE "UserId"=@actor)
                    + (SELECT count(*) FROM journals WHERE "EventReference"=@event)
                    + (SELECT count(*) FROM posting_accounts WHERE "Code"=@code)
                    + (SELECT count(*) FROM audit_logs WHERE "ActorUserId"=@actor)
                """, owner);
            residue.Parameters.AddWithValue("actor", actor);
            residue.Parameters.AddWithValue("event", $"US23-{actor:N}");
            residue.Parameters.AddWithValue("code", $"audit:{actor:N}");
            Assert.Equal(0L, await residue.ExecuteScalarAsync());
        }
        finally
        {
            await using var restore = new NpgsqlCommand($"ALTER TABLE audit_logs DROP CONSTRAINT {constraint}", owner);
            await restore.ExecuteNonQueryAsync();
        }
    }

    [PostgresFact]
    public async Task Us23BalancedPostingWithoutSameTransactionEvidenceCannotCommit()
    {
        var wallet = Guid.NewGuid();
        await SeedFundedWalletAsync(Guid.NewGuid(), wallet, 10);
        using var app = CreateApp(new() { ["RabbitMq:Enabled"] = "false" });
        await using var conn = await app.Services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync();
        var reference = $"US23-{wallet:N}";
        var id = Guid.NewGuid();
        await using var tx = await conn.BeginTransactionAsync();
        await using var insert = new NpgsqlCommand("""
            INSERT INTO journals ("Id","EventReference","Kind","Currency","PostedAt")
            VALUES (@id,@reference,'Funding','EGP',now());
            INSERT INTO ledger_entries ("JournalId","LineNo","PostingAccountId","SignedAmount")
            SELECT @id,1,"Id",1 FROM posting_accounts WHERE "WalletId"=@wallet AND "Kind"='Available'
            UNION ALL SELECT @id,2,"Id",-1 FROM posting_accounts WHERE "Code"=@clear;
            """, conn, tx);
        insert.Parameters.AddWithValue("id", id);
        insert.Parameters.AddWithValue("reference", reference);
        insert.Parameters.AddWithValue("wallet", wallet);
        insert.Parameters.AddWithValue("clear", $"system:test-clearing:{wallet:D}");
        await insert.ExecuteNonQueryAsync();
        var failure = await Assert.ThrowsAsync<PostgresException>(() => tx.CommitAsync());
        Assert.Equal(PostgresErrorCodes.CheckViolation, failure.SqlState);
        Assert.Contains("same-transaction journal audit", failure.MessageText);
        await using var count = new NpgsqlCommand("""SELECT count(*) FROM journals WHERE "Id"=@id""", conn);
        count.Parameters.AddWithValue("id", id);
        Assert.Equal(0L, await count.ExecuteScalarAsync());
    }

    [Fact]
    public void Us23HistoricalAuditPayloadsUseAnAllowlist()
    {
        const string snapshot = """
            {"password":"bad","phone":"01012345678","email":"person@example.com","state":"Completed",
             "cardToken":"sensitive","accountReference":"123456789","nested":{"secret":"bad"},"version":3}
            """;
        var safe = AuditMask.Changes(snapshot);
        Assert.Equal("""{"state":"Completed","version":3}""", safe);
        Assert.Equal(safe, AuditMask.Changes(safe));
        Assert.DoesNotContain("01012345678", AuditMask.Reference("01012345678"));
        Assert.DoesNotContain("123456789", AuditMask.Reason("account_blocked", "customer PIN 123456789"));
    }
}
