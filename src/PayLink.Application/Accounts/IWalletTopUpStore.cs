using PayLink.Domain.Accounts;

namespace PayLink.Application.Accounts;

public interface IWalletTopUpStore
{
    Task<TopUpIdempotencyRecord?> FindIdempotencyAsync(
        Guid actorId,
        string operation,
        string key,
        CancellationToken cancellationToken);

    Task<TopUpInitiatorState?> GetInitiatorStateAsync(
        Guid userId,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken);

    Task<TopUpCommitOutcome> ExecuteCardTopUpCommitAsync(
        CardTopUpCommitRequest request,
        CancellationToken cancellationToken);

    Task<TopUpCommitOutcome> ExecuteAgentCashInCommitAsync(
        AgentCashInCommitRequest request,
        CancellationToken cancellationToken);

    Task<TopUpRecordView?> GetTopUpByReferenceAsync(
        string reference,
        CancellationToken cancellationToken);
}

public sealed record TopUpIdempotencyRecord(
    string IntentHash,
    int ResponseStatus,
    string ResponseBody,
    string? TopUpReference);

public sealed record TopUpInitiatorState(
    Guid UserId,
    Guid WalletId,
    AccountStatus AccountStatus,
    bool HasActiveRestriction);

public sealed record CardTopUpCommitRequest(
    Guid TopUpId,
    string Reference,
    Guid ActorUserId,
    Guid TargetWalletId,
    decimal Amount,
    string Currency,
    TopUpStatus Status,
    string? GatewayReference,
    string? FailureReason,
    BalancedJournal? Journal,
    string IdempotencyKey,
    string IntentHash,
    string? CorrelationId,
    DateTimeOffset OccurredAtUtc,
    Func<decimal, string> BuildResponseJson,
    int ResponseStatus);

public sealed record AgentCashInCommitRequest(
    Guid TopUpId,
    string Reference,
    Guid AgentUserId,
    PhoneNumber CustomerPhone,
    decimal Amount,
    string Currency,
    string IdempotencyKey,
    string IntentHash,
    string? CorrelationId,
    DateTimeOffset OccurredAtUtc,
    Func<Guid, Guid, Guid, string> BuildResponseJson);

public enum TopUpCommitStatus
{
    Committed,
    Replayed,
    IdempotencyConflict,
    DuplicateGatewayConfirmation,
    InitiatorBlocked,
    WalletNotFound,
    CustomerNotFound,
    InsufficientFloat,
    SameWalletNotAllowed
}

public sealed record TopUpCommitOutcome(
    TopUpCommitStatus Status,
    int ResponseStatus = 0,
    string? ResponseBody = null,
    string? TopUpReference = null);

public sealed record TopUpRecordView(
    Guid Id,
    string Reference,
    Guid OwnerId,
    Guid TargetWalletId,
    Guid? SourceFloatId,
    string Method,
    decimal Amount,
    string Currency,
    string Status,
    string? GatewayReference,
    Guid? JournalId,
    DateTimeOffset CreatedAt);
