using System.Security.Claims;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Routing;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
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

public sealed class AuthSessionApiTests
{
    private const string Issuer = "paylink-auth-session-tests";
    private const string Audience = "paylink-test-api";
    private const string Key = "integration-test-only-paylink-session-signing-key";

    [Fact]
    public async Task ControllerAccessMatrixDeniesAnonymousExpiredAndWrongRoleRequests()
    {
        using var app = CreateApp(new InMemoryAccountsAndSessionsStore());
        using var client = app.CreateClient();
        var endpoints = app.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>().Where(e => e.Metadata.GetMetadata<ControllerActionDescriptor>() != null);
        var matrix = new List<string>();
        string[] roles = ["Customer", "Agent", "Support", "Admin", "Auditor"];
        var tokens = roles.ToDictionary(role => role, role => TestToken(role, DateTime.UtcNow.AddMinutes(5)));
        var expired = TestToken("Admin", DateTime.UtcNow.AddHours(-1));
        foreach (var endpoint in endpoints)
        {
            var policies = endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>();
            var anonymous = endpoint.Metadata.GetMetadata<IAllowAnonymous>() != null || policies.Count == 0;
            var allowed = roles.Where(role => policies.All(p =>
                string.IsNullOrWhiteSpace(p.Roles) || p.Roles.Split(',').Contains(role))).ToArray();
            var path = "/" + endpoint.RoutePattern.RawText!.TrimStart('/');
            foreach (var method in endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()!.HttpMethods)
            {
                matrix.Add($"{method} {path} {(anonymous ? "NoBearer" : string.Join(',', allowed))}");
                if (anonymous) continue;
                var url = Regex.Replace(path, @"\{[^}]+\}", "11111111-1111-1111-1111-111111111111");
                await Denied(null, HttpStatusCode.Unauthorized);
                await Denied(expired, HttpStatusCode.Unauthorized);
                foreach (var role in roles.Except(allowed))
                    await Denied(tokens[role], HttpStatusCode.Forbidden);

                async Task Denied(string? token, HttpStatusCode expected)
                {
                    using var request = new HttpRequestMessage(new HttpMethod(method), url);
                    if (token != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                    using var response = await client.SendAsync(request);
                    Assert.True(response.StatusCode == expected, $"{method} {path} expected {expected}, got {response.StatusCode}");
                    Assert.True(response.Headers.CacheControl?.NoStore);
                }
            }
        }
        matrix.Sort(StringComparer.Ordinal);
        Assert.Equal(File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "controller-access.txt")), matrix);
    }

    private static string TestToken(string role, DateTime expiry)
    {
        var credentials = new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(Key)), SecurityAlgorithms.HmacSha256);
        var token = new JwtSecurityToken(Issuer, Audience,
            [new Claim("sub", Guid.NewGuid().ToString()), new Claim("role", role)],
            expires: expiry, signingCredentials: credentials);
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    [Fact]
    public async Task BrowserCookiesRequireExplicitSameOriginAndMatchingAccount()
    {
        using var app = CreateApp(new InMemoryAccountsAndSessionsStore());
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        const string email = "browser@example.org";
        const string password = "StrongPassword123!";
        using var register = await client.PostAsJsonAsync("/api/auth/register", new
        {
            name = "Browser Test",
            email,
            phone = "01012345678",
            password
        });
        register.EnsureSuccessStatusCode();
        client.DefaultRequestHeaders.Add("X-PayLink-Web", "1");
        using var login = await client.PostAsJsonAsync("/api/auth/login", new { identifier = email, password });
        login.EnsureSuccessStatusCode();
        var metadata = await login.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(metadata.TryGetProperty("accessToken", out _));
        Assert.False(metadata.TryGetProperty("refreshToken", out _));
        Assert.Equal("Cookie", metadata.GetProperty("tokenType").GetString());
        var cookies = login.Headers.GetValues("Set-Cookie").ToList();
        Assert.Equal(2, cookies.Count);
        Assert.All(cookies, cookie =>
        {
            Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("secure", cookie, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("samesite=strict", cookie, StringComparison.OrdinalIgnoreCase);
        });
        const string endpoint = "/api/billers";
        client.DefaultRequestHeaders.Add("X-PayLink-User", Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(endpoint)).StatusCode);
        client.DefaultRequestHeaders.Remove("X-PayLink-User");
        client.DefaultRequestHeaders.Add("X-PayLink-User", metadata.GetProperty("userId").GetString());
        client.DefaultRequestHeaders.Add("Sec-Fetch-Site", "cross-site");
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(endpoint)).StatusCode);
        client.DefaultRequestHeaders.Remove("Sec-Fetch-Site");
        using var catalog = await client.GetAsync(endpoint);
        catalog.EnsureSuccessStatusCode();
        Assert.True(catalog.Headers.CacheControl?.NoStore);
        client.DefaultRequestHeaders.Remove("X-PayLink-Web");
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(endpoint)).StatusCode);
    }

    [Fact]
    public async Task LoginWithEmailOrPhoneIssuesShortLivedJwtAndRotatingRefreshToken()
    {
        var store = new InMemoryAccountsAndSessionsStore();
        using var app = CreateApp(store);
        using var client = app.CreateClient();

        using var register = await client.PostAsJsonAsync("/api/auth/register", new
        {
            name = "Sara Ahmed",
            email = "sara.ahmed@example.com",
            phone = "01012345678",
            password = "StrongPassword123!"
        });
        Assert.Equal(HttpStatusCode.Created, register.StatusCode);

        using var phoneLogin = await client.PostAsJsonAsync("/api/auth/login", new
        {
            identifier = "+20 10-1234-5678",
            password = "StrongPassword123!"
        });
        Assert.Equal(HttpStatusCode.OK, phoneLogin.StatusCode);
        var phoneTokens = await phoneLogin.Content.ReadFromJsonAsync<JsonElement>();
        var accessToken = phoneTokens.GetProperty("accessToken").GetString()!;
        var refreshToken = phoneTokens.GetProperty("refreshToken").GetString()!;
        var accessExpires = phoneTokens.GetProperty("accessTokenExpiresAt").GetDateTimeOffset();
        var refreshExpires = phoneTokens.GetProperty("refreshTokenExpiresAt").GetDateTimeOffset();

        Assert.Equal("Bearer", phoneTokens.GetProperty("tokenType").GetString());
        Assert.Equal("Customer", phoneTokens.GetProperty("role").GetString());
        Assert.Equal("Basic", phoneTokens.GetProperty("kycTier").GetString());
        Assert.Equal("Active", phoneTokens.GetProperty("status").GetString());
        Assert.False(string.IsNullOrWhiteSpace(accessToken));
        Assert.False(string.IsNullOrWhiteSpace(refreshToken));
        Assert.InRange(accessExpires - DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(16));
        Assert.True(refreshExpires > accessExpires.AddDays(1));

        var validated = new JwtSecurityTokenHandler().ValidateToken(
            accessToken,
            new TokenValidationParameters
            {
                ValidIssuer = Issuer,
                ValidAudience = Audience,
                IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(Key)),
                ValidAlgorithms = [SecurityAlgorithms.HmacSha256]
            },
            out _);
        Assert.Equal("Customer", validated.FindFirst(System.Security.Claims.ClaimTypes.Role)?.Value
            ?? validated.FindFirst("role")?.Value);
        Assert.Equal("Basic", validated.FindFirst("kyc_tier")?.Value);

        // Confirm the issued short-lived JWT works on an [Authorize] endpoint.
        using var authedRequest = new HttpRequestMessage(HttpMethod.Get, "/api/billers");
        authedRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var authedResponse = await client.SendAsync(authedRequest);
        Assert.Equal(HttpStatusCode.OK, authedResponse.StatusCode);

        using var emailLogin = await client.PostAsJsonAsync("/api/auth/login", new
        {
            email = "SARA.AHMED@EXAMPLE.COM",
            password = "StrongPassword123!"
        });
        Assert.Equal(HttpStatusCode.OK, emailLogin.StatusCode);
    }

    [Fact]
    public async Task LoginRejectsInvalidCredentialsAndSuspendedAccounts()
    {
        var store = new InMemoryAccountsAndSessionsStore();
        using var app = CreateApp(store);
        using var client = app.CreateClient();

        using var register = await client.PostAsJsonAsync("/api/auth/register", new
        {
            name = "Sara Ahmed",
            email = "sara@example.com",
            phone = "01012345678",
            password = "StrongPassword123!"
        });
        Assert.Equal(HttpStatusCode.Created, register.StatusCode);

        using var wrongPassword = await client.PostAsJsonAsync("/api/auth/login", new
        {
            identifier = "01012345678",
            password = "WrongPassword123!"
        });
        Assert.Equal(HttpStatusCode.Unauthorized, wrongPassword.StatusCode);

        using var unknownUser = await client.PostAsJsonAsync("/api/auth/login", new
        {
            identifier = "01199999999",
            password = "StrongPassword123!"
        });
        Assert.Equal(HttpStatusCode.Unauthorized, unknownUser.StatusCode);

        store.SuspendUser("sara@example.com");
        using var suspendedLogin = await client.PostAsJsonAsync("/api/auth/login", new
        {
            identifier = "sara@example.com",
            password = "StrongPassword123!"
        });
        Assert.Equal(HttpStatusCode.Forbidden, suspendedLogin.StatusCode);
    }

    [Fact]
    public async Task ReplayingRetiredRefreshTokenRevokesEntireSessionFamily()
    {
        var store = new InMemoryAccountsAndSessionsStore();
        using var app = CreateApp(store);
        using var client = app.CreateClient();

        await RegisterAsync(client, "01012345678", "sara@example.com");

        using var loginResponse = await client.PostAsJsonAsync("/api/auth/login", new
        {
            identifier = "01012345678",
            password = "StrongPassword123!"
        });
        Assert.Equal(HttpStatusCode.OK, loginResponse.StatusCode);
        var r1 = (await loginResponse.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("refreshToken").GetString()!;

        using var firstRefresh = await client.PostAsJsonAsync("/api/auth/refresh", new { refreshToken = r1 });
        Assert.Equal(HttpStatusCode.OK, firstRefresh.StatusCode);
        var r2 = (await firstRefresh.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("refreshToken").GetString()!;
        Assert.NotEqual(r1, r2);

        using var secondRefresh = await client.PostAsJsonAsync("/api/auth/refresh", new { refreshToken = r2 });
        Assert.Equal(HttpStatusCode.OK, secondRefresh.StatusCode);
        var r3 = (await secondRefresh.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("refreshToken").GetString()!;
        Assert.NotEqual(r2, r3);

        // Replay retired token r1 -> must return 401 and revoke the entire token family (including active r3).
        using var replay = await client.PostAsJsonAsync("/api/auth/refresh", new { refreshToken = r1 });
        Assert.Equal(HttpStatusCode.Unauthorized, replay.StatusCode);
        var replayProblem = await replay.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("refresh_token_reused", replayProblem.GetProperty("code").GetString());

        using var activeAfterCompromise = await client.PostAsJsonAsync("/api/auth/refresh", new { refreshToken = r3 });
        Assert.Equal(HttpStatusCode.Unauthorized, activeAfterCompromise.StatusCode);
        var activeProblem = await activeAfterCompromise.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("session_revoked", activeProblem.GetProperty("code").GetString());
    }

    [Fact]
    public async Task LogoutInvalidatesSessionAndBlocksRefresh()
    {
        var store = new InMemoryAccountsAndSessionsStore();
        using var app = CreateApp(store);
        using var client = app.CreateClient();

        await RegisterAsync(client, "01234567890", "logout@example.com");

        using var loginResponse = await client.PostAsJsonAsync("/api/auth/login", new
        {
            identifier = "01234567890",
            password = "StrongPassword123!"
        });
        Assert.Equal(HttpStatusCode.OK, loginResponse.StatusCode);
        var refreshToken = (await loginResponse.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("refreshToken").GetString()!;

        using var logout = await client.PostAsJsonAsync("/api/auth/logout", new { refreshToken });
        Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);

        using var refreshAfterLogout = await client.PostAsJsonAsync("/api/auth/refresh", new { refreshToken });
        Assert.Equal(HttpStatusCode.Unauthorized, refreshAfterLogout.StatusCode);
        var problem = await refreshAfterLogout.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("session_revoked", problem.GetProperty("code").GetString());
    }

    [Fact]
    public async Task ConcurrentRefreshRaceRevokesFamilyWhenSecondRequestReplaysRetiredToken()
    {
        var store = new InMemoryAccountsAndSessionsStore();
        using var app = CreateApp(store);
        using var client = app.CreateClient();

        await RegisterAsync(client, "01512345678", "race@example.com");

        using var loginResponse = await client.PostAsJsonAsync("/api/auth/login", new
        {
            identifier = "01512345678",
            password = "StrongPassword123!"
        });
        Assert.Equal(HttpStatusCode.OK, loginResponse.StatusCode);
        var r1 = (await loginResponse.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("refreshToken").GetString()!;

        var responses = await Task.WhenAll(
            client.PostAsJsonAsync("/api/auth/refresh", new { refreshToken = r1 }),
            client.PostAsJsonAsync("/api/auth/refresh", new { refreshToken = r1 }));

        var statuses = responses.Select(r => r.StatusCode).ToArray();
        string? winnerRefresh = null;
        foreach (var response in responses)
        {
            using (response)
            {
                if (response.StatusCode == HttpStatusCode.OK)
                {
                    winnerRefresh = (await response.Content.ReadFromJsonAsync<JsonElement>())
                        .GetProperty("refreshToken").GetString();
                }
            }
        }

        Assert.Contains(HttpStatusCode.OK, statuses);
        Assert.Contains(HttpStatusCode.Unauthorized, statuses);
        Assert.NotNull(winnerRefresh);

        // Because the losing concurrent request replayed a retired token, the whole family is now revoked.
        using var afterRace = await client.PostAsJsonAsync("/api/auth/refresh", new { refreshToken = winnerRefresh });
        Assert.Equal(HttpStatusCode.Unauthorized, afterRace.StatusCode);
    }

    [PostgresFact]
    public async Task PostgresLoginRefreshReplayRevocationAndLogoutWorkEndToEnd()
    {
        using var app = CreatePostgresApp();
        using var client = app.CreateClient();

        var suffix = Guid.NewGuid().ToString("N")[..8];
        var subscriber = $"11{Random.Shared.Next(10_000_000, 99_999_999)}";
        var phone = $"0{subscriber}";
        var email = $"login-{suffix}@example.com";

        await RegisterAsync(client, phone, email);

        using var login = await client.PostAsJsonAsync("/api/auth/login", new
        {
            identifier = phone,
            password = "StrongPassword123!"
        });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var loginBody = await login.Content.ReadFromJsonAsync<JsonElement>();
        var userId = loginBody.GetProperty("userId").GetGuid();
        var r1 = loginBody.GetProperty("refreshToken").GetString()!;

        using var refresh = await client.PostAsJsonAsync("/api/auth/refresh", new { refreshToken = r1 });
        Assert.Equal(HttpStatusCode.OK, refresh.StatusCode);
        var r2 = (await refresh.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("refreshToken").GetString()!;

        // Replay retired r1 -> 401 and family revoked in PostgreSQL
        using var replay = await client.PostAsJsonAsync("/api/auth/refresh", new { refreshToken = r1 });
        Assert.Equal(HttpStatusCode.Unauthorized, replay.StatusCode);
        using var afterReplay = await client.PostAsJsonAsync("/api/auth/refresh", new { refreshToken = r2 });
        Assert.Equal(HttpStatusCode.Unauthorized, afterReplay.StatusCode);

        // Fresh login + logout -> 204 and refresh blocked
        using var secondLogin = await client.PostAsJsonAsync("/api/auth/login", new
        {
            identifier = email,
            password = "StrongPassword123!"
        });
        Assert.Equal(HttpStatusCode.OK, secondLogin.StatusCode);
        var r3 = (await secondLogin.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("refreshToken").GetString()!;

        using var logout = await client.PostAsJsonAsync("/api/auth/logout", new { refreshToken = r3 });
        Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);

        using var afterLogout = await client.PostAsJsonAsync("/api/auth/refresh", new { refreshToken = r3 });
        Assert.Equal(HttpStatusCode.Unauthorized, afterLogout.StatusCode);

        await using var connection = new NpgsqlConnection(Environment.GetEnvironmentVariable("PAYLINK_TEST_DB_OWNER"));
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT
                (SELECT count(*) FROM session_families WHERE "UserId" = @userId AND "RevocationReason" = 'refresh_token_reuse'),
                (SELECT count(*) FROM sessions WHERE "UserId" = @userId AND "RevokedAt" IS NULL)
            """, connection);
        command.Parameters.AddWithValue("userId", userId);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(1L, reader.GetInt64(0));
        Assert.Equal(0L, reader.GetInt64(1));
    }

    private static async Task RegisterAsync(HttpClient client, string phone, string email)
    {
        using var response = await client.PostAsJsonAsync("/api/auth/register", new
        {
            name = "Test Customer",
            email,
            phone,
            password = "StrongPassword123!"
        });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    private static WebApplicationFactory<AuthController> CreateApp(InMemoryAccountsAndSessionsStore store) =>
        new WebApplicationFactory<AuthController>().WithWebHostBuilder(host =>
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
                services.RemoveAll<IAuthSessionStore>();
                services.RemoveAll<IBillerCatalog>();
                services.AddSingleton<IAccountRegistrationStore>(store);
                services.AddSingleton<IAuthSessionStore>(store);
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

    private sealed class InMemoryAccountsAndSessionsStore : IAccountRegistrationStore, IAuthSessionStore
    {
        private readonly object gate = new();
        private readonly Dictionary<Guid, UserAccountRecord> usersById = new();
        private readonly Dictionary<string, UserAccountRecord> usersByEmail = new(StringComparer.Ordinal);
        private readonly Dictionary<string, UserAccountRecord> usersByPhone = new(StringComparer.Ordinal);
        private readonly Dictionary<Guid, StoredFamily> familiesById = new();
        private readonly Dictionary<string, Guid> familyIdByRefreshHash = new(StringComparer.Ordinal);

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

                usersById[user.Id] = user;
                usersByEmail[user.Email.Value] = user;
                usersByPhone[user.Phone.Value] = user;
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
                var snapshot = Clone(family);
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
                    new SessionFamilyLookup(Clone(stored.Family, stored.Version), matched.Id, user));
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
                    new SessionFamilyLookup(Clone(stored.Family, stored.Version), Guid.Empty, user));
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

                var updated = Clone(family);
                familiesById[family.Id] = new StoredFamily(updated, stored.Version + 1);
                foreach (var session in updated.Sessions)
                {
                    familyIdByRefreshHash[session.RefreshTokenHash] = family.Id;
                }

                return Task.FromResult(SessionSaveOutcome.Saved);
            }
        }

        private readonly Dictionary<SessionFamily, long> loadedVersions = new(ReferenceEqualityComparer.Instance);

        private SessionFamily Clone(SessionFamily source, long? trackVersion = null)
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
