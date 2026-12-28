using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation;
using Resesh.App.ViewModels;
using Resesh.Core.Models;
using Resesh.Core.Serial;
using Resesh.Core.Ssh;
using Resesh.Core.Storage;

namespace Resesh.App.Dialogs;

public sealed partial class SessionEditDialog : ContentDialog
{
    // DisplayMemberPath reads properties by name; this generates that lookup for AOT.
    [WinRT.GeneratedBindableCustomProperty]
    private sealed partial class KeyChoice
    {
        public Guid Id { get; init; }
        public string Label { get; init; } = "";
    }

    // DisplayMemberPath reads properties by name; this generates that lookup for AOT.
    [WinRT.GeneratedBindableCustomProperty]
    private sealed partial class LoginChoice
    {
        public SessionLogin Login { get; init; }
        public Identity? Identity { get; init; }
        public string Label { get; init; } = "";
    }

    private readonly Session? _existing;
    private readonly Controls.SshAlgorithmPicker _algorithms = new(followsApp: true);
    private readonly SshKeyStore _keyStore;
    private readonly List<LogonAction> _logonActions = [];

    /// <summary>The saved session, or null if the dialog was cancelled.</summary>
    public Session? Result { get; private set; }

    /// <summary>New password to store, or null to leave the stored credential untouched.</summary>
    public string? Password { get; private set; }

    public SessionEditDialog(IEnumerable<string> folderPaths, Session? existing, string defaultFolder,
        SshKeyStore keyStore, string? notice = null,
        SessionSettingsTarget initialTarget = SessionSettingsTarget.General,
        SessionKind newKind = SessionKind.Ssh)
    {
        InitializeComponent();
        DialogTheme.Apply(this);
        SerialHint.Text = "Most console ports on network gear use 9600 8N1 with no flow control. Send Break ("
            + $"{AppShortcuts.Label(Resesh.Core.Input.ShortcutIds.SendBreak)}) interrupts a boot for password recovery. "
            + "If the cable is unplugged, the tab reconnects when it comes back.";
        _existing = existing;
        _keyStore = keyStore;
        TitleText.Text = existing is null ? "New session" : "Edit session";
        AutomationProperties.SetName(this, TitleText.Text); // the title is an element, not a string
        PasswordHint.Text = existing is null
            ? "Stored in Windows Credential Manager"
            : "Stored in Windows Credential Manager — leave blank to keep the current one";

        if (notice is not null)
        {
            ConnectedNote.Visibility = Visibility.Visible;
            ToolTipService.SetToolTip(ConnectedNote, notice);
            AutomationProperties.SetName(ConnectedNote, notice);
        }

        FolderBox.ItemsSource = folderPaths.ToList();
        FolderBox.Text = FolderPaths.Normalize(existing?.FolderPath ?? defaultFolder);

        AppearanceForm.Load(existing);

        PopulateIconPicker(existing?.Icon);
        PopulateKeyChoices(existing?.PrivateKeyId);
        // New sessions inherit the folder's login; saved ones keep whatever they had.
        PopulateLoginChoices(existing is null ? SessionLogin.Inherit : existing.Login, existing?.IdentityId);
        FolderBox.TextSubmitted += (_, _) => UpdateLoginFields();
        FolderBox.SelectionChanged += (_, _) => UpdateLoginFields();
        FolderBox.LostFocus += (_, _) => UpdateLoginFields();

        _updatingProtocol = true;
        ProtocolBox.SelectedIndex = (existing?.Kind ?? newKind) switch
        {
            SessionKind.Telnet => 1,
            SessionKind.Serial => 2,
            _ => 0,
        };
        PortBox.Value = IsTelnet ? TelnetDefaultPort : SshDefaultPort;
        _updatingProtocol = false;
        PopulateSerial(existing?.Serial);

        if (existing is not null)
        {
            NameBox.Text = existing.Name;
            HostBox.Text = existing.Host;
            PortBox.Value = existing.Port;
            UsernameBox.Text = existing.Username;
            AuthBox.SelectedIndex = (int)existing.AuthMethod;
            TelnetEncodingBox.SelectedIndex = existing.TelnetEncoding switch
            {
                TelnetTextEncoding.Utf8 => 1,
                TelnetTextEncoding.Cp437 => 2,
                _ => 0,
            };
            TelnetReport80x25Toggle.IsOn = existing.TelnetReport80x25;
            TelnetFixed80ColumnsToggle.IsOn = existing.TelnetFixed80Columns;
            var terminalIndex = TerminalTypeBox.Items.IndexOf(existing.TerminalType);
            if (terminalIndex >= 0)
                TerminalTypeBox.SelectedIndex = terminalIndex;
            else
                // Editable ComboBox resets Text set before it loads; apply it after.
                TerminalTypeBox.Loaded += (_, _) => TerminalTypeBox.Text = existing.TerminalType;
            PersistentToggle.IsOn = existing.Persistent;
            PersistenceBackendBox.SelectedIndex = existing.SessionAgent ? 1 : 0;
            DetachedSessionsBox.SelectedIndex = (int)existing.DetachedSessions;
            ShellIntegrationBox.SelectedIndex = existing.ShellIntegration switch
            {
                ShellIntegrationMode.Bash => 1,
                ShellIntegrationMode.Zsh => 2,
                ShellIntegrationMode.Fish => 3,
                ShellIntegrationMode.PowerShell => 4,
                _ => 0,
            };
            NotesBox.Text = existing.Notes;
            PasteLineDelayBox.Value = existing.PasteLineDelay;
            PasteCharacterDelayBox.Value = existing.PasteCharacterDelay;
            PastePromptBox.Text = existing.PastePromptText;
            if (existing.PastePromptTimeoutMs > 0)
                PastePromptTimeoutBox.Value = existing.PastePromptTimeoutMs;
            if (existing.AntiIdle is { } antiIdle)
            {
                AntiIdleToggle.IsOn = antiIdle.Enabled;
                AntiIdleSecondsBox.Value = antiIdle.IntervalSeconds;
                AntiIdleModeBox.SelectedIndex = antiIdle.Mode == AntiIdleMode.NoOp ? 1 : 0;
                AntiIdleTextBox.Text = antiIdle.Text;
            }
            else
            {
                AntiIdleTextBox.Text = " ";
            }
            LogonInitialCrToggle.IsOn = existing.LogonSendInitialCarriageReturn;
            _logonActions.AddRange(existing.LogonActions ?? []);
            RenderLogonActions();
            if (existing.Compatibility is { } compatibility)
            {
                LocalEchoToggle.IsOn = compatibility.LocalEcho;
                StripEighthBitToggle.IsOn = compatibility.StripEighthBit;
                TranslateCrToggle.IsOn = compatibility.TranslateCrToCrLf;
                IgnoreTitleToggle.IsOn = compatibility.IgnoreTitleChanges;
                AnswerbackBox.Text = compatibility.Answerback;
            }
        }

        UpdateLoginFields();
        UpdateAntiIdleFields();
        PopulateNetwork(existing);
        UpdateProtocolVisibility();
        _algorithms.SetAppDefaults(App.Settings.Current.SshAlgorithms);
        _algorithms.Value = existing?.Algorithms;
        AlgorithmsHost.Content = _algorithms;
        ShellIntegrationBox.SelectionChanged += (_, _) => ClearFieldError(PersistentToggle, PersistentError);
        NameBox.TextChanged += (_, _) => ClearFieldError(NameBox, NameError);
        HostBox.TextChanged += (_, _) => ClearFieldError(HostBox, HostError);
        KeyBox.SelectionChanged += (_, _) => ClearFieldError(KeyBox, KeyError);
        AuthBox.SelectionChanged += (_, _) => ClearFieldError(KeyBox, KeyError);
        if (DetachedSessionsBox.SelectedIndex < 0)
            DetachedSessionsBox.SelectedIndex = 0;
        if (PersistenceBackendBox.SelectedIndex < 0)
            PersistenceBackendBox.SelectedIndex = 0;
        DetachedSessionsBox.IsEnabled = PersistenceBackendBox.IsEnabled = PersistentToggle.IsOn;
        PersistentToggle.Toggled += (_, _) =>
        {
            ClearFieldError(PersistentToggle, PersistentError);
            DetachedSessionsBox.IsEnabled = PersistenceBackendBox.IsEnabled = PersistentToggle.IsOn;
        };
        if (initialTarget != SessionSettingsTarget.General)
            SectionBar.SelectedItem = AppearanceSection;
        DialogSizing.FitSections(this, SessionForm, SectionHost, preferredWidth: 600, preferredHeight: 480);
        Opened += (_, _) => DispatcherQueue.TryPost(() => InitialFocus(initialTarget)?.Focus(FocusState.Programmatic));
    }

    private static void ClearFieldError(Control field, TextBlock error)
    {
        error.Visibility = Visibility.Collapsed;
        AutomationProperties.SetItemStatus(field, "");
    }

    private static void SetFieldError(Control field, TextBlock error, string message)
    {
        error.Text = message;
        error.Visibility = Visibility.Visible;
        AutomationProperties.SetItemStatus(field, message);
    }

    private const int SshDefaultPort = SessionEndpoint.DefaultSshPort;
    private const int TelnetDefaultPort = SessionEndpoint.DefaultTelnetPort;
    private bool _updatingProtocol;

    private bool IsTelnet => ProtocolBox.SelectedIndex == 1;

    private bool IsSerial => ProtocolBox.SelectedIndex == 2;

    private bool IsSsh => !IsTelnet && !IsSerial;

    private AuthMethod SelectedAuth => !IsSsh ? AuthMethod.None : (AuthMethod)Math.Max(0, AuthBox.SelectedIndex);

    private Guid? SelectedKeyId => (KeyBox.SelectedItem as KeyChoice)?.Id;

    private LoginChoice SelectedLogin => LoginBox.SelectedItem as LoginChoice
        ?? new LoginChoice { Login = SessionLogin.Inherit };

    private void PopulateLoginChoices(SessionLogin login, Guid? identityId)
    {
        var choices = new List<LoginChoice> { new() { Login = SessionLogin.Inherit, Label = "Inherit from folder" } };
        choices.AddRange(App.Identities.Identities.Select(identity => new LoginChoice
        {
            Login = SessionLogin.Identity,
            Identity = identity,
            Label = $"{identity.Name} ({identity.Username}, {ProofText(identity)})",
        }));
        choices.Add(new LoginChoice { Login = SessionLogin.Own, Label = "This session only" });
        LoginBox.ItemsSource = choices;
        LoginBox.SelectedItem = choices.FirstOrDefault(c => c.Login == login
                && (login != SessionLogin.Identity || c.Identity?.Id == identityId))
            ?? choices[0];
    }

    internal static string ProofText(Identity identity) => identity.Proof switch
    {
        IdentityProof.Key => App.SshKeys.Find(identity.KeyId ?? Guid.Empty)?.Name is { } keyName ? $"key {keyName}" : "key",
        IdentityProof.Ask => "asks for the password",
        _ => "saved password",
    };

    private void LoginBox_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateLoginFields();

    /// <summary>Own logins show the username and credential fields; identity logins show
    /// where the login comes from and an optional username override.</summary>
    private void UpdateLoginFields()
    {
        // SelectionChanged fires mid-InitializeComponent, before later controls exist.
        if (LoginDescription is null || UsernameBox is null || AuthBox is null || FolderBox is null)
            return;
        var choice = SelectedLogin;
        var own = choice.Login == SessionLogin.Own;
        AuthBox.Visibility = own ? Visibility.Visible : Visibility.Collapsed;
        UsernameBox.Header = own ? "Username" : "Username override (optional)";

        Identity? identity = choice.Identity;
        if (choice.Login == SessionLogin.Inherit)
        {
            var folder = FolderPaths.Normalize(FolderBox.Text);
            if (App.Logins.InheritedAt(folder) is { } found)
            {
                var (inherited, from) = found;
                identity = inherited;
                LoginDescription.Text = $"Uses {inherited.Name} ({inherited.Username}, {ProofText(inherited)}) from "
                    + (from.Length == 0 ? "the top level." : $"{from}.");
            }
            else
            {
                LoginDescription.Text = "No folder login yet. You'll be asked when connecting, and can remember "
                    + "the answer for every session in the folder.";
            }
        }
        else if (choice.Login == SessionLogin.Identity)
            LoginDescription.Text = "This session always uses this identity, whatever folder it is in.";
        else
            LoginDescription.Text = "Stored with this session. Choose an identity to share one login across sessions.";

        UsernameBox.PlaceholderText = own ? "admin" : identity?.Username ?? "Asked when connecting";
        UpdateAuthFieldVisibility();
    }

    private Control? InitialFocus(SessionSettingsTarget target) => AppearanceForm.FocusTarget(target) ?? NameBox;

    private void PopulateKeyChoices(Guid? selectedId)
    {
        KeyBox.Items.Clear();
        foreach (var key in _keyStore.Keys)
        {
            var detail = key.IsAvailable ? key.Algorithm ?? "SSH key" : "unavailable";
            var choice = new KeyChoice { Id = key.Id, Label = $"{key.Name} — {detail}" };
            KeyBox.Items.Add(choice);
            if (key.Id == selectedId)
                KeyBox.SelectedItem = choice;
        }
    }

    // ---- icon picker ----

    /// <summary>Selected icon key: null = auto-detect, SessionIcons.None = explicitly none.</summary>
    private string? SelectedIcon => IconPicker.Selected?.Key;

    private void PopulateIconPicker(string? currentKey)
    {
        var choices = Icons.SessionIconChoices.Build(currentKey, out var selected);
        IconPicker.SetChoices(choices, selected);
    }

    // ---- network: jump host, proxy, tunnels ----

    // DisplayMemberPath reads properties by name; this generates that lookup for AOT.
    [WinRT.GeneratedBindableCustomProperty]
    private sealed partial class JumpChoice
    {
        public Guid Id { get; init; }
        public string Label { get; init; } = "";
    }

    private readonly List<Tunnel> _tunnels = [];

    /// <summary>New proxy password to store, or null to leave the stored one untouched.</summary>
    public string? ProxyPassword { get; private set; }

    private int ViaIndex => IsSerial || (IsTelnet && ViaBox.SelectedIndex is 2 or 3) ? 0 : Math.Max(0, ViaBox.SelectedIndex);

    private ProxyKind SelectedProxyKind => ProxyKindBox.SelectedIndex switch
    {
        1 => ProxyKind.Socks4,
        2 => ProxyKind.Http,
        _ => ProxyKind.Socks5,
    };

    private void PopulateNetwork(Session? existing)
    {
        // Any SSH session can be a jump host, except this one and those reached through it.
        var choices = App.Store.Sessions
            .Where(candidate => candidate.Kind == SessionKind.Ssh
                && (existing is null || !Resesh.Core.Ssh.JumpRoute.WouldLoop(existing.Id, candidate.Id, App.Store.Find)))
            .OrderBy(candidate => candidate.FolderPath, StringComparer.OrdinalIgnoreCase)
            .ThenBy(candidate => candidate.Name, StringComparer.OrdinalIgnoreCase)
            .Select(candidate => new JumpChoice
            {
                Id = candidate.Id,
                Label = (candidate.FolderPath.Length > 0 ? $"{candidate.FolderPath}/" : "") + $"{candidate.Name} ({candidate.Host})",
            })
            .ToList();
        if (existing?.JumpHostId is { } jumpId && choices.All(choice => choice.Id != jumpId))
        {
            // Keep a jump that was deleted, or now loops, visible so saving does not silently drop it.
            choices.Insert(0, new JumpChoice
            {
                Id = jumpId,
                Label = App.Store.Find(jumpId) is { } loop ? $"{loop.Name} (reached through this session)" : "(deleted session)",
            });
        }
        JumpBox.ItemsSource = choices;
        JumpBox.SelectedItem = choices.FirstOrDefault(choice => choice.Id == existing?.JumpHostId);

        if (existing?.Proxy is { } proxy)
        {
            ProxyKindBox.SelectedIndex = proxy.Kind switch
            {
                ProxyKind.Socks4 => 1,
                ProxyKind.Http => 2,
                _ => 0,
            };
            ProxyHostBox.Text = proxy.Host;
            ProxyPortBox.Value = proxy.Port;
            ProxyUsernameBox.Text = proxy.Username;
            ProxyPasswordHint.Text = "The proxy password is stored in Windows Credential Manager. Leave it blank to keep the current one.";
        }
        ProxyCommandBox.Text = existing?.ProxyCommand ?? "";
        ViaBox.SelectedIndex = existing?.JumpHostId is not null ? 1
            : existing?.ProxyCommand is { } command && !string.IsNullOrWhiteSpace(command) ? 3
            : existing?.Proxy is not null ? 2
            : 0;

        _tunnels.AddRange(existing?.Tunnels ?? []);
        RenderTunnels();
        JumpBox.SelectionChanged += (_, _) => ClearFieldError(JumpBox, JumpError);
        ProxyHostBox.TextChanged += (_, _) => ClearFieldError(ProxyHostBox, ProxyHostError);
        ProxyCommandBox.TextChanged += (_, _) => ClearFieldError(ProxyCommandBox, ProxyCommandError);
        UpdateNetworkFields();
        TunnelFields.TunnelAdded += AddTunnel;
    }

    private void ViaBox_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateNetworkFields();

    private void UpdateNetworkFields()
    {
        // SelectionChanged fires mid-InitializeComponent, before later controls exist.
        if (JumpPanel is null || ProxyPanel is null || ViaDescription is null || TunnelsPanel is null || ViaProxyItem is null
            || CommandPanel is null || ViaCommandItem is null)
            return;
        // Telnet can ride a jump host's SSH connection; it has no proxy/direct-command support or tunnels.
        ViaProxyItem.IsEnabled = !IsTelnet;
        ViaCommandItem.IsEnabled = !IsTelnet;
        if (IsTelnet && ViaBox.SelectedIndex is 2 or 3)
            ViaBox.SelectedIndex = 0;
        TunnelsPanel.Visibility = IsTelnet ? Visibility.Collapsed : Visibility.Visible;

        var via = ViaIndex;
        JumpPanel.Visibility = via == 1 ? Visibility.Visible : Visibility.Collapsed;
        ProxyPanel.Visibility = via == 2 ? Visibility.Visible : Visibility.Collapsed;
        CommandPanel.Visibility = via == 3 ? Visibility.Visible : Visibility.Collapsed;
        ViaDescription.Text = via switch
        {
            1 when IsTelnet => "Connects to the jump host over SSH, then to this host from there. Telnet is "
                + "still unencrypted between the jump host and this host.",
            1 => "Connects to the jump host first, with its own login and host key, then to this host from "
                + "there. The jump host can have a jump host of its own.",
            2 => "Connects to the proxy, which connects on to this host.",
            3 => "Runs a local program that connects to this host and speaks SSH on its standard input and output.",
            _ => "Connects straight from this computer.",
        };
    }

    private void ProxyKindBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ProxyPortBox is null)
            return;
        // Follow the type's usual port unless the user typed a custom one.
        var port = double.IsNaN(ProxyPortBox.Value) ? 0 : (int)ProxyPortBox.Value;
        if (port is 0 or 1080 or 8080)
            ProxyPortBox.Value = ProxySettings.DefaultPort(SelectedProxyKind);
    }

    private void AddTunnel(Tunnel tunnel)
    {
        if (TunnelForm.Conflict(tunnel, _tunnels) is { } conflict)
        {
            TunnelFields.ShowError(conflict);
            return;
        }
        _tunnels.Add(tunnel);
        TunnelFields.Reset();
        RenderTunnels();
    }

    private void RenderTunnels()
    {
        TunnelList.Children.Clear();
        foreach (var tunnel in _tunnels)
            TunnelList.Children.Add(TunnelForm.Row(tunnel.Describe(), "Remove", () =>
            {
                _tunnels.Remove(tunnel);
                RenderTunnels();
            }));
    }

    /// <summary>Stores or clears the proxy password for <paramref name="saved"/>. Called by the
    /// owner after it saves <see cref="Result"/>, merged with the session as saved.</summary>
    internal void SaveProxyPassword(Session saved)
    {
        if (saved.Proxy is not { Username.Length: > 0 })
            App.Credentials.DeleteProxy(saved.Id);
        else if (ProxyPassword is not null)
            App.Credentials.WriteProxy(saved.Id, ProxyPassword);
    }

    private void SectionBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        // Fires during InitializeComponent for the initially-selected item, before the panels exist.
        if (ConnectionPanel is null || NetworkPanel is null || TerminalPanel is null || AdvancedPanel is null
            || AppearancePanel is null || IconPanel is null || NotesBox is null)
            return;

        var selected = sender.SelectedItem;
        NetworkPanel.Visibility = selected == NetworkSection ? Visibility.Visible : Visibility.Collapsed;
        ConnectionPanel.Visibility = selected == ConnectionSection ? Visibility.Visible : Visibility.Collapsed;
        TerminalPanel.Visibility = selected == TerminalSection ? Visibility.Visible : Visibility.Collapsed;
        AdvancedPanel.Visibility = selected == AdvancedSection ? Visibility.Visible : Visibility.Collapsed;
        AppearancePanel.Visibility = selected == AppearanceSection ? Visibility.Visible : Visibility.Collapsed;
        IconPanel.Visibility = selected == IconSection ? Visibility.Visible : Visibility.Collapsed;
        NotesBox.Visibility = selected == NotesSection ? Visibility.Visible : Visibility.Collapsed;
    }

    private void AuthBox_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        UpdateAuthFieldVisibility();

    private void ProtocolBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // Fires during InitializeComponent, before PortBox exists.
        if (PortBox is null || _updatingProtocol)
            return;
        // Follow the protocol's well-known port unless the user typed a custom one.
        var port = double.IsNaN(PortBox.Value) ? 0 : (int)PortBox.Value;
        if (port is 0 or SshDefaultPort or TelnetDefaultPort)
            PortBox.Value = IsTelnet ? TelnetDefaultPort : SshDefaultPort;
        UpdateProtocolVisibility();
    }

    /// <summary>Telnet and serial have no username, authentication, keys, shell integration
    /// or tmux: the device's own login prompt arrives in the terminal. Serial has no host,
    /// port, route or terminal type either, only the COM port and its line settings.</summary>
    private void UpdateProtocolVisibility()
    {
        if (SshOptionsPanel is null || PersistentPanel is null || TelnetNotice is null || SerialPanel is null
            || HostField is null || TerminalTypeRow is null || NetworkSection is null || AdvancedSection is null)
            return;
        var telnet = IsTelnet;
        var serial = IsSerial;
        var ssh = !telnet && !serial;
        static Visibility Shown(bool shown) => shown ? Visibility.Visible : Visibility.Collapsed;
        SshOptionsPanel.Visibility = Shown(ssh);
        PersistentPanel.Visibility = Shown(ssh);
        TelnetEncodingBox.Visibility = Shown(telnet);
        TelnetSizePanel.Visibility = Shown(telnet);
        TelnetNotice.IsOpen = telnet;
        // A closed InfoBar still takes a slot in the StackPanel, and with it a row of spacing.
        TelnetNotice.Visibility = Shown(telnet);
        NameBox.PlaceholderText = serial ? "core-sw1 console" : "prod-web-01";
        HostField.Visibility = Shown(!serial);
        PortBox.Visibility = Shown(!serial);
        SerialPanel.Visibility = Shown(serial);
        TerminalTypeRow.Visibility = Shown(!serial);
        NetworkSection.Visibility = Shown(!serial);
        AdvancedSection.Visibility = Shown(ssh);
        if ((serial && SectionBar.SelectedItem == NetworkSection) || (!ssh && SectionBar.SelectedItem == AdvancedSection))
            SectionBar.SelectedItem = ConnectionSection;
        UpdateNetworkFields();
    }

    // ---- anti-idle, logon actions, legacy options ----

    private void AntiIdleToggle_Toggled(object sender, RoutedEventArgs e) => UpdateAntiIdleFields();

    private void UpdateAntiIdleFields()
    {
        if (AntiIdleSecondsBox is null || AntiIdleModeBox is null || AntiIdleTextBox is null)
            return;
        var enabled = AntiIdleToggle.IsOn;
        AntiIdleSecondsBox.IsEnabled = enabled;
        AntiIdleModeBox.IsEnabled = enabled;
        AntiIdleTextBox.IsEnabled = enabled;
    }

    private void LogonAdd_Click(object sender, RoutedEventArgs e)
    {
        var allowCredentials = !IsTelnet && !IsSerial;
        if (TerminalSendString.Validate(LogonExpectBox.Text, allowUsername: false, allowSecret: false) is { } expectInvalid)
        {
            SetFieldError(LogonExpectBox, LogonError, expectInvalid);
            return;
        }
        var send = LogonSendBox.Text;
        if (TerminalSendString.Validate(send, allowCredentials, allowCredentials) is { } invalid)
        {
            SetFieldError(LogonSendBox, LogonError, invalid);
            return;
        }
        ClearFieldError(LogonExpectBox, LogonError);
        ClearFieldError(LogonSendBox, LogonError);
        _logonActions.Add(new LogonAction
        {
            Expect = LogonExpectBox.Text,
            Send = send,
            Hidden = LogonHiddenCheck.IsChecked == true,
        });
        LogonExpectBox.Text = "";
        LogonSendBox.Text = "";
        LogonHiddenCheck.IsChecked = false;
        RenderLogonActions();
    }

    private void RenderLogonActions()
    {
        LogonActionList.Children.Clear();
        for (var index = 0; index < _logonActions.Count; index++)
        {
            var action = _logonActions[index];
            var removeIndex = index;
            var sent = action.Hidden ? new string('•', Math.Max(4, action.Send.Length)) : action.Send;
            LogonActionList.Children.Add(TunnelForm.Row($"\"{action.Expect}\"  →  {sent}", "Remove", () =>
            {
                _logonActions.RemoveAt(removeIndex);
                RenderLogonActions();
            }));
        }
    }

    // ---- serial ----

    private string? _pendingSerialPortText;
    private string? _pendingBaudText;

    private void PopulateSerial(SerialTarget? target)
    {
        var line = target ?? new SerialTarget();
        foreach (var rate in SerialTarget.CommonBaudRates)
            BaudBox.Items.Add(rate.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var baud = line.BaudRate.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (BaudBox.Items.Contains(baud))
            BaudBox.SelectedItem = baud;
        else
            SetEditableText(BaudBox, baud, text => _pendingBaudText = text);
        DataBitsBox.SelectedIndex = Math.Clamp(line.DataBits - 5, 0, 3);
        ParityBox.SelectedIndex = (int)line.Parity;
        StopBitsBox.SelectedIndex = (int)line.StopBits;
        FlowControlBox.SelectedIndex = (int)line.FlowControl;
        RefreshSerialPorts(target?.PortName);
        SerialPortBox.SelectionChanged += (_, _) => ClearFieldError(SerialPortBox, SerialPortError);
        SerialPortBox.TextSubmitted += (_, _) => ClearFieldError(SerialPortBox, SerialPortError);
        SerialPortBox.LostFocus += (_, _) => ClearFieldError(SerialPortBox, SerialPortError);
        BaudBox.SelectionChanged += (_, _) => ClearFieldError(BaudBox, SerialBaudError);
        BaudBox.TextSubmitted += (_, _) => ClearFieldError(BaudBox, SerialBaudError);
        BaudBox.LostFocus += (_, _) => ClearFieldError(BaudBox, SerialBaudError);
        DataBitsBox.SelectionChanged += (_, _) => ClearFieldError(StopBitsBox, SerialFramingError);
        StopBitsBox.SelectionChanged += (_, _) => ClearFieldError(StopBitsBox, SerialFramingError);
    }

    private void RefreshSerialPorts_Click(object sender, RoutedEventArgs e) => RefreshSerialPorts(SelectedPortName);

    /// <summary>Lists the ports present now, keeping <paramref name="keep"/> chosen (or typed,
    /// when it is not present: a saved session for an adapter that is unplugged).</summary>
    private void RefreshSerialPorts(string? keep)
    {
        var ports = SerialPortList.List();
        SerialPortBox.Items.Clear();
        foreach (var port in ports)
            SerialPortBox.Items.Add(port.Label);
        SerialPortBox.PlaceholderText = ports.Count == 0 ? "No ports found. Plug in the cable, then Refresh" : "COM3";
        var match = ports.FirstOrDefault(port => string.Equals(port.PortName, keep, StringComparison.OrdinalIgnoreCase));
        if (match is not null)
        {
            _pendingSerialPortText = match.Label;
            SerialPortBox.SelectedItem = match.Label;
            if (SerialPortBox.IsLoaded)
                SerialPortBox.Text = match.Label;
        }
        else if (!string.IsNullOrWhiteSpace(keep))
            SetEditableText(SerialPortBox, keep, text => _pendingSerialPortText = text);
        else if (ports.Count == 1)
        {
            _pendingSerialPortText = ports[0].Label;
            SerialPortBox.SelectedItem = ports[0].Label;
            if (SerialPortBox.IsLoaded)
                SerialPortBox.Text = ports[0].Label;
        }
    }

    /// <summary>"COM5" from the picker's item ("COM5 — USB Serial Device") or typed text.</summary>
    private string? SelectedPortName
    {
        get
        {
            var text = EditableComboText(SerialPortBox, _pendingSerialPortText);
            var first = text.Split([' ', '\u2014', '-'], 2, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            return SerialTarget.NormalizePortName(first);
        }
    }

    private int? SelectedBaudRate =>
        int.TryParse(EditableComboText(BaudBox, _pendingBaudText).Trim(), System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out var baud)
            && baud is >= SerialTarget.MinBaudRate and <= SerialTarget.MaxBaudRate
            ? baud
            : null;

    // On a loaded editable ComboBox, Text reflects what the user typed even when SelectedItem
    // still holds an earlier pick; before Loaded, Text is not populated yet.
    private static string EditableComboText(ComboBox box, string? pendingText) =>
        box.IsLoaded ? box.Text ?? "" : pendingText ?? box.SelectedItem as string ?? box.Text ?? "";

    // An editable ComboBox resets Text set before it loads.
    private static void SetEditableText(ComboBox box, string text, Action<string?> storePending)
    {
        storePending(text);
        if (box.IsLoaded)
        {
            box.SelectedItem = null;
            box.Text = text;
            return;
        }
        RoutedEventHandler? onLoaded = null;
        onLoaded = (_, _) =>
        {
            box.Loaded -= onLoaded;
            box.Text = text;
        };
        box.Loaded += onLoaded;
    }

    private static int DelayOf(NumberBox box) =>
        double.IsNaN(box.Value) ? 0 : Math.Clamp((int)box.Value, 0, (int)box.Maximum);

    private void UpdateAuthFieldVisibility()
    {
        // SelectionChanged fires mid-InitializeComponent, before later controls exist.
        if (PasswordPanel is null || KeyPathPanel is null || KeyHint is null)
            return;

        var auth = SelectedLogin.Login == SessionLogin.Own ? SelectedAuth : AuthMethod.None;
        PasswordPanel.Visibility = auth == AuthMethod.Password ? Visibility.Visible : Visibility.Collapsed;
        KeyPathPanel.Visibility = auth == AuthMethod.PrivateKey ? Visibility.Visible : Visibility.Collapsed;
        KeyHint.Visibility = auth == AuthMethod.PrivateKey ? Visibility.Visible : Visibility.Collapsed;
    }

    // Keeps the key picker's last-used folder separate from other pickers in the app.
    private static readonly Guid KeyPickerClientId = new("b3f9c1e4-8f6a-4d2b-9c0e-5a7d31e8b246");

    private void AddKey_Click(object sender, RoutedEventArgs e)
    {
        var hwnd = Microsoft.UI.Win32Interop.GetWindowFromWindowId(XamlRoot.ContentIslandEnvironment.AppWindowId);
        var sshDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh");
        var path = Interop.Win32FileDialog.PickFile(hwnd, KeyPickerClientId, sshDir, "Select private key file");
        if (path is null)
            return;
        try
        {
            var key = _keyStore.RegisterExternal(path);
            PopulateKeyChoices(key.Id);
            NoticeBar.IsOpen = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            NoticeBar.Severity = InfoBarSeverity.Error;
            NoticeBar.Message = ex.Message;
            NoticeBar.IsOpen = true;
        }
    }

    private void OnPrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        Control? firstInvalid = null;
        void Validate(Control field, TextBlock error, bool invalid, string message)
        {
            ClearFieldError(field, error);
            if (!invalid)
                return;
            SetFieldError(field, error, message);
            firstInvalid ??= field;
        }
        var telnet = IsTelnet;
        var serial = IsSerial;
        var ssh = !telnet && !serial;
        Validate(NameBox, NameError, string.IsNullOrWhiteSpace(NameBox.Text), "Enter a session name.");
        Validate(HostBox, HostError, !serial && string.IsNullOrWhiteSpace(HostBox.Text), "Enter a host name or IP address.");
        var portName = SelectedPortName;
        var baud = SelectedBaudRate;
        var dataBits = Math.Max(0, DataBitsBox.SelectedIndex) + 5;
        var stopBits = (SerialStopBits)Math.Max(0, StopBitsBox.SelectedIndex);
        var framingError = SerialTarget.ValidateFraming(dataBits, stopBits);
        Validate(SerialPortBox, SerialPortError, serial && portName is null, "Choose a port, or type a name such as COM3.");
        Validate(BaudBox, SerialBaudError, serial && baud is null, "Enter a speed such as 9600 or 115200.");
        Validate(StopBitsBox, SerialFramingError, serial && framingError is not null, framingError ?? "");
        var login = !ssh ? new LoginChoice { Login = SessionLogin.Own } : SelectedLogin;
        var ownLogin = login.Login == SessionLogin.Own;
        var auth = ownLogin ? SelectedAuth : AuthMethod.Password;
        Validate(KeyBox, KeyError, ownLogin && auth == AuthMethod.PrivateKey && SelectedKeyId is null, "Select an SSH key.");

        var requiredInvalid = firstInvalid;
        var via = ViaIndex;
        Validate(JumpBox, JumpError, via == 1 && JumpBox.SelectedItem is null, "Select the session to connect through.");
        Validate(ProxyHostBox, ProxyHostError, via == 2 && string.IsNullOrWhiteSpace(ProxyHostBox.Text), "Enter the proxy's host name or IP address.");
        Validate(ProxyCommandBox, ProxyCommandError, via == 3 && string.IsNullOrWhiteSpace(ProxyCommandBox.Text), "Enter the local command to run.");
        var proxy = via == 2
            ? new ProxySettings
            {
                Kind = SelectedProxyKind,
                Host = ProxyHostBox.Text.Trim(),
                Port = double.IsNaN(ProxyPortBox.Value)
                    ? ProxySettings.DefaultPort(SelectedProxyKind)
                    : Math.Clamp((int)ProxyPortBox.Value, 1, 65535),
                Username = ProxyUsernameBox.Text.Trim(),
            }
            : null;
        var proxyCommand = via == 3 ? ProxyCommandBox.Text.Trim() : null;
        var sessionKind = serial ? SessionKind.Serial : telnet ? SessionKind.Telnet : SessionKind.Ssh;
        var antiIdleSeconds = double.IsNaN(AntiIdleSecondsBox.Value)
            ? 300
            : Math.Clamp((int)AntiIdleSecondsBox.Value, 1, 86400);
        var antiIdle = AntiIdleToggle.IsOn
            ? new AntiIdleSettings
            {
                Enabled = true,
                Mode = AntiIdleModeBox.SelectedIndex == 1 ? AntiIdleMode.NoOp : AntiIdleMode.String,
                IntervalSeconds = antiIdleSeconds,
                Text = AntiIdleTextBox.Text,
            }
            : null;
        if (antiIdle?.Validate(sessionKind) is { } antiIdleError)
        {
            SetFieldError(AntiIdleModeBox, AntiIdleError, antiIdleError);
            SectionBar.SelectedItem = TerminalSection;
            AntiIdleModeBox.Focus(FocusState.Programmatic);
            args.Cancel = true;
            return;
        }
        ClearFieldError(AntiIdleModeBox, AntiIdleError);
        var compatibility = new TerminalCompatibility
        {
            LocalEcho = LocalEchoToggle.IsOn,
            StripEighthBit = StripEighthBitToggle.IsOn,
            TranslateCrToCrLf = TranslateCrToggle.IsOn,
            IgnoreTitleChanges = IgnoreTitleToggle.IsOn,
            Answerback = AnswerbackBox.Text,
        };
        if (compatibility.Answerback.Length > 0 && TerminalSendString.Validate(compatibility.Answerback) is { } answerbackError)
        {
            SetFieldError(AnswerbackBox, CompatibilityError, answerbackError);
            SectionBar.SelectedItem = TerminalSection;
            AnswerbackBox.Focus(FocusState.Programmatic);
            args.Cancel = true;
            return;
        }
        ClearFieldError(AnswerbackBox, CompatibilityError);
        var allowCredentials = ssh;
        if (_logonActions.FirstOrDefault(action =>
                TerminalSendString.Validate(action.Expect, allowUsername: false, allowSecret: false) is not null
                || TerminalSendString.Validate(action.Send, allowCredentials, allowCredentials) is not null) is { } invalidAction)
        {
            var message = TerminalSendString.Validate(invalidAction.Expect, allowUsername: false, allowSecret: false)
                ?? TerminalSendString.Validate(invalidAction.Send, allowCredentials, allowCredentials)
                ?? "This logon action is not valid for the session's protocol.";
            SetFieldError(LogonExpectBox, LogonError, message);
            SectionBar.SelectedItem = TerminalSection;
            args.Cancel = true;
            return;
        }
        ClearFieldError(LogonExpectBox, LogonError);
        ClearFieldError(LogonSendBox, LogonError);

        if (firstInvalid is not null)
        {
            // Required fields live on the Connection section; the route on Network.
            SectionBar.SelectedItem = requiredInvalid is null ? NetworkSection : ConnectionSection;
            firstInvalid.Focus(FocusState.Programmatic);
            firstInvalid.StartBringIntoView();
            args.Cancel = true;
            return;
        }

        var port = double.IsNaN(PortBox.Value) ? (telnet ? TelnetDefaultPort : SshDefaultPort) : (int)PortBox.Value;
        if (ssh && _algorithms.Error is not null)
        {
            SectionBar.SelectedItem = AdvancedSection;
            _algorithms.ShowError();
            args.Cancel = true;
            return;
        }
        var shellIntegration = !ssh ? ShellIntegrationMode.Disabled : ShellIntegrationBox.SelectedIndex switch
        {
            1 => ShellIntegrationMode.Bash,
            2 => ShellIntegrationMode.Zsh,
            3 => ShellIntegrationMode.Fish,
            4 => ShellIntegrationMode.PowerShell,
            _ => ShellIntegrationMode.Disabled,
        };
        if (ssh && PersistentToggle.IsOn && !SessionRules.CanBePersistent(shellIntegration))
        {
            SetFieldError(PersistentToggle, PersistentError, SessionRules.PersistentPowerShellConflict);
            SectionBar.SelectedItem = TerminalSection;
            PersistentToggle.Focus(FocusState.Programmatic);
            PersistentToggle.StartBringIntoView();
            args.Cancel = true;
            return;
        }
        // Edits the saved session rather than building a new one, so whatever this dialog
        // doesn't show (and anything a later version adds) survives the save.
        var basis = _existing ?? new Session { Id = Guid.NewGuid() };
        Result = AppearanceForm.ApplyTo(basis with
        {
            Kind = sessionKind,
            Name = NameBox.Text.Trim(),
            FolderPath = FolderPaths.Normalize(FolderBox.Text),
            Host = serial ? "" : HostPort.Unbracket(HostBox.Text),
            Port = serial ? 0 : Math.Clamp(port, 1, 65535),
            Serial = serial
                ? new SerialTarget
                {
                    PortName = portName!,
                    BaudRate = baud!.Value,
                    DataBits = Math.Max(0, DataBitsBox.SelectedIndex) + 5,
                    Parity = (SerialParity)Math.Max(0, ParityBox.SelectedIndex),
                    StopBits = (SerialStopBits)Math.Max(0, StopBitsBox.SelectedIndex),
                    FlowControl = (SerialFlowControl)Math.Max(0, FlowControlBox.SelectedIndex),
                }
                : null,
            Algorithms = ssh ? _algorithms.Value : null,
            PasteLineDelay = DelayOf(PasteLineDelayBox),
            PasteCharacterDelay = DelayOf(PasteCharacterDelayBox),
            PastePromptText = PastePromptBox.Text,
            PastePromptTimeoutMs = DelayOf(PastePromptTimeoutBox),
            AntiIdle = antiIdle,
            LogonActions = _logonActions.Count == 0 ? null : _logonActions.ToList(),
            LogonSendInitialCarriageReturn = LogonInitialCrToggle.IsOn,
            Compatibility = compatibility.IsEmpty ? null : compatibility,
            Username = ssh ? UsernameBox.Text.Trim() : "",
            InheritLogin = login.Login == SessionLogin.Inherit,
            IdentityId = login.Login == SessionLogin.Identity ? login.Identity?.Id : null,
            AuthMethod = ssh ? auth : AuthMethod.None,
            PrivateKeyId = ownLogin && auth == AuthMethod.PrivateKey ? SelectedKeyId : null,
            PrivateKeyPath = null,
            PassphraseRequired = false,
            TerminalType = string.IsNullOrWhiteSpace(TerminalTypeBox.Text) ? "xterm-256color" : TerminalTypeBox.Text.Trim(),
            TelnetEncoding = TelnetEncodingBox.SelectedIndex switch
            {
                1 => TelnetTextEncoding.Utf8,
                2 => TelnetTextEncoding.Cp437,
                _ => TelnetTextEncoding.Auto,
            },
            TelnetReport80x25 = telnet && TelnetReport80x25Toggle.IsOn,
            TelnetFixed80Columns = telnet && TelnetFixed80ColumnsToggle.IsOn,
            Persistent = ssh && PersistentToggle.IsOn,
            SessionAgent = ssh && PersistentToggle.IsOn && PersistenceBackendBox.SelectedIndex == 1,
            DetachedSessions = DetachedSessionsBox.SelectedIndex switch
            {
                1 => DetachedSessionAction.StartNew,
                2 => DetachedSessionAction.EndDetachedAndStartNew,
                _ => DetachedSessionAction.Ask,
            },
            ShellIntegration = shellIntegration,
            Notes = NotesBox.Text,
            Icon = SelectedIcon,
            JumpHostId = via == 1 ? (JumpBox.SelectedItem as JumpChoice)?.Id : null,
            Proxy = proxy,
            ProxyCommand = proxyCommand,
            Tunnels = !ssh || _tunnels.Count == 0 ? null : _tunnels.ToList(),
        });
        ProxyPassword = proxy is not null && ProxyPasswordBox.Password.Length > 0 ? ProxyPasswordBox.Password : null;
        Password = ownLogin && auth == AuthMethod.Password && PasswordBox.Password.Length > 0
            ? PasswordBox.Password
            : null;
    }
}
