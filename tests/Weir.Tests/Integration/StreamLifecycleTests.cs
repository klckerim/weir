using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Time.Testing;
using Weir.Gateway.Usage;
using Weir.Tests.Infrastructure;

namespace Weir.Tests.Integration;

/// <summary>
/// A stream before its first event, where nothing has reached the client yet, and its time in flight (ADR-0007, points 1
/// and 12).
/// </summary>
public sealed class StreamLifecycleTests(PostgresFixture postgres)
{
    private const string TooLargeBody = """
        {"error":{"message":"Request too large","type":"tokens","code":"rate_limit_exceeded"}}
        """;

    /// <summary>An alias with one target.</summary>
    private const string WriterRequest = """{"model":"writer","messages":[{"role":"user","content":"hi"}],"stream":true}""";

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Stream_falls_back_on_primary_429()
    {
        var primary = new FakeProvider().RespondWith(HttpStatusCode.TooManyRequests, """{"error":{"message":"slow down"}}""");
        var secondary = new FakeProvider().StreamWith(StreamSamples.Gemini);
        await using var gateway = await BudgetGateway.StartAsync(postgres, primary, secondary: secondary);

        using var response = await gateway.PostAsync(StreamSamples.Request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(ScriptedStream.Events(StreamSamples.Gemini), await response.Content.ReadAsStringAsync(CancellationToken));
        Assert.Equal("secondary", Assert.Single(response.Headers.GetValues("x-weir-provider")));
        Assert.Equal("2", Assert.Single(response.Headers.GetValues("x-weir-attempts")));
        Assert.Contains("\"include_usage\":true", Assert.Single(secondary.Requests).Body, StringComparison.Ordinal);
        Assert.Equal((StreamSamples.GeminiTotal, 0), await gateway.UsageAsync()); // the 429 was released
        var row = Assert.Single(await gateway.LogRowsAsync());
        Assert.Equal("secondary", row.Provider);
        Assert.Equal(2, row.Attempts);
        Assert.True(row.FallbackUsed);
        Assert.False(row.UsageEstimated);
    }

    [Fact]
    public async Task Stream_falls_back_on_primary_413()
    {
        // The budget fits exactly one reservation, so it must carry over.
        var primary = new FakeProvider().RespondWith(HttpStatusCode.RequestEntityTooLarge, TooLargeBody);
        var secondary = new FakeProvider().StreamWith(StreamSamples.Gemini);
        await using var gateway = await BudgetGateway.StartAsync(postgres, primary, secondary: secondary);
        var used = BudgetGateway.Limit - gateway.Estimate(StreamSamples.Request);
        await gateway.SeedUsageAsync(used);

        using var response = await gateway.PostAsync(StreamSamples.Request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(ScriptedStream.Events(StreamSamples.Gemini), await response.Content.ReadAsStringAsync(CancellationToken));
        Assert.Equal("secondary", Assert.Single(response.Headers.GetValues("x-weir-provider")));
        Assert.Single(primary.Requests);
        Assert.Equal((used + StreamSamples.GeminiTotal, 0), await gateway.UsageAsync());
        var row = Assert.Single(await gateway.LogRowsAsync());
        Assert.Equal(2, row.Attempts);
        Assert.True(row.FallbackUsed);
        Assert.False(row.UsageEstimated);
    }

    [Fact]
    public async Task Stream_refused_with_413_by_every_target_returns_a_json_413()
    {
        var primary = new FakeProvider().RespondWith(HttpStatusCode.RequestEntityTooLarge, "{}");
        var secondary = new FakeProvider().RespondWith(HttpStatusCode.RequestEntityTooLarge, TooLargeBody);
        await using var gateway = await BudgetGateway.StartAsync(postgres, primary, secondary: secondary);

        using var response = await gateway.PostAsync(StreamSamples.Request);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(TooLargeBody, await response.Content.ReadAsStringAsync(CancellationToken));
        Assert.Single(secondary.Requests);
        Assert.Equal((0, 0), await gateway.UsageAsync());
        var row = Assert.Single(await gateway.LogRowsAsync());
        Assert.Equal("upstream_client_error", row.ErrorCode);
        Assert.Equal(2, row.Attempts);
    }

    [Fact]
    public async Task Stream_rejected_by_the_provider_returns_a_json_error()
    {
        const string Error = """{"error":{"message":"bad temperature","type":"invalid_request_error","code":"bad_value"}}""";
        var secondary = new FakeProvider().StreamWith(StreamSamples.Groq);
        await using var gateway = await BudgetGateway.StartAsync(
            postgres, new FakeProvider().RespondWith(HttpStatusCode.BadRequest, Error), secondary: secondary);

        using var response = await gateway.PostAsync(StreamSamples.Request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(Error, await response.Content.ReadAsStringAsync(CancellationToken));
        Assert.Empty(secondary.Requests);
        Assert.Equal((0, 0), await gateway.UsageAsync());
    }

    [Fact]
    public async Task Stream_over_budget_returns_json_429_without_an_upstream_call()
    {
        var primary = new FakeProvider().StreamWith(StreamSamples.Groq);
        await using var gateway = await BudgetGateway.StartAsync(postgres, primary);
        await gateway.SeedUsageAsync(used: BudgetGateway.Limit - 1);

        using var response = await gateway.PostAsync(StreamSamples.Request);

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.TooManyRequests, "rate_limit_error", "budget_exceeded");
        Assert.NotNull(response.Headers.RetryAfter);
        Assert.Empty(primary.Requests);
        Assert.Equal((BudgetGateway.Limit - 1, 0), await gateway.UsageAsync());
    }

    [Fact]
    public async Task Stream_longer_than_the_attempt_and_overall_timeouts_is_not_cut()
    {
        // The real handler: whether the tokens of the call still reach into its body is HttpClient's doing.
        var more = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var provider = await LoopbackProvider.StartAsync(async context =>
        {
            context.Response.ContentType = "text/event-stream";
            await context.Response.WriteAsync(ScriptedStream.Events(StreamSamples.Content("one")), context.RequestAborted);
            await context.Response.Body.FlushAsync(context.RequestAborted);
            await more.Task.WaitAsync(context.RequestAborted);
            await context.Response.WriteAsync(
                ScriptedStream.Events(StreamSamples.GroqFinish, StreamSamples.Done), context.RequestAborted);
        });
        var clock = new FakeTimeProvider(BudgetGateway.Now);
        var settings = BudgetGateway.Settings();
        settings["Weir:Providers:primary:BaseUrl"] = provider.BaseUrl;
        settings["Weir:Timeouts:AttemptSeconds"] = "30";
        settings["Weir:Timeouts:OverallSeconds"] = "60";
        settings["Weir:Timeouts:StreamIdleSeconds"] = "300"; // the stream's own limits must not be what decides here
        await using var gateway = await BudgetGateway.StartAsync(postgres, primary: null, settings: settings, clock: clock);
        using var response = await gateway.PostStreamAsync();
        await using var events = await EventReader.OpenAsync(response);
        Assert.Equal(StreamSamples.Content("one"), await events.NextAsync());

        clock.Advance(TimeSpan.FromSeconds(31)); // the attempt timeout
        clock.Advance(TimeSpan.FromSeconds(60)); // and the overall deadline
        more.SetResult();

        Assert.Equal([StreamSamples.GroqFinish, StreamSamples.Done], await events.RestAsync());
        Assert.Equal((StreamSamples.GroqTotal, 0), await gateway.UsageAsync());
        Assert.Equal(91_000, Assert.Single(await gateway.LogRowsAsync()).LatencyMs); // the whole stream
    }

    [Fact]
    public async Task First_event_error_settles_the_first_reservation_and_falls_back_with_a_new_one()
    {
        // A 200 doesn't say that nothing was billed, so both attempts are paid for (ADR-0007, point 12).
        var primary = new FakeProvider().StreamWith(StreamSamples.Error, StreamSamples.Done);
        var secondary = new FakeProvider().StreamWith(StreamSamples.Gemini);
        await using var gateway = await BudgetGateway.StartAsync(postgres, primary, secondary: secondary);
        using var fallbacks = new MetricRecorder(gateway.Services, WeirMetrics.MeterName, "weir.fallbacks");
        var estimate = gateway.EstimateParts(StreamSamples.Request);

        using var response = await gateway.PostAsync(StreamSamples.Request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(ScriptedStream.Events(StreamSamples.Gemini), await response.Content.ReadAsStringAsync(CancellationToken));
        Assert.Equal("secondary", Assert.Single(response.Headers.GetValues("x-weir-provider")));
        Assert.Equal("2", Assert.Single(response.Headers.GetValues("x-weir-attempts")));
        Assert.Equal((estimate.Total + StreamSamples.GeminiTotal, 0), await gateway.UsageAsync());
        var row = Assert.Single(await gateway.LogRowsAsync());
        Assert.Equal(200, row.StatusCode);
        Assert.Null(row.ErrorCode);
        Assert.Equal(2, row.Attempts);
        Assert.True(row.FallbackUsed);
        Assert.True(row.UsageEstimated);
        Assert.Equal(estimate.PromptTokens + 38, row.PromptTokens);
        Assert.Equal(estimate.Total + StreamSamples.GeminiTotal, row.PromptTokens + row.CompletionTokens);
        Assert.Equal("stream_error", Assert.Single(fallbacks.Measurements).Tag("weir.fallback.reason"));
    }

    [Fact]
    public async Task First_event_error_returns_429_when_the_second_reservation_does_not_fit()
    {
        var primary = new FakeProvider().StreamWith(StreamSamples.Error);
        var secondary = new FakeProvider().StreamWith(StreamSamples.Gemini);
        await using var gateway = await BudgetGateway.StartAsync(postgres, primary, secondary: secondary);
        var estimate = gateway.Estimate(StreamSamples.Request);
        var used = BudgetGateway.Limit - (2 * estimate) + 1; // room for one reservation, one token short of two
        await gateway.SeedUsageAsync(used);

        using var response = await gateway.PostAsync(StreamSamples.Request);

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.TooManyRequests, "rate_limit_error", "budget_exceeded");
        Assert.Empty(secondary.Requests);
        Assert.Equal((used + estimate, 0), await gateway.UsageAsync());
        var row = Assert.Single(await gateway.LogRowsAsync());
        Assert.Equal("budget_exceeded", row.ErrorCode);
        Assert.Equal(1, row.Attempts);
        Assert.Equal(estimate, row.PromptTokens + row.CompletionTokens);
    }

    [Fact]
    public async Task First_event_error_on_the_last_target_returns_502_upstream_unavailable()
    {
        await using var gateway = await BudgetGateway.StartAsync(postgres, new FakeProvider().StreamWith(StreamSamples.Error));
        var estimate = gateway.Estimate(WriterRequest);

        using var response = await gateway.PostAsync(WriterRequest);

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.BadGateway, "api_error", "upstream_unavailable");
        Assert.DoesNotContain("org_secret", await response.Content.ReadAsStringAsync(CancellationToken), StringComparison.Ordinal);
        Assert.Equal((estimate, 0), await gateway.UsageAsync());
        Assert.Equal("upstream_unavailable", Assert.Single(await gateway.LogRowsAsync()).ErrorCode);
    }

    [Theory]
    [InlineData("end", "stream_error")]
    [InlineData("done", "stream_error")]
    [InlineData("event: error", "stream_error")]
    [InlineData("reset", "connection_failed")]
    public async Task Stream_that_ends_or_breaks_before_its_first_event_falls_back(string failure, string reason)
    {
        var secondary = new FakeProvider().StreamWith(StreamSamples.Gemini);
        await using var gateway = await BudgetGateway.StartAsync(
            postgres, FailingBeforeTheFirstEvent(failure), secondary: secondary);
        using var fallbacks = new MetricRecorder(gateway.Services, WeirMetrics.MeterName, "weir.fallbacks");
        using var durations = new MetricRecorder(gateway.Services, WeirMetrics.MeterName, "weir.upstream.duration");
        var estimate = gateway.Estimate(StreamSamples.Request);

        using var response = await gateway.PostAsync(StreamSamples.Request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(ScriptedStream.Events(StreamSamples.Gemini), await response.Content.ReadAsStringAsync(CancellationToken));
        Assert.Equal((estimate + StreamSamples.GeminiTotal, 0), await gateway.UsageAsync());
        Assert.Equal(reason, Assert.Single(fallbacks.Measurements).Tag("weir.fallback.reason"));
        Assert.Equal([reason, null], durations.Measurements.Select(m => m.Tag("error.type")));
    }

    [Fact]
    public async Task Stream_that_sends_no_first_event_falls_back_after_the_attempt_timeout()
    {
        // The 200 is there, its first event never comes. Time moves only once the gateway waits for it.
        var stream = new ScriptedStream();
        var clock = new FakeTimeProvider(BudgetGateway.Now);
        var secondary = new FakeProvider().StreamWith(StreamSamples.Gemini);
        await using var gateway = await BudgetGateway.StartAsync(
            postgres, new FakeProvider().RespondWith(_ => stream.Response()), secondary: secondary, clock: clock);
        using var fallbacks = new MetricRecorder(gateway.Services, WeirMetrics.MeterName, "weir.fallbacks");
        var estimate = gateway.Estimate(StreamSamples.Request);

        var sending = gateway.PostAsync(StreamSamples.Request);
        await stream.WaitUntilTheGatewayWaitsAsync();
        clock.Advance(TimeSpan.FromSeconds(30));
        using var response = await sending;

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal((estimate + StreamSamples.GeminiTotal, 0), await gateway.UsageAsync());
        Assert.Equal("timeout", Assert.Single(fallbacks.Measurements).Tag("weir.fallback.reason"));
    }

    [Theory]
    [InlineData("end", true)]
    [InlineData("done", true)]
    [InlineData("error", true)]
    [InlineData("reset", true)]
    [InlineData("not json", false)]
    [InlineData("not an event stream", false)]
    [InlineData("too large", false)]
    public async Task Failure_before_the_first_event_counts_as_a_breaker_failure(string failure, bool counts)
    {
        var primary = FailingBeforeTheFirstEvent(failure);
        var settings = BudgetGateway.Settings();
        settings["Weir:CircuitBreaker:MinimumThroughput"] = "2";
        settings["Weir:MaxStreamEventBytes"] = "1000";
        await using var gateway = await BudgetGateway.StartAsync(postgres, primary, settings: settings);

        for (var i = 0; i < 2; i++)
        {
            using var failed = await gateway.PostAsync(WriterRequest);
            await OpenAiErrorAssert.HasErrorAsync(
                failed, HttpStatusCode.BadGateway, "api_error", counts ? "upstream_unavailable" : "upstream_invalid_response");
        }

        using var next = await gateway.PostAsync(WriterRequest);

        Assert.Equal(counts ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.BadGateway, next.StatusCode);
        Assert.Equal(counts ? 2 : 3, primary.Requests.Count);
    }

    [Fact]
    public async Task Stream_holds_its_concurrency_slot_until_it_ends()
    {
        var stream = new ScriptedStream();
        var primary = new FakeProvider().RespondWith(request =>
            request.Body.Contains("\"stream\":true", StringComparison.Ordinal) ? stream.Response() : FakeProvider.Json(HttpStatusCode.OK, "{}"));
        var settings = BudgetGateway.Settings();
        settings["Weir:ConcurrencyLimit:MaxRequests"] = "1";
        await using var gateway = await BudgetGateway.StartAsync(postgres, primary, settings: settings);
        await stream.SendAsync(StreamSamples.Content("Hello"));
        using var response = await gateway.PostStreamAsync();
        await using var events = await EventReader.OpenAsync(response);
        await events.NextAsync();

        using (var refused = await gateway.PostAsync())
        {
            await OpenAiErrorAssert.HasErrorAsync(refused, HttpStatusCode.ServiceUnavailable, "api_error", "server_overloaded");
        }

        await stream.SendAsync(StreamSamples.Done);
        await events.RestAsync();
        using var next = await gateway.WaitForNonOverloadedAsync();
        Assert.Equal(HttpStatusCode.OK, next.StatusCode);
    }

    private static FakeProvider FailingBeforeTheFirstEvent(string failure)
    {
        var provider = new FakeProvider();
        return failure switch
        {
            "end" => provider.RespondWith(HttpStatusCode.OK, ": only a comment\n\n", "text/event-stream"),
            "done" => provider.StreamWith(StreamSamples.Done),
            "error" => provider.StreamWith(StreamSamples.Error),
            "event: error" => provider.RespondWith(
                HttpStatusCode.OK, "event: error\ndata: {\"message\":\"org_secret\"}\n\n", "text/event-stream"),
            "reset" => provider.RespondWith(_ =>
            {
                var stream = new ScriptedStream();
                stream.End(new IOException("connection reset"));
                return stream.Response();
            }),
            "not json" => provider.StreamWith("oops"),
            "not an event stream" => provider.RespondWith(HttpStatusCode.OK, "{}"),
            "too large" => provider.StreamWith(StreamSamples.Content(new string('x', 2_000))),
            _ => throw new ArgumentOutOfRangeException(nameof(failure), failure, "Unknown failure."),
        };
    }
}
