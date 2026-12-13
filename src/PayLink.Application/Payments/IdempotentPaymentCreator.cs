namespace PayLink.Application.Payments;

/// <summary>Identifies an idempotent command within the actor and operation scope.</summary>
public sealed record IdempotencyScope(string ActorId, string Operation, string Key);

/// <summary>
/// Provides an atomic claim/create operation. Durable implementations scope uniqueness to
/// (actor, operation, key), compare the canonical intent fingerprint, and persist the complete
/// response in the same transaction as payment creation and its financial/outbox effects.
/// A rolled-back creation must leave no successful replay record.
/// The creation callback only writes local payment/hold/dispatch records; provider I/O runs after commit.
/// </summary>
public interface IPaymentIdempotencyStore
{
    Task<PaymentCreationResponse> GetOrCreateAsync(
        IdempotencyScope scope,
        string intentFingerprint,
        Func<Task<PaymentCreationResponse>> create,
        CancellationToken cancellationToken = default);
}

public sealed class IdempotencyConflictException : Exception
{
    public IdempotencyConflictException()
        : base("The idempotency key was already used for a different payment intent.")
    {
    }
}

/// <summary>Claims the scoped key before running payment creation and replays its original response.</summary>
public sealed class IdempotentPaymentCreator(IPaymentIdempotencyStore store)
{
    public Task<PaymentCreationResponse> CreateAsync(
        string actorId,
        string operation,
        string key,
        string intentFingerprint,
        Func<Task<PaymentCreationResponse>> create,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actorId);
        ArgumentException.ThrowIfNullOrWhiteSpace(operation);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(intentFingerprint);
        ArgumentNullException.ThrowIfNull(create);

        return store.GetOrCreateAsync(
            new IdempotencyScope(actorId, operation, key),
            intentFingerprint,
            create,
            cancellationToken);
    }
}
