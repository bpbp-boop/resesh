using System.Text.Json.Serialization;

namespace Resesh.Core.Models;

public enum AuthMethod
{
    Password,
    PrivateKey,
    None,
}

/// <summary>Where an SSH session's login comes from.</summary>
public enum SessionLogin
{
    /// <summary>The session's own username, auth method, and stored secret.</summary>
    Own,

    /// <summary>The nearest folder identity, or a prompt when there is none.</summary>
    Inherit,

    /// <summary>A specific identity chosen by the session.</summary>
    Identity,
}

/// <summary>
/// Target kind tag for a saved profile. Absent from pre-6.1 JSON records, so the
/// serializer default (<see cref="Ssh"/>) is also the migration rule: records with
/// no kind are SSH sessions.
/// </summary>
public enum SessionKind
{
    Ssh,
    Local,
    /// <summary>Plain telnet to <see cref="Session.Host"/>:<see cref="Session.Port"/>.
    /// Shares the remote-host tree (folder namespace) with SSH.</summary>
    Telnet,
    /// <summary>A local serial port (<see cref="Session.Serial"/>): a console cable to a
    /// device. Shares the remote-host tree with SSH and telnet.</summary>
    Serial,
}

/// <summary>Opt-in shell hooks. Automatic detection is supported only for local profiles.</summary>
public enum ShellIntegrationMode
{
    Disabled = 0,
    Automatic = 1,
    Bash = 2,
    Zsh = 3,
    Fish = 4,
    PowerShell = 5,
}

/// <summary>What connecting does when earlier persistent shells for the connection are
/// still running on the host and no app tab owns them.</summary>
public enum DetachedSessionAction
{
    /// <summary>Resume the only one; ask when there are several.</summary>
    Ask = 0,
    /// <summary>Always start a new shell and leave the others running.</summary>
    StartNew = 1,
    /// <summary>End the detached shells, then start a new one.</summary>
    EndDetachedAndStartNew = 2,
}

/// <summary>
/// A local shell target hosted with ConPTY. Executable and arguments are kept separate
/// (never an opaque command string) so quoting stays unambiguous.
/// </summary>
public sealed record LocalTarget
{
    /// <summary>Full path or PATH-resolvable name of the shell executable. May contain
    /// environment variables (%SystemRoot% etc.), expanded at launch.</summary>
    public string Executable { get; set; } = "";

    /// <summary>Arguments passed to the process, one entry per argument.</summary>
    public IReadOnlyList<string> Arguments { get; set; } = [];

    /// <summary>Working directory for the process; empty = the user profile folder.
    /// May contain environment variables, expanded at launch.</summary>
    public string StartingDirectory { get; set; } = "";

    /// <summary>Environment variable overrides layered onto the inherited environment.
    /// An empty value removes the variable.</summary>
    public IReadOnlyDictionary<string, string>? Environment { get; init; }
}

/// <summary>
/// Per-session terminal appearance overrides. Null members inherit the app-wide
/// setting, so a default instance is equivalent to no overrides at all.
/// </summary>
public sealed record TerminalOverrides
{
    /// <summary>Colors the session's terminal and its tab header, so a session such as
    /// production stands out in a tab strip drawn with the app theme.</summary>
    public string? Theme { get; init; }
    public string? FontFamily { get; init; }
    public int? FontSize { get; init; }
    public int? Scrollback { get; init; }

    /// <summary>A <c>MouseCaptureModes</c> value, or null to inherit the app setting.</summary>
    public string? MouseCapture { get; init; }

    /// <summary>Null inherits the app setting; true or false overrides it for this session.</summary>
    public bool? AlwaysRecord { get; init; }

    /// <summary>Null inherits the app setting; false keeps this session's commands out of history.</summary>
    public bool? KeepCommandHistory { get; init; }

    /// <summary>Highlight rules force-enabled for this session (delta against the global
    /// state, by rule id — never a copy of the rule).</summary>
    public IReadOnlyList<string>? EnabledRules { get; init; }

    /// <summary>Highlight rules force-disabled for this session (delta, by rule id).</summary>
    public IReadOnlyList<string>? DisabledRules { get; init; }

    [JsonIgnore]
    public bool IsEmpty =>
        Theme is null && FontFamily is null && FontSize is null && Scrollback is null
        && MouseCapture is null
        && AlwaysRecord is null
        && KeepCommandHistory is null
        && (EnabledRules is null || EnabledRules.Count == 0)
        && (DisabledRules is null || DisabledRules.Count == 0);
}

/// <summary>
/// A saved profile: common identity plus exactly one target — SSH (host/port/username/auth,
/// the fields below, present since v1), telnet (host/port only), serial (<see cref="Serial"/>), or local
/// (<see cref="Local"/>), tagged by <see cref="Kind"/>. Secrets (password / key passphrase) are never stored here;
/// they live in Windows Credential Manager keyed by <see cref="Id"/>.
/// </summary>
public sealed record Session
{
    public Guid Id { get; set; } = Guid.NewGuid();

    // Note: no `required` members — the WinUI XAML type-info generator needs a
    // parameterless activator for types used as x:DataType.
    public string Name { get; set; } = "";

    /// <summary>Which target this profile carries. Missing in pre-6.1 JSON → Ssh.</summary>
    public SessionKind Kind { get; set; } = SessionKind.Ssh;

    /// <summary>The local shell target; set exactly when <see cref="Kind"/> is Local.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public LocalTarget? Local { get; init; }

    /// <summary>True for local profiles created by shell discovery (stable ids). Built-in
    /// profiles are hidden while their shell is unavailable and can be reset to defaults.</summary>
    public bool BuiltIn { get; init; }

    [JsonIgnore]
    public bool IsLocal => Kind == SessionKind.Local;

    [JsonIgnore]
    public bool IsTelnet => Kind == SessionKind.Telnet;

    [JsonIgnore]
    public bool IsSerial => Kind == SessionKind.Serial;

    /// <summary>The serial port and line settings; set exactly when <see cref="Kind"/> is Serial.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SerialTarget? Serial { get; init; }

    /// <summary>The folder namespace this profile lives in: local profiles under the
    /// virtual Local root, every remote kind (SSH, telnet) in the main host tree.</summary>
    [JsonIgnore]
    public SessionKind FolderScope => Kind == SessionKind.Local ? SessionKind.Local : SessionKind.Ssh;

    /// <summary>Forward-slash separated folder path, e.g. "Datacenter/Rack 4". Empty = root.
    /// Local profiles are rooted under the virtual Local node, in their own namespace.</summary>
    public string FolderPath { get; set; } = "";

    public string Host { get; set; } = "";

    public int Port { get; set; } = SessionEndpoint.DefaultSshPort;

    /// <summary>The login name. With <see cref="Login"/> Own it is this session's username;
    /// otherwise a non-empty value overrides the identity's username and keeps its proof.</summary>
    public string Username { get; set; } = "";

    /// <summary>The identity this session logs in as (<see cref="SessionLogin.Identity"/>).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? IdentityId { get; init; }

    /// <summary>Logs in as the nearest folder identity (<see cref="SessionLogin.Inherit"/>).
    /// Two plain fields instead of an enum: older builds ignore unknown properties but
    /// reject unknown enum values, which would make the whole store unreadable.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool InheritLogin { get; init; }

    /// <summary>Where this session's login comes from. Records without either field are Own,
    /// so every session saved before identities keeps its own username and secret.</summary>
    [JsonIgnore]
    public SessionLogin Login =>
        IdentityId is not null ? SessionLogin.Identity
        : InheritLogin ? SessionLogin.Inherit
        : SessionLogin.Own;

    /// <summary>True when the session keeps its own password under its id. Identity logins
    /// keep theirs under the identity and keys keep a passphrase with the key, so a session
    /// that stops using its own password should drop the stored copy.</summary>
    [JsonIgnore]
    public bool UsesOwnPassword => Login == SessionLogin.Own && AuthMethod == AuthMethod.Password;

    /// <summary>Username, auth method and key below; meaningful when <see cref="Login"/> is Own.</summary>
    public AuthMethod AuthMethod { get; set; } = AuthMethod.Password;

    /// <summary>The registered SSH key used by private-key authentication. The key registry
    /// owns the file reference and public fingerprint; sessions only keep this stable id.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? PrivateKeyId { get; init; }

    /// <summary>Legacy per-session key path. New records use <see cref="PrivateKeyId"/>.
    /// Kept only so existing sessions can be migrated without losing their key reference.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PrivateKeyPath { get; init; }

    /// <summary>Legacy per-session encryption hint. The key registry now inspects the file.</summary>
    public bool PassphraseRequired { get; init; }

    /// <summary>Another SSH session this one is reached through (ProxyJump). The jump logs
    /// in with its own settings and may have a jump of its own. A reference by id, like
    /// <see cref="IdentityId"/>: a missing session fails the connect with a clear message.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? JumpHostId { get; init; }

    /// <summary>A proxy between this machine and <see cref="Host"/>. Ignored while
    /// <see cref="JumpHostId"/> is set: the jump is then what reaches the host.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ProxySettings? Proxy { get; init; }

    /// <summary>A local command that carries the SSH connection over its stdin/stdout
    /// (OpenSSH ProxyCommand syntax). %h and %p expand to the target host and port.
    /// Ignored while <see cref="JumpHostId"/> is set.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ProxyCommand { get; init; }

    /// <summary>Port forwards started with the connection. SSH sessions only.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<Tunnel>? Tunnels { get; init; }

    public string TerminalType { get; set; } = "xterm-256color";

    /// <summary>Telnet text encoding. Auto accepts UTF-8 and falls back to CP437 for BBS art.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public TelnetTextEncoding TelnetEncoding { get; set; } = TelnetTextEncoding.Auto;

    /// <summary>Report 80 columns and 25 rows to Telnet BBS servers without resizing the display.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool TelnetReport80x25 { get; init; }

    /// <summary>Keeps the actual Telnet terminal at 80 columns, including text wrapping.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool TelnetFixed80Columns { get; init; }

    /// <summary>Key exchange, cipher, MAC and host-key algorithm lists for SSH, in OpenSSH
    /// syntax. Null offers the SSH library's defaults.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SshAlgorithms? Algorithms { get; init; }

    /// <summary>Milliseconds to wait after each pasted line. Devices with small input buffers
    /// (network gear on a console or telnet line) drop characters from a fast paste.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int PasteLineDelay { get; set; }

    /// <summary>Milliseconds to wait after each pasted character, for devices slower still.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int PasteCharacterDelay { get; set; }

    /// <summary>When nonempty, a paced paste waits for this text after each line (except the
    /// last) before sending the next, for devices whose prompt is the only pacing signal.</summary>
    public string PastePromptText { get; set; } = "";

    /// <summary>Milliseconds to wait for <see cref="PastePromptText"/> before sending anyway.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int PastePromptTimeoutMs { get; set; }

    /// <summary>Keep a quiet SSH, telnet or serial connection alive for device exec timers.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AntiIdleSettings? AntiIdle { get; init; }

    /// <summary>Expect/send actions run when a terminal connection opens.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<LogonAction>? LogonActions { get; init; }

    /// <summary>Send one CR after connecting so a console device shows its login prompt.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool LogonSendInitialCarriageReturn { get; init; }

    /// <summary>Legacy local-echo and byte translations; null = none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TerminalCompatibility? Compatibility { get; init; }

    /// <summary>Run the remote shell inside tmux so it survives disconnects (requires tmux on the host).</summary>
    public bool Persistent { get; init; }

    /// <summary>Connect-time handling of persistent shells left running by closed tabs.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public DetachedSessionAction DetachedSessions { get; set; } = DetachedSessionAction.Ask;

    /// <summary>Keep persistent shells alive with the Resesh session agent instead of tmux.
    /// Choosing it allows the app to upload the agent to this host when it is missing or
    /// out of date. Applies only with <see cref="Persistent"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SessionAgent { get; init; }

    /// <summary>Shell integration for new terminals; disabled for new and legacy profiles.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ShellIntegrationMode ShellIntegration { get; set; } = ShellIntegrationMode.Disabled;

    public string Notes { get; set; } = "";

    /// <summary>Optional accent color for the tab, as #RRGGBB. Null = none.</summary>
    public string? ColorTag { get; init; }

    /// <summary>
    /// Icon key: a built-in key from <see cref="SessionIcons.BuiltIn"/> ("ubuntu"), or the
    /// filename of a user icon in %APPDATA%\Resesh\icons\ ("router-lab.png").
    /// Null = unset (an icon may be auto-suggested on first connect);
    /// <see cref="SessionIcons.None"/> = explicitly no icon, never suggest.
    /// </summary>
    public string? Icon { get; init; }

    /// <summary>
    /// Default agent identity for tabs of this session (Phase 6.2): null = detect,
    /// <c>AgentIdentities.None</c> = never show an agent icon here, otherwise an agent key
    /// used until detection knows better. Never overwrites <see cref="Icon"/> — the session
    /// icon says where the tab runs, the agent icon says what is running in it.
    /// </summary>
    public string? Agent { get; init; }

    /// <summary>Terminal appearance overrides for this session; null = use app settings.</summary>
    public TerminalOverrides? Overrides { get; init; }
}
