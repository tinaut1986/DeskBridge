using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Text;
using DeskBridge.Platform.Windows;

namespace DeskBridge.Core.Tests;

/// <summary>Explorer's "Send to": the copy it starts passes the files on to the running one.</summary>
[SupportedOSPlatform("windows")]
public sealed class FileHandoverTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("deskbridge-send-").FullName;
    private readonly string _pipe = $"DeskBridge.Test.{Guid.NewGuid():N}";
    private readonly TaskCompletionSource<HandedFiles> _received = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private FileHandover Listen() => new(_pipe, f => _received.TrySetResult(f), _ => { });

    private Task<bool> Send(params string[] paths) => FileHandover.SendAsync(_pipe, paths, TimeSpan.FromSeconds(3));

    [Fact]
    public async Task The_whole_selection_arrives_at_once_and_open()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var a = Path.Combine(_dir, "a ñ 😀.txt");
        var b = Path.Combine(_dir, "b.txt");
        File.WriteAllText(a, "one");
        File.WriteAllText(b, "two");
        var locked = Path.Combine(_dir, "locked.txt");
        using var writing = new FileStream(locked, FileMode.Create, FileAccess.Write, FileShare.None);
        using var running = Listen();

        Assert.True(await Send(a, _dir, b, locked, Path.Combine(_dir, "gone.txt"), "relative.txt", @"\\.\pipe\x", @"\\?\" + a));

        using var handed = await _received.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal([a, b], handed.Files.Select(f => f.Name));
        Assert.Equal((1, 5), (handed.Folders, handed.Unreadable));
        Assert.Equal("one", new StreamReader(handed.Files[0]).ReadToEnd());
    }

    [Fact]
    public async Task Without_DeskBridge_running_it_says_so()
    {
        if (!OperatingSystem.IsWindows())
            return;
        Assert.False(await FileHandover.SendAsync(_pipe, ["x"], TimeSpan.FromMilliseconds(200)));
    }

    [Theory]
    [InlineData("not json\n")]
    [InlineData("[]\n")]
    [InlineData("[null]\n")]
    [InlineData("{\"a\":1}\n")]
    public async Task Anything_else_is_ignored_and_the_next_one_is_served(string sent)
    {
        if (!OperatingSystem.IsWindows())
            return;
        using var running = Listen();
        await using (var pipe = new NamedPipeClientStream(".", _pipe, PipeDirection.InOut, PipeOptions.Asynchronous))
        {
            await pipe.ConnectAsync(3000);
            await pipe.WriteAsync(Encoding.UTF8.GetBytes(sent));
            Assert.Equal(0, await pipe.ReadAsync(new byte[1])); // hung up without an answer
        }
        Assert.False(_received.Task.IsCompleted);

        var a = Path.Combine(_dir, "a.txt");
        File.WriteAllText(a, "one");
        Assert.True(await Send(a));
        using var handed = await _received.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Single(handed.Files);
    }

    /// <summary>A program that does not lend its rights gets nothing opened: never with this process's own.</summary>
    [Fact]
    public async Task Files_are_opened_only_with_the_rights_of_who_asks()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var a = Path.Combine(_dir, "a.txt");
        File.WriteAllText(a, "one");
        using var running = Listen();
        await using var pipe = new NamedPipeClientStream(".", _pipe, PipeDirection.InOut, PipeOptions.Asynchronous,
            System.Security.Principal.TokenImpersonationLevel.Identification);
        await pipe.ConnectAsync(3000);
        await pipe.WriteAsync(Encoding.UTF8.GetBytes(System.Text.Json.JsonSerializer.Serialize(new[] { a }) + "\n"));
        await pipe.ReadAsync(new byte[1]).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        if (_received.Task.IsCompleted)
            Assert.Empty((await _received.Task).Files);
    }
}
