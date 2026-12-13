using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Resesh.Core.Local;
using Resesh.App.Interop;
using Resesh.Core.Models;
using Resesh.Core.Sftp;
using Resesh.Core.Ssh;
using Windows.ApplicationModel.DataTransfer;

namespace Resesh.App.Controls;

/// <summary>
/// The per-tab file pane. Local sessions use the Windows filesystem directly. SSH
/// sessions use a lazily connected SFTP channel and optional SSHFS Explorer access.
/// One operation runs at a time.
/// </summary>
public sealed partial class FilePaneView : UserControl, IDisposable
{
    private readonly Func<Session> _session;
    private readonly Func<CancellationToken, Task<SftpSession>>? _connectFactory;
    private readonly Func<string, Task> _openInExplorer;
    private readonly LocalFileSystem? _localFiles;

    private readonly TextBox _pathBox = new()
    {
        PlaceholderText = "/",
        VerticalAlignment = VerticalAlignment.Center,
        IsSpellCheckEnabled = false,
    };
    private readonly ListView _list = new() { SelectionMode = ListViewSelectionMode.Extended };
    private readonly ProgressRing _loading = new() { IsActive = false, Width = 36, Height = 36 };
    private readonly TextBlock _emptyText = new()
    {
        Text = "Empty folder",
        Opacity = 0.55,
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
        Visibility = Visibility.Collapsed,
    };
    private readonly StackPanel _errorPanel;
    private readonly TextBlock _errorText = new() { TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center };
    private readonly Grid _transferStrip;
    private readonly ProgressBar _transferBar = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _transferText = new()
    {
        VerticalAlignment = VerticalAlignment.Center,
        FontSize = 12,
        TextTrimming = TextTrimming.CharacterEllipsis,
    };
    private readonly TextBlock _statusText = new()
    {
        FontSize = 12,
        TextWrapping = TextWrapping.Wrap,
        Visibility = Visibility.Collapsed,
        Margin = new Thickness(8, 2, 8, 6),
    };
    private readonly MenuFlyout _menu = new();
    private MenuFlyoutItem _open = null!, _download = null!, _downloadOpen = null!, _rename = null!,
        _permissions = null!, _delete = null!, _mkdir = null!, _uploadFiles = null!, _refresh = null!;

    private SftpSession? _sftp;
    private string _currentPath = "/";
    private readonly FilePaneActivity _activity = new();
    private CancellationTokenSource? _opCts;
    private CancellationTokenSource? _navCts;
    private readonly TransferProgressBuffer _transferProgress = new();
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _transferTimer;
    private RemoteFileEntry? _menuEntry;
    private bool IsDisposed => _activity.State == FilePaneState.Disposed;
    private bool IsBusy => _activity.IsBusy;

    public event Action? CloseRequested;

    /// <summary>The header asked to jump to the terminal's current folder; the owning
    /// terminal resolves it, since only it knows the shell's working directory.</summary>
    public event Action? TerminalFolderRequested;

    /// <summary>Transfer progress for the owning tab's header and the taskbar. Raised at the
    /// strip's sampling rate, and with <see cref="TerminalProgress.None"/> when it ends.</summary>
    public event Action<TerminalProgress>? TransferProgressChanged;

    public string CurrentPath => _currentPath;

    public FilePaneView(
        Func<Session> session, Func<CancellationToken, Task<SftpSession>> connectFactory, Func<string, Task> openInExplorer)
        : this(session, connectFactory, openInExplorer, localFiles: null)
    {
    }

    public FilePaneView(Func<Session> session, Func<string, Task> openInExplorer)
        : this(session, connectFactory: null, openInExplorer,
            new LocalFileSystem(session().Local?.StartingDirectory))
    {
    }

    private FilePaneView(
        Func<Session> session,
        Func<CancellationToken, Task<SftpSession>>? connectFactory,
        Func<string, Task> openInExplorer,
        LocalFileSystem? localFiles)
    {
        _session = session;
        _connectFactory = connectFactory;
        _openInExplorer = openInExplorer;
        _localFiles = localFiles;
        _transferTimer = DispatcherQueue.CreateTimer();
        _transferTimer.Interval = TimeSpan.FromMilliseconds(100);
        _transferTimer.IsRepeating = true;
        _transferTimer.OnTick(RenderTransferProgress);
        _pathBox.PlaceholderText = localFiles is null ? "/" : @"C:\";
        // Compact rows in the codebase's tree style (default ListViewItems are 40px tall).
        var itemStyle = new Style(typeof(ListViewItem));
        itemStyle.Setters.Add(new Setter(Control.MinHeightProperty, 26d));
        itemStyle.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(8, 1, 8, 1)));
        // A custom ItemContainerStyle drops the theme default's Stretch — without it each
        // row grid collapses to its content width and the columns go ragged.
        itemStyle.Setters.Add(new Setter(Control.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch));
        _list.ItemContainerStyle = itemStyle;
        _list.RightTapped += List_RightTapped;
        _list.KeyDown += (_, e) =>
        {
            if (e.Key == Windows.System.VirtualKey.Back)
            {
                e.Handled = true;
                _ = NavigateAsync(ParentPath(_currentPath));
            }
        };

        _errorPanel = new StackPanel
        {
            Spacing = 12,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            MaxWidth = 280,
            Visibility = Visibility.Collapsed,
        };
        var retry = new Button { Content = "Retry", HorizontalAlignment = HorizontalAlignment.Center };
        // Before the first successful listing there is no meaningful current path — retry to home.
        retry.Click += (_, _) => _ = NavigateAsync(_activity.RetryTarget(_currentPath).Path);
        _errorPanel.Children.Add(_errorText);
        _errorPanel.Children.Add(retry);

        var cancel = IconButton("", "Cancel transfer", () => _opCts?.Cancel());
        _transferStrip = new Grid { Padding = new Thickness(8, 4, 8, 4), Visibility = Visibility.Collapsed, ColumnSpacing = 8 };
        _transferStrip.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _transferStrip.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var transferInfo = new StackPanel { Spacing = 2 };
        transferInfo.Children.Add(_transferText);
        transferInfo.Children.Add(_transferBar);
        _transferStrip.Children.Add(transferInfo);
        Grid.SetColumn(cancel, 1);
        _transferStrip.Children.Add(cancel);

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        root.Children.Add(BuildToolbar());

        var listHost = new Grid();
        listHost.Children.Add(_list);
        listHost.Children.Add(_emptyText);
        listHost.Children.Add(_loading);
        listHost.Children.Add(_errorPanel);
        Grid.SetRow(listHost, 1);
        root.Children.Add(listHost);

        Grid.SetRow(_transferStrip, 2);
        root.Children.Add(_transferStrip);
        Grid.SetRow(_statusText, 3);
        root.Children.Add(_statusText);

        var frame = new Border
        {
            Child = root,
            BorderThickness = new Thickness(1, 0, 0, 0),
        };
        ThemeResources.SetBrush(frame, Border.BorderBrushProperty, "DividerStrokeColorDefaultBrush");
        ThemeResources.SetBrush(frame, Border.BackgroundProperty, "LayerFillColorDefaultBrush");
        Content = frame;

        BuildMenu();

        // Remote panes accept Explorer drag-in as uploads. Local panes already display
        // the same filesystem, so a drop must not copy a path onto itself.
        if (_localFiles is null)
        {
            AllowDrop = true;
            DragOver += (_, e) =>
            {
                if (e.DataView.Contains(StandardDataFormats.StorageItems) && !IsBusy)
                {
                    e.AcceptedOperation = DataPackageOperation.Copy;
                    e.DragUIOverride.Caption = $"Upload to {_currentPath}";
                }
            };
            Drop += Pane_Drop;
        }

        Loaded += (_, _) =>
        {
            if (!_activity.HasListing && !_activity.IsBusy)
                _ = NavigateAsync(null);
        };
    }

    private UIElement BuildToolbar()
    {
        var bar = new Grid { Padding = new Thickness(4), ColumnSpacing = 2 };
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var up = IconButton("", "Up one folder", () => _ = NavigateAsync(ParentPath(_currentPath)));
        var home = IconButton("", "Home folder", () => _ = NavigateAsync(null));
        Grid.SetColumn(home, 1);
        var terminalFolder = IconButton("", "Go to terminal folder", () => TerminalFolderRequested?.Invoke());
        Grid.SetColumn(terminalFolder, 2);
        _pathBox.KeyDown += (_, e) =>
        {
            if (e.Key == Windows.System.VirtualKey.Enter && !string.IsNullOrWhiteSpace(_pathBox.Text))
            {
                e.Handled = true;
                _ = NavigateAsync(_pathBox.Text.Trim());
            }
        };
        Grid.SetColumn(_pathBox, 3);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
        actions.Children.Add(IconButton("", "Refresh", () => _ = NavigateAsync(_currentPath)));
        actions.Children.Add(IconButton("", "New folder", () => _ = CreateFolderAsync()));
        if (_localFiles is null)
            actions.Children.Add(IconButton("", "Upload files…", () => _ = PickAndUploadAsync()));
        if (_localFiles is not null || SshfsIntegration.IsInstalled)
        {
            var tooltip = _localFiles is null ? "Open in Explorer (SSHFS-Win)" : "Open in Explorer";
            actions.Children.Add(IconButton("", tooltip, () => _ = OpenInExplorerAsync()));
        }
        actions.Children.Add(IconButton("", "Close file pane", () => CloseRequested?.Invoke()));
        Grid.SetColumn(actions, 4);

        bar.Children.Add(up);
        bar.Children.Add(home);
        bar.Children.Add(terminalFolder);
        bar.Children.Add(_pathBox);
        bar.Children.Add(actions);
        return bar;
    }

    private static Button IconButton(string glyph, string tooltip, Action action)
    {
        var button = new Button
        {
            Content = new FontIcon { Glyph = glyph, FontSize = 14 },
            Padding = new Thickness(7),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        ToolTipService.SetToolTip(button, tooltip);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, tooltip);
        button.Click += (_, _) => action();
        return button;
    }

    // ---- context menu ----

    private void BuildMenu()
    {
        MenuFlyoutItem Item(string text, Action action)
        {
            var item = new MenuFlyoutItem { Text = text };
            item.Click += (_, _) => action();
            return item;
        }

        _open = Item("Open", () =>
        {
            if (_menuEntry is { } entry)
                OpenEntry(entry);
        });
        _download = Item("Download…", () => _ = DownloadSelectionAsync());
        _downloadOpen = Item("Download && Open", () => _ = DownloadAndOpenAsync());
        _rename = Item("Rename…", () => _ = RenameAsync());
        _permissions = Item("Permissions…", () => _ = ChangePermissionsAsync());
        _delete = Item("Delete…", () => _ = DeleteSelectionAsync());
        _mkdir = Item("New Folder…", () => _ = CreateFolderAsync());
        _uploadFiles = Item("Upload Files Here…", () => _ = PickAndUploadAsync());
        _refresh = Item("Refresh", () => _ = NavigateAsync(_currentPath));

        _menu.Items.Add(_open);
        if (_localFiles is null)
        {
            _menu.Items.Add(_download);
            _menu.Items.Add(_downloadOpen);
        }
        _menu.Items.Add(new MenuFlyoutSeparator());
        _menu.Items.Add(_rename);
        if (_localFiles is null)
            _menu.Items.Add(_permissions);
        _menu.Items.Add(_delete);
        _menu.Items.Add(new MenuFlyoutSeparator());
        _menu.Items.Add(_mkdir);
        if (_localFiles is null)
            _menu.Items.Add(_uploadFiles);
        _menu.Items.Add(_refresh);
    }

    private void List_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        var entry = EntryFromOriginalSource(e.OriginalSource);
        _menuEntry = entry;
        if (entry is not null && !SelectedEntries().Contains(entry))
        {
            _list.SelectedItems.Clear();
            foreach (var item in _list.Items)
            {
                if (ReferenceEquals((item as FrameworkElement)?.Tag, entry))
                    _list.SelectedItems.Add(item);
            }
        }

        var selection = SelectedEntries();
        var single = selection.Count == 1 ? selection[0] : null;
        _open.Visibility = single is not null && (_localFiles is not null || single.IsDirectory)
            ? Visibility.Visible
            : Visibility.Collapsed;
        _download.IsEnabled = selection.Count > 0 && !IsBusy;
        _downloadOpen.Visibility = single is { IsDirectory: false } ? Visibility.Visible : Visibility.Collapsed;
        _downloadOpen.IsEnabled = !IsBusy;
        _rename.IsEnabled = single is not null && !IsBusy;
        _permissions.IsEnabled = single is not null && !IsBusy;
        _delete.IsEnabled = selection.Count > 0 && !IsBusy;
        _mkdir.IsEnabled = !IsBusy;
        _uploadFiles.IsEnabled = !IsBusy;
        _refresh.IsEnabled = !IsBusy;

        _menu.ShowAt(_list, e.GetPosition(_list));
        e.Handled = true;
    }

    private static RemoteFileEntry? EntryFromOriginalSource(object originalSource)
    {
        for (var d = originalSource as DependencyObject; d is not null; d = VisualTreeHelper.GetParent(d))
        {
            if (d is FrameworkElement { Tag: RemoteFileEntry entry })
                return entry;
        }
        return null;
    }

    private List<RemoteFileEntry> SelectedEntries() =>
        _list.SelectedItems
            .OfType<FrameworkElement>()
            .Select(e => e.Tag)
            .OfType<RemoteFileEntry>()
            .ToList();

    private string ParentPath(string path)
    {
        if (_localFiles is null)
            return RemotePath.Parent(path);
        return Directory.GetParent(path)?.FullName ?? path;
    }

    private void OpenEntry(RemoteFileEntry entry)
    {
        if (_localFiles is null || entry.IsDirectory || Directory.Exists(entry.FullPath))
        {
            _ = NavigateAsync(entry.FullPath);
            return;
        }

        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(entry.FullPath)
            {
                UseShellExecute = true,
            });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            ShowStatus($"Open failed: {ex.Message}", isError: true);
        }
    }

    /// <summary>Opens the current local directory directly, or mounts the remote directory
    /// through SSHFS before opening it.</summary>
    private async Task OpenInExplorerAsync()
    {
        ShowStatus(_localFiles is null ? "Connecting Explorer view (sshfs)…" : "Opening Explorer…", isError: false);
        try
        {
            await _openInExplorer(_currentPath);
            ShowStatus("Opened in Explorer.", isError: false);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            ShowStatus($"Explorer view failed: {ex.Message}", isError: true);
        }
    }

    // ---- connection + navigation ----

    /// <summary>Navigates to a directory (null = profile home) and refreshes the listing.
    /// A notice replaces the item-count status after a successful fallback. A navigation
    /// asked for while another loads cancels that one and runs next (the latest wins);
    /// while a file operation runs it is refused with a status line.</summary>
    public async Task NavigateAsync(string? path, string? notice = null)
    {
        var navigation = new FileNavigation(path, notice);
        switch (_activity.RequestNavigation(navigation))
        {
            case NavigationRequest.Queued:
                _navCts?.Cancel();
                return;
            case NavigationRequest.Refused:
                if (!IsDisposed)
                    ShowStatus("Another file operation is still running.", isError: true);
                return;
        }
        _loading.IsActive = true;
        while (true)
        {
            var listed = await LoadAsync(navigation);
            if (_activity.EndNavigation(listed) is not { } next)
                break;
            navigation = next;
        }
        if (!IsDisposed)
            _loading.IsActive = false;
    }

    /// <summary>One listing. True when it loaded; false when it failed or was cancelled.</summary>
    private async Task<bool> LoadAsync(FileNavigation navigation)
    {
        using var cts = new CancellationTokenSource();
        _navCts = cts;
        var token = cts.Token;
        _errorPanel.Visibility = Visibility.Collapsed;
        try
        {
            string target;
            IReadOnlyList<RemoteFileEntry> entries;
            if (_localFiles is { } localFiles)
            {
                target = localFiles.ResolveDirectory(navigation.Path, _currentPath);
                entries = await Task.Run(() => localFiles.ListDirectory(target), token).WaitAsync(token);
            }
            else
            {
                var sftp = await EnsureConnectedAsync(token);
                target = RemotePath.ResolveShellPath(navigation.Path, sftp.HomeDirectory, _currentPath) ??
                    throw new InvalidOperationException("Paths starting with ~user aren't supported. Type the full path.");
                entries = await Task.Run(() => sftp.ListDirectory(target), token).WaitAsync(token);
            }
            _currentPath = target;
            _pathBox.Text = target;
            PopulateList(entries);
            if (navigation.Notice is { } notice)
                ShowStatus(notice, isError: true);
            else
                ShowStatus($"{entries.Count} item{(entries.Count == 1 ? "" : "s")}", isError: false);
            return true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Superseded by a newer navigation, or the pane closed: that one reports.
            return false;
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            if (IsDisposed)
                return false;
            // A failed navigation keeps the listing already shown (even an empty folder);
            // only a pane that never loaded shows the retry overlay.
            if (!_activity.HasListing)
            {
                _errorText.Text = ex.Message;
                _errorPanel.Visibility = Visibility.Visible;
            }
            else
            {
                ShowStatus(navigation.Notice is { } failure ? $"{failure} Refresh failed: {ex.Message}" : ex.Message, isError: true);
            }
            return false;
        }
        finally
        {
            if (ReferenceEquals(_navCts, cts))
                _navCts = null;
        }
    }

    /// <summary>The pane's SFTP channel, connecting it when needed. A cancelled wait
    /// abandons a connect still in flight; whatever it produces is disposed.</summary>
    private async Task<SftpSession> EnsureConnectedAsync(CancellationToken token)
    {
        if (_sftp?.IsConnected == true)
            return _sftp;
        DisposeOffUiThread(_sftp);
        _sftp = null;
        var factory = _connectFactory
            ?? throw new InvalidOperationException("This pane has no SFTP connection factory.");
        var connect = factory(token);
        SftpSession sftp;
        try
        {
            sftp = await connect.WaitAsync(token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            _ = connect.ContinueWith(
                abandoned =>
                {
                    if (abandoned.IsCompletedSuccessfully)
                        abandoned.Result.Dispose();
                    else
                        _ = abandoned.Exception; // observed: nobody is waiting for it
                },
                CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            throw;
        }
        if (IsDisposed || token.IsCancellationRequested)
        {
            DisposeOffUiThread(sftp);
            throw new OperationCanceledException(token);
        }
        _sftp = sftp;
        return sftp;
    }

    /// <summary>
    /// The terminal's connection ended or was replaced. The pane's SFTP connection was made
    /// with that connection's login and route, so it goes too, with any listing or transfer
    /// running on it: the pane never keeps working on a connection the tab no longer has.
    /// The next navigation connects again through the factory, which follows the terminal.
    /// </summary>
    public void DropConnection(string? notice)
    {
        if (IsDisposed || _localFiles is not null)
            return;
        _navCts?.Cancel();
        _opCts?.Cancel();
        var sftp = _sftp;
        _sftp = null;
        DisposeOffUiThread(sftp);
        if (sftp is not null && notice is not null)
            ShowStatus(notice, isError: true);
    }

    /// <summary>SFTP teardown can block on the network, so it never runs on the UI thread.</summary>
    private static void DisposeOffUiThread(SftpSession? sftp)
    {
        if (sftp is not null)
            _ = Task.Run(sftp.Dispose);
    }

    private void PopulateList(IReadOnlyList<RemoteFileEntry> entries)
    {
        _list.Items.Clear();
        foreach (var entry in entries)
            _list.Items.Add(BuildRow(entry));
        _emptyText.Visibility = entries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private Grid BuildRow(RemoteFileEntry entry)
    {
        var row = new Grid { ColumnSpacing = 8, Tag = entry, Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(20) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(64) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(112) });

        var icon = new FontIcon
        {
            Glyph = entry.IsSymlink ? "" : entry.IsDirectory ? "" : "",
            FontSize = 14,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var name = new TextBlock
        {
            Text = entry.Name,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var details = _localFiles is null
            ? $"{entry.PermissionText}  {entry.Modified:yyyy-MM-dd HH:mm}"
            : entry.Modified.ToString("yyyy-MM-dd HH:mm");
        ToolTipService.SetToolTip(row, $"{entry.Name}\n{details}");
        var size = new TextBlock
        {
            Text = entry.IsDirectory ? "" : ByteSize.Format(entry.Size),
            Opacity = 0.55,
            FontSize = 12,
            TextAlignment = TextAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var modified = new TextBlock
        {
            Text = entry.Modified.ToString("yyyy-MM-dd HH:mm"),
            Opacity = 0.55,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(name, 1);
        Grid.SetColumn(size, 2);
        Grid.SetColumn(modified, 3);
        row.Children.Add(icon);
        row.Children.Add(name);
        row.Children.Add(size);
        row.Children.Add(modified);

        row.DoubleTapped += (_, e) =>
        {
            e.Handled = true;
            if (_localFiles is not null)
                OpenEntry(entry);
            else if (entry.IsDirectory || entry.IsSymlink)
                _ = NavigateAsync(entry.FullPath); // symlink-to-file navigation fails with a status line
            else
                _ = DownloadAndOpenAsync(entry);
        };
        return row;
    }

    // ---- operations (one at a time; transfers show the progress strip) ----

    private async Task RunOperationAsync(string failurePrefix, Func<SftpSession, CancellationToken, Task> work, bool refreshAfter = true)
    {
        if (!_activity.TryBeginOperation())
        {
            if (!IsDisposed)
                ShowStatus("Another file operation is still running.", isError: true);
            return;
        }
        string? failure = null;
        _opCts = new CancellationTokenSource();
        using var efficiencyInhibitor = App.InhibitProcessEfficiencyMode();
        _transferProgress.Start();
        _transferTimer.Start();
        try
        {
            var sftp = await EnsureConnectedAsync(_opCts.Token);
            await work(sftp, _opCts.Token);
        }
        catch (OperationCanceledException)
        {
            ShowStatus("Cancelled.", isError: false);
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            failure = $"{failurePrefix}: {ex.Message}";
            ShowStatus(failure, isError: true);
        }
        finally
        {
            _transferTimer.Stop();
            _transferProgress.Stop();
            _activity.EndOperation();
            _opCts.Dispose();
            _opCts = null;
            _transferStrip.Visibility = Visibility.Collapsed;
            TransferProgressChanged?.Invoke(TerminalProgress.None);
        }
        if (refreshAfter && !IsDisposed)
            await NavigateAsync(_currentPath, failure);
    }

    private static bool IsExpected(Exception ex) => SftpSession.IsSshError(ex)
        || ex is IOException or UnauthorizedAccessException
        or System.ComponentModel.Win32Exception or InvalidOperationException or ObjectDisposedException;

    private void ReportTransfer(string verb, string name, int index, int count, long done, long total)
    {
        // Called for every copy buffer on the worker. Never queue work per chunk.
        _transferProgress.Report(new(verb, name, index, count, done, total));
    }

    private void RenderTransferProgress()
    {
        if (IsDisposed || _transferProgress.TakeLatest() is not { } progress)
            return;
        var (verb, name, index, count, done, total) = progress;
        _transferStrip.Visibility = Visibility.Visible;
        TransferProgressChanged?.Invoke(TerminalProgress.FromTransfer(done, total, index, count));
        var position = count > 1 ? $" ({index}/{count})" : "";
        if (total > 0)
        {
            _transferBar.IsIndeterminate = false;
            _transferBar.Maximum = total;
            _transferBar.Value = Math.Min(done, total);
            _transferText.Text = $"{verb} {name}{position} — {ByteSize.Format(done)} / {ByteSize.Format(total)}";
        }
        else
        {
            _transferBar.IsIndeterminate = true;
            _transferText.Text = $"{verb} {name}{position}";
        }
    }

    private void ShowStatus(string message, bool isError)
    {
        _statusText.Text = message;
        _statusText.Opacity = isError ? 1.0 : 0.55;
        ThemeResources.SetBrush(_statusText, TextBlock.ForegroundProperty,
            isError ? "SystemFillColorCriticalBrush" : "TextFillColorPrimaryBrush");
        _statusText.Visibility = Visibility.Visible;
    }

    // ---- uploads ----

    private async Task PickAndUploadAsync()
    {
        try
        {
            var picker = new Windows.Storage.Pickers.FileOpenPicker();
            picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WindowHandle());
            var files = await picker.PickMultipleFilesAsync();
            if (IsDisposed || files.Count == 0)
                return;
            await UploadPathsAsync(files.Select(f => f.Path).Where(p => !string.IsNullOrEmpty(p)).ToList());
        }
        catch (Exception ex) when (IsExpected(ex) || ex is System.Runtime.InteropServices.COMException)
        {
            if (!IsDisposed)
                ShowStatus($"Upload failed: {ex.Message}", isError: true);
        }
    }

    private async void Pane_Drop(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems))
            return;
        var deferral = e.GetDeferral();
        try
        {
            var items = await e.DataView.GetStorageItemsAsync();
            var paths = items.Select(i => i.Path).Where(p => !string.IsNullOrEmpty(p)).ToList();
            if (paths.Count < items.Count)
                ShowStatus("Some dropped items have no filesystem path and were skipped.", isError: true);
            if (paths.Count > 0)
                await UploadPathsAsync(paths);
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or IOException or UnauthorizedAccessException)
        {
            ShowStatus($"Upload failed: {ex.Message}", isError: true);
        }
        finally
        {
            deferral.Complete();
        }
    }

    /// <summary>Uploads local files/folders (recursively) into the current directory.</summary>
    private async Task UploadPathsAsync(IReadOnlyList<string> localPaths)
    {
        var target = _currentPath;
        await RunOperationAsync("Upload failed", async (sftp, token) =>
        {
            // Plan first off the UI thread so large dropped directory trees never freeze input,
            // then confirm overwrites once.
            var (files, directories) = await Task.Run(() =>
            {
                var plannedFiles = new List<(string Local, string Remote, long Size)>();
                var plannedDirectories = new List<string>();
                foreach (var local in localPaths)
                {
                    token.ThrowIfCancellationRequested();
                    var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(local));
                    if (Directory.Exists(local))
                        PlanLocalDirectory(local, RemotePath.Join(target, name), plannedFiles, plannedDirectories, token);
                    else if (File.Exists(local))
                        plannedFiles.Add((local, RemotePath.Join(target, name), new FileInfo(local).Length));
                }
                RemotePath.ValidateUploadTargets(plannedDirectories.Concat(plannedFiles.Select(file => file.Remote)));
                return (plannedFiles, plannedDirectories);
            }, token);
            if (files.Count == 0 && directories.Count == 0)
                return;

            var clashes = await Task.Run(() =>
            {
                var paths = new HashSet<string>(StringComparer.Ordinal);
                foreach (var group in files.GroupBy(f => RemotePath.Parent(f.Remote)))
                {
                    token.ThrowIfCancellationRequested();
                    if (!sftp.DirectoryExists(group.Key))
                        continue;
                    var taken = sftp.ListDirectory(group.Key).Select(x => x.Name).ToHashSet(StringComparer.Ordinal);
                    foreach (var file in group)
                        if (taken.Contains(RemotePath.FileName(file.Remote)))
                            paths.Add(file.Remote);
                }
                return paths;
            }, token);
            if (clashes.Count > 0 && !await ConfirmAsync(
                    "Overwrite Files",
                    $"{clashes.Count} file{(clashes.Count == 1 ? " already exists" : "s already exist")} in {target} and will be overwritten.",
                    "Overwrite"))
                return;

            var index = 0;
            await Task.Run(() =>
            {
                foreach (var dir in directories)
                {
                    token.ThrowIfCancellationRequested();
                    if (!sftp.DirectoryExists(dir))
                        sftp.CreateDirectory(dir);
                }
                foreach (var (local, remote, sizeBytes) in files)
                {
                    token.ThrowIfCancellationRequested();
                    index++;
                    var name = RemotePath.FileName(remote);
                    ReportTransfer("Uploading", name, index, files.Count, 0, sizeBytes);
                    sftp.Upload(local, remote, done => ReportTransfer("Uploading", name, index, files.Count, done, sizeBytes),
                        token, overwrite: clashes.Contains(remote));
                }
            }, token);
            ShowStatus($"Uploaded {files.Count} file{(files.Count == 1 ? "" : "s")}.", isError: false);
        });
    }

    private static void PlanLocalDirectory(
        string localDir, string remoteDir, List<(string, string, long)> files, List<string> directories, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        directories.Add(remoteDir);
        foreach (var dir in Directory.EnumerateDirectories(localDir))
            PlanLocalDirectory(dir, RemotePath.Join(remoteDir, Path.GetFileName(dir)), files, directories, token);
        foreach (var file in Directory.EnumerateFiles(localDir))
        {
            token.ThrowIfCancellationRequested();
            files.Add((file, RemotePath.Join(remoteDir, Path.GetFileName(file)), new FileInfo(file).Length));
        }
    }

    // ---- downloads ----

    private async Task DownloadSelectionAsync()
    {
        var selection = SelectedEntries();
        if (selection.Count == 0)
            return;
        try
        {
            var picker = new Windows.Storage.Pickers.FolderPicker();
            picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WindowHandle());
            var folder = await picker.PickSingleFolderAsync();
            if (IsDisposed || folder is null)
                return;
            await DownloadEntriesAsync(selection, folder.Path, openAfter: false);
        }
        catch (Exception ex) when (IsExpected(ex) || ex is System.Runtime.InteropServices.COMException)
        {
            if (!IsDisposed)
                ShowStatus($"Download failed: {ex.Message}", isError: true);
        }
    }

    private async Task DownloadAndOpenAsync(RemoteFileEntry? entry = null)
    {
        entry ??= SelectedEntries().FirstOrDefault(e => !e.IsDirectory);
        if (entry is null || entry.IsDirectory)
            return;
        // Per-download temp folder so simultaneous "open" of same-named files never collide.
        var tempDir = Path.Combine(Path.GetTempPath(), "Resesh", "opened", Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        await DownloadEntriesAsync([entry], tempDir, openAfter: true);
    }

    private async Task DownloadEntriesAsync(IReadOnlyList<RemoteFileEntry> entries, string targetDir, bool openAfter)
    {
        await RunOperationAsync("Download failed", async (sftp, token) =>
        {
            // Plan the full file list up front (recursing into directories) for stable progress.
            var files = new List<(RemoteFileEntry Entry, string Local)>();
            var openTargets = new List<string>();
            var writtenPaths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            await Task.Run(() =>
            {
                var plannedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var entry in entries)
                {
                    var safeName = WindowsDownloadPath.ValidateName(entry.Name);
                    var localName = RemotePath.UniqueName(
                        safeName,
                        name =>
                        {
                            var candidate = WindowsDownloadPath.Combine(targetDir, targetDir, name);
                            return plannedPaths.Contains(candidate) || File.Exists(candidate) || Directory.Exists(candidate);
                        });
                    var localPath = WindowsDownloadPath.Combine(targetDir, targetDir, localName);
                    plannedPaths.Add(localPath);
                    if (entry.IsDirectory && !entry.IsSymlink)
                        PlanRemoteDirectory(sftp, entry.FullPath, localPath, targetDir, files, token);
                    else
                        files.Add((entry, localPath));
                    if (openAfter)
                        openTargets.Add(localPath);
                }

                var index = 0;
                foreach (var (entry, local) in files)
                {
                    token.ThrowIfCancellationRequested();
                    index++;
                    Directory.CreateDirectory(Path.GetDirectoryName(local)!);
                    ReportTransfer("Downloading", entry.Name, index, files.Count, 0, entry.Size);
                    // Download may pick "name (2).ext" when something appeared at the planned
                    // path since planning; open what was actually written.
                    var written = sftp.Download(
                        entry.FullPath, local,
                        done => ReportTransfer("Downloading", entry.Name, index, files.Count, done, entry.Size),
                        token);
                    writtenPaths[local] = written;
                }
            }, token);

            ShowStatus($"Downloaded {files.Count} file{(files.Count == 1 ? "" : "s")} to {targetDir}", isError: false);
            foreach (var planned in openTargets)
            {
                var path = writtenPaths.GetValueOrDefault(planned, planned);
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
            }
        }, refreshAfter: false);
    }

    private static void PlanRemoteDirectory(
        SftpSession sftp, string remoteDir, string localDir, string targetRoot,
        List<(RemoteFileEntry, string)> files, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Directory.CreateDirectory(localDir);
        var plannedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var child in sftp.ListDirectory(remoteDir))
        {
            var localName = RemotePath.UniqueName(
                WindowsDownloadPath.ValidateName(child.Name),
                name =>
                {
                    var candidate = WindowsDownloadPath.Combine(targetRoot, localDir, name);
                    return plannedPaths.Contains(candidate) || File.Exists(candidate) || Directory.Exists(candidate);
                });
            var childLocalPath = WindowsDownloadPath.Combine(targetRoot, localDir, localName);
            plannedPaths.Add(childLocalPath);
            if (child.IsDirectory && !child.IsSymlink)
                PlanRemoteDirectory(sftp, child.FullPath, childLocalPath, targetRoot, files, token);
            else
                files.Add((child, childLocalPath));
        }
    }

    private async Task RunLocalOperationAsync(string failurePrefix, Action<LocalFileSystem> work)
    {
        if (_localFiles is not { } localFiles)
            return;
        if (!_activity.TryBeginOperation())
        {
            if (!IsDisposed)
                ShowStatus("Another file operation is still running.", isError: true);
            return;
        }
        string? failure = null;
        try
        {
            await Task.Run(() => work(localFiles));
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            failure = $"{failurePrefix}: {ex.Message}";
            ShowStatus(failure, isError: true);
        }
        finally
        {
            _activity.EndOperation();
        }
        if (!IsDisposed)
            await NavigateAsync(_currentPath, failure);
    }

    /// <summary>Takes the trimmed name. Local names follow the download rule, so trailing dots
    /// and spaces and device names (CON, COM1) are refused here rather than by Windows.</summary>
    private bool IsInvalidName(string name) =>
        _localFiles is null ? !RemotePath.IsValidName(name) : !WindowsDownloadPath.IsValidName(name);

    // ---- rename / delete / mkdir / chmod ----

    private string InvalidNameMessage => _localFiles is null
        ? "That name can't be used: it is \".\" or \"..\", or contains '/'."
        : "That name can't be used on Windows: it contains a character such as \\ / : * ? \" < > |, ends in a dot or space, or is a device name like CON.";

    private async Task RenameAsync()
    {
        if (SelectedEntries() is not [{ } entry])
            return;
        var trimmed = (await PromptAsync("Rename", "New name", entry.Name))?.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed == entry.Name)
            return;
        if (IsInvalidName(trimmed))
        {
            ShowStatus(InvalidNameMessage, isError: true);
            return;
        }
        if (_localFiles is not null)
        {
            await RunLocalOperationAsync("Rename failed", files =>
                files.Rename(entry, Path.Combine(ParentPath(entry.FullPath), trimmed)));
            return;
        }
        await RunOperationAsync("Rename failed", (sftp, _) =>
            Task.Run(() => sftp.Rename(entry.FullPath, RemotePath.Join(RemotePath.Parent(entry.FullPath), trimmed))));
    }

    private async Task DeleteSelectionAsync()
    {
        var selection = SelectedEntries();
        if (selection.Count == 0)
            return;
        var what = selection.Count == 1
            ? $"\"{selection[0].Name}\""
            : $"{selection.Count} items";
        var isLocal = _localFiles is not null;
        var title = isLocal ? "Delete Local Files" : "Delete From Server";
        var location = isLocal ? _currentPath : _session().Host;
        if (!await ConfirmAsync(
                title,
                $"Permanently delete {what} from {location}? Folders are deleted with everything in them. This cannot be undone."))
            return;
        if (isLocal)
        {
            await RunLocalOperationAsync("Delete failed", files =>
            {
                foreach (var entry in selection)
                    files.Delete(entry);
            });
            return;
        }
        await RunOperationAsync("Delete failed", (sftp, token) => Task.Run(() =>
        {
            foreach (var entry in selection)
                sftp.Delete(entry, token);
        }, token));
    }

    private async Task CreateFolderAsync()
    {
        var trimmed = (await PromptAsync("New Folder", "Folder name", ""))?.Trim();
        if (string.IsNullOrEmpty(trimmed))
            return;
        if (IsInvalidName(trimmed))
        {
            ShowStatus(InvalidNameMessage, isError: true);
            return;
        }
        if (_localFiles is not null)
        {
            await RunLocalOperationAsync("Create folder failed", files =>
                files.CreateDirectory(Path.Combine(_currentPath, trimmed)));
            return;
        }
        var path = RemotePath.Join(_currentPath, trimmed);
        await RunOperationAsync("Create folder failed", (sftp, _) => Task.Run(() => sftp.CreateDirectory(path)));
    }

    private async Task ChangePermissionsAsync()
    {
        if (SelectedEntries() is not [{ } entry])
            return;
        var current = entry.Mode >= 0 ? entry.Mode.ToString() : "";
        var input = await PromptAsync(
            $"Permissions — {entry.Name}",
            "Octal mode, e.g. 644 or 755",
            current);
        if (input is null || input.Trim() == current)
            return;
        if (!UnixPermissions.TryParseOctal(input, out var mode))
        {
            ShowStatus($"\"{input.Trim()}\" is not a valid octal mode (expected e.g. 644).", isError: true);
            return;
        }
        await RunOperationAsync("Permission change failed", (sftp, _) =>
            Task.Run(() => sftp.ChangePermissions(entry.FullPath, mode)));
    }

    // ---- local dialog helpers (the pane lives inside a tab, not a window) ----

    private IntPtr WindowHandle() =>
        Microsoft.UI.Win32Interop.GetWindowFromWindowId(XamlRoot.ContentIslandEnvironment.AppWindowId);

    private Task<string?> PromptAsync(string title, string placeholder, string initial) =>
        Dialogs.TextPromptDialog.PromptAsync(XamlRoot, title, placeholder, initial);

    private Task<bool> ConfirmAsync(string title, string message, string primaryText = "Delete") =>
        Dialogs.ConfirmDialog.ConfirmAsync(XamlRoot, title, message, primaryText);

    public void Dispose()
    {
        if (IsDisposed)
            return;
        _activity.Dispose();
        _transferTimer.Stop();
        _transferProgress.Stop();
        _opCts?.Cancel();
        _navCts?.Cancel(); // a hung connect or listing stops waiting; its result is discarded
        _loading.IsActive = false;
        var sftp = _sftp;
        _sftp = null;
        DisposeOffUiThread(sftp);
    }
}
