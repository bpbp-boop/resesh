using System.ComponentModel;

namespace Resesh.App.ViewModels;

internal interface ITabActionSource
{
    event Action? FilePaneOpenChanged;
    event Action? CommandsPanelOpenChanged;
    event Action? CaptureStateChanged;
    bool IsFilePaneOpen { get; }
    bool IsCommandsPanelOpen { get; }
    bool IsRecording { get; }
    bool CanRecord { get; }
    bool IsRewinding { get; }
    bool CanRewind { get; }
    bool HasFileExplorer { get; }
}

/// <summary>The selected tab can acquire or replace its view after selection.
/// Observe both lifetimes so a moved terminal stops updating its old pane.</summary>
internal sealed class TabActions(Action refresh) : IDisposable
{
    private TabViewModel? _tab;
    private ITabActionSource? _view;
    private bool _disposed;

    public bool CanShowCommands => _tab is { IsLocked: false } && _view is not null;
    public bool CanShowFiles => CanShowCommands && _tab!.Capabilities.FilePane;
    public bool CanRecord => CanShowCommands && _view!.CanRecord;
    public bool CanRewind => CanShowCommands && _view!.CanRewind;
    public bool HasFileExplorer => _view?.HasFileExplorer == true;
    public bool IsFilePaneOpen => _view?.IsFilePaneOpen == true;
    public bool IsCommandsPanelOpen => _view?.IsCommandsPanelOpen == true;
    public bool IsRecording => _view?.IsRecording == true;
    public bool IsRewinding => _view?.IsRewinding == true;

    public void Observe(TabViewModel? tab)
    {
        if (_disposed)
            return;
        if (!ReferenceEquals(_tab, tab))
        {
            if (_tab is not null)
                _tab.PropertyChanged -= OnTabChanged;
            _tab = tab;
            if (tab is not null)
                tab.PropertyChanged += OnTabChanged;
        }
        var view = tab?.View as ITabActionSource;
        if (ReferenceEquals(_view, view))
            return;
        if (_view is not null)
        {
            _view.FilePaneOpenChanged -= refresh;
            _view.CommandsPanelOpenChanged -= refresh;
            _view.CaptureStateChanged -= refresh;
        }
        _view = view;
        if (view is not null)
        {
            view.FilePaneOpenChanged += refresh;
            view.CommandsPanelOpenChanged += refresh;
            view.CaptureStateChanged += refresh;
        }
    }

    private void OnTabChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!ReferenceEquals(sender, _tab))
            return;
        if (e.PropertyName == nameof(TabViewModel.View))
            Observe(_tab);
        else if (e.PropertyName is not (nameof(TabViewModel.Session) or nameof(TabViewModel.IsLocked)
                 or nameof(TabViewModel.State) or nameof(TabViewModel.IsGroupFocused)))
            return;
        refresh();
    }

    public void Dispose()
    {
        Observe(null);
        _disposed = true;
    }
}
