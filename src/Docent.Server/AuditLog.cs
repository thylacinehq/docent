using System.Buffers;
using System.Collections.Concurrent;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Unicode;
using Docent.Core;

namespace Docent.Server;

public sealed record AuditVerification(bool Ok, long Entries, string HeadHash, string Message);

public sealed class AuditException(string message) : Exception(message);

/// <summary>
/// Append-only JSONL. Each line carries the previous line's hash and its own SHA-256 over the exact
/// bytes before the hash field. The newest hash is also kept in "&lt;file&gt;.head", which is what
/// exposes lines removed from the end. Writers in any process take "&lt;file&gt;.lock"; readers take it only to
/// note how long the file is.
/// The hashes are not keyed: someone who can write both files can rebuild the chain.
/// </summary>
public sealed class AuditLog(string path) : IAuditLog
{
    private static readonly string Genesis = new('0', 64);
    private const string HashMarker = ",\"hash\":\"";
    private static readonly byte[] HashMarkerBytes = Encoding.ASCII.GetBytes(HashMarker);
    private static readonly int SuffixLength = HashMarker.Length + 64 + 2;

    public string FilePath { get; } = Path.GetFullPath(path);
    private string HeadPath => FilePath + ".head";
    private string LockPath => FilePath + ".lock";

    /// <summary>Entries written under one lock and one flush.</summary>
    private const int MaxBatch = 128;

    private sealed record Pending(AuditEntry Entry, TaskCompletionSource Done);

    private readonly ConcurrentQueue<Pending> _pending = new();
    private int _writing;

    /// <summary>For tests: runs after the lines are written and before they are flushed.</summary>
    internal Action? BeforeFlush { get; set; }

    /// <summary>
    /// Completes once the entry is on disk. Callers in one process share a single writer, which writes all
    /// waiting entries together. A token cancels only before the entry is queued.
    /// </summary>
    public Task AppendAsync(AuditEntry entry, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var pending = new Pending(entry, new(TaskCreationOptions.RunContinuationsAsynchronously));
        _pending.Enqueue(pending);
        if (Interlocked.CompareExchange(ref _writing, 1, 0) == 0) _ = Task.Run(DrainAsync);
        return pending.Done.Task;
    }

    private async Task DrainAsync()
    {
        do
        {
            var batch = new List<Pending>();
            try
            {
                using (await LockAsync(CancellationToken.None).ConfigureAwait(false))
                {
                    while (batch.Count < MaxBatch && _pending.TryDequeue(out var next)) batch.Add(next);
                    using var stream = OpenForWrite();
                    Write(stream, [.. batch.Select(p => p.Entry)]);
                }
                foreach (var p in batch) p.Done.SetResult();
            }
            catch (Exception ex)
            {
                // Without the lock nothing was taken, and everything waiting has waited as long.
                if (batch.Count == 0)
                    while (_pending.TryDequeue(out var next)) batch.Add(next);
                foreach (var p in batch) p.Done.TrySetException(ex);
            }
            // Lets a writer in another process take the lock.
            await Task.Delay(2).ConfigureAwait(false);
            Interlocked.Exchange(ref _writing, 0);
        }
        while (!_pending.IsEmpty && Interlocked.CompareExchange(ref _writing, 1, 0) == 0);
    }

    // Unbuffered, so that nothing is left to be written again when a failed stream is closed.
    private FileStream OpenForWrite() =>
        Open(FilePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read, bufferSize: 0);

    /// <summary>All the entries, or none of them. The caller holds the lock.</summary>
    private void Write(FileStream stream, IReadOnlyList<AuditEntry> entries)
    {
        var (seq, prev) = Tail(stream);
        var recorded = ReadHead();
        // Writing a new head over a missing one would hide lines cut from the end.
        if (recorded is null && seq > 0)
            throw new AuditException("The audit head record is missing. Run `docent verify-audit`.");
        if (recorded is { } head && (seq < head.Seq || (seq == head.Seq && prev != head.Hash)))
            throw new AuditException("The audit log is shorter than or differs from its head record. Run `docent verify-audit`.");

        var lines = new MemoryStream();
        foreach (var entry in entries)
        {
            var body = Body(++seq, prev, entry);
            prev = Hash(body);
            lines.Write(body, 0, body.Length - 1);
            lines.Write(Encoding.ASCII.GetBytes($"{HashMarker}{prev}\"}}\n"));
        }

        var before = stream.Length;
        try
        {
            stream.Seek(before, SeekOrigin.Begin);
            stream.Write(lines.GetBuffer(), 0, (int)lines.Length);
            BeforeFlush?.Invoke();
            stream.Flush(flushToDisk: true);
            WriteHead(seq, prev);
        }
        catch
        {
            // A full disk leaves part of a line, which would stop every later write. Lines that were written
            // whole go too: their callers are told they were not recorded.
            try
            {
                stream.SetLength(before);
                stream.Flush(flushToDisk: true);
            }
            catch (IOException) { } // `docent repair-audit` removes what is left
            throw;
        }
    }

    /// <summary>
    /// Removes an incomplete last line, keeps its bytes beside the log and records that in the log. It does so
    /// only when every whole line and the head record check out, and the piece is the start of the next entry:
    /// what an interrupted write leaves. The head is written after its line is on disk, so it never covers one.
    /// </summary>
    public static async Task<AuditVerification> RepairAsync(string path, string client, CancellationToken ct)
    {
        var log = new AuditLog(path);
        if (!File.Exists(log.FilePath)) return new(false, 0, Genesis, "No audit log at this path.");
        using var gate = await log.LockAsync(ct).ConfigureAwait(false);
        using var stream = log.OpenForWrite();

        var length = stream.Length;
        var cut = length;
        var buffer = new byte[64 * 1024];
        while (cut > 0)
        {
            var take = (int)Math.Min(buffer.Length, cut);
            stream.Seek(cut - take, SeekOrigin.Begin);
            stream.ReadExactly(buffer, 0, take);
            var newline = buffer.AsSpan(0, take).LastIndexOf((byte)'\n');
            cut -= take - (newline + 1);
            if (newline >= 0) break;
        }

        var whole = log.VerifyPrefix(cut, log.TryReadHead());
        if (cut == length) return whole with { Message = whole.Ok ? "Nothing to repair. " + whole.Message : whole.Message };
        if (!whole.Ok) return whole with { Message = "Not repaired: " + whole.Message };
        if (length - cut > 16_000_000) return whole with { Ok = false, Message = "Not repaired: the last piece is too long to be one entry." };

        var tail = new byte[length - cut];
        stream.Seek(cut, SeekOrigin.Begin);
        stream.ReadExactly(tail);
        var expected = Encoding.ASCII.GetBytes($"{{\"seq\":{whole.Entries + 1},\"time\":\"");
        var written = tail.AsSpan().TrimEnd((byte)0); // a power cut can leave zeros
        var shared = Math.Min(written.Length, expected.Length);
        if (!written[..shared].SequenceEqual(expected.AsSpan(0, shared)))
            return whole with { Ok = false, Message = "Not repaired: the last piece is not the start of the next entry, so it was not left by an interrupted write." };

        var kept = $"{log.FilePath}.removed-{whole.Entries + 1}-{DateTime.UtcNow:yyyyMMddHHmmssfff}";
        using (var copy = Open(kept, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            copy.Write(tail);
            copy.Flush(flushToDisk: true);
        }

        var note = new AuditEntry(DateTimeOffset.UtcNow, client,
            $"-- repair-audit: removed an incomplete last line of {tail.Length} bytes, sha256 {Hash(tail)}, kept in {Path.GetFileName(kept)}",
            true, null, [], 0, 0) { Phase = "repair" };
        stream.SetLength(cut);
        try { log.Write(stream, [note]); }
        catch
        {
            // Not recorded, so not repaired.
            stream.Seek(cut, SeekOrigin.Begin);
            stream.Write(tail);
            stream.Flush(flushToDisk: true);
            throw;
        }
        var after = log.VerifyPrefix(stream.Length, log.TryReadHead());
        return after with { Message = $"Repaired: removed {tail.Length} bytes of an incomplete line, kept in {kept}. {after.Message}" };
    }

    /// <summary>Creates the file if needed and checks the whole chain.</summary>
    public async Task<AuditVerification> OpenAndVerifyAsync(CancellationToken ct)
    {
        Snapshot seen;
        using (await LockAsync(ct).ConfigureAwait(false))
        {
            using (Open(FilePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read)) { }
            seen = Look();
        }
        return Verify(seen);
    }

    public static async Task<AuditVerification> VerifyAsync(string path, CancellationToken ct)
    {
        var log = new AuditLog(path);
        if (!File.Exists(log.FilePath) && !File.Exists(log.HeadPath))
            return new(false, 0, Genesis, "No audit log at this path.");
        return log.Verify(await log.LookAsync(ct).ConfigureAwait(false));
    }

    /// <summary>
    /// The check and every line of the file, from one look, so the two agree. Lines are handed over as
    /// written, including any that fail the check. The lock is not held while the file is read.
    /// </summary>
    internal static async Task<AuditVerification> ReadAsync(string path, Action<string> line, CancellationToken ct)
    {
        var log = new AuditLog(path);
        var seen = await log.LookAsync(ct).ConfigureAwait(false);
        var result = log.Verify(seen);
        if (seen.Length is not { } length || !File.Exists(log.FilePath)) return result;
        using var reader = new StreamReader(new Prefix(log.OpenForRead(), length), Encoding.UTF8);
        while (reader.ReadLine() is { } text)
        {
            ct.ThrowIfCancellationRequested();
            line(text);
        }
        return result;
    }

    /// <summary>
    /// How long the log is and what its head says, at one moment. The file is only appended to, apart from
    /// pieces of failed writes past that length, so what is before it can be read without the lock.
    /// </summary>
    private sealed record Snapshot(long? Length, (long Seq, string Hash)? Head, string? HeadError);

    private Snapshot Look()
    {
        var file = new FileInfo(FilePath);
        long? length = file.Exists ? file.Length : null;
        var (head, error) = TryReadHead();
        return new(length, head, error);
    }

    private async Task<Snapshot> LookAsync(CancellationToken ct)
    {
        IDisposable? gate = null;
        // A reader without write access cannot lock; look anyway.
        try { gate = await LockAsync(ct).ConfigureAwait(false); }
        catch (UnauthorizedAccessException) { }
        using (gate) return Look();
    }

    private ((long Seq, string Hash)? Head, string? Error) TryReadHead()
    {
        try { return (ReadHead(), null); }
        catch (AuditException ex) { return (null, ex.Message); }
    }

    private FileStream OpenForRead() => new(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);

    private AuditVerification Verify(Snapshot seen) => VerifyPrefix(seen.Length, (seen.Head, seen.HeadError));

    /// <summary>Checks the first <paramref name="length"/> bytes against the head. Null means there is no file.</summary>
    private AuditVerification VerifyPrefix(long? length, ((long Seq, string Hash)? Head, string? Error) record)
    {
        if (record.Error is { } unreadable) return new(false, 0, Genesis, unreadable);
        var head = record.Head;

        long seq = 0;
        var prev = Genesis;
        AuditVerification Bad(string why) => new(false, seq, prev, why);

        if (length is not { } size) return Bad("TRUNCATED: the log file is missing but its head record exists.");
        using var stream = OpenForRead();
        if (size > 0)
        {
            stream.Seek(size - 1, SeekOrigin.Begin);
            if (stream.ReadByte() != '\n')
                return Bad("TRUNCATED: the last line is incomplete. If a write was interrupted (a full disk, a killed "
                    + "process), run `docent repair-audit` on this log.");
            stream.Seek(0, SeekOrigin.Begin);
        }
        using var source = new Prefix(stream, size);
        // One reused buffer: a long log is checked without a string per line.
        var buffer = new byte[64 * 1024];
        int start = 0, end = 0;
        while (true)
        {
            var newline = buffer.AsSpan(start, end - start).IndexOf((byte)'\n');
            if (newline < 0)
            {
                if (start > 0)
                {
                    buffer.AsSpan(start, end - start).CopyTo(buffer);
                    end -= start;
                    start = 0;
                }
                if (end == buffer.Length) Array.Resize(ref buffer, buffer.Length * 2);
                var read = source.Read(buffer, end, buffer.Length - end);
                if (read > 0)
                {
                    end += read;
                    continue;
                }
                if (end == 0) break;
                newline = end; // bytes after the last newline are still checked
            }
            var line = buffer.AsMemory(start, newline);
            start = Math.Min(start + newline + 1, end);
            if (!Utf8.IsValid(line.Span)) return Bad($"TAMPERED: line {seq + 1} is not valid UTF-8.");
            if (Parse(line) is not { } p) return Bad($"TAMPERED: line {seq + 1} does not match its hash.");
            if (p.Seq != seq + 1 || p.Prev != prev) return Bad($"TAMPERED: chain broken at line {seq + 1} (removed, added or reordered).");
            seq = p.Seq;
            prev = p.Hash;
            if (head is { } h && h.Seq == seq && h.Hash != prev) return Bad($"TAMPERED: line {seq} differs from the head record.");
        }

        if (head is null)
            return seq == 0
                ? new(true, 0, prev, "OK: empty log.")
                : Bad("UNVERIFIABLE: the head record is missing, so removal of lines from the end cannot be ruled out.");
        if (seq < head.Value.Seq) return Bad($"TRUNCATED: head record expects {head.Value.Seq} entries, found {seq}.");
        return new(true, seq, prev, $"OK: {seq} entries, chain intact. Head hash {prev}");
    }

    /// <summary>One line without its '\n'. The bytes are restored before this returns.</summary>
    private static (long Seq, string Prev, string Hash)? Parse(Memory<byte> line)
    {
        var bytes = line.Span;
        if (bytes.Length <= SuffixLength || !Utf8.IsValid(bytes)) return null;
        var cut = bytes.Length - SuffixLength;
        var suffix = bytes[cut..];
        if (!suffix.StartsWith(HashMarkerBytes) || !suffix.EndsWith("\"}"u8)) return null;
        var claimed = suffix.Slice(HashMarkerBytes.Length, 64);

        // The hashed body is the line up to the marker, closed with '}'.
        var saved = bytes[cut];
        bytes[cut] = (byte)'}';
        try
        {
            Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
            Span<byte> hex = stackalloc byte[64];
            SHA256.HashData(bytes[..(cut + 1)], digest);
            Convert.TryToHexStringLower(digest, hex, out _);
            if (!claimed.SequenceEqual(hex)) return null;
            using var doc = JsonDocument.Parse(line[..(cut + 1)]);
            return (doc.RootElement.GetProperty("seq").GetInt64(), doc.RootElement.GetProperty("prev").GetString()!,
                Encoding.ASCII.GetString(hex));
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return null;
        }
        finally
        {
            bytes[cut] = saved;
        }
    }

    private static (long Seq, string Hash) Tail(FileStream stream)
    {
        var length = stream.Length;
        if (length == 0) return (0, Genesis);
        for (var size = 4096L; ; size *= 4)
        {
            var take = (int)Math.Min(size, length);
            var buffer = new byte[take];
            stream.Seek(length - take, SeekOrigin.Begin);
            stream.ReadExactly(buffer);
            if (buffer[^1] != '\n')
                throw new AuditException("The audit log ends with an incomplete line. Run `docent repair-audit` on it.");
            var start = buffer.AsSpan(0, take - 1).LastIndexOf((byte)'\n');
            if (start < 0 && take < length) continue;
            return Parse(buffer.AsMemory(start + 1, take - start - 2)) is { } p
                ? (p.Seq, p.Hash)
                : throw new AuditException("The last audit line does not match its hash. Run `docent verify-audit`.");
        }
    }

    private static byte[] Body(long seq, string prev, AuditEntry e)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteNumber("seq", seq);
            w.WriteString("time", e.Time.ToUniversalTime().ToString("O"));
            w.WriteString("client", e.Client);
            w.WriteString("sql", e.Sql);
            w.WriteBoolean("allowed", e.Allowed);
            w.WriteString("reason", e.Reason);
            w.WriteStartArray("tables");
            foreach (var t in e.Tables) w.WriteStringValue(t);
            w.WriteEndArray();
            w.WriteNumber("rows", e.Rows);
            w.WriteNumber("duration_ms", e.DurationMs);
            // Written only when set, so other entries look as they always have.
            if (e.Phase is not null) w.WriteString("phase", e.Phase);
            if (e.Call is not null) w.WriteString("call", e.Call);
            w.WriteString("prev", prev);
            w.WriteEndObject();
        }
        return buffer.WrittenSpan.ToArray();
    }

    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private (long Seq, string Hash)? ReadHead()
    {
        if (!File.Exists(HeadPath)) return null;
        var parts = File.ReadAllText(HeadPath).Trim().Split(' ');
        return parts is [var s, var h] && long.TryParse(s, out var seq) && h.Length == 64
            ? (seq, h)
            : throw new AuditException("TAMPERED: the audit head record is unreadable.");
    }

    private void WriteHead(long seq, string hash)
    {
        var temp = HeadPath + ".tmp";
        using (var s = Open(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            s.Write(Encoding.ASCII.GetBytes($"{seq} {hash}\n"));
            s.Flush(flushToDisk: true);
        }
        File.Move(temp, HeadPath, overwrite: true);
    }

    private async Task<FileStream> LockAsync(CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        var deadline = Environment.TickCount64 + 10_000;
        while (true)
        {
            try { return Open(LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (Environment.TickCount64 < deadline)
            {
                await Task.Delay(Random.Shared.Next(1, 6), ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Files are readable and writable by the current user only.</summary>
    internal static FileStream Open(string file, FileMode mode, FileAccess access, FileShare share, int bufferSize = 4096)
    {
        var options = new FileStreamOptions { Mode = mode, Access = access, Share = share, BufferSize = bufferSize };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            var stream = new FileStream(file, options);
            File.SetUnixFileMode(stream.SafeFileHandle, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            return stream;
        }
        var existed = File.Exists(file);
        var result = new FileStream(file, options);
        if (!existed)
        {
            var acl = new FileSecurity();
            acl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            acl.AddAccessRule(new FileSystemAccessRule(
                WindowsIdentity.GetCurrent().User!, FileSystemRights.FullControl, AccessControlType.Allow));
            new FileInfo(file).SetAccessControl(acl);
        }
        return result;
    }

    /// <summary>The first bytes of a stream that may still be growing.</summary>
    private sealed class Prefix(Stream inner, long length) : Stream
    {
        private long _left = length;

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = inner.Read(buffer, offset, (int)Math.Min(count, _left));
            _left -= read;
            return read;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
        }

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
}
