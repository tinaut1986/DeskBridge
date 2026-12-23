using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;

namespace DeskBridge.Platform.Windows;

/// <summary>Files handed over by another process, already open for reading.</summary>
/// <param name="Folders">How many of the paths were folders (not opened).</param>
/// <param name="Unreadable">How many could not be opened with the rights of the process that asked.</param>
public sealed record HandedFiles(IReadOnlyList<FileStream> Files, int Folders, int Unreadable) : IDisposable
{
    public void Dispose()
    {
        foreach (var file in Files)
            file.Dispose();
    }
}

/// <summary>
/// "Send to, DeskBridge" in Explorer starts a copy of DeskBridge that only passes the paths on to the running one,
/// over a pipe. The running one is usually elevated and whoever writes to the pipe is not, so it opens the files with
/// the rights of the other process (impersonating it), never with its own: otherwise any program could have it send
/// files only an administrator can read. They stay open, so that they cannot be exchanged for others afterwards.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class FileHandover : IDisposable
{
    public const int MaxBytes = 1 << 20;
    public const int MaxFiles = 5000;
    private const byte NewLine = 0x0A;

    private static readonly TimeSpan ReadWithin = TimeSpan.FromSeconds(5);

    private readonly string _name;
    private readonly Action<HandedFiles> _received;
    private readonly Action<string> _log;
    private readonly CancellationTokenSource _stop = new();

    /// <param name="received">Called on a thread-pool thread; it owns the files.</param>
    public FileHandover(string name, Action<HandedFiles> received, Action<string> log)
    {
        _name = name;
        _received = received;
        _log = log;
        _ = Task.Run(RunAsync);
    }

    /// <summary>One per session: each signed-in user has their own DeskBridge.</summary>
    public static string SessionPipe
    {
        get
        {
            using var me = System.Diagnostics.Process.GetCurrentProcess();
            return $"DeskBridge.Send.{me.SessionId}";
        }
    }

    private async Task RunAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                await using var pipe = Create();
                await pipe.WaitForConnectionAsync(_stop.Token);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                timeout.CancelAfter(ReadWithin);
                if (await ReadPathsAsync(pipe, timeout.Token) is not { } paths)
                    continue;
                HandedFiles? files = null;
                pipe.RunAsClient(() => files = Open(paths));
                _received(files!);
                await pipe.WriteAsync(new[] { NewLine }, timeout.Token);
                pipe.WaitForPipeDrain();
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or UnauthorizedAccessException or InvalidOperationException)
            {
                if (_stop.IsCancellationRequested)
                    return;
                _log($"[send] {ex.Message}");
                await Task.Delay(500); // never a busy loop, whatever is wrong
            }
        }
    }

    private NamedPipeServerStream Create()
    {
        // This user (elevated or not), from this PC only.
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        security.AddAccessRule(new PipeAccessRule(WindowsIdentity.GetCurrent().User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        return NamedPipeServerStreamAcl.Create(_name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, security);
    }

    /// <summary>One line: the paths as a JSON array. Null when it is anything else.</summary>
    private static async Task<IReadOnlyList<string>?> ReadPathsAsync(Stream pipe, CancellationToken ct)
    {
        using var line = new MemoryStream();
        var buffer = new byte[16 * 1024];
        while (true)
        {
            int read = await pipe.ReadAsync(buffer, ct);
            if (read == 0)
                return null;
            int end = Array.IndexOf(buffer, NewLine, 0, read);
            line.Write(buffer, 0, end >= 0 ? end : read);
            if (line.Length > MaxBytes)
                return null;
            if (end >= 0)
                break;
        }
        try
        {
            return JsonSerializer.Deserialize<List<string>>(line.ToArray()) is { Count: > 0 and <= MaxFiles } paths && !paths.Contains(null!) ? paths : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static HandedFiles Open(IReadOnlyList<string> paths)
    {
        var files = new List<FileStream>();
        int folders = 0, unreadable = 0;
        foreach (var path in paths)
        {
            try
            {
                // Full paths of ordinary files: no devices or pipes (\\.\, \\?\), nor relative to this process.
                if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\.\", StringComparison.Ordinal) || path.StartsWith(@"\\?\", StringComparison.Ordinal))
                    unreadable++;
                else if (Directory.Exists(path))
                    folders++;
                else if (File.Exists(path))
                    files.Add(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read));
                else
                    unreadable++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                unreadable++;
            }
        }
        return new HandedFiles(files, folders, unreadable);
    }

    /// <summary>
    /// Passes these paths on to the running DeskBridge, and lets it come to the front (it may have to ask which machine).
    /// </summary>
    /// <returns>False when it is not running.</returns>
    /// <exception cref="IOException">It is, but did not take them.</exception>
    public static async Task<bool> SendAsync(string name, IReadOnlyList<string> paths, TimeSpan connectWithin, CancellationToken ct = default)
    {
        await using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Impersonation);
        try
        {
            await pipe.ConnectAsync(connectWithin, ct);
        }
        catch (Exception ex) when (ex is TimeoutException or UnauthorizedAccessException)
        {
            return false;
        }
        if (GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint process))
            AllowSetForegroundWindow(process);
        var json = JsonSerializer.SerializeToUtf8Bytes(paths);
        await pipe.WriteAsync((byte[])[.. json, NewLine], ct);
        if (await pipe.ReadAsync(new byte[1], ct) != 1)
            throw new IOException("The running DeskBridge did not take the files.");
        return true;
    }

    public void Dispose() => _stop.Cancel();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint process);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(uint process);
}
