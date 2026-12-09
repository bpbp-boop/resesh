using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Resesh.Core.Storage;
using Windows.ApplicationModel.DataTransfer;

namespace Resesh.App.Controls;

/// <summary>An open-source project resesh is built on, with its license.</summary>
public sealed record AboutCredit(string Name, string License, string Url)
{
    public Uri Uri => new(Url);
}

/// <summary>The About section of Settings: version, system details, links, and credits.</summary>
public sealed partial class AboutView : UserControl
{
    private static readonly AboutCredit[] Credits =
    [
        new("Ghostty (libghostty-vt)", "MIT", "https://github.com/ghostty-org/ghostty"),
        new("Windows Terminal ConPTY (OpenConsole)", "MIT", "https://github.com/microsoft/terminal"),
        new("iTerm2-Color-Schemes (Mark Badolato)", "MIT", "https://github.com/mbadolato/iTerm2-Color-Schemes"),
        new("SSH.NET", "MIT", "https://github.com/sshnet/SSH.NET"),
        new("zmx", "MIT", "https://github.com/neurosnap/zmx"),
        new("Windows App SDK and WinUI", "MIT", "https://github.com/microsoft/WindowsAppSDK"),
        new("Windows Community Toolkit", "MIT", "https://github.com/CommunityToolkit/Windows"),
        new("Vortice.Windows", "MIT", "https://github.com/amerkoleci/Vortice.Windows"),
        new("Microsoft.Data.Sqlite", "MIT", "https://github.com/dotnet/efcore"),
        new("Lucide", "ISC", "https://lucide.dev/"),
        new("Simple Icons", "CC0", "https://simpleicons.org/"),
    ];

    private readonly string _dataFolder = Program.DataDirectory;
    private readonly string _logsFolder = Program.LogDirectory;
    private int _copyFeedbackVersion;

    public AboutView()
    {
        InitializeComponent();
        AppIcon.Source = new BitmapImage(new Uri(Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico")))
        {
            DecodePixelWidth = 64,
        };

        var version = AppBuildInfo.VersionText;
        if (AppBuildInfo.Commit is { } commit)
            version += $" · {commit}";
        VersionLine.Text = $"{version} · {AppBuildInfo.Architecture}";

        WindowsValue.Text = AppBuildInfo.WindowsText;
        RuntimeValue.Text = AppBuildInfo.DotNetText;
        WindowsAppSdkValue.Text = AppBuildInfo.WindowsAppSdkVersion ?? "";
        WindowsAppSdkCard.Visibility = PresentationValues.Visible(AppBuildInfo.WindowsAppSdkVersion is not null);
        GhosttyValue.Text = AppBuildInfo.GhosttyVersion is { } ghostty ? $"libghostty-vt {ghostty}" : "";
        GhosttyCard.Visibility = PresentationValues.Visible(AppBuildInfo.GhosttyVersion is not null);

        WebsiteCard.Tag = AppBuildInfo.WebsiteUrl;
        WebsiteCard.Description = Display(AppBuildInfo.WebsiteUrl);
        ReleasesCard.Tag = AppBuildInfo.ReleasesUrl;
        IssuesCard.Tag = AppBuildInfo.IssuesUrl;
        SourceCard.Tag = AppBuildInfo.SourceUrl;
        SourceCard.Description = Display(AppBuildInfo.SourceUrl);
        LicenseCard.Tag = AppBuildInfo.LicenseUrl;

        DataFolderCard.Description = _dataFolder;
        LogsFolderCard.Description = _logsFolder;
        CreditsList.ItemsSource = Credits;
    }

    /// <summary>An address as the card shows it: "resesh.net", not "https://resesh.net/".</summary>
    private static string Display(string url)
    {
        var uri = new Uri(url);
        return (uri.Host + uri.AbsolutePath).TrimEnd('/');
    }

    private void CopyDetails_Click(object sender, RoutedEventArgs e)
    {
        var details = AppBuildInfo.DetailsText();
        var workingSetMb = Environment.WorkingSet / (1024.0 * 1024.0);
        details += $"{Environment.NewLine}Memory: {workingSetMb:0.0} MB";
        if (AppTrace.FileLoggingEnabled)
            details += $"{Environment.NewLine}Tracing: enabled ({AppTrace.RecentEntries().Count} recent events)";
        if (!Resesh.Terminal.TextClipboard.TryCopy(details))
            return;

        // Brief confirmation in place, then back to the normal label.
        var version = ++_copyFeedbackVersion;
        CopyDetailsIcon.Glyph = "";
        CopyDetailsText.Text = "Copied";
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromSeconds(2);
        timer.IsRepeating = false;
        timer.OnTick(() =>
        {
            if (version != _copyFeedbackVersion)
                return;
            CopyDetailsIcon.Glyph = "";
            CopyDetailsText.Text = "Copy details";
        });
        timer.Start();
    }

    private void Link_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string url })
            Launch(url);
    }

    private void DataFolder_Click(object sender, RoutedEventArgs e) => OpenFolder(_dataFolder);

    private void LogsFolder_Click(object sender, RoutedEventArgs e) => OpenFolder(_logsFolder);

    private static void Launch(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            App.ReportRecoverableError(exception);
        }
    }

    private static void OpenFolder(string folder)
    {
        try
        {
            Directory.CreateDirectory(folder);
            var startInfo = new ProcessStartInfo { FileName = "explorer.exe", UseShellExecute = false };
            startInfo.ArgumentList.Add(folder);
            Process.Start(startInfo);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or System.ComponentModel.Win32Exception)
        {
            App.ReportRecoverableError(exception);
        }
    }
}
