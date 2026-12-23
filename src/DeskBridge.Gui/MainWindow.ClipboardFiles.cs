using System.IO;
using System.Runtime.InteropServices;
using DeskBridge.Core.Agent;
using DeskBridge.Core.Configuration;
using DeskBridge.Core.Control;
using DeskBridge.Core.Localization;
using DeskBridge.Core.Model;
using DeskBridge.Core.Transfer;
using DeskBridge.Platform.Windows.Clipboard;

namespace DeskBridge.Gui;

/// <summary>
/// Files copied on one machine and pasted on another, as with Remote Desktop: copying only tells the others what was
/// copied; the contents travel when they are pasted, straight into that folder.
/// </summary>
public partial class MainWindow
{
    /// <summary>The files copied here. It outlives the agent, which is started again when the connection settings change.</summary>
    private readonly ClipboardFilesSource _copiedFiles = new();

    /// <summary>What other machines copied, on this PC's clipboard now or still being pasted.</summary>
    private readonly List<(Guid Offer, VirtualFileClipboard Files)> _remoteFiles = [];

    private CancellationTokenSource? _listing;
    private readonly HashSet<string> _toldTooOld = [];

    // ------------------------------------------------------------------ copied here

    private async Task OfferCopiedFilesAsync(IReadOnlyList<string> paths)
    {
        _listing?.Cancel();
        var listing = _listing = new CancellationTokenSource();
        if (_agent is null || PeerContext() is not { } context)
        {
            _copiedFiles.Withdraw();
            return;
        }

        CopiedFiles? copied;
        try
        {
            copied = await Task.Run(() => CopiedFiles.List(paths, listing.Token));
        }
        catch (OperationCanceledException)
        {
            return; // something else was copied meanwhile
        }
        if (listing.IsCancellationRequested)
            return;
        if (copied is null || copied.Files.Count == 0)
        {
            AddLog(copied is null
                ? L.T("Copied files not shared: there are more than {count}. Compress them, or copy fewer.", ("count", CopiedFiles.MaxFiles))
                : L.T("Copied files not shared: DeskBridge cannot read them."));
            await WithdrawCopiedFilesAsync();
            return;
        }
        if (copied.LeftOut > 0)
            AddLog(L.T("{count} of the copied files or folders cannot be shared (no permission, path too long, or a link).", ("count", copied.LeftOut)));

        var results = await SendCopiedFilesAsync(context, _copiedFiles.Offer(copied));
        foreach (var r in results.Where(r => !r.Ok))
        {
            // Said once: a machine with an older version (or Android) answers the same to every copy.
            if (r.Message != Peers.TooOldForClipboardFiles || _toldTooOld.Add(r.Machine))
                AddLog(L.T("Clipboard not sent to {machine}: {error}", ("machine", MachineName(r.Machine)), ("error", r.Message)));
        }
        var sentTo = results.Where(r => r.Ok).Select(r => MachineName(r.Machine)).ToList();
        if (sentTo.Count > 0)
            AddLog(L.T("Clipboard ({kind}) sent to {machines}.", ("kind", FilesKind(copied.Files)), ("machines", string.Join(", ", sentTo))));
    }

    /// <summary>The files copied here are no longer on the clipboard (or no longer shared): the others take them off theirs.</summary>
    /// <param name="cut">Also for a machine pasting them right now, which otherwise can finish.</param>
    private async Task WithdrawCopiedFilesAsync(bool cut = false)
    {
        _listing?.Cancel();
        if ((cut ? _copiedFiles.Stop() : _copiedFiles.Withdraw()) is { } gone && _agent is not null && PeerContext() is { } context)
            await SendCopiedFilesAsync(context, gone);
    }

    private Task<IReadOnlyList<MachineResult>> SendCopiedFilesAsync(
        (DeskBridgeConfig Config, LocalSettings Local) context, ClipboardFilesMessage message)
    {
        var directory = _agent?.Directory;
        return Task.Run(() => Peers.SendClipboardFilesAsync(context.Config, context.Local, message, directory));
    }

    private static string FilesKind(IReadOnlyList<ClipboardFile> files) =>
        L.T("{count} files, {size} MB", ("count", files.Count(f => !f.Folder)), ("size", (files.Sum(f => f.Size) / 1048576.0).ToString("0.#")));

    // ------------------------------------------------------------------ copied on another machine

    /// <summary>
    /// Another machine's copied files go on this clipboard. Both settings are asked for: it changes the clipboard,
    /// and it is a way for files to get in.
    /// </summary>
    private async Task<bool> TakeCopiedFilesAsync(string from, ClipboardFilesMessage message)
    {
        _remoteFiles.RemoveAll(r => r.Files.Finished);
        if (message.Files is { Count: 0 })
        {
            foreach (var (_, files) in _remoteFiles.Where(r => r.Offer == message.Offer))
                files.TakeOff();
            return true;
        }
        if (!_settings.ClipboardReceive || !_settings.AcceptFiles || _clipboard is null)
            return false;
        if (RemoteClipboardFile.Clean(message.Files) is not { Count: > 0 } clean)
            return false;

        var list = clean.Select(c => new VirtualFile(c.File.Path, c.File.Folder, c.File.Size, c.File.ModifiedUtc ?? default, c.Index)).ToList();
        _clipboard.ExpectOwnChange();
        try
        {
            _remoteFiles.Add((message.Offer, await VirtualFileClipboard.PlaceAsync(list,
                file => new RemoteClipboardFile(message.Offer, file.Id, file.Size, ct => ConnectForFilesAsync(from, ct)),
                (file, error) => OnPasteFailed(from, file, error))));
        }
        catch (COMException ex)
        {
            AddLog(ex.Message);
            return false;
        }
        AddLog(L.T("Clipboard ({kind}) received from {machine}.", ("kind", FilesKind(message.Files)), ("machine", MachineName(from))));
        return true;
    }

    private async Task<PeerLink> ConnectForFilesAsync(string machine, CancellationToken ct)
    {
        var (context, directory) = await Dispatcher.InvokeAsync(() => (PeerContext(), _agent?.Directory));
        return context is { } c && directory is not null
            ? await Peers.ConnectAsync(c.Config, c.Local, machine, directory, ct)
            : throw new ControlException(L.T("{machine} is not connected.", ("machine", machine)));
    }

    /// <summary>Explorer shows an error of its own, but not always why (called on the clipboard's thread).</summary>
    private void OnPasteFailed(string from, VirtualFile file, Exception error) => Dispatcher.BeginInvoke(() =>
    {
        var text = L.T("Could not paste {file} from {machine}: {error}",
            ("file", Path.GetFileName(file.Path)), ("machine", MachineName(from)), ("error", error.Message));
        AddLog(text);
        _vm.Status = text;
    });

    // ------------------------------------------------------------------ settings and closing

    private void OnClipboardFilesSettings()
    {
        if (!_settings.ClipboardSend)
            _ = WithdrawCopiedFilesAsync(cut: true);
        if (!_settings.ClipboardReceive || !_settings.AcceptFiles)
            DropRemoteFiles();
    }

    private void DropRemoteFiles()
    {
        foreach (var (_, files) in _remoteFiles)
            files.Dispose();
        _remoteFiles.Clear();
    }

    private void CloseClipboardFiles()
    {
        _listing?.Cancel();
        DropRemoteFiles();
        _copiedFiles.Dispose();
    }
}
