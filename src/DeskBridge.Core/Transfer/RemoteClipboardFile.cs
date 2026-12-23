using DeskBridge.Core.Agent;
using DeskBridge.Core.Control;
using DeskBridge.Core.Localization;

namespace DeskBridge.Core.Transfer;

/// <summary>
/// A file copied on another machine, read from it while it is pasted here. It asks for a few pieces ahead (the network
/// is not idle while Explorer writes), never holds more than those in memory, and if the connection is lost it goes on
/// where it was once the machines are connected again, unless that takes longer than <see cref="ReconnectWithin"/>.
/// </summary>
/// <param name="connect">A session with the machine that has the file.</param>
public sealed class RemoteClipboardFile(Guid offer, int file, long size, Func<CancellationToken, Task<PeerLink>> connect) : Stream
{
    /// <summary>Small enough not to delay the keyboard and mouse, which travel on the same connection.</summary>
    public const int ChunkBytes = 256 * 1024;

    private const int Ahead = 3;
    private const int ErrorReadFault = unchecked((int)0x8007001E);
    private const int ErrorConnectionLost = unchecked((int)0x80070040);

    public TimeSpan ReconnectWithin { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>A reply that takes this long is taken as a lost connection.</summary>
    public TimeSpan ReplyWithin { get; init; } = TimeSpan.FromSeconds(30);

    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _linkLock = new(1, 1);
    private readonly Queue<(long Offset, Task<byte[]> Data)> _ahead = new();
    private PeerLink? _link;
    private byte[] _chunk = [];
    private long _chunkOffset;
    private long _length = -1;
    private bool _disposed;

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;

    /// <summary>What was announced, until the first piece arrives with the size the file has now.</summary>
    public override long Length => Interlocked.Read(ref _length) is >= 0 and var known ? known : size;

    public override long Position { get; set; }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (buffer.Length == 0 || (Interlocked.Read(ref _length) is >= 0 and var end && Position >= end))
            return 0;
        if (Position < _chunkOffset || Position >= _chunkOffset + _chunk.Length)
            NextChunk();
        int from = (int)(Position - _chunkOffset);
        int count = Math.Min(buffer.Length, _chunk.Length - from);
        if (count <= 0)
            return 0;
        _chunk.AsSpan(from, count).CopyTo(buffer);
        Position += count;
        return count;
    }

    private void NextChunk()
    {
        bool following = _chunk.Length > 0 && Position == _chunkOffset + _chunk.Length;
        if (_ahead.Count == 0 || _ahead.Peek().Offset != Position)
        {
            _ahead.Clear();
            _ahead.Enqueue((Position, FetchAsync(Position)));
        }
        // Not for the very first piece: Explorer opens some files only to look at how they start.
        if (following)
        {
            for (long next = _ahead.Last().Offset + ChunkBytes; _ahead.Count <= Ahead && next < Length; next += ChunkBytes)
                _ahead.Enqueue((next, FetchAsync(next)));
        }
        var (offset, data) = _ahead.Dequeue();
        _chunk = data.GetAwaiter().GetResult();
        _chunkOffset = offset;
    }

    private async Task<byte[]> FetchAsync(long offset)
    {
        var request = new ClipboardFilesReadMessage(offer, file, offset, ChunkBytes);
        long lostAt = 0;
        while (true)
        {
            PeerLink? link = null;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                timeout.CancelAfter(ReplyWithin);
                link = await LinkAsync(timeout.Token).ConfigureAwait(false);
                var reply = await link.RequestAsync(request, timeout.Token).ConfigureAwait(false);
                return Check(offset, reply);
            }
            catch (Exception ex) when (ex is ControlException or OperationCanceledException && !_stop.IsCancellationRequested)
            {
                await DropAsync(link).ConfigureAwait(false);
                if (lostAt == 0)
                    lostAt = Environment.TickCount64;
                if (Environment.TickCount64 - lostAt >= ReconnectWithin.TotalMilliseconds)
                    throw new IOException(ex is ControlException ? ex.Message : L.T("The other machine does not answer."), ErrorConnectionLost);
            }
            await Task.Delay(500, _stop.Token).ConfigureAwait(false);
        }
    }

    private byte[] Check(long offset, ControlMessage reply)
    {
        if (reply is ErrorMessage error)
            throw new IOException(error.Message, ErrorReadFault);
        if (reply is not ClipboardFilesDataMessage data || data.Length < 0)
            throw new IOException(L.T("Invalid file transfer."), ErrorReadFault);
        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(data.DataBase64);
        }
        catch (FormatException)
        {
            throw new IOException(L.T("Invalid file transfer."), ErrorReadFault);
        }
        long before = Interlocked.CompareExchange(ref _length, data.Length, -1);
        if (before >= 0 && before != data.Length)
            throw new IOException(L.T("The file changed while it was being pasted."), ErrorReadFault);
        if (bytes.Length != Math.Clamp(data.Length - offset, 0, ChunkBytes))
            throw new IOException(L.T("The file arrived incomplete."), ErrorReadFault);
        return bytes;
    }

    private async Task<PeerLink> LinkAsync(CancellationToken ct)
    {
        await _linkLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_link is { Session.IsOpen: true } open)
                return open;
            return _link = await connect(ct).ConfigureAwait(false);
        }
        finally
        {
            _linkLock.Release();
        }
    }

    /// <summary>Forgets a session that failed, so the next attempt looks for another.</summary>
    private async Task DropAsync(PeerLink? link)
    {
        if (link is null || Interlocked.CompareExchange(ref _link, null, link) != link)
            return;
        await link.DisposeAsync().ConfigureAwait(false);
    }

    protected override void Dispose(bool disposing)
    {
        if (!_disposed)
        {
            _disposed = true;
            _stop.Cancel();
            if (Interlocked.Exchange(ref _link, null) is { } link)
                _ = link.DisposeAsync().AsTask();
        }
        base.Dispose(disposing);
    }

    public override long Seek(long offset, SeekOrigin origin) => Position = origin switch
    {
        SeekOrigin.Begin => offset,
        SeekOrigin.Current => Position + offset,
        _ => Length + offset,
    };

    public override void Flush()
    {
    }

    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    /// <summary>
    /// The files another machine offers, with the names they may have here: each part of a path loses what Windows does
    /// not allow, so none can leave the folder where they are pasted. Their place in the offer goes with them (some may
    /// be dropped). Null when the offer is not acceptable.
    /// </summary>
    public static IReadOnlyList<(int Index, ClipboardFile File)>? Clean(IReadOnlyList<ClipboardFile>? offered)
    {
        if (offered is null || offered.Count > CopiedFiles.MaxFiles)
            return null;
        var clean = new List<(int, ClipboardFile)>(offered.Count);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < offered.Count; i++)
        {
            if (offered[i] is not { Path: { } sent, Size: >= 0 } f)
                return null;
            var parts = sent.Split('\\', '/').Where(p => p.Length > 0).Select(SafePart).ToArray();
            var path = string.Join('\\', parts);
            if (parts.Length == 0 || path.Length > CopiedFiles.MaxPath)
                continue;
            if (!used.Add(path))
            {
                if (f.Folder)
                    continue; // the same folder: what both contain goes together
                var stem = path[..^Path.GetExtension(parts[^1]).Length];
                int n = 2;
                while (!used.Add(path = $"{stem} ({n}){Path.GetExtension(parts[^1])}"))
                    n++;
                if (path.Length > CopiedFiles.MaxPath)
                    continue;
            }
            clean.Add((i, f with { Path = path, Size = f.Folder ? 0 : f.Size }));
        }
        return clean;
    }

    private static string SafePart(string part)
    {
        var name = FileReceiver.SafeName(part);
        var stem = name.Split('.')[0].TrimEnd().ToUpperInvariant();
        // Devices for Windows, whatever the extension.
        return stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$"
               || (stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && (char.IsDigit(stem[3]) || stem[3] is '¹' or '²' or '³'))
            ? "_" + name
            : name;
    }
}
