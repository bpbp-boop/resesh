using Resesh.Core.Models;
using Resesh.Core.Storage;

namespace Resesh.Core.Tests;

public sealed class SessionBulkEditTests
{
    private static Session Ssh(string name = "web-01", string folder = "") =>
        new() { Name = name, Host = name, FolderPath = folder, Username = "admin" };

    private static Session Local(string name = "PowerShell") =>
        new() { Name = name, Kind = SessionKind.Local, Local = new LocalTarget { Executable = "pwsh.exe" } };

    [Fact]
    public void PortAndJumpHost_LeaveSerialSessionsAlone()
    {
        var serial = new Session
        {
            Name = "console",
            Kind = SessionKind.Serial,
            Port = 0,
            Serial = new SerialTarget { PortName = "COM3" },
        };
        var edit = new SessionBulkEdit { Port = 2222, SetJumpHost = true, JumpHostId = Guid.NewGuid() };

        Assert.Same(serial, edit.Apply(serial));
    }

    [Fact]
    public void EmptyEdit_ChangesNothing()
    {
        var session = Ssh();
        var edit = new SessionBulkEdit();

        Assert.True(edit.IsEmpty);
        Assert.Same(session, edit.Apply(session));
        Assert.Empty(edit.ApplyTo([session]));
    }

    [Fact]
    public void Identity_ReplacesAnOwnLoginAndDropsItsUsername()
    {
        var identity = Guid.NewGuid();
        var session = Ssh() with { AuthMethod = AuthMethod.PrivateKey, PrivateKeyId = Guid.NewGuid() };

        var edited = new SessionBulkEdit { Login = SessionLogin.Identity, IdentityId = identity }.Apply(session);

        Assert.Equal(SessionLogin.Identity, edited.Login);
        Assert.Equal(identity, edited.IdentityId);
        Assert.Equal("", edited.Username);
        Assert.Equal(AuthMethod.Password, edited.AuthMethod);
        Assert.Null(edited.PrivateKeyId);
    }

    [Fact]
    public void Identity_CanKeepTheUsernameAsAnOverride()
    {
        var edit = new SessionBulkEdit { Login = SessionLogin.Identity, IdentityId = Guid.NewGuid(), KeepUsernames = true };

        Assert.Equal("admin", edit.Apply(Ssh()).Username);
    }

    [Fact]
    public void Inherit_ClearsAChosenIdentity()
    {
        var session = Ssh() with { Username = "", IdentityId = Guid.NewGuid() };

        var edited = new SessionBulkEdit { Login = SessionLogin.Inherit }.Apply(session);

        Assert.Equal(SessionLogin.Inherit, edited.Login);
        Assert.Null(edited.IdentityId);
    }

    [Fact]
    public void LoginAndPort_SkipSessionsWithoutThem()
    {
        var telnet = Ssh("bbs") with { Kind = SessionKind.Telnet, Port = 23, Username = "" };
        var local = Local();
        var edit = new SessionBulkEdit { Login = SessionLogin.Identity, IdentityId = Guid.NewGuid(), Port = 2222, Persistent = true };

        var editedTelnet = edit.Apply(telnet);

        Assert.Equal(SessionLogin.Own, editedTelnet.Login);
        Assert.Equal(2222, editedTelnet.Port);
        Assert.False(editedTelnet.Persistent);
        Assert.Same(local, edit.Apply(local));
    }

    [Theory]
    [InlineData(SessionKeeper.Agent)]
    [InlineData(SessionKeeper.ExperimentalAgent)]
    public void Keeper_OnlyAppliesToPersistentSshSessions(SessionKeeper keeper)
    {
        var edit = new SessionBulkEdit { Keeper = keeper };
        Assert.False(edit.IsEmpty);
        Assert.Equal(SessionKeeper.Tmux, edit.Apply(Ssh()).Keeper);
        var telnet = Ssh("bbs") with { Kind = SessionKind.Telnet };
        Assert.Same(telnet, edit.Apply(telnet));

        var enabled = (edit with { Persistent = true }).Apply(Ssh());
        Assert.True(enabled.Persistent);
        Assert.Equal(keeper, enabled.Keeper);
        Assert.Same(enabled, new SessionBulkEdit { Persistent = true }.Apply(enabled));
        Assert.Equal(SessionKeeper.Tmux, new SessionBulkEdit { Persistent = false }.Apply(enabled).Keeper);
        Assert.Equal(SessionKeeper.Tmux, new SessionBulkEdit { Keeper = SessionKeeper.Tmux }.Apply(enabled).Keeper);
    }

    [Fact]
    public void SwitchingBackToTheStandardAgentClearsTheExperimentalChoice()
    {
        var session = Ssh() with { Persistent = true, Keeper = SessionKeeper.ExperimentalAgent };
        var standard = new SessionBulkEdit { Keeper = SessionKeeper.Agent }.Apply(session);
        Assert.True(standard.SessionAgent);
        Assert.False(standard.ExperimentalAgent);
    }

    [Fact]
    public void Persistent_IsNotTurnedOnWithPowerShellIntegration()
    {
        var session = Ssh() with { ShellIntegration = ShellIntegrationMode.PowerShell };

        Assert.False(new SessionBulkEdit { Persistent = true }.Apply(session).Persistent);
    }

    [Fact]
    public void PersistentSkipped_NamesTheSessionsTheRuleKeepsAsTheyAre()
    {
        var powerShell = Ssh("ps") with { ShellIntegration = ShellIntegrationMode.PowerShell };
        var bash = Ssh("bash") with { ShellIntegration = ShellIntegrationMode.Bash };
        Session[] sessions = [powerShell, bash, Local()];

        Assert.Equal([powerShell], new SessionBulkEdit { Persistent = true }.PersistentSkipped(sessions));
        Assert.Empty(new SessionBulkEdit { Persistent = false }.PersistentSkipped(sessions));
        Assert.False(SessionRules.CanBePersistent(ShellIntegrationMode.PowerShell));
    }

    [Fact]
    public void Theme_KeepsOtherOverridesAndClearsBackToTheAppSetting()
    {
        var session = Ssh() with { Overrides = new TerminalOverrides { FontSize = 18 } };

        var themed = new SessionBulkEdit { SetTheme = true, Theme = "light" }.Apply(session);
        var cleared = new SessionBulkEdit { SetTheme = true }.Apply(Ssh() with { Overrides = new TerminalOverrides { Theme = "light" } });

        Assert.Equal(new TerminalOverrides { FontSize = 18, Theme = "light" }, themed.Overrides);
        Assert.Null(cleared.Overrides);
    }

    [Fact]
    public void ColorAndIcon_ApplyToEveryKindAndReportOnlyChangedSessions()
    {
        var red = Ssh("red") with { ColorTag = "#E74856" };
        var plain = Local();
        var edit = new SessionBulkEdit { SetColor = true, ColorTag = "#E74856", SetIcon = true, Icon = "linux" };

        var changed = new SessionBulkEdit { SetColor = true, ColorTag = "#E74856" }.ApplyTo([red, plain]);

        Assert.Equal([plain.Id], changed.Select(s => s.Id));
        Assert.Equal("linux", edit.Apply(plain).Icon);
    }

    [Fact]
    public void Duplicate_PicksNamesThatAreFreeInTheFolder()
    {
        var source = Ssh("web-01", "prod");
        var existing = new[] { source, Ssh("web-01 copy", "prod"), Ssh("web-01 copy 2", "staging") };

        var copies = SessionDuplicator.Duplicate([source, source], existing);

        Assert.Equal(["web-01 copy 2", "web-01 copy 3"], copies.Select(pair => pair.Copy.Name));
        Assert.All(copies, pair =>
        {
            Assert.NotEqual(source.Id, pair.Copy.Id);
            Assert.Equal(source with { Id = pair.Copy.Id, Name = pair.Copy.Name }, pair.Copy);
        });
    }

    [Fact]
    public void Duplicate_OfABuiltInProfileIsAnOrdinaryProfile()
    {
        var builtIn = Local() with { BuiltIn = true };

        var copy = SessionDuplicator.Duplicate([builtIn], [builtIn])[0].Copy;

        Assert.False(copy.BuiltIn);
        Assert.Equal("PowerShell copy", copy.Name);
    }
}
