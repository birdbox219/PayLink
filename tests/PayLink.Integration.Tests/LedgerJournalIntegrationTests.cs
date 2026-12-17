using Microsoft.EntityFrameworkCore;
using Npgsql;
using PayLink.Application.Accounts;
using PayLink.Domain.Accounts;
using PayLink.Infrastructure.Accounts;
using PayLink.Infrastructure.Persistence;
using Xunit;

namespace PayLink.Integration.Tests;

public sealed class LedgerJournalIntegrationTests
{
    private static readonly DateTimeOffset PostedAt = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);

    [PostgresFact]
    public async Task LedgerBalancesAreTheSumOfPostedEntriesAndEveryJournalBalances()
    {
        var walletId = await SeedWalletAsync();
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var fundingRef = $"LEDGER-FUND-{suffix}";
        var holdRef = $"LEDGER-HOLD-{suffix}";

        await using (var db = CreateApiContext())
        {
            var service = new LedgerJournalService(
                new PostgresLedgerJournalStore(db),
                new FixedClock(PostedAt));

            var funding = await service.PostBalancedJournalAsync(
                new PostJournalCommand(
                    fundingRef,
                    "Funding",
                    [
                        new LedgerPostingLine(
                            LedgerPostingLine.WalletAvailableCode(walletId),
                            PostingAccountKind.Available,
                            walletId,
                            500.00m),
                        new LedgerPostingLine(
                            $"system:clearing:{suffix}",
                            PostingAccountKind.SystemClearing,
                            walletId: null,
                            -500.00m)
                    ],
                    Audit: new JournalAuditRecord(
                        Guid.NewGuid(),
                        ActorUserId: null,
                        ActorJob: "ledger-integration-test",
                        Action: "journal_posted",
                        Reason: "Integration test funding",
                        CorrelationId: suffix)),
                CancellationToken.None);
            Assert.Equal(JournalAppendStatus.Committed, funding.Status);

            var hold = await service.PostBalancedJournalAsync(
                new PostJournalCommand(
                    holdRef,
                    "Hold",
                    [
                        new LedgerPostingLine(
                            LedgerPostingLine.WalletAvailableCode(walletId),
                            PostingAccountKind.Available,
                            walletId,
                            -352.50m),
                        new LedgerPostingLine(
                            LedgerPostingLine.WalletHeldCode(walletId),
                            PostingAccountKind.Held,
                            walletId,
                            352.50m)
                    ]),
                CancellationToken.None);
            Assert.Equal(JournalAppendStatus.Committed, hold.Status);

            var fundingJournal = await service.GetJournalAsync(fundingRef, CancellationToken.None);
            Assert.NotNull(fundingJournal);
            Assert.Equal(2, fundingJournal.Lines.Count);
            Assert.Equal(0.00m, fundingJournal.NetSum);

            var holdJournal = await service.GetJournalAsync(holdRef, CancellationToken.None);
            Assert.NotNull(holdJournal);
            Assert.Equal(2, holdJournal.Lines.Count);
            Assert.Equal(0.00m, holdJournal.NetSum);

            var reconstructed = await service.ReconstructWalletLedgerAsync(walletId, CancellationToken.None);
            Assert.NotNull(reconstructed);
            Assert.Equal(
                reconstructed.Entries
                    .Where(entry => entry.AccountBucket == nameof(PostingAccountKind.Available))
                    .Sum(entry => entry.SignedAmount),
                reconstructed.AvailableBalance);
            Assert.Equal(
                reconstructed.Entries
                    .Where(entry => entry.AccountBucket == nameof(PostingAccountKind.Held))
                    .Sum(entry => entry.SignedAmount),
                reconstructed.HeldBalance);
            Assert.Equal(147.50m, reconstructed.AvailableBalance);
            Assert.Equal(352.50m, reconstructed.HeldBalance);

            var readStore = new PostgresWalletReadStore(db);
            var wallet = await readStore.GetWalletByIdAsync(walletId, CancellationToken.None);
            Assert.NotNull(wallet);
            Assert.Equal(reconstructed.AvailableBalance, wallet.AvailableBalance);
            Assert.Equal(reconstructed.HeldBalance, wallet.HeldBalance);
        }

        var persisted = await ReadPersistedWalletTotalsAsync(walletId);
        Assert.Equal(147.50m, persisted.Available);
        Assert.Equal(352.50m, persisted.Held);
        Assert.Equal(3L, persisted.EntryCount);
    }

    [PostgresFact]
    public async Task FailedJournalAppendBeforeCommitLeavesNoPartialJournalLinesAccountAuditOrBalanceChange()
    {
        var walletId = await SeedWalletAsync();
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var baselineRef = $"LEDGER-BASE-{suffix}";
        var failedRef = $"LEDGER-FAIL-{suffix}";
        var failedSystemCode = $"system:failed:{suffix}";
        var failedJournalId = Guid.NewGuid();
        var failedAuditId = Guid.NewGuid();

        await using (var db = CreateApiContext())
        {
            var funding = await PostFundingAsync(db, walletId, baselineRef, 200.00m, $"system:baseline:{suffix}");
            Assert.Equal(JournalAppendStatus.Committed, funding.Status);
        }

        var journal = new LedgerJournal(
            failedJournalId,
            failedRef,
            "Funding",
            CurrencyCodes.Egp,
            PostedAt.AddSeconds(1),
            [
                new LedgerPostingLine(
                    LedgerPostingLine.WalletAvailableCode(walletId),
                    PostingAccountKind.Available,
                    walletId,
                    75.00m),
                new LedgerPostingLine(
                    failedSystemCode,
                    PostingAccountKind.SystemClearing,
                    walletId: null,
                    -75.00m)
            ]);
        var audit = new JournalAuditRecord(
            failedAuditId,
            ActorUserId: null,
            ActorJob: "ledger-integration-test",
            Action: "journal_posted",
            Reason: "Must roll back",
            CorrelationId: suffix);

        await using (var db = CreateApiContext())
        {
            var store = new PostgresLedgerJournalStore(db);
            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                store.AppendAtomicWithHookAsync(
                    journal,
                    audit,
                    () => throw new InvalidOperationException("Simulated failure before commit"),
                    CancellationToken.None));
            Assert.Equal("Simulated failure before commit", exception.Message);
        }

        var residue = await ReadFailedJournalResidueAsync(
            failedJournalId,
            failedRef,
            failedSystemCode,
            failedAuditId,
            walletId);
        Assert.Equal(0L, residue.JournalCount);
        Assert.Equal(0L, residue.LedgerEntryCount);
        Assert.Equal(0L, residue.PostingAccountCount);
        Assert.Equal(0L, residue.AuditCount);
        Assert.Equal(200.00m, residue.Available);

        await using (var db = CreateApiContext())
        {
            var retryStore = new PostgresLedgerJournalStore(db);
            var retryJournal = new LedgerJournal(
                failedJournalId,
                failedRef,
                "Funding",
                CurrencyCodes.Egp,
                PostedAt.AddSeconds(2),
                journal.Lines);
            var retry = await retryStore.AppendAtomicAsync(retryJournal, audit, CancellationToken.None);
            Assert.Equal(JournalAppendStatus.Committed, retry.Status);
            Assert.Equal(failedJournalId, retry.JournalId);
        }

        var committed = await ReadPersistedWalletTotalsAsync(walletId);
        Assert.Equal(275.00m, committed.Available);
        Assert.Equal(2L, committed.EntryCount);
    }

    [PostgresFact]
    public async Task DatabaseRejectsUnbalancedJournalCommitAndLeavesNothingVisible()
    {
        var walletId = await SeedWalletAsync();
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var postingAccountId = Guid.NewGuid();
        var postingAccountCode = LedgerPostingLine.WalletAvailableCode(walletId);
        var journalId = Guid.NewGuid();
        var eventReference = $"LEDGER-UNBALANCED-{suffix}";

        await using (var ownerConnection = new NpgsqlConnection(OwnerConnectionString()))
        {
            await ownerConnection.OpenAsync();
            await using var seed = new NpgsqlCommand("""
                INSERT INTO posting_accounts ("Id", "WalletId", "Kind", "Code", "Currency")
                VALUES (@accountId, @walletId, 'Available', @code, 'EGP');
                """, ownerConnection);
            seed.Parameters.AddWithValue("accountId", postingAccountId);
            seed.Parameters.AddWithValue("walletId", walletId);
            seed.Parameters.AddWithValue("code", postingAccountCode);
            await seed.ExecuteNonQueryAsync();
        }

        await using (var appConnection = new NpgsqlConnection(ApiConnectionString()))
        {
            await appConnection.OpenAsync();
            await using var transaction = await appConnection.BeginTransactionAsync();

            await using (var insertJournal = new NpgsqlCommand("""
                INSERT INTO journals ("Id", "EventReference", "Kind", "PaymentId", "ReversesId", "Currency", "PostedAt")
                VALUES (@journalId, @eventReference, 'Funding', NULL, NULL, 'EGP', @postedAt);
                """, appConnection, transaction))
            {
                insertJournal.Parameters.AddWithValue("journalId", journalId);
                insertJournal.Parameters.AddWithValue("eventReference", eventReference);
                insertJournal.Parameters.AddWithValue("postedAt", PostedAt);
                await insertJournal.ExecuteNonQueryAsync();
            }

            await using (var insertUnbalancedLine = new NpgsqlCommand("""
                INSERT INTO ledger_entries ("JournalId", "LineNo", "PostingAccountId", "SignedAmount")
                VALUES (@journalId, 1, @postingAccountId, 50.00);
                """, appConnection, transaction))
            {
                insertUnbalancedLine.Parameters.AddWithValue("journalId", journalId);
                insertUnbalancedLine.Parameters.AddWithValue("postingAccountId", postingAccountId);
                await insertUnbalancedLine.ExecuteNonQueryAsync();
            }

            var exception = await Assert.ThrowsAsync<PostgresException>(
                () => transaction.CommitAsync());
            Assert.Equal(PostgresErrorCodes.CheckViolation, exception.SqlState);
        }

        await using var verifyConnection = new NpgsqlConnection(OwnerConnectionString());
        await verifyConnection.OpenAsync();
        await using var verify = new NpgsqlCommand("""
            SELECT
                (SELECT count(*) FROM journals WHERE "Id" = @journalId OR "EventReference" = @eventReference),
                (SELECT count(*) FROM ledger_entries WHERE "JournalId" = @journalId);
            """, verifyConnection);
        verify.Parameters.AddWithValue("journalId", journalId);
        verify.Parameters.AddWithValue("eventReference", eventReference);
        await using var reader = await verify.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(0L, reader.GetInt64(0));
        Assert.Equal(0L, reader.GetInt64(1));
    }

    [PostgresFact]
    public async Task ApplicationCredentialsCannotUpdateOrDeletePostedLedgerLinesAndJournals()
    {
        var walletId = await SeedWalletAsync();
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var eventReference = $"LEDGER-IMMUTABLE-{suffix}";
        var journalId = Guid.NewGuid();

        await using (var db = CreateApiContext())
        {
            var store = new PostgresLedgerJournalStore(db);
            var journal = new LedgerJournal(
                journalId,
                eventReference,
                "Funding",
                CurrencyCodes.Egp,
                PostedAt,
                [
                    new LedgerPostingLine(
                        LedgerPostingLine.WalletAvailableCode(walletId),
                        PostingAccountKind.Available,
                        walletId,
                        125.00m),
                    new LedgerPostingLine(
                        $"system:immutable:{suffix}",
                        PostingAccountKind.SystemClearing,
                        walletId: null,
                        -125.00m)
                ]);
            var outcome = await store.AppendAtomicAsync(journal, audit: null, CancellationToken.None);
            Assert.Equal(JournalAppendStatus.Committed, outcome.Status);
        }

        var mutations = new[]
        {
            """UPDATE ledger_entries SET "SignedAmount" = "SignedAmount" + 1.00 WHERE "JournalId" = @journalId""",
            """DELETE FROM ledger_entries WHERE "JournalId" = @journalId""",
            """UPDATE journals SET "Kind" = 'Tampered' WHERE "Id" = @journalId""",
            """DELETE FROM journals WHERE "Id" = @journalId"""
        };

        await using (var appConnection = new NpgsqlConnection(ApiConnectionString()))
        {
            await appConnection.OpenAsync();
            foreach (var sql in mutations)
            {
                await using var command = new NpgsqlCommand(sql, appConnection);
                command.Parameters.AddWithValue("journalId", journalId);
                var exception = await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync());
                Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, exception.SqlState);
            }
        }

        await using (var ownerConnection = new NpgsqlConnection(OwnerConnectionString()))
        {
            await ownerConnection.OpenAsync();
            foreach (var sql in mutations.Take(2))
            {
                await using var command = new NpgsqlCommand(sql, ownerConnection);
                command.Parameters.AddWithValue("journalId", journalId);
                var exception = await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync());
                Assert.Equal(PostgresErrorCodes.RestrictViolation, exception.SqlState);
            }
        }

        await using var verifyConnection = new NpgsqlConnection(OwnerConnectionString());
        await verifyConnection.OpenAsync();
        await using var verify = new NpgsqlCommand("""
            SELECT
                (SELECT "Kind" FROM journals WHERE "Id" = @journalId),
                (SELECT "EventReference" FROM journals WHERE "Id" = @journalId),
                (SELECT count(*) FROM ledger_entries WHERE "JournalId" = @journalId),
                (SELECT COALESCE(sum("SignedAmount"), 0.00) FROM ledger_entries WHERE "JournalId" = @journalId);
            """, verifyConnection);
        verify.Parameters.AddWithValue("journalId", journalId);
        await using var reader = await verify.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal("Funding", reader.GetString(0));
        Assert.Equal(eventReference, reader.GetString(1));
        Assert.Equal(2L, reader.GetInt64(2));
        Assert.Equal(0.00m, reader.GetDecimal(3));
    }

    private static async Task<JournalAppendOutcome> PostFundingAsync(
        PayLinkDbContext db,
        Guid walletId,
        string eventReference,
        decimal amount,
        string systemAccountCode)
    {
        var service = new LedgerJournalService(
            new PostgresLedgerJournalStore(db),
            new FixedClock(PostedAt));
        return await service.PostBalancedJournalAsync(
            new PostJournalCommand(
                eventReference,
                "Funding",
                [
                    new LedgerPostingLine(
                        LedgerPostingLine.WalletAvailableCode(walletId),
                        PostingAccountKind.Available,
                        walletId,
                        amount),
                    new LedgerPostingLine(
                        systemAccountCode,
                        PostingAccountKind.SystemClearing,
                        walletId: null,
                        -amount)
                ]),
            CancellationToken.None);
    }

    private static async Task<Guid> SeedWalletAsync()
    {
        var userId = Guid.NewGuid();
        var walletId = Guid.NewGuid();
        var suffix = Guid.NewGuid().ToString("N");

        await using var connection = new NpgsqlConnection(OwnerConnectionString());
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            INSERT INTO users ("Id", "Name", "NormalizedPhone", "NormalizedEmail", "PasswordHash", "Role", "KycLevel", "Status", "CreatedAt")
            VALUES (@userId, 'Ledger Test User', @phone, @email, 'hash', 'Customer', 'Basic', 'Active', now());
            INSERT INTO wallets ("Id", "OwnerId", "Currency", "CreatedAt")
            VALUES (@walletId, @userId, 'EGP', now());
            """, connection);
        command.Parameters.AddWithValue("userId", userId);
        command.Parameters.AddWithValue("phone", $"+2010{Random.Shared.Next(10_000_000, 99_999_999)}");
        command.Parameters.AddWithValue("email", $"ledger-{suffix}@example.com");
        command.Parameters.AddWithValue("walletId", walletId);
        await command.ExecuteNonQueryAsync();
        return walletId;
    }

    private static async Task<(decimal Available, decimal Held, long EntryCount)> ReadPersistedWalletTotalsAsync(
        Guid walletId)
    {
        await using var connection = new NpgsqlConnection(OwnerConnectionString());
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT
                COALESCE(sum(CASE WHEN pa."Kind" = 'Available' THEN le."SignedAmount" ELSE 0.00 END), 0.00),
                COALESCE(sum(CASE WHEN pa."Kind" = 'Held' THEN le."SignedAmount" ELSE 0.00 END), 0.00),
                count(le.*)
            FROM ledger_entries le
            JOIN posting_accounts pa ON pa."Id" = le."PostingAccountId"
            WHERE pa."WalletId" = @walletId;
            """, connection);
        command.Parameters.AddWithValue("walletId", walletId);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return (reader.GetDecimal(0), reader.GetDecimal(1), reader.GetInt64(2));
    }

    private static async Task<(long JournalCount, long LedgerEntryCount, long PostingAccountCount, long AuditCount, decimal Available)>
        ReadFailedJournalResidueAsync(
            Guid journalId,
            string eventReference,
            string systemAccountCode,
            Guid auditId,
            Guid walletId)
    {
        await using var connection = new NpgsqlConnection(OwnerConnectionString());
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT
                (SELECT count(*) FROM journals WHERE "Id" = @journalId OR "EventReference" = @eventReference),
                (SELECT count(*) FROM ledger_entries WHERE "JournalId" = @journalId),
                (SELECT count(*) FROM posting_accounts WHERE "Code" = @systemAccountCode),
                (SELECT count(*) FROM audit_logs WHERE "Id" = @auditId OR "EntityRef" = @eventReference),
                COALESCE((
                    SELECT sum(le."SignedAmount")
                    FROM ledger_entries le
                    JOIN posting_accounts pa ON pa."Id" = le."PostingAccountId"
                    WHERE pa."WalletId" = @walletId AND pa."Kind" = 'Available'), 0.00);
            """, connection);
        command.Parameters.AddWithValue("journalId", journalId);
        command.Parameters.AddWithValue("eventReference", eventReference);
        command.Parameters.AddWithValue("systemAccountCode", systemAccountCode);
        command.Parameters.AddWithValue("auditId", auditId);
        command.Parameters.AddWithValue("walletId", walletId);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return (
            reader.GetInt64(0),
            reader.GetInt64(1),
            reader.GetInt64(2),
            reader.GetInt64(3),
            reader.GetDecimal(4));
    }

    private static PayLinkDbContext CreateApiContext()
    {
        var options = new DbContextOptionsBuilder<PayLinkDbContext>()
            .UseNpgsql(ApiConnectionString())
            .Options;
        return new PayLinkDbContext(options);
    }

    private static string OwnerConnectionString() =>
        Environment.GetEnvironmentVariable("PAYLINK_TEST_DB_OWNER")
        ?? throw new InvalidOperationException("PAYLINK_TEST_DB_OWNER is not configured.");

    private static string ApiConnectionString()
    {
        var port = int.TryParse(Environment.GetEnvironmentVariable("PAYLINK_TEST_DB_PORT"), out var parsedPort)
            ? parsedPort
            : 5432;
        return new NpgsqlConnectionStringBuilder
        {
            Host = "127.0.0.1",
            Port = port,
            Database = "paylink",
            Username = "paylink_api",
            Password = Environment.GetEnvironmentVariable("PAYLINK_TEST_DB_API_PASSWORD") ?? "unused"
        }.ConnectionString;
    }

    private sealed class FixedClock(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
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
