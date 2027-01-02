using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Weir.Gateway.Data;
using Weir.Gateway.Endpoints;
using Weir.Gateway.Usage;
using Weir.Tests.Infrastructure;

namespace Weir.Tests.Integration;

/// <summary>
/// What a stream costs the tenant and what it leaves in the log (ADR-0007, points 6, 7 and 15). How a broken stream is
/// billed exactly (point 10) comes with ROADMAP A2b; until then every break costs the reservation.
/// </summary>
public sealed class StreamSettlementTests(PostgresFixture postgres)
{
    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Repeated_usage_is_settled_once()
    {
        await using var gateway = await BudgetGateway.StartAsync(postgres, new FakeProvider().StreamWith(StreamSamples.Groq));

        using var response = await gateway.PostAsync(StreamSamples.Request);

        Assert.Equal((StreamSamples.GroqTotal, 0), await gateway.UsageAsync());
        var row = Assert.Single(await gateway.LogRowsAsync());
        Assert.Equal(106, row.PromptTokens);
        Assert.Equal(1_713, row.CompletionTokens);
        Assert.False(row.UsageEstimated);
    }

    [Fact]
    public async Task Growing_usage_settles_the_last_value()
    {
        await using var gateway = await BudgetGateway.StartAsync(postgres, new FakeProvider().StreamWith(StreamSamples.Gemini));

        using var response = await gateway.PostAsync(StreamSamples.Request);

        Assert.Equal((StreamSamples.GeminiTotal, 0), await gateway.UsageAsync());
        var row = Assert.Single(await gateway.LogRowsAsync());
        Assert.Equal(38, row.PromptTokens);
        Assert.Equal(1_115, row.CompletionTokens); // 66 visible, 1,049 thinking
        Assert.False(row.UsageEstimated);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("""{"prompt_tokens":-1,"completion_tokens":5}""")]
    [InlineData("\"none\"")]
    public async Task Missing_or_malformed_usage_does_not_replace_an_earlier_one(string usage)
    {
        var last = $$$"""{"choices":[{"index":0,"delta":{},"finish_reason":"stop"}],"usage":{{{usage}}}}""";
        await using var gateway = await BudgetGateway.StartAsync(
            postgres, new FakeProvider().StreamWith(StreamSamples.GroqFinish, last, StreamSamples.Done));

        using var response = await gateway.PostAsync(StreamSamples.Request);

        Assert.Equal((StreamSamples.GroqTotal, 0), await gateway.UsageAsync());
    }

    [Fact]
    public async Task Stream_that_only_thinks_settles_total_tokens()
    {
        // Gemini with a limit of 60: all of it went to thinking, one event, no text.
        var only = StreamSamples.WithUsage("", prompt: 35, completion: 0, total: 91, finishReason: "length");
        await using var gateway = await BudgetGateway.StartAsync(
            postgres, new FakeProvider().StreamWith(only, StreamSamples.Done));

        using var response = await gateway.PostAsync(StreamSamples.Request);

        Assert.Equal((91, 0), await gateway.UsageAsync());
        var row = Assert.Single(await gateway.LogRowsAsync());
        Assert.Equal(35, row.PromptTokens);
        Assert.Equal(56, row.CompletionTokens);
        Assert.Equal("length", row.FinishReason);
    }

    [Fact]
    public async Task Stream_without_usage_settles_the_reservation()
    {
        string[] sent = [StreamSamples.Content("Hello"), """{"choices":[{"index":0,"delta":{},"finish_reason":"stop"}]}""", StreamSamples.Done];
        await using var gateway = await BudgetGateway.StartAsync(postgres, new FakeProvider().StreamWith(sent));
        var estimate = gateway.Estimate(StreamSamples.Request);

        using var response = await gateway.PostAsync(StreamSamples.Request);

        Assert.Equal(ScriptedStream.Events(sent), await response.Content.ReadAsStringAsync(CancellationToken));
        Assert.Equal((estimate, 0), await gateway.UsageAsync());
        var row = Assert.Single(await gateway.LogRowsAsync());
        Assert.Equal(200, row.StatusCode);
        Assert.Null(row.ErrorCode);
        Assert.True(row.UsageEstimated);
        Assert.Equal(estimate, row.PromptTokens + row.CompletionTokens);
    }

    [Fact]
    public async Task Stream_is_settled_and_logged_before_done_is_sent()
    {
        var stream = new ScriptedStream();
        await using var gateway = await BudgetGateway.StartAsync(
            postgres, new FakeProvider().RespondWith(_ => stream.Response()));
        using var reasons = new MetricRecorder(gateway.Services, WeirMetrics.MeterName, "weir.finish_reasons");
        await stream.SendAsync(StreamSamples.Content("Hello"), StreamSamples.GroqFinish);
        using var response = await gateway.PostStreamAsync();
        await using var events = await EventReader.OpenAsync(response);
        await events.NextAsync();
        await events.NextAsync();

        // Hold the budget row, so that the settlement has to wait.
        await using var holder = await gateway.OpenConnectionAsync();
        await using var transaction = await holder.BeginTransactionAsync(CancellationToken);
        await using (var lockRow = new NpgsqlCommand("SELECT 1 FROM daily_usage WHERE tenant_id = $1 FOR UPDATE", holder, transaction))
        {
            lockRow.Parameters.Add(new NpgsqlParameter { Value = gateway.TenantId });
            await lockRow.ExecuteScalarAsync(CancellationToken);
        }

        await stream.SendAsync(StreamSamples.Done);
        var done = events.NextAsync();
        await gateway.WaitUntilAStatementWaitsForALockAsync();
        // A gateway that sent [DONE] first has done so by now; one that settles first can't send it, however long this waits.
        await Task.WhenAny(done, Task.Delay(200, CancellationToken));
        Assert.False(done.IsCompleted, "[DONE] was sent before the settlement.");
        await transaction.RollbackAsync(CancellationToken);

        Assert.Equal(StreamSamples.Done, await done);
        Assert.Equal((StreamSamples.GroqTotal, 0), await gateway.UsageAsync());
        var row = Assert.Single(await gateway.LogRowsAsync());
        Assert.Equal(200, row.StatusCode);
        Assert.Null(row.ErrorCode);
        Assert.Equal("fast", row.Alias);
        Assert.Equal("primary", row.Provider);
        Assert.Equal("primary-fast-model", row.Model);
        Assert.Equal(106, row.PromptTokens);
        Assert.Equal(1_713, row.CompletionTokens);
        Assert.Equal(((106 * 1m) + (1_713 * 2m)) / 1_000_000m, row.CostUsd);
        Assert.Equal("stop", row.FinishReason);
        Assert.Equal("stop", Assert.Single(reasons.Measurements).Tag("weir.finish_reason"));
        Assert.Null(await events.NextAsync());
    }

    [Fact]
    public async Task Finish_reason_of_a_stream_is_length_when_any_choice_was_cut()
    {
        static string Finish(int index, string reason) =>
            $$$"""{"choices":[{"index":{{{index}}},"delta":{},"finish_reason":"{{{reason}}}"}]}""";
        await using var gateway = await BudgetGateway.StartAsync(
            postgres, new FakeProvider().StreamWith(Finish(0, "stop"), Finish(1, "length"), Finish(2, "stop"), StreamSamples.Done));

        using var response = await gateway.PostAsync(StreamSamples.Request);

        Assert.Equal("length", Assert.Single(await gateway.LogRowsAsync()).FinishReason);
    }

    [Fact]
    public async Task Stream_across_midnight_settles_on_the_reservation_day()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 21, 23, 59, 59, 500, TimeSpan.Zero));
        var stream = new ScriptedStream();
        await using var gateway = await BudgetGateway.StartAsync(
            postgres, new FakeProvider().RespondWith(_ => stream.Response()), clock: clock);
        await gateway.SeedUsageAsync(used: 123, day: BudgetGateway.Today.AddDays(1));
        await stream.SendAsync(StreamSamples.Content("Hello"));
        using var response = await gateway.PostStreamAsync();
        await using var events = await EventReader.OpenAsync(response);
        await events.NextAsync();

        clock.Advance(TimeSpan.FromSeconds(1));
        await stream.SendAsync(StreamSamples.GroqFinish, StreamSamples.Done);
        await events.RestAsync();

        Assert.Equal((StreamSamples.GroqTotal, 0), await gateway.UsageAsync(BudgetGateway.Today));
        Assert.Equal((123, 0), await gateway.UsageAsync(BudgetGateway.Today.AddDays(1)));
    }

    [Fact]
    public async Task Stream_content_is_never_logged()
    {
        const string Prompt = "prompt-marker-4b8d";
        const string Completion = "completion-marker-e27a";
        var request = $$"""{"model":"fast","messages":[{"role":"user","content":"{{Prompt}}"}],"stream":true}""";
        var chunk = StreamSamples.Content(Completion);
        var recorder = new LogExportRecorder();
        var settings = BudgetGateway.Settings();
        settings["Logging:LogLevel:Default"] = "Trace";
        settings["Weir:CircuitBreaker:MinimumThroughput"] = "100";
        settings["Weir:MaxStreamEventBytes"] = "1000";
        var primary = new FakeProvider();
        await using var gateway = await BudgetGateway.StartAsync(
            postgres, primary, settings: settings, configureServices: recorder.AddTo);

        // A normal end, and every way a stream can go wrong, before and after its first event.
        string[][] streams =
        [
            [chunk, StreamSamples.GroqFinish, StreamSamples.Done],
            [$"not json: {Completion}"],
            [$$$"""{"error":{"message":"{{{Completion}}} {{{Prompt}}}"}}"""],
            [chunk, $"{Completion} is not json"],
            [chunk, $$$"""{"error":{"message":"{{{Completion}}} {{{Prompt}}}"}}"""],
            [chunk, StreamSamples.Content(Completion + new string('x', 2_000))],
            [chunk],
        ];
        foreach (var stream in streams)
        {
            primary.StreamWith(stream);
            using var response = await gateway.PostAsync(request);
            await response.Content.ReadAsStringAsync(CancellationToken);
        }

        Assert.Equal(streams.Length, (await gateway.LogRowsAsync()).Count);
        var records = recorder.Records;
        foreach (var secret in new[] { Prompt, Completion, "primary-provider-key" })
        {
            var leak = records.FirstOrDefault(r => r.Text.Contains(secret, StringComparison.OrdinalIgnoreCase));
            Assert.True(leak is null, $"An exported {leak?.Category} log carries '{secret}':\n{leak?.Text}");
        }

        // The failures were logged, so the check isn't vacuous.
        Assert.True(records.Count(r => r.Level == LogLevel.Warning
            && r.Category.EndsWith("ChatCompletionHandler", StringComparison.Ordinal)) >= streams.Length - 1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Content_in_a_broken_chunk_header_is_never_logged(bool streaming)
    {
        // .NET quotes an invalid chunk header in its exception, in hex. With broken framing that is the answer's text.
        const string Marker = "completion-marker-77c1";
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var more = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var body = streaming ? ScriptedStream.Events(StreamSamples.Content("Hello")) : "{\"id\":";
        var type = streaming ? "text/event-stream" : "application/json";
        _ = Task.Run(
            async () =>
            {
                using var connection = await listener.AcceptTcpClientAsync(CancellationToken);
                await using var stream = connection.GetStream();
                _ = await stream.ReadAsync(new byte[16 * 1024], CancellationToken);
                await stream.WriteAsync(
                    Encoding.ASCII.GetBytes(
                        $"HTTP/1.1 200 OK\r\nContent-Type: {type}\r\nTransfer-Encoding: chunked\r\n\r\n"
                        + $"{body.Length:x}\r\n{body}\r\n"),
                    CancellationToken);
                await more.Task.WaitAsync(CancellationToken);
                await stream.WriteAsync(Encoding.ASCII.GetBytes($"{Marker}\r\n"), CancellationToken);
                _ = await stream.ReadAsync(new byte[16 * 1024], CancellationToken); // until the gateway hangs up
            },
            CancellationToken);
        var recorder = new LogExportRecorder();
        var settings = BudgetGateway.Settings();
        settings["Logging:LogLevel:Default"] = "Trace";
        settings["Weir:Providers:primary:BaseUrl"] = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/v1";
        await using var gateway = await BudgetGateway.StartAsync(
            postgres, primary: null, settings: settings, configureServices: recorder.AddTo);

        if (streaming)
        {
            // Broken after the first event, so that the stream's own log record is checked too.
            using var response = await gateway.PostStreamAsync();
            await using var events = await EventReader.OpenAsync(response);
            Assert.NotNull(await events.NextAsync());
            more.SetResult();
            Assert.Empty(await events.RestAsync());
        }
        else
        {
            more.SetResult();
            using var response = await gateway.PostAsync();
        }

        Assert.NotNull((await gateway.WaitForLogRowAsync()).ErrorCode);
        var records = recorder.Records.Where(r => r.Level == LogLevel.Warning).ToList();
        Assert.Contains(records, r => r.Text.Contains(nameof(HttpIOException), StringComparison.Ordinal));
        var hex = BitConverter.ToString(Encoding.ASCII.GetBytes("marker-77c1"));
        Assert.DoesNotContain(recorder.Records, r =>
            r.Text.Contains(hex, StringComparison.OrdinalIgnoreCase) || r.Text.Contains(Marker, StringComparison.Ordinal));
    }

    /// <summary>After the first event; each one leaves the client without <c>[DONE]</c>.</summary>
    public enum Break
    {
        Reset,
        EndWithoutDone,
        NotJson,
        ErrorEvent,
    }

    [Theory]
    [InlineData(Break.Reset, "upstream_unavailable")]
    [InlineData(Break.EndWithoutDone, "upstream_unavailable")]
    [InlineData(Break.NotJson, "upstream_invalid_response")]
    [InlineData(Break.ErrorEvent, "upstream_invalid_response")]
    public async Task Broken_stream_settles_the_reservation_and_leaves_nothing_reserved(Break kind, string errorCode)
    {
        // Gemini's shape: a usage has already come, smaller than the reservation. It must not be taken for the bill.
        var first = StreamSamples.WithUsage("Hel", prompt: 38, completion: 1, total: 1_088);
        var stream = new ScriptedStream();
        var secondary = new FakeProvider().StreamWith(StreamSamples.Groq);
        await using var gateway = await BudgetGateway.StartAsync(
            postgres, new FakeProvider().RespondWith(_ => stream.Response()), secondary: secondary);
        var estimate = gateway.Estimate(StreamSamples.Request);
        await stream.SendAsync(first);
        using var response = await gateway.PostStreamAsync();
        await using var events = await EventReader.OpenAsync(response);
        Assert.Equal(first, await events.NextAsync());

        switch (kind)
        {
            case Break.Reset:
                stream.End(new IOException("connection reset"));
                break;
            case Break.EndWithoutDone:
                stream.End();
                break;
            case Break.NotJson:
                await stream.SendAsync("oops");
                break;
            case Break.ErrorEvent:
                await stream.SendAsync("""{"error":{"message":"Rate limit reached in organization org_secret"}}""");
                break;
        }

        // The stream simply ends; what the client gets to know about the break comes with A2b.
        Assert.Empty(await events.RestAsync());
        Assert.Empty(secondary.Requests); // the client already has a part of the answer
        var row = await AssertReservationSettledAsync(gateway, estimate, expectedStatus: 200);
        Assert.Equal(errorCode, row.ErrorCode);
    }

    [Fact]
    public async Task Broken_stream_of_a_client_that_left_settles_the_reservation_and_leaves_nothing_reserved()
    {
        var first = StreamSamples.WithUsage("Hel", prompt: 38, completion: 1, total: 1_088);
        var stream = new ScriptedStream();
        await using var gateway = await BudgetGateway.StartAsync(
            postgres, new FakeProvider().RespondWith(_ => stream.Response()));
        var estimate = gateway.Estimate(StreamSamples.Request);
        await stream.SendAsync(first);
        using (var response = await gateway.PostStreamAsync())
        {
            await using var events = await EventReader.OpenAsync(response);
            Assert.Equal(first, await events.NextAsync());
        }

        var row = await AssertReservationSettledAsync(gateway, estimate, ChatCompletionHandler.ClientClosedRequest);
        Assert.Equal(ErrorCode.ClientDisconnected.Value, row.ErrorCode);
    }

    [Fact]
    public async Task Event_over_the_size_limit_ends_the_stream_and_settles_the_reservation()
    {
        var first = StreamSamples.Content("Hello");
        await using var gateway = await StartWithEventLimitAsync(
            new FakeProvider().StreamWith(first, StreamSamples.Content(new string('x', 2_000)), StreamSamples.GroqFinish, StreamSamples.Done));
        var estimate = gateway.Estimate(StreamSamples.Request);

        using var response = await gateway.PostAsync(StreamSamples.Request);

        Assert.Equal(ScriptedStream.Events(first), await response.Content.ReadAsStringAsync(CancellationToken));
        await AssertReservationSettledAsync(gateway, estimate, expectedStatus: 200);
    }

    [Fact]
    public async Task First_event_over_the_size_limit_returns_502_upstream_invalid_response_without_fallback()
    {
        var secondary = new FakeProvider().StreamWith(StreamSamples.Groq);
        await using var gateway = await StartWithEventLimitAsync(
            new FakeProvider().StreamWith(StreamSamples.Content(new string('x', 2_000)), StreamSamples.Done), secondary);
        var estimate = gateway.Estimate(StreamSamples.Request);

        using var response = await gateway.PostAsync(StreamSamples.Request);

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.BadGateway, "api_error", "upstream_invalid_response");
        Assert.Empty(secondary.Requests);
        await AssertReservationSettledAsync(gateway, estimate, expectedStatus: 502);
    }

    [Theory]
    [InlineData("application/json", """{"id":"c1","choices":[],"usage":{"prompt_tokens":1,"completion_tokens":1}}""")]
    [InlineData("text/event-stream", "data: hello\n\n")]
    [InlineData("text/event-stream", "data: [1]\n\n")]
    // These two fall back once A2b is built (ADR-0007, point 12); until then they are broken answers like the others.
    [InlineData("text/event-stream", "data: {\"error\":{\"message\":\"org_secret\"}}\n\n")]
    [InlineData("text/event-stream", "data: [DONE]\n\n")]
    public async Task Success_status_without_a_usable_first_event_returns_502_and_settles_the_reservation(string contentType, string body)
    {
        var secondary = new FakeProvider().StreamWith(StreamSamples.Groq);
        await using var gateway = await BudgetGateway.StartAsync(
            postgres, new FakeProvider().RespondWith(HttpStatusCode.OK, body, contentType), secondary: secondary);
        var estimate = gateway.Estimate(StreamSamples.Request);

        using var response = await gateway.PostAsync(StreamSamples.Request);

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.BadGateway, "api_error", "upstream_invalid_response");
        Assert.DoesNotContain("org_secret", await response.Content.ReadAsStringAsync(CancellationToken), StringComparison.Ordinal);
        Assert.Empty(secondary.Requests);
        await AssertReservationSettledAsync(gateway, estimate, expectedStatus: 502);
    }

    private static async Task<RequestLog> AssertReservationSettledAsync(BudgetGateway gateway, long estimate, int expectedStatus)
    {
        var row = await gateway.WaitForLogRowAsync();
        Assert.Equal((estimate, 0), await gateway.UsageAsync());
        Assert.Equal(expectedStatus, row.StatusCode);
        Assert.NotNull(row.ErrorCode); // not an "ok" in the Console
        Assert.True(row.UsageEstimated);
        Assert.Equal(estimate, row.PromptTokens + row.CompletionTokens);
        return row;
    }

    private Task<BudgetGateway> StartWithEventLimitAsync(FakeProvider primary, FakeProvider? secondary = null)
    {
        var settings = BudgetGateway.Settings();
        settings["Weir:MaxStreamEventBytes"] = "1000";
        return BudgetGateway.StartAsync(postgres, primary, settings: settings, secondary: secondary);
    }
}
