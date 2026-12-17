using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using PayLink.Application.Payments;
using PayLink.Domain.Fees;
using PayLink.Domain.Payments;
using PayLink.Infrastructure.Persistence;

namespace PayLink.Infrastructure.Payments;

public sealed class PostgresPricingRules(PayLinkDbContext db, TimeProvider clock) : IPricingRuleReader, IRuleConfigurationStore
{
    private sealed record Row(string RuleKey, int Version, string Settings, DateTimeOffset ChangedAt, Guid? ActorId, string Reason);
    private sealed record Commission(decimal Rate);
    private sealed record Schedule(Promotion[] Windows);
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        AllowDuplicateProperties = false
    };

    public async Task<IReadOnlyList<RuleConfiguration>> ListAsync(bool history, CancellationToken ct)
    {
        const string columns = """
            rule_key AS "RuleKey", version AS "Version", settings::text AS "Settings",
            changed_at AS "ChangedAt", actor_id AS "ActorId", reason AS "Reason"
            FROM pricing_rules ORDER BY rule_key,version DESC
            """;
        var rows = await db.Database.SqlQueryRaw<Row>(history ? "SELECT " + columns :
            "SELECT DISTINCT ON (rule_key) " + columns).ToListAsync(ct);
        return rows.Select(r => new RuleConfiguration(r.RuleKey, r.Version, JsonSerializer.Deserialize<JsonElement>(r.Settings),
            r.ChangedAt, r.ActorId, r.Reason)).ToList();
    }

    private static T Read<T>(JsonElement value) => value.Deserialize<T>(Options) ?? throw new JsonException();

    private static IFeeStrategy Strategy(string key, JsonElement value) => key switch
    {
        "fees.electricity" or "fees.water" => Read<FixedFeeStrategy>(value),
        "fees.mobile" => Read<PercentageFeeStrategy>(value),
        "fees.internet" => Read<TieredFeeStrategy>(value),
        _ => throw new InvalidInquiryInputException("No fee policy for this service.")
    };

    public async Task<FeeQuoteCalculation> CalculateAsync(string billerCode, string serviceCode, decimal principal,
        PaymentChannel channel, DateTimeOffset atUtc, CancellationToken cancellationToken = default)
    {
        // A single statement sees one consistent set of active versions.
        var rules = (await ListAsync(false, cancellationToken)).ToDictionary(r => r.RuleKey);
        var service = serviceCode.Trim().ToLowerInvariant();
        if (!rules.TryGetValue($"fees.{service}", out var fee))
            throw new InvalidInquiryInputException("No fee policy for this service.");
        var commission = rules["commission"];
        var promos = rules["promotions"];
        var limits = rules["limits"];
        var price = FeePolicy.Calculate(Strategy(fee.RuleKey, fee.Value), principal, Read<Commission>(commission.Value).Rate,
            channel, billerCode, atUtc, Read<Schedule>(promos.Value).Windows);
        return new(price.Fee, price.Commission, $"{service}:f{fee.Version}:c{commission.Version}:p{promos.Version}",
            $"limits:{limits.Version}", price.PromotionEndsAtUtc, Read<TransactionLimits>(limits.Value));
    }

    private async Task ValidateAsync(string key, JsonElement value, CancellationToken ct)
    {
        if (value.ValueKind != JsonValueKind.Object) throw new JsonException();
        if (key == "promotions")
        {
            var windows = Read<Schedule>(value).Windows;
            if (windows is null || windows.Any(w => w is null)) throw new JsonException();
            foreach (var window in value.GetProperty("windows").EnumerateArray())
            {
                foreach (var field in new[] { "startUtc", "endUtc" })
                {
                    var instant = window.GetProperty(field).GetString()!;
                    if (!instant.EndsWith('Z') && !instant.EndsWith("+00:00", StringComparison.Ordinal))
                        throw new ArgumentException("Explicit UTC timestamps are required.");
                }
            }
            FeePolicy.ValidateSchedule(windows);
            var codes = windows.Select(w => w.BillerCode.ToLowerInvariant()).Distinct().ToArray();
            if (codes.Length != await db.Billers.CountAsync(b => codes.Contains(b.Code), ct))
                throw new ArgumentException("Unknown promotion biller.");
            return;
        }

        switch (key)
        {
            case "limits":
                Read<TransactionLimits>(value).Validate();
                break;
            case "commission":
                FeePolicy.ValidateRate(Read<Commission>(value).Rate);
                break;
            default:
                Strategy(key, value).Validate();
                break;
        }
    }

    public async Task<RuleConfiguration> UpdateAsync(string key, int expectedVersion, JsonElement value,
        string reason, Guid actor, string correlation, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var previous = (await ListAsync(false, ct)).SingleOrDefault(r => r.RuleKey == key) ?? throw new UnknownRuleException();
        if (previous.Version != expectedVersion) throw new StaleRuleException();
        await ValidateAsync(key, value, ct);
        var version = expectedVersion + 1;
        var now = clock.GetUtcNow();
        // Concurrent writers compete for the same next version under the composite primary key.
        var inserted = await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO pricing_rules(rule_key, version, settings, changed_at, actor_id, reason)
            VALUES ({key}, {version}, CAST({value.GetRawText()} AS jsonb), {now}, {actor}, {reason})
            ON CONFLICT (rule_key, version) DO NOTHING
            """, ct);
        if (inserted != 1) throw new StaleRuleException();
        var knownActor = await db.Users.AnyAsync(u => u.Id == actor, ct);
        db.AuditLogs.Add(new AuditLogRow
        {
            Id = Guid.NewGuid(),
            ActorUserId = knownActor ? actor : null,
            ActorJob = knownActor ? null : $"admin:{actor:N}",
            EntityType = "PricingRule",
            EntityRef = key,
            Action = "pricing_rule_updated",
            AtUtc = now,
            Reason = reason,
            CorrelationId = correlation,
            MaskedBefore = JsonSerializer.Serialize(new { version = expectedVersion }),
            MaskedAfter = JsonSerializer.Serialize(new { version })
        });
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return new(key, version, value, now, actor, reason);
    }
}
