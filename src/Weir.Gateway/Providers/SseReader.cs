using System.Buffers;

namespace Weir.Gateway.Providers;

/// <summary>An event is larger than <c>Weir:MaxStreamEventBytes</c>, or can only become so.</summary>
public sealed class SseEventTooLargeException() : Exception("The event is larger than Weir:MaxStreamEventBytes.");

/// <summary>The provider sent more than <c>Weir:MaxStreamBytes</c> in one stream.</summary>
public sealed class SseStreamTooLargeException() : Exception("The stream is larger than Weir:MaxStreamBytes.");

/// <summary>
/// Reads the <c>data</c> of server-sent events (ADR-0007). Of <c>event</c> only the name <c>error</c> matters; comments and
/// the other fields (<c>id</c>, <c>retry</c>) are skipped: no chat completion uses them. Written by hand because the
/// framework's <c>SseParser</c> has no limit on an event's size, and an event is the only part of a stream that is held in
/// memory.
/// </summary>
/// <param name="maxEventBytes">
/// The <c>data</c> lines of one event together, framing included. Never more than this and the blank line after it is
/// buffered of an event, whatever the provider sends.
/// </param>
/// <param name="maxStreamBytes">Everything the provider sends, comments and framing included.</param>
public sealed class SseReader(Stream stream, int maxEventBytes, long maxStreamBytes)
{
    private const int ReadSize = 16 * 1024;

    /// <summary>CR LF, the longest end of an event.</summary>
    private const int BlankLineBytes = 2;

    private static ReadOnlySpan<byte> Utf8Bom => [0xEF, 0xBB, 0xBF];

    private readonly ArrayBufferWriter<byte> _data = new();
    private byte[] _buffer = new byte[(int)Math.Min(ReadSize, (long)maxEventBytes + BlankLineBytes)];

    // What was read but not taken yet is _buffer[_start.._end]; up to _scanned it holds no line end.
    private int _start;
    private int _scanned;
    private int _end;

    private long _streamRoom = maxStreamBytes;
    private bool _firstLine = true;
    private bool _ended;

    /// <summary>The event <see cref="ReadAsync"/> returned last is named <c>error</c>, whatever its data looks like.</summary>
    public bool IsErrorEvent { get; private set; }

    /// <summary>
    /// The next event's data (several <c>data</c> lines joined with a line feed), valid until the next call; null at the
    /// end of the stream. A last event without the blank line after it counts.
    /// </summary>
    /// <exception cref="SseEventTooLargeException">The reader can't be used any further.</exception>
    /// <exception cref="SseStreamTooLargeException">The same. Every event that fits was returned before.</exception>
    public async ValueTask<ReadOnlyMemory<byte>?> ReadAsync(CancellationToken cancellationToken)
    {
        _data.ResetWrittenCount();
        IsErrorEvent = false;
        // The event's data lines so far, with their framing.
        long eventBytes = 0;
        var hasData = false;
        while (true)
        {
            while (TryTakeLine(out var line, out var lineBytes))
            {
                if (line.IsEmpty)
                {
                    if (_data.WrittenCount > 0)
                    {
                        return _data.WrittenMemory;
                    }

                    // An event without data is none.
                    eventBytes = 0;
                    hasData = false;
                    IsErrorEvent = false;
                }
                else if (TryGetField(line.Span, "event"u8, out var name))
                {
                    IsErrorEvent = name.SequenceEqual("error"u8);
                }
                else if (TryGetField(line.Span, "data"u8, out var data))
                {
                    eventBytes += lineBytes;
                    if (eventBytes > maxEventBytes)
                    {
                        throw new SseEventTooLargeException();
                    }

                    if (hasData)
                    {
                        _data.Write("\n"u8);
                    }

                    _data.Write(data);
                    hasData = true;
                }
            }

            if (_ended)
            {
                // Not `? _data.WrittenMemory : null`: that null becomes an empty memory, and the stream would never end.
                return _data.WrittenCount > 0 ? _data.WrittenMemory : default(ReadOnlyMemory<byte>?);
            }

            await FillAsync(eventBytes, cancellationToken);
        }
    }

    /// <summary>Takes the next complete line, without its line end; after the end of the stream also an incomplete one.</summary>
    private bool TryTakeLine(out ReadOnlyMemory<byte> line, out int lineBytes)
    {
        var length = _buffer.AsSpan(_scanned, _end - _scanned).IndexOf((byte)'\n');
        if (length >= 0)
        {
            lineBytes = _scanned + length + 1 - _start;
            line = _buffer.AsMemory(_start, lineBytes - 1);
        }
        else if (_ended && _end > _start)
        {
            lineBytes = _end - _start;
            line = _buffer.AsMemory(_start, lineBytes);
        }
        else
        {
            _scanned = _end;
            lineBytes = 0;
            line = default;
            return false;
        }

        _start += lineBytes;
        _scanned = _start;
        if (!line.IsEmpty && line.Span[^1] == '\r')
        {
            line = line[..^1];
        }

        if (_firstLine)
        {
            _firstLine = false;
            if (line.Span.StartsWith(Utf8Bom))
            {
                line = line[Utf8Bom.Length..];
            }
        }

        return true;
    }

    private static bool TryGetField(ReadOnlySpan<byte> line, ReadOnlySpan<byte> field, out ReadOnlySpan<byte> value)
    {
        value = default;
        if (!line.StartsWith(field))
        {
            return false;
        }

        line = line[field.Length..];
        if (line.IsEmpty)
        {
            return true;
        }

        if (line[0] != ':')
        {
            return false; // another field, e.g. "database"
        }

        value = line[1..];
        if (!value.IsEmpty && value[0] == ' ')
        {
            value = value[1..];
        }

        return true;
    }

    /// <summary>
    /// Reads more of the current line, but no more than it takes to know that the event, or the whole stream, is too large.
    /// </summary>
    private async ValueTask FillAsync(long eventBytes, CancellationToken cancellationToken)
    {
        var pending = _end - _start;
        var room = (long)maxEventBytes + BlankLineBytes - eventBytes - pending;
        if (room <= 0)
        {
            throw new SseEventTooLargeException();
        }

        if (_start > 0)
        {
            _buffer.AsSpan(_start, pending).CopyTo(_buffer);
            _start = 0;
            _scanned = pending;
            _end = pending;
        }

        if (_end == _buffer.Length)
        {
            Array.Resize(ref _buffer, (int)Math.Min(_buffer.Length * 2L, (long)maxEventBytes + BlankLineBytes));
        }

        var free = _buffer.AsMemory(_end);
        // With nothing left of the stream's limit, one more byte tells a stream that ends here from one that goes on.
        var most = Math.Min(Math.Min(free.Length, room), Math.Max(_streamRoom, 1));
        var read = await stream.ReadAsync(free[..(int)most], cancellationToken);
        if (read > _streamRoom)
        {
            throw new SseStreamTooLargeException();
        }

        _streamRoom -= read;
        _end += read;
        _ended = read == 0;
    }
}
