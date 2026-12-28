using System.Diagnostics;
using Microsoft.UI.Xaml.Controls;

namespace Resesh.Terminal;

/// <summary>What a program that tracks the mouse receives.</summary>
public enum TerminalMouseCapture
{
    /// <summary>Clicks, drags and the wheel; Shift selects instead.</summary>
    Always,

    /// <summary>The wheel only, so the terminal keeps selecting, copying and pasting; Shift
    /// sends a click to the program.</summary>
    Scroll,

    /// <summary>Nothing, with or without Shift.</summary>
    Never,
}

/// <summary>
/// Live terminal surface contract. Backends remain responsible for transport and emit raw bytes;
/// the selected surface owns parsing, rendering, input, and viewport sizing.
/// </summary>
public abstract partial class TerminalSurface : Grid, IDisposable
{
    /// <summary>Debug diagnostics sink (same pattern as SshTerminalSession.TraceHook).</summary>
    public static Action<string>? TraceHook { get; set; }

    /// <summary>Compiles highlight rules ahead of the terminals that use them, so opening a tab
    /// does not wait for it. Call off the UI thread.</summary>
    public static void PrecompileHighlights(IEnumerable<TerminalHighlight> rules) =>
        Native.Highlighter.Precompile(rules);

    public abstract event Action<byte[]>? InputReceived;
    /// <summary>The user typed, pasted or sent text into the terminal. Raised alongside the
    /// bytes in <see cref="InputReceived"/>, which also carries what the terminal sends by
    /// itself (focus and mouse reports, answers to the program's queries); those are not the
    /// user saying anything to the program.</summary>
    public abstract event Action? UserInputSent;
    public abstract event Action<int, int>? Resized;
    public abstract event TerminalOutputObservedHandler? OutputObserved;
    /// <summary>A rewind keyframe: the screen as VT text, its size and capture time. The memory
    /// is only valid during the call; a handler that keeps it copies it.</summary>
    public abstract event Action<ReadOnlyMemory<byte>, int, int, long>? KeyframeCaptured;
    public abstract event Action? ReconnectRequested;

    /// <summary>A window shortcut pressed while this terminal had focus: the binding id and
    /// the index of the chord that matched. Raised on the UI thread.</summary>
    public abstract event Action<string, int>? ShortcutRequested;
    public abstract event Action<int, int>? Ready;
    /// <summary>Raised on the UI thread when the terminal's text input enters a loaded, visible
    /// state and can accept keyboard focus.</summary>
    public abstract event Action? FocusReady;
    public abstract event Action<string>? TitleChanged;
    public abstract event Action<string, bool>? CommandChanged;
    public abstract event Action<TerminalCommandExecution>? CommandExecutionChanged;
    public abstract event Action<string, string?>? PromptContextChanged;
    public abstract event Action<string>? WorkingDirectoryReported;
    public abstract event Action<string>? WindowsWorkingDirectoryReported;
    public abstract event Action<string>? ContextReported;
    public abstract event Action<int, string>? AgentOscReceived;
    public abstract event Action? BellReceived;
    public abstract event Action<string>? CommandObserved;
    public abstract event Action<bool>? CommandsPanelOpenChanged;

    /// <summary>A finished command while history capture is on. Never raised by playback.</summary>
    public abstract event Action<TerminalCommandRecord>? CommandRecorded;

    public abstract int Columns { get; protected set; }
    public abstract int Rows { get; protected set; }

    /// <summary>The font size drawn now: the configured size plus the user's zoom.</summary>
    public abstract int ZoomedFontSize { get; }

    /// <summary>One cell's size in device pixels; (0, 0) before the font is measured.</summary>
    public abstract (int Width, int Height) CellPixelSize { get; }

    /// <summary>Holds the grid at 80 columns whatever the width (a telnet session that asks
    /// for it), or lets it follow the width again.</summary>
    public abstract void SetFixed80Columns(bool fixed80Columns);

    public abstract Task InitializeAsync();
    public abstract void WriteOutput(ReadOnlySpan<byte> data);
    public abstract void NotifyConnected();
    public abstract void NotifyDisconnected(string message, string action = "reconnect", bool neutral = false);
    /// <summary>Resets stuck terminal modes (mouse tracking, Kitty keyboard protocol, alternate
    /// screen, bracketed paste, scrolling region, synchronized output, pointer shape) without
    /// clearing scrollback or primary screen content.</summary>
    public abstract void ResetModes();
    public abstract void WriteDivider();
    public abstract void WriteNotice(string message);
    public abstract bool FocusTerminal();
    /// <summary>True while keyboard focus is in the terminal's text input.</summary>
    public abstract bool IsTerminalFocused { get; }
    /// <summary>True while keyboard focus sits inside the surface's own overlay controls
    /// (find bar, commands panel) rather than the terminal input.</summary>
    public abstract bool HasSurfaceFocus { get; }
    public abstract void SetInputEnabled(bool enabled);

    /// <summary>Stops drawing while nothing can show this terminal (a background tab, a
    /// minimized window). Output is still parsed and tracked; resuming redraws in full.</summary>
    public abstract void SetRenderingPaused(bool paused);

    /// <summary>Tracks whether the host window is currently active. When deactivated, cursor
    /// blinking pauses and focus reporting reflects the unfocused window instead of keeping
    /// the render thread and compositor waking up behind other apps.</summary>
    public virtual void SetWindowActive(bool active) { }
    public abstract void ToggleCommandsPanel();

    /// <summary>Pastes text as the user's input, honoring the shell's bracketed-paste mode.</summary>
    public abstract void PasteText(string text);

    /// <summary>Sees clipboard text the user pastes (Ctrl+V, right-click, the menu) before it
    /// is sent. Returning true means the owner handles it: asks first, sends it slowly, or
    /// drops it. Not called for text the app pastes itself.</summary>
    public Func<string, bool>? PasteInterceptor { get; set; }

    /// <summary>Sees bytes typed on the keyboard before they are sent (not pastes, mouse or
    /// focus reports, or the terminal's answers to the program). The second argument is true
    /// when the bytes came from a bare Escape key press, regardless of active key-encoding
    /// protocol. Returning true drops them.</summary>
    public Func<byte[], bool, bool>? TypedInputFilter { get; set; }

    /// <summary>True while the program has bracketed paste (mode 2004) on, so a pasted line
    /// break reaches it as text rather than as Enter.</summary>
    public abstract bool BracketedPaste { get; }

    /// <summary>True while the alternate screen is active (vim, htop, pagers).</summary>
    public virtual bool IsAlternateScreen => false;

    /// <summary>Sends bytes as if typed, scrolling to the bottom as typing does. Used to send
    /// a paste a piece at a time. <paramref name="pressesEnter"/> marks a piece that ends a
    /// pasted line, so the command it runs is detected as a typed Enter's would be.</summary>
    public abstract void SendInput(byte[] data, bool pressesEnter = false);

    /// <summary>Turns command-history capture on or off for this live terminal.</summary>
    public abstract void SetHistoryCapture(bool enabled);

    /// <summary>How much of the mouse a program that turns on mouse tracking gets.</summary>
    public abstract void SetMouseCapture(TerminalMouseCapture mode);

    /// <summary>Records the command still running now, with the output it has so far.</summary>
    public abstract void FlushHistory();

    /// <summary>Runs a terminal-scope shortcut (copy, zoom, clear, ...) as if its key was
    /// pressed. Returns false when this surface does not support it.</summary>
    public abstract bool InvokeShortcut(string id);

    private static IReadOnlyList<TerminalShortcut> _shortcuts = [];

    /// <summary>The app's shortcut table, set once at startup before any terminal is created.
    /// Terminals handle the <see cref="TerminalShortcut.Forward"/> = false entries themselves
    /// and raise <see cref="ShortcutRequested"/> for the rest.</summary>
    public static IReadOnlyList<TerminalShortcut> Shortcuts
    {
        get => _shortcuts;
        set => _shortcuts = value ?? [];
    }

    /// <summary>A tooltip naming its shortcut, as "Close commands (Ctrl+Shift+O)"; just the text
    /// when the table has no such shortcut.</summary>
    internal static string WithShortcut(string text, string id) =>
        _shortcuts.FirstOrDefault(shortcut => shortcut.Id == id) is { Label.Length: > 0 } shortcut
            ? $"{text} ({shortcut.Label})"
            : text;

    /// <summary>The shortcut a key press in a terminal matches, if any.</summary>
    internal static (TerminalShortcut Shortcut, int ChordIndex)? MatchShortcut(
        int virtualKey, bool control, bool shift, bool alt)
    {
        foreach (var shortcut in _shortcuts)
        {
            for (var i = 0; i < shortcut.Chords.Count; i++)
            {
                var chord = shortcut.Chords[i];
                if (chord.Key == virtualKey && chord.Ctrl == control && chord.Shift == shift && chord.Alt == alt)
                    return (shortcut, i);
            }
        }
        return null;
    }
    public abstract void ScrollToCommand(long id);
    public abstract void SetRulerPresentation(bool isSplit, bool isGroupFocused);
    public abstract void SetPromptPlatform(string? platform);
    /// <summary>An agent is running in this terminal (the tab's agent detection): its
    /// transcript is not read for shell commands and the ruler hides until it exits.</summary>
    public abstract void SetAgentRunning(bool running);
    public abstract void SetInitialOptions(
        int fontSize,
        string fontFamily,
        Native.TerminalTheme theme,
        bool copyOnSelect,
        bool rightClickPaste,
        int scrollback,
        IReadOnlyList<TerminalHighlight>? highlights = null,
        bool readOnly = false,
        bool fixed80Columns = false);
    public abstract void ApplyOptions(
        int? fontSize = null,
        string? fontFamily = null,
        Native.TerminalTheme? theme = null,
        bool? copyOnSelect = null,
        bool? rightClickPaste = null,
        int? scrollback = null);
    public abstract void ApplyHighlights(IReadOnlyList<TerminalHighlight> rules);
    public abstract Task<(string Context, string? Platform)?> RequestPromptContextAsync();
    public abstract Task ShowReplayAsync(int columns, int rows, ReadOnlyMemory<byte> keyframe, IReadOnlyList<TerminalReplayEvent> events);
    public abstract Task LoadPlaybackAsync(int columns, int rows, IReadOnlyList<TerminalTimedReplayEvent> events);
    public abstract Task SeekPlaybackAsync(double time);
    public abstract void Dispose();
}

/// <summary>One key combination as the terminal surfaces match it: a Windows virtual-key code
/// (as WinUI reports it) plus exact modifier state.</summary>
public sealed record TerminalKeyChord(int Key, bool Ctrl, bool Shift, bool Alt);

/// <summary>A shortcut the terminal must recognize. <paramref name="Forward"/> shortcuts go to the
/// window; the others are terminal actions the surface runs itself. <paramref name="WhenSplit"/>
/// shortcuts only take the key while the window is split; otherwise the shell receives it.
/// <paramref name="Label"/> is the chord as the app shows it, for the terminal's own tooltips.</summary>
public sealed record TerminalShortcut(
    string Id,
    bool Forward,
    bool WhenSplit,
    IReadOnlyList<TerminalKeyChord> Chords,
    string Label = "");

internal static class TerminalLinkPolicy
{
    internal static void Open(string? value, Action<string>? trace = null)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception exception)
        {
            trace?.Invoke($"openLink failed: {exception.Message}");
        }
    }
}

public delegate void TerminalOutputObservedHandler(ReadOnlySpan<byte> data, long unixTimeMilliseconds);
public sealed record TerminalReplayEvent(string Type, string Data);
public sealed record TerminalTimedReplayEvent(double Time, string Type, string Data);

public static class TerminalSurfaceFactory
{
    /// <summary>Live tabs, rewind and recording playback all draw in-process with
    /// libghostty-vt (<see cref="Native.NativeTerminalSurface"/>).</summary>
    public static TerminalSurface Create() =>
        Native.NativeTerminalSurface.UnavailableReason is { } reason
            ? throw new InvalidOperationException(
                $"The terminal libraries could not be loaded ({reason}). Reinstall Resesh, or for a development "
                + "build run eng/build-ghostty-vt.ps1.")
            : new Native.NativeTerminalSurface();
}
