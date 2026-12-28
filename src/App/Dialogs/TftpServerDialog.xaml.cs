using System.Net;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Resesh.Core.Tftp;

namespace Resesh.App.Dialogs;

/// <summary>Starts and stops the optional built-in TFTP server. The server lives while this
/// dialog is open and stops as soon as the dialog closes.</summary>
public sealed partial class TftpServerDialog : ContentDialog
{
    private static readonly Guid FolderPickerClientId = new("0c40f3b6-1d48-4b8b-9a39-7b64309d3e91");
    private const int MaxLogCharacters = 24_000;
    private TftpServer? _server;
    private Task? _shutdownTask;
    private volatile bool _closed;
    private volatile int _generation;
    private bool _stopping;

    private TftpServerDialog()
    {
        InitializeComponent();
        DialogTheme.Apply(this);
        if (string.IsNullOrEmpty(RootFolderBox.Text))
        {
            var downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            RootFolderBox.Text = Directory.Exists(downloads)
                ? downloads
                : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }
    }

    public static async Task ManageAsync(XamlRoot xamlRoot)
    {
        var dialog = new TftpServerDialog { XamlRoot = xamlRoot };
        await dialog.ShowModalAsync();
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        var hwnd = Microsoft.UI.Win32Interop.GetWindowFromWindowId(XamlRoot.ContentIslandEnvironment.AppWindowId);
        var path = Interop.Win32FileDialog.PickFolder(hwnd, FolderPickerClientId,
            Directory.Exists(RootFolderBox.Text) ? RootFolderBox.Text : Path.GetTempPath(), "Select the TFTP root folder");
        if (!string.IsNullOrEmpty(path))
            RootFolderBox.Text = path;
    }

    private async void StartStop_Click(object sender, RoutedEventArgs e)
    {
        if (_stopping)
            return;
        if (_server is not null)
        {
            await StopServerAsync();
            return;
        }
        var root = RootFolderBox.Text.Trim();
        if (!Directory.Exists(root))
        {
            ShowStatus("The root folder does not exist.", error: true);
            return;
        }
        var addressText = BindAddressBox.Text.Trim();
        if (addressText.Length == 0)
            addressText = "0.0.0.0";
        if (!IPAddress.TryParse(addressText, out var address))
        {
            ShowStatus("Enter an IP address to listen on, such as 0.0.0.0 or 127.0.0.1.", error: true);
            return;
        }
        var port = double.IsNaN(PortBox.Value) ? 69 : Math.Clamp((int)PortBox.Value, 1, 65535);
        var generation = ++_generation;
        var server = new TftpServer(new TftpServerOptions
        {
            BindAddress = address,
            Port = port,
            RootDirectory = root,
            AllowUpload = AllowUploadToggle.IsOn,
            AllowOverwrite = AllowOverwriteToggle.IsOn,
            LogPath = string.IsNullOrWhiteSpace(LogPathBox.Text) ? null : LogPathBox.Text.Trim(),
        }, line => AppendLog(generation, line));
        try
        {
            server.Start();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or InvalidOperationException or System.Net.Sockets.SocketException)
        {
            server.Dispose();
            ShowStatus(exception.Message, error: true);
            return;
        }
        _server = server;
        SetConfigurationEnabled(false);
        StartStopButton.Content = "Stop";
        ShowStatus($"Listening on {address}:{server.Port}.", error: false);
    }

    private void SetConfigurationEnabled(bool enabled)
    {
        RootFolderBox.IsEnabled = enabled;
        BrowseButton.IsEnabled = enabled;
        BindAddressBox.IsEnabled = enabled;
        PortBox.IsEnabled = enabled;
        AllowUploadToggle.IsEnabled = enabled;
        AllowOverwriteToggle.IsEnabled = enabled;
        LogPathBox.IsEnabled = enabled;
    }

    private void AppendLog(int generation, string line)
    {
        if (_closed || generation != _generation)
            return;
        DispatcherQueue.TryPost(() =>
        {
            if (_closed || generation != _generation)
                return;
            var text = LogBox.Text + line + Environment.NewLine;
            if (text.Length > MaxLogCharacters)
            {
                var cut = text.Length - MaxLogCharacters;
                var newline = text.IndexOf('\n', cut);
                text = newline >= 0 && newline + 1 < text.Length
                    ? text[(newline + 1)..]
                    : text[^MaxLogCharacters..];
            }
            LogBox.Text = text;
            LogBox.Select(LogBox.Text.Length, 0);
        });
    }

    private void ShowStatus(string message, bool error)
    {
        StatusText.Text = message;
        ThemeResources.SetBrush(StatusText, TextBlock.ForegroundProperty,
            error ? "SystemFillColorCriticalBrush" : "TextFillColorSecondaryBrush");
    }

    private async Task StopServerAsync()
    {
        var server = _server;
        if (server is null)
            return;
        _server = null;
        _generation++;
        _stopping = true;
        StartStopButton.IsEnabled = false;
        SetConfigurationEnabled(false);
        var shutdown = Task.Run(server.Dispose);
        _shutdownTask = shutdown;
        try
        {
            await shutdown;
        }
        finally
        {
            if (ReferenceEquals(_shutdownTask, shutdown))
                _shutdownTask = null;
            _stopping = false;
            if (!_closed)
            {
                StartStopButton.IsEnabled = true;
                StartStopButton.Content = "Start";
                SetConfigurationEnabled(true);
                ShowStatus("Stopped.", error: false);
            }
        }
    }

    private async void Dialog_Closed(ContentDialog sender, ContentDialogClosedEventArgs args)
    {
        _closed = true;
        _generation++;
        var shutdown = _shutdownTask;
        if (shutdown is not null)
            await shutdown;
        else
            await StopServerAsync();
    }
}
