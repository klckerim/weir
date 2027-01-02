using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Weir.Gateway.Data;
using Weir.Gateway.Endpoints;
using Weir.Gateway.Providers;
using Weir.Gateway.Usage;
using Weir.Tests.Infrastructure;

namespace Weir.Tests.Integration;

/// <summary>
/// A stream that stops after its first event (ADR-0007, points 8 to 11, 13 and 14): what it costs, what the client and the
/// log get to know, and when Weir itself ends it.
/// </summary>
public sealed class StreamBreakTests(PostgresFixture postgres)
{
    /// <summary>Ten tokens of text in two pieces; with this limit the provider has ignored it.</summary>
    private static readonly string[] TenTokens =
        [StreamSamples.Content("one two three four five"), StreamSamples.Content(" six seven eight nine ten")];

    private static readonly string LimitOfFive = StreamSamples.RequestWith("\"max_completion_tokens\":5");

    /// <summary>Gemini's shape: a usage comes with the first text already and says nothing about the end.</summary>
    private static readonly string EarlyUsage = StreamSamples.WithUsage("Hel", prompt: 38, completion: 1, total: 1_088);

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    /// <summary>How a provider stops in the middle.</summary>
    public enum Break
    {
        End,
        Reset,
        ErrorEvent,
        NamedErrorEvent,
        GroqErrorEvent,
        NotJson,
        TooLarge,
        Silence,
    }

    [Theory]
    [InlineData(Break.End)]
    [InlineData(Break.Reset)]
    [InlineData(Break.ErrorEvent)]
    [InlineData(Break.Silence)]
    public async Task Finished_answer_is_settled_at_its_usage_when_the_connection_ends_before_done(Break kind)
    {
        await using var run = await StartAsync();
        string[] answer = [StreamSamples.Content("Hello"), StreamSamples.GroqFinish];

        var rest = await run.BreakAfterAsync(answer, kind);

        Assert.Equal([StreamSamples.Done], rest); // the answer is whole, so the client gets a normal end
        Assert.Equal((StreamSamples.GroqTotal, 0), await run.Gateway.UsageAsync());
        var row = Assert.Single(await run.Gateway.LogRowsAsync());
        Assert.Equal(200, row.StatusCode);
        Assert.Null(row.ErrorCode);
        Assert.False(row.UsageEstimated);
        Assert.Equal("stop", row.FinishReason);
        Assert.Equal("primary", await run.NextProviderAsync()); // nothing for the breaker to count
    }

    [Fact]
    public async Task Finished_answer_is_settled_at_its_usage_when_the_client_leaves_before_done()
    {
        await using var run = await StartAsync();

        await run.LeaveAfterAsync(StreamSamples.Content("Hello"), StreamSamples.GroqFinish);

        var row = await run.Gateway.WaitForLogRowAsync();
        Assert.Equal((StreamSamples.GroqTotal, 0), await run.Gateway.UsageAsync());
        Assert.Equal(200, row.StatusCode);
        Assert.Null(row.ErrorCode);
        Assert.False(row.UsageEstimated);
    }

    [Fact]
    public async Task Usage_without_finish_reason_does_not_finish_the_answer()
    {
        await using var run = await StartAsync();

        await run.BreakAfterAsync([EarlyUsage], Break.End);

        await AssertBrokenAsync(run, run.Gateway.Estimate(StreamSamples.Request));
    }

    [Fact]
    public async Task Usage_before_the_last_finish_reason_does_not_finish_the_answer()
    {
        await using var run = await StartAsync();

        await run.BreakAfterAsync([EarlyUsage, StreamSamples.Finish(0, withUsage: false)], Break.End);

        await AssertBrokenAsync(run, run.Gateway.Estimate(StreamSamples.Request));
    }

    [Fact]
    public async Task Answer_with_several_choices_is_finished_only_when_all_have_a_finish_reason()
    {
        var request = StreamSamples.RequestWith("\"n\":2");
        await using (var one = await StartAsync(request))
        {
            // A choice that never appeared is unfinished too.
            await one.BreakAfterAsync([StreamSamples.Finish(0, withUsage: true)], Break.End);

            await AssertBrokenAsync(one, one.Gateway.Estimate(request));
        }

        await using var both = await StartAsync(request);

        var rest = await both.BreakAfterAsync(
            [StreamSamples.Finish(1, withUsage: false), StreamSamples.Finish(0, withUsage: true)], Break.End);

        Assert.Equal([StreamSamples.Done], rest);
        Assert.Equal((StreamSamples.GroqTotal, 0), await both.Gateway.UsageAsync());
    }

    [Fact]
    public async Task Broken_stream_settles_the_largest_of_reservation_last_usage_and_counted_output()
    {
        await using (var reservation = await StartAsync())
        {
            await reservation.BreakAfterAsync([EarlyUsage], Break.Reset);
            await AssertBrokenAsync(reservation, reservation.Gateway.Estimate(StreamSamples.Request));
        }

        await using (var usage = await StartAsync())
        {
            await usage.BreakAfterAsync(
                [EarlyUsage, StreamSamples.WithUsage("lo", prompt: 38, completion: 9_000, total: 50_000)], Break.Reset);
            var row = await AssertBrokenAsync(usage, 50_000);
            Assert.Equal(38, row.PromptTokens);
        }

        await using var counted = await StartAsync(LimitOfFive);
        await counted.BreakAfterAsync(TenTokens, Break.Reset);
        var prompt = counted.Gateway.EstimateParts(LimitOfFive).PromptTokens;
        var last = await AssertBrokenAsync(counted, prompt + 10);
        Assert.Equal(prompt, last.PromptTokens);
    }

    [Fact]
    public async Task Stream_without_usage_settles_the_larger_of_reservation_and_counted_output()
    {
        string[] sent = [.. TenTokens, StreamSamples.Finish(0, withUsage: false), StreamSamples.Done];
        await using var gateway = await BudgetGateway.StartAsync(postgres, new FakeProvider().StreamWith(sent));

        using var response = await gateway.PostAsync(LimitOfFive);

        Assert.Equal(ScriptedStream.Events(sent), await response.Content.ReadAsStringAsync(CancellationToken));
        Assert.Equal((gateway.EstimateParts(LimitOfFive).PromptTokens + 10, 0), await gateway.UsageAsync());
        var row = Assert.Single(await gateway.LogRowsAsync());
        Assert.Null(row.ErrorCode);
        Assert.True(row.UsageEstimated);
    }

    [Fact]
    public async Task Bill_of_a_broken_stream_above_its_reservation_is_an_overrun()
    {
        await using var run = await StartAsync(LimitOfFive);
        using var overruns = new MetricRecorder(run.Gateway.Services, WeirMetrics.MeterName, "weir.budget.overruns");

        await run.BreakAfterAsync(TenTokens, Break.End);

        Assert.Equal("reservation", Assert.Single(overruns.Measurements).Tag("weir.overrun"));
    }

    [Theory]
    [InlineData(Break.End)]
    [InlineData(Break.Reset)]
    [InlineData(Break.ErrorEvent)]
    [InlineData(Break.NamedErrorEvent)]
    [InlineData(Break.NotJson)]
    [InlineData(Break.TooLarge)]
    public async Task Break_after_the_first_event_ends_with_stream_interrupted_and_without_done(Break kind)
    {
        await using var run = await StartAsync();

        var rest = await run.BreakAfterAsync([EarlyUsage], kind);

        await AssertBrokenAsync(run, run.Gateway.Estimate(StreamSamples.Request));
        var error = JsonDocument.Parse(Assert.Single(rest)).RootElement.GetProperty("error");
        Assert.Equal("stream_interrupted", error.GetProperty("code").GetString());
        Assert.Equal("api_error", error.GetProperty("type").GetString());
        Assert.False(string.IsNullOrEmpty(error.GetProperty("message").GetString()));
        Assert.Empty(run.Secondary.Requests); // the client already has a part of the answer
    }

    [Fact]
    public async Task Broken_stream_is_settled_and_logged_before_the_last_event_is_sent()
    {
        await using var run = await StartAsync();
        await run.ReadAsync(EarlyUsage);

        // Hold the budget row, so that the settlement has to wait.
        await using var holder = await run.Gateway.OpenConnectionAsync();
        await using var transaction = await holder.BeginTransactionAsync(CancellationToken);
        await using (var lockRow = new NpgsqlCommand("SELECT 1 FROM daily_usage WHERE tenant_id = $1 FOR UPDATE", holder, transaction))
        {
            lockRow.Parameters.Add(new NpgsqlParameter { Value = run.Gateway.TenantId });
            await lockRow.ExecuteScalarAsync(CancellationToken);
        }

        run.Stream.End();
        var last = run.Events.NextAsync();
        await run.Gateway.WaitUntilAStatementWaitsForALockAsync();
        // A gateway that sent the event first has done so by now; one that settles first can't, however long this waits.
        await Task.WhenAny(last, Task.Delay(200, CancellationToken));
        Assert.False(last.IsCompleted, "The last event was sent before the settlement.");
        await transaction.RollbackAsync(CancellationToken);

        Assert.Contains("stream_interrupted", await last, StringComparison.Ordinal);
        await AssertBrokenAsync(run, run.Gateway.Estimate(StreamSamples.Request));
    }

    [Theory]
    [InlineData(Break.ErrorEvent)]
    [InlineData(Break.NamedErrorEvent)]
    [InlineData(Break.GroqErrorEvent)]
    public async Task Provider_error_event_is_never_forwarded(Break kind)
    {
        await using var run = await StartAsync();

        var rest = await run.BreakAfterAsync([EarlyUsage], kind);

        Assert.NotEmpty(rest);
        Assert.DoesNotContain(rest, data => data.Contains("org_secret", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Silent_stream_is_cut_after_the_idle_timeout()
    {
        await using var run = await StartAsync();
        await run.ReadAsync(StreamSamples.Content("Hello"));

        await run.WaitAndAdvanceAsync(29);
        await run.Stream.SendRawAsync(": keep-alive\n\n"); // not an event
        await run.WaitAndAdvanceAsync(1);

        Assert.Contains("stream_interrupted", Assert.Single(await run.Events.RestAsync()), StringComparison.Ordinal);
        await AssertBrokenAsync(run, run.Gateway.Estimate(StreamSamples.Request));
    }

    [Fact]
    public async Task Stream_with_regular_events_is_not_cut_by_the_idle_timeout()
    {
        await using var run = await StartAsync();
        for (var i = 0; i < 4; i++)
        {
            await run.ReadAsync(StreamSamples.Content("Hello"));
            await run.WaitAndAdvanceAsync(29);
        }

        await run.Stream.SendAsync(StreamSamples.GroqFinish, StreamSamples.Done);

        Assert.Equal([StreamSamples.GroqFinish, StreamSamples.Done], await run.Events.RestAsync());
        Assert.Equal((StreamSamples.GroqTotal, 0), await run.Gateway.UsageAsync());
    }

    [Fact]
    public async Task Endless_stream_is_cut_after_the_maximum_time()
    {
        await using var run = await StartAsync();
        for (var seconds = 0; seconds < 600; seconds += 25)
        {
            await run.ReadAsync(StreamSamples.Content("Hello"));
            await run.WaitAndAdvanceAsync(25);
        }

        Assert.Contains("stream_interrupted", Assert.Single(await run.Events.RestAsync()), StringComparison.Ordinal);
        await AssertBrokenAsync(run, run.Gateway.Estimate(StreamSamples.Request));
        Assert.Equal("secondary", await run.NextProviderAsync()); // the provider never ended: its failure
    }

    [Fact]
    public async Task Client_that_stops_reading_is_cut_after_the_maximum_time()
    {
        await using var run = await StartAsync(maxRequests: 1);
        await run.ReadAsync(StreamSamples.Content("Hello"));

        // More than the connection to the client buffers: once Weir has read it, it waits for the client.
        await run.Stream.SendAsync(StreamSamples.Content(new string('x', 200_000)));
        await run.Events.WaitForTheNextToBeginAsync();
        run.Clock.Advance(TimeSpan.FromSeconds(600));

        var row = await run.Gateway.WaitForLogRowAsync();
        Assert.Equal(200, row.StatusCode);
        Assert.Equal("stream_interrupted", row.ErrorCode);
        Assert.Equal(0, (await run.Gateway.UsageAsync()).Reserved);
        Assert.Equal("primary", await run.NextProviderAsync()); // the slot is free, and the provider did nothing wrong
    }

    [Fact]
    public async Task Stream_over_the_total_size_limit_is_cut_and_settled()
    {
        string[] fits = [EarlyUsage, StreamSamples.Content("lo")];
        await using var run = await StartAsync(maxStreamBytes: SizeOf(fits));

        var rest = await run.ExceedAfterAsync(fits);

        Assert.Contains("stream_interrupted", Assert.Single(rest), StringComparison.Ordinal);
        await AssertBrokenAsync(run, run.Gateway.Estimate(StreamSamples.Request));
        Assert.Empty(run.Secondary.Requests);
    }

    [Fact]
    public async Task Finished_answer_over_the_total_size_limit_is_settled_at_its_usage()
    {
        string[] answer = [StreamSamples.Content("Hello"), StreamSamples.GroqFinish];
        await using var run = await StartAsync(maxStreamBytes: SizeOf(answer));

        var rest = await run.ExceedAfterAsync(answer);

        Assert.Equal([StreamSamples.Done], rest);
        Assert.Equal((StreamSamples.GroqTotal, 0), await run.Gateway.UsageAsync());
        Assert.Null(Assert.Single(await run.Gateway.LogRowsAsync()).ErrorCode);
    }

    [Fact]
    public async Task Stream_over_the_total_size_limit_does_not_count_as_a_breaker_failure()
    {
        string[] fits = [StreamSamples.Content("Hello")];
        await using var run = await StartAsync(maxStreamBytes: SizeOf(fits));

        await run.ExceedAfterAsync(fits);

        Assert.Equal("primary", await run.NextProviderAsync());
    }

    [Theory]
    [InlineData(Break.End)]
    [InlineData(Break.Reset)]
    [InlineData(Break.ErrorEvent)]
    [InlineData(Break.NotJson)]
    [InlineData(Break.Silence)]
    public async Task Break_after_the_first_event_counts_as_a_breaker_failure(Break kind)
    {
        await using var run = await StartAsync();

        await run.BreakAfterAsync([StreamSamples.Content("Hello")], kind);

        Assert.Equal("secondary", await run.NextProviderAsync());
    }

    [Fact]
    public async Task Client_disconnect_and_an_event_over_the_limit_do_not_count_as_breaker_failures()
    {
        await using (var disconnected = await StartAsync())
        {
            await disconnected.LeaveAfterAsync(StreamSamples.Content("Hello"));
            await disconnected.Gateway.WaitForLogRowAsync();
            Assert.Equal("primary", await disconnected.NextProviderAsync());
        }

        await using var tooLarge = await StartAsync();
        await tooLarge.BreakAfterAsync([StreamSamples.Content("Hello")], Break.TooLarge);
        Assert.Equal("primary", await tooLarge.NextProviderAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Break_of_a_stream_whose_client_was_slow_does_not_count_as_a_breaker_failure(bool atTheMaximumTime)
    {
        // The client keeps the provider waiting and then catches up, so the break itself happens while Weir waits for the
        // provider. Counted, it would let one client open the circuit for everyone.
        await using var run = await StartAsync();
        var large = StreamSamples.Content(new string('x', 200_000));
        await run.ReadAsync(StreamSamples.Content("Hello"));
        await run.Stream.SendAsync(large);
        await run.Events.WaitForTheNextToBeginAsync();
        run.Clock.Advance(TimeSpan.FromSeconds(590));
        Assert.Equal(large, await run.Events.NextAsync());

        if (atTheMaximumTime)
        {
            await run.WaitAndAdvanceAsync(10);
        }
        else
        {
            run.Stream.End(new IOException("connection reset"));
        }

        Assert.Contains("stream_interrupted", Assert.Single(await run.Events.RestAsync()), StringComparison.Ordinal);
        Assert.Equal("primary", await run.NextProviderAsync());
    }

    [Fact]
    public async Task Break_that_comes_after_the_circuit_opened_does_not_keep_it_open()
    {
        ScriptedStream[] streams = [new(), new()];
        var calls = 0;
        var clock = new FakeTimeProvider(BudgetGateway.Now);
        var primary = new FakeProvider().RespondWith(sent =>
            sent.Body.Contains("\"stream\":true", StringComparison.Ordinal)
                ? streams[calls++].Response()
                : FakeProvider.Json(HttpStatusCode.OK, "{}"));
        var settings = BudgetGateway.Settings();
        settings["Weir:CircuitBreaker:MinimumThroughput"] = "2";
        settings["Weir:CircuitBreaker:FailureRatio"] = "0.3"; // one break next to two first events
        settings["Weir:CircuitBreaker:SamplingSeconds"] = "3600";
        settings["Weir:CircuitBreaker:BreakSeconds"] = "60";
        settings["Weir:Timeouts:StreamIdleSeconds"] = "300";
        await using var gateway = await BudgetGateway.StartAsync(
            postgres, primary, settings: settings, secondary: new FakeProvider(), clock: clock);
        await streams[0].SendAsync(StreamSamples.Content("one"));
        await streams[1].SendAsync(StreamSamples.Content("two"));
        using var first = await gateway.PostStreamAsync();
        await using var firstEvents = await EventReader.OpenAsync(first);
        using var second = await gateway.PostStreamAsync();
        await using var secondEvents = await EventReader.OpenAsync(second);

        streams[0].End();
        await firstEvents.RestAsync();
        Assert.Equal("secondary", await ProviderOfAsync(gateway)); // the circuit is open

        clock.Advance(TimeSpan.FromSeconds(61)); // long enough open: the next call may try the provider again
        streams[1].End();
        await secondEvents.RestAsync();

        Assert.Equal("primary", await ProviderOfAsync(gateway));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Client_disconnect_cancels_the_upstream_stream(bool whileTheClientIsBehind)
    {
        // The real handler: closing the connection is its work, also when no read is waiting at that moment.
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var provider = await LoopbackProvider.StartAsync(async context =>
        {
            context.RequestAborted.Register(() => cancelled.TrySetResult());
            context.Response.ContentType = "text/event-stream";
            await context.Response.WriteAsync(ScriptedStream.Events(StreamSamples.Content("Hello")), context.RequestAborted);
            await context.Response.Body.FlushAsync(context.RequestAborted);
            if (whileTheClientIsBehind)
            {
                await context.Response.WriteAsync(
                    ScriptedStream.Events(StreamSamples.Content(new string('x', 200_000))), context.RequestAborted);
            }

            await Task.Delay(Timeout.Infinite, context.RequestAborted);
        });
        var settings = BudgetGateway.Settings();
        settings["Weir:Providers:primary:BaseUrl"] = provider.BaseUrl;
        await using var gateway = await BudgetGateway.StartAsync(postgres, primary: null, settings: settings);
        using (var response = await gateway.PostStreamAsync())
        {
            await using var events = await EventReader.OpenAsync(response);
            Assert.NotNull(await events.NextAsync());
        }

        await cancelled.Task.WaitAsync(BudgetGateway.WaitLimit, CancellationToken);
        var row = await gateway.WaitForLogRowAsync();
        Assert.Equal(ChatCompletionHandler.ClientClosedRequest, row.StatusCode);
        Assert.Equal("client_disconnected", row.ErrorCode);
        Assert.True(row.UsageEstimated);
        Assert.True((await gateway.UsageAsync()).Used >= gateway.Estimate(StreamSamples.Request));
        Assert.Equal(0, (await gateway.UsageAsync()).Reserved);
    }

    [Fact]
    public async Task Streaming_client_hardly_reads_on_after_a_stream_was_given_up()
    {
        // By default .NET reads a given-up response for up to 2 s or 1 MiB before it closes the connection, and the
        // provider goes on producing. The time itself can't be tested without a race, so the settings are.
        await using var gateway = await BudgetGateway.StartAsync(postgres, primary: null);
        var handler = gateway.Services.GetRequiredService<IHttpMessageHandlerFactory>()
            .CreateHandler(ProviderClients.StreamClientName("primary"));
        while (handler is DelegatingHandler outer)
        {
            handler = outer.InnerHandler!;
        }

        var sockets = Assert.IsType<SocketsHttpHandler>(handler);
        Assert.InRange(sockets.ResponseDrainTimeout, TimeSpan.Zero, TimeSpan.FromMilliseconds(250));
        Assert.InRange(sockets.MaxResponseDrainSize, 0, 1024);
    }

    private static async Task<string> ProviderOfAsync(BudgetGateway gateway)
    {
        using var next = await gateway.WaitForNonOverloadedAsync();
        return Assert.Single(next.Headers.GetValues("x-weir-provider"));
    }

    private static async Task<RequestLog> AssertBrokenAsync(Run run, long expectedTokens)
    {
        var row = Assert.Single(await run.Gateway.LogRowsAsync());
        Assert.Equal((expectedTokens, 0), await run.Gateway.UsageAsync());
        Assert.Equal(200, row.StatusCode); // what the client got
        Assert.Equal("stream_interrupted", row.ErrorCode);
        Assert.True(row.UsageEstimated);
        Assert.Equal(expectedTokens, row.PromptTokens + row.CompletionTokens);
        return row;
    }

    private static int SizeOf(string[] events) => Encoding.UTF8.GetByteCount(ScriptedStream.Events(events));

    private async Task<Run> StartAsync(string request = StreamSamples.Request, int maxRequests = 32, int? maxStreamBytes = null)
    {
        var stream = new ScriptedStream();
        var clock = new FakeTimeProvider(BudgetGateway.Now);
        var primary = new FakeProvider().RespondWith(sent =>
            sent.Body.Contains("\"stream\":true", StringComparison.Ordinal)
                ? stream.Response()
                : FakeProvider.Json(HttpStatusCode.OK, "{}"));
        var secondary = new FakeProvider();
        var settings = BudgetGateway.Settings();
        // One broken stream is enough to open the breaker: its first event was a success, the break is a failure.
        settings["Weir:CircuitBreaker:MinimumThroughput"] = "2";
        settings["Weir:CircuitBreaker:SamplingSeconds"] = "3600";
        settings["Weir:CircuitBreaker:BreakSeconds"] = "3600";
        settings["Weir:MaxStreamEventBytes"] = "300000";
        settings["Weir:ConcurrencyLimit:MaxRequests"] = maxRequests.ToString(CultureInfo.InvariantCulture);
        if (maxStreamBytes is { } bytes)
        {
            settings["Weir:MaxStreamBytes"] = bytes.ToString(CultureInfo.InvariantCulture);
            settings["Weir:MaxStreamEventBytes"] = bytes.ToString(CultureInfo.InvariantCulture);
        }

        var gateway = await BudgetGateway.StartAsync(postgres, primary, settings: settings, secondary: secondary, clock: clock);
        return new Run(gateway, stream, clock, secondary, request);
    }

    /// <summary>One streamed request against a scripted primary, on a clock the test moves.</summary>
    private sealed class Run(
        BudgetGateway gateway, ScriptedStream stream, FakeTimeProvider clock, FakeProvider secondary, string request) : IAsyncDisposable
    {
        private HttpResponseMessage? _response;
        private EventReader? _events;

        public BudgetGateway Gateway => gateway;

        public ScriptedStream Stream => stream;

        public FakeTimeProvider Clock => clock;

        public FakeProvider Secondary => secondary;

        public EventReader Events => _events ?? throw new InvalidOperationException("Nothing was sent yet.");

        /// <summary>The provider sends these, and the client has read them.</summary>
        public async Task ReadAsync(params string[] data)
        {
            await stream.SendAsync(data);
            if (_events is null)
            {
                _response = await gateway.PostStreamAsync(request);
                Assert.Equal(HttpStatusCode.OK, _response.StatusCode);
                _events = await EventReader.OpenAsync(_response);
            }

            foreach (var item in data)
            {
                Assert.Equal(item, await _events.NextAsync());
            }
        }

        public async Task WaitAndAdvanceAsync(double seconds)
        {
            await stream.WaitUntilTheGatewayWaitsAsync();
            clock.Advance(TimeSpan.FromSeconds(seconds));
        }

        /// <summary>The provider sends these and then stops. Returns what the client got after them.</summary>
        public async Task<List<string>> BreakAfterAsync(string[] data, Break kind)
        {
            await ReadAsync(data);
            switch (kind)
            {
                case Break.End:
                    stream.End();
                    break;
                case Break.Reset:
                    stream.End(new IOException("connection reset"));
                    break;
                case Break.ErrorEvent:
                    await stream.SendAsync(StreamSamples.Error);
                    break;
                case Break.GroqErrorEvent:
                    await stream.SendAsync(StreamSamples.GroqError);
                    break;
                case Break.NamedErrorEvent:
                    await stream.SendRawAsync("event: error\ndata: {\"message\":\"Rate limit reached in organization org_secret\"}\n\n");
                    break;
                case Break.NotJson:
                    await stream.SendAsync("oops");
                    break;
                case Break.TooLarge:
                    await stream.SendAsync(StreamSamples.Content(new string('x', 300_000)));
                    break;
                case Break.Silence:
                    await WaitAndAdvanceAsync(30);
                    break;
            }

            return await Events.RestAsync();
        }

        /// <summary>The provider sends these, which fill the stream's limit, and then a little more before it ends.</summary>
        public async Task<List<string>> ExceedAfterAsync(string[] data)
        {
            await ReadAsync(data);
            await stream.SendAsync(StreamSamples.Content("!"));
            stream.End();
            return await Events.RestAsync();
        }

        /// <summary>The client reads these and hangs up.</summary>
        public async Task LeaveAfterAsync(params string[] data)
        {
            await ReadAsync(data);
            await stream.WaitUntilTheGatewayWaitsAsync();
            _response!.Dispose();
        }

        /// <summary>Who answers the next request: the secondary if the primary's circuit is open.</summary>
        public Task<string> NextProviderAsync() => ProviderOfAsync(gateway);

        public async ValueTask DisposeAsync()
        {
            if (_events is not null)
            {
                await _events.DisposeAsync();
            }

            _response?.Dispose();
            await gateway.DisposeAsync();
        }
    }
}
