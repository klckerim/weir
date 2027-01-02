using System.Net;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Weir.Tests.Infrastructure;

namespace Weir.Tests.Integration;

/// <summary>
/// What a streaming request asks the provider for, and what the client gets back (ADR-0007, points 1 to 5). The
/// providers' real shapes are in <see cref="StreamSamples"/>.
/// </summary>
public sealed class StreamForwardingTests(PostgresFixture postgres)
{
    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("", """{"include_usage":true}""")]
    [InlineData(""","stream_options":null""", """{"include_usage":true}""")]
    [InlineData(""","stream_options":{}""", """{"include_usage":true}""")]
    [InlineData(""","stream_options":{"include_usage":false}""", """{"include_usage":true}""")]
    [InlineData(""","stream_options":{"include_usage":null}""", """{"include_usage":true}""")]
    [InlineData(""","stream_options":{"include_usage":true}""", """{"include_usage":true}""")]
    [InlineData(
        ""","stream_options":{"include_obfuscation":false,"include_usage":false}""",
        """{"include_obfuscation":false,"include_usage":true}""")]
    public async Task Stream_request_asks_the_provider_for_usage_and_keeps_other_stream_options(string options, string expected)
    {
        var primary = new FakeProvider().StreamWith(StreamSamples.Groq);
        await using var gateway = await BudgetGateway.StartAsync(postgres, primary);

        using var response = await gateway.PostAsync(Body(options));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var sent = JsonNode.Parse(Assert.Single(primary.Requests).Body)!;
        Assert.True((bool)sent["stream"]!);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), sent["stream_options"]), sent.ToJsonString());
    }

    [Theory]
    [InlineData("true")]
    [InlineData("\"include_usage\"")]
    [InlineData("[]")]
    [InlineData("""[{"include_usage":true}]""")]
    [InlineData("""{"include_usage":"true"}""")]
    [InlineData("""{"include_usage":1}""")]
    [InlineData("""{"include_usage":{}}""")]
    public async Task Stream_options_of_the_wrong_type_are_rejected(string options)
    {
        var primary = new FakeProvider().StreamWith(StreamSamples.Groq);
        await using var gateway = await BudgetGateway.StartAsync(postgres, primary);

        using var response = await gateway.PostAsync(Body($",\"stream_options\":{options}"));

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.BadRequest, "invalid_request_error", "invalid_request");
        Assert.Contains("stream_options", await response.Content.ReadAsStringAsync(CancellationToken), StringComparison.Ordinal);
        Assert.Empty(primary.Requests);
        Assert.Null(await gateway.FindUsageAsync());
    }

    [Fact]
    public async Task Stream_call_accepts_an_event_stream_and_asks_for_no_compression()
    {
        // The real handler: it adds Accept-Encoding by itself when it decompresses, which a fake handler doesn't show.
        IHeaderDictionary? headers = null;
        await using var provider = await LoopbackProvider.StartAsync(async context =>
        {
            headers = new HeaderDictionary(context.Request.Headers.ToDictionary());
            context.Response.ContentType = "text/event-stream";
            await context.Response.WriteAsync(ScriptedStream.Events(StreamSamples.Groq), CancellationToken);
        });
        var settings = BudgetGateway.Settings();
        settings["Weir:Providers:primary:BaseUrl"] = provider.BaseUrl;
        await using var gateway = await BudgetGateway.StartAsync(postgres, primary: null, settings: settings);

        using var response = await gateway.PostAsync(StreamSamples.Request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.NotNull(headers);
        Assert.Equal("text/event-stream", headers.Accept.ToString());
        Assert.Equal(string.Empty, headers.AcceptEncoding.ToString());
        Assert.Equal("Bearer primary-provider-key", headers.Authorization.ToString());
        Assert.StartsWith("Weir/", headers.UserAgent.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Stream_without_a_limit_sends_and_reserves_the_alias_cap()
    {
        var stream = new ScriptedStream();
        var primary = new FakeProvider().RespondWith(_ => stream.Response());
        await using var gateway = await BudgetGateway.StartAsync(postgres, primary);
        await stream.SendAsync(StreamSamples.GroqThinking);

        using var response = await gateway.PostStreamAsync();
        await using var events = await EventReader.OpenAsync(response);
        Assert.Equal(StreamSamples.GroqThinking, await events.NextAsync());

        // While it runs: the prompt (108 for one short message, more for its text) and the whole cap are held.
        var estimate = gateway.EstimateParts(StreamSamples.Request);
        Assert.Equal(4_096, estimate.CompletionTokens);
        Assert.Equal((0, estimate.Total), await gateway.UsageAsync());
        Assert.Equal(4_096, (long)JsonNode.Parse(Assert.Single(primary.Requests).Body)!["max_completion_tokens"]!);

        await stream.SendAsync(StreamSamples.GroqFinish, StreamSamples.Done);
        await events.RestAsync();
        Assert.Equal(estimate.Total, Assert.Single(await gateway.LogRowsAsync()).EstimatedTokens);
    }

    [Fact]
    public async Task Stream_events_reach_the_client_unchanged_and_in_order()
    {
        // Whitespace, key order, escapes and fields Weir doesn't know stay as they are.
        string[] sent =
        [
            StreamSamples.GroqThinking,
            """{ "choices" : [ {"delta":{"content":"\u00e7ay 🍵 <b>"},"index":0} ],"x_vendor":{"a":[1,2.50,1e3]},"b":null }""",
            """{"choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"function":{"arguments":"{\"q\":"}}]}}]}""",
            StreamSamples.GroqFinish,
            StreamSamples.GroqUsageOnly,
            StreamSamples.Done,
        ];
        await using var gateway = await BudgetGateway.StartAsync(postgres, new FakeProvider().StreamWith(sent));

        using var response = await gateway.PostAsync(StreamSamples.RequestWithUsage);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(ScriptedStream.Events(sent), await response.Content.ReadAsStringAsync(CancellationToken));
    }

    [Fact]
    public async Task Stream_events_arrive_before_the_provider_has_finished()
    {
        var stream = new ScriptedStream();
        await using var gateway = await BudgetGateway.StartAsync(
            postgres, new FakeProvider().RespondWith(_ => stream.Response()));
        await stream.SendAsync(StreamSamples.Content("one"));

        // Each event is read before the provider sends the next one.
        using var response = await gateway.PostStreamAsync();
        await using var events = await EventReader.OpenAsync(response);
        Assert.Equal(StreamSamples.Content("one"), await events.NextAsync());
        await stream.SendAsync(StreamSamples.Content("two"));
        Assert.Equal(StreamSamples.Content("two"), await events.NextAsync());
        await stream.SendAsync(StreamSamples.GroqFinish);
        Assert.Equal(StreamSamples.GroqFinish, await events.NextAsync());

        await stream.SendAsync(StreamSamples.Done);
        Assert.Equal([StreamSamples.Done], await events.RestAsync());
    }

    [Fact]
    public async Task Stream_has_the_weir_headers_but_no_remaining_budget()
    {
        await using var gateway = await BudgetGateway.StartAsync(postgres, new FakeProvider().StreamWith(StreamSamples.Groq));

        using var response = await gateway.PostAsync(StreamSamples.Request);

        Assert.Equal("primary", Header(response, "x-weir-provider"));
        Assert.Equal("primary-fast-model", Header(response, "x-weir-model"));
        Assert.Equal("1", Header(response, "x-weir-attempts"));
        Assert.Equal(Assert.Single(await gateway.LogRowsAsync()).TraceId, Header(response, "x-weir-request-id"));
        // Only known after the settlement, and the headers are long gone by then.
        Assert.False(response.Headers.Contains("x-weir-budget-remaining"));
    }

    [Theory]
    [InlineData("")]
    [InlineData(""","stream_options":{"include_usage":false}""")]
    public async Task Usage_only_chunk_is_dropped_when_the_client_did_not_ask(string options)
    {
        await using var gateway = await BudgetGateway.StartAsync(postgres, new FakeProvider().StreamWith(StreamSamples.Groq));

        using var response = await gateway.PostAsync(Body(options));

        Assert.Equal(
            ScriptedStream.Events([.. StreamSamples.Groq.Where(e => e != StreamSamples.GroqUsageOnly)]),
            await response.Content.ReadAsStringAsync(CancellationToken));
        Assert.Equal((StreamSamples.GroqTotal, 0), await gateway.UsageAsync());
    }

    [Fact]
    public async Task Usage_only_chunk_is_forwarded_when_the_client_asked()
    {
        await using var gateway = await BudgetGateway.StartAsync(postgres, new FakeProvider().StreamWith(StreamSamples.Groq));

        using var response = await gateway.PostAsync(StreamSamples.RequestWithUsage);

        Assert.Equal(ScriptedStream.Events(StreamSamples.Groq), await response.Content.ReadAsStringAsync(CancellationToken));
    }

    [Theory]
    [InlineData(StreamSamples.Request)]
    [InlineData(StreamSamples.RequestWithUsage)]
    public async Task Chunk_with_content_and_usage_is_always_forwarded(string request)
    {
        await using var gateway = await BudgetGateway.StartAsync(postgres, new FakeProvider().StreamWith(StreamSamples.Gemini));

        using var response = await gateway.PostAsync(request);

        Assert.Equal(ScriptedStream.Events(StreamSamples.Gemini), await response.Content.ReadAsStringAsync(CancellationToken));
    }

    [Theory]
    [InlineData("""{"choices":[],"prompt_filter_results":[]}""")]
    [InlineData("""{"choices":[],"usage":null}""")]
    public async Task Chunk_with_empty_choices_and_no_usage_is_forwarded(string chunk)
    {
        string[] sent = [chunk, .. StreamSamples.Gemini];
        await using var gateway = await BudgetGateway.StartAsync(postgres, new FakeProvider().StreamWith(sent));

        using var response = await gateway.PostAsync(StreamSamples.Request);

        Assert.Equal(ScriptedStream.Events(sent), await response.Content.ReadAsStringAsync(CancellationToken));
    }

    private static string Body(string options) =>
        $$"""{"model":"fast","messages":[{"role":"user","content":"hi"}],"stream":true{{options}}}""";

    private static string Header(HttpResponseMessage response, string name) => Assert.Single(response.Headers.GetValues(name));
}
