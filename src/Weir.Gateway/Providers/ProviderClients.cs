using System.Net;
using System.Net.Http.Headers;
using Microsoft.Extensions.Options;
using Polly;
using Polly.CircuitBreaker;
using Weir.Gateway.Routing;

namespace Weir.Gateway.Providers;

public static class ProviderClients
{
    /// <summary>The named <see cref="HttpClient"/> of a provider.</summary>
    public static string ClientName(string provider) => $"provider-{provider.ToLowerInvariant()}";

    /// <summary>
    /// The client for a provider's streaming calls. A handler that decompresses always asks for compression, whatever the
    /// request says, and compression can hold events back (ADR-0007); so streams need a handler of their own. A colon
    /// can't be in a provider's name (it separates configuration keys), so no other provider's client has this name.
    /// </summary>
    public static string StreamClientName(string provider) => $"{ClientName(provider)}:stream";

    /// <summary>The key of a provider's resilience pipeline (its circuit breaker).</summary>
    public static string PipelineKey(string provider) => $"provider-{provider.ToLowerInvariant()}";

    /// <summary>
    /// Two named clients per configured provider, one of them for streams (SPEC §5.5): no <c>HttpClient.Timeout</c> (per-attempt timeouts and
    /// the circuit breaker come with the resilience pipeline), redirects not followed, responses decompressed so
    /// <c>usage</c> can be read and capped at <see cref="GatewayOptions.MaxResponseBodyBytes"/> (streams: never compressed), no
    /// cookies. Default headers are the allow-list's fixed part; nothing from the client is copied.
    /// </summary>
    public static TBuilder AddProviderClients<TBuilder>(this TBuilder builder)
        where TBuilder : IHostApplicationBuilder
    {
        var userAgent = new ProductInfoHeaderValue("Weir", typeof(ProviderClients).Assembly.GetName().Version?.ToString(3));
        // Names come from configuration at startup; everything else is read from the validated options.
        var providers = builder.Configuration.GetSection($"{GatewayOptions.SectionName}:Providers").GetChildren();
        foreach (var provider in providers)
        {
            var name = provider.Key;
            AddClient(ClientName(name), name, "application/json", DecompressionMethods.All);
            AddClient(StreamClientName(name), name, "text/event-stream", DecompressionMethods.None, handler =>
            {
                // A stream that is given up half-read would be read on for up to 2 s or 1 MiB to save its connection,
                // and the provider would go on producing (ADR-0007, point 11). These limits are enough for the few bytes
                // that follow [DONE].
                handler.MaxResponseDrainSize = 1024;
                handler.ResponseDrainTimeout = TimeSpan.FromMilliseconds(250);
            });

            // The breaker wraps the whole attempt, timeout included, and counts what SPEC §5.5's table marks
            // (ProviderForwarder.IsBreakerFailure). Never a retry: falling back to the next target is the only one.
            builder.Services.AddResiliencePipeline<string, AttemptResult>(PipelineKey(name), (pipeline, context) =>
            {
                var breaker = context.ServiceProvider.GetRequiredService<IOptions<GatewayOptions>>().Value.CircuitBreaker;
                pipeline.TimeProvider = context.ServiceProvider.GetRequiredService<TimeProvider>();
                pipeline.AddCircuitBreaker(new CircuitBreakerStrategyOptions<AttemptResult>
                {
                    FailureRatio = breaker.FailureRatio,
                    SamplingDuration = TimeSpan.FromSeconds(breaker.SamplingSeconds),
                    MinimumThroughput = breaker.MinimumThroughput,
                    BreakDuration = TimeSpan.FromSeconds(breaker.BreakSeconds),
                    StateProvider = context.ServiceProvider.GetRequiredService<ProviderCircuits>().StateOf(name),
                    // A bug in Weir (an exception) is not the provider's failure.
                    ShouldHandle = args => ValueTask.FromResult(
                        args.Outcome.Result is { } result && ProviderForwarder.IsBreakerFailure(result)),
                });
            });
        }

        builder.Services.AddSingleton<ProviderCircuits>();
        builder.Services.AddSingleton<ProviderForwarder>();
        builder.Services.AddHostedService<ProviderHandlerReport>();
        return builder;

        void AddClient(
            string clientName, string provider, string accept, DecompressionMethods decompression,
            Action<SocketsHttpHandler>? configure = null) =>
            builder.Services.AddHttpClient(clientName)
                .ConfigureHttpClient((services, client) =>
                {
                    // From the validated options, so the client and the validator can't disagree.
                    var options = services.GetRequiredService<IOptions<GatewayOptions>>().Value;
                    client.BaseAddress = ProviderOptions.NormalizeBaseUrl(options.Providers[provider].BaseUrl);
                    client.Timeout = Timeout.InfiniteTimeSpan;
                    client.MaxResponseContentBufferSize = options.MaxResponseBodyBytes;
                    client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue(accept));
                    client.DefaultRequestHeaders.UserAgent.Add(userAgent);
                })
                .ConfigurePrimaryHttpMessageHandler(services =>
                {
                    var handler = new SocketsHttpHandler
                    {
                        // A stuck connect fails fast and falls back instead of using up the attempt (SPEC §5.5).
                        ConnectTimeout = services.GetRequiredService<IOptions<GatewayOptions>>().Value.Timeouts.Connect,
                        AllowAutoRedirect = false,
                        AutomaticDecompression = decompression,
                        // One handler serves every tenant: a provider's Set-Cookie must not be replayed for others.
                        UseCookies = false,
                    };
                    configure?.Invoke(handler);
                    return handler;
                })
                // They log a failed call's exception whole, and .NET quotes a malformed status line or header in its message:
                // the provider's text (SPEC §5.1). Weir's own log line and the HttpClient trace say what happened.
                .RemoveAllLoggers();
    }
}
