using System.Buffers;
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
/// exposes lines removed from the end. Writers in any process take "&lt;file&gt;.lock".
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

    public async Task AppendAsync(AuditEntry entry, CancellationToken ct)
    {
        using var gate = await LockAsync(ct).ConfigureAwait(false);
        using var stream = Open(FilePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);

        var (seq, prev) = Tail(stream);
        var recorded = ReadHead();
        // Writing a new head over a missing one would hide lines cut from the end.
        if (recorded is null && seq > 0)
            throw new AuditException("The audit head record is missing. Run `docent verify-audit`.");
        if (recorded is { } head && (seq < head.Seq || (seq == head.Seq && prev != head.Hash)))
            throw new AuditException("The audit log is shorter than or differs from its head record. Run `docent verify-audit`.");

        var body = Body(seq + 1, prev, entry);
        var hash = Hash(body);
        var line = new byte[body.Length - 1 + SuffixLength + 1];
        body.AsSpan(0, body.Length - 1).CopyTo(line);
        Encoding.ASCII.GetBytes($"{HashMarker}{hash}\"}}\n", line.AsSpan(body.Length - 1));

        stream.Seek(0, SeekOrigin.End);
        stream.Write(line);
        stream.Flush(flushToDisk: true);
        WriteHead(seq + 1, hash);
    }

    /// <summary>Creates the file if needed and checks the whole chain.</summary>
    public async Task<AuditVerification> OpenAndVerifyAsync(CancellationToken ct)
    {
        using var gate = await LockAsync(ct).ConfigureAwait(false);
        using (Open(FilePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read)) { }
        return VerifyUnlocked();
    }

    public static async Task<AuditVerification> VerifyAsync(string path, CancellationToken ct)
    {
        var log = new AuditLog(path);
        if (!File.Exists(log.FilePath) && !File.Exists(log.HeadPath))
            return new(false, 0, Genesis, "No audit log at this path.");
        IDisposable? gate = null;
        // A reader without write access cannot lock; verify anyway.
        try { gate = await log.LockAsync(ct).ConfigureAwait(false); }
        catch (UnauthorizedAccessException) { }
        using (gate) return log.VerifyUnlocked();
    }

    /// <summary>
    /// The check and every line of the file, from one locked look, so the two agree. Lines are handed
    /// over as written, including any that fail the check.
    /// </summary>
    internal static async Task<AuditVerification> ReadAsync(string path, Action<string> line, CancellationToken ct)
    {
        var log = new AuditLog(path);
        IDisposable? gate = null;
        try { gate = await log.LockAsync(ct).ConfigureAwait(false); }
        catch (UnauthorizedAccessException) { }
        using (gate)
        {
            var result = log.VerifyUnlocked();
            if (!File.Exists(log.FilePath)) return result;
            using var reader = new StreamReader(
                new FileStream(log.FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite), Encoding.UTF8);
            while (reader.ReadLine() is { } text) line(text);
            return result;
        }
    }

    private AuditVerification VerifyUnlocked()
    {
        (long Seq, string Hash)? head;
        try { head = ReadHead(); }
        catch (AuditException ex) { return new(false, 0, Genesis, ex.Message); }

        long seq = 0;
        var prev = Genesis;
        AuditVerification Bad(string why) => new(false, seq, prev, why);

        if (!File.Exists(FilePath)) return Bad("TRUNCATED: the log file is missing but its head record exists.");
        using var stream = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (stream.Length > 0)
        {
            stream.Seek(-1, SeekOrigin.End);
            if (stream.ReadByte() != '\n') return Bad("TRUNCATED: the last line is incomplete.");
            stream.Seek(0, SeekOrigin.Begin);
        }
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
                var read = stream.Read(buffer, end, buffer.Length - end);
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
                throw new AuditException("The audit log ends with an incomplete line. Run `docent verify-audit`.");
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
                await Task.Delay(Random.Shared.Next(2, 15), ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Files are readable and writable by the current user only.</summary>
    internal static FileStream Open(string file, FileMode mode, FileAccess access, FileShare share)
    {
        var options = new FileStreamOptions { Mode = mode, Access = access, Share = share };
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
}
