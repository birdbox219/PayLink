using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using PayLink.Api.Controllers;
using PayLink.Application.Accounts;
using PayLink.Application.BillerCatalog;
using PayLink.Domain.Accounts;
using PayLink.Domain.Notifications;
using PayLink.Infrastructure.Notifications;
using Xunit;

namespace PayLink.Integration.Tests;

public sealed partial class PasswordResetApiTests
{
    private const string Issuer = "paylink-password-reset-tests";
    private const string Audience = "paylink-test-api";
    private const string Key = "integration-test-only-paylink-pwd-reset-key";

    [Fact]
    public async Task RequestResetReturnsIdentical202ForRegisteredAndUnknownAddressesAndDeliversViaMockSms()
    {
        var store = new InMemoryPasswordResetStore();
        var clock = new TestClock(DateTimeOffset.UtcNow);
        using var app = CreateApp(store, clock);
        using var client = app.CreateClient();

        await RegisterAsync(client, "01012345678", "sara.reset@example.com");

        using var byEmail = await client.PostAsJsonAsync("/api/auth/password-reset/requests",
            new { address = "SARA.RESET@EXAMPLE.COM" });
        using var unknownEmail = await client.PostAsJsonAsync("/api/auth/password-reset/requests",
            new { address = "unknown.person@example.com" });
        using var byPhone = await client.PostAsJsonAsync("/api/auth/password-reset/requests",
            new { address = "+20 10-1234-5678" });
        using var unknownPhone = await client.PostAsJsonAsync("/api/auth/password-reset/requests",
            new { address = "01199999999" });

        Assert.Equal(HttpStatusCode.Accepted, byEmail.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, unknownEmail.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, byPhone.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, unknownPhone.StatusCode);

        var emailPayload = await byEmail.Content.ReadAsStringAsync();
        Assert.Equal(emailPayload, await unknownEmail.Content.ReadAsStringAsync());
        Assert.Equal(emailPayload, await byPhone.Content.ReadAsStringAsync());
        Assert.Equal(emailPayload, await unknownPhone.Content.ReadAsStringAsync());

        var smsProvider = app.Services.GetRequiredService<MockSmsProvider>();
        Assert.Equal(2, smsProvider.SentMessages.Count);
        Assert.All(smsProvider.SentMessages, message =>
        {
            Assert.Equal(NotificationChannel.Sms, message.Channel);
            Assert.Equal("+201012345678", message.Destination);
            Assert.Equal("password_reset", message.TemplateCode);
            Assert.False(string.IsNullOrWhiteSpace(ExtractResetToken(message.Body)));
        });

        using var missingAddress = await client.PostAsJsonAsync("/api/auth/password-reset/requests", new { });
        Assert.Equal(HttpStatusCode.BadRequest, missingAddress.StatusCode);
    }

    [Fact]
    public async Task ConfirmResetUpdatesPasswordRevokesAllExistingSessionsAndPreservesWalletOwnership()
    {
        var store = new InMemoryPasswordResetStore();
        var clock = new TestClock(DateTimeOffset.UtcNow);
        using var app = CreateApp(store, clock);
        using var client = app.CreateClient();

        var registered = await RegisterAsync(client, "01022223333", "sara.sessions@example.com");
        var userId = registered.GetProperty("userId").GetGuid();
        var walletId = registered.GetProperty("wallet").GetProperty("walletId").GetGuid();

        var session1 = await LoginAsync(client, "sara.sessions@example.com", "StrongPassword123!");
        var session2 = await LoginAsync(client, "01022223333", "StrongPassword123!");
        var refresh1 = session1.GetProperty("refreshToken").GetString()!;
        var refresh2 = session2.GetProperty("refreshToken").GetString()!;

        using var resetRequest = await client.PostAsJsonAsync("/api/auth/password-reset/requests",
            new { address = "sara.sessions@example.com" });
        Assert.Equal(HttpStatusCode.Accepted, resetRequest.StatusCode);

        var sms = Assert.Single(app.Services.GetRequiredService<MockSmsProvider>().SentMessages);
        var rawToken = ExtractResetToken(sms.Body);

        using var confirm = await client.PostAsJsonAsync("/api/auth/password-reset/confirm", new
        {
            token = rawToken,
            newPassword = "NewStrongPassword456!"
        });
        Assert.Equal(HttpStatusCode.NoContent, confirm.StatusCode);

        // Old password no longer works
        using var oldLogin = await client.PostAsJsonAsync("/api/auth/login", new
        {
            identifier = "sara.sessions@example.com",
            password = "StrongPassword123!"
        });
        Assert.Equal(HttpStatusCode.Unauthorized, oldLogin.StatusCode);

        // Both prior sessions were revoked
        foreach (var oldRefresh in new[] { refresh1, refresh2 })
        {
            using var refreshAttempt = await client.PostAsJsonAsync("/api/auth/refresh",
                new { refreshToken = oldRefresh });
            Assert.Equal(HttpStatusCode.Unauthorized, refreshAttempt.StatusCode);
            var problem = await refreshAttempt.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("session_revoked", problem.GetProperty("code").GetString());
        }

        // New password works and wallet ownership is unchanged
        var afterReset = await LoginAsync(client, "01022223333", "NewStrongPassword456!");
        Assert.Equal(userId, afterReset.GetProperty("userId").GetGuid());
        var newAccessToken = afterReset.GetProperty("accessToken").GetString()!;

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", newAccessToken);
        using var walletResponse = await client.GetAsync("/api/wallets/me");
        Assert.Equal(HttpStatusCode.OK, walletResponse.StatusCode);
        var walletJson = await walletResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(walletId, walletJson.GetProperty("walletId").GetGuid());
        Assert.Equal(userId, walletJson.GetProperty("ownerId").GetGuid());

        var audit = Assert.Single(store.Audits);
        Assert.Equal("password_reset_confirmed", audit.Action);
        Assert.Equal(userId, audit.ActorUserId);
    }

    [Fact]
    public async Task ConfirmResetRejectsSingleUseReplayExpiredTokensAndConcurrentConfirm()
    {
        var store = new InMemoryPasswordResetStore();
        var clock = new TestClock(DateTimeOffset.UtcNow);
        using var app = CreateApp(store, clock);
        using var client = app.CreateClient();

        await RegisterAsync(client, "01133334444", "expiry@example.com");

        // 1. Expired token fails
        using var firstReq = await client.PostAsJsonAsync("/api/auth/password-reset/requests",
            new { address = "expiry@example.com" });
        Assert.Equal(HttpStatusCode.Accepted, firstReq.StatusCode);

        var smsProvider = app.Services.GetRequiredService<MockSmsProvider>();
        var expiredToken = ExtractResetToken(smsProvider.SentMessages.Last().Body);

        clock.Advance(TimeSpan.FromMinutes(15));
        using var expiredConfirm = await client.PostAsJsonAsync("/api/auth/password-reset/confirm", new
        {
            token = expiredToken,
            newPassword = "NewStrongPassword456!"
        });
        Assert.Equal(HttpStatusCode.Unauthorized, expiredConfirm.StatusCode);
        var expiredProblem = await expiredConfirm.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("reset_token_expired", expiredProblem.GetProperty("code").GetString());

        // 2. Fresh token allows exactly one confirmation under concurrent requests and rejects replay
        using var secondReq = await client.PostAsJsonAsync("/api/auth/password-reset/requests",
            new { address = "01133334444" });
        Assert.Equal(HttpStatusCode.Accepted, secondReq.StatusCode);
        var freshToken = ExtractResetToken(smsProvider.SentMessages.Last().Body);

        var concurrent = await Task.WhenAll(
            client.PostAsJsonAsync("/api/auth/password-reset/confirm", new
            {
                token = freshToken,
                newPassword = "ConcurrentPassword1!"
            }),
            client.PostAsJsonAsync("/api/auth/password-reset/confirm", new
            {
                token = freshToken,
                newPassword = "ConcurrentPassword2!"
            }));

        var statuses = concurrent.Select(response => response.StatusCode).ToArray();
        foreach (var response in concurrent)
        {
            response.Dispose();
        }

        Assert.Contains(HttpStatusCode.NoContent, statuses);
        Assert.Contains(HttpStatusCode.Unauthorized, statuses);

        using var replayConfirm = await client.PostAsJsonAsync("/api/auth/password-reset/confirm", new
        {
            token = freshToken,
            newPassword = "AnotherPassword3!"
        });
        Assert.Equal(HttpStatusCode.Unauthorized, replayConfirm.StatusCode);
        var replayProblem = await replayConfirm.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("reset_token_already_used", replayProblem.GetProperty("code").GetString());

        // 3. Unknown token & weak password rejections
        using var unknownConfirm = await client.PostAsJsonAsync("/api/auth/password-reset/confirm", new
        {
            token = "non-existent-reset-token",
            newPassword = "StrongPassword123!"
        });
        Assert.Equal(HttpStatusCode.Unauthorized, unknownConfirm.StatusCode);

        using var weakPasswordConfirm = await client.PostAsJsonAsync("/api/auth/password-reset/confirm", new
        {
            token = freshToken,
            newPassword = "short"
        });
        Assert.Equal(HttpStatusCode.BadRequest, weakPasswordConfirm.StatusCode);
    }

    [Fact]
    public async Task ConfirmResetRejectsSuspendedAccountWithoutChangingPassword()
    {
        var store = new InMemoryPasswordResetStore();
        var clock = new TestClock(DateTimeOffset.UtcNow);
        using var app = CreateApp(store, clock);
        using var client = app.CreateClient();

        await RegisterAsync(client, "01244445555", "suspended.reset@example.com");

        using var req = await client.PostAsJsonAsync("/api/auth/password-reset/requests",
            new { address = "suspended.reset@example.com" });
        Assert.Equal(HttpStatusCode.Accepted, req.StatusCode);

        var token = ExtractResetToken(app.Services.GetRequiredService<MockSmsProvider>().SentMessages.Single().Body);
        store.SuspendUser("suspended.reset@example.com");

        using var confirm = await client.PostAsJsonAsync("/api/auth/password-reset/confirm", new
        {
            token,
            newPassword = "NewStrongPassword456!"
        });
        Assert.Equal(HttpStatusCode.Forbidden, confirm.StatusCode);
        var problem = await confirm.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("account_suspended", problem.GetProperty("code").GetString());
    }

    [Fact]
    public async Task OpenApiDocumentIncludesPasswordResetEndpoints()
    {
        var store = new InMemoryPasswordResetStore();
        var clock = new TestClock(DateTimeOffset.UtcNow);
        using var app = CreateApp(store, clock);
        using var client = app.CreateClient();

        using var response = await client.GetAsync("/openapi/v1.json");
        response.EnsureSuccessStatusCode();
        var openApi = await response.Content.ReadFromJsonAsync<JsonElement>();
        var paths = openApi.GetProperty("paths");

        Assert.True(paths.TryGetProperty("/api/auth/password-reset/requests", out var requestPath));
        Assert.True(requestPath.TryGetProperty("post", out _));
        Assert.True(paths.TryGetProperty("/api/auth/password-reset/confirm", out var confirmPath));
        Assert.True(confirmPath.TryGetProperty("post", out _));
    }

    [PostgresFact]
    public async Task PostgresPasswordResetFlowWorksEndToEnd()
    {
        using var app = CreatePostgresApp();
        using var client = app.CreateClient();

        var suffix = Guid.NewGuid().ToString("N")[..8];
        var subscriber = $"10{Random.Shared.Next(10_000_000, 99_999_999)}";
        var phone = $"0{subscriber}";
        var email = $"pg-reset-{suffix}@example.com";

        var registered = await RegisterAsync(client, phone, email);
        var userId = registered.GetProperty("userId").GetGuid();
        var walletId = registered.GetProperty("wallet").GetProperty("walletId").GetGuid();

        var login1 = await LoginAsync(client, phone, "StrongPassword123!");
        var login2 = await LoginAsync(client, email, "StrongPassword123!");
        var r1 = login1.GetProperty("refreshToken").GetString()!;
        var r2 = login2.GetProperty("refreshToken").GetString()!;

        using var knownReq = await client.PostAsJsonAsync("/api/auth/password-reset/requests",
            new { address = email });
        using var unknownReq = await client.PostAsJsonAsync("/api/auth/password-reset/requests",
            new { address = $"missing-{suffix}@example.com" });

        Assert.Equal(HttpStatusCode.Accepted, knownReq.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, unknownReq.StatusCode);
        Assert.Equal(await knownReq.Content.ReadAsStringAsync(), await unknownReq.Content.ReadAsStringAsync());

        var smsProvider = app.Services.GetRequiredService<MockSmsProvider>();
        var sentSms = Assert.Single(smsProvider.SentMessages, msg => msg.Destination == $"+20{subscriber}");
        var resetToken = ExtractResetToken(sentSms.Body);

        const string newPassword = "UpdatedPgPassword789!";
        using var confirm = await client.PostAsJsonAsync("/api/auth/password-reset/confirm", new
        {
            token = resetToken,
            newPassword
        });
        Assert.Equal(HttpStatusCode.NoContent, confirm.StatusCode);

        // Single-use token cannot be reused
        using var reuse = await client.PostAsJsonAsync("/api/auth/password-reset/confirm", new
        {
            token = resetToken,
            newPassword = "AnotherPassword999!"
        });
        Assert.Equal(HttpStatusCode.Unauthorized, reuse.StatusCode);

        // Old password fails; old refresh tokens fail; new password succeeds and preserves wallet ownership
        using var oldPasswordLogin = await client.PostAsJsonAsync("/api/auth/login", new
        {
            identifier = phone,
            password = "StrongPassword123!"
        });
        Assert.Equal(HttpStatusCode.Unauthorized, oldPasswordLogin.StatusCode);

        using var refreshAfter1 = await client.PostAsJsonAsync("/api/auth/refresh", new { refreshToken = r1 });
        using var refreshAfter2 = await client.PostAsJsonAsync("/api/auth/refresh", new { refreshToken = r2 });
        Assert.Equal(HttpStatusCode.Unauthorized, refreshAfter1.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, refreshAfter2.StatusCode);

        var newLogin = await LoginAsync(client, email, newPassword);
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", newLogin.GetProperty("accessToken").GetString()!);
        using var walletResponse = await client.GetAsync("/api/wallets/me");
        Assert.Equal(HttpStatusCode.OK, walletResponse.StatusCode);
        var walletBody = await walletResponse.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(walletId, walletBody.GetProperty("walletId").GetGuid());
        Assert.Equal(userId, walletBody.GetProperty("ownerId").GetGuid());

        await using var connection = new NpgsqlConnection(Environment.GetEnvironmentVariable("PAYLINK_TEST_DB_OWNER"));
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT
                (SELECT count(*) FROM recovery_tokens WHERE "UserId" = @userId AND "UsedAt" IS NOT NULL),
                (SELECT count(*) FROM session_families WHERE "UserId" = @userId AND "RevocationReason" = 'password_reset'),
                (SELECT count(*) FROM sessions s
                 JOIN session_families f ON f."Id" = s."FamilyId"
                 WHERE s."UserId" = @userId AND f."RevocationReason" = 'password_reset' AND s."RevokedAt" IS NULL),
                (SELECT count(*) FROM wallets WHERE "Id" = @walletId AND "OwnerId" = @userId),
                (SELECT count(*) FROM audit_logs WHERE "ActorUserId" = @userId AND "Action" = 'password_reset_confirmed')
            """, connection);
        command.Parameters.AddWithValue("userId", userId);
        command.Parameters.AddWithValue("walletId", walletId);

        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(1L, reader.GetInt64(0));
        Assert.Equal(2L, reader.GetInt64(1));
        Assert.Equal(0L, reader.GetInt64(2));
        Assert.Equal(1L, reader.GetInt64(3));
        Assert.Equal(1L, reader.GetInt64(4));
    }

    private static async Task<JsonElement> RegisterAsync(HttpClient client, string phone, string email)
    {
        using var response = await client.PostAsJsonAsync("/api/auth/register", new
        {
            name = "Test Customer",
            email,
            phone,
            password = "StrongPassword123!"
        });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static async Task<JsonElement> LoginAsync(HttpClient client, string identifier, string password)
    {
        using var response = await client.PostAsJsonAsync("/api/auth/login", new
        {
            identifier,
            password
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static string ExtractResetToken(string messageBody)
    {
        var match = ResetTokenRegex().Match(messageBody);
        Assert.True(match.Success, $"Expected reset code in SMS body: {messageBody}");
        return match.Groups[1].Value;
    }

    [GeneratedRegex(@"Use code ([^\s]+) to reset your PayLink password", RegexOptions.CultureInvariant)]
    private static partial Regex ResetTokenRegex();

    private static WebApplicationFactory<AuthController> CreateApp(
        InMemoryPasswordResetStore store,
        TestClock clock) =>
        new WebApplicationFactory<AuthController>().WithWebHostBuilder(host =>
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
                services.RemoveAll<TimeProvider>();
                services.RemoveAll<IAccountRegistrationStore>();
                services.RemoveAll<IAuthSessionStore>();
                services.RemoveAll<IPasswordResetStore>();
                services.RemoveAll<IWalletReadStore>();
                services.RemoveAll<IBillerCatalog>();

                services.AddSingleton<TimeProvider>(clock);
                services.AddSingleton<IAccountRegistrationStore>(store);
                services.AddSingleton<IAuthSessionStore>(store);
                services.AddSingleton<IPasswordResetStore>(store);
                services.AddSingleton<IWalletReadStore>(store);
                services.AddSingleton<IBillerCatalog>(new StubBillerCatalog());
            });
        });

    private static WebApplicationFactory<AuthController> CreatePostgresApp() =>
        new WebApplicationFactory<AuthController>().WithWebHostBuilder(host =>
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

    private sealed class TestClock(DateTimeOffset startUtc) : TimeProvider
    {
        private DateTimeOffset now = startUtc;
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan delta) => now = now.Add(delta);
    }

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

    private sealed class InMemoryPasswordResetStore :
        IAccountRegistrationStore,
        IAuthSessionStore,
        IPasswordResetStore,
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
        private readonly Dictionary<string, PasswordResetToken> resetTokensByHash = new(StringComparer.Ordinal);
        private readonly List<PasswordResetAuditEntry> audits = [];

        public IReadOnlyList<PasswordResetAuditEntry> Audits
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
            CancellationToken cancellationToken)
        {
            lock (gate)
            {
                if (usersByPhone.ContainsKey(account.Phone.Value))
                {
                    return Task.FromResult(AccountRegistrationOutcome.DuplicatePhone);
                }

                if (usersByEmail.ContainsKey(account.Email.Value))
                {
                    return Task.FromResult(AccountRegistrationOutcome.DuplicateEmail);
                }

                var user = new UserAccountRecord(
                    account.UserId,
                    account.Name,
                    account.Email,
                    account.Phone,
                    account.PasswordHash,
                    account.Role,
                    account.KycTier,
                    account.Status);

                var wallet = new WalletSummary(
                    account.WalletId,
                    account.UserId,
                    account.Currency,
                    0.00m,
                    0.00m,
                    account.CreatedAt);

                usersById[user.Id] = user;
                usersByEmail[user.Email.Value] = user;
                usersByPhone[user.Phone.Value] = user;
                walletsByOwner[user.Id] = wallet;
                walletsById[wallet.WalletId] = wallet;
                return Task.FromResult(AccountRegistrationOutcome.Created);
            }
        }

        public void SuspendUser(string normalizedEmail)
        {
            lock (gate)
            {
                var existing = usersByEmail[normalizedEmail];
                var updated = existing with { Status = AccountStatus.Suspended };
                usersById[updated.Id] = updated;
                usersByEmail[updated.Email.Value] = updated;
                usersByPhone[updated.Phone.Value] = updated;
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

        public Task CreateTokenAsync(PasswordResetToken token, CancellationToken cancellationToken)
        {
            lock (gate)
            {
                resetTokensByHash[token.TokenHash] = CloneToken(token);
                return Task.CompletedTask;
            }
        }

        public Task<PasswordResetTokenLookup?> FindTokenWithUserAsync(
            string tokenHash,
            CancellationToken cancellationToken)
        {
            lock (gate)
            {
                if (!resetTokensByHash.TryGetValue(tokenHash, out var storedToken)
                    || !usersById.TryGetValue(storedToken.UserId, out var user))
                {
                    return Task.FromResult<PasswordResetTokenLookup?>(null);
                }

                return Task.FromResult<PasswordResetTokenLookup?>(
                    new PasswordResetTokenLookup(CloneToken(storedToken), user));
            }
        }

        public Task<PasswordResetSaveOutcome> ConfirmResetAsync(
            PasswordResetToken token,
            string newPasswordHash,
            PasswordResetAuditEntry audit,
            DateTimeOffset revokedAt,
            CancellationToken cancellationToken)
        {
            lock (gate)
            {
                if (!resetTokensByHash.TryGetValue(token.TokenHash, out var storedToken)
                    || storedToken.IsUsed
                    || !usersById.TryGetValue(token.UserId, out var existingUser))
                {
                    return Task.FromResult(PasswordResetSaveOutcome.ConcurrencyConflict);
                }

                resetTokensByHash[token.TokenHash] = CloneToken(token);

                var updatedUser = existingUser with { PasswordHash = newPasswordHash };
                usersById[updatedUser.Id] = updatedUser;
                usersByEmail[updatedUser.Email.Value] = updatedUser;
                usersByPhone[updatedUser.Phone.Value] = updatedUser;

                foreach (var (familyId, stored) in familiesById.ToArray())
                {
                    if (stored.Family.UserId == updatedUser.Id && !stored.Family.IsRevoked)
                    {
                        var copy = CloneFamily(stored.Family);
                        copy.RevokeFamily(revokedAt, "password_reset");
                        familiesById[familyId] = new StoredFamily(copy, stored.Version + 1);
                    }
                }

                audits.Add(audit);
                return Task.FromResult(PasswordResetSaveOutcome.Saved);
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

        private static PasswordResetToken CloneToken(PasswordResetToken source) =>
            new(source.TokenHash, source.UserId, source.CreatedAt, source.ExpiresAt, source.UsedAt);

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
