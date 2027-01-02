using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Weir.Tests.Infrastructure;

namespace Weir.Tests.Integration;

/// <summary>
/// Acceptance criterion 14b (SPEC §5.1, §5.5): what a provider says about a refused request stays with the operator. Its
/// text can name the operator's organization and link to their billing page, as Groq's 413 does.
/// </summary>
public sealed class ProviderErrorTests(PostgresFixture postgres)
{
    private const string Organization = "org_01weirsecret";
    private const string BillingLink = "https://console.provider.test/settings/billing";

    private const string Refused =
        "The provider refused this request as invalid. Check its parameters and the length of its messages.";

    private const string TooLarge =
        "The provider refused this request as too large. Shorten its messages or lower its completion limit, or use another model.";

    /// <summary>The operator's details in every field a provider could put them in, known or not.</summary>
    private const string ErrorBody = $$$"""
        {"error":{"message":"Request too large for model in organization {{{Organization}}}. Upgrade at {{{BillingLink}}}","type":"{{{Organization}}}","param":"{{{Organization}}}","code":"{{{Organization}}}","details":{"url":"{{{BillingLink}}}"}},"request_id":"{{{Organization}}}"}
        """;

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    public static TheoryData<HttpStatusCode, bool, string> Refusals()
    {
        var data = new TheoryData<HttpStatusCode, bool, string>();
        foreach (var streaming in new[] { false, true })
        {
            data.Add(HttpStatusCode.BadRequest, streaming, Refused);
            data.Add(HttpStatusCode.Conflict, streaming, Refused);
            data.Add(HttpStatusCode.UnprocessableEntity, streaming, Refused);
            data.Add(HttpStatusCode.RequestEntityTooLarge, streaming, TooLarge);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task Provider_refusal_reaches_the_client_as_weirs_own_error_with_the_providers_status(
        HttpStatusCode status, bool streaming, string message)
    {
        var refusing = new FakeProvider().RespondWith(status, ErrorBody);
        await using var gateway = await BudgetGateway.StartAsync(postgres, refusing, secondary: refusing);

        using var response = await gateway.PostAsync(streaming ? StreamSamples.Request : BudgetGateway.RequestBody);

        Assert.Equal(status, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        var body = await response.Content.ReadAsStringAsync(CancellationToken);
        AssertNothingOfTheProvider(body);
        AssertNothingOfTheProvider(response.Headers + "\n" + response.Content.Headers);
        // The whole body: a field added from the provider's error would fail here.
        var expected = new JsonObject
        {
            ["error"] = new JsonObject
            {
                ["message"] = message,
                ["type"] = "invalid_request_error",
                ["code"] = "upstream_client_error",
            },
        };
        Assert.True(JsonNode.DeepEquals(expected, JsonNode.Parse(body)), body);
        Assert.Equal((0, 0), await gateway.UsageAsync());
    }

    [Theory]
    [InlineData(ErrorBody)]
    [InlineData($$$"""{"error":"{{{Organization}}}"}""")]
    [InlineData($$$"""{"choices":[],"usage":{"prompt_tokens":1,"completion_tokens":1},"error":{"message":"{{{Organization}}}"}}""")]
    [InlineData($$$"""{"error":{"message":"{{{Organization}}}"},"id":"1","id":"2"}""")] // a duplicate key: read another way
    [InlineData($$$"""{"\ud800":1,"error":{"message":"{{{Organization}}}"}}""")] // a name that isn't text: likewise
    [InlineData($$$"""{"choices":[],"x_groq":{"id":"1","error":"{{{Organization}}}"}}""")] // Groq's other place for it
    public async Task Error_sent_with_status_200_returns_502_without_the_providers_text(string body)
    {
        var primary = new FakeProvider().RespondWith(HttpStatusCode.OK, body);
        var secondary = new FakeProvider();
        await using var gateway = await BudgetGateway.StartAsync(postgres, primary, secondary: secondary);
        var estimate = gateway.Estimate(BudgetGateway.RequestBody);

        using var response = await gateway.PostAsync();

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.BadGateway, "api_error", "upstream_invalid_response");
        AssertNothingOfTheProvider(await response.Content.ReadAsStringAsync(CancellationToken));
        // A 200 doesn't say that nothing was billed: settled, and no second call (ADR-0003).
        Assert.Empty(secondary.Requests);
        Assert.Equal((estimate, 0), await gateway.UsageAsync());
        Assert.Equal("upstream_invalid_response", Assert.Single(await gateway.LogRowsAsync()).ErrorCode);
    }

    [Fact]
    public async Task Answer_with_a_null_error_is_an_answer()
    {
        const string Body = """{"choices":[],"usage":{"prompt_tokens":3,"completion_tokens":5},"error":null}""";
        await using var gateway = await BudgetGateway.StartAsync(
            postgres, new FakeProvider().RespondWith(HttpStatusCode.OK, Body));

        using var response = await gateway.PostAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(Body, await response.Content.ReadAsStringAsync(CancellationToken));
        Assert.Equal((8, 0), await gateway.UsageAsync());
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.RequestEntityTooLarge)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.OK)]
    public async Task Provider_error_text_is_in_no_exported_log_and_no_log_row(HttpStatusCode status)
    {
        var recorder = new LogExportRecorder();
        var settings = BudgetGateway.Settings();
        settings["Logging:LogLevel:Default"] = "Trace";
        var failing = new FakeProvider().RespondWith(status, ErrorBody);
        await using var gateway = await BudgetGateway.StartAsync(
            postgres, failing, settings: settings, secondary: failing, configureServices: recorder.AddTo);

        using var response = await gateway.PostAsync();

        // The attempt did log, so the check isn't vacuous.
        Assert.Contains(recorder.Records, r => r.Text.Contains($"answered {(int)status}", StringComparison.Ordinal));
        Assert.All(recorder.Records, r => AssertNothingOfTheProvider(r.Text));
        AssertNothingOfTheProvider(JsonSerializer.Serialize(Assert.Single(await gateway.LogRowsAsync())));
    }

    /// <summary>.NET quotes a malformed status line or header in the exception's message: that is the provider's text too.</summary>
    [Fact]
    public async Task Text_quoted_by_a_transport_error_is_in_no_exported_log()
    {
        var recorder = new LogExportRecorder();
        var settings = BudgetGateway.Settings();
        settings["Logging:LogLevel:Default"] = "Trace";
        var failing = new FakeProvider().Throw(new HttpRequestException(
            HttpRequestError.InvalidResponse, $"Received an invalid status line: '{Organization} {BillingLink}'."));
        await using var gateway = await BudgetGateway.StartAsync(
            postgres, failing, settings: settings, secondary: failing, configureServices: recorder.AddTo);

        using var response = await gateway.PostAsync();

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        // What the operator still needs: which kind of failure it was.
        Assert.Contains(recorder.Records, r => r.Text.Contains("got no response", StringComparison.Ordinal)
            && r.Text.Contains(nameof(HttpRequestError.InvalidResponse), StringComparison.Ordinal));
        Assert.All(recorder.Records, r => AssertNothingOfTheProvider(r.Text));
    }

    private static void AssertNothingOfTheProvider(string text)
    {
        Assert.DoesNotContain(Organization, text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("provider.test", text, StringComparison.OrdinalIgnoreCase);
    }
}
