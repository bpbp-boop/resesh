using Microsoft.UI.Dispatching;
using Resesh.App.ViewModels;
using Resesh.Core.Backend;
using Resesh.Core.Input;
using Resesh.Core.Models;
using Resesh.Terminal;

namespace Resesh.App.Terminal;

/// <summary>Console-era per-session behaviour layered over any terminal backend: legacy
/// byte translations, Logon Actions, and anti-idle.</summary>
public sealed partial class TerminalTabView
{
    private volatile ConsoleConnection? _console;
    private DispatcherQueueTimer? _antiIdleTimer;
    private long _lastActivityTicks;

    /// <summary>Per-connection state; replaced before a new connection can produce output so
    /// replies and filters never cross a reconnect.</summary>
    private sealed class ConsoleConnection(TerminalCompatibilityFilter compatibility)
    {
        public readonly object Gate = new();
        public TerminalCompatibilityFilter Compatibility { get; } = compatibility;
        public LogonAutomation? Logon { get; set; }
        public PastePromptWaiter? PromptWaiter { get; set; }
        public Action<byte[]> Write { get; set; } = _ => { };

        public void Clear()
        {
            lock (Gate)
            {
                Logon = null;
                PromptWaiter = null;
                Write = _ => { };
            }
        }

        public void ClearLogon()
        {
            lock (Gate)
                Logon = null;
        }
    }

    private bool IgnoreTitleChanges => _console is { } console && console.Compatibility.IgnoreTitleChanges;

    private void PrepareConsoleConnection()
    {
        _antiIdleTimer?.Stop();
        _console?.Clear();
        _console = new ConsoleConnection(new TerminalCompatibilityFilter(Session.Compatibility));
        _lastActivityTicks = Environment.TickCount64;
    }

    /// <summary>Creates the connection's Logon Action runner before the backend opens, so
    /// output produced while the shell starts is not missed.</summary>
    private void CreateLogonAutomation(Session target, string? secret)
    {
        var console = _console;
        if (console is null)
            return;
        var actions = target.LogonActions ?? [];
        if (actions.Count == 0 && !target.LogonSendInitialCarriageReturn)
        {
            console.ClearLogon();
            return;
        }
        if (LogonAutomation.Validate(actions, target.Username, secret) is { } error)
        {
            console.ClearLogon();
            ScheduleConsoleNotice(error);
            return;
        }
        var runner = new LogonAutomation(
            actions,
            target.LogonSendInitialCarriageReturn,
            bytes => console.Write(bytes),
            target.Username,
            secret);
        lock (console.Gate)
            console.Logon = runner;
    }

    private void ScheduleConsoleNotice(string message)
    {
        DispatcherQueue.TryPost(() =>
        {
            if (!_disposed)
                _terminal.WriteNotice(message);
        });
    }

    /// <summary>Called once a connection has been adopted: starts Logon Actions (after any
    /// initial CR) and arms anti-idle if the session asks for it.</summary>
    private void StartConsoleFeatures()
    {
        if (_console is { } console)
        {
            LogonAutomation? logon;
            lock (console.Gate)
                logon = console.Logon;
            logon?.Start();
        }
        _lastActivityTicks = Environment.TickCount64;
        UpdateAntiIdle();
    }

    private void ClearConsoleLogon() => _console?.ClearLogon();

    private static void WriteToConnection(TerminalConnectionLifetime connection, ITerminalBackend backend, byte[] data)
    {
        if (data.Length == 0 || connection.Token.IsCancellationRequested)
            return;
        try
        {
            backend.Write(data);
        }
        catch (Exception exception) when (exception is ObjectDisposedException or IOException or InvalidOperationException
            or System.Net.Sockets.SocketException)
        {
        }
    }

    private void NoteUserActivity() => _lastActivityTicks = Environment.TickCount64;

    private void UpdateAntiIdle()
    {
        if (_disposed)
            return;
        _antiIdleTimer ??= CreateAntiIdleTimer();
        _antiIdleTimer.Stop();
        if (_tab.State != TabConnectionState.Connected || Session.IsLocal || Session.AntiIdle is not { Enabled: true } settings
            || settings.Validate(Session.Kind) is not null)
            return;
        _antiIdleTimer.Interval = TimeSpan.FromSeconds(settings.IntervalSeconds);
        _antiIdleTimer.Start();
    }

    private DispatcherQueueTimer CreateAntiIdleTimer()
    {
        var timer = DispatcherQueue.CreateTimer();
        timer.IsRepeating = false;
        timer.OnTick(AntiIdleTick);
        return timer;
    }

    private void AntiIdleTick()
    {
        if (_disposed || _tab.State != TabConnectionState.Connected)
            return;
        if (Session.AntiIdle is not { Enabled: true } settings || settings.Validate(Session.Kind) is not null)
            return;
        var interval = TimeSpan.FromSeconds(settings.IntervalSeconds);
        var now = Environment.TickCount64;
        var elapsed = TimeSpan.FromMilliseconds(now - _lastActivityTicks);
        if (elapsed < interval)
        {
            _antiIdleTimer!.Interval = interval - elapsed;
            _antiIdleTimer.Start();
            return;
        }
        // A full-screen program or a slow paste owns the input stream; try again next interval.
        if (_pacedPaste is null && !_terminal.IsAlternateScreen)
        {
            if (settings.Mode == AntiIdleMode.NoOp)
            {
                if (_transport.Backend is IProtocolNoOp noOp)
                    noOp.SendNoOp();
            }
            else
            {
                try
                {
                    var payload = TerminalSendString.Decode(settings.Text);
                    if (payload.Length > 0 && _console is { } console)
                        console.Write(payload);
                }
                catch (FormatException)
                {
                }
            }
        }
        _lastActivityTicks = now;
        _antiIdleTimer!.Interval = interval;
        _antiIdleTimer.Start();
    }
}
