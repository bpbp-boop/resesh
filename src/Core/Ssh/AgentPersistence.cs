using System.Text.Json;

namespace Resesh.Core.Ssh;

/// <summary>
/// Both agents keep one PTY per daemon and share the same listing and command syntax.
/// Only the experimental agent guarantees strict resume and requires protocol 1.
/// </summary>
internal sealed class AgentPersistence(string agentPath, AgentInstall installer) : PersistenceBackend
{
    // Use env for non-POSIX login shells too. Only zmx has a detach key to disable.
    private readonly string _agent = $"env {installer.EnvironmentVariable}=\"{installer.SocketDirectory}\" "
        + (installer == AgentInstall.Standard ? "ZMX_NO_DETACH_KEY=1 " : "") + agentPath;

    public override bool StatusRidesOnTitle => false;
    public override string ManagementCommand() => $"{_agent} list --json";
    public override string CurrentPathCommand() => ManagementCommand();
    public override string? ParseCurrentPath(string output, Guid id, int slot) =>
        Sftp.RemotePath.FromUntrusted(
            ParseManagedSessions(output, id).FirstOrDefault(session => session.Slot == slot)?.CurrentPath);

    // A host with no sessions lists nothing and succeeds.
    public override bool IsAbsent(SshCommandResult result) => false;

    /// <summary>
    /// Typed into the login shell to start a session, or attach to it if it is already
    /// running. The leading space and the screen wipe are as in
    /// <see cref="TmuxPersistence.BootstrapCommand"/>. There is no replay here: on a
    /// reattach the agent sends the screen itself.
    /// </summary>
    public override string BootstrapCommand(Guid id, int slot, string? newShellCommand, string? fallbackCommand)
    {
        var name = TmuxPersistence.SessionName(id, slot);
        var exec = fallbackCommand is null ? "exec " : "";
        return " printf '\\033[2J\\033[3J\\033[H'; "
            + $"{exec}{_agent} attach {name}"
            + (newShellCommand is not null ? " sh -c " + ShellIntegration.RemoteShellIntegration.QuotePosix(newShellCommand) : "")
            + (fallbackCommand is not null
                ? "; resesh_result=$?; if test \"$resesh_result\" -eq 0; then exit 0; fi; "
                  + "printf '\\n[resesh] Persistent startup failed; opening a non-persistent shell.\\n'; exec " + fallbackCommand
                : "")
            + " # resesh-agent-bootstrap";
    }

    public override string ResumeCommand(Guid id, int slot)
    {
        var name = TmuxPersistence.SessionName(id, slot);
        const string clear = " printf '\\033[2J\\033[3J\\033[H'; ";
        if (installer == AgentInstall.Experimental)
            return $"{clear}exec {_agent} resume {name}";

        // zmx only offers attach-or-create. Check that the shell is still there first.
        return clear + $"if {_agent} list --short | grep -qx {name}; then exec {_agent} attach {name}; "
            + "else printf '[resesh] That session has ended.\\n'; exit 1; fi";
    }

    public override string KillCommand(Guid id, int slot) =>
        $"{_agent} kill {TmuxPersistence.SessionName(id, slot)}";

    public override string KillCommand(Guid id, IEnumerable<int> slots) =>
        string.Join("; ", slots.Distinct().Order().Select(slot => KillCommand(id, slot)));

    public override IReadOnlyList<TmuxSessionInfo> ParseManagedSessions(string output, Guid id)
    {
        var primaryName = TmuxPersistence.SessionName(id, 0);
        var sessions = new Dictionary<int, TmuxSessionInfo>();
        foreach (var line in output.Split('\n'))
        {
            if (line.AsSpan().Trim().IsEmpty)
                continue;
            try
            {
                using var document = JsonDocument.Parse(line);
                var session = document.RootElement;
                if (session.ValueKind != JsonValueKind.Object
                    || session.TryGetProperty("error", out _)
                    || (installer == AgentInstall.Experimental
                        && (!session.TryGetProperty("protocol", out var version)
                            || version.ValueKind != JsonValueKind.Number
                            || !version.TryGetInt32(out var protocol) || protocol != 1))
                    || Text(session, "name") is not { } name
                    || !TmuxPersistence.TryParseSlot(name, primaryName, out var slot)
                    || name != TmuxPersistence.SessionName(id, slot)
                    || !session.TryGetProperty("clients", out var clientsValue)
                    || clientsValue.ValueKind != JsonValueKind.Number
                    || !clientsValue.TryGetInt32(out var clients) || clients < 0)
                    continue;

                DateTimeOffset? created = null;
                if (session.TryGetProperty("created", out var createdValue)
                    && createdValue.ValueKind == JsonValueKind.Number
                    && createdValue.TryGetInt64(out var seconds) && seconds is > 0 and <= 253402300799)
                    created = DateTimeOffset.FromUnixTimeSeconds(seconds);

                sessions[slot] = new TmuxSessionInfo(slot, name,
                    Text(session, "cwd") ?? PathFromUrl(Text(session, "pwd")) ?? "",
                    clients, created, Text(session, "fg") ?? "");
            }
            catch (JsonException)
            {
            }
        }
        return sessions.Values.OrderBy(session => session.Slot).ToList();
    }

    private static string? Text(JsonElement session, string name) =>
        session.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary>The path of a file:// URL, as a program reports its directory (OSC 7). The
    /// fallback for a daemon that does not report the directory itself.</summary>
    private static string? PathFromUrl(string? url)
    {
        if (url is null || !url.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
            return null;
        var slash = url.IndexOf('/', "file://".Length);
        if (slash < 0)
            return null;
        try
        {
            return Uri.UnescapeDataString(url[slash..]);
        }
        catch (UriFormatException)
        {
            return null;
        }
    }
}
