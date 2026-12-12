using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Npgsql;
using PayLink.Api.Auth;
using PayLink.Api.Health;
using PayLink.Application.Accounts;
using PayLink.Application.BillerCatalog;
using PayLink.Application.BillerIntegration;
using PayLink.Infrastructure.Accounts;
using PayLink.Infrastructure.BillerIntegration;
using PayLink.Infrastructure.BillerIntegration.AquaCo;
using PayLink.Infrastructure.BillerIntegration.ElectroCo;
using PayLink.Infrastructure.BillerIntegration.TopUpNet;
using PayLink.Infrastructure.BillerCatalog;
using PayLink.Infrastructure.Persistence;
using System.Text;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddControllers();
builder.Services.AddOpenApi();
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(options =>
{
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
builder.Services.AddDbContext<PayLinkDbContext>((services, options) =>
    options.UseNpgsql(services.GetRequiredService<NpgsqlDataSource>()));
builder.Services.AddSingleton<IPasswordHasher, PasswordHasher>();
builder.Services.AddSingleton<IRefreshTokenGenerator, RefreshTokenGenerator>();
builder.Services.AddSingleton<IAccessTokenIssuer, JwtAccessTokenIssuer>();
builder.Services.AddScoped<IAccountRegistrationStore, PostgresAccountRegistrationStore>();
builder.Services.AddScoped<ICustomerRegistrationService, CustomerRegistrationService>();
builder.Services.AddScoped<IAuthSessionStore, PostgresAuthSessionStore>();
builder.Services.AddScoped<IAuthSessionService, AuthSessionService>();
builder.Services.AddScoped<IKycUpgradeStore, PostgresKycUpgradeStore>();
builder.Services.AddScoped<IKycUpgradeService, KycUpgradeService>();
builder.Services.AddScoped<IWalletReadStore, PostgresWalletReadStore>();
builder.Services.AddScoped<IPaymentReadStore, PostgresPaymentReadStore>();
builder.Services.AddScoped<IAuditReadStore, PostgresAuditReadStore>();
builder.Services.AddScoped<IResourceReadService, ResourceReadService>();
builder.Services.AddScoped<IBillerCatalog, PostgresBillerCatalog>();
builder.Services.AddScoped<IBillerCallbackInbox, PostgresBillerCallbackInbox>();
foreach (var (adapter, port) in new[] { ("ElectroCo", 5001), ("AquaCo", 5002), ("TopUpNet", 5003) })
{
    builder.Services.AddHttpClient(adapter, client =>
    {
        client.BaseAddress = new Uri(builder.Configuration[$"Billers:{adapter}:BaseUrl"] ?? $"http://localhost:{port}/");
        client.Timeout = TimeSpan.FromSeconds(builder.Configuration.GetValue("Billers:LiveTimeoutSeconds", 10));
    });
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
        Username = "paylink_api",
        Password = builder.Configuration["Database:Password"]
            ?? throw new InvalidOperationException("Database:Password is required."),
        Timeout = 3,
        CommandTimeout = 3
    };
    return NpgsqlDataSource.Create(connection.ConnectionString);
});
builder.Services.AddHealthChecks().AddCheck<PostgresReadiness>("postgres");

var app = builder.Build();
app.UseAuthentication();
app.UseAuthorization();
app.MapControllers();
app.MapOpenApi();
app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false });
app.MapHealthChecks("/health/ready");
app.MapHealthChecks("/health");
app.Run();
