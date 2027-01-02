using System.IO.Pipelines;
using System.Net;
using System.Net.Http.Headers;
using System.Text;

namespace Weir.Tests.Infrastructure;

/// <summary>
/// A provider's event stream that the test writes step by step: what was sent is readable at once, and the gateway waits
/// for the rest until the test sends more, ends the stream or breaks it.
/// </summary>
public sealed class ScriptedStream
{
    // No back pressure: a test that writes must not wait for the gateway to read.
    private readonly Pipe _pipe = new(new PipeOptions(pauseWriterThreshold: 0));

    /// <summary>The 200 with this stream as its body. For one call only.</summary>
    public HttpResponseMessage Response()
    {
        var content = new StreamContent(_pipe.Reader.AsStream());
        content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    /// <summary>Sends one event per item, each as one <c>data</c> line.</summary>
    public async Task SendAsync(params string[] data) => await _pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes(Events(data)));

    /// <summary>The provider closes the stream; with an <paramref name="error"/>, the connection breaks instead.</summary>
    public void End(Exception? error = null) => _pipe.Writer.Complete(error);

    /// <summary>The bytes of these events, as text.</summary>
    public static string Events(params string[] data) => string.Concat(data.Select(d => $"data: {d}\n\n"));
}
