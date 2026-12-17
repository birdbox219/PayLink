using System.Text.Json;

namespace PayLink.Application.Payments;

public sealed record RuleConfiguration(string RuleKey, int Version, JsonElement Value, DateTimeOffset ChangedAt,
    Guid? ActorId, string Reason);

public sealed class StaleRuleException : Exception;
public sealed class UnknownRuleException : Exception;

public interface IRuleConfigurationStore
{
    Task<IReadOnlyList<RuleConfiguration>> ListAsync(bool history, CancellationToken ct);
    Task<RuleConfiguration> UpdateAsync(string key, int expectedVersion, JsonElement value, string reason,
        Guid actor, string correlation, CancellationToken ct);
}
