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
    private bool _closed;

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

    private void StartStop_Click(object sender, RoutedEventArgs e)
    {
        if (_server is not null)
        {
            StopServer();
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
        var server = new TftpServer(new TftpServerOptions
        {
            BindAddress = address,
            Port = port,
            RootDirectory = root,
            AllowUpload = AllowUploadToggle.IsOn,
            AllowOverwrite = AllowOverwriteToggle.IsOn,
            LogPath = string.IsNullOrWhiteSpace(LogPathBox.Text) ? null : LogPathBox.Text.Trim(),
        }, AppendLog);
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

    private void AppendLog(string line)
    {
        if (_closed)
            return;
        DispatcherQueue.TryPost(() =>
        {
            if (_closed)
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

    private void StopServer()
    {
        var server = _server;
        _server = null;
        StartStopButton.Content = "Start";
        SetConfigurationEnabled(true);
        server?.Dispose();
        ShowStatus("Stopped.", error: false);
    }

    private void Dialog_Closed(ContentDialog sender, ContentDialogClosedEventArgs args)
    {
        _closed = true;
        StopServer();
    }
}
