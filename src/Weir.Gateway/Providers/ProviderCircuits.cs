using System.Collections.Concurrent;
using Polly.CircuitBreaker;

namespace Weir.Gateway.Providers;

/// <summary>Shows the state of each provider's circuit, without making a call through it.</summary>
public sealed class ProviderCircuits
{
    private readonly ConcurrentDictionary<string, CircuitBreakerStateProvider> _states = new(StringComparer.Ordinal);

    /// <summary>For the provider's circuit breaker to report to.</summary>
    internal CircuitBreakerStateProvider StateOf(string provider) => _states.GetOrAdd(provider, static _ => new());

    public bool IsClosed(string provider) => StateOf(provider).CircuitState == CircuitState.Closed;
}
