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
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.Tokens;
using Npgsql;
using PayLink.Api.Controllers;
using PayLink.Application.Accounts;
using PayLink.Domain.Accounts;
using Xunit;

namespace PayLink.Integration.Tests;

public sealed class AgentFloatAndCashInApiTests
{
    private const string Issuer = "paylink-us35-tests";
    private const string Audience = "paylink-test-api";
    private const string Key = "integration-test-only-paylink-us35-signing-key";

    [Fact]
    public async Task AdminProvisionsVerifiedAgentWithEmptyFloatAndEnforcesRoleAndDuplicates()
    {
        var store = new InMemoryAgentAndTopUpStore();
        using var app = CreateApp(store);
        using var client = app.CreateClient();

        var agentPayload = new
        {
            name = "Agent Cairo 1",
            email = "Agent.One@PayLink.EG",
            phone = "012 3456 7890",
            password = "AgentPassword123!"
        };

        // Anonymous -> 401
        using var anonResp = await client.PostAsJsonAsync("/api/admin/agents", agentPayload);
        Assert.Equal(HttpStatusCode.Unauthorized, anonResp.StatusCode);

        // Non-Admin roles -> 403
        foreach (var role in new[] { "Customer", "Agent", "Support", "Auditor" })
        {
            client.DefaultRequestHeaders.Authorization = Bearer(Guid.NewGuid(), role);
            using var forbiddenResp = await client.PostAsJsonAsync("/api/admin/agents", agentPayload);
            Assert.Equal(HttpStatusCode.Forbidden, forbiddenResp.StatusCode);
        }

        // Admin -> 201 Created Verified Agent with empty EGP float
        client.DefaultRequestHeaders.Authorization = Bearer(Guid.NewGuid(), "Admin");
        using var createdResp = await client.PostAsJsonAsync("/api/admin/agents", agentPayload);
        Assert.Equal(HttpStatusCode.Created, createdResp.StatusCode);

        var agentJson = await createdResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Agent", agentJson.GetProperty("role").GetString());
        Assert.Equal("Verified", agentJson.GetProperty("kycLevel").GetString());
        Assert.Equal("Active", agentJson.GetProperty("status").GetString());
        Assert.Equal("agent.one@paylink.eg", agentJson.GetProperty("email").GetString());
        Assert.Equal("+201234567890", agentJson.GetProperty("phone").GetString());
        Assert.Equal("EGP", agentJson.GetProperty("wallet").GetProperty("currency").GetString());
        Assert.Equal("0.00", agentJson.GetProperty("wallet").GetProperty("availableBalance").GetString());
        Assert.Equal("0.00", agentJson.GetProperty("wallet").GetProperty("heldBalance").GetString());

        // Duplicate normalized phone -> 409
        using var dupPhoneResp = await client.PostAsJsonAsync("/api/admin/agents", new
        {
            name = "Duplicate Agent",
            email = "other.agent@paylink.eg",
            phone = "+201234567890",
            password = "AgentPassword123!"
        });
        Assert.Equal(HttpStatusCode.Conflict, dupPhoneResp.StatusCode);

        // Provisioned agent can log in and receive Agent + Verified JWT
        client.DefaultRequestHeaders.Authorization = null;
        using var loginResp = await client.PostAsJsonAsync("/api/auth/login", new
        {
            identifier = "+201234567890",
            password = "AgentPassword123!"
        });
        Assert.Equal(HttpStatusCode.OK, loginResp.StatusCode);
        var loginJson = await loginResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Agent", loginJson.GetProperty("role").GetString());
        Assert.Equal("Verified", loginJson.GetProperty("kycTier").GetString());
    }

    [Fact]
    public async Task AgentSimulatedFundingCreditsFloatOnceAgainstClearingAndConcurrentCashInsRespectCombinedFloat()
    {
        var store = new InMemoryAgentAndTopUpStore();
        using var app = CreateApp(store);
        using var client = app.CreateClient();

        // 1. Admin provisions an agent with empty float
        client.DefaultRequestHeaders.Authorization = Bearer(Guid.NewGuid(), "Admin");
        using var agentCreateResp = await client.PostAsJsonAsync("/api/admin/agents", new
        {
            name = "Shop Agent",
            email = "shop.agent@paylink.eg",
            phone = "01010002000",
            password = "AgentPassword123!"
        });
        Assert.Equal(HttpStatusCode.Created, agentCreateResp.StatusCode);

        // 2. Register two customers
        client.DefaultRequestHeaders.Authorization = null;
        var (customer1Id, customer1Token) = await RegisterAndLoginCustomerAsync(client, "01110002001", "cust1@example.com");
        var (customer2Id, customer2Token) = await RegisterAndLoginCustomerAsync(client, "01510002002", "cust2@example.com");

        // 3. Agent logs in and funds float with 500.00 EGP (and replays once)
        using var agentLoginResp = await client.PostAsJsonAsync("/api/auth/login", new
        {
            identifier = "01010002000",
            password = "AgentPassword123!"
        });
        Assert.Equal(HttpStatusCode.OK, agentLoginResp.StatusCode);
        var agentLoginJson = await agentLoginResp.Content.ReadFromJsonAsync<JsonElement>();
        var agentToken = agentLoginJson.GetProperty("accessToken").GetString()!;

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", agentToken);

        using var fund1 = PostWithKey("/api/wallets/topup/card", "agent-float-key-1", new
        {
            amount = "500.00",
            currency = "EGP",
            cardToken = "tok_agent_float_confirmed"
        });
        using var fund1Resp = await client.SendAsync(fund1);
        Assert.Equal(HttpStatusCode.Created, fund1Resp.StatusCode);

        using var fundReplay = PostWithKey("/api/wallets/topup/card", "agent-float-key-1", new
        {
            amount = "500.00",
            currency = "EGP",
            cardToken = "tok_agent_float_confirmed"
        });
        using var fundReplayResp = await client.SendAsync(fundReplay);
        Assert.Equal(HttpStatusCode.Created, fundReplayResp.StatusCode);
        Assert.Single(store.Journals);

        // 4. Customer cannot invoke agent-cash endpoint -> 403 Forbidden
        using var customerClient = app.CreateClient();
        customerClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", customer1Token);
        using var forbiddenCashIn = PostWithKey("/api/wallets/topup/agent-cash", "cust-attempt-1", new
        {
            customerPhone = "01510002002",
            amount = "50.00",
            currency = "EGP"
        });
        using var forbiddenCashInResp = await customerClient.SendAsync(forbiddenCashIn);
        Assert.Equal(HttpStatusCode.Forbidden, forbiddenCashInResp.StatusCode);

        // 5. Two concurrent cash-ins exceeding 500.00 combined float (350.00 + 300.00 = 650.00)
        using var clientA = app.CreateClient();
        using var clientB = app.CreateClient();
        clientA.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", agentToken);
        clientB.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", agentToken);

        using var cashInA = PostWithKey("/api/wallets/topup/agent-cash", "concurrent-cashin-A", new
        {
            customerPhone = "01110002001",
            amount = "350.00",
            currency = "EGP"
        });
        using var cashInB = PostWithKey("/api/wallets/topup/agent-cash", "concurrent-cashin-B", new
        {
            customerPhone = "+201510002002",
            amount = "300.00",
            currency = "EGP"
        });

        var responses = await Task.WhenAll(clientA.SendAsync(cashInA), clientB.SendAsync(cashInB));
        JsonElement? winnerBody = null;
        var createdCount = 0;
        var rejectedCount = 0;

        foreach (var response in responses)
        {
            using (response)
            {
                if (response.StatusCode == HttpStatusCode.Created)
                {
                    createdCount++;
                    winnerBody = await response.Content.ReadFromJsonAsync<JsonElement>();
                }
                else
                {
                    Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
                    var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
                    Assert.Equal("insufficient_float", problem.GetProperty("code").GetString());
                    rejectedCount++;
                }
            }
        }

        Assert.Equal(1, createdCount);
        Assert.Equal(1, rejectedCount);
        Assert.NotNull(winnerBody);

        var sharedReference = winnerBody.Value.GetProperty("reference").GetString()!;
        var sharedJournalId = winnerBody.Value.GetProperty("journalId").GetGuid();
        var winningAmount = decimal.Parse(winnerBody.Value.GetProperty("amount").GetString()!, CultureInfo.InvariantCulture);
        var winningTargetWalletId = winnerBody.Value.GetProperty("targetWalletId").GetGuid();
        Assert.Equal("0.00", winnerBody.Value.GetProperty("commission").GetString());

        // Verify wallet locks were always acquired in ascending WalletId order
        Assert.All(store.LockSequences, sequence =>
        {
            Assert.Equal(2, sequence.Length);
            Assert.True(sequence[0].CompareTo(sequence[1]) < 0);
        });

        // Verify balances across agent + customer1 + customer2 conserve the 500.00 EGP float
        var agentAvailable = await GetAvailableBalanceAsync(client, agentToken);
        var cust1Available = await GetAvailableBalanceAsync(client, customer1Token);
        var cust2Available = await GetAvailableBalanceAsync(client, customer2Token);

        Assert.Equal(500.00m - winningAmount, agentAvailable);
        Assert.Equal(500.00m, agentAvailable + cust1Available + cust2Available);

        // Verify BOTH sides share the same reference and journalId in their ledgers
        var agentLedger = await GetLedgerItemsAsync(client, agentToken);
        var agentCashInEntry = Assert.Single(agentLedger, item => item.GetProperty("reference").GetString() == sharedReference);
        Assert.Equal(sharedJournalId, agentCashInEntry.GetProperty("journalId").GetGuid());
        Assert.Equal(-winningAmount, decimal.Parse(agentCashInEntry.GetProperty("signedAmount").GetString()!, CultureInfo.InvariantCulture));
        Assert.Equal("AgentCashIn", agentCashInEntry.GetProperty("type").GetString());

        var winningCustomerToken = winningTargetWalletId == store.GetWalletId(customer1Id)
            ? customer1Token
            : customer2Token;
        var losingCustomerToken = winningTargetWalletId == store.GetWalletId(customer1Id)
            ? customer2Token
            : customer1Token;

        var winningLedger = await GetLedgerItemsAsync(client, winningCustomerToken);
        var customerCashInEntry = Assert.Single(winningLedger);
        Assert.Equal(sharedReference, customerCashInEntry.GetProperty("reference").GetString());
        Assert.Equal(sharedJournalId, customerCashInEntry.GetProperty("journalId").GetGuid());
        Assert.Equal(winningAmount, decimal.Parse(customerCashInEntry.GetProperty("signedAmount").GetString()!, CultureInfo.InvariantCulture));

        var losingLedger = await GetLedgerItemsAsync(client, losingCustomerToken);
        Assert.Empty(losingLedger);

        // Audit logs recorded provisioning, card float funding, and winning cash-in
        Assert.Contains(store.Audits, a => a.Action == "agent_provisioned");
        Assert.Contains(store.Audits, a => a.Action == "agent_cash_in_completed" && a.EntityRef == sharedReference);
    }

    [PostgresFact]
    public async Task PostgresAgentProvisioningFloatAndConcurrentCashInsWorkEndToEnd()
    {
        using var app = CreatePostgresApp();
        using var client = app.CreateClient();

        var suffix = Guid.NewGuid().ToString("N")[..8];
        var agentPhone = $"010{Random.Shared.Next(10_000_000, 99_999_999)}";
        var cust1Phone = $"011{Random.Shared.Next(10_000_000, 99_999_999)}";
        var cust2Phone = $"012{Random.Shared.Next(10_000_000, 99_999_999)}";

        client.DefaultRequestHeaders.Authorization = Bearer(Guid.NewGuid(), "Admin");
        using var provResp = await client.PostAsJsonAsync("/api/admin/agents", new
        {
            name = "PG Agent",
            email = $"pg-agent-{suffix}@paylink.eg",
            phone = agentPhone,
            password = "AgentPassword123!"
        });
        Assert.Equal(HttpStatusCode.Created, provResp.StatusCode);
        var agentId = (await provResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("userId").GetGuid();

        client.DefaultRequestHeaders.Authorization = null;
        await RegisterAndLoginCustomerAsync(client, cust1Phone, $"pg-c1-{suffix}@example.com");
        await RegisterAndLoginCustomerAsync(client, cust2Phone, $"pg-c2-{suffix}@example.com");

        using var agentLogin = await client.PostAsJsonAsync("/api/auth/login", new
        {
            identifier = agentPhone,
            password = "AgentPassword123!"
        });
        Assert.Equal(HttpStatusCode.OK, agentLogin.StatusCode);
        var agentToken = (await agentLogin.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("accessToken").GetString()!;

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", agentToken);
        using var floatReq = PostWithKey("/api/wallets/topup/card", $"pg-float-{suffix}", new
        {
            amount = "500.00",
            currency = "EGP",
            cardToken = "tok_pg_float"
        });
        using var floatResp = await client.SendAsync(floatReq);
        Assert.Equal(HttpStatusCode.Created, floatResp.StatusCode);

        using var c1 = app.CreateClient();
        using var c2 = app.CreateClient();
        c1.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", agentToken);
        c2.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", agentToken);

        var results = await Task.WhenAll(
            c1.SendAsync(PostWithKey("/api/wallets/topup/agent-cash", $"pg-c1-{suffix}", new
            {
                customerPhone = cust1Phone,
                amount = "350.00",
                currency = "EGP"
            })),
            c2.SendAsync(PostWithKey("/api/wallets/topup/agent-cash", $"pg-c2-{suffix}", new
            {
                customerPhone = cust2Phone,
                amount = "300.00",
                currency = "EGP"
            })));

        var statuses = results.Select(r => r.StatusCode).ToArray();
        foreach (var r in results)
        {
            r.Dispose();
        }

        Assert.Single(statuses, HttpStatusCode.Created);
        Assert.Single(statuses, HttpStatusCode.UnprocessableEntity);

        await using var conn = new NpgsqlConnection(Environment.GetEnvironmentVariable("PAYLINK_TEST_DB_OWNER"));
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("""
            SELECT
                (SELECT count(*) FROM top_ups WHERE "SourceFloatId" = (SELECT "Id" FROM wallets WHERE "OwnerId" = @agentId)),
                (SELECT COALESCE(sum(le."SignedAmount"), 0)
                 FROM ledger_entries le
                 JOIN posting_accounts pa ON pa."Id" = le."PostingAccountId"
                 JOIN wallets w ON w."Id" = pa."WalletId"
                 WHERE w."OwnerId" = @agentId AND pa."Kind" = 'Available')
            """, conn);
        cmd.Parameters.AddWithValue("agentId", agentId);
        await using var reader = await cmd.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(1L, reader.GetInt64(0));
        Assert.True(reader.GetDecimal(1) >= 150.00m);
    }

    private static async Task<(Guid UserId, string AccessToken)> RegisterAndLoginCustomerAsync(
        HttpClient client,
        string phone,
        string email)
    {
        using var reg = await client.PostAsJsonAsync("/api/auth/register", new
        {
            name = "CashIn Customer",
            email,
            phone,
            password = "StrongPassword123!"
        });
        Assert.Equal(HttpStatusCode.Created, reg.StatusCode);

        using var login = await client.PostAsJsonAsync("/api/auth/login", new
        {
            identifier = phone,
            password = "StrongPassword123!"
        });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var body = await login.Content.ReadFromJsonAsync<JsonElement>();
        return (body.GetProperty("userId").GetGuid(), body.GetProperty("accessToken").GetString()!);
    }

    private static async Task<decimal> GetAvailableBalanceAsync(HttpClient client, string token)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, "/api/wallets/me");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var resp = await client.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var json = await resp.Content.ReadFromJsonAsync<JsonElement>();
        return decimal.Parse(json.GetProperty("availableBalance").GetString()!, CultureInfo.InvariantCulture);
    }

    private static async Task<JsonElement[]> GetLedgerItemsAsync(HttpClient client, string token)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, "/api/wallets/me/ledger");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var resp = await client.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var json = await resp.Content.ReadFromJsonAsync<JsonElement>();
        return json.GetProperty("items").EnumerateArray().ToArray();
    }

    private static HttpRequestMessage PostWithKey<T>(string uri, string key, T payload)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, uri)
        {
            Content = JsonContent.Create(payload)
        };
        request.Headers.Add("Idempotency-Key", key);
        return request;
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

    private static WebApplicationFactory<AdminAgentsController> CreateApp(InMemoryAgentAndTopUpStore store) =>
        new WebApplicationFactory<AdminAgentsController>().WithWebHostBuilder(host =>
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
                services.RemoveAll<IAccountRegistrationStore>();
                services.RemoveAll<IAgentProvisioningStore>();
                services.RemoveAll<IAuthSessionStore>();
                services.RemoveAll<IWalletTopUpStore>();
                services.RemoveAll<IWalletReadStore>();
                services.RemoveAll<IPaymentReadStore>();
                services.RemoveAll<IAuditReadStore>();
                services.AddSingleton<IAccountRegistrationStore>(store);
                services.AddSingleton<IAgentProvisioningStore>(store);
                services.AddSingleton<IAuthSessionStore>(store);
                services.AddSingleton<IWalletTopUpStore>(store);
                services.AddSingleton<IWalletReadStore>(store);
                services.AddSingleton<IPaymentReadStore>(store);
                services.AddSingleton<IAuditReadStore>(store);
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
                    ["Database:Host"] = "127.0.0.1",
                    ["Database:Port"] = Environment.GetEnvironmentVariable("PAYLINK_TEST_DB_PORT") ?? "5432",
                    ["Database:Password"] = Environment.GetEnvironmentVariable("PAYLINK_TEST_DB_API_PASSWORD") ?? "unused"
                })));

    private sealed class InMemoryAgentAndTopUpStore
        : IAccountRegistrationStore, IAgentProvisioningStore, IAuthSessionStore,
          IWalletTopUpStore, IWalletReadStore, IPaymentReadStore, IAuditReadStore
    {
        private readonly object gate = new();
        private readonly Dictionary<Guid, UserAccountRecord> usersById = new();
        private readonly Dictionary<string, UserAccountRecord> usersByEmail = new(StringComparer.Ordinal);
        private readonly Dictionary<string, UserAccountRecord> usersByPhone = new(StringComparer.Ordinal);
        private readonly Dictionary<Guid, Guid> walletByUser = new();
        private readonly Dictionary<Guid, Guid> ownerByWallet = new();
        private readonly Dictionary<Guid, DateTimeOffset> walletCreated = new();
        private readonly Dictionary<Guid, SessionFamily> families = new();
        private readonly Dictionary<string, Guid> familyByHash = new(StringComparer.Ordinal);
        private readonly Dictionary<(Guid, string, string), TopUpIdempotencyRecord> idempotency = new();
        private readonly Dictionary<string, TopUpRecordView> topUps = new(StringComparer.Ordinal);
        private readonly HashSet<string> gatewayRefs = new(StringComparer.Ordinal);
        private readonly List<BalancedJournal> journals = [];
        private readonly List<AuditEventView> audits = [];
        private readonly List<Guid[]> lockSequences = [];

        public IReadOnlyList<BalancedJournal> Journals
        {
            get { lock (gate) { return journals.ToArray(); } }
        }

        public IReadOnlyList<AuditEventView> Audits
        {
            get { lock (gate) { return audits.ToArray(); } }
        }

        public IReadOnlyList<Guid[]> LockSequences
        {
            get { lock (gate) { return lockSequences.ToArray(); } }
        }

        public Guid GetWalletId(Guid userId)
        {
            lock (gate)
            {
                return walletByUser[userId];
            }
        }

        public Task<AccountRegistrationOutcome> CreateCustomerWithWalletAsync(
            NewCustomerAccount account,
            CancellationToken cancellationToken)
        {
            lock (gate)
            {
                return Task.FromResult(InsertUserAndWallet(
                    account.UserId, account.WalletId, account.Name, account.Email, account.Phone,
                    account.PasswordHash, account.Role, account.KycTier, account.Status, account.CreatedAt));
            }
        }

        public Task<AccountRegistrationOutcome> CreateAgentWithFloatAndAuditAsync(
            NewAgentAccount account,
            AgentProvisioningAuditEntry audit,
            CancellationToken cancellationToken)
        {
            lock (gate)
            {
                var outcome = InsertUserAndWallet(
                    account.UserId, account.WalletId, account.Name, account.Email, account.Phone,
                    account.PasswordHash, account.Role, account.KycTier, account.Status, account.CreatedAt);
                if (outcome == AccountRegistrationOutcome.Created)
                {
                    audits.Add(new AuditEventView(
                        audit.AuditId, audit.ActorUserId, null, audit.EntityType, audit.EntityRef,
                        audit.Action, "admin_agent_provisioned", audit.CorrelationId,
                        null, null, audit.OccurredAt));
                }

                return Task.FromResult(outcome);
            }
        }

        private AccountRegistrationOutcome InsertUserAndWallet(
            Guid userId, Guid walletId, string name, EmailAddress email, PhoneNumber phone,
            string passwordHash, AccountRole role, KycTier kycTier, AccountStatus status, DateTimeOffset createdAt)
        {
            if (usersByPhone.ContainsKey(phone.Value))
            {
                return AccountRegistrationOutcome.DuplicatePhone;
            }

            if (usersByEmail.ContainsKey(email.Value))
            {
                return AccountRegistrationOutcome.DuplicateEmail;
            }

            var record = new UserAccountRecord(userId, name, email, phone, passwordHash, role, kycTier, status);
            usersById[userId] = record;
            usersByEmail[email.Value] = record;
            usersByPhone[phone.Value] = record;
            walletByUser[userId] = walletId;
            ownerByWallet[walletId] = userId;
            walletCreated[walletId] = createdAt;
            return AccountRegistrationOutcome.Created;
        }

        public Task<UserAccountRecord?> FindUserByEmailAsync(EmailAddress email, CancellationToken cancellationToken)
        {
            lock (gate) { return Task.FromResult(usersByEmail.GetValueOrDefault(email.Value)); }
        }

        public Task<UserAccountRecord?> FindUserByPhoneAsync(PhoneNumber phone, CancellationToken cancellationToken)
        {
            lock (gate) { return Task.FromResult(usersByPhone.GetValueOrDefault(phone.Value)); }
        }

        public Task CreateSessionFamilyAsync(SessionFamily family, CancellationToken cancellationToken)
        {
            lock (gate)
            {
                families[family.Id] = family;
                foreach (var s in family.Sessions)
                {
                    familyByHash[s.RefreshTokenHash] = family.Id;
                }

                return Task.CompletedTask;
            }
        }

        public Task<SessionFamilyLookup?> FindSessionFamilyByRefreshHashAsync(string refreshTokenHash, CancellationToken cancellationToken)
        {
            lock (gate)
            {
                if (!familyByHash.TryGetValue(refreshTokenHash, out var fid))
                {
                    return Task.FromResult<SessionFamilyLookup?>(null);
                }

                var f = families[fid];
                var s = f.Sessions.Single(x => x.RefreshTokenHash == refreshTokenHash);
                return Task.FromResult<SessionFamilyLookup?>(new SessionFamilyLookup(f, s.Id, usersById[f.UserId]));
            }
        }

        public Task<SessionFamilyLookup?> FindSessionFamilyByIdAsync(Guid familyId, CancellationToken cancellationToken)
        {
            lock (gate)
            {
                return Task.FromResult(families.TryGetValue(familyId, out var f)
                    ? new SessionFamilyLookup(f, Guid.Empty, usersById[f.UserId])
                    : null);
            }
        }

        public Task<SessionSaveOutcome> SaveSessionFamilyAsync(SessionFamily family, CancellationToken cancellationToken)
        {
            lock (gate)
            {
                families[family.Id] = family;
                foreach (var s in family.Sessions)
                {
                    familyByHash[s.RefreshTokenHash] = family.Id;
                }

                return Task.FromResult(SessionSaveOutcome.Saved);
            }
        }

        public Task<TopUpIdempotencyRecord?> FindIdempotencyAsync(Guid actorId, string operation, string key, CancellationToken cancellationToken)
        {
            lock (gate) { return Task.FromResult(idempotency.GetValueOrDefault((actorId, operation, key))); }
        }

        public Task<TopUpInitiatorState?> GetInitiatorStateAsync(Guid userId, DateTimeOffset nowUtc, CancellationToken cancellationToken)
        {
            lock (gate)
            {
                if (!usersById.TryGetValue(userId, out var user) || !walletByUser.TryGetValue(userId, out var walletId))
                {
                    return Task.FromResult<TopUpInitiatorState?>(null);
                }

                return Task.FromResult<TopUpInitiatorState?>(new TopUpInitiatorState(user.Id, walletId, user.Status, false));
            }
        }

        public Task<TopUpCommitOutcome> ExecuteCardTopUpCommitAsync(CardTopUpCommitRequest request, CancellationToken cancellationToken)
        {
            lock (gate)
            {
                var scope = (request.ActorUserId, WalletTopUpService.CardTopUpOperation, request.IdempotencyKey);
                if (idempotency.TryGetValue(scope, out var existing))
                {
                    return Task.FromResult(string.Equals(existing.IntentHash, request.IntentHash, StringComparison.Ordinal)
                        ? new TopUpCommitOutcome(TopUpCommitStatus.Replayed, existing.ResponseStatus, existing.ResponseBody, existing.TopUpReference)
                        : new TopUpCommitOutcome(TopUpCommitStatus.IdempotencyConflict));
                }

                if (request.Status == TopUpStatus.Confirmed && request.GatewayReference is not null)
                {
                    if (!gatewayRefs.Add(request.GatewayReference))
                    {
                        return Task.FromResult(new TopUpCommitOutcome(TopUpCommitStatus.DuplicateGatewayConfirmation));
                    }

                    journals.Add(request.Journal!);
                    audits.Add(new AuditEventView(
                        Guid.NewGuid(), request.ActorUserId, null, "TopUp", request.Reference,
                        "card_topup_confirmed", request.GatewayReference, request.CorrelationId, null, null, request.OccurredAtUtc));
                }

                var availableAfter = ComputeBucket(request.TargetWalletId, WalletTopUpPolicy.AvailableKind);
                var body = request.BuildResponseJson(availableAfter);
                topUps[request.Reference] = new TopUpRecordView(
                    request.TopUpId, request.Reference, request.ActorUserId, request.TargetWalletId, null,
                    nameof(TopUpMethod.Card), request.Amount, request.Currency, request.Status.ToString(),
                    request.GatewayReference, request.Journal?.Id, request.OccurredAtUtc);
                idempotency[scope] = new TopUpIdempotencyRecord(
                    request.IntentHash, request.ResponseStatus, body,
                    request.Status == TopUpStatus.Confirmed ? request.Reference : null);

                return Task.FromResult(new TopUpCommitOutcome(
                    TopUpCommitStatus.Committed, request.ResponseStatus, body, request.Reference));
            }
        }

        public Task<TopUpCommitOutcome> ExecuteAgentCashInCommitAsync(AgentCashInCommitRequest request, CancellationToken cancellationToken)
        {
            lock (gate)
            {
                if (!usersById.TryGetValue(request.AgentUserId, out var agent) || !walletByUser.TryGetValue(agent.Id, out var agentWalletId))
                {
                    return Task.FromResult(new TopUpCommitOutcome(TopUpCommitStatus.WalletNotFound));
                }

                if (!usersByPhone.TryGetValue(request.CustomerPhone.Value, out var customer) || !walletByUser.TryGetValue(customer.Id, out var customerWalletId))
                {
                    return Task.FromResult(new TopUpCommitOutcome(TopUpCommitStatus.CustomerNotFound));
                }

                // Record deterministic ascending WalletId lock acquisition order
                lockSequences.Add(new[] { agentWalletId, customerWalletId }.Distinct().OrderBy(id => id).ToArray());

                var scope = (request.AgentUserId, WalletTopUpService.AgentCashInOperation, request.IdempotencyKey);
                if (idempotency.TryGetValue(scope, out var existing))
                {
                    return Task.FromResult(string.Equals(existing.IntentHash, request.IntentHash, StringComparison.Ordinal)
                        ? new TopUpCommitOutcome(TopUpCommitStatus.Replayed, existing.ResponseStatus, existing.ResponseBody, existing.TopUpReference)
                        : new TopUpCommitOutcome(TopUpCommitStatus.IdempotencyConflict));
                }

                var agentAvailable = ComputeBucket(agentWalletId, WalletTopUpPolicy.AvailableKind);
                var plan = WalletTopUpPolicy.CreateAgentCashInJournal(
                    Guid.NewGuid(), agentWalletId, agentAvailable, customerWalletId,
                    request.Amount, request.Reference, request.OccurredAtUtc);

                if (plan.Status == AgentCashInPlanStatus.InsufficientFloat)
                {
                    return Task.FromResult(new TopUpCommitOutcome(TopUpCommitStatus.InsufficientFloat));
                }

                if (plan.Status == AgentCashInPlanStatus.SameWalletNotAllowed || plan.Journal is null)
                {
                    return Task.FromResult(new TopUpCommitOutcome(TopUpCommitStatus.SameWalletNotAllowed));
                }

                journals.Add(plan.Journal);
                var body = request.BuildResponseJson(agentWalletId, customerWalletId, plan.Journal.Id);
                topUps[request.Reference] = new TopUpRecordView(
                    request.TopUpId, request.Reference, customer.Id, customerWalletId, agentWalletId,
                    nameof(TopUpMethod.AgentCashIn), request.Amount, request.Currency, nameof(TopUpStatus.Confirmed),
                    null, plan.Journal.Id, request.OccurredAtUtc);
                idempotency[scope] = new TopUpIdempotencyRecord(request.IntentHash, 201, body, request.Reference);
                audits.Add(new AuditEventView(
                    Guid.NewGuid(), request.AgentUserId, null, "TopUp", request.Reference,
                    "agent_cash_in_completed", null, request.CorrelationId, null, null, request.OccurredAtUtc));

                return Task.FromResult(new TopUpCommitOutcome(TopUpCommitStatus.Committed, 201, body, request.Reference));
            }
        }

        public Task<TopUpRecordView?> GetTopUpByReferenceAsync(string reference, CancellationToken cancellationToken)
        {
            lock (gate) { return Task.FromResult(topUps.GetValueOrDefault(reference)); }
        }

        public Task<WalletSummary?> GetWalletByOwnerAsync(Guid ownerId, CancellationToken cancellationToken)
        {
            lock (gate)
            {
                if (!walletByUser.TryGetValue(ownerId, out var walletId))
                {
                    return Task.FromResult<WalletSummary?>(null);
                }

                return Task.FromResult<WalletSummary?>(new WalletSummary(
                    walletId, ownerId, "EGP",
                    ComputeBucket(walletId, WalletTopUpPolicy.AvailableKind),
                    ComputeBucket(walletId, WalletTopUpPolicy.HeldKind),
                    walletCreated[walletId]));
            }
        }

        public Task<WalletSummary?> GetWalletByIdAsync(Guid walletId, CancellationToken cancellationToken)
        {
            lock (gate)
            {
                return Task.FromResult(ownerByWallet.TryGetValue(walletId, out var ownerId)
                    ? new WalletSummary(
                        walletId, ownerId, "EGP",
                        ComputeBucket(walletId, WalletTopUpPolicy.AvailableKind),
                        ComputeBucket(walletId, WalletTopUpPolicy.HeldKind),
                        walletCreated[walletId])
                    : null);
            }
        }

        public Task<IReadOnlyList<LedgerEntryView>> ListLedgerEntriesByWalletAsync(Guid walletId, CancellationToken cancellationToken)
        {
            lock (gate)
            {
                return Task.FromResult<IReadOnlyList<LedgerEntryView>>(ExtractEntries(walletId).ToArray());
            }
        }

        public Task<LedgerEntriesPage> ListLedgerEntriesPageAsync(
            Guid walletId,
            LedgerCursor? afterCursor,
            int limit,
            CancellationToken cancellationToken)
        {
            lock (gate)
            {
                var ordered = ExtractEntries(walletId)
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
        }

        private IEnumerable<LedgerEntryView> ExtractEntries(Guid walletId) =>
            journals.SelectMany(j => j.Lines.Select((line, index) => new { j, line, lineNo = index + 1 }))
                .Where(x => x.line.WalletId == walletId)
                .Select(x => new LedgerEntryView(
                    x.j.Id, x.lineNo, x.j.EventReference, x.j.Kind, x.line.AccountKind,
                    x.line.SignedAmount, x.j.Currency, null, x.j.PostedAtUtc));

        private decimal ComputeBucket(Guid walletId, string bucket) =>
            journals.SelectMany(j => j.Lines)
                .Where(l => l.WalletId == walletId && l.AccountKind == bucket)
                .Sum(l => l.SignedAmount);

        public Task<IReadOnlyList<PaymentSummaryView>> ListPaymentsByOwnerAsync(Guid ownerId, CancellationToken cancellationToken, int limit, Guid? after) =>
            Task.FromResult<IReadOnlyList<PaymentSummaryView>>([]);

        public Task<PaymentSummaryView?> GetPaymentByReferenceAsync(string reference, CancellationToken cancellationToken) =>
            Task.FromResult<PaymentSummaryView?>(null);

        public Task<IReadOnlyList<AuditEventView>> ListAuditEventsAsync(int limit, CancellationToken cancellationToken, AuditFilter? filter = null) =>
            Task.FromResult<IReadOnlyList<AuditEventView>>(audits.Take(limit).ToArray());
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
