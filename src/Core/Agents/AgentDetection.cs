using System.Globalization;
using System.Text.RegularExpressions;

namespace Resesh.Core.Agents;

/// <summary>
/// The guessing half of agent awareness: map a command line, a terminal title, or a
/// process name to an agent identity. Everything here is a heuristic and is treated as
/// such — identity only, never attention state, and always outranked by an adapter's
/// structured event or the user's own choice.
/// </summary>
public static class AgentDetection
{
    // Executable/package name -> identity. Keys are compared after stripping directories,
    // extensions and the usual launcher noise.
    private static readonly Dictionary<string, string> CommandNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["claude"] = "claude",
        ["claude-code"] = "claude",
        ["claudecode"] = "claude",
        ["@anthropic-ai/claude-code"] = "claude",
        ["codex"] = "codex",
        ["@openai/codex"] = "codex",
        ["gemini"] = "gemini",
        ["gemini-cli"] = "gemini",
        ["@google/gemini-cli"] = "gemini",
        ["pi"] = "pi",
        ["omp"] = "omp",
        ["oh-my-pi"] = "omp",
        ["ohmypi"] = "omp",
        ["grok"] = "grok",
        ["grok-build"] = "grok",
        ["opencode"] = "opencode",
        ["opencode-ai"] = "opencode",
        ["aider"] = "aider",
        ["amp"] = "amp",
        ["amp-local"] = "amp",
        // Antigravity and Kiro also ship IDE launchers ("antigravity .", "kiro ."), so
        // only the CLI names count.
        ["agy"] = "antigravity",
        ["antigravity-cli"] = "antigravity",
        ["cline"] = "cline",
        ["crush"] = "crush",
        ["cursor-agent"] = "cursor",
        ["devin"] = "devin",
        ["devin-cli"] = "devin",
        ["droid"] = "droid",
        // GitHub Copilot CLI. AWS's Copilot CLI shares the name; a stray agent icon until
        // the next prompt is the cost of recognizing the far more common one.
        ["copilot"] = "copilot",
        ["@github/copilot"] = "copilot",
        ["goose"] = "goose",
        ["hermes"] = "hermes",
        ["hermes-agent"] = "hermes",
        ["kilo"] = "kilo",
        ["kilocode"] = "kilo",
        ["kilo-code"] = "kilo",
        ["kimi"] = "kimi",
        ["kimi-code"] = "kimi",
        ["kiro-cli"] = "kiro",
        ["letta"] = "letta",
        ["letta-code"] = "letta",
        ["maki"] = "maki",
        ["mastracode"] = "mastracode",
        ["muse"] = "muse",
        ["muse-code"] = "muse",
        ["muse-cli"] = "muse",
        ["qodercli"] = "qoder",
        ["qodercn"] = "qoder",
        ["qoderclicn"] = "qoder",
        ["qwen"] = "qwen",
        ["qwen-code"] = "qwen",
        ["@qwen-code/qwen-code"] = "qwen",
    };

    // Wrappers that run something else; the real command is the next token.
    private static readonly HashSet<string> Wrappers = new(StringComparer.OrdinalIgnoreCase)
    {
        "sudo", "doas", "env", "command", "exec", "nohup", "time", "nice", "stdbuf", "winpty",
        "npx", "bunx", "pnpx", "uvx", "dlx", "wsl", "wsl.exe",
    };

    private static readonly string[] Extensions = [".exe", ".cmd", ".bat", ".ps1", ".sh", ".js", ".mjs"];

    /// <summary>Exact foreground-process titles that mean control has returned to an
    /// interactive shell. tmux reports one of these instead of a program's stale pane title.</summary>
    private static readonly HashSet<string> ShellTitles = new(StringComparer.OrdinalIgnoreCase)
    {
        "sh", "bash", "zsh", "fish", "dash", "ash", "ksh", "mksh", "csh", "tcsh", "nu",
    };

    // Codex's default OSC 2 title is an animated spinner followed by the project name.
    // It does not contain the word "codex", which makes this the only title evidence
    // available when Codex runs on a remote host without the structured adapter.
    private const string CodexTitleSpinnerFrames = "⠋⠙⠹⠸⠼⠴⠦⠧⠇⠏";

    // Pi and oh-my-pi never spell out their name in a title: the leading π is the only
    // evidence, and oh-my-pi's "π > project" is told from Pi's "π - project" by the ">".
    private const char PiTitleMark = 'π';

    private static readonly Regex ShellPromptTitle =
        new(@"^[^@\s]+@[^:\s]+:\s*(?<cwd>\S.*)$", RegexOptions.Compiled);

    /// <summary>
    /// The agent started by a command line, or null when it starts no agent we know.
    /// Null is a real answer for the caller ("this is a plain shell command"), which is
    /// why an empty or unparseable line returns null too.
    /// </summary>
    public static string? FromCommand(string? commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine))
            return null;

        var tokens = commandLine.Split((char[])[' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < tokens.Length && i < 8; i++)
        {
            var token = tokens[i].Trim('"', '\'');
            if (token.Length == 0)
                continue;
            // Leading environment assignments (FOO=bar cmd …).
            if (token.Contains('=') && !token.StartsWith('-'))
                continue;
            // Flags belonging to a wrapper we already skipped (sudo -E, npx --yes …).
            if (token.StartsWith('-'))
                continue;

            var name = Normalize(token);
            if (Wrappers.Contains(name))
                continue;
            return CommandNames.GetValueOrDefault(name);
        }
        return null;
    }

    /// <summary>A title without the status glyph agents put in front of it: Claude Code's
    /// "✳" and braille spinner, Codex's spinner, "●" and the like. The glyph changes many
    /// times a second while an agent works, which is noise on a tab. Only a single non-ASCII
    /// symbol followed by a space counts, so "~/src" and "π - project" are left alone.
    /// oh-my-pi puts its π mark in front of the spinner ("π ⠏ task"); the tab's agent icon
    /// already says which agent it is, so the mark goes with the spinner.</summary>
    public static string WithoutStatusGlyph(string title)
    {
        var span = title.AsSpan().TrimStart();
        if (span.Length > 2 && span[0] == PiTitleMark && char.IsWhiteSpace(span[1])
            && TryStripGlyph(span[1..].TrimStart(), out var afterPi))
            return afterPi.ToString();
        return TryStripGlyph(span, out var rest) ? rest.ToString() : title;
    }

    private static bool TryStripGlyph(ReadOnlySpan<char> span, out ReadOnlySpan<char> rest)
    {
        rest = default;
        if (span.Length < 2 || span[0] < 0x80 || !char.IsWhiteSpace(span[1]))
            return false;
        var category = char.GetUnicodeCategory(span[0]);
        if (category is not (UnicodeCategory.OtherSymbol or UnicodeCategory.OtherPunctuation))
            return false;
        rest = span[1..].Trim();
        return !rest.IsEmpty;
    }

    /// <summary>The agent named by a terminal title, or null. Conservative on purpose:
    /// path-shaped tokens are skipped so a directory called "claude" in a title-reporting
    /// shell prompt is not mistaken for the agent running in it.</summary>
    public static string? FromTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
            return null;
        var titleSpan = title.AsSpan().TrimStart();
        if (CodexTitleSpinnerFrames.Contains(titleSpan[0])
            && (titleSpan.Length == 1 || char.IsWhiteSpace(titleSpan[1])))
        {
            return "codex";
        }
        if (titleSpan[0] == PiTitleMark && (titleSpan.Length == 1 || char.IsWhiteSpace(titleSpan[1])))
            return titleSpan[1..].TrimStart().StartsWith(">") ? "omp" : "pi";

        foreach (var raw in title.Split((char[])[' ', '\t', ':', ',', '|', '(', ')', '[', ']'],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            // "~/src/claude", "C:\tools\gemini" — a location, not a running program.
            if (raw.IndexOfAny(['/', '\\', '~']) >= 0)
                continue;
            var token = raw.Trim('"', '\'', '.', '*', '✳', '●', '·');
            if (token.Length == 0)
                continue;
            if (CommandNames.TryGetValue(Normalize(token), out var key))
                return key;
        }
        return null;
    }

    /// <summary>True when the title starts with a braille spinner frame: Claude Code and
    /// Codex animate one in front of their title while they work, and drop it (Claude shows
    /// "✳" instead) once they stop. Like the status glyph, it must be followed by a space or
    /// stand alone, so a title that merely contains braille is not a spinner.</summary>
    public static bool HasActivitySpinner(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
            return false;
        var span = title.AsSpan().TrimStart();
        return span[0] is >= '\u2800' and <= '\u28FF' && (span.Length == 1 || char.IsWhiteSpace(span[1]));
    }

    /// <summary>True for an exact shell-process title or a stock user-host prompt title.
    /// Both are definite evidence that an agent returned control to the shell.</summary>
    public static bool IsShellTitle(string? title) =>
        !string.IsNullOrWhiteSpace(title)
        && (ShellTitles.Contains(title.Trim().TrimStart('-'))
            || TryGetShellPromptDirectory(title, out _));

    /// <summary>Extracts the directory from a stock shell OSC title such as
    /// <c>root@host:/srv/app</c>. This title is also definite evidence that control
    /// returned to the shell.</summary>
    public static bool TryGetShellPromptDirectory(string? title, out string directory)
    {
        directory = "";
        if (string.IsNullOrWhiteSpace(title))
            return false;
        var match = ShellPromptTitle.Match(title);
        if (!match.Success)
            return false;
        directory = match.Groups["cwd"].Value;
        return true;
    }

    /// <summary>The agent identified by a process name (local tabs enumerate the processes
    /// inside their own job object, which is the strongest local signal we have).</summary>
    public static string? FromProcessName(string? processName) =>
        string.IsNullOrWhiteSpace(processName)
            ? null
            : CommandNames.GetValueOrDefault(Normalize(processName));

    /// <summary>The agent identified by an OSC 7501 <c>app=</c> field. Unlike a shell command
    /// line, this is a running CLI naming itself, so canonical identity keys whose bare command
    /// launches an IDE ("antigravity", "kiro", "cursor", "qoder") count alongside executable
    /// names.</summary>
    public static string? FromAppName(string? appName)
    {
        if (string.IsNullOrWhiteSpace(appName))
            return null;
        if (FromProcessName(appName) is { } key)
            return key;
        return AgentIdentities.Find(Normalize(appName)) is { IsAgent: true } identity ? identity.Key : null;
    }

    /// <summary>The first agent among a set of process names (job-object membership).</summary>
    public static string? FromProcessNames(IEnumerable<string>? processNames)
    {
        if (processNames is null)
            return null;
        string? generic = null;
        foreach (var name in processNames)
        {
            var key = FromProcessName(name);
            if (key is null)
                continue;
            if (key != AgentIdentities.Generic)
                return key; // a named agent beats "some agent"
            generic = key;
        }
        return generic;
    }

    /// <summary>Strips directories, quotes and executable extensions: "C:\bin\claude.exe" → "claude".
    /// Scoped package names ("@anthropic-ai/claude-code") keep their slash on purpose.</summary>
    private static string Normalize(string token)
    {
        var value = token.Trim().Trim('"', '\'');
        if (!value.StartsWith('@'))
        {
            var slash = value.LastIndexOfAny(['/', '\\']);
            if (slash >= 0)
                value = value[(slash + 1)..];
        }
        foreach (var extension in Extensions)
        {
            if (value.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
            {
                value = value[..^extension.Length];
                break;
            }
        }
        return value;
    }
}
