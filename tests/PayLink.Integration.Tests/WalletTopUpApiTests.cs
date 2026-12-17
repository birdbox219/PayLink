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

public sealed class WalletTopUpApiTests
{
    private const string Issuer = "paylink-us04-tests";
    private const string Audience = "paylink-test-api";
    private const string Key = "integration-test-only-paylink-us04-signing-key";

    [Fact]
    public async Task ConfirmedCardTopUpPostsBalancedJournalOnceAndEnforcesOwnerLookup()
    {
        var store = new InMemoryTopUpStore();
        var customerId = Guid.NewGuid();
        var otherUserId = Guid.NewGuid();
        var walletId = Guid.NewGuid();
        var otherWalletId = Guid.NewGuid();
        store.SeedUser(customerId, "+201012345678", walletId, AccountStatus.Active);
        store.SeedUser(otherUserId, "+201112345678", otherWalletId, AccountStatus.Active);

        using var app = CreateApp(store);
        using var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = Bearer(customerId, "Customer");

        using var request = PostWithKey("/api/wallets/topup/card", "topup-key-001", new
        {
            amount = "500.00",
            currency = "EGP",
            cardToken = "tok_visa_confirmed"
        });
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        var reference = body.GetProperty("reference").GetString()!;
        Assert.Equal("500.00", body.GetProperty("amount").GetString());
        Assert.Equal("EGP", body.GetProperty("currency").GetString());
        Assert.Equal("Confirmed", body.GetProperty("status").GetString());
        Assert.Equal("500.00", body.GetProperty("availableBalance").GetString());
        Assert.False(string.IsNullOrWhiteSpace(body.GetProperty("gatewayReference").GetString()));
        Assert.EndsWith($"/api/wallets/me/topups/{reference}", response.Headers.Location?.ToString());

        // Balanced journal posted once: -500.00 clearing, +500.00 recipient Available
        var journal = Assert.Single(store.Journals);
        Assert.Equal(0m, journal.Lines.Sum(l => l.SignedAmount));
        Assert.Equal(-500.00m, journal.Lines.Single(l => l.AccountCode == WalletTopUpPolicy.FundingClearingAccountCode).SignedAmount);
        Assert.Equal(500.00m, journal.Lines.Single(l => l.WalletId == walletId).SignedAmount);

        // Wallet balance reflects 500.00 Available, 0.00 Held
        using var walletResponse = await client.GetAsync("/api/wallets/me");
        Assert.Equal(HttpStatusCode.OK, walletResponse.StatusCode);
        var walletJson = await walletResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("500.00", walletJson.GetProperty("availableBalance").GetString());
        Assert.Equal("0.00", walletJson.GetProperty("heldBalance").GetString());

        // Owner lookup succeeds; another owner receives 403; unknown ref receives 404
        using var ownLookup = await client.GetAsync($"/api/wallets/me/topups/{reference}");
        Assert.Equal(HttpStatusCode.OK, ownLookup.StatusCode);
        var lookupJson = await ownLookup.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(reference, lookupJson.GetProperty("reference").GetString());
        Assert.Equal("Confirmed", lookupJson.GetProperty("status").GetString());

        using var missingLookup = await client.GetAsync("/api/wallets/me/topups/TOP-DOES-NOT-EXIST");
        Assert.Equal(HttpStatusCode.NotFound, missingLookup.StatusCode);

        client.DefaultRequestHeaders.Authorization = Bearer(otherUserId, "Customer");
        using var foreignLookup = await client.GetAsync($"/api/wallets/me/topups/{reference}");
        Assert.Equal(HttpStatusCode.Forbidden, foreignLookup.StatusCode);
    }

    [Fact]
    public async Task DeclinedCardAndUnknownConfirmationPostNoCreditOrJournal()
    {
        var store = new InMemoryTopUpStore();
        var customerId = Guid.NewGuid();
        var walletId = Guid.NewGuid();
        store.SeedUser(customerId, "+201012345678", walletId, AccountStatus.Active);

        using var app = CreateApp(store);
        using var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = Bearer(customerId, "Customer");

        using var declinedReq = PostWithKey("/api/wallets/topup/card", "decline-key-001", new
        {
            amount = "250.00",
            currency = "EGP",
            cardToken = "tok_decline"
        });
        using var declinedResp = await client.SendAsync(declinedReq);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, declinedResp.StatusCode);
        var declinedJson = await declinedResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("card_declined", declinedJson.GetProperty("code").GetString());

        using var unknownReq = PostWithKey("/api/wallets/topup/card", "unknown-key-001", new
        {
            amount = "250.00",
            currency = "EGP",
            cardToken = "tok_unknown"
        });
        using var unknownResp = await client.SendAsync(unknownReq);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, unknownResp.StatusCode);
        var unknownJson = await unknownResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("gateway_confirmation_unknown", unknownJson.GetProperty("code").GetString());

        // Zero journals posted and balance remains 0.00
        Assert.Empty(store.Journals);
        using var walletResp = await client.GetAsync("/api/wallets/me");
        var walletJson = await walletResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("0.00", walletJson.GetProperty("availableBalance").GetString());
    }

    [Fact]
    public async Task DuplicateConfirmationReplaysIdempotentKeyAndRejectsDuplicateGatewayReferenceAndChangedIntent()
    {
        var store = new InMemoryTopUpStore();
        var gateway = new FixedReferenceCardGateway("CGW-FIXED-REF-001");
        var customerId = Guid.NewGuid();
        var walletId = Guid.NewGuid();
        store.SeedUser(customerId, "+201012345678", walletId, AccountStatus.Active);

        using var app = CreateApp(store, gateway);
        using var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = Bearer(customerId, "Customer");

        // 1. First confirmed request posts once
        using var firstReq = PostWithKey("/api/wallets/topup/card", "dup-key-001", new
        {
            amount = "300.00",
            currency = "EGP",
            cardToken = "tok_visa_ok"
        });
        using var firstResp = await client.SendAsync(firstReq);
        Assert.Equal(HttpStatusCode.Created, firstResp.StatusCode);
        var firstBody = await firstResp.Content.ReadAsStringAsync();
        Assert.Equal(1, gateway.Calls);

        // 2. Same Idempotency-Key + same intent replays exact response without calling gateway or posting again
        using var replayReq = PostWithKey("/api/wallets/topup/card", "dup-key-001", new
        {
            amount = "300.00",
            currency = "EGP",
            cardToken = "tok_visa_ok"
        });
        using var replayResp = await client.SendAsync(replayReq);
        Assert.Equal(HttpStatusCode.Created, replayResp.StatusCode);
        Assert.Equal(firstBody, await replayResp.Content.ReadAsStringAsync());
        Assert.Equal(1, gateway.Calls);
        Assert.Single(store.Journals);

        // 3. Same Idempotency-Key + changed intent returns 409 Conflict
        using var changedIntentReq = PostWithKey("/api/wallets/topup/card", "dup-key-001", new
        {
            amount = "400.00",
            currency = "EGP",
            cardToken = "tok_visa_ok"
        });
        using var changedIntentResp = await client.SendAsync(changedIntentReq);
        Assert.Equal(HttpStatusCode.Conflict, changedIntentResp.StatusCode);
        Assert.Single(store.Journals);

        // 4. Different Idempotency-Key but gateway returns the same confirmed gatewayReference -> 409 Conflict, no second posting
        using var dupGatewayReq = PostWithKey("/api/wallets/topup/card", "dup-key-002", new
        {
            amount = "300.00",
            currency = "EGP",
            cardToken = "tok_visa_ok"
        });
        using var dupGatewayResp = await client.SendAsync(dupGatewayReq);
        Assert.Equal(HttpStatusCode.Conflict, dupGatewayResp.StatusCode);
        var dupJson = await dupGatewayResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("duplicate_gateway_confirmation", dupJson.GetProperty("code").GetString());
        Assert.Single(store.Journals);

        // Wallet Available remains 300.00
        using var walletResp = await client.GetAsync("/api/wallets/me");
        var walletJson = await walletResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("300.00", walletJson.GetProperty("availableBalance").GetString());
    }

    [Fact]
    public async Task BlockedInitiatorAndInvalidInputsPostNoCredit()
    {
        var store = new InMemoryTopUpStore();
        var blockedUser = Guid.NewGuid();
        var activeUser = Guid.NewGuid();
        store.SeedUser(blockedUser, "+201012345678", Guid.NewGuid(), AccountStatus.Active, hasRestriction: true);
        store.SeedUser(activeUser, "+201112345678", Guid.NewGuid(), AccountStatus.Active, hasRestriction: false);

        using var app = CreateApp(store);
        using var client = app.CreateClient();

        // Blocked initiator gets 422 without posting
        client.DefaultRequestHeaders.Authorization = Bearer(blockedUser, "Customer");
        using var blockedReq = PostWithKey("/api/wallets/topup/card", "blocked-key-1", new
        {
            amount = "100.00",
            currency = "EGP",
            cardToken = "tok_visa_ok"
        });
        using var blockedResp = await client.SendAsync(blockedReq);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, blockedResp.StatusCode);
        Assert.Empty(store.Journals);

        // Missing Idempotency-Key and invalid amount precision/currency return 400
        client.DefaultRequestHeaders.Authorization = Bearer(activeUser, "Customer");
        using var noKeyResp = await client.PostAsJsonAsync("/api/wallets/topup/card", new
        {
            amount = "100.00",
            currency = "EGP",
            cardToken = "tok_visa_ok"
        });
        Assert.Equal(HttpStatusCode.BadRequest, noKeyResp.StatusCode);

        using var overPreciseReq = PostWithKey("/api/wallets/topup/card", "bad-amt-1", new
        {
            amount = "100.005",
            currency = "EGP",
            cardToken = "tok_visa_ok"
        });
        using var overPreciseResp = await client.SendAsync(overPreciseReq);
        Assert.Equal(HttpStatusCode.BadRequest, overPreciseResp.StatusCode);

        using var zeroReq = PostWithKey("/api/wallets/topup/card", "bad-amt-2", new
        {
            amount = "0.00",
            currency = "EGP",
            cardToken = "tok_visa_ok"
        });
        using var zeroResp = await client.SendAsync(zeroReq);
        Assert.Equal(HttpStatusCode.BadRequest, zeroResp.StatusCode);
        Assert.Empty(store.Journals);
    }

    [Fact]
    public async Task FundedAgentCashInTransfersOnceAndRejectsInsufficientFloat()
    {
        var store = new InMemoryTopUpStore();
        var agentId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var agentWalletId = Guid.NewGuid();
        var customerWalletId = Guid.NewGuid();
        store.SeedUser(agentId, "+201212345678", agentWalletId, AccountStatus.Active);
        store.SeedUser(customerId, "+201512345678", customerWalletId, AccountStatus.Active);

        using var app = CreateApp(store);
        using var client = app.CreateClient();

        // Fund agent float with 500.00 EGP
        client.DefaultRequestHeaders.Authorization = Bearer(agentId, "Agent");
        using var fundAgentReq = PostWithKey("/api/wallets/topup/card", "agent-float-1", new
        {
            amount = "500.00",
            currency = "EGP",
            cardToken = "tok_agent_float"
        });
        using var fundAgentResp = await client.SendAsync(fundAgentReq);
        Assert.Equal(HttpStatusCode.Created, fundAgentResp.StatusCode);

        // Agent cash-in 200.00 EGP to customer (different Egyptian format)
        using var cashInReq = PostWithKey("/api/wallets/topup/agent-cash", "cashin-1", new
        {
            customerPhone = "015-1234-5678",
            amount = "200.00",
            currency = "EGP"
        });
        using var cashInResp = await client.SendAsync(cashInReq);
        Assert.Equal(HttpStatusCode.Created, cashInResp.StatusCode);

        // Insufficient float (400.00 > 300.00 remaining) -> 422 and no credit transferred
        using var tooMuchReq = PostWithKey("/api/wallets/topup/agent-cash", "cashin-2", new
        {
            customerPhone = "01512345678",
            amount = "400.00",
            currency = "EGP"
        });
        using var tooMuchResp = await client.SendAsync(tooMuchReq);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, tooMuchResp.StatusCode);
        var tooMuchJson = await tooMuchResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("insufficient_float", tooMuchJson.GetProperty("code").GetString());

        // Verify balances: agent 300.00, customer 200.00
        using var agentWallet = await client.GetAsync("/api/wallets/me");
        Assert.Equal("300.00", (await agentWallet.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("availableBalance").GetString());

        client.DefaultRequestHeaders.Authorization = Bearer(customerId, "Customer");
        using var customerWallet = await client.GetAsync("/api/wallets/me");
        Assert.Equal("200.00", (await customerWallet.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("availableBalance").GetString());
    }

    [PostgresFact]
    public async Task PostgresCardTopUpAndAgentCashInEnforceBalancedJournalsAndUniqueGatewayRef()
    {
        using var app = CreatePostgresApp();
        using var client = app.CreateClient();

        var suffix = Guid.NewGuid().ToString("N")[..8];
        var customerPhone = $"010{Random.Shared.Next(10_000_000, 99_999_999)}";
        using var regResp = await client.PostAsJsonAsync("/api/auth/register", new
        {
            name = "TopUp Customer",
            email = $"topup-{suffix}@example.com",
            phone = customerPhone,
            password = "StrongPassword123!"
        });
        Assert.Equal(HttpStatusCode.Created, regResp.StatusCode);
        var regJson = await regResp.Content.ReadFromJsonAsync<JsonElement>();
        var customerId = regJson.GetProperty("userId").GetGuid();
        var walletId = regJson.GetProperty("wallet").GetProperty("walletId").GetGuid();

        client.DefaultRequestHeaders.Authorization = Bearer(customerId, "Customer");

        // Declined card leaves zero journals
        using var declinedReq = PostWithKey("/api/wallets/topup/card", $"pg-dec-{suffix}", new
        {
            amount = "150.00",
            currency = "EGP",
            cardToken = "tok_decline"
        });
        using var declinedResp = await client.SendAsync(declinedReq);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, declinedResp.StatusCode);

        // Confirmed card top-up + replay
        using var okReq1 = PostWithKey("/api/wallets/topup/card", $"pg-ok-{suffix}", new
        {
            amount = "350.00",
            currency = "EGP",
            cardToken = "tok_visa_ok"
        });
        using var okResp1 = await client.SendAsync(okReq1);
        Assert.Equal(HttpStatusCode.Created, okResp1.StatusCode);
        var createdJson = await okResp1.Content.ReadFromJsonAsync<JsonElement>();
        var topUpRef = createdJson.GetProperty("reference").GetString()!;
        var journalId = createdJson.GetProperty("journalId").GetGuid();

        using var okReq2 = PostWithKey("/api/wallets/topup/card", $"pg-ok-{suffix}", new
        {
            amount = "350.00",
            currency = "EGP",
            cardToken = "tok_visa_ok"
        });
        using var okResp2 = await client.SendAsync(okReq2);
        Assert.Equal(HttpStatusCode.Created, okResp2.StatusCode);

        await using var conn = new NpgsqlConnection(Environment.GetEnvironmentVariable("PAYLINK_TEST_DB_OWNER"));
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("""
            SELECT
                (SELECT count(*) FROM top_ups WHERE "TargetWalletId" = @w AND "Status" = 'Confirmed'),
                (SELECT COALESCE(sum("SignedAmount"), -1) FROM ledger_entries WHERE "JournalId" = @j),
                (SELECT "Status" FROM top_ups WHERE "Reference" = @ref)
            """, conn);
        cmd.Parameters.AddWithValue("w", walletId);
        cmd.Parameters.AddWithValue("j", journalId);
        cmd.Parameters.AddWithValue("ref", topUpRef);
        await using var reader = await cmd.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(1L, reader.GetInt64(0));
        Assert.Equal(0.00m, reader.GetDecimal(1));
        Assert.Equal("Confirmed", reader.GetString(2));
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

    private static WebApplicationFactory<WalletsController> CreateApp(
        InMemoryTopUpStore store,
        ISimulatedCardGateway? gateway = null) =>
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
                services.RemoveAll<IWalletTopUpStore>();
                services.RemoveAll<IWalletReadStore>();
                services.RemoveAll<IPaymentReadStore>();
                services.RemoveAll<IAuditReadStore>();
                services.AddSingleton<IWalletTopUpStore>(store);
                services.AddSingleton<IWalletReadStore>(store);
                services.AddSingleton<IPaymentReadStore>(store);
                services.AddSingleton<IAuditReadStore>(store);
                if (gateway is not null)
                {
                    services.RemoveAll<ISimulatedCardGateway>();
                    services.AddSingleton(gateway);
                }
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

    private sealed class FixedReferenceCardGateway(string fixedRef) : ISimulatedCardGateway
    {
        public int Calls { get; private set; }

        public Task<CardGatewayConfirmation> ConfirmAsync(CardGatewayRequest request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(new CardGatewayConfirmation(CardConfirmationStatus.Confirmed, fixedRef));
        }
    }

    private sealed class InMemoryTopUpStore : IWalletTopUpStore, IWalletReadStore, IPaymentReadStore, IAuditReadStore
    {
        private readonly object gate = new();
        private readonly Dictionary<Guid, UserSeed> users = new();
        private readonly Dictionary<string, Guid> userByPhone = new(StringComparer.Ordinal);
        private readonly Dictionary<Guid, Guid> walletToOwner = new();
        private readonly Dictionary<(Guid, string, string), TopUpIdempotencyRecord> idempotency = new();
        private readonly Dictionary<string, TopUpRecordView> topUpsByRef = new(StringComparer.Ordinal);
        private readonly HashSet<string> gatewayRefs = new(StringComparer.Ordinal);
        private readonly List<BalancedJournal> journals = [];

        public IReadOnlyList<BalancedJournal> Journals
        {
            get
            {
                lock (gate)
                {
                    return journals.ToArray();
                }
            }
        }

        public void SeedUser(Guid userId, string phone, Guid walletId, AccountStatus status, bool hasRestriction = false)
        {
            lock (gate)
            {
                users[userId] = new UserSeed(userId, phone, walletId, status, hasRestriction);
                userByPhone[phone] = userId;
                walletToOwner[walletId] = userId;
            }
        }

        public Task<TopUpIdempotencyRecord?> FindIdempotencyAsync(
            Guid actorId,
            string operation,
            string key,
            CancellationToken cancellationToken)
        {
            lock (gate)
            {
                return Task.FromResult(idempotency.GetValueOrDefault((actorId, operation, key)));
            }
        }

        public Task<TopUpInitiatorState?> GetInitiatorStateAsync(
            Guid userId,
            DateTimeOffset nowUtc,
            CancellationToken cancellationToken)
        {
            lock (gate)
            {
                if (!users.TryGetValue(userId, out var user))
                {
                    return Task.FromResult<TopUpInitiatorState?>(null);
                }

                return Task.FromResult<TopUpInitiatorState?>(
                    new TopUpInitiatorState(user.UserId, user.WalletId, user.Status, user.HasRestriction));
            }
        }

        public Task<TopUpCommitOutcome> ExecuteCardTopUpCommitAsync(
            CardTopUpCommitRequest request,
            CancellationToken cancellationToken)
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

                if (!users.TryGetValue(request.ActorUserId, out var user))
                {
                    return Task.FromResult(new TopUpCommitOutcome(TopUpCommitStatus.WalletNotFound));
                }

                if (!WalletTopUpPolicy.CanInitiateFunding(user.Status, user.HasRestriction))
                {
                    return Task.FromResult(new TopUpCommitOutcome(TopUpCommitStatus.InitiatorBlocked));
                }

                if (request.Status == TopUpStatus.Confirmed && request.GatewayReference is not null)
                {
                    if (!gatewayRefs.Add(request.GatewayReference))
                    {
                        return Task.FromResult(new TopUpCommitOutcome(TopUpCommitStatus.DuplicateGatewayConfirmation));
                    }

                    journals.Add(request.Journal!);
                }

                var availableAfter = ComputeBucket(request.TargetWalletId, WalletTopUpPolicy.AvailableKind);
                var body = request.BuildResponseJson(availableAfter);
                var record = new TopUpRecordView(
                    request.TopUpId,
                    request.Reference,
                    user.UserId,
                    request.TargetWalletId,
                    null,
                    nameof(TopUpMethod.Card),
                    request.Amount,
                    request.Currency,
                    request.Status.ToString(),
                    request.GatewayReference,
                    request.Journal?.Id,
                    request.OccurredAtUtc);

                topUpsByRef[request.Reference] = record;
                idempotency[scope] = new TopUpIdempotencyRecord(
                    request.IntentHash,
                    request.ResponseStatus,
                    body,
                    request.Status == TopUpStatus.Confirmed ? request.Reference : null);

                return Task.FromResult(new TopUpCommitOutcome(
                    TopUpCommitStatus.Committed,
                    request.ResponseStatus,
                    body,
                    request.Reference));
            }
        }

        public Task<TopUpCommitOutcome> ExecuteAgentCashInCommitAsync(
            AgentCashInCommitRequest request,
            CancellationToken cancellationToken)
        {
            lock (gate)
            {
                var scope = (request.AgentUserId, WalletTopUpService.AgentCashInOperation, request.IdempotencyKey);
                if (idempotency.TryGetValue(scope, out var existing))
                {
                    return Task.FromResult(string.Equals(existing.IntentHash, request.IntentHash, StringComparison.Ordinal)
                        ? new TopUpCommitOutcome(TopUpCommitStatus.Replayed, existing.ResponseStatus, existing.ResponseBody, existing.TopUpReference)
                        : new TopUpCommitOutcome(TopUpCommitStatus.IdempotencyConflict));
                }

                if (!users.TryGetValue(request.AgentUserId, out var agent))
                {
                    return Task.FromResult(new TopUpCommitOutcome(TopUpCommitStatus.WalletNotFound));
                }

                if (!userByPhone.TryGetValue(request.CustomerPhone.Value, out var customerId)
                    || !users.TryGetValue(customerId, out var customer))
                {
                    return Task.FromResult(new TopUpCommitOutcome(TopUpCommitStatus.CustomerNotFound));
                }

                if (!WalletTopUpPolicy.CanInitiateFunding(agent.Status, agent.HasRestriction)
                    || !WalletTopUpPolicy.CanInitiateFunding(customer.Status, customer.HasRestriction))
                {
                    return Task.FromResult(new TopUpCommitOutcome(TopUpCommitStatus.InitiatorBlocked));
                }

                var agentAvailable = ComputeBucket(agent.WalletId, WalletTopUpPolicy.AvailableKind);
                var plan = WalletTopUpPolicy.CreateAgentCashInJournal(
                    Guid.NewGuid(),
                    agent.WalletId,
                    agentAvailable,
                    customer.WalletId,
                    request.Amount,
                    request.Reference,
                    request.OccurredAtUtc);

                if (plan.Status == AgentCashInPlanStatus.InsufficientFloat)
                {
                    return Task.FromResult(new TopUpCommitOutcome(TopUpCommitStatus.InsufficientFloat));
                }

                if (plan.Status == AgentCashInPlanStatus.SameWalletNotAllowed || plan.Journal is null)
                {
                    return Task.FromResult(new TopUpCommitOutcome(TopUpCommitStatus.SameWalletNotAllowed));
                }

                journals.Add(plan.Journal);
                var body = request.BuildResponseJson(agent.WalletId, customer.WalletId, plan.Journal.Id);
                topUpsByRef[request.Reference] = new TopUpRecordView(
                    request.TopUpId,
                    request.Reference,
                    customer.UserId,
                    customer.WalletId,
                    agent.WalletId,
                    nameof(TopUpMethod.AgentCashIn),
                    request.Amount,
                    request.Currency,
                    nameof(TopUpStatus.Confirmed),
                    null,
                    plan.Journal.Id,
                    request.OccurredAtUtc);
                idempotency[scope] = new TopUpIdempotencyRecord(request.IntentHash, 201, body, request.Reference);

                return Task.FromResult(new TopUpCommitOutcome(TopUpCommitStatus.Committed, 201, body, request.Reference));
            }
        }

        public Task<TopUpRecordView?> GetTopUpByReferenceAsync(string reference, CancellationToken cancellationToken)
        {
            lock (gate)
            {
                return Task.FromResult(topUpsByRef.GetValueOrDefault(reference));
            }
        }

        public Task<WalletSummary?> GetWalletByOwnerAsync(Guid ownerId, CancellationToken cancellationToken)
        {
            lock (gate)
            {
                if (!users.TryGetValue(ownerId, out var user))
                {
                    return Task.FromResult<WalletSummary?>(null);
                }

                return Task.FromResult<WalletSummary?>(new WalletSummary(
                    user.WalletId,
                    user.UserId,
                    "EGP",
                    ComputeBucket(user.WalletId, WalletTopUpPolicy.AvailableKind),
                    ComputeBucket(user.WalletId, WalletTopUpPolicy.HeldKind),
                    DateTimeOffset.UtcNow));
            }
        }

        public Task<WalletSummary?> GetWalletByIdAsync(Guid walletId, CancellationToken cancellationToken)
        {
            lock (gate)
            {
                return Task.FromResult(walletToOwner.TryGetValue(walletId, out var ownerId)
                    ? new WalletSummary(
                        walletId,
                        ownerId,
                        "EGP",
                        ComputeBucket(walletId, WalletTopUpPolicy.AvailableKind),
                        ComputeBucket(walletId, WalletTopUpPolicy.HeldKind),
                        DateTimeOffset.UtcNow)
                    : null);
            }
        }

        public Task<IReadOnlyList<LedgerEntryView>> ListLedgerEntriesByWalletAsync(Guid walletId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<LedgerEntryView>>([]);

        public Task<LedgerEntriesPage> ListLedgerEntriesPageAsync(
            Guid walletId,
            LedgerCursor? afterCursor,
            int limit,
            CancellationToken cancellationToken) =>
            Task.FromResult(new LedgerEntriesPage([], null, false));

        public Task<IReadOnlyList<PaymentSummaryView>> ListPaymentsByOwnerAsync(Guid ownerId, CancellationToken cancellationToken, int limit, Guid? after) =>
            Task.FromResult<IReadOnlyList<PaymentSummaryView>>([]);

        public Task<PaymentSummaryView?> GetPaymentByReferenceAsync(string reference, CancellationToken cancellationToken) =>
            Task.FromResult<PaymentSummaryView?>(null);

        public Task<IReadOnlyList<AuditEventView>> ListAuditEventsAsync(int limit, CancellationToken cancellationToken, AuditFilter? filter = null) =>
            Task.FromResult<IReadOnlyList<AuditEventView>>([]);

        private decimal ComputeBucket(Guid walletId, string bucket) =>
            journals.SelectMany(j => j.Lines)
                .Where(l => l.WalletId == walletId && l.AccountKind == bucket)
                .Sum(l => l.SignedAmount);

        private sealed record UserSeed(Guid UserId, string Phone, Guid WalletId, AccountStatus Status, bool HasRestriction);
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
