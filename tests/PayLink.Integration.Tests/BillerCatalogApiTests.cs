using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.Tokens;
using Npgsql;
using PayLink.Api.Controllers;
using Xunit;

namespace PayLink.Integration.Tests;

public sealed class BillerCatalogApiTests
{
    private const string Issuer = "paylink-catalog-tests";
    private const string Audience = "paylink-test-api";
    private const string Key = "integration-test-only-paylink-catalog-signing-key";
    private const string CallbackKey = "integration-test-only-topupnet-callback-key";

    [Fact]
    public async Task CatalogWritesRequireAdminAndAValidVersionBeforeDatabaseAccess()
    {
        using var app = CreateApp();
        using var client = app.CreateClient();
        var biller = new { code = "test", name = "Test Biller", adapter = "ElectroCo", active = true };

        using var anonymous = await client.PostAsJsonAsync("/api/admin/billers", biller);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        client.DefaultRequestHeaders.Authorization = Bearer("Customer");
        using var customer = await client.PostAsJsonAsync("/api/admin/billers", biller);
        Assert.Equal(HttpStatusCode.Forbidden, customer.StatusCode);
        client.DefaultRequestHeaders.Authorization = Bearer("Admin");
        using var missingVersion = await client.PutAsJsonAsync("/api/admin/billers/test", biller);
        Assert.Equal(HttpStatusCode.PreconditionRequired, missingVersion.StatusCode);
    }

    [Fact]
    public async Task TopUpNetWebhookRejectsUnsignedEvidenceBeforeDatabaseAccess()
    {
        using var app = CreateApp();
        using var client = app.CreateClient();
        using var response = await client.PostAsJsonAsync("/api/webhooks/topupnet", new { eventId = "unsigned" });
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [PostgresFact]
    public async Task SignedCallbackAcknowledgesConcurrentReplaysAndPreservesConflictingEvidence()
    {
        using var app = CreateApp();
        using var client = app.CreateClient();
        var eventId = $"event-{Guid.NewGuid():N}";
        var payload = new
        {
            eventId,
            paymentReference = "PL-TEST-001",
            externalReference = "TN-PL-TEST-001",
            principal = 50m,
            currency = "EGP",
            outcome = "success"
        };
        using var first = SignedCallback(payload);
        using var replay = SignedCallback(payload);
        using var conflict = SignedCallback(payload with { outcome = "failed" });

        var results = await Task.WhenAll(client.SendAsync(first), client.SendAsync(replay));
        foreach (var response in results)
        {
            using (response)
            {
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            }
        }

        using var conflictingResponse = await client.SendAsync(conflict);
        Assert.Equal(HttpStatusCode.OK, conflictingResponse.StatusCode);

        await using var connection = new NpgsqlConnection(Environment.GetEnvironmentVariable("PAYLINK_TEST_DB_OWNER"));
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT
                (SELECT count(*) FROM biller_callback_inbox WHERE "EventId" = @id),
                (SELECT count(*) FROM biller_callback_conflicts WHERE "EventId" = @id)
            """, connection);
        command.Parameters.AddWithValue("id", eventId);
        await using var rows = await command.ExecuteReaderAsync();
        Assert.True(await rows.ReadAsync());
        Assert.Equal(1L, rows.GetInt64(0));
        Assert.Equal(1L, rows.GetInt64(1));
    }

    [PostgresFact]
    public async Task CatalogPersistsVersionedUpdatesHidesDisabledRowsAndWritesAudit()
    {
        using var app = CreateApp();
        using var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = Bearer("Admin");
        var code = $"test-{Guid.NewGuid():N}";
        var biller = new { code, name = "Integration Biller", adapter = "ElectroCo", active = true };
        using var created = await client.PostAsJsonAsync("/api/admin/billers", biller);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal("\"1\"", created.Headers.ETag?.Tag);
        Assert.EndsWith($"/api/admin/billers/{code}", created.Headers.Location?.ToString());

        var service = new
        {
            code = "electricity",
            definition = new
            {
                name = "Electricity",
                active = true,
                inquiryMode = "live",
                minimum = "5.00",
                maximum = "10000.00",
                fields = new[] { new { name = "meter", type = "text", required = true } }
            }
        };
        using var createdService = await client.PostAsJsonAsync($"/api/admin/billers/{code}/services", service);
        Assert.Equal(HttpStatusCode.Created, createdService.StatusCode);

        using var update = new HttpRequestMessage(HttpMethod.Put, $"/api/admin/billers/{code}");
        update.Headers.IfMatch.Add(new EntityTagHeaderValue("\"1\""));
        update.Content = JsonContent.Create(biller with { active = false });
        using var disabled = await client.SendAsync(update);
        Assert.Equal(HttpStatusCode.OK, disabled.StatusCode);
        Assert.Equal("\"2\"", disabled.Headers.ETag?.Tag);

        using var stale = new HttpRequestMessage(HttpMethod.Put, $"/api/admin/billers/{code}");
        stale.Headers.IfMatch.Add(new EntityTagHeaderValue("\"1\""));
        stale.Content = JsonContent.Create(biller);
        using var staleResponse = await client.SendAsync(stale);
        Assert.Equal(HttpStatusCode.PreconditionFailed, staleResponse.StatusCode);

        client.DefaultRequestHeaders.Authorization = Bearer("Customer");
        using var afterDisable = await client.GetAsync($"/api/billers/{code}/services");
        Assert.Equal(HttpStatusCode.NotFound, afterDisable.StatusCode);
        var publicBillers = await client.GetStringAsync("/api/billers");
        Assert.DoesNotContain(code, publicBillers);

        await using var connection = new NpgsqlConnection(Environment.GetEnvironmentVariable("PAYLINK_TEST_DB_OWNER"));
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """SELECT count(*) FROM catalog_audit WHERE "Subject" = @biller OR "Subject" = @service""", connection);
        command.Parameters.AddWithValue("biller", code);
        command.Parameters.AddWithValue("service", $"{code}/electricity");
        Assert.Equal(3L, await command.ExecuteScalarAsync());
    }

    private static WebApplicationFactory<BillerCatalogController> CreateApp() =>
        new WebApplicationFactory<BillerCatalogController>().WithWebHostBuilder(host => host.ConfigureAppConfiguration((_, configuration) =>
            configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Authentication:Issuer"] = Issuer,
                ["Authentication:Audience"] = Audience,
                ["Authentication:SigningKey"] = Key,
                ["Billers:TopUpNet:SigningSecret"] = CallbackKey,
                ["Database:Host"] = "127.0.0.1",
                ["Database:Port"] = Environment.GetEnvironmentVariable("PAYLINK_TEST_DB_PORT") ?? "5432",
                ["Database:Password"] = Environment.GetEnvironmentVariable("PAYLINK_TEST_DB_API_PASSWORD") ?? "unused"
            })));

    private static HttpRequestMessage SignedCallback<T>(T payload)
    {
        var json = JsonSerializer.Serialize(payload);
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture);
        var hash = HMACSHA256.HashData(Encoding.UTF8.GetBytes(CallbackKey), Encoding.UTF8.GetBytes($"{timestamp}.{json}"));
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/webhooks/topupnet")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        request.Headers.Add("X-TopUpNet-Timestamp", timestamp);
        request.Headers.Add("X-TopUpNet-Signature", Convert.ToHexStringLower(hash));
        return request;
    }

    private static AuthenticationHeaderValue Bearer(string role)
    {
        var credentials = new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(Key)),
            SecurityAlgorithms.HmacSha256);
        var token = new JwtSecurityToken(Issuer, Audience,
            [new Claim("sub", "integration-test"), new Claim("role", role)],
            expires: DateTime.UtcNow.AddMinutes(2), signingCredentials: credentials);
        return new AuthenticationHeaderValue("Bearer", new JwtSecurityTokenHandler().WriteToken(token));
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
