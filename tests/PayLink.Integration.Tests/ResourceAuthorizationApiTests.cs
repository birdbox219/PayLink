using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.Tokens;
using Npgsql;
using PayLink.Api.Controllers;
using PayLink.Application.Accounts;
using PayLink.Application.BillerCatalog;
using Xunit;

namespace PayLink.Integration.Tests;

public sealed class ResourceAuthorizationApiTests
{
    private const string Issuer = "paylink-sec-01-tests";
    private const string Audience = "paylink-test-api";
    private const string Key = "integration-test-only-paylink-sec-01-signing-key";

    [Fact]
    public async Task OwnerReadsOnlyOwnPaymentAndLedgerWhileAnotherOwnerReceives403()
    {
        var ownerA = Guid.NewGuid();
        var ownerB = Guid.NewGuid();
        var walletA = Guid.NewGuid();
        var walletB = Guid.NewGuid();

        var store = new InMemoryResourceStore();
        store.SeedWallet(new WalletSummary(walletA, ownerA, "EGP", 500.00m, 0.00m, DateTimeOffset.UtcNow));
        store.SeedWallet(new WalletSummary(walletB, ownerB, "EGP", 900.00m, 0.00m, DateTimeOffset.UtcNow));

        store.SeedLedger(walletA,
        [
            new LedgerEntryView(Guid.NewGuid(), 1, "TOPUP-A1", "Funding", "Available", 500.00m, "EGP", null, DateTimeOffset.UtcNow)
        ]);
        store.SeedLedger(walletB,
        [
            new LedgerEntryView(Guid.NewGuid(), 1, "TOPUP-B1", "Funding", "Available", 900.00m, "EGP", null, DateTimeOffset.UtcNow)
        ]);

        store.SeedPayment(new PaymentSummaryView(
            Guid.NewGuid(), "PL-A-001", ownerA, ownerA, null, walletA, "Direct", "Completed",
            new DateOnly(2026, 12, 12), 100.00m, 2.50m, 102.50m, 0.00m, DateTimeOffset.UtcNow));
        store.SeedPayment(new PaymentSummaryView(
            Guid.NewGuid(), "PL-B-001", ownerB, ownerB, null, walletB, "Direct", "Completed",
            new DateOnly(2026, 12, 12), 200.00m, 2.50m, 202.50m, 0.00m, DateTimeOffset.UtcNow));

        using var app = CreateApp(store);
        using var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = Bearer(ownerA, "Customer");

        // Owner A reads own wallet and ledger -> only Owner A's data returned
        using var walletResponse = await client.GetAsync("/api/wallets/me");
        Assert.Equal(HttpStatusCode.OK, walletResponse.StatusCode);
        var walletJson = await walletResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(walletA, walletJson.GetProperty("walletId").GetGuid());
        Assert.Equal("500.00", walletJson.GetProperty("availableBalance").GetString());
        Assert.Equal("0.00", walletJson.GetProperty("heldBalance").GetString());
        Assert.Equal("EGP", walletJson.GetProperty("currency").GetString());

        using var myLedgerResponse = await client.GetAsync("/api/wallets/me/ledger");
        Assert.Equal(HttpStatusCode.OK, myLedgerResponse.StatusCode);
        var myLedgerPage = await myLedgerResponse.Content.ReadFromJsonAsync<JsonElement>();
        var ownEntries = myLedgerPage.GetProperty("items").EnumerateArray().ToArray();
        var ownEntry = Assert.Single(ownEntries);
        Assert.Equal("TOPUP-A1", ownEntry.GetProperty("reference").GetString());

        using var ownWalletLedger = await client.GetAsync($"/api/wallets/{walletA}/ledger");
        Assert.Equal(HttpStatusCode.OK, ownWalletLedger.StatusCode);

        // Owner A reads own payment list and payment by reference -> only Owner A's payment returned
        using var listPayments = await client.GetAsync("/api/payments");
        Assert.Equal(HttpStatusCode.OK, listPayments.StatusCode);
        var ownPayments = await listPayments.Content.ReadFromJsonAsync<JsonElement[]>();
        var ownPayment = Assert.Single(ownPayments!);
        Assert.Equal("PL-A-001", ownPayment.GetProperty("reference").GetString());

        using var getOwnPayment = await client.GetAsync("/api/payments/PL-A-001");
        Assert.Equal(HttpStatusCode.OK, getOwnPayment.StatusCode);

        // Owner A attempts to read Owner B's payment or ledger -> 403 Forbidden
        using var foreignPayment = await client.GetAsync("/api/payments/PL-B-001");
        Assert.Equal(HttpStatusCode.Forbidden, foreignPayment.StatusCode);

        using var foreignLedger = await client.GetAsync($"/api/wallets/{walletB}/ledger");
        Assert.Equal(HttpStatusCode.Forbidden, foreignLedger.StatusCode);

        // Nonexistent resource returns 404 NotFound
        using var missingPayment = await client.GetAsync("/api/payments/PL-DOES-NOT-EXIST");
        Assert.Equal(HttpStatusCode.NotFound, missingPayment.StatusCode);
    }

    [Theory]
    [InlineData("/api/wallets/me")]
    [InlineData("/api/wallets/me/ledger")]
    [InlineData("/api/payments")]
    [InlineData("/api/payments/PL-ANY")]
    [InlineData("/api/support/payments/PL-ANY")]
    [InlineData("/api/support/kyc-requests")]
    [InlineData("/api/admin/billers")]
    [InlineData("/api/audit/events")]
    public async Task MissingAndExpiredCredentialsReturn401(string path)
    {
        var store = new InMemoryResourceStore();
        using var app = CreateApp(store);
        using var client = app.CreateClient();

        // Missing credentials
        using var anonymous = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);

        // Expired credentials
        client.DefaultRequestHeaders.Authorization = Bearer(
            Guid.NewGuid(),
            "Admin",
            expiresAt: DateTime.UtcNow.AddSeconds(-30));
        using var expired = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.Unauthorized, expired.StatusCode);
    }

    [Fact]
    public async Task PrivilegedRoutesRequireTheNamedRole()
    {
        var store = new InMemoryResourceStore();
        store.SeedPayment(new PaymentSummaryView(
            Guid.NewGuid(), "PL-SUP-001", Guid.NewGuid(), Guid.NewGuid(), null, Guid.NewGuid(),
            "Direct", "Completed", new DateOnly(2026, 12, 12), 100m, 2.50m, 102.50m, 0m, DateTimeOffset.UtcNow));
        store.SeedAudit(new AuditEventView(
            Guid.NewGuid(), Guid.NewGuid(), null, "KycRequest", "req-1", "kyc_approved",
            "Verified", "corr-1", "{\"kycTier\":\"Basic\"}", "{\"kycTier\":\"Verified\"}", DateTimeOffset.UtcNow));

        using var app = CreateApp(store);
        using var client = app.CreateClient();

        // Admin-only route
        await AssertRoleAccessAsync(client, "/api/admin/billers",
            allowedRoles: ["Admin"],
            forbiddenRoles: ["Customer", "Agent", "Support", "Auditor"]);

        // Support-only route
        await AssertRoleAccessAsync(client, "/api/support/kyc-requests",
            allowedRoles: ["Support"],
            forbiddenRoles: ["Customer", "Agent", "Admin", "Auditor"]);

        // Support or Admin route
        await AssertRoleAccessAsync(client, "/api/support/payments/PL-SUP-001",
            allowedRoles: ["Support", "Admin"],
            forbiddenRoles: ["Customer", "Agent", "Auditor"]);

        // Auditor or Admin route
        await AssertRoleAccessAsync(client, "/api/audit/events",
            allowedRoles: ["Auditor", "Admin"],
            forbiddenRoles: ["Customer", "Agent", "Support"]);

        // Customer or Agent routes reject staff roles
        await AssertRoleAccessAsync(client, "/api/payments",
            allowedRoles: ["Customer", "Agent"],
            forbiddenRoles: ["Support", "Admin", "Auditor"]);
    }

    [PostgresFact]
    public async Task PostgresResourceAuthorizationEnforcesOwnershipAndPrivilegedRoles()
    {
        using var app = CreatePostgresApp();
        using var client = app.CreateClient();

        var ownerA = Guid.NewGuid();
        var ownerB = Guid.NewGuid();
        var walletA = Guid.NewGuid();
        var walletB = Guid.NewGuid();
        var paymentRefA = $"PL-PG-{Guid.NewGuid():N}"[..16];
        var paymentRefB = $"PL-PG-{Guid.NewGuid():N}"[..16];

        await using (var conn = new NpgsqlConnection(Environment.GetEnvironmentVariable("PAYLINK_TEST_DB_OWNER")))
        {
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand("""
                INSERT INTO users ("Id", "Name", "NormalizedPhone", "NormalizedEmail", "PasswordHash", "Role", "KycLevel", "Status", "CreatedAt")
                VALUES
                    (@u1, 'Owner A', @p1, @e1, 'hash', 'Customer', 'Basic', 'Active', now()),
                    (@u2, 'Owner B', @p2, @e2, 'hash', 'Customer', 'Basic', 'Active', now());
                INSERT INTO wallets ("Id", "OwnerId", "Currency", "CreatedAt")
                VALUES
                    (@w1, @u1, 'EGP', now()),
                    (@w2, @u2, 'EGP', now());
                INSERT INTO payments ("Id", "Reference", "PayerId", "FundingWalletId", "Channel", "State", "Version", "BusinessDate", "CreatedAt", "Principal", "Fee", "Total", "Commission")
                VALUES
                    (@pay1, @ref1, @u1, @w1, 'Direct', 'Completed', 1, CURRENT_DATE, now(), 100.00, 2.50, 102.50, 0.00),
                    (@pay2, @ref2, @u2, @w2, 'Direct', 'Completed', 1, CURRENT_DATE, now(), 200.00, 2.50, 202.50, 0.00);
                """, conn);
            cmd.Parameters.AddWithValue("u1", ownerA);
            cmd.Parameters.AddWithValue("u2", ownerB);
            cmd.Parameters.AddWithValue("p1", $"+2010{Random.Shared.Next(10_000_000, 99_999_999)}");
            cmd.Parameters.AddWithValue("p2", $"+2011{Random.Shared.Next(10_000_000, 99_999_999)}");
            cmd.Parameters.AddWithValue("e1", $"a-{ownerA:N}@example.com");
            cmd.Parameters.AddWithValue("e2", $"b-{ownerB:N}@example.com");
            cmd.Parameters.AddWithValue("w1", walletA);
            cmd.Parameters.AddWithValue("w2", walletB);
            cmd.Parameters.AddWithValue("pay1", Guid.NewGuid());
            cmd.Parameters.AddWithValue("pay2", Guid.NewGuid());
            cmd.Parameters.AddWithValue("ref1", paymentRefA);
            cmd.Parameters.AddWithValue("ref2", paymentRefB);
            await cmd.ExecuteNonQueryAsync();
        }

        client.DefaultRequestHeaders.Authorization = Bearer(ownerA, "Customer");
        using var ownPayment = await client.GetAsync($"/api/payments/{paymentRefA}");
        Assert.Equal(HttpStatusCode.OK, ownPayment.StatusCode);

        using var otherPayment = await client.GetAsync($"/api/payments/{paymentRefB}");
        Assert.Equal(HttpStatusCode.Forbidden, otherPayment.StatusCode);

        using var otherLedger = await client.GetAsync($"/api/wallets/{walletB}/ledger");
        Assert.Equal(HttpStatusCode.Forbidden, otherLedger.StatusCode);

        client.DefaultRequestHeaders.Authorization = Bearer(Guid.NewGuid(), "Support");
        using var supportRead = await client.GetAsync($"/api/support/payments/{paymentRefB}");
        Assert.Equal(HttpStatusCode.OK, supportRead.StatusCode);
    }

    private static async Task AssertRoleAccessAsync(
        HttpClient client,
        string path,
        string[] allowedRoles,
        string[] forbiddenRoles)
    {
        foreach (var role in allowedRoles)
        {
            client.DefaultRequestHeaders.Authorization = Bearer(Guid.NewGuid(), role);
            using var response = await client.GetAsync(path);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        foreach (var role in forbiddenRoles)
        {
            client.DefaultRequestHeaders.Authorization = Bearer(Guid.NewGuid(), role);
            using var response = await client.GetAsync(path);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        }
    }

    private static AuthenticationHeaderValue Bearer(Guid userId, string role, DateTime? expiresAt = null)
    {
        var credentials = new SigningCredentials(
            new SymmetricSecurityKey(Encoding.UTF8.GetBytes(Key)),
            SecurityAlgorithms.HmacSha256);
        var now = DateTime.UtcNow;
        var expires = expiresAt ?? now.AddMinutes(5);
        var notBefore = expires <= now ? expires.AddMinutes(-5) : now;

        var token = new JwtSecurityToken(
            Issuer,
            Audience,
            [new Claim("sub", userId.ToString()), new Claim("role", role)],
            notBefore: notBefore,
            expires: expires,
            signingCredentials: credentials);
        return new AuthenticationHeaderValue("Bearer", new JwtSecurityTokenHandler().WriteToken(token));
    }

    private static WebApplicationFactory<WalletsController> CreateApp(InMemoryResourceStore store) =>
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
                services.RemoveAll<IBillerCatalog>();
                services.RemoveAll<IKycUpgradeStore>();
                services.AddSingleton<IWalletReadStore>(store);
                services.AddSingleton<IPaymentReadStore>(store);
                services.AddSingleton<IAuditReadStore>(store);
                services.AddSingleton<IBillerCatalog>(new StubBillerCatalog());
                services.AddSingleton<IKycUpgradeStore>(new StubKycStore());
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

    private sealed class StubBillerCatalog : IBillerCatalog
    {
        public Task<IReadOnlyList<CatalogBiller>> ListBillersAsync(bool includeDisabled, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<CatalogBiller>>([]);

        public Task<IReadOnlyList<CatalogService>?> ListServicesAsync(string biller, bool includeDisabled, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<CatalogService>?>(null);

        public Task<CatalogWriteResult> SaveBillerAsync(CatalogBiller biller, long? expectedVersion, string actor, CancellationToken cancellationToken) =>
            Task.FromResult(CatalogWriteResult.Saved);

        public Task<CatalogWriteResult> SaveServiceAsync(CatalogService service, long? expectedVersion, string actor, CancellationToken cancellationToken) =>
            Task.FromResult(CatalogWriteResult.Saved);
    }

    private sealed class StubKycStore : IKycUpgradeStore
    {
        public Task<CustomerKycState?> GetCustomerKycStateAsync(Guid userId, CancellationToken cancellationToken) =>
            Task.FromResult<CustomerKycState?>(null);

        public Task<KycRequestCreationOutcome> CreateRequestAsync(
            Domain.Accounts.KycUpgradeRequest request,
            CancellationToken cancellationToken) =>
            Task.FromResult(KycRequestCreationOutcome.Created);

        public Task<IReadOnlyList<PendingKycRequestItem>> ListPendingRequestsAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<PendingKycRequestItem>>([]);

        public Task<KycRequestDecisionTarget?> FindRequestByIdAsync(Guid requestId, CancellationToken cancellationToken) =>
            Task.FromResult<KycRequestDecisionTarget?>(null);

        public Task<KycDecisionSaveOutcome> SaveDecisionAsync(
            Domain.Accounts.KycUpgradeRequest request,
            Domain.Accounts.KycTier resultingTier,
            KycAuditEntry audit,
            CancellationToken cancellationToken) =>
            Task.FromResult(KycDecisionSaveOutcome.Saved);
    }

    private sealed class InMemoryResourceStore : IWalletReadStore, IPaymentReadStore, IAuditReadStore
    {
        private readonly Dictionary<Guid, WalletSummary> wallets = new();
        private readonly Dictionary<Guid, IReadOnlyList<LedgerEntryView>> ledgerByWallet = new();
        private readonly List<PaymentSummaryView> payments = [];
        private readonly List<AuditEventView> audits = [];

        public void SeedWallet(WalletSummary wallet) => wallets[wallet.WalletId] = wallet;

        public void SeedLedger(Guid walletId, IReadOnlyList<LedgerEntryView> entries) => ledgerByWallet[walletId] = entries;

        public void SeedPayment(PaymentSummaryView payment) => payments.Add(payment);

        public void SeedAudit(AuditEventView audit) => audits.Add(audit);

        public Task<WalletSummary?> GetWalletByOwnerAsync(Guid ownerId, CancellationToken cancellationToken) =>
            Task.FromResult(wallets.Values.FirstOrDefault(w => w.OwnerId == ownerId));

        public Task<WalletSummary?> GetWalletByIdAsync(Guid walletId, CancellationToken cancellationToken) =>
            Task.FromResult(wallets.GetValueOrDefault(walletId));

        public Task<IReadOnlyList<LedgerEntryView>> ListLedgerEntriesByWalletAsync(
            Guid walletId,
            CancellationToken cancellationToken) =>
            Task.FromResult(ledgerByWallet.GetValueOrDefault(walletId) ?? []);

        public Task<LedgerEntriesPage> ListLedgerEntriesPageAsync(
            Guid walletId,
            LedgerCursor? afterCursor,
            int limit,
            CancellationToken cancellationToken)
        {
            var ordered = (ledgerByWallet.GetValueOrDefault(walletId) ?? [])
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

        public Task<IReadOnlyList<PaymentSummaryView>> ListPaymentsByOwnerAsync(
            Guid ownerId,
            CancellationToken cancellationToken, int limit, Guid? after) =>
            Task.FromResult<IReadOnlyList<PaymentSummaryView>>(
                payments.Where(p => p.OwnerId == ownerId).OrderBy(p => p.CreatedAt).ToArray());

        public Task<PaymentSummaryView?> GetPaymentByReferenceAsync(
            string reference,
            CancellationToken cancellationToken) =>
            Task.FromResult(payments.SingleOrDefault(p => p.Reference == reference));

        public Task<IReadOnlyList<AuditEventView>> ListAuditEventsAsync(
            int limit,
            CancellationToken cancellationToken, AuditFilter? filter = null) =>
            Task.FromResult<IReadOnlyList<AuditEventView>>(
                audits.OrderByDescending(a => a.AtUtc).Take(limit).ToArray());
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
