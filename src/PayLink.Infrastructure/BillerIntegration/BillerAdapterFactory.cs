using PayLink.Application.BillerIntegration;

namespace PayLink.Infrastructure.BillerIntegration;

public sealed class BillerAdapterFactory : IBillerAdapterFactory
{
    private readonly Dictionary<string, Func<IBillerAdapter>> adapters;

    public BillerAdapterFactory(IEnumerable<KeyValuePair<string, Func<IBillerAdapter>>> registrations)
    {
        adapters = new(registrations, StringComparer.OrdinalIgnoreCase);
    }

    public bool IsRegistered(string adapter) => adapters.ContainsKey(adapter);

    public IBillerAdapter Create(string adapter) =>
        adapters.TryGetValue(adapter, out var factory)
            ? factory()
            : throw new KeyNotFoundException($"Unknown biller adapter: {adapter}.");
}
