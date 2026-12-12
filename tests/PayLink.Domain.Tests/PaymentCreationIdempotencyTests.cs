using PayLink.Application.Payments;
using Xunit;

namespace PayLink.Domain.Tests;

public sealed class PaymentCreationIdempotencyTests
{
    [Fact]
    public async Task ReplayingSameRequestReturnsOriginalResponseWithoutCreatingPaymentAgain()
    {
        var store = new InMemoryIdempotencyStore();
        var coordinator = new IdempotentPaymentCreator(store);
        var createCalls = 0;
        var originalResponse = new PaymentCreationResponse(202, "pay-123", "/api/payments/pay-123");

        var first = await coordinator.CreateAsync("customer-1", "create-payment", "key-1", "intent-hash", () =>
        {
            createCalls++;
            return Task.FromResult(originalResponse);
        });
        var replay = await coordinator.CreateAsync("customer-1", "create-payment", "key-1", "intent-hash", () =>
        {
            createCalls++;
            return Task.FromResult(new PaymentCreationResponse(202, "pay-456", "/api/payments/pay-456"));
        });

        Assert.Equal(originalResponse, first);
        Assert.Equal(originalResponse, replay);
        Assert.Equal(1, createCalls);
    }

    [Fact]
    public async Task ReusingKeyWithDifferentIntentConflictsWithoutCreatingAgain()
    {
        var store = new InMemoryIdempotencyStore();
        var coordinator = new IdempotentPaymentCreator(store);
        var createCalls = 0;

        await coordinator.CreateAsync("customer-1", "create-payment", "key-1", "first-intent", () =>
        {
            createCalls++;
            return Task.FromResult(new PaymentCreationResponse(202, "pay-123", "/api/payments/pay-123"));
        });

        await Assert.ThrowsAsync<IdempotencyConflictException>(() => coordinator.CreateAsync(
            "customer-1", "create-payment", "key-1", "changed-intent", () =>
            {
                createCalls++;
                return Task.FromResult(new PaymentCreationResponse(202, "pay-456", "/api/payments/pay-456"));
            }));

        Assert.Equal(1, createCalls);
    }

    [Fact]
    public async Task SimultaneousRequestsWithSameKeyCreatePaymentOnce()
    {
        var store = new InMemoryIdempotencyStore();
        var coordinator = new IdempotentPaymentCreator(store);
        var createCalls = 0;
        var originalResponse = new PaymentCreationResponse(202, "pay-123", "/api/payments/pay-123");

        async Task<PaymentCreationResponse> Create()
        {
            return await coordinator.CreateAsync("customer-1", "create-payment", "key-1", "intent-hash", async () =>
            {
                Interlocked.Increment(ref createCalls);
                await Task.Delay(20);
                return originalResponse;
            });
        }

        var responses = await Task.WhenAll(Create(), Create());

        Assert.All(responses, response => Assert.Equal(originalResponse, response));
        Assert.Equal(1, createCalls);
    }

    [Fact]
    public async Task SameKeyIsIndependentAcrossActorsAndOperations()
    {
        var store = new InMemoryIdempotencyStore();
        var coordinator = new IdempotentPaymentCreator(store);
        var calls = 0;

        foreach (var (actor, operation) in new[] { ("customer-1", "create-payment"), ("customer-2", "create-payment"), ("customer-1", "create-refund") })
        {
            await coordinator.CreateAsync(actor, operation, "shared-key", "intent", () =>
            {
                calls++;
                return Task.FromResult(new PaymentCreationResponse(202, $"pay-{calls}", $"/api/payments/pay-{calls}"));
            });
        }

        Assert.Equal(3, calls);
    }

    private sealed class InMemoryIdempotencyStore : IPaymentIdempotencyStore
    {
        private readonly Dictionary<IdempotencyScope, (string Intent, PaymentCreationResponse Response)> _records = [];
        private readonly SemaphoreSlim _gate = new(1, 1);

        public async Task<PaymentCreationResponse> GetOrCreateAsync(
            IdempotencyScope scope,
            string intentFingerprint,
            Func<Task<PaymentCreationResponse>> create,
            CancellationToken cancellationToken = default)
        {
            await _gate.WaitAsync(cancellationToken);
            try
            {
                if (_records.TryGetValue(scope, out var existing))
                {
                    if (existing.Intent != intentFingerprint)
                        throw new IdempotencyConflictException();
                    return existing.Response;
                }

                var response = await create();
                _records.Add(scope, (intentFingerprint, response));
                return response;
            }
            finally
            {
                _gate.Release();
            }
        }
    }
}
