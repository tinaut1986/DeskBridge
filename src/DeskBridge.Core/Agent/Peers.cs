using System.Security.Cryptography;
using DeskBridge.Core.Configuration;
using DeskBridge.Core.Control;
using DeskBridge.Core.Localization;
using DeskBridge.Core.Model;

namespace DeskBridge.Core.Agent;

/// <summary>A file to send.</summary>
/// <param name="Open">Opens it for reading, when its turn comes; it is closed once sent.</param>
public sealed record OutgoingFile(string Name, long Length, Func<Stream> Open)
{
    public static OutgoingFile At(string path) => new(Path.GetFileName(path), new FileInfo(path).Length, () => File.OpenRead(path));
}

/// <summary>What any machine can do with the others (not only the coordinator): clipboard and files.</summary>
public static class Peers
{
    public const int ChunkBytes = 1 << 20;

    public static (string Host, int Port) Endpoint(DeskBridgeConfig config, LocalSettings local, MachineConfig machine) =>
        (machine.Id == local.Machine ? "127.0.0.1" : machine.Address, machine.ControlPort ?? config.ControlPort);

    /// <summary>
    /// A session with a machine: the one already open in <paramref name="directory"/> (e.g. the machine
    /// connected to us because it cannot accept connections), or a new one to its address.
    /// </summary>
    public static async Task<PeerLink> ConnectAsync(
        DeskBridgeConfig config, LocalSettings local, string machineId, PeerDirectory? directory = null, CancellationToken ct = default)
    {
        if (directory?.Find(machineId) is { } open)
            return new PeerLink(open, owned: false);

        var machine = config.Machines.FirstOrDefault(m => m.Id == machineId)
            ?? throw new ControlException(L.T("Machine '{machine}' is not in the configuration.", ("machine", machineId)));
        var (host, port) = Endpoint(config, local, machine);
        var session = await ControlClient.OpenAsync(host, port, local.Machine, machine.Id, ControlAuth.DecodeKey(local.SharedKey), ct: ct);
        return new PeerLink(session, owned: true);
    }

    /// <summary>Sends what was copied here to every other machine, in parallel; each one decides whether to take it.</summary>
    public static Task<IReadOnlyList<MachineResult>> SendClipboardAsync(
        DeskBridgeConfig config, LocalSettings local, ClipboardMessage clipboard, PeerDirectory? directory = null, CancellationToken ct = default) =>
        SendToAllAsync(config, local, clipboard, directory, ct);

    /// <summary>
    /// Tells every other machine which files were copied here (see <see cref="Transfer.ClipboardFilesSource"/>). One
    /// whose version does not know about copied files is <see cref="MachineResult.Ok"/> false, with
    /// <see cref="TooOldForClipboardFiles"/> as the message.
    /// </summary>
    public static async Task<IReadOnlyList<MachineResult>> SendClipboardFilesAsync(
        DeskBridgeConfig config, LocalSettings local, ClipboardFilesMessage files, PeerDirectory? directory = null, CancellationToken ct = default)
    {
        var results = await SendToAllAsync(config, local, files, directory, ct);
        // The refusal is written in the other machine's language, but always names the message it did not know.
        return results.Select(r => !r.Ok && r.Message.Contains(ClipboardFilesMessage.Type, StringComparison.Ordinal)
            ? r with { Message = TooOldForClipboardFiles }
            : r).ToList();
    }

    public static string TooOldForClipboardFiles => L.T("Its version of DeskBridge cannot paste files copied on another machine.");

    private static async Task<IReadOnlyList<MachineResult>> SendToAllAsync(
        DeskBridgeConfig config, LocalSettings local, ControlMessage message, PeerDirectory? directory, CancellationToken ct)
    {
        return await Task.WhenAll(config.Machines.Where(m => m.Id != local.Machine).Select(async machine =>
        {
            try
            {
                await using var link = await ConnectAsync(config, local, machine.Id, directory, ct);
                return await link.RequestAsync(message, ct) switch
                {
                    OkMessage => new MachineResult(machine.Id, true, "", []),
                    ErrorMessage e => new MachineResult(machine.Id, false, e.Message, []),
                    var other => new MachineResult(machine.Id, false, L.T("unexpected reply {reply}", ("reply", other.GetType().Name)), []),
                };
            }
            catch (ControlException ex)
            {
                return new MachineResult(machine.Id, false, ex.Message, []);
            }
        }));
    }

    /// <summary>Sends files to one machine over a single session.</summary>
    /// <returns>Where each file was saved on the other machine.</returns>
    public static Task<IReadOnlyList<string>> SendFilesAsync(
        DeskBridgeConfig config,
        LocalSettings local,
        string machineId,
        IReadOnlyList<string> paths,
        IProgress<(string File, long Done, long Total)>? progress = null,
        PeerDirectory? directory = null,
        CancellationToken ct = default) =>
        SendFilesAsync(config, local, machineId, paths.Select(OutgoingFile.At).ToList(), progress, directory, ct);

    /// <inheritdoc cref="SendFilesAsync(DeskBridgeConfig, LocalSettings, string, IReadOnlyList{string}, IProgress{ValueTuple{string, long, long}}?, PeerDirectory?, CancellationToken)"/>
    public static async Task<IReadOnlyList<string>> SendFilesAsync(
        DeskBridgeConfig config,
        LocalSettings local,
        string machineId,
        IReadOnlyList<OutgoingFile> files,
        IProgress<(string File, long Done, long Total)>? progress = null,
        PeerDirectory? directory = null,
        CancellationToken ct = default)
    {
        await using var link = await ConnectAsync(config, local, machineId, directory, ct);
        var saved = new List<string>();
        long total = files.Sum(f => f.Length), done = 0;
        var buffer = new byte[ChunkBytes];

        foreach (var outgoing in files)
        {
            var transfer = Guid.NewGuid();
            var name = outgoing.Name;
            await using var file = outgoing.Open();
            Expect<OkMessage>(await link.RequestAsync(new FileStartMessage(transfer, name, file.Length), ct));

            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long offset = 0;
            int read;
            while ((read = await file.ReadAsync(buffer, ct)) > 0)
            {
                hash.AppendData(buffer, 0, read);
                Expect<OkMessage>(await link.RequestAsync(new FileChunkMessage(transfer, offset, Convert.ToBase64String(buffer, 0, read)), ct));
                offset += read;
                done += read;
                progress?.Report((name, done, total));
            }
            var end = Expect<FileSavedMessage>(await link.RequestAsync(new FileEndMessage(transfer, Convert.ToHexStringLower(hash.GetHashAndReset())), ct));
            saved.Add(end.Path);
        }
        return saved;
    }

    private static T Expect<T>(ControlMessage reply) where T : ControlMessage => reply switch
    {
        T ok => ok,
        ErrorMessage e => throw new ControlException(e.Message),
        _ => throw new ControlException(L.T("unexpected reply {reply}", ("reply", reply.GetType().Name))),
    };
}
