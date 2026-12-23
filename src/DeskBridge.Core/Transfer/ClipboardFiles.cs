using DeskBridge.Core.Control;
using DeskBridge.Core.Localization;

namespace DeskBridge.Core.Transfer;

/// <summary>What was copied on this machine: its files and folders, with everything inside.</summary>
/// <param name="Files">What the other machines are told.</param>
/// <param name="Paths">Where each one of <paramref name="Files"/> is here; never sent.</param>
/// <param name="LeftOut">How many could not be included (no permission, a path too long, a link to another folder...).</param>
public sealed record CopiedFiles(IReadOnlyList<ClipboardFile> Files, IReadOnlyList<string> Paths, int LeftOut)
{
    /// <summary>More than this are not offered: every machine would get the whole list at each copy.</summary>
    public const int MaxFiles = 10_000;

    /// <summary>The longest relative path Windows can paste (a FILEDESCRIPTORW holds 260 characters, one of them the final NUL).</summary>
    public const int MaxPath = 259;

    public long TotalSize => Files.Sum(f => f.Size);

    /// <summary>Lists what was copied, going into folders. Null when there are more than <see cref="MaxFiles"/>.</summary>
    public static CopiedFiles? List(IReadOnlyList<string> copied, CancellationToken ct = default)
    {
        var files = new List<ClipboardFile>();
        var paths = new List<string>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int leftOut = 0;

        bool Add(FileSystemInfo item, string relative, bool top)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (relative.Length > MaxPath || !item.Exists)
                {
                    leftOut++;
                    return true;
                }
                if (item is FileInfo file)
                {
                    files.Add(new ClipboardFile(relative, file.Length, false, file.LastWriteTimeUtc));
                    paths.Add(file.FullName);
                    return files.Count <= MaxFiles;
                }
                // A link to another folder may lead back here, for ever.
                if (!top && item.Attributes.HasFlag(FileAttributes.ReparsePoint) && item.LinkTarget is not null)
                {
                    leftOut++;
                    return true;
                }
                files.Add(new ClipboardFile(relative, 0, true, item.LastWriteTimeUtc));
                paths.Add(item.FullName);
                if (files.Count > MaxFiles)
                    return false;
                foreach (var child in ((DirectoryInfo)item).EnumerateFileSystemInfos())
                {
                    if (!Add(child, relative + '\\' + child.Name, top: false))
                        return false;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                leftOut++;
            }
            return true;
        }

        foreach (var path in copied)
        {
            FileSystemInfo item = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
            var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
            if (name.Length == 0)
            {
                leftOut++; // a whole drive
                continue;
            }
            // Files of different folders (a search's results) may have the same name.
            var unique = name;
            for (int i = 2; !names.Add(unique); i++)
                unique = $"{Path.GetFileNameWithoutExtension(name)} ({i}){Path.GetExtension(name)}";
            if (!Add(item, unique, top: true))
                return null;
        }
        return new CopiedFiles(files, paths, leftOut);
    }
}

/// <summary>
/// Gives the other machines the contents of the files copied here, when they paste them. They can only name a file by
/// its place in an offer, which only the machines it was sent to know: never by path. Copying something else ends the
/// offer, except for a machine that was already pasting it: as with Remote Desktop, that paste can finish.
/// </summary>
public sealed class ClipboardFilesSource : IDisposable
{
    /// <summary>The most that is given in one reply.</summary>
    public const int MaxCount = 1 << 20;

    /// <summary>A file nobody has asked for since this long is closed (a cancelled paste says nothing).</summary>
    public TimeSpan CloseAfter { get; init; } = TimeSpan.FromSeconds(45);

    /// <summary>
    /// A replaced offer ends for a machine that has read nothing from it for this long: its paste is over. Not sooner,
    /// as Explorer may be asking whether to replace a file.
    /// </summary>
    public TimeSpan PasteOverAfter { get; init; } = TimeSpan.FromMinutes(2);

    private sealed class OpenFile(Microsoft.Win32.SafeHandles.SafeFileHandle handle, long length)
    {
        public Microsoft.Win32.SafeHandles.SafeFileHandle Handle { get; } = handle;
        public long Length { get; } = length;
        public long LastUse { get; set; }
    }

    private readonly object _gate = new();
    private readonly Dictionary<(string From, Guid Offer, int File), OpenFile> _open = [];
    private readonly Timer _closer;
    private (Guid Id, CopiedFiles Copied)? _current;

    /// <summary>Offers no longer in place that some machine was pasting then.</summary>
    private readonly Dictionary<Guid, CopiedFiles> _replaced = [];

    /// <summary>When each machine last read something from each offer.</summary>
    private readonly Dictionary<(Guid Offer, string From), long> _lastRead = [];

    public ClipboardFilesSource() => _closer = new Timer(_ => CloseIdle());

    public static string Gone => L.T("Those files are no longer on the clipboard of the machine they were copied on.");

    /// <summary>The offer in place, if any.</summary>
    public Guid? Current
    {
        get
        {
            lock (_gate)
                return _current?.Id;
        }
    }

    /// <summary>Offers these files, instead of any others before; the message is for the other machines.</summary>
    public ClipboardFilesMessage Offer(CopiedFiles copied)
    {
        var id = Guid.NewGuid();
        lock (_gate)
        {
            Replace();
            _current = (id, copied);
        }
        return new ClipboardFilesMessage(id, copied.Files);
    }

    /// <summary>
    /// Nothing is offered any more (a paste going on can finish). The message tells the other machines so; null when
    /// nothing was offered.
    /// </summary>
    public ClipboardFilesMessage? Withdraw()
    {
        lock (_gate)
        {
            if (_current is not { } current)
                return null;
            Replace();
            return new ClipboardFilesMessage(current.Id, []);
        }
    }

    /// <summary>Like <see cref="Withdraw"/>, cutting any paste going on: files are no longer shared from here.</summary>
    public ClipboardFilesMessage? Stop()
    {
        lock (_gate)
        {
            var gone = Withdraw();
            _replaced.Clear();
            _lastRead.Clear();
            foreach (var file in _open.Values)
                file.Handle.Dispose();
            _open.Clear();
            return gone;
        }
    }

    private void Replace()
    {
        if (_current is { } old && _lastRead.Keys.Any(k => k.Offer == old.Id && Pasting(k.Offer, k.From)))
        {
            _replaced[old.Id] = old.Copied;
            _closer.Change(CloseAfter / 2, CloseAfter / 2);
        }
        _current = null;
    }

    private bool Pasting(Guid offer, string from) =>
        _lastRead.TryGetValue((offer, from), out var last) && Environment.TickCount64 - last <= PasteOverAfter.TotalMilliseconds;

    public async Task<ControlMessage> ReadAsync(string from, ClipboardFilesReadMessage m, CancellationToken ct = default)
    {
        if (m.Offset < 0 || m.Count is <= 0 or > MaxCount)
            return new ErrorMessage(L.T("Invalid file transfer."));
        try
        {
            if (Open(from, m) is not { } file)
                return new ErrorMessage(Gone);
            var buffer = new byte[Math.Clamp(file.Length - m.Offset, 0, m.Count)];
            int total = 0;
            while (total < buffer.Length)
            {
                int read = await RandomAccess.ReadAsync(file.Handle, buffer.AsMemory(total), m.Offset + total, ct);
                if (read == 0)
                    return new ErrorMessage(L.T("The file changed while it was being pasted."));
                total += read;
            }
            return new ClipboardFilesDataMessage(Convert.ToBase64String(buffer), file.Length);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            return new ErrorMessage(ex.Message);
        }
    }

    private OpenFile? Open(string from, ClipboardFilesReadMessage m)
    {
        var key = (from, m.Offer, m.File);
        lock (_gate)
        {
            var copied = _current is { } current && current.Id == m.Offer ? current.Copied
                : Pasting(m.Offer, from) ? _replaced.GetValueOrDefault(m.Offer)
                : null;
            if (copied is null || m.File < 0 || m.File >= copied.Files.Count || copied.Files[m.File].Folder)
                return null;
            if (!_open.TryGetValue(key, out var file))
            {
                // Like Explorer, whoever is using the file can go on doing so.
                var handle = File.OpenHandle(copied.Paths[m.File], FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete, FileOptions.Asynchronous | FileOptions.SequentialScan);
                _open[key] = file = new OpenFile(handle, RandomAccess.GetLength(handle));
                _closer.Change(CloseAfter / 2, CloseAfter / 2);
            }
            file.LastUse = _lastRead[(m.Offer, from)] = Environment.TickCount64;
            return file;
        }
    }

    private void CloseIdle()
    {
        lock (_gate)
        {
            foreach (var (key, file) in _open.Where(f => Environment.TickCount64 - f.Value.LastUse > CloseAfter.TotalMilliseconds).ToList())
            {
                file.Handle.Dispose();
                _open.Remove(key);
            }
            foreach (var key in _lastRead.Keys.Where(k => !Pasting(k.Offer, k.From)).ToList())
                _lastRead.Remove(key);
            foreach (var offer in _replaced.Keys.Where(id => !_lastRead.Keys.Any(k => k.Offer == id)).ToList())
                _replaced.Remove(offer);
            if (_open.Count == 0 && _replaced.Count == 0)
                _closer.Change(Timeout.Infinite, Timeout.Infinite);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            Stop();
            _closer.Dispose();
        }
    }
}
