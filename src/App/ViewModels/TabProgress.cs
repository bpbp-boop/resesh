using Resesh.Core.Agents;
using Resesh.Core.Models;

namespace Resesh.App.ViewModels;

/// <summary>Terminal reports belong to the running command. A file transfer
/// can span several commands and keeps its own progress until it finishes.</summary>
internal sealed class TabProgress(TabViewModel tab) : IDisposable
{
    private TerminalProgress _terminal;
    private TerminalProgress _program;
    private TerminalProgress _transfer;
    private bool _disposed;

    public void Terminal(string payload)
    {
        if (TerminalProgress.ParseOsc9(payload, _terminal) is { } progress)
            Update(ref _terminal, progress);
    }

    public void Program(ProgramStatus? status)
    {
        if (status?.AsTerminalProgress() is { } progress)
            Update(ref _program, progress);
    }

    public void Transfer(TerminalProgress progress) => Update(ref _transfer, progress);

    // Called inline on the UI thread. Posting a second time could put the reset
    // behind a progress report from the next command already in the queue.
    public void CommandEnded()
    {
        if (_disposed || (_terminal == default && _program == default))
            return;
        _terminal = _program = default;
        tab.Progress = _transfer;
    }

    private void Update(ref TerminalProgress source, TerminalProgress value)
    {
        if (_disposed || value == source)
            return;
        source = value;
        tab.Progress = TerminalProgress.Combine(_terminal, _program, _transfer);
    }

    public void Dispose()
    {
        _disposed = true;
        tab.Progress = TerminalProgress.None;
    }
}
