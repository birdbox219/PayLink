using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using PayLink.Api.Controllers;
using PayLink.Application.Accounts;
using PayLink.Infrastructure.Accounts;
using PayLink.Infrastructure.Persistence;
using Xunit;

namespace PayLink.Integration.Tests;

public sealed class CustomerRegistrationApiTests
{
    private const string Issuer = "paylink-auth-tests";
    private const string Audience = "paylink-test-api";
    private const string Key = "integration-test-only-paylink-auth-signing-key";

    [Fact]
    public async Task RegisterIsPublicAndCreatesActiveBasicCustomerWithEmptyEgpWallet()
    {
        var store = new InMemoryAccountRegistrationStore();
        using var app = CreateApp(store);
        using var client = app.CreateClient();

        using var response = await client.PostAsJsonAsync("/api/auth/register", new
        {
            name = "  Sara Ahmed  ",
            email = "  Sara.Ahmed@Example.COM ",
            phone = "010 1234 5678",
            password = "StrongPassword123!"
        });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.NotEqual(Guid.Empty, body.GetProperty("userId").GetGuid());
        Assert.Equal("Sara Ahmed", body.GetProperty("name").GetString());
        Assert.Equal("sara.ahmed@example.com", body.GetProperty("email").GetString());
        Assert.Equal("+201012345678", body.GetProperty("phone").GetString());
        Assert.Equal("Customer", body.GetProperty("role").GetString());
        Assert.Equal("Basic", body.GetProperty("kycLevel").GetString());
        Assert.Equal("Active", body.GetProperty("status").GetString());

        var wallet = body.GetProperty("wallet");
        Assert.NotEqual(Guid.Empty, wallet.GetProperty("walletId").GetGuid());
        Assert.Equal("EGP", wallet.GetProperty("currency").GetString());
        Assert.Equal("0.00", wallet.GetProperty("availableBalance").GetString());
        Assert.Equal("0.00", wallet.GetProperty("heldBalance").GetString());

        Assert.False(body.TryGetProperty("password", out _));
        Assert.False(body.TryGetProperty("passwordHash", out _));

        var stored = Assert.Single(store.Accounts);
        Assert.Equal("+201012345678", stored.Phone.Value);
        Assert.Equal("sara.ahmed@example.com", stored.Email.Value);
        Assert.Equal("EGP", stored.Currency);

        var hasher = app.Services.GetRequiredService<IPasswordHasher>();
        Assert.NotEqual("StrongPassword123!", stored.PasswordHash);
        Assert.True(hasher.Verify("StrongPassword123!", stored.PasswordHash));
        Assert.False(hasher.Verify("WrongPassword123!", stored.PasswordHash));
    }

    [Theory]
    [InlineData("01012345678", "+201012345678")]
    [InlineData("01012345678", "00201012345678")]
    [InlineData("01012345678", "010-1234-5678")]
    [InlineData("01012345678", "+20 101 234 5678")]
    [InlineData("+201123456789", "01123456789")]
    [InlineData("+201123456789", "00201123456789")]
    [InlineData("00201234567890", "+201234567890")]
    [InlineData("00201512345678", "015-1234-5678")]
    public async Task RegisterReturns409OnDuplicateNormalizedPhoneFormats(string initialPhone, string duplicatePhone)
    {
        var store = new InMemoryAccountRegistrationStore();
        using var app = CreateApp(store);
        using var client = app.CreateClient();

        using var first = await client.PostAsJsonAsync("/api/auth/register", new
        {
            name = "First Customer",
            email = "first@example.com",
            phone = initialPhone,
            password = "StrongPassword123!"
        });
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);

        using var duplicate = await client.PostAsJsonAsync("/api/auth/register", new
        {
            name = "Second Customer",
            email = "second@example.com",
            phone = duplicatePhone,
            password = "StrongPassword123!"
        });

        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        var problem = await duplicate.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(409, problem.GetProperty("status").GetInt32());
        Assert.Equal("duplicate_phone", problem.GetProperty("code").GetString());
        Assert.Single(store.Accounts);
    }

    [Fact]
    public async Task RegisterReturns409OnDuplicateNormalizedEmail()
    {
        var store = new InMemoryAccountRegistrationStore();
        using var app = CreateApp(store);
        using var client = app.CreateClient();

        using var first = await client.PostAsJsonAsync("/api/auth/register", new
        {
            name = "Sara Ahmed",
            email = "Sara.Ahmed@Example.com",
            phone = "01012345678",
            password = "StrongPassword123!"
        });
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);

        using var duplicate = await client.PostAsJsonAsync("/api/auth/register", new
        {
            name = "Other Customer",
            email = "  sara.ahmed@example.com ",
            phone = "01112345678",
            password = "StrongPassword123!"
        });

        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        var problem = await duplicate.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("duplicate_email", problem.GetProperty("code").GetString());
        Assert.Single(store.Accounts);
    }

    [Fact]
    public async Task RegisterHandlesConcurrentDuplicatePhoneFormatsAtomically()
    {
        var store = new InMemoryAccountRegistrationStore();
        using var app = CreateApp(store);
        using var client = app.CreateClient();

        var task1 = client.PostAsJsonAsync("/api/auth/register", new
        {
            name = "Concurrent One",
            email = "one@example.com",
            phone = "01512345678",
            password = "StrongPassword123!"
        });
        var task2 = client.PostAsJsonAsync("/api/auth/register", new
        {
            name = "Concurrent Two",
            email = "two@example.com",
            phone = "+201512345678",
            password = "StrongPassword123!"
        });

        var responses = await Task.WhenAll(task1, task2);
        var statusCodes = responses.Select(r => r.StatusCode).ToArray();
        foreach (var response in responses)
        {
            response.Dispose();
        }

        Assert.Contains(HttpStatusCode.Created, statusCodes);
        Assert.Contains(HttpStatusCode.Conflict, statusCodes);
        Assert.Single(store.Accounts);
    }

    [Fact]
    public async Task RegisterRejectsInvalidInputsWith400WithoutCreatingAccount()
    {
        var store = new InMemoryAccountRegistrationStore();
        using var app = CreateApp(store);
        using var client = app.CreateClient();

        using var response = await client.PostAsJsonAsync("/api/auth/register", new
        {
            name = " ",
            email = "not-an-email",
            phone = "01312345678",
            password = "short"
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(store.Accounts);
    }

    [Fact]
    public void PasswordHasherUsesSaltedAdaptiveHashes()
    {
        var hasher = new PasswordHasher();
        var hash1 = hasher.Hash("SecretPass123!");
        var hash2 = hasher.Hash("SecretPass123!");

        Assert.NotEqual(hash1, hash2);
        Assert.StartsWith("$pbkdf2-sha256$i=", hash1, StringComparison.Ordinal);
        Assert.True(hasher.Verify("SecretPass123!", hash1));
        Assert.True(hasher.Verify("SecretPass123!", hash2));
        Assert.False(hasher.Verify("WrongPass123!", hash1));
        Assert.False(hasher.Verify("SecretPass123!", "malformed-hash"));
    }

    [Fact]
    public void DbContextModelHasNoPendingMigrationDifferences()
    {
        var options = new DbContextOptionsBuilder<PayLinkDbContext>()
            .UseNpgsql("Host=127.0.0.1;Database=unused;Username=unused;Password=unused")
            .Options;
        using var context = new PayLinkDbContext(options);

        var migrationsAssembly = context.GetService<IMigrationsAssembly>();
        var modelDiffer = context.GetService<IMigrationsModelDiffer>();
        var designTimeModel = context.GetService<IDesignTimeModel>();
        var initializer = context.GetService<IModelRuntimeInitializer>();

        var snapshotModel = initializer.Initialize(migrationsAssembly.ModelSnapshot!.Model);
        var differences = modelDiffer.GetDifferences(
            snapshotModel.GetRelationalModel(),
            designTimeModel.Model.GetRelationalModel());

        Assert.Empty(differences);
    }

    [PostgresFact]
    public async Task PostgresRegisterCreatesUserAndEgpWalletAndReturns409OnDuplicatePhoneFormats()
    {
        using var app = CreatePostgresApp();
        using var client = app.CreateClient();

        var suffix = Guid.NewGuid().ToString("N")[..8];
        var subscriber = $"10{Random.Shared.Next(10_000_000, 99_999_999)}";
        var localPhone = $"0{subscriber}";
        var e164Phone = $"+20{subscriber}";
        var zeroZeroPhone = $"0020{subscriber}";
        var email = $"sara-{suffix}@example.com";

        using var created = await client.PostAsJsonAsync("/api/auth/register", new
        {
            name = "Sara Ahmed",
            email = email.ToUpperInvariant(),
            phone = localPhone,
            password = "StrongPassword123!"
        });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);

        var payload = await created.Content.ReadFromJsonAsync<JsonElement>();
        var userId = payload.GetProperty("userId").GetGuid();
        Assert.Equal(e164Phone, payload.GetProperty("phone").GetString());
        Assert.Equal(email, payload.GetProperty("email").GetString());
        Assert.Equal("EGP", payload.GetProperty("wallet").GetProperty("currency").GetString());
        Assert.Equal("0.00", payload.GetProperty("wallet").GetProperty("availableBalance").GetString());

        foreach (var duplicatePhone in new[] { e164Phone, zeroZeroPhone, $"0{subscriber[..2]}-{subscriber[2..6]}-{subscriber[6..]}" })
        {
            using var conflict = await client.PostAsJsonAsync("/api/auth/register", new
            {
                name = "Duplicate User",
                email = $"other-{Guid.NewGuid():N}@example.com",
                phone = duplicatePhone,
                password = "StrongPassword123!"
            });
            Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        }

        await using var connection = new NpgsqlConnection(Environment.GetEnvironmentVariable("PAYLINK_TEST_DB_OWNER"));
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT
                (SELECT count(*) FROM users WHERE "NormalizedPhone" = @phone),
                (SELECT count(*) FROM wallets WHERE "OwnerId" = @userId AND "Currency" = 'EGP')
            """, connection);
        command.Parameters.AddWithValue("phone", e164Phone);
        command.Parameters.AddWithValue("userId", userId);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(1L, reader.GetInt64(0));
        Assert.Equal(1L, reader.GetInt64(1));
    }

    private static WebApplicationFactory<AuthController> CreateApp(InMemoryAccountRegistrationStore store) =>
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
                services.AddSingleton<IAccountRegistrationStore>(store);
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

    private sealed class InMemoryAccountRegistrationStore : IAccountRegistrationStore
    {
        private readonly object gate = new();
        private readonly ConcurrentQueue<NewCustomerAccount> accounts = new();
        private readonly HashSet<string> phones = new(StringComparer.Ordinal);
        private readonly HashSet<string> emails = new(StringComparer.Ordinal);

        public IReadOnlyCollection<NewCustomerAccount> Accounts => accounts.ToArray();

        public Task<AccountRegistrationOutcome> CreateCustomerWithWalletAsync(
            NewCustomerAccount account,
            CancellationToken cancellationToken)
        {
            lock (gate)
            {
                if (phones.Contains(account.Phone.Value))
                {
                    return Task.FromResult(AccountRegistrationOutcome.DuplicatePhone);
                }

                if (emails.Contains(account.Email.Value))
                {
                    return Task.FromResult(AccountRegistrationOutcome.DuplicateEmail);
                }

                phones.Add(account.Phone.Value);
                emails.Add(account.Email.Value);
                accounts.Enqueue(account);
                return Task.FromResult(AccountRegistrationOutcome.Created);
            }
        }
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
