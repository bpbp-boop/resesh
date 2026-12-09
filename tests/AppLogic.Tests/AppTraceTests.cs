using Resesh.App;
using Resesh.App.ViewModels;
using Resesh.Core.Models;

namespace Resesh.AppLogic.Tests;

public sealed class AppTraceTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("app-trace-tests").FullName;

    public void Dispose()
    {
        AppTrace.ResetForTests();
        Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public void DataProfile_ParsesTraceOptionWithoutAddingToRelaunchCommand()
    {
        var profile = DataProfile.Parse(["Resesh.App.exe", "--trace", "--background"]);
        Assert.True(profile.IsTraceEnabled);
        Assert.True(profile.IsBackground);
        Assert.True(profile.IsDefault);
        Assert.DoesNotContain("--trace", profile.RelaunchCommand(@"C:\Resesh\Resesh.App.exe"));
    }

    [Fact]
    public void Write_KeepsBoundedRingBufferAndRotatesWhenFileEnabled()
    {
        AppTrace.ResetForTests();
        AppTrace.Configure(_dir, fileLoggingEnabled: false);
        for (var i = 0; i < 80; i++)
            AppTrace.Write($"msg-{i}");

        Assert.False(File.Exists(Path.Combine(_dir, AppTrace.FileName)));
        var recent = AppTrace.RecentEntries();
        Assert.Equal(64, recent.Count);
        Assert.Contains("msg-79", recent[^1]);

        AppTrace.Configure(_dir, fileLoggingEnabled: true, maxBytes: 64);
        AppTrace.Write(new string('a', 80));
        AppTrace.Write("after-rotate");

        Assert.Contains("after-rotate", File.ReadAllText(Path.Combine(_dir, AppTrace.FileName)));
        Assert.Contains(new string('a', 80), File.ReadAllText(Path.Combine(_dir, AppTrace.RotatedFileName)));
    }

    [Fact]
    public void AppPageTabs_DoNotMasqueradeAsLocalSessions()
    {
        var env = new ViewModelEnvironment
        {
            CurrentTheme = () => "dark",
            ResolveTheme = theme => theme,
            ShowAgentIcons = () => true,
            IsSessionVisible = _ => true,
            ApplySessionSettings = _ => { },
            ReportError = ex => throw ex,
            RecentSessionIds = () => [],
            SaveRecentSessionIds = _ => { },
            RecordingDirectory = () => _dir,
        };
        foreach (var page in new[] { AppPage.Welcome, AppPage.Settings, AppPage.Import })
        {
            var tab = TabViewModel.CreateAppPage(page, env);
            Assert.True(tab.IsAppPage);
            Assert.True(tab.IsInert);
            Assert.False(tab.IsLocal);
            Assert.Same(SessionCapabilities.None, tab.Capabilities);
            Assert.False(tab.Capabilities.FilePane);
            Assert.False(tab.Capabilities.LocalWorkingFolder);
            Assert.False(tab.Capabilities.Tunnels);
        }
    }
}
