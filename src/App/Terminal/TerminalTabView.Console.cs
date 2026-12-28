using Microsoft.UI.Dispatching;
using Resesh.App.ViewModels;
using Resesh.Core.Backend;
using Resesh.Core.Models;
using Resesh.Terminal;

namespace Resesh.App.Terminal;

/// <summary>Console-era per-session behaviour layered over any terminal backend: legacy
/// byte translations, Logon Actions, and anti-idle.</summary>
public sealed partial class TerminalTabView
{
    private TerminalCompatibilityFilter _compatibility = new(null);
    private LogonAutomation? _logon;
    private DispatcherQueueTimer? _antiIdleTimer;
    private long _lastActivityTicks;

    private void PrepareConsoleConnection()
    {
        _antiIdleTimer?.Stop();
        _logon = null;
        _compatibility = new TerminalCompatibilityFilter(Session.Compatibility);
        _lastActivityTicks = Environment.TickCount64;
    }

    /// <summary>Creates the connection's Logon Action runner before the backend opens, so
    /// output produced while the shell starts is not missed.</summary>
    private void CreateLogonAutomation(Session target, string? secret)
    {
        _logon = target.LogonActions is { Count: > 0 } actions
            ? new LogonAutomation(
                actions,
                target.LogonSendInitialCarriageReturn,
                bytes => _transport.Write(bytes),
                target.Username,
                secret)
            : null;
    }

    /// <summary>Called once a connection has been adopted: starts Logon Actions (after any
    /// initial CR) and arms anti-idle if the session asks for it.</summary>
    private void StartConsoleFeatures()
    {
        _logon?.Start();
        _lastActivityTicks = Environment.TickCount64;
        UpdateAntiIdle();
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
                    if (payload.Length > 0)
                        _transport.Write(payload);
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
