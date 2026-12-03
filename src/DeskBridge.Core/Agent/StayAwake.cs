using DeskBridge.Core.Control;

namespace DeskBridge.Core.Agent;

/// <summary>
/// Keeps the connected machines awake while one of them is in use. A machine someone is using does not go to
/// sleep, but the others would (nobody touches them while the user works on another one): while this machine's
/// user is active it tells the others every <see cref="TellEvery"/> (<see cref="AwakeMessage"/>), and a machine
/// that heard it in the last <see cref="HoldFor"/> holds a power request so that Windows does not put it to sleep.
/// The coordinator also passes on what its clients say, so a laptop in use keeps the other laptops awake too.
/// Only the system is kept awake: displays still turn off as Windows has them set.
/// </summary>
/// <remarks>Pure state; <see cref="AgentHost"/> runs it with the clock, the idle time and the sessions.</remarks>
public sealed class StayAwake
{
    /// <summary>How often a machine in use tells the others.</summary>
    public static readonly TimeSpan TellEvery = TimeSpan.FromSeconds(30);

    /// <summary>The user touched this machine this recently: it is in use.</summary>
    public static readonly TimeSpan InUseWithin = TimeSpan.FromSeconds(60);

    /// <summary>How long one message keeps a machine awake (a few missed ones do not let it sleep).</summary>
    public static readonly TimeSpan HoldFor = TimeSpan.FromSeconds(100);

    private long? _heardAt, _clientHeardAt;

    /// <summary>
    /// Another machine said it is in use. <paramref name="fromClient"/>: one connected to this machine as to its
    /// coordinator, whose message (when it is not passed on already) is passed on to the others.
    /// </summary>
    public void Heard(AwakeMessage message, bool fromClient, long now)
    {
        _heardAt = now;
        if (fromClient && !message.Forwarded)
            _clientHeardAt = now;
    }

    /// <summary>Whether this machine must be kept awake now.</summary>
    public bool Hold(long now) => Recent(_heardAt, now);

    /// <summary>
    /// What to tell the other machines now (null: nothing): this machine is in use, or (forwarded) a client of
    /// this one said so.
    /// </summary>
    public AwakeMessage? ToTell(TimeSpan? idle, long now)
    {
        if (idle is { } i && i <= InUseWithin)
            return new AwakeMessage();
        return Recent(_clientHeardAt, now) ? new AwakeMessage(Forwarded: true) : null;
    }

    private static bool Recent(long? at, long now) => at is { } t && now - t <= (long)HoldFor.TotalMilliseconds;
}
