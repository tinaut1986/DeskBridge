using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Runtime.Versioning;
using System.Text;

namespace DeskBridge.Platform.Windows.Clipboard;

/// <summary>A file (or folder) of another machine, offered on this PC's clipboard.</summary>
/// <param name="Path">Relative to the folder it is pasted in, with backslashes; a folder comes before what it contains.</param>
/// <param name="Id">Whatever the owner needs to find it again.</param>
public sealed record VirtualFile(string Path, bool IsFolder, long Size, DateTime ModifiedUtc, int Id);

/// <summary>
/// What Windows asks for when such files are pasted: their names and sizes (<c>FileGroupDescriptorW</c>), and then
/// the contents of each one (<c>FileContents</c>) as a stream, read while Explorer writes it where the user pasted.
/// Remote Desktop pastes files this way too.
/// </summary>
[SupportedOSPlatform("windows")]
[ComVisible(true)]
[ClassInterface(ClassInterfaceType.None)]
public sealed class VirtualFileDataObject : IDataObject, IDataObjectAsyncCapability, IDisposable
{
    /// <summary>The longest relative path that fits in a FILEDESCRIPTORW (260 characters with the final NUL).</summary>
    public const int MaxPath = 259;

    private const int DescriptorBytes = 592;
    private const int DvEFormatEtc = unchecked((int)0x80040064);
    private const int DvELIndex = unchecked((int)0x80040068);
    private const int ENotImpl = unchecked((int)0x80004001);
    private const int OleEAdviseNotSupported = unchecked((int)0x80040003);

    private static readonly short Descriptor = Format("FileGroupDescriptorW");
    private static readonly short Contents = Format("FileContents");
    private static readonly short DropEffect = Format("Preferred DropEffect");

    private readonly IReadOnlyList<VirtualFile> _files;
    private readonly Func<VirtualFile, Stream> _open;
    private readonly Action<VirtualFile, Exception>? _failed;
    private long _lastUse = Environment.TickCount64;
    private volatile bool _disposed;
    private int _inOperation;

    public VirtualFileDataObject(IReadOnlyList<VirtualFile> files, Func<VirtualFile, Stream> open, Action<VirtualFile, Exception>? failed = null)
    {
        _files = files;
        _open = open;
        _failed = failed;
    }

    /// <summary>How long since anything was read from it.</summary>
    public TimeSpan IdleFor => TimeSpan.FromMilliseconds(Environment.TickCount64 - Interlocked.Read(ref _lastUse));

    internal bool Disposed => _disposed;

    internal void Used() => Interlocked.Exchange(ref _lastUse, Environment.TickCount64);

    internal void Failed(VirtualFile file, Exception error) => _failed?.Invoke(file, error);

    public void Dispose() => _disposed = true;

    private static short Format(string name) => unchecked((short)RegisterClipboardFormat(name));

    // ------------------------------------------------------------------ IDataObject

    public void GetData(ref FORMATETC format, out STGMEDIUM medium)
    {
        medium = default;
        Used();
        int hr = QueryGetData(ref format);
        if (hr != 0)
            throw new COMException(null, hr);

        if (format.cfFormat == Contents)
        {
            if (format.lindex < 0 || format.lindex >= _files.Count || _files[format.lindex].IsFolder)
                throw new COMException(null, DvELIndex);
            var stream = new VirtualFileStream(this, _files[format.lindex], _open);
            medium.tymed = TYMED.TYMED_ISTREAM;
            medium.unionmember = Marshal.GetComInterfaceForObject<VirtualFileStream, IStream>(stream);
            return;
        }
        medium.tymed = TYMED.TYMED_HGLOBAL;
        medium.unionmember = Global(format.cfFormat == Descriptor ? Describe(_files) : [1, 0, 0, 0]); // DROPEFFECT_COPY
    }

    public int QueryGetData(ref FORMATETC format)
    {
        bool known = format.dwAspect == DVASPECT.DVASPECT_CONTENT
                     && (format.cfFormat == Contents
                         ? (format.tymed & TYMED.TYMED_ISTREAM) != 0
                         : (format.cfFormat == Descriptor || format.cfFormat == DropEffect) && (format.tymed & TYMED.TYMED_HGLOBAL) != 0);
        return known ? 0 : DvEFormatEtc;
    }

    public IEnumFORMATETC EnumFormatEtc(DATADIR direction)
    {
        if (direction != DATADIR.DATADIR_GET)
            throw new COMException(null, ENotImpl);
        FORMATETC[] formats = [Etc(Descriptor, TYMED.TYMED_HGLOBAL), Etc(Contents, TYMED.TYMED_ISTREAM), Etc(DropEffect, TYMED.TYMED_HGLOBAL)];
        Marshal.ThrowExceptionForHR(SHCreateStdEnumFmtEtc((uint)formats.Length, formats, out var enumerator));
        return enumerator;
    }

    private static FORMATETC Etc(short format, TYMED tymed) =>
        new() { cfFormat = format, dwAspect = DVASPECT.DVASPECT_CONTENT, lindex = -1, tymed = tymed };

    public void GetDataHere(ref FORMATETC format, ref STGMEDIUM medium) => throw new COMException(null, ENotImpl);

    public int GetCanonicalFormatEtc(ref FORMATETC formatIn, out FORMATETC formatOut)
    {
        formatOut = formatIn;
        formatOut.ptd = IntPtr.Zero;
        return 0x00040130; // DATA_S_SAMEFORMATETC
    }

    public void SetData(ref FORMATETC formatIn, ref STGMEDIUM medium, bool release) => throw new COMException(null, ENotImpl);

    public int DAdvise(ref FORMATETC format, ADVF advf, IAdviseSink adviseSink, out int connection)
    {
        connection = 0;
        return OleEAdviseNotSupported;
    }

    public void DUnadvise(int connection) => throw new COMException(null, OleEAdviseNotSupported);

    public int EnumDAdvise(out IEnumSTATDATA? enumAdvise)
    {
        enumAdvise = null;
        return OleEAdviseNotSupported;
    }

    // ------------------------------------------------------------------ IDataObjectAsyncCapability

    // Explorer then pastes on a thread of its own, instead of blocking its window until the last byte.
    void IDataObjectAsyncCapability.SetAsyncMode(bool async)
    {
    }

    void IDataObjectAsyncCapability.GetAsyncMode(out bool async) => async = true;

    void IDataObjectAsyncCapability.StartOperation(IBindCtx? reserved)
    {
        Used();
        Interlocked.Increment(ref _inOperation);
    }

    void IDataObjectAsyncCapability.InOperation(out bool inOperation) => inOperation = Volatile.Read(ref _inOperation) > 0;

    void IDataObjectAsyncCapability.EndOperation(int result, IBindCtx? reserved, uint effects) => Interlocked.Decrement(ref _inOperation);

    // ------------------------------------------------------------------ FILEGROUPDESCRIPTORW

    /// <summary>The names, sizes and dates as a FILEGROUPDESCRIPTORW.</summary>
    public static byte[] Describe(IReadOnlyList<VirtualFile> files)
    {
        const uint attributes = 0x4, writeTime = 0x20, fileSize = 0x40, progressUi = 0x4000, unicode = 0x80000000;
        var bytes = new byte[4 + files.Count * DescriptorBytes];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, files.Count);
        for (int i = 0; i < files.Count; i++)
        {
            var file = files[i];
            if (file.Path.Length > MaxPath)
                throw new ArgumentException("Path too long.", nameof(files));
            var d = bytes.AsSpan(4 + i * DescriptorBytes, DescriptorBytes);
            uint flags = attributes | progressUi | unicode | (file.IsFolder ? 0 : fileSize);
            if (file.ModifiedUtc.Year is > 1601 and < 9999)
            {
                flags |= writeTime;
                BinaryPrimitives.WriteInt64LittleEndian(d[56..], file.ModifiedUtc.ToFileTimeUtc());
            }
            BinaryPrimitives.WriteUInt32LittleEndian(d, flags);
            BinaryPrimitives.WriteUInt32LittleEndian(d[36..], (uint)(file.IsFolder ? FileAttributes.Directory : FileAttributes.Normal));
            BinaryPrimitives.WriteUInt32LittleEndian(d[64..], (uint)(file.Size >> 32));
            BinaryPrimitives.WriteUInt32LittleEndian(d[68..], (uint)file.Size);
            Encoding.Unicode.GetBytes(file.Path, d[72..]);
        }
        return bytes;
    }

    private static IntPtr Global(byte[] bytes)
    {
        var handle = GlobalAlloc(0x42 /* GHND */, (nuint)bytes.Length);
        var memory = handle == IntPtr.Zero ? IntPtr.Zero : GlobalLock(handle);
        if (memory == IntPtr.Zero)
            throw new OutOfMemoryException();
        Marshal.Copy(bytes, 0, memory, bytes.Length);
        GlobalUnlock(handle);
        return handle;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterClipboardFormat(string name);
    [DllImport("shell32.dll")] private static extern int SHCreateStdEnumFmtEtc(uint count, [In] FORMATETC[] formats, out IEnumFORMATETC enumerator);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalAlloc(uint flags, nuint bytes);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalLock(IntPtr handle);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(IntPtr handle);
}

[ComImport, Guid("3D8B0590-F691-11d2-8EA9-006097DF5BD4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IDataObjectAsyncCapability
{
    void SetAsyncMode([MarshalAs(UnmanagedType.Bool)] bool async);
    void GetAsyncMode([MarshalAs(UnmanagedType.Bool)] out bool async);
    void StartOperation(IBindCtx? reserved);
    void InOperation([MarshalAs(UnmanagedType.Bool)] out bool inOperation);
    void EndOperation(int result, IBindCtx? reserved, uint effects);
}

/// <summary>One file being pasted: opened when Explorer first reads it.</summary>
[SupportedOSPlatform("windows")]
[ComVisible(true)]
[ClassInterface(ClassInterfaceType.None)]
public sealed class VirtualFileStream(VirtualFileDataObject owner, VirtualFile file, Func<VirtualFile, Stream> open) : IStream
{
    private const int StgEInvalidFunction = unchecked((int)0x80030001);
    private const int StgEReadFault = unchecked((int)0x8003001E);

    private Stream? _stream;
    private long _position;
    private long _end = long.MaxValue;

    /// <summary>Explorer lets go of a cancelled file without a word: only the collector notices.</summary>
    ~VirtualFileStream() => _stream?.Dispose();

    public void Read(byte[] buffer, int count, IntPtr read)
    {
        int total = 0;
        try
        {
            if (owner.Disposed)
                throw new IOException("The files are no longer offered.");
            owner.Used();
            if (_position >= _end)
            {
                if (read != IntPtr.Zero)
                    Marshal.WriteInt32(read, 0);
                return; // read to the end already: nothing to open again
            }
            _stream ??= open(file);
            _stream.Position = _position;
            // Explorer takes a short read as the end of the file.
            total = _stream.ReadAtLeast(buffer.AsSpan(0, count), count, throwOnEndOfStream: false);
            owner.Used();
        }
        catch (Exception ex) // whatever it is, it must reach Explorer as an error, not as a shorter file
        {
            owner.Failed(file, ex);
            // Windows' own message for the IOException when it has one (disconnected, not found...).
            throw new COMException(ex.Message, ex is IOException or UnauthorizedAccessException && ((uint)ex.HResult >> 16) == 0x8007 ? ex.HResult : StgEReadFault);
        }
        _position += total;
        if (total < count)
        {
            _end = _position;
            _stream.Dispose();
            _stream = null;
        }
        if (read != IntPtr.Zero)
            Marshal.WriteInt32(read, total);
    }

    public void Seek(long offset, int origin, IntPtr newPosition)
    {
        long to = origin switch { 0 => offset, 1 => _position + offset, 2 => file.Size + offset, _ => -1 };
        if (to < 0)
            throw new COMException(null, StgEInvalidFunction);
        _position = to;
        if (newPosition != IntPtr.Zero)
            Marshal.WriteInt64(newPosition, to);
    }

    public void Stat(out System.Runtime.InteropServices.ComTypes.STATSTG stat, int flags) =>
        stat = new() { type = 2 /* STGTY_STREAM */, cbSize = file.Size, pwcsName = (flags & 1) != 0 ? null! : Path.GetFileName(file.Path) };

    public void Write(byte[] buffer, int count, IntPtr written) => throw new COMException(null, StgEInvalidFunction);

    public void SetSize(long size) => throw new COMException(null, StgEInvalidFunction);

    public void CopyTo(IStream target, long count, IntPtr read, IntPtr written) => throw new COMException(null, unchecked((int)0x80004001));

    public void Commit(int flags)
    {
    }

    public void Revert()
    {
    }

    public void LockRegion(long offset, long count, int type) => throw new COMException(null, StgEInvalidFunction);

    public void UnlockRegion(long offset, long count, int type) => throw new COMException(null, StgEInvalidFunction);

    public void Clone(out IStream clone) => throw new COMException(null, unchecked((int)0x80004001));
}
