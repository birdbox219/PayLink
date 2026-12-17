using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.Tokens;
using PayLink.Api.Controllers;
using PayLink.Application.Notifications;
using PayLink.Domain.Notifications;
using PayLink.Infrastructure.Notifications;
using PayLink.Infrastructure.Persistence;
using Xunit;

namespace PayLink.Integration.Tests;

// HC-05 advances a test clock. Other API fixtures must not claim its pending deliveries.
[Collection("Payment runtime database")]
public sealed class NotificationsIntegrationTests
{
    private const string Issuer = "paylink-notification-tests";
    private const string Audience = "paylink-test-api";
    private const string Key = "integration-test-only-paylink-notifications-key";

    [Fact]
    public void DbContextModelMatchesMigrationsWithoutPendingChanges()
    {
        var options = new DbContextOptionsBuilder<PayLinkDbContext>()
            .UseNpgsql("Host=127.0.0.1;Database=paylink;Username=paylink_api;Password=unused")
            .Options;

        using var context = new PayLinkDbContext(options);
        Assert.False(context.Database.HasPendingModelChanges());
    }

    [Fact]
    public async Task MockProvidersSupportConfigurableSuccessFailureAndExceptions()
    {
        var options = new NotificationOptions();
        var clock = TimeProvider.System;
        var sms = new MockSmsProvider(options, clock);
        var push = new MockPushProvider(options, clock);

        var smsRequest = new NotificationDispatchRequest(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "PL-MOCK-1",
            NotificationChannel.Sms, "+201001234567", "payment_completed_receipt", "Title", "Body", 1);
        var pushRequest = smsRequest with { Channel = NotificationChannel.Push, Destination = "token-1" };

        var okSms = await sms.SendAsync(smsRequest, CancellationToken.None);
        var okPush = await push.SendAsync(pushRequest, CancellationToken.None);
        Assert.True(okSms.Succeeded);
        Assert.True(okPush.Succeeded);
        Assert.Single(sms.SentMessages);
        Assert.Single(push.SentMessages);

        options.MockSms.FailAll = true;
        options.MockSms.FailureReason = "http_503";
        var failedSms = await sms.SendAsync(smsRequest with { AttemptNumber = 2 }, CancellationToken.None);
        Assert.False(failedSms.Succeeded);
        Assert.Equal("http_503", failedSms.FailureReason);

        options.MockSms.ThrowException = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            sms.SendAsync(smsRequest with { AttemptNumber = 3 }, CancellationToken.None));
    }

    [Fact]
    public async Task DeviceEndpointsRequireAuthenticationValidateInputAndAppearInOpenApi()
    {
        using var app = CreateApp();
        using var client = app.CreateClient();

        using var openApiResponse = await client.GetAsync("/openapi/v1.json");
        openApiResponse.EnsureSuccessStatusCode();
        var openApi = await openApiResponse.Content.ReadFromJsonAsync<JsonElement>();
        var paths = openApi.GetProperty("paths");
        Assert.True(paths.TryGetProperty("/api/accounts/me/devices", out var devicesPath));
        Assert.True(devicesPath.TryGetProperty("get", out _));
        Assert.True(devicesPath.TryGetProperty("post", out _));
        Assert.True(paths.TryGetProperty("/api/accounts/me/devices/{id}", out var deletePath));
        Assert.True(deletePath.TryGetProperty("delete", out _));

        using var unauthorized = await client.GetAsync("/api/accounts/me/devices");
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);

        client.DefaultRequestHeaders.Authorization = Bearer(Guid.NewGuid());
        using var badChannel = await client.PostAsJsonAsync("/api/accounts/me/devices",
            new { channel = "CarrierPigeon", addressOrToken = "bird-1" });
        Assert.Equal(HttpStatusCode.BadRequest, badChannel.StatusCode);
    }

    [PostgresFact]
    public async Task Hc05_PostgresStorePersistsFourSmsFailuresToUndeliveredAndOnePushDelivery()
    {
        var connectionString = Environment.GetEnvironmentVariable("PAYLINK_TEST_DB_OWNER")!;
        var options = new DbContextOptionsBuilder<PayLinkDbContext>()
            .UseNpgsql(connectionString)
            .Options;

        await using var db = new PayLinkDbContext(options);
        await db.Database.MigrateAsync();

        var clock = new TestClock(new DateTimeOffset(2026, 12, 13, 14, 0, 0, TimeSpan.Zero));
        var notificationOptions = new NotificationOptions
        {
            MaxAttempts = 4,
            RetryDelaysSeconds = [60, 300, 900],
            MockSms = new MockProviderBehavior { FailAll = true, FailureReason = "http_503" },
            MockPush = new MockProviderBehavior { FailAll = false }
        };

        var store = new PostgresNotificationStore(db, clock);
        var sms = new MockSmsProvider(notificationOptions, clock);
        var push = new MockPushProvider(notificationOptions, clock);
        var service = new NotificationService(
            store,
            new PaymentNotificationTemplates(),
            [sms, push],
            notificationOptions.ToRetryPolicy(),
            clock);

        var userId = Guid.NewGuid();
        var paymentId = Guid.NewGuid();
        await store.RegisterAsync(userId, NotificationChannel.Push, $"token-{userId:N}", CancellationToken.None);

        await service.NotifyPaymentOutcomeAsync(
            new PaymentOutcomeNotification(
                Guid.NewGuid(),
                paymentId,
                $"PL-PG-{paymentId:N}"[..18],
                NotificationOutcomeKind.Completed,
                "ElectroCo Electricity",
                350.00m,
                2.50m,
                352.50m,
                "EGP",
                "Completed",
                clock.GetUtcNow(),
                userId,
                SmsDestination: "+201009998877"),
            CancellationToken.None);

        clock.Advance(TimeSpan.FromMinutes(1));
        await service.ProcessDueDeliveriesAsync(20, CancellationToken.None);

        clock.Advance(TimeSpan.FromMinutes(5));
        await service.ProcessDueDeliveriesAsync(20, CancellationToken.None);

        clock.Advance(TimeSpan.FromMinutes(15));
        await service.ProcessDueDeliveriesAsync(20, CancellationToken.None);

        var deliveries = await service.GetDeliveriesByPaymentAsync(paymentId, CancellationToken.None);
        var smsDelivery = Assert.Single(deliveries, d => d.Channel == NotificationChannel.Sms);
        var pushDelivery = Assert.Single(deliveries, d => d.Channel == NotificationChannel.Push);

        Assert.Equal(NotificationDeliveryStatus.Undelivered, smsDelivery.Status);
        Assert.Equal(4, smsDelivery.AttemptCount);
        Assert.Equal(4, smsDelivery.Attempts.Count);

        Assert.Equal(NotificationDeliveryStatus.Delivered, pushDelivery.Status);
        Assert.Equal(1, pushDelivery.AttemptCount);
        Assert.Single(pushDelivery.Attempts);
        Assert.Single(push.SentMessages);
    }

    private static WebApplicationFactory<SystemController> CreateApp() =>
        new WebApplicationFactory<SystemController>().WithWebHostBuilder(host =>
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

    private static AuthenticationHeaderValue Bearer(Guid userId)
    {
        var credentials = new SigningCredentials(
            new SymmetricSecurityKey(Encoding.UTF8.GetBytes(Key)),
            SecurityAlgorithms.HmacSha256);
        var token = new JwtSecurityToken(
            Issuer,
            Audience,
            [new Claim("sub", userId.ToString())],
            expires: DateTime.UtcNow.AddMinutes(2),
            signingCredentials: credentials);
        return new AuthenticationHeaderValue("Bearer", new JwtSecurityTokenHandler().WriteToken(token));
    }

    private sealed class TestClock(DateTimeOffset startUtc) : TimeProvider
    {
        private DateTimeOffset now = startUtc;
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan delta) => now = now.Add(delta);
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
