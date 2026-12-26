using System.Text;
using System.Text.RegularExpressions;

namespace Docent.Server;

/// <summary>
/// The input of the MCP transport, with a limit on the length of a line. A longer line is read and thrown
/// away; if it shows its request id at the start or the end, a request for an unknown method takes its place,
/// so the client gets an error rather than silence.
/// </summary>
internal sealed partial class RequestLines(Stream inner, int limit, Func<Task> tooLong) : Stream
{
    /// <summary>Several times what the longest accepted SQL takes, however it is escaped.</summary>
    public const int DefaultLimit = 1 << 20;

    [GeneratedRegex("""^\s*\{\s*(?:"jsonrpc"\s*:\s*"2\.0"\s*,\s*)?(?:"method"\s*:\s*"[^"\\]{0,100}"\s*,\s*)?"id"\s*:\s*(\d{1,18}|"[^"\\]{0,64}")""")]
    private static partial Regex IdFirst();

    // Some clients write the id last. Only the closing brace of the message may follow it.
    [GeneratedRegex("""[,{]\s*"id"\s*:\s*(\d{1,18}|"[^"\\]{0,64}")\s*(?:,\s*"jsonrpc"\s*:\s*"2\.0"\s*)?\}\s*$""")]
    private static partial Regex IdLast();

    private const int Edge = 300;
    private readonly byte[] _tail = new byte[Edge];
    private string? _id;

    private readonly byte[] _chunk = new byte[64 * 1024];
    private readonly MemoryStream _line = new();
    private readonly Queue<byte[]> _ready = new();
    private int _sent;
    private bool _discarding, _ended;

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        while (_ready.Count == 0)
        {
            if (_ended) return 0;
            // The console's input cannot be cancelled, so the wait is, and the read is left behind.
            var read = await Task.Run(() => inner.Read(_chunk, 0, _chunk.Length), CancellationToken.None)
                .WaitAsync(cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                _ended = true;
                if (_discarding) Answer();
                else if (_line.Length > 0) _ready.Enqueue(_line.ToArray());
            }
            else await TakeAsync(read).ConfigureAwait(false);
        }

        var line = _ready.Peek();
        var count = Math.Min(buffer.Length, line.Length - _sent);
        line.AsMemory(_sent, count).CopyTo(buffer);
        if ((_sent += count) == line.Length)
        {
            _ready.Dequeue();
            _sent = 0;
        }
        return count;
    }

    private async Task TakeAsync(int read)
    {
        for (var at = 0; at < read;)
        {
            var newline = Array.IndexOf(_chunk, (byte)'\n', at, read - at);
            var end = newline < 0 ? read : newline + 1;
            if (_discarding) Keep(_chunk.AsSpan(at, end - at));
            else
            {
                _line.Write(_chunk, at, end - at);
                if (_line.Length - (newline < 0 ? 0 : 1) > limit)
                {
                    _discarding = true;
                    var all = _line.GetBuffer().AsSpan(0, (int)_line.Length);
                    var start = IdFirst().Match(Encoding.UTF8.GetString(all[..Math.Min(all.Length, Edge)]));
                    _id = start.Success ? start.Groups[1].Value : null;
                    Keep(all);
                    _line.SetLength(0);
                    _line.Capacity = 0;
                    await tooLong().ConfigureAwait(false);
                }
            }
            if (newline >= 0)
            {
                if (_discarding) Answer();
                else
                {
                    _ready.Enqueue(_line.ToArray());
                    _line.SetLength(0);
                }
                _discarding = false;
            }
            at = end;
        }
    }

    /// <summary>Keeps the last bytes of the line being thrown away.</summary>
    private void Keep(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= Edge) bytes[^Edge..].CopyTo(_tail);
        else
        {
            _tail.AsSpan(bytes.Length).CopyTo(_tail);
            bytes.CopyTo(_tail.AsSpan(Edge - bytes.Length));
        }
    }

    private void Answer()
    {
        var id = _id;
        if (id is null && IdLast().Match(Encoding.UTF8.GetString(_tail).TrimEnd('\r', '\n', '\0')) is { Success: true } last)
            id = last.Groups[1].Value;
        if (id is not null)
            _ready.Enqueue(Encoding.UTF8.GetBytes(
                $$"""{"jsonrpc":"2.0","id":{{id}},"method":"docent/request-longer-than-{{limit}}-bytes"}""" + "\n"));
        Array.Clear(_tail);
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    public override int Read(byte[] buffer, int offset, int count) =>
        ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
