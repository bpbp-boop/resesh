namespace Resesh.Core.Ssh;

/// <summary>
/// Coalesces dead-peer fallback checks across all open SSH sessions and jump chains onto
/// one shared 5-second timer instead of creating a separate unaligned <see cref="Timer"/>
/// per connection. Stops its timer as soon as the last connection unregisters.
/// </summary>
internal static class SshWatchdog
{
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(5000);

    private static readonly Lock Gate = new();
    private static readonly List<Action> Checks = [];
    private static ITimer? s_timer;

    /// <summary>Clock/timer source; injectable for deterministic tests.</summary>
    internal static TimeProvider Time { get; set; } = TimeProvider.System;

    public static IDisposable Register(Action check)
    {
        lock (Gate)
        {
            Checks.Add(check);
            s_timer ??= Time.CreateTimer(Tick, null, Interval, Interval);
        }
        return new Registration(check);
    }

    private static void Unregister(Action check)
    {
        ITimer? toDispose = null;
        lock (Gate)
        {
            Checks.Remove(check);
            if (Checks.Count == 0)
            {
                toDispose = s_timer;
                s_timer = null;
            }
        }
        toDispose?.Dispose();
    }

    private static void Tick(object? state)
    {
        Action[] snapshot;
        lock (Gate)
        {
            if (Checks.Count == 0)
                return;
            snapshot = [.. Checks];
        }
        foreach (var check in snapshot)
        {
            try
            {
                check();
            }
            catch
            {
                // One failing connection check must never stop the shared watchdog.
            }
        }
    }

    private sealed class Registration(Action check) : IDisposable
    {
        private Action? _check = check;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _check, null) is { } check)
                Unregister(check);
        }
    }
}
