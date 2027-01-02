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
    private volatile TaskCompletionSource _waiting = NewSignal();

    /// <summary>The 200 with this stream as its body. For one call only.</summary>
    public HttpResponseMessage Response()
    {
        var content = new StreamContent(new ObservedStream(this, _pipe.Reader.AsStream()));
        content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    /// <summary>Sends one event per item, each as one <c>data</c> line.</summary>
    public Task SendAsync(params string[] data) => SendRawAsync(Events(data));

    /// <summary>Sends this text as it is.</summary>
    public async Task SendRawAsync(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        _waiting = NewSignal();
        await _pipe.Writer.WriteAsync(bytes);
    }

    /// <summary>The provider closes the stream; with an <paramref name="error"/>, the connection breaks instead.</summary>
    public void End(Exception? error = null) => _pipe.Writer.Complete(error);

    /// <summary>
    /// Until the gateway has read everything and waits for more: only then do its timers run, and a test may move the clock.
    /// </summary>
    public Task WaitUntilTheGatewayWaitsAsync() =>
        _waiting.Task.WaitAsync(BudgetGateway.WaitLimit, TestContext.Current.CancellationToken);

    /// <summary>The bytes of these events, as text.</summary>
    public static string Events(params string[] data) => string.Concat(data.Select(d => $"data: {d}\n\n"));

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class ObservedStream(ScriptedStream script, Stream inner) : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var signal = script._waiting;
            var reading = inner.ReadAsync(buffer, cancellationToken);
            if (!reading.IsCompleted)
            {
                signal.TrySetResult();
            }

            return await reading;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
