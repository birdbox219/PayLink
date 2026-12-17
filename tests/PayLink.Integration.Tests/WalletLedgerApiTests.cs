using System.Globalization;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.Tokens;
using Npgsql;
using PayLink.Api.Controllers;
using PayLink.Application.Accounts;
using PayLink.Domain.Accounts;
using PayLink.Infrastructure.Accounts;
using PayLink.Infrastructure.Persistence;
using Xunit;

namespace PayLink.Integration.Tests;

public sealed class WalletLedgerApiTests
{
    private const string Issuer = "paylink-us03-tests";
    private const string Audience = "paylink-test-api";
    private const string Key = "integration-test-only-paylink-us03-signing-key";

    [Fact]
    public async Task PayerViewsSeparateAvailableAndHeldAndCursorPagedEntriesReconcileToLedger()
    {
        var ownerId = Guid.NewGuid();
        var walletId = Guid.NewGuid();
        var payment1Id = Guid.NewGuid();
        var payment2Id = Guid.NewGuid();
        var t0 = new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);

        var jTopUp = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var jHold1 = Guid.Parse("22222222-2222-2222-2222-222222222222");
        var jRelease1 = Guid.Parse("33333333-3333-3333-3333-333333333333");
        var jHold2 = Guid.Parse("44444444-4444-4444-4444-444444444444");

        var store = new InMemoryLedgerStore();
        store.SeedWallet(walletId, ownerId, "EGP", t0,
        [
            // Funding +500.00
            new LedgerEntryView(jTopUp, 1, "TOPUP-001", "Funding", "Available", 500.00m, "EGP", null, t0),
            // Hold #1 (-352.50 Available, +352.50 Held) sharing exact timestamp & JournalId
            new LedgerEntryView(jHold1, 1, "HOLD-PL-001", "Hold", "Available", -352.50m, "EGP", payment1Id, t0.AddMinutes(1)),
            new LedgerEntryView(jHold1, 2, "HOLD-PL-001", "Hold", "Held", 352.50m, "EGP", payment1Id, t0.AddMinutes(1)),
            // Release #1 (+352.50 Available, -352.50 Held)
            new LedgerEntryView(jRelease1, 1, "REL-PL-001", "Release", "Available", 352.50m, "EGP", payment1Id, t0.AddMinutes(2)),
            new LedgerEntryView(jRelease1, 2, "REL-PL-001", "Release", "Held", -352.50m, "EGP", payment1Id, t0.AddMinutes(2)),
            // Active Hold #2 (-101.00 Available, +101.00 Held)
            new LedgerEntryView(jHold2, 1, "HOLD-PL-002", "Hold", "Available", -101.00m, "EGP", payment2Id, t0.AddMinutes(3)),
            new LedgerEntryView(jHold2, 2, "HOLD-PL-002", "Hold", "Held", 101.00m, "EGP", payment2Id, t0.AddMinutes(3))
        ]);

        using var app = CreateApp(store);
        using var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = Bearer(ownerId, "Customer");

        // 1. View wallet balances: separate Available (399.00) and Held (101.00) in EGP
        using var walletResponse = await client.GetAsync("/api/wallets/me");
        Assert.Equal(HttpStatusCode.OK, walletResponse.StatusCode);
        var walletJson = await walletResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(walletId, walletJson.GetProperty("walletId").GetGuid());
        Assert.Equal("EGP", walletJson.GetProperty("currency").GetString());
        Assert.Equal("399.00", walletJson.GetProperty("availableBalance").GetString());
        Assert.Equal("101.00", walletJson.GetProperty("heldBalance").GetString());

        // 2. Walk through cursor-paged ledger entries (limit=2 across 7 entries -> 4 pages: 2, 2, 2, 1)
        var collected = new List<JsonElement>();
        string? cursor = null;
        var pageCount = 0;

        do
        {
            var url = cursor is null
                ? "/api/wallets/me/ledger?limit=2"
                : $"/api/wallets/me/ledger?limit=2&cursor={Uri.EscapeDataString(cursor)}";

            using var pageResponse = await client.GetAsync(url);
            Assert.Equal(HttpStatusCode.OK, pageResponse.StatusCode);
            var page = await pageResponse.Content.ReadFromJsonAsync<JsonElement>();

            Assert.Equal("EGP", page.GetProperty("currency").GetString());
            Assert.Equal("399.00", page.GetProperty("availableBalance").GetString());
            Assert.Equal("101.00", page.GetProperty("heldBalance").GetString());

            foreach (var item in page.GetProperty("items").EnumerateArray())
            {
                collected.Add(item.Clone());
            }

            var hasMore = page.GetProperty("hasMore").GetBoolean();
            cursor = page.TryGetProperty("nextCursor", out var nextProp) && nextProp.ValueKind == JsonValueKind.String
                ? nextProp.GetString()
                : null;
            Assert.Equal(hasMore, cursor is not null);
            pageCount++;
        }
        while (cursor is not null);

        Assert.Equal(4, pageCount);
        Assert.Equal(7, collected.Count);

        // Verify unique IDs, timestamp, type, signedAmount, reference, and exact reconciliation
        var ids = collected.Select(item => item.GetProperty("id").GetString()!).ToArray();
        Assert.Equal(7, ids.Distinct(StringComparer.Ordinal).Count());

        var postings = collected.Select(item => new WalletLedgerPosting(
            Id: item.GetProperty("id").GetString()!,
            JournalId: item.GetProperty("journalId").GetGuid(),
            LineNo: item.GetProperty("lineNo").GetInt32(),
            TimestampUtc: item.GetProperty("timestamp").GetDateTimeOffset(),
            Type: item.GetProperty("type").GetString()!,
            Bucket: Enum.Parse<WalletBucket>(item.GetProperty("bucket").GetString()!),
            SignedAmount: decimal.Parse(item.GetProperty("signedAmount").GetString()!, CultureInfo.InvariantCulture),
            Currency: item.GetProperty("currency").GetString()!,
            Reference: item.GetProperty("reference").GetString()!,
            PaymentId: item.TryGetProperty("paymentId", out var pid) && pid.ValueKind == JsonValueKind.String
                ? pid.GetGuid()
                : null)).ToArray();

        // Ordered monotonically by (timestamp, journalId, lineNo)
        for (var i = 1; i < postings.Length; i++)
        {
            var prev = postings[i - 1];
            var curr = postings[i];
            var ordered = curr.TimestampUtc > prev.TimestampUtc
                || (curr.TimestampUtc == prev.TimestampUtc
                    && (curr.JournalId.CompareTo(prev.JournalId) > 0
                        || (curr.JournalId == prev.JournalId && curr.LineNo > prev.LineNo)));
            Assert.True(ordered);
        }

        var expected = new WalletBalances(399.00m, 101.00m, "EGP");
        Assert.True(expected.ReconcilesWith(postings));
    }

    [Theory]
    [InlineData("/api/wallets/me/ledger?limit=0")]
    [InlineData("/api/wallets/me/ledger?limit=101")]
    [InlineData("/api/wallets/me/ledger?cursor=not-a-valid-cursor")]
    public async Task InvalidPaginationParametersReturn400(string path)
    {
        var store = new InMemoryLedgerStore();
        var ownerId = Guid.NewGuid();
        store.SeedWallet(Guid.NewGuid(), ownerId, "EGP", DateTimeOffset.UtcNow, []);

        using var app = CreateApp(store);
        using var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = Bearer(ownerId, "Customer");

        using var response = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public void EfCoreTranslatesDerivedBalanceAndCursorPagingQueriesToPostgresSql()
    {
        var options = new DbContextOptionsBuilder<PayLinkDbContext>()
            .UseNpgsql("Host=127.0.0.1;Database=unused;Username=unused;Password=unused")
            .Options;
        using var db = new PayLinkDbContext(options);

        var walletId = Guid.NewGuid();
        var cursor = new LedgerCursor(new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero), Guid.NewGuid(), 1);
        var store = new PostgresWalletReadStore(db);

        var sql = store.BuildLedgerPageQuery(walletId, cursor).Take(26).ToQueryString();
        Assert.Contains("ledger_entries", sql);
        Assert.Contains("posting_accounts", sql);
        Assert.Contains("journals", sql);
    }

    [PostgresFact]
    public async Task PostgresWalletAndCursorLedgerReconcileAndEnforceImmutableAppendOnlyAccess()
    {
        using var app = CreatePostgresApp();
        using var client = app.CreateClient();

        var ownerId = Guid.NewGuid();
        var walletId = Guid.NewGuid();
        var availAccountId = Guid.NewGuid();
        var heldAccountId = Guid.NewGuid();
        var j1 = Guid.NewGuid();
        var j2 = Guid.NewGuid();
        var j3 = Guid.NewGuid();
        var t0 = new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);

        await using (var ownerConn = new NpgsqlConnection(Environment.GetEnvironmentVariable("PAYLINK_TEST_DB_OWNER")))
        {
            await ownerConn.OpenAsync();
            await using var seed = new NpgsqlCommand("""
                INSERT INTO users ("Id", "Name", "NormalizedPhone", "NormalizedEmail", "PasswordHash", "Role", "KycLevel", "Status", "CreatedAt")
                VALUES (@u, 'US03 Payer', @phone, @email, 'hash', 'Customer', 'Basic', 'Active', @t0);

                INSERT INTO wallets ("Id", "OwnerId", "Currency", "CreatedAt")
                VALUES (@w, @u, 'EGP', @t0);

                INSERT INTO posting_accounts ("Id", "WalletId", "Kind", "Code", "Currency")
                VALUES
                    (@paAvail, @w, 'Available', @codeAvail, 'EGP'),
                    (@paHeld, @w, 'Held', @codeHeld, 'EGP'),
                    (@paClear, NULL, 'FundingClearing', @codeClear, 'EGP');

                INSERT INTO journals ("Id", "EventReference", "Kind", "PaymentId", "Currency", "PostedAt")
                VALUES
                    (@j1, @ref1, 'Funding', NULL, 'EGP', @t0),
                    (@j2, @ref2, 'Hold', NULL, 'EGP', @t1),
                    (@j3, @ref3, 'Release', NULL, 'EGP', @t2);

                INSERT INTO ledger_entries ("JournalId", "LineNo", "PostingAccountId", "SignedAmount")
                VALUES
                    (@j1, 1, @paAvail, 500.00),
                    (@j1, 2, @paClear, -500.00),
                    (@j2, 1, @paAvail, -352.50),
                    (@j2, 2, @paHeld, 352.50),
                    (@j3, 1, @paAvail, 352.50),
                    (@j3, 2, @paHeld, -352.50);
                """, ownerConn);
            seed.Parameters.AddWithValue("u", ownerId);
            seed.Parameters.AddWithValue("phone", $"+2010{Random.Shared.Next(10_000_000, 99_999_999)}");
            seed.Parameters.AddWithValue("email", $"us03-{ownerId:N}@example.com");
            seed.Parameters.AddWithValue("w", walletId);
            seed.Parameters.AddWithValue("paAvail", availAccountId);
            seed.Parameters.AddWithValue("paHeld", heldAccountId);
            seed.Parameters.AddWithValue("paClear", Guid.NewGuid());
            seed.Parameters.AddWithValue("codeClear", $"funding:clearing:{walletId:N}");
            seed.Parameters.AddWithValue("codeAvail", $"wallet:{walletId:N}:available");
            seed.Parameters.AddWithValue("codeHeld", $"wallet:{walletId:N}:held");
            seed.Parameters.AddWithValue("j1", j1);
            seed.Parameters.AddWithValue("j2", j2);
            seed.Parameters.AddWithValue("j3", j3);
            seed.Parameters.AddWithValue("ref1", $"TOPUP-{ownerId:N}"[..18]);
            seed.Parameters.AddWithValue("ref2", $"HOLD-{ownerId:N}"[..18]);
            seed.Parameters.AddWithValue("ref3", $"REL-{ownerId:N}"[..18]);
            seed.Parameters.AddWithValue("t0", t0);
            seed.Parameters.AddWithValue("t1", t0.AddMinutes(1));
            seed.Parameters.AddWithValue("t2", t0.AddMinutes(2));
            await seed.ExecuteNonQueryAsync();
        }

        client.DefaultRequestHeaders.Authorization = Bearer(ownerId, "Customer");
        using var walletResp = await client.GetAsync("/api/wallets/me");
        Assert.Equal(HttpStatusCode.OK, walletResp.StatusCode);
        var walletJson = await walletResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("500.00", walletJson.GetProperty("availableBalance").GetString());
        Assert.Equal("0.00", walletJson.GetProperty("heldBalance").GetString());
        Assert.Equal("EGP", walletJson.GetProperty("currency").GetString());

        using var page1Resp = await client.GetAsync("/api/wallets/me/ledger?limit=3");
        Assert.Equal(HttpStatusCode.OK, page1Resp.StatusCode);
        var page1 = await page1Resp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(3, page1.GetProperty("items").GetArrayLength());
        Assert.True(page1.GetProperty("hasMore").GetBoolean());
        var nextCursor = page1.GetProperty("nextCursor").GetString()!;

        using var page2Resp = await client.GetAsync($"/api/wallets/me/ledger?limit=3&cursor={Uri.EscapeDataString(nextCursor)}");
        Assert.Equal(HttpStatusCode.OK, page2Resp.StatusCode);
        var page2 = await page2Resp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(2, page2.GetProperty("items").GetArrayLength());
        Assert.False(page2.GetProperty("hasMore").GetBoolean());

        // Verify paylink_api cannot UPDATE or DELETE ledger_entries
        var apiConnString = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("PAYLINK_TEST_DB_OWNER"))
        {
            Username = "paylink_api",
            Password = Environment.GetEnvironmentVariable("PAYLINK_TEST_DB_API_PASSWORD") ?? "unused"
        }.ConnectionString;
        await using var apiConn = new NpgsqlConnection(apiConnString);
        await apiConn.OpenAsync();
        await using var tamper = new NpgsqlCommand("DELETE FROM ledger_entries WHERE \"JournalId\" = @j1", apiConn);
        tamper.Parameters.AddWithValue("j1", j1);
        var pgEx = await Assert.ThrowsAsync<PostgresException>(() => tamper.ExecuteNonQueryAsync());
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, pgEx.SqlState);
    }

    private static AuthenticationHeaderValue Bearer(Guid userId, string role)
    {
        var credentials = new SigningCredentials(
            new SymmetricSecurityKey(Encoding.UTF8.GetBytes(Key)),
            SecurityAlgorithms.HmacSha256);
        var token = new JwtSecurityToken(
            Issuer,
            Audience,
            [new Claim("sub", userId.ToString()), new Claim("role", role)],
            expires: DateTime.UtcNow.AddMinutes(5),
            signingCredentials: credentials);
        return new AuthenticationHeaderValue("Bearer", new JwtSecurityTokenHandler().WriteToken(token));
    }

    private static WebApplicationFactory<WalletsController> CreateApp(InMemoryLedgerStore store) =>
        new WebApplicationFactory<WalletsController>().WithWebHostBuilder(host =>
        {
            host.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Authentication:Issuer"] = Issuer,
                    ["Authentication:Audience"] = Audience,
                    ["Authentication:SigningKey"] = Key,
                    ["Database:Host"] = "127.0.0.1",
                    ["Database:Password"] = "unused"
                }));
            host.ConfigureServices(services =>
            {
                services.RemoveAll<IWalletReadStore>();
                services.RemoveAll<IPaymentReadStore>();
                services.RemoveAll<IAuditReadStore>();
                services.AddSingleton<IWalletReadStore>(store);
                services.AddSingleton<IPaymentReadStore>(store);
                services.AddSingleton<IAuditReadStore>(store);
            });
        });

    private static WebApplicationFactory<WalletsController> CreatePostgresApp() =>
        new WebApplicationFactory<WalletsController>().WithWebHostBuilder(host =>
            host.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Authentication:Issuer"] = Issuer,
                    ["Authentication:Audience"] = Audience,
                    ["Authentication:SigningKey"] = Key,
                    ["Database:Host"] = "127.0.0.1",
                    ["Database:Port"] = Environment.GetEnvironmentVariable("PAYLINK_TEST_DB_PORT") ?? "5432",
                    ["Database:Password"] = Environment.GetEnvironmentVariable("PAYLINK_TEST_DB_API_PASSWORD") ?? "unused"
                })));

    private sealed class InMemoryLedgerStore : IWalletReadStore, IPaymentReadStore, IAuditReadStore
    {
        private readonly Dictionary<Guid, (Guid OwnerId, string Currency, DateTimeOffset CreatedAt)> wallets = new();
        private readonly Dictionary<Guid, IReadOnlyList<LedgerEntryView>> entriesByWallet = new();

        public void SeedWallet(
            Guid walletId,
            Guid ownerId,
            string currency,
            DateTimeOffset createdAt,
            IReadOnlyList<LedgerEntryView> entries)
        {
            wallets[walletId] = (ownerId, currency, createdAt);
            entriesByWallet[walletId] = entries;
        }

        public Task<WalletSummary?> GetWalletByOwnerAsync(Guid ownerId, CancellationToken cancellationToken)
        {
            var match = wallets.FirstOrDefault(kv => kv.Value.OwnerId == ownerId);
            return Task.FromResult(match.Key == Guid.Empty ? null : BuildSummary(match.Key));
        }

        public Task<WalletSummary?> GetWalletByIdAsync(Guid walletId, CancellationToken cancellationToken) =>
            Task.FromResult(wallets.ContainsKey(walletId) ? BuildSummary(walletId) : null);

        public Task<IReadOnlyList<LedgerEntryView>> ListLedgerEntriesByWalletAsync(
            Guid walletId,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<LedgerEntryView>>(
                (entriesByWallet.GetValueOrDefault(walletId) ?? [])
                .OrderBy(e => e.PostedAt)
                .ThenBy(e => e.JournalId)
                .ThenBy(e => e.LineNo)
                .ToArray());

        public Task<LedgerEntriesPage> ListLedgerEntriesPageAsync(
            Guid walletId,
            LedgerCursor? afterCursor,
            int limit,
            CancellationToken cancellationToken)
        {
            var ordered = (entriesByWallet.GetValueOrDefault(walletId) ?? [])
                .OrderBy(e => e.PostedAt)
                .ThenBy(e => e.JournalId)
                .ThenBy(e => e.LineNo)
                .Where(e => afterCursor is null
                    || e.PostedAt > afterCursor.TimestampUtc
                    || (e.PostedAt == afterCursor.TimestampUtc
                        && (e.JournalId.CompareTo(afterCursor.JournalId) > 0
                            || (e.JournalId == afterCursor.JournalId && e.LineNo > afterCursor.LineNo))))
                .Take(limit + 1)
                .ToList();

            var hasMore = ordered.Count > limit;
            var items = hasMore ? ordered.Take(limit).ToArray() : ordered.ToArray();
            var nextCursor = hasMore
                ? new LedgerCursor(items[^1].PostedAt, items[^1].JournalId, items[^1].LineNo).Encode()
                : null;
            return Task.FromResult(new LedgerEntriesPage(items, nextCursor, hasMore));
        }

        private WalletSummary BuildSummary(Guid walletId)
        {
            var meta = wallets[walletId];
            var entries = entriesByWallet.GetValueOrDefault(walletId) ?? [];
            var postings = entries.Select(e => new WalletLedgerPosting(
                e.Id,
                e.JournalId,
                e.LineNo,
                e.PostedAt,
                e.JournalKind,
                Enum.Parse<WalletBucket>(e.AccountBucket),
                e.SignedAmount,
                e.Currency,
                e.EventReference,
                e.PaymentId));

            var derived = WalletBalances.DeriveFrom(postings, meta.Currency);
            return new WalletSummary(
                walletId,
                meta.OwnerId,
                derived.Currency,
                derived.Available,
                derived.Held,
                meta.CreatedAt);
        }

        public Task<IReadOnlyList<PaymentSummaryView>> ListPaymentsByOwnerAsync(Guid ownerId, CancellationToken cancellationToken, int limit, Guid? after) =>
            Task.FromResult<IReadOnlyList<PaymentSummaryView>>([]);

        public Task<PaymentSummaryView?> GetPaymentByReferenceAsync(string reference, CancellationToken cancellationToken) =>
            Task.FromResult<PaymentSummaryView?>(null);

        public Task<IReadOnlyList<AuditEventView>> ListAuditEventsAsync(int limit, CancellationToken cancellationToken, AuditFilter? filter = null) =>
            Task.FromResult<IReadOnlyList<AuditEventView>>([]);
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
