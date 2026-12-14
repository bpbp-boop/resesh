using Microsoft.UI.Dispatching;
using Resesh.App.ViewModels;
using Resesh.Core.Agents;
using Resesh.Core.Local;
using Resesh.Terminal;

namespace Resesh.App.Terminal;

/// <summary>Follows a local job until disconnect. All state except the shared
/// timer's registry belongs to the tab's dispatcher.</summary>
internal sealed class LocalAgentMonitor(DispatcherQueue dispatcher, AgentTracker agent,
    TabConnection transport, Action<IReadOnlyList<string>> publish) : IDisposable
{
    private DispatcherQueue DispatcherQueue => dispatcher;
    private bool _disposed;
    private LocalTerminalSession? _watchedLocalJob;
    private DispatcherQueueTimer? _agentDebounce;
    private DispatcherQueueTimer? _agentPoll;
    private bool _agentPollBusy;
    private bool _agentPollAgain;
    private int _agentGeneration;
    private long _lastAgentScanTicks;
    private bool _renderingPaused;
    private bool _systemSuspended;

    // Job-object notifications are best-effort on Windows (packets can be dropped under load),
    // so all event-watched local tabs share one 30-second reconciliation timer that stops
    // completely when suspended or when no visible / agent-active local tabs remain.
    private static readonly TimeSpan LocalAgentReconcileInterval = TimeSpan.FromSeconds(30);
    private static readonly Lock s_agentReconcileGate = new();
    private static readonly HashSet<LocalAgentMonitor> s_agentReconcileTabs = [];
    private static Timer? s_agentReconcileTimer;

    /// <summary>
    /// Local tabs learn their agent from job-object membership: the processes inside this
    /// shell's own job. It needs no shell integration, works for PowerShell and cmd (whose
    /// prompts the command-mark regex deliberately can't discover), and — unlike any screen
    /// heuristic — an agent's disappearance is as definite as its arrival.
    /// Uses best-effort Windows job-object completion notifications as the fast path paired
    /// with one shared 30-second reconciliation timer across eligible local tabs; falls back
    /// to a 2-second timer only if completion-port registration failed.
    /// </summary>
    public void Start()
    {
        if (_disposed)
            return;
        if (agent.Suppressed || transport.Backend is not LocalTerminalSession { IsRunning: true } local)
        {
            DetachLocalJobWatch();
            _agentPoll?.Stop();
            return;
        }
        if (local.SupportsJobProcessEvents)
        {
            _agentPoll?.Stop();
            if (!ReferenceEquals(_watchedLocalJob, local))
            {
                DetachLocalJobWatch();
                _watchedLocalJob = local;
                local.JobProcessesChanged += OnLocalJobProcessesChanged;
            }
            UpdateRegistration();
            _ = PollLocalAgentProcessesAsync();
            return;
        }
        _agentPoll ??= CreateAgentPollTimer();
        if (!_systemSuspended && !_agentPoll.IsRunning)
            _agentPoll.Start();
    }

    private void OnLocalJobProcessesChanged()
    {
        if (_disposed)
            return;
        DispatcherQueue.TryPost(ScheduleLocalAgentRefresh);
    }

    private void ScheduleLocalAgentRefresh()
    {
        if (_disposed || agent.Suppressed || transport.Backend is not LocalTerminalSession { IsRunning: true })
            return;
        if (_agentDebounce is null)
        {
            _agentDebounce = DispatcherQueue.CreateTimer();
            _agentDebounce.Interval = TimeSpan.FromMilliseconds(150);
            _agentDebounce.IsRepeating = false;
            _agentDebounce.OnTick(() => _ = PollLocalAgentProcessesAsync());
        }
        _agentDebounce.Stop();
        _agentDebounce.Start();
    }

    private void DetachLocalJobWatch()
    {
        if (_watchedLocalJob is not null)
        {
            _watchedLocalJob.JobProcessesChanged -= OnLocalJobProcessesChanged;
            _watchedLocalJob = null;
        }
        _agentDebounce?.Stop();
        UpdateRegistration();
    }

    public void UpdateRegistration()
    {
        var eligible = !_disposed
            && !_systemSuspended
            && !agent.Suppressed
            && _watchedLocalJob is { IsRunning: true, SupportsJobProcessEvents: true }
            && (!_renderingPaused || agent.Current.Key is not null);
        lock (s_agentReconcileGate)
        {
            if (eligible)
            {
                if (s_agentReconcileTabs.Add(this) && s_agentReconcileTimer is null)
                {
                    s_agentReconcileTimer = new Timer(
                        static _ => ReconcileLocalAgentTabs(),
                        state: null,
                        LocalAgentReconcileInterval,
                        LocalAgentReconcileInterval);
                }
            }
            else if (s_agentReconcileTabs.Remove(this) && s_agentReconcileTabs.Count == 0)
            {
                s_agentReconcileTimer?.Dispose();
                s_agentReconcileTimer = null;
            }
        }
    }

    private static void ReconcileLocalAgentTabs()
    {
        LocalAgentMonitor[] snapshot;
        lock (s_agentReconcileGate)
        {
            if (s_agentReconcileTabs.Count == 0)
                return;
            snapshot = [.. s_agentReconcileTabs];
        }
        foreach (var tab in snapshot)
            tab.DispatcherQueue.TryPost(tab.ReconcileLocalAgentOnUiThread);
    }

    private void ReconcileLocalAgentOnUiThread()
    {
        if (_disposed || _systemSuspended || agent.Suppressed || _watchedLocalJob is not { IsRunning: true })
            return;
        if (_renderingPaused && agent.Current.Key is null)
            return;
        // Skip when a recent job-object notification already scanned this shell.
        if (Environment.TickCount64 - _lastAgentScanTicks < (long)LocalAgentReconcileInterval.TotalMilliseconds - 5_000)
            return;
        _ = PollLocalAgentProcessesAsync();
    }

    private DispatcherQueueTimer CreateAgentPollTimer()
    {
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromSeconds(2);
        timer.IsRepeating = true;
        timer.OnTick(() => _ = PollLocalAgentProcessesAsync());
        return timer;
    }

    private async Task PollLocalAgentProcessesAsync()
    {
        if (_disposed)
            return;
        if (_agentPollBusy)
        {
            _agentPollAgain = true;
            return;
        }
        if (transport.Backend is not LocalTerminalSession { IsRunning: true } local || agent.Suppressed)
        {
            DetachLocalJobWatch();
            _agentPoll?.Stop();
            return;
        }
        var generation = _agentGeneration;
        _agentPollBusy = true;
        try
        {
            // Off the UI thread: one kernel call plus a direct per-PID image-name lookup.
            var names = await Task.Run(local.GetJobProcessNames);
            if (!_disposed
                && generation == _agentGeneration
                && ReferenceEquals(transport.Backend, local)
                && local.IsRunning
                && !agent.Suppressed)
            {
                _lastAgentScanTicks = Environment.TickCount64;
                publish(names);
            }
        }
        catch (Exception ex)
        {
            TerminalSurface.TraceHook?.Invoke($"agent poll: {ex.Message}");
        }
        finally
        {
            _agentPollBusy = false;
            var rerun = _agentPollAgain;
            _agentPollAgain = false;
            if (rerun
                && !_disposed
                && generation == _agentGeneration
                && ReferenceEquals(transport.Backend, local)
                && local.IsRunning
                && !agent.Suppressed)
            {
                _ = PollLocalAgentProcessesAsync();
            }
        }
    }

    public void SetRenderingPaused(bool paused)
    {
        _renderingPaused = paused;
        UpdateRegistration();
        if (!paused)
        {
            if (!_systemSuspended
                && !agent.Suppressed
                && _watchedLocalJob is { IsRunning: true }
                && Environment.TickCount64 - _lastAgentScanTicks >= (long)LocalAgentReconcileInterval.TotalMilliseconds)
            {
                _ = PollLocalAgentProcessesAsync();
            }
        }
    }

    public void SetSystemSuspended(bool suspended)
    {
        _systemSuspended = suspended;
        UpdateRegistration();
        if (suspended)
            _agentPoll?.Stop();
        else if (transport.Backend is LocalTerminalSession { IsRunning: true, SupportsJobProcessEvents: false } && !agent.Suppressed)
            _agentPoll?.Start();
        else if (!_renderingPaused && !agent.Suppressed && _watchedLocalJob is { IsRunning: true })
            _ = PollLocalAgentProcessesAsync();
    }

    public void Stop()
    {
        _agentGeneration++;
        _agentPollAgain = false;
        DetachLocalJobWatch();
        _agentPoll?.Stop();
    }

    public void Dispose()
    {
        _disposed = true;
        Stop();
    }
}
