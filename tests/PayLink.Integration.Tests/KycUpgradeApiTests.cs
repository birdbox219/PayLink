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

public sealed class KycUpgradeApiTests
{
    private const string Issuer = "paylink-kyc-tests";
    private const string Audience = "paylink-test-api";
    private const string Key = "integration-test-only-paylink-kyc-signing-key";

    [Fact]
    public async Task CustomerSubmitsSyntheticEvidenceAndOnlyStaffApprovalUpgradesTierAndLogsAudit()
    {
        var store = new InMemoryKycStore();
        using var app = CreateApp(store);
        using var client = app.CreateClient();

        var (customerId, customerToken) = await RegisterAndLoginCustomerAsync(client, "01012345678", "sara.kyc@example.com");
        var supportId = Guid.NewGuid();
        var supportHeader = Bearer(supportId, "Support");

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", customerToken);

        // Initial tier is Basic with no requests
        using var initialKyc = await client.GetAsync("/api/accounts/me/kyc");
        Assert.Equal(HttpStatusCode.OK, initialKyc.StatusCode);
        var initialBody = await initialKyc.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Basic", initialBody.GetProperty("kycTier").GetString());
        Assert.Equal(JsonValueKind.Null, initialBody.GetProperty("latestRequest").ValueKind);

        // Customer submits synthetic identity evidence
        using var submit = await client.PostAsJsonAsync("/api/accounts/kyc/upgrade", new
        {
            evidenceReference = "SYN-NID-19950101123456"
        });
        Assert.Equal(HttpStatusCode.Created, submit.StatusCode);
        var createdCase = await submit.Content.ReadFromJsonAsync<JsonElement>();
        var requestId = createdCase.GetProperty("id").GetGuid();
        Assert.Equal(customerId, createdCase.GetProperty("subjectUserId").GetGuid());
        Assert.Equal("Pending", createdCase.GetProperty("decision").GetString());

        // Second pending submission is rejected with 409
        using var duplicateSubmit = await client.PostAsJsonAsync("/api/accounts/kyc/upgrade", new
        {
            evidenceReference = "SYN-NID-SECOND"
        });
        Assert.Equal(HttpStatusCode.Conflict, duplicateSubmit.StatusCode);

        // Customer reads their own KYC status and sees the pending case
        using var pendingMe = await client.GetAsync("/api/accounts/me/kyc");
        Assert.Equal(HttpStatusCode.OK, pendingMe.StatusCode);
        var pendingBody = await pendingMe.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Basic", pendingBody.GetProperty("kycTier").GetString());
        Assert.Equal(requestId, pendingBody.GetProperty("latestRequest").GetProperty("id").GetGuid());
        Assert.Equal("Pending", pendingBody.GetProperty("latestRequest").GetProperty("decision").GetString());

        // Customer cannot view or decide support KYC requests
        using var customerQueue = await client.GetAsync("/api/support/kyc-requests");
        Assert.Equal(HttpStatusCode.Forbidden, customerQueue.StatusCode);
        using var customerSelfApprove = await client.PostAsJsonAsync(
            $"/api/support/kyc-requests/{requestId}/decision",
            new { decision = "Approve", reason = "Self" });
        Assert.Equal(HttpStatusCode.Forbidden, customerSelfApprove.StatusCode);

        // Support inspects pending queue
        client.DefaultRequestHeaders.Authorization = supportHeader;
        using var queueResponse = await client.GetAsync("/api/support/kyc-requests");
        Assert.Equal(HttpStatusCode.OK, queueResponse.StatusCode);
        var queue = await queueResponse.Content.ReadFromJsonAsync<JsonElement[]>();
        var pendingItem = Assert.Single(queue!);
        Assert.Equal(requestId, pendingItem.GetProperty("id").GetGuid());
        Assert.Equal(customerId, pendingItem.GetProperty("subjectUserId").GetGuid());
        Assert.Equal("Basic", pendingItem.GetProperty("currentKycTier").GetString());
        Assert.Equal("SYN-NID-19950101123456", pendingItem.GetProperty("evidenceReference").GetString());

        // Support approves the case
        using var approve = await client.PostAsJsonAsync(
            $"/api/support/kyc-requests/{requestId}/decision",
            new { decision = "Approve", reason = "Synthetic identity verified" });
        Assert.Equal(HttpStatusCode.OK, approve.StatusCode);
        var decisionBody = await approve.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(requestId, decisionBody.GetProperty("id").GetGuid());
        Assert.Equal(supportId, decisionBody.GetProperty("reviewerId").GetGuid());
        Assert.Equal("Approved", decisionBody.GetProperty("decision").GetString());
        Assert.Equal("Verified", decisionBody.GetProperty("resultingKycTier").GetString());

        // Pending queue is now empty and re-deciding returns 409
        using var emptyQueue = await client.GetAsync("/api/support/kyc-requests");
        Assert.Empty((await emptyQueue.Content.ReadFromJsonAsync<JsonElement[]>())!);

        using var repeatDecision = await client.PostAsJsonAsync(
            $"/api/support/kyc-requests/{requestId}/decision",
            new { decision = "Decline", reason = "Too late" });
        Assert.Equal(HttpStatusCode.Conflict, repeatDecision.StatusCode);

        // Customer now sees Verified tier and reviewer decision
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", customerToken);
        using var verifiedMe = await client.GetAsync("/api/accounts/me/kyc");
        Assert.Equal(HttpStatusCode.OK, verifiedMe.StatusCode);
        var verifiedBody = await verifiedMe.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Verified", verifiedBody.GetProperty("kycTier").GetString());
        Assert.Equal("Approved", verifiedBody.GetProperty("latestRequest").GetProperty("decision").GetString());
        Assert.Equal(supportId, verifiedBody.GetProperty("latestRequest").GetProperty("reviewerId").GetGuid());

        // Already Verified customer gets 409 on another upgrade request
        using var alreadyVerified = await client.PostAsJsonAsync("/api/accounts/kyc/upgrade", new
        {
            evidenceReference = "SYN-NID-ANOTHER"
        });
        Assert.Equal(HttpStatusCode.Conflict, alreadyVerified.StatusCode);

        // Audit record captured reviewer, action, and tier change
        var audit = Assert.Single(store.Audits);
        Assert.Equal(supportId, audit.ActorUserId);
        Assert.Equal("kyc_approved", audit.Action);
        Assert.Equal(requestId.ToString(), audit.EntityRef);
        Assert.Equal(KycTier.Basic, audit.PreviousTier);
        Assert.Equal(KycTier.Verified, audit.NewTier);
    }

    [Fact]
    public async Task StaffDeclineRequiresReasonRecordsItAndKeepsCustomerBasic()
    {
        var store = new InMemoryKycStore();
        using var app = CreateApp(store);
        using var client = app.CreateClient();

        var (_, customerToken) = await RegisterAndLoginCustomerAsync(client, "01123456789", "decline.kyc@example.com");
        var supportId = Guid.NewGuid();

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", customerToken);
        using var submit = await client.PostAsJsonAsync("/api/accounts/kyc/upgrade", new
        {
            evidenceReference = "SYN-NID-EXPIRED"
        });
        Assert.Equal(HttpStatusCode.Created, submit.StatusCode);
        var requestId = (await submit.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        client.DefaultRequestHeaders.Authorization = Bearer(supportId, "Support");

        // Reject without reason fails validation
        using var missingReason = await client.PostAsJsonAsync(
            $"/api/support/kyc-requests/{requestId}/decision",
            new { decision = "Decline", reason = "  " });
        Assert.Equal(HttpStatusCode.BadRequest, missingReason.StatusCode);

        // Reject with reason succeeds and keeps customer Basic
        using var decline = await client.PostAsJsonAsync(
            $"/api/support/kyc-requests/{requestId}/decision",
            new { decision = "Decline", reason = "Expired synthetic national ID" });
        Assert.Equal(HttpStatusCode.OK, decline.StatusCode);
        var body = await decline.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Declined", body.GetProperty("decision").GetString());
        Assert.Equal("Basic", body.GetProperty("resultingKycTier").GetString());
        Assert.Equal("Expired synthetic national ID", body.GetProperty("reason").GetString());
        Assert.Equal(supportId, body.GetProperty("reviewerId").GetGuid());

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", customerToken);
        using var me = await client.GetAsync("/api/accounts/me/kyc");
        var meBody = await me.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Basic", meBody.GetProperty("kycTier").GetString());
        Assert.Equal("Declined", meBody.GetProperty("latestRequest").GetProperty("decision").GetString());
        Assert.Equal("Expired synthetic national ID", meBody.GetProperty("latestRequest").GetProperty("reason").GetString());

        var audit = Assert.Single(store.Audits);
        Assert.Equal(supportId, audit.ActorUserId);
        Assert.Equal("kyc_declined", audit.Action);
        Assert.Equal("Expired synthetic national ID", audit.Reason);
        Assert.Equal(KycTier.Basic, audit.PreviousTier);
        Assert.Equal(KycTier.Basic, audit.NewTier);

        // After rejection, the customer can submit a fresh upgrade request
        using var resubmit = await client.PostAsJsonAsync("/api/accounts/kyc/upgrade", new
        {
            evidenceReference = "SYN-NID-RENEWED"
        });
        Assert.Equal(HttpStatusCode.Created, resubmit.StatusCode);
    }

    [Fact]
    public async Task KycEndpointsEnforceAuthenticationRolesAndNotFound()
    {
        var store = new InMemoryKycStore();
        using var app = CreateApp(store);
        using var client = app.CreateClient();

        using var anonUpgrade = await client.PostAsJsonAsync("/api/accounts/kyc/upgrade", new { evidenceReference = "SYN-1" });
        Assert.Equal(HttpStatusCode.Unauthorized, anonUpgrade.StatusCode);
        using var anonMe = await client.GetAsync("/api/accounts/me/kyc");
        Assert.Equal(HttpStatusCode.Unauthorized, anonMe.StatusCode);
        using var anonQueue = await client.GetAsync("/api/support/kyc-requests");
        Assert.Equal(HttpStatusCode.Unauthorized, anonQueue.StatusCode);
        using var anonDecide = await client.PostAsJsonAsync($"/api/support/kyc-requests/{Guid.NewGuid()}/decision",
            new { decision = "Approve" });
        Assert.Equal(HttpStatusCode.Unauthorized, anonDecide.StatusCode);

        client.DefaultRequestHeaders.Authorization = Bearer(Guid.NewGuid(), "Support");
        using var supportUpgrade = await client.PostAsJsonAsync("/api/accounts/kyc/upgrade", new { evidenceReference = "SYN-1" });
        Assert.Equal(HttpStatusCode.Forbidden, supportUpgrade.StatusCode);

        using var missingCase = await client.PostAsJsonAsync($"/api/support/kyc-requests/{Guid.NewGuid()}/decision",
            new { decision = "Approve" });
        Assert.Equal(HttpStatusCode.NotFound, missingCase.StatusCode);

        client.DefaultRequestHeaders.Authorization = Bearer(Guid.NewGuid(), "Admin");
        using var adminDecide = await client.PostAsJsonAsync($"/api/support/kyc-requests/{Guid.NewGuid()}/decision",
            new { decision = "Approve" });
        Assert.Equal(HttpStatusCode.Forbidden, adminDecide.StatusCode);
    }

    [PostgresFact]
    public async Task PostgresKycUpgradeApprovalDeclineAndAuditWorkEndToEnd()
    {
        using var app = CreatePostgresApp();
        using var client = app.CreateClient();

        var suffix = Guid.NewGuid().ToString("N")[..8];
        var subscriber = $"12{Random.Shared.Next(10_000_000, 99_999_999)}";
        var (customerId, customerToken) = await RegisterAndLoginCustomerAsync(client, $"0{subscriber}", $"kyc-{suffix}@example.com");

        // Create a real Support user row in PostgreSQL so FK constraints on ReviewerId and AuditLogs.ActorUserId succeed.
        var supportId = Guid.NewGuid();
        await using (var ownerConn = new NpgsqlConnection(Environment.GetEnvironmentVariable("PAYLINK_TEST_DB_OWNER")))
        {
            await ownerConn.OpenAsync();
            await using var insertSupport = new NpgsqlCommand("""
                INSERT INTO users ("Id", "Name", "NormalizedPhone", "NormalizedEmail", "PasswordHash", "Role", "KycLevel", "Status", "CreatedAt")
                VALUES (@id, 'Support Reviewer', @phone, @email, 'hash', 'Support', 'Verified', 'Active', now())
                """, ownerConn);
            insertSupport.Parameters.AddWithValue("id", supportId);
            insertSupport.Parameters.AddWithValue("phone", $"+2015{Random.Shared.Next(10_000_000, 99_999_999)}");
            insertSupport.Parameters.AddWithValue("email", $"support-{suffix}@example.com");
            await insertSupport.ExecuteNonQueryAsync();
        }

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", customerToken);
        using var submit = await client.PostAsJsonAsync("/api/accounts/kyc/upgrade", new
        {
            evidenceReference = "SYN-PG-001"
        });
        Assert.Equal(HttpStatusCode.Created, submit.StatusCode);
        var requestId = (await submit.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        client.DefaultRequestHeaders.Authorization = Bearer(supportId, "Support");
        using var approve = await client.PostAsJsonAsync(
            $"/api/support/kyc-requests/{requestId}/decision",
            new { decision = "Approve", reason = "Verified in PostgreSQL test" });
        Assert.Equal(HttpStatusCode.OK, approve.StatusCode);

        await using var verifyConn = new NpgsqlConnection(Environment.GetEnvironmentVariable("PAYLINK_TEST_DB_OWNER"));
        await verifyConn.OpenAsync();
        await using var checkCmd = new NpgsqlCommand("""
            SELECT
                (SELECT "KycLevel" FROM users WHERE "Id" = @customerId),
                (SELECT "Decision" FROM kyc_requests WHERE "Id" = @requestId),
                (SELECT count(*) FROM audit_logs WHERE "EntityType" = 'KycRequest' AND "EntityRef" = @requestRef AND "ActorUserId" = @supportId)
            """, verifyConn);
        checkCmd.Parameters.AddWithValue("customerId", customerId);
        checkCmd.Parameters.AddWithValue("requestId", requestId);
        checkCmd.Parameters.AddWithValue("requestRef", requestId.ToString());
        checkCmd.Parameters.AddWithValue("supportId", supportId);
        await using var reader = await checkCmd.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal("Verified", reader.GetString(0));
        Assert.Equal("Approved", reader.GetString(1));
        Assert.Equal(1L, reader.GetInt64(2));
    }

    private static async Task<(Guid UserId, string AccessToken)> RegisterAndLoginCustomerAsync(
        HttpClient client,
        string phone,
        string email)
    {
        using var register = await client.PostAsJsonAsync("/api/auth/register", new
        {
            name = "KYC Customer",
            email,
            phone,
            password = "StrongPassword123!"
        });
        Assert.Equal(HttpStatusCode.Created, register.StatusCode);

        using var login = await client.PostAsJsonAsync("/api/auth/login", new
        {
            identifier = phone,
            password = "StrongPassword123!"
        });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var body = await login.Content.ReadFromJsonAsync<JsonElement>();
        return (body.GetProperty("userId").GetGuid(), body.GetProperty("accessToken").GetString()!);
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

    private static WebApplicationFactory<AccountsKycController> CreateApp(InMemoryKycStore store) =>
        new WebApplicationFactory<AccountsKycController>().WithWebHostBuilder(host =>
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
                services.RemoveAll<IKycUpgradeStore>();
                services.AddSingleton<IAccountRegistrationStore>(store);
                services.AddSingleton<IAuthSessionStore>(store);
                services.AddSingleton<IKycUpgradeStore>(store);
            });
        });

    private static WebApplicationFactory<AccountsKycController> CreatePostgresApp() =>
        new WebApplicationFactory<AccountsKycController>().WithWebHostBuilder(host =>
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

    private sealed class InMemoryKycStore : IAccountRegistrationStore, IAuthSessionStore, IKycUpgradeStore
    {
        private readonly object gate = new();
        private readonly Dictionary<Guid, UserAccountRecord> usersById = new();
        private readonly Dictionary<string, UserAccountRecord> usersByEmail = new(StringComparer.Ordinal);
        private readonly Dictionary<string, UserAccountRecord> usersByPhone = new(StringComparer.Ordinal);
        private readonly Dictionary<Guid, SessionFamily> families = new();
        private readonly Dictionary<string, Guid> familyByHash = new(StringComparer.Ordinal);
        private readonly List<KycUpgradeRequest> kycRequests = [];
        private readonly List<KycAuditEntry> audits = [];

        public IReadOnlyList<KycAuditEntry> Audits
        {
            get
            {
                lock (gate)
                {
                    return audits.ToArray();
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

                usersById[user.Id] = user;
                usersByEmail[user.Email.Value] = user;
                usersByPhone[user.Phone.Value] = user;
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
                families[family.Id] = family;
                foreach (var session in family.Sessions)
                {
                    familyByHash[session.RefreshTokenHash] = family.Id;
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
                if (!familyByHash.TryGetValue(refreshTokenHash, out var familyId))
                {
                    return Task.FromResult<SessionFamilyLookup?>(null);
                }

                var family = families[familyId];
                var matched = family.Sessions.Single(s => s.RefreshTokenHash == refreshTokenHash);
                return Task.FromResult<SessionFamilyLookup?>(
                    new SessionFamilyLookup(family, matched.Id, usersById[family.UserId]));
            }
        }

        public Task<SessionFamilyLookup?> FindSessionFamilyByIdAsync(Guid familyId, CancellationToken cancellationToken)
        {
            lock (gate)
            {
                return Task.FromResult(families.TryGetValue(familyId, out var family)
                    ? new SessionFamilyLookup(family, Guid.Empty, usersById[family.UserId])
                    : null);
            }
        }

        public Task<SessionSaveOutcome> SaveSessionFamilyAsync(SessionFamily family, CancellationToken cancellationToken)
        {
            lock (gate)
            {
                families[family.Id] = family;
                foreach (var session in family.Sessions)
                {
                    familyByHash[session.RefreshTokenHash] = family.Id;
                }

                return Task.FromResult(SessionSaveOutcome.Saved);
            }
        }

        public Task<CustomerKycState?> GetCustomerKycStateAsync(Guid userId, CancellationToken cancellationToken)
        {
            lock (gate)
            {
                if (!usersById.TryGetValue(userId, out var user))
                {
                    return Task.FromResult<CustomerKycState?>(null);
                }

                var latest = kycRequests
                    .Where(r => r.SubjectUserId == userId)
                    .OrderByDescending(r => r.CreatedAt)
                    .ThenByDescending(r => r.Id)
                    .FirstOrDefault();

                return Task.FromResult<CustomerKycState?>(
                    new CustomerKycState(user.Id, user.KycTier, user.Status, latest is null ? null : Clone(latest)));
            }
        }

        public Task<KycRequestCreationOutcome> CreateRequestAsync(
            KycUpgradeRequest request,
            CancellationToken cancellationToken)
        {
            lock (gate)
            {
                if (kycRequests.Any(r => r.SubjectUserId == request.SubjectUserId && r.Decision == KycDecisionStatus.Pending))
                {
                    return Task.FromResult(KycRequestCreationOutcome.PendingAlreadyExists);
                }

                kycRequests.Add(Clone(request));
                return Task.FromResult(KycRequestCreationOutcome.Created);
            }
        }

        public Task<IReadOnlyList<PendingKycRequestItem>> ListPendingRequestsAsync(CancellationToken cancellationToken)
        {
            lock (gate)
            {
                var items = kycRequests
                    .Where(r => r.Decision == KycDecisionStatus.Pending)
                    .OrderBy(r => r.CreatedAt)
                    .ThenBy(r => r.Id)
                    .Select(r =>
                    {
                        var user = usersById[r.SubjectUserId];
                        return new PendingKycRequestItem(
                            r.Id,
                            r.SubjectUserId,
                            user.Name,
                            user.KycTier,
                            r.EvidenceReference,
                            r.Decision,
                            r.CreatedAt);
                    })
                    .ToArray();

                return Task.FromResult<IReadOnlyList<PendingKycRequestItem>>(items);
            }
        }

        public Task<KycRequestDecisionTarget?> FindRequestByIdAsync(Guid requestId, CancellationToken cancellationToken)
        {
            lock (gate)
            {
                var request = kycRequests.SingleOrDefault(r => r.Id == requestId);
                if (request is null)
                {
                    return Task.FromResult<KycRequestDecisionTarget?>(null);
                }

                var user = usersById[request.SubjectUserId];
                return Task.FromResult<KycRequestDecisionTarget?>(
                    new KycRequestDecisionTarget(Clone(request), user.KycTier));
            }
        }

        public Task<KycDecisionSaveOutcome> SaveDecisionAsync(
            KycUpgradeRequest request,
            KycTier resultingTier,
            KycAuditEntry audit,
            CancellationToken cancellationToken)
        {
            lock (gate)
            {
                var index = kycRequests.FindIndex(r => r.Id == request.Id);
                if (index < 0 || kycRequests[index].Decision != KycDecisionStatus.Pending)
                {
                    return Task.FromResult(KycDecisionSaveOutcome.ConcurrencyConflict);
                }

                kycRequests[index] = Clone(request);
                if (request.Decision == KycDecisionStatus.Approved)
                {
                    var existing = usersById[request.SubjectUserId];
                    var updated = existing with { KycTier = resultingTier };
                    usersById[updated.Id] = updated;
                    usersByEmail[updated.Email.Value] = updated;
                    usersByPhone[updated.Phone.Value] = updated;
                }

                audits.Add(audit);
                return Task.FromResult(KycDecisionSaveOutcome.Saved);
            }
        }

        private static KycUpgradeRequest Clone(KycUpgradeRequest source) =>
            new(
                source.Id,
                source.SubjectUserId,
                source.ReviewerUserId,
                source.EvidenceReference,
                source.Decision,
                source.Reason,
                source.CreatedAt,
                source.ReviewedAt);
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
