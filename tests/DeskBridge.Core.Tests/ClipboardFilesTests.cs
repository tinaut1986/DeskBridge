using System.Net;
using System.Security.Cryptography;
using DeskBridge.Core.Agent;
using DeskBridge.Core.Configuration;
using DeskBridge.Core.Control;
using DeskBridge.Core.Model;
using DeskBridge.Core.Simulation;
using DeskBridge.Core.Transfer;
using DeskBridge.Platform.Windows.Clipboard;

namespace DeskBridge.Core.Tests;

/// <summary>Files copied on one machine and pasted on another: the list, the contents on demand, and their limits.</summary>
public sealed class ClipboardFilesTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("deskbridge-copied-").FullName;
    private static readonly byte[] Key = ControlAuth.DecodeKey(ControlAuth.NewKey());

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string Write(string relative, byte[] data)
    {
        var path = Path.Combine(_dir, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, data);
        return path;
    }

    private static ControlServer Serve(ClipboardFilesSource source, int port = 0, Func<int, bool>? drop = null)
    {
        int count = 0;
        ControlServer? server = null;
        server = new ControlServer("desktop", Key, async (from, m, ct) =>
        {
            if (drop?.Invoke(Interlocked.Increment(ref count)) == true)
                throw new OperationCanceledException(); // never answered
            return m is ClipboardFilesReadMessage read ? await source.ReadAsync(from, read, ct) : new OkMessage();
        }, port, IPAddress.Loopback);
        server.Start();
        return server;
    }

    private static async Task<PeerLink> Connect(int port, CancellationToken ct) =>
        new(await ControlClient.OpenAsync("127.0.0.1", port, "laptop", "desktop", Key, ct: ct), owned: true);

    private static async Task<string> Refused(ClipboardFilesSource source, ClipboardFilesReadMessage read) =>
        Assert.IsType<ErrorMessage>(await source.ReadAsync("laptop", read)).Message;

    // ------------------------------------------------------------------ what was copied

    [Fact]
    public void Folders_are_listed_with_everything_inside_and_before_it()
    {
        var alone = Write("alone.txt", [1, 2, 3]);
        Write(@"folder\a.txt", [1]);
        Write(@"folder\sub\b.txt", [1, 2]);
        Directory.CreateDirectory(Path.Combine(_dir, @"folder\empty"));

        var copied = CopiedFiles.List([alone, Path.Combine(_dir, "folder"), Path.Combine(_dir, "gone.txt")])!;

        Assert.Equal(["alone.txt", "folder", @"folder\a.txt", @"folder\empty", @"folder\sub", @"folder\sub\b.txt"], copied.Files.Select(f => f.Path).Order(StringComparer.Ordinal));
        var paths = copied.Files.Select(f => f.Path).ToList();
        Assert.True(paths.IndexOf("folder") < paths.IndexOf(@"folder\sub") && paths.IndexOf(@"folder\sub") < paths.IndexOf(@"folder\sub\b.txt"));
        Assert.Equal(6, copied.TotalSize);
        Assert.Equal(1, copied.LeftOut);
        Assert.Equal(copied.Files.Count, copied.Paths.Count);
        Assert.All(copied.Files, f => Assert.DoesNotContain(_dir, f.Path));
    }

    [Fact]
    public void Files_with_the_same_name_from_different_folders_are_told_apart()
    {
        var copied = CopiedFiles.List([Write(@"one\x.txt", [1]), Write(@"two\x.txt", [2])])!;
        Assert.Equal(["x.txt", "x (2).txt"], copied.Files.Select(f => f.Path));
    }

    [Fact]
    public void Too_many_files_are_not_offered()
    {
        for (int i = 0; i <= CopiedFiles.MaxFiles / 100; i++)
            Directory.CreateDirectory(Path.Combine(_dir, "many", $"d{i}"));
        var few = CopiedFiles.List([Path.Combine(_dir, "many")])!;
        Assert.Equal(CopiedFiles.MaxFiles / 100 + 2, few.Files.Count);
        // The same folder, over and over, goes past the limit without ten thousand files on the disk.
        Assert.Null(CopiedFiles.List(Enumerable.Repeat(Path.Combine(_dir, "many"), 101).ToList()));
    }

    // ------------------------------------------------------------------ what may be read

    [Fact]
    public async Task Only_the_files_of_the_current_offer_can_be_read()
    {
        var file = Write(@"f\a.txt", [1, 2, 3]);
        using var source = new ClipboardFilesSource();
        Assert.Equal(ClipboardFilesSource.Gone, await Refused(source, new(Guid.Empty, 0, 0, 10)));

        var offer = source.Offer(CopiedFiles.List([Path.Combine(_dir, "f")])!).Offer;
        var data = Assert.IsType<ClipboardFilesDataMessage>(await source.ReadAsync("laptop", new(offer, 1, 1, 10)));
        Assert.Equal([2, 3], Convert.FromBase64String(data.DataBase64));
        Assert.Equal(3, data.Length);

        Assert.Equal(ClipboardFilesSource.Gone, await Refused(source, new(Guid.NewGuid(), 1, 0, 10))); // another offer
        Assert.Equal(ClipboardFilesSource.Gone, await Refused(source, new(offer, 0, 0, 10))); // the folder
        Assert.Equal(ClipboardFilesSource.Gone, await Refused(source, new(offer, 2, 0, 10)));
        Assert.Equal(ClipboardFilesSource.Gone, await Refused(source, new(offer, -1, 0, 10)));
        Assert.Contains("Invalid", await Refused(source, new(offer, 1, -1, 10)));
        Assert.Contains("Invalid", await Refused(source, new(offer, 1, 0, 0)));
        Assert.Contains("Invalid", await Refused(source, new(offer, 1, 0, int.MaxValue)));

        File.Delete(file); // possible although it is open here
        Assert.Equal(offer, source.Withdraw()!.Offer);
        Assert.Null(source.Withdraw());
    }

    [Fact]
    public async Task After_a_newer_copy_only_a_machine_already_pasting_can_finish()
    {
        var paths = new[] { Write("a.txt", [1, 2]), Write("b.txt", [3]) };
        using var source = new ClipboardFilesSource { CloseAfter = TimeSpan.FromMilliseconds(100), PasteOverAfter = TimeSpan.FromSeconds(2) };
        var old = source.Offer(CopiedFiles.List(paths)!).Offer;
        Assert.IsType<ClipboardFilesDataMessage>(await source.ReadAsync("laptop", new(old, 0, 0, 1)));

        var now = source.Offer(CopiedFiles.List([paths[1]])!).Offer;
        Assert.IsType<ClipboardFilesDataMessage>(await source.ReadAsync("laptop", new(old, 0, 1, 1)));
        Assert.IsType<ClipboardFilesDataMessage>(await source.ReadAsync("laptop", new(old, 1, 0, 1))); // not begun before
        Assert.Equal(ClipboardFilesSource.Gone, Assert.IsType<ErrorMessage>(await source.ReadAsync("tablet", new(old, 0, 0, 1))).Message);
        Assert.IsType<ClipboardFilesDataMessage>(await source.ReadAsync("tablet", new(now, 0, 0, 1)));

        // Copying again, or something that is not files, does not cut it either.
        source.Withdraw();
        Assert.IsType<ClipboardFilesDataMessage>(await source.ReadAsync("laptop", new(old, 1, 0, 1)));

        await Task.Delay(2500); // nothing read meanwhile: that paste is over
        Assert.Equal(ClipboardFilesSource.Gone, await Refused(source, new(old, 1, 0, 1)));
    }

    [Fact]
    public async Task An_offer_nobody_was_pasting_ends_with_a_newer_copy()
    {
        using var source = new ClipboardFilesSource();
        var copied = CopiedFiles.List([Write("a.txt", [1])])!;
        var old = source.Offer(copied).Offer;
        source.Offer(copied);
        Assert.Equal(ClipboardFilesSource.Gone, await Refused(source, new(old, 0, 0, 1)));
    }

    [Fact]
    public async Task No_longer_sharing_cuts_a_paste_going_on()
    {
        using var source = new ClipboardFilesSource();
        var offer = source.Offer(CopiedFiles.List([Write("a.txt", [1, 2])])!).Offer;
        Assert.IsType<ClipboardFilesDataMessage>(await source.ReadAsync("laptop", new(offer, 0, 0, 1)));
        Assert.Equal(offer, source.Stop()!.Offer);
        Assert.Equal(ClipboardFilesSource.Gone, await Refused(source, new(offer, 0, 1, 1)));
    }

    // ------------------------------------------------------------------ pasting

    [Fact]
    public async Task A_file_of_several_pieces_arrives_intact()
    {
        var data = RandomNumberGenerator.GetBytes(RemoteClipboardFile.ChunkBytes * 7 + 123);
        using var source = new ClipboardFilesSource();
        var offer = source.Offer(CopiedFiles.List([Write("big.bin", data), Write("empty.txt", [])])!).Offer;
        await using var server = Serve(source);

        await Task.Run(() =>
        {
            using var file = new RemoteClipboardFile(offer, 0, data.Length, ct => Connect(server.Port, ct));
            var got = new MemoryStream();
            file.CopyTo(got, 100_000);
            Assert.Equal(data, got.ToArray());

            file.Position = RemoteClipboardFile.ChunkBytes * 5 - 3; // Explorer may go back
            var part = new byte[10];
            file.ReadExactly(part);
            Assert.Equal(data.AsSpan(RemoteClipboardFile.ChunkBytes * 5 - 3, 10).ToArray(), part);

            using var empty = new RemoteClipboardFile(offer, 1, 0, ct => Connect(server.Port, ct));
            Assert.Equal(0, empty.Read(part));
        });
    }

    [Fact]
    public async Task After_a_lost_connection_the_paste_goes_on_where_it_was()
    {
        var data = RandomNumberGenerator.GetBytes(RemoteClipboardFile.ChunkBytes * 6);
        using var source = new ClipboardFilesSource();
        var offer = source.Offer(CopiedFiles.List([Write("big.bin", data)])!).Offer;
        var first = Serve(source);
        int port = first.Port;

        await Task.Run(async () =>
        {
            using var file = new RemoteClipboardFile(offer, 0, data.Length, ct => Connect(port, ct));
            var got = new byte[data.Length];
            file.ReadExactly(got, 0, 1000);
            await first.DisposeAsync();
            var again = Task.Run(async () =>
            {
                await Task.Delay(700);
                return Serve(source, port);
            });
            file.ReadExactly(got, 1000, got.Length - 1000);
            Assert.Equal(data, got);
            await (await again).DisposeAsync();
        });
    }

    [Fact]
    public async Task A_connection_that_does_not_come_back_is_an_error_not_a_shorter_file()
    {
        var data = new byte[RemoteClipboardFile.ChunkBytes * 3];
        using var source = new ClipboardFilesSource();
        var offer = source.Offer(CopiedFiles.List([Write("big.bin", data)])!).Offer;
        // The first piece is answered; after that, silence.
        await using var server = Serve(source, drop: n => n > 1);

        await Task.Run(() =>
        {
            using var file = new RemoteClipboardFile(offer, 0, data.Length, ct => Connect(server.Port, ct))
            {
                ReconnectWithin = TimeSpan.FromSeconds(1),
                ReplyWithin = TimeSpan.FromMilliseconds(300),
            };
            var ex = Assert.Throws<IOException>(() => file.CopyTo(Stream.Null));
            Assert.Equal(unchecked((int)0x80070040), ex.HResult);
        });
    }

    [Fact]
    public async Task Closing_the_file_stops_waiting_for_it()
    {
        using var source = new ClipboardFilesSource();
        await using var server = Serve(source, drop: _ => true);
        var file = new RemoteClipboardFile(Guid.NewGuid(), 0, 10, ct => Connect(server.Port, ct));
        var reading = Task.Run(() => file.Read(new byte[10]));
        await Task.Delay(200);
        file.Dispose();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reading.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task A_file_that_changes_halfway_or_is_refused_is_an_error()
    {
        int reply = 0;
        ControlMessage[] replies =
        [
            new ClipboardFilesDataMessage(Convert.ToBase64String(new byte[RemoteClipboardFile.ChunkBytes]), RemoteClipboardFile.ChunkBytes * 2),
            new ClipboardFilesDataMessage(Convert.ToBase64String(new byte[5]), RemoteClipboardFile.ChunkBytes + 5),
            new ClipboardFilesDataMessage(Convert.ToBase64String(new byte[5]), 1000), // less than it says there is
            new ClipboardFilesDataMessage("not base64!", 5),
            new ErrorMessage("no longer there"),
        ];
        await using var server = new ControlServer("desktop", Key, (_, _, _) => Task.FromResult(replies[reply++]), 0, IPAddress.Loopback);
        server.Start();
        RemoteClipboardFile Open() => new(Guid.NewGuid(), 0, 10, ct => Connect(server.Port, ct));

        await Task.Run(() =>
        {
            using (var changed = Open())
                Assert.Contains("changed", Assert.Throws<IOException>(() => changed.CopyTo(Stream.Null)).Message);
            using (var incomplete = Open())
                Assert.Contains("incomplete", Assert.Throws<IOException>(() => incomplete.CopyTo(Stream.Null)).Message);
            using (var garbage = Open())
                Assert.Throws<IOException>(() => garbage.CopyTo(Stream.Null));
            using (var refused = Open())
                Assert.Equal("no longer there", Assert.Throws<IOException>(() => refused.CopyTo(Stream.Null)).Message);
        });
    }

    // ------------------------------------------------------------------ names

    [Theory]
    [InlineData(@"..\..\Windows\evil.dll", @"file\file\Windows\evil.dll")]
    [InlineData(@"C:\Windows\evil.dll", @"file\Windows\evil.dll")]
    [InlineData(@"\\server\share\x", @"server\share\x")]
    [InlineData("a/../../b.txt", @"a\file\file\b.txt")]
    [InlineData("nul.txt", "_nul.txt")]
    [InlineData(@"dir\COM1", @"dir\_COM1")]
    [InlineData("COMET.txt", "COMET.txt")]
    [InlineData("a:stream", "stream")]
    [InlineData("ends. ", "ends")]
    public void Offered_names_cannot_leave_the_folder_they_are_pasted_in(string sent, string kept) =>
        Assert.Equal(kept, Assert.Single(RemoteClipboardFile.Clean([new ClipboardFile(sent, 1)])!).File.Path);

    [Fact]
    public void Offers_keep_each_files_place_and_have_limits()
    {
        var clean = RemoteClipboardFile.Clean([new("a.txt", 1), new(new string('x', 300), 1), new("A.TXT", 2), new("d", 0, true), new("D", 0, true), new("", 1)])!;
        Assert.Equal([(0, "a.txt"), (2, "A (2).TXT"), (3, "d")], clean.Select(c => (c.Index, c.File.Path)));

        Assert.Null(RemoteClipboardFile.Clean(null));
        Assert.Null(RemoteClipboardFile.Clean([new("a", -1)]));
        Assert.Null(RemoteClipboardFile.Clean([new(null!, 1)]));
        Assert.Null(RemoteClipboardFile.Clean(Enumerable.Repeat(new ClipboardFile("a", 1), CopiedFiles.MaxFiles + 1).ToList()));
    }

    // ------------------------------------------------------------------ between two agents

    [Fact]
    public async Task Copied_files_are_announced_and_read_through_the_agents()
    {
        var data = RandomNumberGenerator.GetBytes(300_000);
        using var source = new ClipboardFilesSource();
        var (config, desktop, laptop) = TwoMachines();
        await using var desktopAgent = Agent(desktop);
        await using var laptopAgent = Agent(laptop);
        desktopAgent.ClipboardFiles = source;
        desktopAgent.Start();
        laptopAgent.Start();
        var message = source.Offer(CopiedFiles.List([Write("x.bin", data)])!);

        // Refused unless the machine takes them.
        var refused = Assert.Single(await Peers.SendClipboardFilesAsync(config, desktop, message));
        Assert.False(refused.Ok);
        Assert.Contains("does not accept", refused.Message);

        (string From, ClipboardFilesMessage Message)? got = null;
        laptopAgent.ClipboardFilesHandler = (from, m) =>
        {
            got = (from, m);
            return Task.FromResult(true);
        };
        Assert.True(Assert.Single(await Peers.SendClipboardFilesAsync(config, desktop, message)).Ok);
        Assert.Equal("desktop", got!.Value.From);
        var file = Assert.Single(got.Value.Message.Files);
        Assert.Equal(("x.bin", 300_000L), (file.Path, file.Size));

        await Task.Run(() =>
        {
            using var remote = new RemoteClipboardFile(got.Value.Message.Offer, 0, file.Size, ct => Peers.ConnectAsync(config, laptop, "desktop", ct: ct));
            var all = new MemoryStream();
            remote.CopyTo(all);
            Assert.Equal(data, all.ToArray());
        });
    }

    /// <summary>What a version without these messages (or Android) answers, whatever its language.</summary>
    [Theory]
    [InlineData("The other machine sent 'clipboardFiles', which this version of DeskBridge does not know. Update both machines.")]
    [InlineData("相手のマシンが「clipboardFiles」を送信しました。")]
    public async Task An_older_version_is_recognised_by_its_answer(string answer)
    {
        var (config, desktop, _) = TwoMachines();
        await using var old = new ControlServer("laptop", ControlAuth.DecodeKey(desktop.SharedKey),
            (_, _, _) => Task.FromResult<ControlMessage>(new ErrorMessage(answer)), config.Machines.Single(m => m.Id == "laptop").ControlPort!.Value, IPAddress.Loopback);
        old.Start();
        var result = Assert.Single(await Peers.SendClipboardFilesAsync(config, desktop, new ClipboardFilesMessage(Guid.NewGuid(), [])));
        Assert.False(result.Ok);
        Assert.Equal(Peers.TooOldForClipboardFiles, result.Message);
    }

    private static AgentHost Agent(LocalSettings local) => new(local, Simulated.Applier(_ => { }), new NoDisplays(), _ => { });

    private sealed class NoDisplays : Abstractions.IDisplayDetector
    {
        public IReadOnlyList<DisplayConfig> DetectDisplays() => [];
    }

    private static (DeskBridgeConfig, LocalSettings Desktop, LocalSettings Laptop) TwoMachines()
    {
        var key = ControlAuth.NewKey();
        int desktopPort = FreePort(), laptopPort = FreePort();
        var example = LayoutPlannerTests.Example();
        var config = example with
        {
            Machines = example.Machines.Select(m => m with { Address = "127.0.0.1", ControlPort = m.Id == "desktop" ? desktopPort : laptopPort }).ToList(),
        };
        return (config, new LocalSettings("desktop", key, desktopPort), new LocalSettings("laptop", key, laptopPort));
    }

    private static int FreePort()
    {
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    // ------------------------------------------------------------------ what Windows is told

    [Fact]
    public void The_file_descriptors_have_the_layout_Windows_expects()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var modified = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        var bytes = VirtualFileDataObject.Describe([new("d", true, 0, modified, 0), new(@"d\ñ.bin", false, 5L << 32 | 7, modified, 1)]);
        Assert.Equal(4 + 2 * 592, bytes.Length);
        Assert.Equal(2, BitConverter.ToInt32(bytes, 0));
        Assert.Equal(0x10u, BitConverter.ToUInt32(bytes, 4 + 36));
        const int second = 4 + 592;
        Assert.Equal(modified.ToFileTimeUtc(), BitConverter.ToInt64(bytes, second + 56));
        Assert.Equal(5u, BitConverter.ToUInt32(bytes, second + 64));
        Assert.Equal(7u, BitConverter.ToUInt32(bytes, second + 68));
        Assert.Equal("d\\ñ.bin\0", System.Text.Encoding.Unicode.GetString(bytes, second + 72, 16));
    }
}
