using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Npgsql;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using PayLink.Api.Auth;
using PayLink.Api.Health;
using PayLink.Api.Messaging;
using PayLink.Api.Notifications;
using PayLink.Api.Observability;
using PayLink.Api.Payments;
using PayLink.Application.Accounts;
using PayLink.Application.BillerCatalog;
using PayLink.Application.BillerIntegration;
using PayLink.Application.Events;
using PayLink.Application.Notifications;
using PayLink.Application.Payments;
using PayLink.Application.Reconciliation;
using PayLink.Infrastructure.Accounts;
using PayLink.Infrastructure.BillerIntegration;
using PayLink.Infrastructure.BillerIntegration.AquaCo;
using PayLink.Infrastructure.BillerIntegration.ElectroCo;
using PayLink.Infrastructure.BillerIntegration.TopUpNet;
using PayLink.Infrastructure.BillerCatalog;
using PayLink.Infrastructure.Messaging;
using PayLink.Infrastructure.Notifications;
using PayLink.Infrastructure.Outbox;
using PayLink.Infrastructure.Payments;
using PayLink.Infrastructure.Persistence;
using PayLink.Infrastructure.Reconciliation;
using System.Text;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddControllers();
builder.Services.AddOpenApi();
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(options =>
{
    options.Events = new JwtBearerEvents
    {
        OnMessageReceived = context =>
        {
            var request = context.Request;
            if (BrowserSession.Requested(request) && !request.Headers.ContainsKey("Authorization"))
                context.Token = request.Cookies["paylink_access"];
            return Task.CompletedTask;
        },
        OnTokenValidated = context =>
        {
            var request = context.Request;
            if (BrowserSession.Requested(request) &&
                request.Headers["X-PayLink-User"] != context.Principal?.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value)
                context.Fail("Account changed. Sign in again.");
            return Task.CompletedTask;
        }
    };
    var authentication = builder.Configuration.GetSection("Authentication");
    options.Authority = authentication["Authority"];
    options.Audience = authentication["Audience"];
    if (authentication["SigningKey"] is { Length: > 0 } signingKey)
    {
        var key = Encoding.UTF8.GetBytes(signingKey);
        if (key.Length < 32 || string.IsNullOrWhiteSpace(authentication["Issuer"])
            || string.IsNullOrWhiteSpace(authentication["Audience"]))
        {
            throw new InvalidOperationException("Local JWT validation requires an issuer, audience and a 32-byte signing key.");
        }

        options.TokenValidationParameters.ValidIssuer = authentication["Issuer"];
        options.TokenValidationParameters.IssuerSigningKey = new SymmetricSecurityKey(key);
        options.TokenValidationParameters.ValidAlgorithms = [SecurityAlgorithms.HmacSha256];
        options.TokenValidationParameters.ValidateLifetime = true;
        options.TokenValidationParameters.ClockSkew = TimeSpan.Zero;
    }
});
builder.Services.AddAuthorization();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped(services =>
{
    var context = services.GetRequiredService<IHttpContextAccessor>().HttpContext;
    var principal = context?.User;
    var actor = principal?.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value
        ?? principal?.FindFirst("sub")?.Value;
    var role = principal?.IsInRole("Admin") == true ? "admin" : principal?.IsInRole("Support") == true ? "support" : null;
    return new AuditOrigin(role is null ? null : actor, role, context?.TraceIdentifier);
});
builder.Services.AddDbContext<PayLinkDbContext>((services, options) =>
    options.UseNpgsql(services.GetRequiredService<NpgsqlDataSource>()));
builder.Services.AddSingleton<IPasswordHasher, PasswordHasher>();
builder.Services.AddSingleton<IRefreshTokenGenerator, RefreshTokenGenerator>();
builder.Services.AddSingleton<IAccessTokenIssuer, JwtAccessTokenIssuer>();
builder.Services.AddScoped<IAccountRegistrationStore, PostgresAccountRegistrationStore>();
builder.Services.AddScoped<ICustomerRegistrationService, CustomerRegistrationService>();
builder.Services.AddScoped<IAgentProvisioningStore, PostgresAgentProvisioningStore>();
builder.Services.AddScoped<IAgentProvisioningService, AgentProvisioningService>();
builder.Services.AddScoped<IAuthSessionStore, PostgresAuthSessionStore>();
builder.Services.AddScoped<IAuthSessionService, AuthSessionService>();
builder.Services.AddScoped<IPasswordResetStore, PostgresPasswordResetStore>();
builder.Services.AddSingleton<IPasswordResetNotifier, NotificationProviderPasswordResetNotifier>();
builder.Services.AddScoped<IPasswordResetService, PasswordResetService>();
builder.Services.AddScoped<IKycUpgradeStore, PostgresKycUpgradeStore>();
builder.Services.AddScoped<IKycUpgradeService, KycUpgradeService>();
builder.Services.AddScoped<IWalletReadStore, PostgresWalletReadStore>();
builder.Services.AddScoped<IPaymentReadStore, PostgresPaymentReadStore>();
builder.Services.AddScoped<IAuditReadStore, PostgresAuditReadStore>();
builder.Services.AddScoped<IResourceReadService, ResourceReadService>();
builder.Services.AddScoped<ILedgerJournalStore, PostgresLedgerJournalStore>();
builder.Services.AddScoped<ILedgerJournalService, LedgerJournalService>();
builder.Services.AddSingleton<ISimulatedCardGateway, SimulatedCardGateway>();
builder.Services.AddScoped<IWalletTopUpStore, PostgresWalletTopUpStore>();
builder.Services.AddScoped<IWalletTopUpService, WalletTopUpService>();
builder.Services.AddScoped<IBillerCatalog, PostgresBillerCatalog>();
builder.Services.AddScoped<IBillerCallbackInbox, PostgresBillerCallbackInbox>();
var notificationOptions = new NotificationOptions();
builder.Configuration.GetSection(NotificationOptions.SectionName).Bind(notificationOptions);
builder.Services.AddSingleton(notificationOptions);
builder.Services.AddSingleton(notificationOptions.ToRetryPolicy());
builder.Services.AddSingleton<INotificationTemplateRenderer, PaymentNotificationTemplates>();
builder.Services.AddSingleton<MockSmsProvider>();
builder.Services.AddSingleton<MockPushProvider>();
builder.Services.AddSingleton<INotificationProvider>(services => services.GetRequiredService<MockSmsProvider>());
builder.Services.AddSingleton<INotificationProvider>(services => services.GetRequiredService<MockPushProvider>());
builder.Services.AddScoped<PostgresNotificationStore>();
builder.Services.AddScoped<INotificationStore>(services => services.GetRequiredService<PostgresNotificationStore>());
builder.Services.AddScoped<IDeliveryDestinationService>(services => services.GetRequiredService<PostgresNotificationStore>());
builder.Services.AddScoped<INotificationService>(services => new NotificationService(
    services.GetRequiredService<INotificationStore>(),
    services.GetRequiredService<INotificationTemplateRenderer>(),
    services.GetServices<INotificationProvider>(),
    services.GetRequiredService<PayLink.Domain.Notifications.NotificationRetryPolicy>(),
    services.GetRequiredService<TimeProvider>(),
    TimeSpan.FromSeconds(notificationOptions.StaleSendingTimeoutSeconds)));
builder.Services.AddHostedService<NotificationRetryWorker>();

var outboxOptions = new OutboxOptions();
builder.Configuration.GetSection(OutboxOptions.SectionName).Bind(outboxOptions);
var rabbitMqOptions = new RabbitMqOptions();
builder.Configuration.GetSection(RabbitMqOptions.SectionName).Bind(rabbitMqOptions);
builder.Services.AddSingleton(outboxOptions);
builder.Services.AddSingleton(rabbitMqOptions);
builder.Services.AddSingleton<MessagingMetrics>();
builder.Services.AddSingleton<RabbitMqConnectionProvider>();
builder.Services.AddSingleton<IEventPublisher, RabbitMqEventPublisher>();
builder.Services.AddSingleton<RabbitMqNotificationConsumerRunner>();
builder.Services.AddSingleton<RabbitMqReconciliationConsumerRunner>();
builder.Services.AddScoped<PostgresOutboxStore>();
builder.Services.AddScoped<IOutboxWriter>(services => services.GetRequiredService<PostgresOutboxStore>());
builder.Services.AddScoped<IOutboxStore>(services => services.GetRequiredService<PostgresOutboxStore>());
builder.Services.AddScoped<IConsumerInbox, PostgresConsumerInbox>();
builder.Services.AddScoped(services => new OutboxPublisherProcessor(
    services.GetRequiredService<IOutboxStore>(),
    services.GetRequiredService<IEventPublisher>(),
    services.GetRequiredService<TimeProvider>(),
    TimeSpan.FromSeconds(Math.Max(1, outboxOptions.LeaseSeconds)),
    TimeSpan.FromSeconds(Math.Max(1, outboxOptions.BaseRetrySeconds)),
    TimeSpan.FromSeconds(Math.Max(1, outboxOptions.MaxRetrySeconds))));
builder.Services.AddScoped(services => new PaymentOutcomeEventConsumer(
    services.GetRequiredService<IConsumerInbox>(),
    services.GetRequiredService<INotificationService>(),
    services.GetRequiredService<TimeProvider>(),
    rabbitMqOptions.MaxConsumerRetries));
builder.Services.AddHostedService<OutboxPublisherWorker>();
builder.Services.AddHostedService<RabbitMqNotificationConsumerWorker>();
builder.Services.AddHostedService<RabbitMqReconciliationConsumerWorker>();

builder.Services.AddSingleton(services =>
{
    var options = new PaymentWorkerOptions();
    services.GetRequiredService<IConfiguration>().GetSection(PaymentWorkerOptions.SectionName).Bind(options);
    return options;
});
builder.Services.AddSingleton<PaymentDispatchSignal>();
builder.Services.AddScoped<IServiceCatalogReader, PostgresServiceCatalogReader>();
builder.Services.AddScoped<IPricingRuleReader, PostgresPricingRules>();
builder.Services.AddScoped<IRuleConfigurationStore, PostgresPricingRules>();
builder.Services.AddScoped<IBillerGatewayPort, AdapterBillerGatewayPort>();
builder.Services.AddScoped<IQuoteStore, PostgresQuoteStore>();
builder.Services.AddScoped<IAccountRestrictionStore, PostgresAccountRestrictionStore>();
builder.Services.AddScoped<PostgresPaymentAuthorizationStore>();
builder.Services.AddScoped<IPaymentIdempotencyStore>(services => services.GetRequiredService<PostgresPaymentAuthorizationStore>());
builder.Services.AddScoped<IPaymentAuthorizationUnitOfWork>(services => services.GetRequiredService<PostgresPaymentAuthorizationStore>());
builder.Services.AddScoped<IdempotentPaymentCreator>();
builder.Services.AddScoped<BillInquiryService>();
builder.Services.AddScoped<PaymentAuthorizationService>();
builder.Services.AddScoped<PostgresPaymentDispatchStore>();
builder.Services.AddScoped<IPaymentDispatchStore>(services => services.GetRequiredService<PostgresPaymentDispatchStore>());
builder.Services.AddScoped<PaymentDispatchService>();
builder.Services.AddScoped<PostgresPaymentTimelineAndDisputeStore>();
builder.Services.AddScoped<IPaymentTimelineReader>(services => services.GetRequiredService<PostgresPaymentTimelineAndDisputeStore>());
builder.Services.AddScoped<IDisputeCaseStore>(services => services.GetRequiredService<PostgresPaymentTimelineAndDisputeStore>());
builder.Services.AddScoped<IRefundQueries>(services => services.GetRequiredService<PostgresPaymentTimelineAndDisputeStore>());
builder.Services.AddScoped<IPaymentCompensationPort, PostgresRefundPosting>();
builder.Services.AddScoped<PaymentTimelineAndDisputeService>();
builder.Services.AddScoped<ILedgerIntegrityJob, PostgresLedgerIntegrityJob>();
builder.Services.AddHostedService<LedgerIntegrityWorker>();
builder.Services.AddScoped<PostgresReconciliationStores>();
builder.Services.AddScoped<IPaymentSettlementStore>(services => services.GetRequiredService<PostgresReconciliationStores>());
builder.Services.AddScoped<ISettlementRunStore>(services => services.GetRequiredService<PostgresReconciliationStores>());
builder.Services.AddScoped<IPaymentAbsenceQuery>(services => services.GetRequiredService<PostgresReconciliationStores>());
builder.Services.AddScoped<IDiscrepancyCaseStore>(services => services.GetRequiredService<PostgresReconciliationStores>());
builder.Services.AddScoped<IReconciliationConsumerInbox>(services => services.GetRequiredService<PostgresReconciliationStores>());
builder.Services.AddSingleton<SettlementFileValidator>();
builder.Services.AddScoped<PaymentEvidenceProcessor>();
builder.Services.AddScoped<BillerCallbackSettlementBridge>();
builder.Services.AddScoped<DiscrepancyResolutionService>();
builder.Services.AddScoped<SettlementFileReconciliationService>();
builder.Services.AddScoped<ReconciliationWorkerConsumer>();
builder.Services.AddSingleton<PaymentDispatchWorker>();
builder.Services.AddHostedService(services => services.GetRequiredService<PaymentDispatchWorker>());
foreach (var (adapter, port) in new[] { ("ElectroCo", 5001), ("AquaCo", 5002), ("TopUpNet", 5003) })
{
    builder.Services.AddHttpClient(adapter, client =>
    {
        client.BaseAddress = new Uri(builder.Configuration[$"Billers:{adapter}:BaseUrl"] ?? $"http://localhost:{port}/");
        client.Timeout = TimeSpan.FromSeconds(builder.Configuration.GetValue("Billers:LiveTimeoutSeconds", 10));
    }).RemoveAllLoggers()
      .AddHttpMessageHandler(services => new BillerDiagnostics(
          adapter,
          services.GetRequiredService<ILogger<BillerDiagnostics>>(),
          services.GetRequiredService<PayLinkTelemetry>()));
}
builder.Services.AddSingleton<IBillerAdapterFactory>(services =>
{
    var clients = services.GetRequiredService<IHttpClientFactory>();
    var electroCoVersion = builder.Configuration.GetValue("Billers:ElectroCo:Version", 1);
    return new BillerAdapterFactory(
    [
        new("ElectroCo", () => electroCoVersion switch
        {
            1 => new ElectroCoV1Adapter(clients.CreateClient("ElectroCo")),
            2 => new ElectroCoV2Adapter(clients.CreateClient("ElectroCo"),
                builder.Configuration["Billers:ElectroCo:V2SigningSecret"]
                ?? throw new InvalidOperationException("Billers:ElectroCo:V2SigningSecret is required for v2."),
                TimeProvider.System),
            _ => throw new InvalidOperationException("Unsupported ElectroCo version.")
        }),
        new("AquaCo", () => new AquaCoAdapter(clients.CreateClient("AquaCo"))),
        new("TopUpNet", () => new TopUpNetAdapter(clients.CreateClient("TopUpNet")))
    ]);
});
builder.Services.AddSingleton<NpgsqlDataSource>(_ =>
{
    var connection = new NpgsqlConnectionStringBuilder
    {
        Host = builder.Configuration["Database:Host"] ?? "postgres",
        Port = builder.Configuration.GetValue("Database:Port", 5432),
        Database = "paylink",
        Username = builder.Configuration["Database:Username"] ?? "paylink_api",
        Password = builder.Configuration["Database:Password"]
            ?? throw new InvalidOperationException("Database:Password is required."),
        Timeout = 3,
        // Leave database capacity for maintenance and the migration role.
        MaxPoolSize = builder.Configuration.GetValue("Database:MaxPoolSize", 24),
        CommandTimeout = args.Contains("--migrate", StringComparer.Ordinal) ? 60 : 5
    };
    return NpgsqlDataSource.Create(connection.ConnectionString);
});
builder.Services.AddHealthChecks().AddCheck<PostgresReadiness>("postgres");

builder.Services.AddScoped<StaffProvisioning>();
builder.Services.AddScoped<DailyFinance>();
builder.Services.AddScoped<OperationsReader>();
builder.Services.AddHostedService<OperationsWorker>();
builder.Services.AddSingleton(new NetCoSchedule(builder.Configuration.GetValue("NetCo:Cutoff", new TimeOnly(18, 0))));
builder.Services.AddScoped<NetCoBatches>();
builder.Services.AddScoped<INetCoBatchGuard, NetCoBatches>();
var observabilityOptions = new ObservabilityOptions();
builder.Configuration.GetSection(ObservabilityOptions.SectionName).Bind(observabilityOptions);
builder.Services.AddSingleton(observabilityOptions);
builder.Services.AddSingleton<PayLinkTelemetry>();
builder.Services.AddHostedService<OperationalMetricsWorker>();
var otel = builder.Services.AddOpenTelemetry()
    .ConfigureResource(resource => resource.AddService("PayLink.Api"))
    .WithMetrics(metrics => metrics
        .AddAspNetCoreInstrumentation()
        .AddHttpClientInstrumentation()
        .AddMeter(PayLinkTelemetry.MeterName)
        .AddMeter(MessagingMetrics.MeterName)
        .AddPrometheusExporter())
    .WithTracing(tracing =>
    {
        tracing
            .AddSource(PayLinkTelemetry.ActivitySourceName)
            .AddAspNetCoreInstrumentation()
            .AddHttpClientInstrumentation();
        if (!string.IsNullOrWhiteSpace(builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]))
        {
            tracing.AddOtlpExporter();
        }
    });
var app = builder.Build();
if (args.Contains("--provision-staff", StringComparer.Ordinal))
{
    if (!Console.IsInputRedirected) throw new InvalidOperationException("Supply the password through redirected standard input.");
    using var scope = app.Services.CreateScope();
    var staff = scope.ServiceProvider.GetRequiredService<StaffProvisioning>();
    var id = await staff.CreateAsync(Environment.GetEnvironmentVariable("STAFF_ROLE"),
        Environment.GetEnvironmentVariable("STAFF_NAME"), Environment.GetEnvironmentVariable("STAFF_EMAIL"),
        Environment.GetEnvironmentVariable("STAFF_PHONE"), await Console.In.ReadLineAsync());
    Console.WriteLine($"Provisioned staff account {id}.");
    return;
}
if (args.Contains("--migrate", StringComparer.Ordinal))
{
    using var scope = app.Services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<PayLinkDbContext>();
    await db.Database.MigrateAsync();
    return;
}

// Propagate bounded correlation ID across logs, traces, and responses without touching auth headers.
app.Use(async (context, next) =>
{
    var incoming = context.Request.Headers["X-Correlation-Id"].ToString().Trim();
    if (!string.IsNullOrWhiteSpace(incoming)
        && incoming.Length <= 64
        && incoming.All(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_' or '.'))
    {
        context.TraceIdentifier = incoming;
    }

    context.Response.Headers["X-Correlation-Id"] = context.TraceIdentifier;
    var logger = context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("PayLink.Correlation");
    using (logger.BeginScope(new Dictionary<string, object?>
    {
        ["CorrelationId"] = context.TraceIdentifier,
        ["TraceId"] = System.Diagnostics.Activity.Current?.TraceId.ToString() ?? string.Empty
    }))
    {
        await next(context);
    }
});

// Financial data and authorization failures must not remain in browser or proxy caches.
app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/api"))
        context.Response.Headers.CacheControl = "no-store";
    await next(context);
});
app.UseAuthentication();
app.UseAuthorization();
app.MapControllers();
app.MapOpenApi();
app.UseSwaggerUI(options => options.SwaggerEndpoint("/openapi/v1.json", "PayLink API v1"));
app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false });
app.MapHealthChecks("/health/ready");
app.MapHealthChecks("/health");
app.MapPrometheusScrapingEndpoint("/metrics");
app.Run();
