namespace PayLink.Application.Payments;

public sealed record AccountRestrictionView(
    Guid Id,
    Guid UserId,
    string Kind,
    string Reason,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset? ExpiresAtUtc);

public interface IAccountRestrictionStore
{
    Task<IReadOnlyList<AccountRestrictionView>> ListActiveAsync(Guid userId, CancellationToken cancellationToken = default);
    Task<AccountRestrictionView?> BlockAsync(
        Guid userId,
        Guid supportActorId,
        string reason,
        DateTimeOffset? expiresAtUtc,
        string correlationId,
        CancellationToken cancellationToken = default);
    Task<int?> UnblockManualAsync(
        Guid userId,
        Guid supportActorId,
        string reason,
        string correlationId,
        CancellationToken cancellationToken = default);
}
