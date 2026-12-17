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
using PayLink.Domain.Accounts;
using Xunit;

namespace PayLink.Integration.Tests;

public sealed class AgentProvisioningApiTests
{
    private const string Issuer = "paylink-agent-provisioning-tests";
    private const string Audience = "paylink-test-api";
    private const string Key = "integration-test-only-paylink-agent-signing-key";

    [Fact]
    public async Task AdminProvisionsVerifiedAgentWithEmptyEgpFloatWalletAndAuditRecord()
    {
        var store = new InMemoryAgentProvisioningStore();
        using var app = CreateApp(store);
        using var client = app.CreateClient();

        var adminId = Guid.NewGuid();
        client.DefaultRequestHeaders.Authorization = Bearer(adminId, "Admin");

        using var response = await client.PostAsJsonAsync("/api/admin/agents", new
        {
            name = "  Nile Retail Shop  ",
            email = "  Agent.Shop@Example.COM ",
            phone = "010 5555 6666",
            password = "AgentStrongPassword123!"
        });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        var agentUserId = body.GetProperty("userId").GetGuid();
        var walletId = body.GetProperty("wallet").GetProperty("walletId").GetGuid();

        Assert.NotEqual(Guid.Empty, agentUserId);
        Assert.NotEqual(Guid.Empty, walletId);
        Assert.Equal("Nile Retail Shop", body.GetProperty("name").GetString());
        Assert.Equal("agent.shop@example.com", body.GetProperty("email").GetString());
        Assert.Equal("+201055556666", body.GetProperty("phone").GetString());
        Assert.Equal("Agent", body.GetProperty("role").GetString());
        Assert.Equal("Verified", body.GetProperty("kycLevel").GetString());
        Assert.Equal("Active", body.GetProperty("status").GetString());
        Assert.Equal("EGP", body.GetProperty("wallet").GetProperty("currency").GetString());
        Assert.Equal("0.00", body.GetProperty("wallet").GetProperty("availableBalance").GetString());
        Assert.Equal("0.00", body.GetProperty("wallet").GetProperty("heldBalance").GetString());

        Assert.False(body.TryGetProperty("password", out _));
        Assert.False(body.TryGetProperty("passwordHash", out _));

        var audit = Assert.Single(store.Audits);
        Assert.Equal(adminId, audit.ActorUserId);
        Assert.Equal("agent_provisioned", audit.Action);
        Assert.Equal("AgentAccount", audit.EntityType);
        Assert.Equal(agentUserId.ToString(), audit.EntityRef);
        Assert.Equal(walletId, audit.WalletId);
        Assert.DoesNotContain("AgentStrongPassword123!", audit.MaskedEmail, StringComparison.Ordinal);
        Assert.DoesNotContain("01055556666", audit.MaskedPhone, StringComparison.Ordinal);

        // Provisioned agent can authenticate and inspect their empty EGP float wallet.
        client.DefaultRequestHeaders.Authorization = null;
        using var login = await client.PostAsJsonAsync("/api/auth/login", new
        {
            identifier = "+201055556666",
            password = "AgentStrongPassword123!"
        });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var tokens = await login.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Agent", tokens.GetProperty("role").GetString());
        Assert.Equal("Verified", tokens.GetProperty("kycTier").GetString());
        Assert.Equal("Active", tokens.GetProperty("status").GetString());

        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", tokens.GetProperty("accessToken").GetString());
        using var walletResponse = await client.GetAsync("/api/wallets/me");
        Assert.Equal(HttpStatusCode.OK, walletResponse.StatusCode);
        var walletBody = await walletResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(walletId, walletBody.GetProperty("walletId").GetGuid());
        Assert.Equal(agentUserId, walletBody.GetProperty("ownerId").GetGuid());
        Assert.Equal("EGP", walletBody.GetProperty("currency").GetString());
        Assert.Equal("0.00", walletBody.GetProperty("availableBalance").GetString());
        Assert.Equal("0.00", walletBody.GetProperty("heldBalance").GetString());
    }

    [Fact]
    public async Task UnauthenticatedReturns401AndNonAdminRolesReturn403()
    {
        var store = new InMemoryAgentProvisioningStore();
        using var app = CreateApp(store);
        using var client = app.CreateClient();

        var payload = new
        {
            name = "Unauthorized Shop",
            email = "unauth.shop@example.com",
            phone = "01112345678",
            password = "StrongPassword123!"
        };

        using var anonymous = await client.PostAsJsonAsync("/api/admin/agents", payload);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);

        foreach (var role in new[] { "Customer", "Agent", "Support", "Auditor" })
        {
            client.DefaultRequestHeaders.Authorization = Bearer(Guid.NewGuid(), role);
            using var forbidden = await client.PostAsJsonAsync("/api/admin/agents", payload);
            Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        }

        Assert.Empty(store.Agents);
        Assert.Empty(store.Audits);
    }

    [Fact]
    public async Task DuplicateNormalizedPhoneOrEmailReturns409AndInvalidFieldsReturn400()
    {
        var store = new InMemoryAgentProvisioningStore();
        using var app = CreateApp(store);
        using var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = Bearer(Guid.NewGuid(), "Admin");

        using var initial = await client.PostAsJsonAsync("/api/admin/agents", new
        {
            name = "First Agent",
            email = "agent.one@example.com",
            phone = "01098765432",
            password = "StrongPassword123!"
        });
        Assert.Equal(HttpStatusCode.Created, initial.StatusCode);

        using var duplicatePhone = await client.PostAsJsonAsync("/api/admin/agents", new
        {
            name = "Second Agent",
            email = "agent.two@example.com",
            phone = "00201098765432",
            password = "StrongPassword123!"
        });
        Assert.Equal(HttpStatusCode.Conflict, duplicatePhone.StatusCode);
        var dupPhoneProblem = await duplicatePhone.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("duplicate_phone", dupPhoneProblem.GetProperty("code").GetString());

        using var duplicateEmail = await client.PostAsJsonAsync("/api/admin/agents", new
        {
            name = "Third Agent",
            email = "AGENT.ONE@EXAMPLE.COM",
            phone = "01298765432",
            password = "StrongPassword123!"
        });
        Assert.Equal(HttpStatusCode.Conflict, duplicateEmail.StatusCode);
        var dupEmailProblem = await duplicateEmail.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("duplicate_email", dupEmailProblem.GetProperty("code").GetString());

        using var invalidInput = await client.PostAsJsonAsync("/api/admin/agents", new
        {
            name = "",
            email = "not-an-email",
            phone = "0223456789",
            password = "short"
        });
        Assert.Equal(HttpStatusCode.BadRequest, invalidInput.StatusCode);

        Assert.Single(store.Agents);
        Assert.Single(store.Audits);
    }

    [Fact]
    public async Task OpenApiDocumentIncludesAdminAgentsEndpoint()
    {
        var store = new InMemoryAgentProvisioningStore();
        using var app = CreateApp(store);
        using var client = app.CreateClient();

        using var response = await client.GetAsync("/openapi/v1.json");
        response.EnsureSuccessStatusCode();
        var openApi = await response.Content.ReadFromJsonAsync<JsonElement>();
        var paths = openApi.GetProperty("paths");

        Assert.True(paths.TryGetProperty("/api/admin/agents", out var agentsPath));
        Assert.True(agentsPath.TryGetProperty("post", out _));
    }

    [PostgresFact]
    public async Task PostgresAdminProvisionsVerifiedAgentAndPersistsFloatAndAudit()
    {
        using var app = CreatePostgresApp();
        using var client = app.CreateClient();

        var suffix = Guid.NewGuid().ToString("N")[..8];
        var subscriber = $"15{Random.Shared.Next(10_000_000, 99_999_999)}";
        var phone = $"0{subscriber}";
        var email = $"pg-agent-{suffix}@example.com";

        var adminId = Guid.NewGuid();
        await using (var ownerConn = new NpgsqlConnection(Environment.GetEnvironmentVariable("PAYLINK_TEST_DB_OWNER")))
        {
            await ownerConn.OpenAsync();
            await using var insertAdmin = new NpgsqlCommand("""
                INSERT INTO users ("Id", "Name", "NormalizedPhone", "NormalizedEmail", "PasswordHash", "Role", "KycLevel", "Status", "CreatedAt")
                VALUES (@id, 'Platform Admin', @phone, @email, 'hash', 'Admin', 'Verified', 'Active', now())
                """, ownerConn);
            insertAdmin.Parameters.AddWithValue("id", adminId);
            insertAdmin.Parameters.AddWithValue("phone", $"+2011{Random.Shared.Next(10_000_000, 99_999_999)}");
            insertAdmin.Parameters.AddWithValue("email", $"admin-{suffix}@example.com");
            await insertAdmin.ExecuteNonQueryAsync();
        }

        // Unauthenticated and non-admin checks
        using var unauth = await client.PostAsJsonAsync("/api/admin/agents", new
        {
            name = "Shop",
            email,
            phone,
            password = "StrongPassword123!"
        });
        Assert.Equal(HttpStatusCode.Unauthorized, unauth.StatusCode);

        client.DefaultRequestHeaders.Authorization = Bearer(Guid.NewGuid(), "Customer");
        using var nonAdmin = await client.PostAsJsonAsync("/api/admin/agents", new
        {
            name = "Shop",
            email,
            phone,
            password = "StrongPassword123!"
        });
        Assert.Equal(HttpStatusCode.Forbidden, nonAdmin.StatusCode);

        // Admin provisions verified agent
        client.DefaultRequestHeaders.Authorization = Bearer(adminId, "Admin");
        using var created = await client.PostAsJsonAsync("/api/admin/agents", new
        {
            name = "PG Synthetic Agent",
            email,
            phone,
            password = "StrongPassword123!"
        });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var createdBody = await created.Content.ReadFromJsonAsync<JsonElement>();
        var agentId = createdBody.GetProperty("userId").GetGuid();
        var walletId = createdBody.GetProperty("wallet").GetProperty("walletId").GetGuid();

        // Duplicate normalized phone returns 409
        using var duplicate = await client.PostAsJsonAsync("/api/admin/agents", new
        {
            name = "Duplicate Agent",
            email = $"other-{suffix}@example.com",
            phone = $"+20{subscriber}",
            password = "StrongPassword123!"
        });
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);

        // Agent logs in and reads empty EGP float wallet
        client.DefaultRequestHeaders.Authorization = null;
        using var login = await client.PostAsJsonAsync("/api/auth/login", new
        {
            identifier = phone,
            password = "StrongPassword123!"
        });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var loginBody = await login.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Agent", loginBody.GetProperty("role").GetString());
        Assert.Equal("Verified", loginBody.GetProperty("kycTier").GetString());

        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", loginBody.GetProperty("accessToken").GetString());
        using var myWallet = await client.GetAsync("/api/wallets/me");
        Assert.Equal(HttpStatusCode.OK, myWallet.StatusCode);
        var walletJson = await myWallet.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(walletId, walletJson.GetProperty("walletId").GetGuid());
        Assert.Equal("0.00", walletJson.GetProperty("availableBalance").GetString());

        await using var verifyConn = new NpgsqlConnection(Environment.GetEnvironmentVariable("PAYLINK_TEST_DB_OWNER"));
        await verifyConn.OpenAsync();
        await using var cmd = new NpgsqlCommand("""
            SELECT
                (SELECT "Role" FROM users WHERE "Id" = @agentId),
                (SELECT "KycLevel" FROM users WHERE "Id" = @agentId),
                (SELECT "Currency" FROM wallets WHERE "Id" = @walletId AND "OwnerId" = @agentId),
                (SELECT count(*) FROM audit_logs WHERE "ActorUserId" = @adminId AND "Action" = 'agent_provisioned' AND "EntityRef" = @agentRef)
            """, verifyConn);
        cmd.Parameters.AddWithValue("agentId", agentId);
        cmd.Parameters.AddWithValue("walletId", walletId);
        cmd.Parameters.AddWithValue("adminId", adminId);
        cmd.Parameters.AddWithValue("agentRef", agentId.ToString());

        await using var reader = await cmd.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal("Agent", reader.GetString(0));
        Assert.Equal("Verified", reader.GetString(1));
        Assert.Equal("EGP", reader.GetString(2));
        Assert.Equal(1L, reader.GetInt64(3));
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

    private static WebApplicationFactory<AdminAgentsController> CreateApp(InMemoryAgentProvisioningStore store) =>
        new WebApplicationFactory<AdminAgentsController>().WithWebHostBuilder(host =>
        {
            host.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Authentication:Issuer"] = Issuer,
                    ["Authentication:Audience"] = Audience,
                    ["Authentication:SigningKey"] = Key,
                    ["Notifications:EnableBackgroundWorker"] = "false",
                    ["Outbox:EnablePublisherWorker"] = "false",
                    ["RabbitMq:Enabled"] = "false",
                    ["Database:Host"] = "127.0.0.1",
                    ["Database:Password"] = "unused"
                }));
            host.ConfigureServices(services =>
            {
                services.RemoveAll<IAccountRegistrationStore>();
                services.RemoveAll<IAgentProvisioningStore>();
                services.RemoveAll<IAuthSessionStore>();
                services.RemoveAll<IWalletReadStore>();
                services.RemoveAll<IBillerCatalog>();

                services.AddSingleton<IAccountRegistrationStore>(store);
                services.AddSingleton<IAgentProvisioningStore>(store);
                services.AddSingleton<IAuthSessionStore>(store);
                services.AddSingleton<IWalletReadStore>(store);
                services.AddSingleton<IBillerCatalog>(new StubBillerCatalog());
            });
        });

    private static WebApplicationFactory<AdminAgentsController> CreatePostgresApp() =>
        new WebApplicationFactory<AdminAgentsController>().WithWebHostBuilder(host =>
            host.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Authentication:Issuer"] = Issuer,
                    ["Authentication:Audience"] = Audience,
                    ["Authentication:SigningKey"] = Key,
                    ["Notifications:EnableBackgroundWorker"] = "false",
                    ["Outbox:EnablePublisherWorker"] = "false",
                    ["RabbitMq:Enabled"] = "false",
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

    private sealed class InMemoryAgentProvisioningStore :
        IAccountRegistrationStore,
        IAgentProvisioningStore,
        IAuthSessionStore,
        IWalletReadStore
    {
        private readonly object gate = new();
        private readonly Dictionary<Guid, UserAccountRecord> usersById = new();
        private readonly Dictionary<string, UserAccountRecord> usersByEmail = new(StringComparer.Ordinal);
        private readonly Dictionary<string, UserAccountRecord> usersByPhone = new(StringComparer.Ordinal);
        private readonly Dictionary<Guid, WalletSummary> walletsByOwner = new();
        private readonly Dictionary<Guid, WalletSummary> walletsById = new();
        private readonly Dictionary<Guid, StoredFamily> familiesById = new();
        private readonly Dictionary<string, Guid> familyIdByRefreshHash = new(StringComparer.Ordinal);
        private readonly Dictionary<SessionFamily, long> loadedVersions = new(ReferenceEqualityComparer.Instance);
        private readonly List<AgentProvisioningAuditEntry> audits = [];

        public IReadOnlyList<UserAccountRecord> Agents
        {
            get
            {
                lock (gate)
                {
                    return usersById.Values.Where(user => user.Role == AccountRole.Agent).ToArray();
                }
            }
        }

        public IReadOnlyList<AgentProvisioningAuditEntry> Audits
        {
            get
            {
                lock (gate)
                {
                    return [.. audits];
                }
            }
        }

        public Task<AccountRegistrationOutcome> CreateCustomerWithWalletAsync(
            NewCustomerAccount account,
            CancellationToken cancellationToken) =>
            AddAccountAsync(
                account.UserId, account.WalletId, account.Name, account.Email, account.Phone,
                account.PasswordHash, account.Role, account.KycTier, account.Status,
                account.Currency, account.CreatedAt, audit: null);

        public Task<AccountRegistrationOutcome> CreateAgentWithFloatAndAuditAsync(
            NewAgentAccount account,
            AgentProvisioningAuditEntry audit,
            CancellationToken cancellationToken) =>
            AddAccountAsync(
                account.UserId, account.WalletId, account.Name, account.Email, account.Phone,
                account.PasswordHash, account.Role, account.KycTier, account.Status,
                account.Currency, account.CreatedAt, audit);

        private Task<AccountRegistrationOutcome> AddAccountAsync(
            Guid userId,
            Guid walletId,
            string name,
            EmailAddress email,
            PhoneNumber phone,
            string passwordHash,
            AccountRole role,
            KycTier kycTier,
            AccountStatus status,
            string currency,
            DateTimeOffset createdAt,
            AgentProvisioningAuditEntry? audit)
        {
            lock (gate)
            {
                if (usersByPhone.ContainsKey(phone.Value))
                {
                    return Task.FromResult(AccountRegistrationOutcome.DuplicatePhone);
                }

                if (usersByEmail.ContainsKey(email.Value))
                {
                    return Task.FromResult(AccountRegistrationOutcome.DuplicateEmail);
                }

                var user = new UserAccountRecord(
                    userId, name, email, phone, passwordHash, role, kycTier, status);
                var wallet = new WalletSummary(
                    walletId, userId, currency, 0.00m, 0.00m, createdAt);

                usersById[user.Id] = user;
                usersByEmail[user.Email.Value] = user;
                usersByPhone[user.Phone.Value] = user;
                walletsByOwner[user.Id] = wallet;
                walletsById[wallet.WalletId] = wallet;
                if (audit is not null)
                {
                    audits.Add(audit);
                }

                return Task.FromResult(AccountRegistrationOutcome.Created);
            }
        }

        public Task<UserAccountRecord?> FindUserByEmailAsync(EmailAddress email, CancellationToken cancellationToken)
        {
            lock (gate)
            {
                return Task.FromResult(usersByEmail.GetValueOrDefault(email.Value));
            }
        }

        public Task<UserAccountRecord?> FindUserByPhoneAsync(PhoneNumber phone, CancellationToken cancellationToken)
        {
            lock (gate)
            {
                return Task.FromResult(usersByPhone.GetValueOrDefault(phone.Value));
            }
        }

        public Task CreateSessionFamilyAsync(SessionFamily family, CancellationToken cancellationToken)
        {
            lock (gate)
            {
                var snapshot = CloneFamily(family);
                familiesById[family.Id] = new StoredFamily(snapshot, 1);
                foreach (var session in snapshot.Sessions)
                {
                    familyIdByRefreshHash[session.RefreshTokenHash] = family.Id;
                }

                return Task.CompletedTask;
            }
        }

        public Task<SessionFamilyLookup?> FindSessionFamilyByRefreshHashAsync(
            string refreshTokenHash,
            CancellationToken cancellationToken)
        {
            lock (gate)
            {
                if (!familyIdByRefreshHash.TryGetValue(refreshTokenHash, out var familyId)
                    || !familiesById.TryGetValue(familyId, out var stored))
                {
                    return Task.FromResult<SessionFamilyLookup?>(null);
                }

                var matched = stored.Family.Sessions.Single(s => s.RefreshTokenHash == refreshTokenHash);
                var user = usersById[stored.Family.UserId];
                return Task.FromResult<SessionFamilyLookup?>(
                    new SessionFamilyLookup(CloneFamily(stored.Family, stored.Version), matched.Id, user));
            }
        }

        public Task<SessionFamilyLookup?> FindSessionFamilyByIdAsync(Guid familyId, CancellationToken cancellationToken)
        {
            lock (gate)
            {
                if (!familiesById.TryGetValue(familyId, out var stored))
                {
                    return Task.FromResult<SessionFamilyLookup?>(null);
                }

                var user = usersById[stored.Family.UserId];
                return Task.FromResult<SessionFamilyLookup?>(
                    new SessionFamilyLookup(CloneFamily(stored.Family, stored.Version), Guid.Empty, user));
            }
        }

        public Task<SessionSaveOutcome> SaveSessionFamilyAsync(SessionFamily family, CancellationToken cancellationToken)
        {
            lock (gate)
            {
                if (!familiesById.TryGetValue(family.Id, out var stored))
                {
                    return Task.FromResult(SessionSaveOutcome.ConcurrencyConflict);
                }

                var loadedVersion = loadedVersions.TryGetValue(family, out var version) ? version : -1;
                if (loadedVersion != stored.Version)
                {
                    return Task.FromResult(SessionSaveOutcome.ConcurrencyConflict);
                }

                var updated = CloneFamily(family);
                familiesById[family.Id] = new StoredFamily(updated, stored.Version + 1);
                foreach (var session in updated.Sessions)
                {
                    familyIdByRefreshHash[session.RefreshTokenHash] = family.Id;
                }

                return Task.FromResult(SessionSaveOutcome.Saved);
            }
        }

        public Task<WalletSummary?> GetWalletByOwnerAsync(Guid ownerId, CancellationToken cancellationToken)
        {
            lock (gate)
            {
                return Task.FromResult(walletsByOwner.GetValueOrDefault(ownerId));
            }
        }

        public Task<WalletSummary?> GetWalletByIdAsync(Guid walletId, CancellationToken cancellationToken)
        {
            lock (gate)
            {
                return Task.FromResult(walletsById.GetValueOrDefault(walletId));
            }
        }

        public Task<IReadOnlyList<LedgerEntryView>> ListLedgerEntriesByWalletAsync(
            Guid walletId,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<LedgerEntryView>>([]);

        public Task<LedgerEntriesPage> ListLedgerEntriesPageAsync(
            Guid walletId,
            LedgerCursor? afterCursor,
            int limit,
            CancellationToken cancellationToken) =>
            Task.FromResult(new LedgerEntriesPage([], null, false));

        private SessionFamily CloneFamily(SessionFamily source, long? trackVersion = null)
        {
            var copy = new SessionFamily(
                source.Id,
                source.UserId,
                source.CreatedAt,
                source.RevokedAt,
                source.RevocationReason,
                source.Sessions.Select(s => new RefreshSession(
                    s.Id,
                    s.FamilyId,
                    s.UserId,
                    s.RefreshTokenHash,
                    s.CreatedAt,
                    s.ExpiresAt,
                    s.RetiredAt,
                    s.RevokedAt,
                    s.ReplacedBySessionId)));

            if (trackVersion is { } version)
            {
                loadedVersions[copy] = version;
            }

            return copy;
        }

        private sealed record StoredFamily(SessionFamily Family, long Version);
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
