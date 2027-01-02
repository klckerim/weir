using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Weir.Tests.Infrastructure;

/// <summary>
/// A provider on a loopback port, for what only the gateway's real <see cref="SocketsHttpHandler"/> shows: the headers
/// it adds itself, and what its tokens still cancel once the response has started.
/// </summary>
public sealed class LoopbackProvider : IAsyncDisposable
{
    private readonly WebApplication _app;

    private LoopbackProvider(WebApplication app) => _app = app;

    /// <summary>For <c>Weir:Providers:primary:BaseUrl</c>.</summary>
    public string BaseUrl => $"{_app.Urls.Single()}/v1";

    public static async Task<LoopbackProvider> StartAsync(RequestDelegate answer)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        app.MapPost("/v1/chat/completions", answer);
        await app.StartAsync(TestContext.Current.CancellationToken);
        return new LoopbackProvider(app);
    }

    public ValueTask DisposeAsync() => _app.DisposeAsync();
}
