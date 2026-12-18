using System.Globalization;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.Tokens;
using Npgsql;
using PayLink.Api.Controllers;
using PayLink.Api.Payments;
using PayLink.Application.BillerIntegration;
using PayLink.Application.Events;
using PayLink.Application.Payments;
using PayLink.Application.Reconciliation;
using PayLink.Infrastructure.Messaging;
using PayLink.MockBillerHost;
using Xunit;

namespace PayLink.Integration.Tests;

// Other API fixtures start hosted workers against the shared disposable database.
[CollectionDefinition("Payment runtime database", DisableParallelization = true)]
public sealed class PaymentRuntimeDatabaseCollection
{
}

[Collection("Payment runtime database")]
public sealed partial class PaymentRuntimeIntegrationTests
{
    private const string Issuer = "paylink-payment-runtime-tests";
    private const string Audience = "paylink-test-api";
    private const string Key = "integration-test-only-paylink-payment-runtime-signing-key";
    private const string SettlementKey = "integration-only-electroco-settlement-signing-key";

    [Fact]
    public async Task PaymentAndReconciliationEndpointsEnforceRolesAndInputGuardsBeforeDatabaseAccess()
    {
        using var app = CreateApp(new Dictionary<string, string?>
        {
            ["Payments:EnableBackgroundWorker"] = "false",
            ["Outbox:EnablePublisherWorker"] = "false",
            ["RabbitMq:Enabled"] = "false"
        });
        using var client = app.CreateClient();

        // Anonymous rejected
        using var anonInquire = await client.PostAsJsonAsync("/api/bills/inquire", new { billerCode = "electroco", serviceCode = "electricity", accountReference = "METER-001" });
        Assert.Equal(HttpStatusCode.Unauthorized, anonInquire.StatusCode);

        // Staff cannot inquire or pay
        client.DefaultRequestHeaders.Authorization = Bearer(Guid.NewGuid(), "Support");
        using var supportInquire = await client.PostAsJsonAsync("/api/bills/inquire", new { billerCode = "electroco", serviceCode = "electricity", accountReference = "METER-001" });
        Assert.Equal(HttpStatusCode.Forbidden, supportInquire.StatusCode);

        // Customer cannot hit agent payment or admin reconciliation or support discrepancies
        client.DefaultRequestHeaders.Authorization = Bearer(Guid.NewGuid(), "Customer");
        using var custAgentPay = await client.PostAsJsonAsync("/api/agent/payments", new { quoteId = "Q-1", authorizedTotal = "10.00", currency = "EGP", buyerPhone = "01012345678" });
        Assert.Equal(HttpStatusCode.Forbidden, custAgentPay.StatusCode);

        using var custRecon = await client.PostAsJsonAsync("/api/admin/reconciliation/electroco", new { });
        Assert.Equal(HttpStatusCode.Forbidden, custRecon.StatusCode);

        using var custDiscrepancies = await client.GetAsync("/api/support/discrepancies");
        Assert.Equal(HttpStatusCode.Forbidden, custDiscrepancies.StatusCode);

        // Missing Idempotency-Key returns 400
        using var missingKey = await client.PostAsJsonAsync("/api/payments", new { quoteId = "Q-1", authorizedTotal = "352.50", currency = "EGP" });
        Assert.Equal(HttpStatusCode.BadRequest, missingKey.StatusCode);

        // Over-precise EGP input returns 400
        using var overPreciseReq = new HttpRequestMessage(HttpMethod.Post, "/api/payments")
        {
            Content = JsonContent.Create(new { quoteId = "Q-1", authorizedTotal = "352.501", currency = "EGP" })
        };
        overPreciseReq.Headers.Add("Idempotency-Key", "k-overprecise");
        using var overPrecise = await client.SendAsync(overPreciseReq);
        Assert.Equal(HttpStatusCode.BadRequest, overPrecise.StatusCode);

        // Agent missing BuyerPhone returns 400
        client.DefaultRequestHeaders.Authorization = Bearer(Guid.NewGuid(), "Agent");
        using var agentMissingPhoneReq = new HttpRequestMessage(HttpMethod.Post, "/api/agent/payments")
        {
            Content = JsonContent.Create(new { quoteId = "Q-1", authorizedTotal = "352.50", currency = "EGP" })
        };
        agentMissingPhoneReq.Headers.Add("Idempotency-Key", "k-agent-phone");
        using var agentMissingPhone = await client.SendAsync(agentMissingPhoneReq);
        Assert.Equal(HttpStatusCode.BadRequest, agentMissingPhone.StatusCode);

        // Support block/unblock requires Support role & non-empty reason
        using var agentBlock = await client.PostAsJsonAsync($"/api/support/accounts/{Guid.NewGuid()}/block", new { reason = "test" });
        Assert.Equal(HttpStatusCode.Forbidden, agentBlock.StatusCode);

        client.DefaultRequestHeaders.Authorization = Bearer(Guid.NewGuid(), "Support");
        using var emptyBlockReason = await client.PostAsJsonAsync($"/api/support/accounts/{Guid.NewGuid()}/block", new { reason = "   " });
        Assert.Equal(HttpStatusCode.BadRequest, emptyBlockReason.StatusCode);

        Assert.Equal("reconciliation.settlement-ready", RabbitMqTopology.RoutingKeyFor(PaymentEventTypes.SettlementFileReady));
    }

    [PostgresFact]
    public async Task Hc01FullStackPaymentInquiryHoldCaptureAndReplayAgainstPostgresAndElectroCo()
    {
        var mockBuilder = WebApplication.CreateBuilder();
        mockBuilder.WebHost.UseUrls("http://127.0.0.1:0");
        mockBuilder.Configuration["BILLER_MODE"] = "ElectroCo";
        await using var mockApp = mockBuilder.Build();
        MockBillerRoutes.Map(mockApp);
        await mockApp.StartAsync();
        var mockUrl = mockApp.Urls.Single();

        var userId = Guid.NewGuid();
        var walletId = Guid.NewGuid();
        await SeedFundedWalletAsync(userId, walletId, 1000.00m);

        using var app = CreateApp(new Dictionary<string, string?>
        {
            ["Payments:EnableBackgroundWorker"] = "false",
            ["Outbox:EnablePublisherWorker"] = "false",
            ["RabbitMq:Enabled"] = "false",
            ["Billers:ElectroCo:BaseUrl"] = mockUrl,
            ["Billers:ElectroCo:Version"] = "1"
        });
        using var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = Bearer(userId, "Customer");

        await using (var apiConnection = await app.Services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync())
        {
            await using var walletPrivilege = apiConnection.CreateCommand();
            walletPrivilege.CommandText = "SELECT has_any_column_privilege('public.wallets', 'UPDATE')";
            Assert.False(Assert.IsType<bool>(await walletPrivilege.ExecuteScalarAsync()));
        }

        // 1. Inquire ElectroCo bill
        using var inquireResponse = await client.PostAsJsonAsync("/api/bills/inquire", new
        {
            billerCode = "electroco",
            serviceCode = "electricity",
            accountReference = "METER-001"
        });
        Assert.Equal(HttpStatusCode.OK, inquireResponse.StatusCode);
        var quote = await inquireResponse.Content.ReadFromJsonAsync<JsonElement>();
        var quoteId = quote.GetProperty("quoteId").GetString()!;
        Assert.Equal("350.00", quote.GetProperty("principal").GetString());
        Assert.Equal("2.50", quote.GetProperty("fee").GetString());
        Assert.Equal("352.50", quote.GetProperty("total").GetString());

        // 2. Authorize payment -> 202 Accepted with hold committed
        var idempotencyKey = $"hc01-{Guid.NewGuid():N}";
        using var authReq = new HttpRequestMessage(HttpMethod.Post, "/api/payments")
        {
            Content = JsonContent.Create(new { quoteId, authorizedTotal = "352.50", currency = "EGP" })
        };
        authReq.Headers.Add("Idempotency-Key", idempotencyKey);
        using var authResponse = await client.SendAsync(authReq);
        Assert.Equal(HttpStatusCode.Accepted, authResponse.StatusCode);
        var authBody = await authResponse.Content.ReadAsStringAsync();
        var authJson = JsonSerializer.Deserialize<JsonElement>(authBody);
        var paymentRef = authJson.GetProperty("reference").GetString()!;
        Assert.Equal("FundsHeld", authJson.GetProperty("state").GetString());

        // Verify wallet hold before dispatch
        var walletBeforeDispatch = await client.GetFromJsonAsync<JsonElement>("/api/wallets/me");
        Assert.Equal("647.50", walletBeforeDispatch.GetProperty("availableBalance").GetString());
        Assert.Equal("352.50", walletBeforeDispatch.GetProperty("heldBalance").GetString());

        // 3. Run durable dispatch cycle -> Completed & captured
        Assert.False(app.Services.GetRequiredService<PaymentWorkerOptions>().EnableBackgroundWorker);
        var worker = app.Services.GetServices<IHostedService>().OfType<PaymentDispatchWorker>().Single();
        await worker.RunCycleAsync(CancellationToken.None);

        var paymentAfter = await client.GetFromJsonAsync<JsonElement>($"/api/payments/{paymentRef}");
        Assert.Equal("Completed", paymentAfter.GetProperty("state").GetString());

        var walletAfterDispatch = await client.GetFromJsonAsync<JsonElement>("/api/wallets/me");
        Assert.Equal("647.50", walletAfterDispatch.GetProperty("availableBalance").GetString());
        Assert.Equal("0.00", walletAfterDispatch.GetProperty("heldBalance").GetString());

        // 4. HC-01 replay with same key & normalized "352.5" -> returns ORIGINAL 202 response
        using var replayReq = new HttpRequestMessage(HttpMethod.Post, "/api/payments")
        {
            Content = JsonContent.Create(new { quoteId, authorizedTotal = "352.5", currency = "EGP" })
        };
        replayReq.Headers.Add("Idempotency-Key", idempotencyKey);
        using var replayResponse = await client.SendAsync(replayReq);
        Assert.Equal(HttpStatusCode.Accepted, replayResponse.StatusCode);
        Assert.Equal(authBody, await replayResponse.Content.ReadAsStringAsync());

        // 5. Same key with changed intent -> 409 Conflict
        using var conflictReq = new HttpRequestMessage(HttpMethod.Post, "/api/payments")
        {
            Content = JsonContent.Create(new { quoteId, authorizedTotal = "355.00", currency = "EGP" })
        };
        conflictReq.Headers.Add("Idempotency-Key", idempotencyKey);
        using var conflictResponse = await client.SendAsync(conflictReq);
        Assert.Equal(HttpStatusCode.Conflict, conflictResponse.StatusCode);
    }

    [PostgresFact]
    public async Task Hc03AndHc07RefusalReleasesHoldAndConflictingSettlementOpensDiscrepancyWithoutSecondDebit()
    {
        var userId = Guid.NewGuid();
        var walletId = Guid.NewGuid();
        await SeedFundedWalletAsync(userId, walletId, 1000.00m);

        var refusingGateway = new StubRefusingGateway();
        using var app = CreateApp(
            new Dictionary<string, string?>
            {
                ["Payments:EnableBackgroundWorker"] = "false",
                ["Outbox:EnablePublisherWorker"] = "false",
                ["RabbitMq:Enabled"] = "false"
            },
            services =>
            {
                services.RemoveAll<IBillerGatewayPort>();
                services.AddSingleton<IBillerGatewayPort>(refusingGateway);
            });
        using var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = Bearer(userId, "Customer");

        // 1. Inquire & authorize
        using var inquire = await client.PostAsJsonAsync("/api/bills/inquire", new
        {
            billerCode = "electroco",
            serviceCode = "electricity",
            accountReference = "METER-001"
        });
        Assert.Equal(HttpStatusCode.OK, inquire.StatusCode);
        var quoteId = (await inquire.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("quoteId").GetString()!;

        using var payReq = new HttpRequestMessage(HttpMethod.Post, "/api/payments")
        {
            Content = JsonContent.Create(new { quoteId, authorizedTotal = "352.50", currency = "EGP" })
        };
        payReq.Headers.Add("Idempotency-Key", $"hc03-{Guid.NewGuid():N}");
        using var payResp = await client.SendAsync(payReq);
        Assert.Equal(HttpStatusCode.Accepted, payResp.StatusCode);
        var paymentRef = (await payResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("reference").GetString()!;

        // 2. Dispatch refusal -> Failed -> Refunded, full hold returned
        Assert.False(app.Services.GetRequiredService<PaymentWorkerOptions>().EnableBackgroundWorker);
        var worker = app.Services.GetServices<IHostedService>().OfType<PaymentDispatchWorker>().Single();
        await worker.RunCycleAsync(CancellationToken.None);

        var walletAfterRefusal = await client.GetFromJsonAsync<JsonElement>("/api/wallets/me");
        Assert.Equal("1000.00", walletAfterRefusal.GetProperty("availableBalance").GetString());
        Assert.Equal("0.00", walletAfterRefusal.GetProperty("heldBalance").GetString());

        var paymentAfterRefusal = await client.GetFromJsonAsync<JsonElement>($"/api/payments/{paymentRef}");
        Assert.Equal("Refunded", paymentAfterRefusal.GetProperty("state").GetString());

        // 3. HC-07: Admin submits settlement CSV claiming the refunded payment was 'paid'
        var csv = $"paymentRef,externalRef,principal,currency,outcome\n{paymentRef},EC-{paymentRef},350.00,EGP,paid\n";
        var sha = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(csv)));
        var fileId = $"file-hc07-{Guid.NewGuid():N}";

        client.DefaultRequestHeaders.Authorization = Bearer(Guid.NewGuid(), "Admin");
        var upload = new
        {
            fileId,
            schemaVersion = "1",
            businessDate = new DateOnly(2026, 12, 10),
            coveredFrom = new DateTimeOffset(2026, 12, 9, 22, 0, 0, TimeSpan.Zero),
            coveredUntil = new DateTimeOffset(2026, 12, 10, 22, 0, 0, TimeSpan.Zero),
            isComplete = true,
            rowCount = 1,
            principalControlTotal = 350.00m,
            sha256Digest = sha,
            csvContent = csv
        };

        // Admin authorization and a correct CSV hash do not authenticate the biller.
        using var unsigned = await client.PostAsJsonAsync("/api/admin/reconciliation/electroco", new
        {
            upload.fileId,
            upload.schemaVersion,
            upload.businessDate,
            upload.coveredFrom,
            upload.coveredUntil,
            upload.isComplete,
            upload.rowCount,
            upload.principalControlTotal,
            upload.sha256Digest,
            upload.csvContent,
            sourceAuthenticated = true
        });
        Assert.Equal(HttpStatusCode.Unauthorized, unsigned.StatusCode);
        Assert.Equal("invalid_settlement_source",
            (await unsigned.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());

        // Independent fixture canonicalization: sign every trusted manifest field, not just the digest.
        var signedText = $"paylink-settlement-v1\nelectroco\n{Convert.ToBase64String(Encoding.UTF8.GetBytes(fileId))}\nMQ==\n2026-12-10\n2026-12-09T22:00:00.0000000Z\n2026-12-10T22:00:00.0000000Z\n1\n1\n350\n{sha}";
        var signature = Convert.ToHexString(HMACSHA256.HashData(
            Encoding.UTF8.GetBytes(SettlementKey), Encoding.UTF8.GetBytes(signedText)));

        using var tampered = new HttpRequestMessage(HttpMethod.Post, "/api/admin/reconciliation/electroco")
        {
            Content = JsonContent.Create(upload with { isComplete = false })
        };
        tampered.Headers.Add("X-PayLink-Settlement-Signature", signature);
        using var tamperedResponse = await client.SendAsync(tampered);
        Assert.Equal(HttpStatusCode.Unauthorized, tamperedResponse.StatusCode);
        Assert.Equal("invalid_settlement_source",
            (await tamperedResponse.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());

        using var reconRequest = new HttpRequestMessage(HttpMethod.Post, "/api/admin/reconciliation/electroco")
        {
            Content = JsonContent.Create(upload)
        };
        reconRequest.Headers.Add("X-PayLink-Settlement-Signature", signature);
        using var reconResp = await client.SendAsync(reconRequest);
        Assert.Equal(HttpStatusCode.OK, reconResp.StatusCode);
        var summary = await reconResp.Content.ReadFromJsonAsync<SettlementRunSummary>();
        Assert.NotNull(summary);
        Assert.Equal(1, summary.DiscrepancyCount);
        Assert.Equal(0, summary.AppliedCount);

        // Wallet still 1000.00 and state still Refunded (terminal state never overwritten!)
        client.DefaultRequestHeaders.Authorization = Bearer(userId, "Customer");
        var walletAfterHc07 = await client.GetFromJsonAsync<JsonElement>("/api/wallets/me");
        Assert.Equal("1000.00", walletAfterHc07.GetProperty("availableBalance").GetString());
        var paymentAfterHc07 = await client.GetFromJsonAsync<JsonElement>($"/api/payments/{paymentRef}");
        Assert.Equal("Refunded", paymentAfterHc07.GetProperty("state").GetString());

        // Support sees timeline & resolves discrepancy without mutating money
        var supportId = Guid.NewGuid();
        client.DefaultRequestHeaders.Authorization = Bearer(supportId, "Support");
        var timeline = await client.GetFromJsonAsync<PaymentTimelineView>($"/api/support/payments/{paymentRef}/timeline");
        Assert.NotNull(timeline);
        Assert.Equal(PayLink.Domain.Payments.PaymentStateKind.Refunded, timeline.State);
        var conflictKey = $"electroco:{paymentRef}:terminal-outcome";
        using var resolveResp = await client.PostAsJsonAsync(
            $"/api/support/discrepancies/{Uri.EscapeDataString(conflictKey)}/resolution",
            new
            {
                disposition = DiscrepancyResolutionDisposition.ConfirmedExternalMismatch,
                reason = "Confirmed biller file conflict; payment remains refunded."
            });
        Assert.Equal(HttpStatusCode.OK, resolveResp.StatusCode);
    }

    [PostgresFact]
    public async Task SignedTopUpNetRetrySettlesAnInboxRecordLeftBeforeSettlementExactlyOnce()
    {
        const string secret = "topupnet-integration-only-signing-secret";
        const decimal principal = 100.00m;
        var userId = Guid.NewGuid();
        await SeedFundedWalletAsync(userId, Guid.NewGuid(), 1000.00m);

        using var app = CreateApp(
            new Dictionary<string, string?>
            {
                ["Payments:EnableBackgroundWorker"] = "false",
                ["Outbox:EnablePublisherWorker"] = "false",
                ["RabbitMq:Enabled"] = "false",
                ["Billers:TopUpNet:SigningSecret"] = secret
            },
            services =>
            {
                services.RemoveAll<IBillerGatewayPort>();
                services.AddSingleton<IBillerGatewayPort>(new StubPendingGateway());
            });
        using var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = Bearer(userId, "Customer");

        using var inquire = await client.PostAsJsonAsync("/api/bills/inquire", new
        {
            billerCode = "topupnet",
            serviceCode = "mobile",
            accountReference = "01012345678",
            declaredPrincipal = principal
        });
        Assert.Equal(HttpStatusCode.OK, inquire.StatusCode);
        var quote = await inquire.Content.ReadFromJsonAsync<JsonElement>();
        var quoteId = quote.GetProperty("quoteId").GetString();
        var authorizedTotal = quote.GetProperty("total").GetString();

        using var paymentRequest = new HttpRequestMessage(HttpMethod.Post, "/api/payments")
        {
            Content = JsonContent.Create(new { quoteId, authorizedTotal, currency = "EGP" })
        };
        paymentRequest.Headers.Add("Idempotency-Key", $"callback-retry-{Guid.NewGuid():N}");
        using var paymentResponse = await client.SendAsync(paymentRequest);
        Assert.Equal(HttpStatusCode.Accepted, paymentResponse.StatusCode);
        var paymentReference = (await paymentResponse.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("reference").GetString()!;
        var eventId = $"EVT-{Guid.NewGuid():N}";
        var externalReference = $"TOP-{paymentReference}";

        // Persist only what the first callback committed before an interruption. A later
        // request gets a separate database scope, as it would after a restart.
        using (var scope = app.Services.CreateScope())
        {
            var dispatch = scope.ServiceProvider.GetRequiredService<PaymentDispatchService>();
            Assert.Equal(PayLink.Domain.Payments.PaymentStateKind.SentToBiller, await dispatch.DispatchAsync(paymentReference));
            var callbackInbox = scope.ServiceProvider.GetRequiredService<IBillerCallbackInbox>();
            var receipt = await callbackInbox.RecordAsync(
                new BillerCallbackEvidence("topupnet", eventId, paymentReference, externalReference, principal, "EGP", Succeeded: true),
                CancellationToken.None);
            Assert.Equal(BillerCallbackReceipt.Received, receipt);
        }

        using var callbackClient = app.CreateClient();
        using var conflicting = await SendCallbackAsync("failed");
        Assert.Equal(HttpStatusCode.OK, conflicting.StatusCode);
        var beforeRetry = await client.GetFromJsonAsync<JsonElement>($"/api/payments/{paymentReference}");
        Assert.Equal("SentToBiller", beforeRetry.GetProperty("state").GetString());

        using var retry = await SendCallbackAsync("success");
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        var completed = await client.GetFromJsonAsync<JsonElement>($"/api/payments/{paymentReference}");
        Assert.Equal("Completed", completed.GetProperty("state").GetString());

        using var duplicate = await SendCallbackAsync("success");
        Assert.Equal(HttpStatusCode.OK, duplicate.StatusCode);
        var wallet = await client.GetFromJsonAsync<JsonElement>("/api/wallets/me");
        Assert.Equal("898.50", wallet.GetProperty("availableBalance").GetString());
        Assert.Equal("0.00", wallet.GetProperty("heldBalance").GetString());

        await using var connection = new NpgsqlConnection(Environment.GetEnvironmentVariable("PAYLINK_TEST_DB_OWNER"));
        await connection.OpenAsync();
        await using var countCaptures = new NpgsqlCommand(
            """SELECT COUNT(*) FROM journals WHERE "EventReference" = @captureRef;""", connection);
        countCaptures.Parameters.AddWithValue("captureRef", $"CAP-{paymentReference}");
        Assert.Equal(1L, Assert.IsType<long>(await countCaptures.ExecuteScalarAsync()));

        async Task<HttpResponseMessage> SendCallbackAsync(string outcome)
        {
            var body = JsonSerializer.Serialize(new
            {
                eventId,
                paymentReference,
                externalReference,
                principal,
                currency = "EGP",
                outcome
            });
            var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
            var signature = Convert.ToHexStringLower(HMACSHA256.HashData(
                Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes($"{timestamp}.{body}")));
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/webhooks/topupnet")
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
            request.Headers.Add("X-TopUpNet-Timestamp", timestamp);
            request.Headers.Add("X-TopUpNet-Signature", signature);
            return await callbackClient.SendAsync(request);
        }
    }

    [PostgresFact]
    public async Task Ac11CrashAfterProviderCommitRecoversViaStatusCheckWithSingleCapture()
    {
        var userId = Guid.NewGuid();
        var walletId = Guid.NewGuid();
        await SeedFundedWalletAsync(userId, walletId, 1000.00m);

        var gateway = new CrashAfterProviderCommitGateway();
        using var app = CreateApp(
            new Dictionary<string, string?>
            {
                ["Payments:EnableBackgroundWorker"] = "false",
                ["Outbox:EnablePublisherWorker"] = "false",
                ["RabbitMq:Enabled"] = "false"
            },
            services =>
            {
                services.RemoveAll<IBillerGatewayPort>();
                services.AddSingleton<IBillerGatewayPort>(gateway);
            });
        using var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = Bearer(userId, "Customer");

        var accountReference = $"METER-{Guid.NewGuid():N}"[..16];
        using var inquire = await client.PostAsJsonAsync("/api/bills/inquire", new
        {
            billerCode = "electroco",
            serviceCode = "electricity",
            accountReference
        });
        Assert.Equal(HttpStatusCode.OK, inquire.StatusCode);
        var quoteId = (await inquire.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("quoteId").GetString()!;

        using var payReq = new HttpRequestMessage(HttpMethod.Post, "/api/payments")
        {
            Content = JsonContent.Create(new { quoteId, authorizedTotal = "352.50", currency = "EGP" })
        };
        payReq.Headers.Add("Idempotency-Key", $"ac11-crash-{Guid.NewGuid():N}");
        using var payResp = await client.SendAsync(payReq);
        Assert.Equal(HttpStatusCode.Accepted, payResp.StatusCode);
        var payJson = await payResp.Content.ReadFromJsonAsync<JsonElement>();
        var paymentRef = payJson.GetProperty("reference").GetString()!;

        // 1. Dispatch commits at provider then loses connection/crashes before local completion -> Unknown (funds stay held)
        using (var firstScope = app.Services.CreateScope())
        {
            var dispatch = firstScope.ServiceProvider.GetRequiredService<PaymentDispatchService>();
            var stateAfterLoss = await dispatch.DispatchAsync(paymentRef);
            Assert.Equal(PayLink.Domain.Payments.PaymentStateKind.Unknown, stateAfterLoss);
            Assert.Equal(1, gateway.PayCalls);
        }

        var walletDuringUnknown = await client.GetFromJsonAsync<JsonElement>("/api/wallets/me");
        Assert.Equal("647.50", walletDuringUnknown.GetProperty("availableBalance").GetString());
        Assert.Equal("352.50", walletDuringUnknown.GetProperty("heldBalance").GetString());

        // 2. Restarted worker runs status check -> provider reports Confirmed -> Completed once, never calls PayAsync twice
        using (var recoveryScope = app.Services.CreateScope())
        {
            var dispatch = recoveryScope.ServiceProvider.GetRequiredService<PaymentDispatchService>();
            var recovered = await dispatch.RunStatusCheckAsync(paymentRef, 1);
            Assert.Equal(PayLink.Domain.Payments.PaymentStateKind.Completed, recovered);
            // Replay a second status check race: must remain idempotent with zero second capture.
            Assert.Equal(PayLink.Domain.Payments.PaymentStateKind.Completed, await dispatch.RunStatusCheckAsync(paymentRef, 2));
            Assert.Equal(1, gateway.PayCalls);
        }

        var walletAfterRecovery = await client.GetFromJsonAsync<JsonElement>("/api/wallets/me");
        Assert.Equal("647.50", walletAfterRecovery.GetProperty("availableBalance").GetString());
        Assert.Equal("0.00", walletAfterRecovery.GetProperty("heldBalance").GetString());

        await using var conn = new NpgsqlConnection(Environment.GetEnvironmentVariable("PAYLINK_TEST_DB_OWNER"));
        await conn.OpenAsync();
        await using var countCaptures = new NpgsqlCommand(
            """SELECT COUNT(*) FROM journals WHERE "EventReference" = @ref;""", conn);
        countCaptures.Parameters.AddWithValue("ref", $"CAP-{paymentRef}");
        Assert.Equal(1L, Assert.IsType<long>(await countCaptures.ExecuteScalarAsync()));

        var paymentAfter = await client.GetFromJsonAsync<JsonElement>($"/api/payments/{paymentRef}");
        Assert.Equal("Completed", paymentAfter.GetProperty("state").GetString());
        var businessDate = DateOnly.Parse(paymentAfter.GetProperty("businessDate").GetString()!, CultureInfo.InvariantCulture);

        using (var auditScope = app.Services.CreateScope())
        {
            var integrity = auditScope.ServiceProvider.GetRequiredService<PayLink.Application.Accounts.ILedgerIntegrityJob>();
            var report = await integrity.RunAsync(businessDate, CancellationToken.None);
            Assert.DoesNotContain(report.Findings, f => f.Issue == "JournalImbalance");
            Assert.DoesNotContain(report.Findings, f =>
                (f.Issue is "NegativeBucket" or "HoldMismatch")
                && string.Equals(f.Reference, walletId.ToString("D"), StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(report.Findings, f =>
                f.Reference == $"HOLD-{paymentRef}"
                || f.Reference == $"CAP-{paymentRef}"
                || f.Reference == paymentRef);
        }
    }

    [Fact]
    public async Task ApiValidationAndPaginationContractsEnforceGuards()
    {
        using var app = CreateApp(new Dictionary<string, string?>
        {
            ["Payments:EnableBackgroundWorker"] = "false",
            ["Outbox:EnablePublisherWorker"] = "false",
            ["RabbitMq:Enabled"] = "false"
        });
        using var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = Bearer(Guid.NewGuid(), "Customer");

        using var overPreciseInquiry = await client.PostAsJsonAsync("/api/bills/inquire", new
        {
            billerCode = "netco",
            serviceCode = "internet",
            accountReference = "NET-999",
            declaredPrincipal = "10.001"
        });
        Assert.Equal(HttpStatusCode.BadRequest, overPreciseInquiry.StatusCode);

        using var invalidPageSize = await client.GetAsync("/api/payments?pageSize=0");
        Assert.Equal(HttpStatusCode.BadRequest, invalidPageSize.StatusCode);

        using var invalidLimit = await client.GetAsync("/api/wallets/me/ledger?limit=200");
        Assert.Equal(HttpStatusCode.BadRequest, invalidLimit.StatusCode);
    }

    private sealed class CrashAfterProviderCommitGateway : IBillerGatewayPort
    {
        public int PayCalls { get; private set; }
        private string? committedRef;

        public Task<BillerBillInquiry?> InquireAsync(string billerCode, string accountReference, CancellationToken cancellationToken = default) =>
            Task.FromResult<BillerBillInquiry?>(new BillerBillInquiry($"INV-{accountReference}", "2026-12", 350.00m, "EGP"));

        public Task<BillerDispatchOutcome> PayAsync(BillerPayInstruction instruction, CancellationToken cancellationToken = default)
        {
            PayCalls += 1;
            committedRef = $"EC-{instruction.PaymentReference}";
            throw new OperationCanceledException("Simulated timeout after remote provider committed.");
        }

        public Task<BillerDispatchOutcome> GetStatusAsync(string billerCode, string paymentReference, CancellationToken cancellationToken = default) =>
            Task.FromResult(committedRef is not null
                ? new BillerDispatchOutcome(BillerDispatchOutcomeKind.Confirmed, committedRef, null)
                : BillerDispatchOutcome.Unknown);
    }

    private sealed class StubPendingGateway : IBillerGatewayPort
    {
        public Task<BillerBillInquiry?> InquireAsync(string billerCode, string accountReference, CancellationToken cancellationToken = default) =>
            Task.FromResult<BillerBillInquiry?>(null);

        public Task<BillerDispatchOutcome> PayAsync(BillerPayInstruction instruction, CancellationToken cancellationToken = default) =>
            Task.FromResult(new BillerDispatchOutcome(BillerDispatchOutcomeKind.Pending, $"TOP-{instruction.PaymentReference}", null));

        public Task<BillerDispatchOutcome> GetStatusAsync(string billerCode, string paymentReference, CancellationToken cancellationToken = default) =>
            Task.FromResult(BillerDispatchOutcome.Unknown);
    }

    private static async Task SeedFundedWalletAsync(Guid userId, Guid walletId, decimal amount)
    {
        await using var conn = new NpgsqlConnection(Environment.GetEnvironmentVariable("PAYLINK_TEST_DB_OWNER"));
        await conn.OpenAsync();

        var availableAccId = Guid.NewGuid();
        var clearingAccId = Guid.NewGuid();
        var journalId = Guid.NewGuid();
        var phone = $"+2010{Random.Shared.Next(10_000_000, 99_999_999)}";
        var email = $"pay-{userId:N}@example.com";

        await using var cmd = new NpgsqlCommand("""
            INSERT INTO users ("Id", "Name", "NormalizedPhone", "NormalizedEmail", "PasswordHash", "Role", "KycLevel", "Status", "CreatedAt")
            VALUES (@u, 'Pay User', @phone, @email, 'hash', 'Customer', 'Basic', 'Active', now());
            INSERT INTO wallets ("Id", "OwnerId", "Currency", "CreatedAt")
            VALUES (@w, @u, 'EGP', now());
            INSERT INTO posting_accounts ("Id", "WalletId", "Kind", "Code", "Currency")
            VALUES
                (@avail, @w, 'Available', @availCode, 'EGP'),
                (@clear, NULL, 'FundingClearing', @clearCode, 'EGP');
            INSERT INTO journals ("Id", "EventReference", "Kind", "PaymentId", "ReversesId", "Currency", "PostedAt")
            VALUES (@j, @jref, 'Funding', NULL, NULL, 'EGP', now());
            INSERT INTO ledger_entries ("JournalId", "LineNo", "PostingAccountId", "SignedAmount")
            VALUES
                (@j, 1, @clear, -@amt),
                (@j, 2, @avail, @amt);
            """, conn);

        cmd.Parameters.AddWithValue("u", userId);
        cmd.Parameters.AddWithValue("phone", phone);
        cmd.Parameters.AddWithValue("email", email);
        cmd.Parameters.AddWithValue("w", walletId);
        cmd.Parameters.AddWithValue("avail", availableAccId);
        cmd.Parameters.AddWithValue("availCode", $"wallet:{walletId:D}:available");
        cmd.Parameters.AddWithValue("clear", clearingAccId);
        cmd.Parameters.AddWithValue("clearCode", $"system:test-clearing:{walletId:D}");
        cmd.Parameters.AddWithValue("j", journalId);
        cmd.Parameters.AddWithValue("jref", $"FUND-{walletId:N}");
        cmd.Parameters.AddWithValue("amt", amount);
        await cmd.ExecuteNonQueryAsync();
    }

    private static WebApplicationFactory<PaymentsController> CreateApp(
        Dictionary<string, string?> extraConfig,
        Action<IServiceCollection>? configureServices = null) =>
        new WebApplicationFactory<PaymentsController>().WithWebHostBuilder(host =>
        {
            host.ConfigureAppConfiguration((_, configuration) =>
            {
                var settings = new Dictionary<string, string?>
                {
                    ["Authentication:Issuer"] = Issuer,
                    ["Authentication:Audience"] = Audience,
                    ["Authentication:SigningKey"] = Key,
                    ["Database:Host"] = "127.0.0.1",
                    ["Database:Port"] = Environment.GetEnvironmentVariable("PAYLINK_TEST_DB_PORT") ?? "5432",
                    ["Database:Password"] = Environment.GetEnvironmentVariable("PAYLINK_TEST_DB_API_PASSWORD") ?? "unused",
                    ["Notifications:EnableBackgroundWorker"] = "false",
                    ["Settlement:SigningKeys:electroco"] = SettlementKey
                };
                foreach (var pair in extraConfig)
                {
                    settings[pair.Key] = pair.Value;
                }

                configuration.AddInMemoryCollection(settings);
            });
            if (configureServices is not null)
            {
                host.ConfigureServices(configureServices);
            }
        });

    private static AuthenticationHeaderValue Bearer(Guid userId, string role)
    {
        var credentials = new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(Key)), SecurityAlgorithms.HmacSha256);
        var token = new JwtSecurityToken(
            Issuer,
            Audience,
            [new Claim("sub", userId.ToString("D")), new Claim("role", role)],
            expires: DateTime.UtcNow.AddMinutes(5),
            signingCredentials: credentials);
        return new AuthenticationHeaderValue("Bearer", new JwtSecurityTokenHandler().WriteToken(token));
    }

    private sealed class StubRefusingGateway : IBillerGatewayPort
    {
        public Task<BillerBillInquiry?> InquireAsync(string billerCode, string accountReference, CancellationToken cancellationToken = default) =>
            Task.FromResult<BillerBillInquiry?>(new BillerBillInquiry($"INV-{accountReference}", "2026-12", 350.00m, "EGP"));

        public Task<BillerDispatchOutcome> PayAsync(BillerPayInstruction instruction, CancellationToken cancellationToken = default) =>
            Task.FromResult(new BillerDispatchOutcome(BillerDispatchOutcomeKind.Refused, $"EC-{instruction.PaymentReference}", "account_refused"));

        public Task<BillerDispatchOutcome> GetStatusAsync(string billerCode, string paymentReference, CancellationToken cancellationToken = default) =>
            Task.FromResult(BillerDispatchOutcome.Unknown);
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
