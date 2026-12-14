using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Resesh.App.Controls;
using Resesh.App.ViewModels;

namespace Resesh.App.Terminal;

/// <summary>Owns one side pane and its divider. Closing the pane preserves its
/// directory, while ending the terminal connection drops the file channel.</summary>
internal sealed class TerminalFilePane(Grid host, TabViewModel tab, Func<FilePaneView> create,
    Action restoreFocus, Action changed) : IDisposable
{
    private const double DefaultFilePaneWidth = 340;
    private readonly FilePaneConnection _connection = new();
    private bool _disposed;
    private FilePaneView? _filePane;
    private CommunityToolkit.WinUI.Controls.GridSplitter? _paneSplitter;
    private Border? _paneSplitterLine;
    private ThemeVisualPalette _chromePalette = ThemeVisualPalette.For(App.CurrentTheme);
    private bool _paneSplitterActive;

    public FilePaneView? View => _filePane;

    public void ConnectionChanged()
    {
        switch (_connection.Change(tab.State, IsFilePaneOpen && _filePane!.IsLoaded))
        {
            case PaneAction.Drop:
                _filePane?.DropConnection("Disconnected. Reconnect the session to browse its files.");
                break;
            case PaneAction.Reset:
                _filePane?.DropConnection(null);
                break;
            case PaneAction.Refresh:
                _ = _filePane!.NavigateAsync(_filePane.CurrentPath);
                break;
        }
    }

    public void ApplyTheme(string theme)
    {
        _chromePalette = ThemeVisualPalette.For(theme);
        ApplyPaneSplitterTheme();
    }

    public bool IsFilePaneOpen => _filePane is not null && host.ColumnDefinitions[2].Width.Value > 0;

    public void ToggleFilePane()
    {
        if (!tab.Capabilities.FilePane)
            return;
        if (IsFilePaneOpen)
            HideFilePane();
        else
            ShowFilePane();
    }

    /// <summary>Opens (or reveals) the pane; a non-null <paramref name="initialPath"/> also
    /// navigates there. A non-null <paramref name="notice"/> is shown in the pane's status
    /// line once the listing lands (instead of the item count).</summary>
    public void ShowFilePane(string? initialPath = null, string? notice = null)
    {
        if (_disposed || !tab.Capabilities.FilePane)
            return;
        var wasOpen = IsFilePaneOpen;
        if (_filePane is null)
        {
            _filePane = create();
            _filePane.CloseRequested += HideFilePane;
            Grid.SetColumn(_filePane, 2);
            host.Children.Add(_filePane);

            _paneSplitter = new CommunityToolkit.WinUI.Controls.GridSplitter
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent),
                ResizeBehavior = CommunityToolkit.WinUI.Controls.GridSplitter.GridResizeBehavior.PreviousAndNext,
                ResizeDirection = CommunityToolkit.WinUI.Controls.GridSplitter.GridResizeDirection.Columns,
            };
            SplitterHitArea.Apply(_paneSplitter, columns: true);
            _paneSplitterLine = new Border
            {
                Width = 1,
                HorizontalAlignment = HorizontalAlignment.Center,
                Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(_chromePalette.Divider),
                IsHitTestVisible = false,
            };
            SplitterHighlight.Attach(_paneSplitter, SetPaneSplitterActive);
            host.ColumnDefinitions[1].Width = new GridLength(1);
            Grid.SetColumn(_paneSplitterLine, 1);
            host.Children.Add(_paneSplitterLine);
            Grid.SetColumn(_paneSplitter, 1);
            host.Children.Add(_paneSplitter);
        }

        if (!IsFilePaneOpen)
        {
            var width = App.Settings.Current.FilePaneWidth is { } saved and > 100 ? saved : DefaultFilePaneWidth;
            host.ColumnDefinitions[2].Width = new GridLength(width);
        }
        _paneSplitter!.Visibility = Visibility.Visible;
        _paneSplitterLine!.Visibility = Visibility.Visible;
        host.ColumnDefinitions[1].Width = new GridLength(1);
        UpdateFilePaneWidthLimit();
        _filePane.Visibility = Visibility.Visible;
        if (!wasOpen)
            changed();
        if (initialPath is not null || notice is not null)
            _ = _filePane.NavigateAsync(initialPath, notice);
        else if (_filePane.IsLoaded)
            _ = _filePane.NavigateAsync(_filePane.CurrentPath);
    }

    private void SetPaneSplitterActive(bool active)
    {
        if (_paneSplitterLine is null)
            return;
        _paneSplitterActive = active;
        ApplyPaneSplitterTheme();
        SplitterHighlight.SetLineThickness(_paneSplitterLine, columns: true, active);
    }

    public void UpdateFilePaneWidthLimit()
    {
        // Keep at least 65% of each terminal group for terminal output. MaxWidth clamps
        // the layout without overwriting the user's preferred width when the window shrinks.
        if (host.ActualWidth > 0)
            host.ColumnDefinitions[2].MaxWidth = Math.Min(480, host.ActualWidth * 0.35);
    }

    private void ApplyPaneSplitterTheme()
    {
        if (_paneSplitterLine is null)
            return;
        _paneSplitterLine.Background = _paneSplitterActive
            ? ThemeResources.Brush(_paneSplitterLine, "SessionSplitterHoverBrush")
            : new Microsoft.UI.Xaml.Media.SolidColorBrush(_chromePalette.Divider);
    }

    public void HideFilePane()
    {
        if (!IsFilePaneOpen)
            return;
        SaveFilePaneWidth();
        host.ColumnDefinitions[2].Width = new GridLength(0);
        host.ColumnDefinitions[1].Width = new GridLength(0);
        _filePane!.Visibility = Visibility.Collapsed;
        _paneSplitter!.Visibility = Visibility.Collapsed;
        _paneSplitterLine!.Visibility = Visibility.Collapsed;
        changed();
        restoreFocus();
    }

    private void SaveFilePaneWidth()
    {
        var width = host.ColumnDefinitions[2].Width.Value;
        if (width > 100 && Math.Abs(width - (App.Settings.Current.FilePaneWidth ?? 0)) > 1)
            App.SaveSettings(App.Settings.Current with { FilePaneWidth = width });
    }

    public void Dispose()
    {
        _disposed = true;
        try { if (IsFilePaneOpen) SaveFilePaneWidth(); }
        finally
        {
            _filePane?.Dispose();
            _filePane = null;
        }
    }
}
