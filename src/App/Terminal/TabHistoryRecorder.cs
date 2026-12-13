using Microsoft.UI.Dispatching;
using Resesh.App.ViewModels;
using Resesh.Core.History;
using Resesh.Core.Storage;
using Resesh.Terminal;

namespace Resesh.App.Terminal;

/// <summary>One tab's command context and write error reporting. An unsaved session
/// has a temporary ID, which must never split history comparisons by connection.</summary>
internal sealed class TabHistoryRecorder(TabViewModel tab, Func<string?> directory, DispatcherQueue dispatcher)
{
    private readonly TabHistoryContext _context = new(tab, App.Store);
    private string? _enterDirectory;
    private string? _historyDirectory;
    private bool _historyWriteFailed;

    public void Enter() => _enterDirectory = directory();

    public void Started()
    {
        _historyDirectory = _enterDirectory ?? directory();
        _enterDirectory = null;
    }

    public void Reset() => _enterDirectory = _historyDirectory = null;

    public void Record(TerminalCommandRecord record, long generation)
    {
        if (!App.Settings.Current.WithOverrides(tab.Session.Overrides).KeepCommandHistory)
            return;
        var entry = _context.NewEntry() with
        {
            // The command's own prompt beats the tab's folder, which may have moved on.
            WorkingDirectory = record.Directory ?? _historyDirectory ?? directory(),
            Command = record.CommandLine,
            ExitCode = record.ExitCode,
            Exact = record.Exact,
            StartedAt = DateTimeOffset.FromUnixTimeMilliseconds(record.StartedUnixMs).ToLocalTime(),
            EndedAt = record.EndedUnixMs is { } ended
                ? DateTimeOffset.FromUnixTimeMilliseconds(ended).ToLocalTime()
                : null,
            Output = record.Output,
            OutputTruncated = record.OutputTruncated,
            OutputLost = record.OutputLost,
        };
        _ = Task.Run(() =>
        {
            try { App.History.Append(entry, generation); }
            catch (Exception exception) when (CommandHistoryStore.IsStorageFailure(exception))
            {
                // Report once per tab; a full disk would otherwise raise a notice per command.
                dispatcher.TryPost(() =>
                {
                    if (_historyWriteFailed)
                        return;
                    _historyWriteFailed = true;
                    App.ReportRecoverableError(exception);
                });
            }
        });
    }
}
