using System.Globalization;
using Weir.Gateway.Providers;
using Weir.Gateway.Routing;

namespace Weir.Gateway.Endpoints;

/// <summary>
/// Returns a provider's response to the client (SPEC §5.1). A 2xx: its status and body unchanged, with its
/// <c>Content-Type</c>. A 4xx: its status and <c>Retry-After</c>, but Weir's own error instead of its body, whose text can
/// name the operator's organization or link to their billing page. Both with the <c>x-weir-*</c> headers.
/// </summary>
/// <param name="budgetRemaining">
/// After settlement, for <c>x-weir-budget-remaining</c> on a 2xx; null when there is none (a 4xx, or a failed settle).
/// </param>
public sealed class UpstreamResult(UpstreamResponse upstream, RouteTarget target, int attempts, long? budgetRemaining) : IResult
{
    private const string Refused =
        "The provider refused this request as invalid. Check its parameters and the length of its messages.";

    private const string TooLarge =
        "The provider refused this request as too large. Shorten its messages or lower its completion limit, or use another model.";

    public async Task ExecuteAsync(HttpContext context)
    {
        var response = context.Response;
        WriteWeirHeaders(response, target, attempts);
        if (upstream.StatusCode is < 200 or >= 300)
        {
            if (upstream.RetryAfter is not null)
            {
                response.Headers.RetryAfter = upstream.RetryAfter.ToString();
            }

            await OpenAiErrors.WriteAsync(
                context, upstream.StatusCode, "invalid_request_error", ErrorCode.UpstreamClientError,
                upstream.StatusCode == StatusCodes.Status413PayloadTooLarge ? TooLarge : Refused);
            return;
        }

        // Only an answer with a body is ever returned: the decision table ends the request when there is none (SPEC §5.5).
        var body = upstream.Body ?? throw new InvalidOperationException("A provider response without a body can't be returned.");
        response.StatusCode = upstream.StatusCode;
        if (budgetRemaining is { } remaining)
        {
            response.Headers["x-weir-budget-remaining"] = remaining.ToString(CultureInfo.InvariantCulture);
        }

        if (upstream.ContentType is not null)
        {
            response.ContentType = upstream.ContentType;
        }

        response.ContentLength = body.Length;
        await response.Body.WriteAsync(body, context.RequestAborted);
    }

    /// <summary>What every answer that came from a provider says about its way through Weir.</summary>
    public static void WriteWeirHeaders(HttpResponse response, RouteTarget target, int attempts)
    {
        response.Headers["x-weir-provider"] = target.Provider;
        response.Headers["x-weir-model"] = target.Model;
        response.Headers["x-weir-attempts"] = attempts.ToString(CultureInfo.InvariantCulture);
    }
}
