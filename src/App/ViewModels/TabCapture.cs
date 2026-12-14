using Resesh.Core.Recording;
using Resesh.Core.Storage;

namespace Resesh.App.ViewModels;

/// <summary>Recording and instant rewind share a stream for the life of the tab,
/// including reconnects. The player may come and go without restarting capture.</summary>
internal sealed class TabCapture(TabViewModel tab, Action<Action> post, Action refreshRecordings,
    Action<string> notice) : IDisposable
{
    private (int Columns, int Rows) _size;
    private bool _confirming;
    private bool _disposed;
    public TerminalCapture? Source { get; private set; }
    public event Action? Changed;

    public void Initialize(int columns, int rows, AppSettings settings)
    {
        if (Source is not null || _disposed)
            return;
        _size = (columns, rows);
        Source = new TerminalCapture(columns, rows,
            maximumAge: RewindLimits.Age(settings.RewindMinutes),
            maximumBytes: RewindLimits.Bytes(settings.RewindMegabytes),
            retainForRewind: true);
        Source.RewindAvailabilityChanged += OnAvailabilityChanged;
        Source.RecordingChanged += OnRecordingChanged;
        Source.RecordingFailed += OnRecordingFailed;
        Publish();
        if (settings.AlwaysRecord)
        {
            try { StartRecording(settings); }
            catch (Exception exception)
            {
                notice($"Automatic recording could not start: {exception.Message}");
            }
        }
    }

    public void Resize(int columns, int rows)
    {
        if (Source is null || _size == (columns, rows) || columns <= 0 || rows <= 0)
            return;
        Source.CaptureResize(columns, rows, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        _size = (columns, rows);
    }

    public void ApplySettings(AppSettings settings) =>
        Source?.SetLimits(RewindLimits.Age(settings.RewindMinutes), RewindLimits.Bytes(settings.RewindMegabytes));

    public async Task ToggleRecordingAsync(Func<Task<bool>> confirm, Func<AppSettings> settings)
    {
        if (Source is null || _confirming)
            return;
        if (Source.IsRecording)
        {
            Source.StopRecording();
            return;
        }

        _confirming = true;
        try
        {
            // The tab can close while the confirmation dialog is up.
            if (await confirm() && !_disposed)
                StartRecording(settings());
        }
        finally
        {
            _confirming = false;
        }
    }

    private void StartRecording(AppSettings settings) =>
        Source?.StartRecording(settings.RecordingDirectory, tab.Session.Name, tab.Session.TerminalType);

    private void OnAvailabilityChanged() => post(Publish);

    private void OnRecordingChanged(bool recording, string? path) => post(() =>
    {
        Publish();
        refreshRecordings();
    });

    private void OnRecordingFailed(string path, string message) => post(() =>
    {
        if (!_disposed)
            notice(message);
    });

    // Notifications can come from the reader or a disk flush. Resolve the current
    // state on the UI thread so an older notification cannot undo a newer one.
    private void Publish()
    {
        if (Source is not { } capture)
            return;
        tab.IsRecording = capture.IsRecording;
        tab.HasRewind = capture.HasRewindData;
        Changed?.Invoke();
    }

    public void Dispose()
    {
        _disposed = true;
        if (Source is not { } capture)
            return;
        Source = null;
        capture.RewindAvailabilityChanged -= OnAvailabilityChanged;
        capture.RecordingChanged -= OnRecordingChanged;
        capture.RecordingFailed -= OnRecordingFailed;
        capture.Dispose();
    }
}
