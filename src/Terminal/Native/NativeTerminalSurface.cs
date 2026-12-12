using System.Runtime.InteropServices;
using System.Text;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;

namespace Resesh.Terminal.Native;

/// <summary>
/// Live terminal drawn in-process: libghostty-vt parses on the backend's reader thread and a
/// Direct2D/DirectWrite renderer presents into a SwapChainPanel from the surface's render
/// thread, so the terminal is ordinary XAML content. Partial files: Rendering (the render
/// thread and frames), Playback (rewind and recordings), TextInput (keyboard focus, IME), Links. Not implemented: UIA text for screen readers.
/// </summary>
public sealed unsafe partial class NativeTerminalSurface : TerminalSurface
{
    private const int BlinkMilliseconds = 530;
    private const long KeyframeMinimumBytes = 1024 * 1024;
    private const long KeyframeMinimumMilliseconds = 1000;
    private const long KeyframeMaximumMilliseconds = 10000;

    private const double ScrollBarWidth = 14;

    private readonly SwapChainPanel _panel = new();
    private readonly RectangleGeometry _panelClip = new();
    private readonly Microsoft.UI.Xaml.Controls.Primitives.ScrollBar _scrollBar = new()
    {
        Orientation = Orientation.Vertical,
        IndicatorMode = Microsoft.UI.Xaml.Controls.Primitives.ScrollingIndicatorMode.MouseIndicator,
        Width = ScrollBarWidth,
        SmallChange = 1,
        IsTabStop = false,
    };
    private bool _updatingScrollBar;

    // Find bar: ordinary XAML over the swap chain (no airspace to work around).
    private readonly Border _findBar = new();
    private readonly TextBox _findInput = new();
    private readonly TextBlock _findCount = new();
    private bool _findOpen;

    // Command marks, ruler, commands panel (terminal.html's addon-ruler.js).
    private readonly TerminalRuler _ruler = new();
    private readonly CommandsPanel _commandsPanel = new();
    private readonly Border _flash = new() { IsHitTestVisible = false, Visibility = Visibility.Collapsed };
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _flashTimer;
    private TerminalCommandBuffer? _commandBuffer;
    private CommandTracker? _commands;
    private bool _historyCapture;
    private string? _promptPlatform;
    private bool _agentRunning;
    private bool _annotationsPending;
    private bool _commandsPanelOpen;
    private readonly Border _toast = new() { Visibility = Visibility.Collapsed };
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _toastTimer;
    private const int AnnotationIntervalMs = 100;
    private long _lastAnnotationsMs;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _annotationTimer;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _commandScheduleTimer;
    private Action? _commandScheduleAction;
    private TerminalCommandBuffer? _commandScheduleBuffer;

    // Rewind and recording playback: the grid is pinned to the recorded size, replays run on a
    // worker thread (the shim serializes terminal access) while rendering pauses.
    private (int Columns, int Rows)? _fixedGrid;
    private volatile bool _replaying;
    private int _replayGeneration;
    private readonly SemaphoreSlim _replayGate = new(1, 1);
    private PlaybackModel? _playback;
    private double _pendingPlaybackSeek;
    private double _playbackPosition = -1; // time the terminal currently shows (-1: unknown)
    private int _playbackIndex;           // next event to write when moving forward

    private sealed record PlaybackFrame(double Time, int Index, int Columns, int Rows, byte[] State);
    private sealed record PlaybackModel(TerminalTimedReplayEvent[] Events, List<PlaybackFrame> Frames);
    private AnnotationWorker? _annotations; // line times and the highlight lane, off the UI thread
    private int _rulerRefreshPosted;
    private IReadOnlyList<CommandMarkInfo> _rulerMarks = [];
    private IReadOnlyList<int> _rulerBookmarks = [];
    private readonly int[] _searchLineBuffer = new int[4096];
    private (ulong Total, ulong Offset, ulong Length) _scrollState;
    private readonly TerminalRenderer _renderer = new();
    private readonly Highlighter _highlighter = new();
    private readonly object _termGate = new();
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _blinkTimer;
    private readonly List<byte[]> _earlyOutput = [];
    private IntPtr _term;
    private Timer? _compressTimer;
    private GCHandle _self;
    private TerminalCell* _cells;
    private byte* _dirty;
    private string?[] _cellGraphemes = [];
    private int _cellCapacity;
    private int _dirtyCapacity;
    // FrameStats only: output parsed since the last drawn frame, and when that frame started.
    private long _statsParsedBytes;
    private long _statsParseTicks;
    private long _statsLastFrame;
    private long _statsAnnotationTicks;
    private long _statsKeyframeTicks;
    private volatile bool _disposed;
    private bool _initialized;
    private bool _readyRaised;
    private bool _reportedFocus;
    private bool _inputEnabled = true;
    private readonly SurfaceConnection _connection = new();
    private bool _isSplit;
    private GhosttyFrameInfo _lastInfo = new() { MouseShape = GhosttyNative.MouseShapeText };
    private readonly KeyCharacterSuppression _suppressedKey = new();
    private readonly Win32KeyInput _win32Input = new();
    private float _fontScale;

    // Rewind keyframes (guarded by _termGate): same cadence as terminal.html.
    private long _keyframeBytes;
    private long _lastKeyframeMs;
    private long _lastObservedMs;
    private bool _modesDirty; // backend output arrived since creation or last ResetModes

    private int _fontSize = TerminalDefaults.FontSize;
    private int _zoomDelta;
    private string _fontFamily = TerminalDefaults.FontFamily;
    private TerminalTheme _theme = TerminalTheme.Initial;
    private bool _copyOnSelect;
    private bool _rightClickPaste;
    private TerminalMouseCapture _mouseCapture = TerminalMouseCapture.Scroll;
    private int _scrollback = TerminalDefaults.Scrollback;
    private bool _readOnly;
    private bool _fixed80Columns;

    // A pointer gesture is either a selection (_selecting) or buttons held down for the program
    // (_buttonsDown, a bit per button); never both. CancelPointerGesture ends either one when the
    // gesture can no longer finish normally (capture lost, input disabled, unloaded).
    private bool _selecting;
    private int _pressClicks;
    private double _wheelAccumulated;
    private int _autoscroll; // 0 none, 1 up, 2 down (libghostty-vt's request while dragging)
    private (float X, float Y) _lastPointer;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _autoscrollTimer;
    private uint _buttonsDown;
    private (float X, float Y) _lastMouseReport; // grid pixels of the last report to the program

    /// <summary>Why the surface cannot be used on this machine, or null when it can.</summary>
    public static string? UnavailableReason => GhosttyNative.TryLoad();

    public override event Action<byte[]>? InputReceived;
    public override event Action? UserInputSent;
    public override event Action<int, int>? Resized;
    public override event TerminalOutputObservedHandler? OutputObserved;
    public override event Action<ReadOnlyMemory<byte>, int, int, long>? KeyframeCaptured;
    public override event Action? ReconnectRequested;
    public override event Action<string, int>? ShortcutRequested;
    public override event Action<int, int>? Ready;
    public override event Action? FocusReady;
    public override event Action<string>? TitleChanged;
    public override event Action<string, bool>? CommandChanged;
    public override event Action<TerminalCommandExecution>? CommandExecutionChanged;
    public override event Action<string, string?>? PromptContextChanged;
    public override event Action<string>? WorkingDirectoryReported;
    public override event Action<string>? WindowsWorkingDirectoryReported;
    public override event Action<string>? ContextReported;
    public override event Action<int, string>? AgentOscReceived;
    public override event Action? BellReceived;
    public override event Action<string>? CommandObserved;
    public override event Action<bool>? CommandsPanelOpenChanged;
    public override event Action<TerminalCommandRecord>? CommandRecorded;

    public override int Columns { get; protected set; } = 80;
    public override int Rows { get; protected set; } = 24;

    private int EffectiveFontSize => Math.Clamp(_fontSize + _zoomDelta, 6, 72);

    public override int ZoomedFontSize => EffectiveFontSize;

    public NativeTerminalSurface()
    {
        if (UnavailableReason is { } reason)
            throw new InvalidOperationException(reason);

        AutomationProperties.SetAutomationId(this, "NativeTerminalSurface");
        AutomationProperties.SetName(this, "Terminal");
        IsTabStop = true;
        UseSystemFocusVisuals = false;
        Background = new SolidColorBrush(RgbColor.ToColor(_theme.Background));
        _panel.IsHitTestVisible = false;
        _panel.Clip = _panelClip;
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(TerminalRuler.LaneWidth) });
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(ScrollBarWidth) });
        Children.Add(_panel);
        Children.Add(_flash);
        SetColumn(_ruler, 1);
        Children.Add(_ruler);
        SetColumn(_scrollBar, 2);
        Children.Add(_scrollBar);
        Children.Add(_ruler.Card);
        Children.Add(_commandsPanel);
        _ruler.JumpRequested += JumpToMark;
        _ruler.LineRequested += (line, snapped) =>
        {
            if (snapped)
            {
                ScrollLineToCenter(line);
            }
            else if (_term != IntPtr.Zero)
            {
                GhosttyNative.rvt_scroll(_term, GhosttyNative.ScrollRow, Math.Max(0, line - Rows / 2));
                RequestFrame();
            }
        };
        _ruler.LineText = line => _commandBuffer?.LineText(line);
        _ruler.LineTime = line => _annotations?.TimeOf(line);
        _ruler.CopyRequested += CopyMarkOutput;
        _commandsPanel.JumpRequested += JumpToMark;
        _commandsPanel.CopyRequested += CopyMarkOutput;
        _commandsPanel.CloseRequested += () => SetCommandsPanelOpen(false);
        _flashTimer = DispatcherQueue.CreateTimer();
        _flashTimer.Interval = TimeSpan.FromMilliseconds(700);
        _flashTimer.IsRepeating = false;
        _flashTimer.OnTick(() => _flash.Visibility = Visibility.Collapsed);
        _flash.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0x47, 0xF2, 0xCC, 0x60));
        _flash.VerticalAlignment = VerticalAlignment.Top;
        // ValueChanged, not Scroll: Scroll fires only for pointer input, while keyboard and
        // UI Automation (screen readers, tests) move the bar through its value.
        _scrollBar.ValueChanged += OnScrollBarValueChanged;
        ConfigureFindBar();
        ConfigureTextInput();

        _renderer.GraphemeAt = GraphemeAt;
        FrameStats.StartUiProbe(DispatcherQueue);
        _renderer.SwapChainChanged += OnRendererSwapChainChanged;
        _blinkTimer = DispatcherQueue.CreateTimer();
        _blinkTimer.Interval = TimeSpan.FromMilliseconds(BlinkMilliseconds);
        _blinkTimer.OnTick(() =>
        {
            _cursorBlinkOn = !_cursorBlinkOn;
            MarkCursorDirty();
            RequestFrame();
        });

        _panel.SizeChanged += (_, _) => Relayout();
        _panel.CompositionScaleChanged += (_, _) => Relayout();
        Loaded += (_, _) =>
        {
            if (_disposed)
                return;
            _loaded = true;
            _visible = Visibility == Visibility.Visible;
            RefreshCaretBlinkPreference();
            SyncBlinkTimer();
            AttachSwapChain();
            Relayout();
            if (_visible && !_renderingPaused)
            {
                PrimeSwapChain();
                if (_visualAnnotationsStale)
                {
                    _visualAnnotationsStale = false;
                    QueueAnnotations();
                }
            }
            RequestFrame();
            if (_visible && _textInput.IsLoaded)
                FocusReady?.Invoke();
        };
        Unloaded += (_, _) =>
        {
            // Re-parenting (a split, a tab moved between groups) raises Unloaded after the
            // surface is already back in the tree; detaching then would leave it blank.
            if (IsLoaded)
                return;
            _loaded = false;
            SyncBlinkTimer();
            CancelPointerGesture();
            ReleaseHeldWin32Keys();
            AttachSwapChain(detach: true);
            lock (_renderGate)
                _renderer.Trim();
        };
        RegisterPropertyChangedCallback(VisibilityProperty, (_, _) =>
        {
            _visible = Visibility == Visibility.Visible;
            SyncBlinkTimer();
            ForceFull();
            if (_visible)
            {
                if (!_renderingPaused)
                {
                    PrimeSwapChain();
                    RequestFrame();
                    // A hidden surface never draws, so its buffers hold whatever was last shown.
                    // Draw before the frame that reveals it (a tab switch, a split).
                    DrawFrame();
                    if (_visualAnnotationsStale)
                    {
                        _visualAnnotationsStale = false;
                        QueueAnnotations();
                    }
                }
                if (_loaded && _textInput.IsLoaded)
                    FocusReady?.Invoke();
            }
            else
            {
                lock (_renderGate)
                    _renderer.Trim();
            }
        });

        PreviewKeyDown += OnKeyDown;
        PreviewKeyUp += OnKeyUp;
        GotFocus += (_, _) => SetFocused(true);
        LostFocus += (_, _) => SetFocused(false);
        PointerPressed += OnPointerPressed;
        PointerMoved += OnPointerMoved;
        PointerReleased += OnPointerReleased;
        // A release first gives up capture after finishing its gesture, so this only ends
        // gestures that were cut short (alt-tab, a flyout, a window taking the mouse).
        PointerCaptureLost += (_, _) => CancelPointerGesture();
        PointerCanceled += (_, _) => CancelPointerGesture();
        PointerExited += (_, _) => UpdateHoverLink(null);
        PointerWheelChanged += OnPointerWheelChanged;
        ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.IBeam);
    }

    // ---- lifecycle ------------------------------------------------------------------------

    public override Task InitializeAsync()
    {
        if (_initialized || _disposed)
            return Task.CompletedTask;
        _initialized = true;
        _self = GCHandle.Alloc(this);
        _compressTimer = new Timer(CompressTick);
        lock (_termGate)
        {
            _term = GhosttyNative.rvt_new((ushort)Columns, (ushort)Rows, (nuint)Math.Max(0, _scrollback),
                &OnNativeEvent, GCHandle.ToIntPtr(_self));
            if (_term == IntPtr.Zero)
            {
                _self.Free();
                _initialized = false;
                throw new InvalidOperationException("libghostty-vt could not create a terminal.");
            }
            ApplyColors();
            foreach (var chunk in _earlyOutput)
                fixed (byte* p = chunk)
                    GhosttyNative.rvt_write(_term, p, (nuint)chunk.Length);
            _earlyOutput.Clear();
            CaptureKeyframeLocked(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        }
        RegisterRenderSurface();
        CreateCommandTracker();
        Relayout();
        return Task.CompletedTask;
    }

    public override void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _blinkTimer.Stop();
        _flashTimer.Stop();
        _toastTimer?.Stop();
        _annotationTimer?.Stop();
        _commandScheduleTimer?.Stop();
        _commandScheduleAction = null;
        _commandScheduleBuffer = null;
        _autoscrollTimer?.Stop();
        _ruler.StopTimers();
        UnregisterRenderSurface();
        _annotations?.Dispose(wait: true); // its pass may be reading the terminal freed below
        _commands?.Dispose();
        _commandBuffer?.Detach();
        // Frames read _term under _renderGate alone. Freeing under _renderGate as well means a
        // frame on the shared render thread either finishes before the free or sees _term zero.
        // No deadlock: the render thread takes only _renderGate (then the device gate), and
        // _termGate's holders off the UI thread (output parsing, replay) never take _renderGate,
        // so nothing waits for _termGate while holding _renderGate except this thread.
        lock (_renderGate)
        {
            lock (_termGate)
            {
                if (_term != IntPtr.Zero)
                    GhosttyNative.rvt_free(_term);
                _term = IntPtr.Zero;
            }
            _rendererRetry?.Dispose();
        }
        _compressTimer?.Dispose();
        if (_self.IsAllocated)
            _self.Free();
        _renderer.SwapChainChanged -= OnRendererSwapChainChanged;
        AttachSwapChain(detach: true);
        lock (_renderGate)
        {
            _renderer.Dispose();
            if (_cells != null) NativeMemory.Free(_cells);
            if (_dirty != null) NativeMemory.Free(_dirty);
            _cells = null;
            _dirty = null;
            _cellGraphemes = [];
        }
    }

    // ---- output ---------------------------------------------------------------------------

    /// <summary>Parses on the caller's (backend reader) thread; the next composition frame draws it.</summary>
    public override void WriteOutput(ReadOnlySpan<byte> data)
    {
        if (_disposed || data.IsEmpty)
            return;
        lock (_termGate)
        {
            _modesDirty = true;
            WriteObservedLocked(data);
        }
    }

    /// <summary>Writes bytes into the terminal and emits them to <see cref="OutputObserved"/> in
    /// the same stream order so rewind and recordings see identical transitions. Caller holds
    /// <see cref="_termGate"/>.</summary>
    private void WriteObservedLocked(ReadOnlySpan<byte> data)
    {
        // Replay takes the events strictly after a keyframe's time, so output must never
        // share a millisecond with the keyframe that already contains earlier output.
        var unixMs = Math.Max(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), _lastKeyframeMs + 1);
        _lastObservedMs = unixMs;
        try
        {
            OutputObserved?.Invoke(data, unixMs);
        }
        catch (Exception exception)
        {
            TerminalSurface.TraceHook?.Invoke($"output observer failed: {exception.Message}");
        }
        if (FrameStats.Enabled)
        {
            var parseStart = FrameStats.Now();
            WriteToTerminal(data);
            Interlocked.Add(ref _statsParseTicks, FrameStats.Now() - parseStart);
            Interlocked.Add(ref _statsParsedBytes, data.Length);
        }
        else
        {
            WriteToTerminal(data);
        }
        if (_term == IntPtr.Zero)
            return;
        _keyframeBytes += data.Length;
        var since = unixMs - _lastKeyframeMs;
        if (since >= KeyframeMinimumMilliseconds &&
            (_keyframeBytes >= KeyframeMinimumBytes || since >= KeyframeMaximumMilliseconds))
            CaptureKeyframeLocked(unixMs);
    }

    /// <summary>Serializes the full screen as VT text on the parsing thread, so the keyframe
    /// holds exactly the output observed up to <paramref name="unixMs"/>.</summary>
    private void CaptureKeyframeLocked(long unixMs)
    {
        if (_term == IntPtr.Zero || _readOnly || KeyframeCaptured is not { } handler)
            return;
        var statsStart = FrameStats.Enabled ? FrameStats.Now() : 0;
        var buffer = GhosttyNative.rvt_format_vt(_term, out var length);
        if (FrameStats.Enabled)
            Interlocked.Add(ref _statsKeyframeTicks, FrameStats.Now() - statsStart);
        _keyframeBytes = 0;
        _lastKeyframeMs = Math.Max(unixMs, _lastObservedMs);
        // Handlers see the shim's buffer itself and copy what they keep: a keyframe is megabytes
        // on a large screen, and copying it here as well only made large-object garbage.
        using var native = new NativeBytes(buffer, length);
        try
        {
            handler(native.Length > 0 ? native.Memory : EmptyKeyframe, Columns, Rows, _lastKeyframeMs);
        }
        catch (Exception exception)
        {
            TerminalSurface.TraceHook?.Invoke($"keyframe capture failed: {exception.Message}");
        }
    }

    // An empty screen still needs a non-empty keyframe.
    private static readonly byte[] EmptyKeyframe = "\u001b[0m"u8.ToArray();

    /// <summary>A shim-allocated buffer as <see cref="Memory{T}"/>, freed on dispose.</summary>
    private sealed class NativeBytes(byte* pointer, nuint length) : System.Buffers.MemoryManager<byte>
    {
        public int Length { get; } = pointer == null ? 0 : checked((int)length);

        public override Span<byte> GetSpan() => new(pointer, Length);

        public override System.Buffers.MemoryHandle Pin(int elementIndex = 0) => new(pointer + elementIndex);

        public override void Unpin()
        {
        }

        protected override void Dispose(bool disposing)
        {
            if (pointer != null)
                GhosttyNative.rvt_free_buffer(pointer, length);
            pointer = null;
        }
    }

    private void WriteToTerminal(ReadOnlySpan<byte> data)
    {
        lock (_termGate)
        {
            if (_disposed)
                return;
            if (_term == IntPtr.Zero)
            {
                _earlyOutput.Add(data.ToArray());
                return;
            }
            fixed (byte* p = data)
                GhosttyNative.rvt_write(_term, p, (nuint)data.Length);
        }
        // Pair with ForceFull()'s full fence on resume/show so output written concurrently
        // with becoming visible is never stranded without either a frame or an annotation pass.
        Thread.MemoryBarrier();
        if (_renderingPaused || !_visible)
        {
            QueuePausedAnnotation();
            return;
        }
        RequestFrame();
    }

    private void WriteDisplayText(string text) => WriteToTerminal(Encoding.UTF8.GetBytes(text));

    private string Rule() => "\r\n\x1b[90m" + new string('─', Math.Max(Columns - 1, 10)) + "\x1b[0m\r\n";

    public override void NotifyConnected()
    {
        _connection.Connected();
        RefreshCommands()?.SetExecutionReporting(!_readOnly);
    }

    public override void NotifyDisconnected(string message, string action = "reconnect", bool neutral = false)
    {
        _connection.Disconnected();
        if (RefreshCommands() is { } commands)
        {
            // Before the divider, which is not the command's output: records the open command
            // and forgets everything the next connection's shell must establish afresh.
            commands.ResetConnection();
            commands.SetExecutionReporting(false);
        }
        // A program that died with the connection never sent its teardown sequences; reset
        // modes before printing the notice so it lands on the primary screen, not clipped or held.
        ResetModes();
        WriteDisplayText(Rule() + (neutral ? "\x1b[90m" : "\x1b[1;33m") +
            (string.IsNullOrEmpty(message) ? "Disconnected." : message) +
            "\x1b[0m Press Enter to " + (string.IsNullOrEmpty(action) ? "reconnect" : action) + ".\r\n");
    }

    public override void ResetModes()
    {
        if (_disposed)
            return;
        _suppressedKey.Clear();
        _win32Input.Clear();
        _buttonsDown = 0;
        EndSelectionGesture(null);
        SetAutoscroll(0);
        lock (_termGate)
        {
            // Skip when no backend output arrived since creation or the last reset so a fresh
            // tab or back-to-back disconnect+reconnect never emits empty reset events into capture.
            if (_term != IntPtr.Zero && _modesDirty)
            {
                WriteObservedLocked(TerminalModeReset.SequenceFor(_term));
                _modesDirty = false;
            }
        }
        ForceFull();
        RequestFrame();
    }

    public override void WriteDivider() => WriteDisplayText(Rule());

    public override void WriteNotice(string message) => WriteDisplayText("\x1b[90m" + message + "\x1b[0m\r\n");

    [UnmanagedCallersOnly]
    private static void OnNativeEvent(IntPtr user, int kind, byte* data, nuint length)
    {
        try
        {
            if (GCHandle.FromIntPtr(user).Target is not NativeTerminalSurface self || self._disposed)
                return;
            // Raised with the shim lock held, on whichever thread changed the scrollback.
            if (kind == (int)GhosttyEventKind.Compress)
            {
                self.ScheduleCompression(CompressIdleMilliseconds);
                return;
            }
            var bytes = length == 0 ? [] : new ReadOnlySpan<byte>(data, checked((int)length)).ToArray();
            // Raised on the UI thread.
            self.DispatcherQueue.TryPost(() => self.DispatchNativeEvent((GhosttyEventKind)kind, bytes));
        }
        catch (Exception exception)
        {
            TerminalSurface.TraceHook?.Invoke($"ghostty event failed: {exception.Message}");
        }
    }

    private void DispatchNativeEvent(GhosttyEventKind kind, byte[] data)
    {
        if (_disposed)
            return;
        switch (kind)
        {
            case GhosttyEventKind.Pty:
                if (!_readOnly)
                    InputReceived?.Invoke(data);
                break;
            case GhosttyEventKind.Bell:
                BellReceived?.Invoke();
                break;
            case GhosttyEventKind.Title:
                _commands?.NoteTitleChanged();
                TitleChanged?.Invoke(Cap(Encoding.UTF8.GetString(data)));
                break;
            case GhosttyEventKind.Semantic:
                OnSemanticEvent(data);
                break;
            case GhosttyEventKind.WorkingDirectory:
                var directory = Encoding.UTF8.GetString(data);
                if (directory.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
                    WorkingDirectoryReported?.Invoke(directory);
                else if (directory.Length > 0)
                    WindowsWorkingDirectoryReported?.Invoke("9;" + directory); // OSC 9;9 form
                break;
            case GhosttyEventKind.Clipboard:
                if (!_readOnly)
                    CopyText(Encoding.UTF8.GetString(data));
                break;
            case GhosttyEventKind.Osc:
                var content = Encoding.UTF8.GetString(data);
                var separator = content.IndexOf(';');
                if (separator <= 0 || !int.TryParse(content.AsSpan(0, separator), out var code))
                    break;
                var payload = content[(separator + 1)..];
                // 7377 agent state; 9 / 777 notifications, 9;4 progress and 7501 program status
                // (rebuilt by the shim).
                // The remote session agent brackets the screen it sends again on a reattach:
                // 7377;replay;state=begin and state=end.
                if (code == 7377 && payload.StartsWith("replay;", StringComparison.Ordinal))
                    RefreshCommands()?.SetReplaying(payload.AsSpan("replay;".Length).SequenceEqual("state=begin"));
                else if (code is 7377 or 9 or 777 or 7501)
                    AgentOscReceived?.Invoke(code, payload.Length > 2048 ? payload[..2048] : payload);
                else if (code == 3008)
                {
                    RefreshCommands()?.OnOsc3008(payload);
                    ContextReported?.Invoke(payload);
                }
                break;
        }
    }

    // ---- scrollback compression -----------------------------------------------------------

    // Ghostty's own timings (src/renderer/Thread.zig): compress once the scrollback has been
    // still for 250 ms, then a bounded step every millisecond until it is done.
    private const int CompressIdleMilliseconds = 250;
    private const int CompressStepMilliseconds = 1;
    private static readonly TimeSpan CompressSlice = TimeSpan.FromMilliseconds(2);

    private void ScheduleCompression(int delayMilliseconds)
    {
        try
        {
            _compressTimer?.Change(delayMilliseconds, Timeout.Infinite);
        }
        catch (ObjectDisposedException)
        {
        }
    }

    /// <summary>
    /// Runs on the thread pool and never waits for the terminal, so output always wins. Windows
    /// timers can't fire every millisecond, so one tick runs steps for up to 2 ms instead.
    /// </summary>
    private void CompressTick(object? state)
    {
        var start = System.Diagnostics.Stopwatch.GetTimestamp();
        while (true)
        {
            if (!Monitor.TryEnter(_termGate))
            {
                ScheduleCompression(CompressIdleMilliseconds);
                return;
            }
            int status;
            try
            {
                if (_term == IntPtr.Zero)
                    return;
                status = GhosttyNative.rvt_compress(_term);
            }
            finally
            {
                Monitor.Exit(_termGate);
            }
            if (status == GhosttyNative.CompressDone)
                return;
            if (status == GhosttyNative.CompressWait)
            {
                ScheduleCompression(CompressIdleMilliseconds);
                return;
            }
            if (System.Diagnostics.Stopwatch.GetElapsedTime(start) >= CompressSlice)
            {
                ScheduleCompression(CompressStepMilliseconds);
                return;
            }
        }
    }

    // ---- layout and drawing ---------------------------------------------------------------

    private void Relayout()
    {
        if (_disposed || _panel.ActualWidth <= 0 || _panel.ActualHeight <= 0)
            return;
        int cols, rows;
        bool sizeChanged, cellChanged;
        // The render thread reads the grid size and buffers under this lock.
        lock (_renderGate)
        {
            var cell = (_renderer.CellWidth, _renderer.CellHeight);
            (cols, rows, sizeChanged) = RelayoutLocked();
            cellChanged = cell != (_renderer.CellWidth, _renderer.CellHeight);
        }
        if (!_initialized)
            return;
        if (!_readyRaised)
        {
            _readyRaised = true;
            Ready?.Invoke(cols, rows);
        }
        else if (sizeChanged || cellChanged)
        {
            // A new font size can keep the grid and still change its pixel size, which the
            // pty reports to programs (TIOCGWINSZ) alongside the grid.
            Resized?.Invoke(cols, rows);
        }
    }

    public override (int Width, int Height) CellPixelSize
    {
        get
        {
            lock (_renderGate)
                return (_renderer.CellWidth, _renderer.CellHeight);
        }
    }

    public override void SetFixed80Columns(bool fixed80Columns)
    {
        if (_fixed80Columns == fixed80Columns)
            return;
        _fixed80Columns = fixed80Columns;
        Relayout();
    }

    private (int Columns, int Rows, bool SizeChanged) RelayoutLocked()
    {
        var scale = _panel.CompositionScaleX > 0 ? _panel.CompositionScaleX : (float)(XamlRoot?.RasterizationScale ?? 1);
        var fontChanged = scale != _fontScale;
        if (fontChanged)
        {
            _fontScale = scale;
            _renderer.SetFont(_fontFamily, EffectiveFontSize * scale);
            ApplyTextInputStyle();
        }
        // The swap chain is window-sized and always shown whole; the clip, which commits with
        // this layout pass, cuts it to the pane (see TerminalRenderer.Resize).
        _panelClip.Rect = new Windows.Foundation.Rect(0, 0, _panel.ActualWidth, _panel.ActualHeight);
        var pixelWidth = (int)Math.Round(_panel.ActualWidth * scale);
        var pixelHeight = (int)Math.Round(_panel.ActualHeight * scale);
        var buffersResized = pixelWidth != _renderer.PixelWidth || pixelHeight != _renderer.PixelHeight;
        // Buffers sized for the whole window: a split or zoom then never reallocates them.
        var window = XamlRoot?.Size ?? default;
        var created = _renderer.Resize(pixelWidth, pixelHeight,
            (int)Math.Ceiling(window.Width * scale), (int)Math.Ceiling(window.Height * scale));
        _renderer.SetCompositionScale(scale, scale);

        _renderer.OriginX = (int)Math.Round(6 * scale);
        var cols = _fixedGrid?.Columns ?? (_fixed80Columns ? 80 : Math.Max(2, (pixelWidth - _renderer.OriginX) / _renderer.CellWidth));
        var rows = _fixedGrid?.Rows ?? Math.Max(1, pixelHeight / _renderer.CellHeight);
        var sizeChanged = cols != Columns || rows != Rows;
        Columns = cols;
        Rows = rows;
        EnsureCellBuffers();
        if (_term != IntPtr.Zero && (sizeChanged || fontChanged || !_readyRaised))
        {
            GhosttyNative.rvt_resize(_term, (ushort)cols, (ushort)rows, (uint)_renderer.CellWidth, (uint)_renderer.CellHeight);
            if (sizeChanged)
                _annotations?.ResetOverview(); // reflow rewraps rows: indexed line numbers all move
        }
        ForceFull();
        RequestFrame();
        // Resized buffers are black until drawn. Draw them in this layout pass so the
        // frame that shows the new size (a split, a zoom, a window resize) has content,
        // and give a new swap chain to the panel only once it has presented a frame.
        if (buffersResized)
            DrawFrame();
        if (created)
            AttachSwapChain();
        PlaceTextInput();
        return (cols, rows, sizeChanged);
    }

    /// <summary>A surface loaded hidden (a background tab) has no size, so Relayout made no
    /// swap chain. Make a window-sized one now and present the background into it: the frame
    /// that first shows the tab then only changes the chain's source size, and a chain with
    /// nothing presented yet would show black.</summary>
    private void PrimeSwapChain()
    {
        lock (_renderGate)
            PrimeSwapChainLocked();
    }

    private void PrimeSwapChainLocked()
    {
        if (_disposed || _renderingPaused || _renderer.SwapChain is not null || XamlRoot is not { } root)
            return;
        var scale = (float)root.RasterizationScale;
        var width = (int)Math.Ceiling(root.Size.Width * scale);
        var height = (int)Math.Ceiling(root.Size.Height * scale);
        if (width <= 0 || height <= 0)
            return;
        _renderer.Resize(width, height, width, height);
        _renderer.SetCompositionScale(scale, scale);
        _renderer.Clear(_theme.Background);
        AttachSwapChain();
    }

    private void EnsureCellBuffers()
    {
        var needed = checked(Columns * Rows);
        if (needed > _cellCapacity || _cells == null)
        {
            var capacity = Math.Max(needed, 1);
            var cells = (TerminalCell*)NativeMemory.AllocZeroed(checked((nuint)capacity * (nuint)sizeof(TerminalCell)));
            if (_cells != null) NativeMemory.Free(_cells);
            _cells = cells;
            _cellGraphemes = new string?[capacity];
            _cellCapacity = capacity;
        }
        // A narrower, taller grid can need more dirty flags without needing more cells.
        if (Rows > _dirtyCapacity || _dirty == null)
        {
            var capacity = Math.Max(Rows, 512);
            var dirty = (byte*)NativeMemory.AllocZeroed((nuint)capacity);
            if (_dirty != null) NativeMemory.Free(_dirty);
            _dirty = dirty;
            _dirtyCapacity = capacity;
        }
    }

    /// <summary>Raised under the device lock, possibly on a render thread recovering from a lost
    /// device, so the panel is updated later on the UI thread.</summary>
    private void OnRendererSwapChainChanged()
    {
        if (_disposed)
            return;
        ForceFull();
        DispatcherQueue.TryPost(() =>
        {
            if (_disposed)
                return;
            AttachSwapChain();
            RequestFrame();
        });
    }

    private void AttachSwapChain(bool detach = false)
    {
        // Held while the panel takes the chain, so device recovery can't release it meanwhile.
        lock (TerminalRenderer.DeviceGate)
            AttachSwapChainLocked(detach);
    }

    private void AttachSwapChainLocked(bool detach)
    {
        var chain = detach ? null : _renderer.SwapChain;
        if (chain is not null && !IsLoaded)
            return;
        var unknown = ((WinRT.IWinRTObject)_panel).NativeObject.ThisPtr;
        var iid = new Guid("63aad0b8-7c24-40ff-85a8-640d944cc325"); // ISwapChainPanelNative
        Marshal.ThrowExceptionForHR(Marshal.QueryInterface(unknown, in iid, out var native));
        try
        {
            var setSwapChain = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)(*(IntPtr**)native)[3];
            Marshal.ThrowExceptionForHR(setSwapChain(native, chain?.NativePointer ?? IntPtr.Zero));
        }
        finally
        {
            Marshal.Release(native);
        }
    }

    private int _highlightRow;
    private Func<int, string?>? _highlightGrapheme;
    private uint? _marginColor;

    /// <summary>Mirrors libghostty-vt's scroll state; it has no change event, so every frame
    /// compares against the last values.</summary>
    private void UpdateScrollBar(in GhosttyFrameInfo info)
    {
        var state = (info.ScrollTotal, info.ScrollOffset, info.ScrollLength);
        if (state == _scrollState)
            return;
        _scrollState = state;
        var maximum = info.ScrollTotal > info.ScrollLength ? info.ScrollTotal - info.ScrollLength : 0;
        _updatingScrollBar = true;
        try
        {
            _scrollBar.Minimum = 0;
            _scrollBar.Maximum = maximum;
            _scrollBar.ViewportSize = Math.Max(1, info.ScrollLength);
            _scrollBar.LargeChange = Math.Max(1, info.ScrollLength - 1);
            _scrollBar.Value = Math.Min(info.ScrollOffset, maximum);
            _scrollBar.IsEnabled = maximum > 0;
        }
        finally
        {
            _updatingScrollBar = false;
        }
    }

    private void OnScrollBarValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs args)
    {
        if (_updatingScrollBar || _disposed || _term == IntPtr.Zero)
            return;
        GhosttyNative.rvt_scroll(_term, GhosttyNative.ScrollRow, (nint)Math.Round(args.NewValue));
        RequestFrame();
    }

    private void MarkCursorDirty() => Volatile.Write(ref _cursorRowDirty, 1);

    /// <summary>The grapheme text of a cell as the last frame read it, so it always matches the
    /// cells in <see cref="_cells"/>. Cached per cell until its row is read again, so the
    /// highlighter, renderer and link scanner only cross P/Invoke once per dirty cluster.</summary>
    private string? GraphemeAt(int x, int y)
    {
        if (_term == IntPtr.Zero || _cells == null || (uint)x >= (uint)Columns || (uint)y >= (uint)Rows)
            return null;
        var index = y * Columns + x;
        if (_cells[index].GraphemeLength <= 1)
            return null;
        if ((uint)index < (uint)_cellGraphemes.Length && _cellGraphemes[index] is { } cached)
            return cached;
        var text = ReadGrapheme(x, y);
        if ((uint)index < (uint)_cellGraphemes.Length)
            _cellGraphemes[index] = text;
        return text;
    }

    private string? ReadGrapheme(int x, int y)
    {
        var buffer = stackalloc uint[32];
        var n = GhosttyNative.rvt_frame_graphemes(_term, (ushort)x, (ushort)y, buffer, 32);
        if (n <= 32)
            return n <= 0 ? null : GraphemeText.Intern(new ReadOnlySpan<uint>(buffer, n));
        // A long pile of combining marks: ask again with room for all of it.
        var all = new uint[n];
        fixed (uint* codepoints = all)
            n = Math.Min(n, GhosttyNative.rvt_frame_graphemes(_term, (ushort)x, (ushort)y, codepoints, all.Length));
        return n <= 0 ? null : GraphemeText.Intern(all.AsSpan(0, n));
    }

    private void ApplyColors()
    {
        if (_term == IntPtr.Zero)
            return;
        fixed (uint* palette = _theme.Ansi)
            GhosttyNative.rvt_set_colors(_term, _theme.Foreground, _theme.Background, _theme.Cursor, palette);
        Background = new SolidColorBrush(RgbColor.ToColor(_theme.Background));
        _commandsPanel.ApplyTheme(_theme, _fontFamily);
        var b = _theme.Background;
        var luminance = ((b >> 16) & 0xFF) * 299 + ((b >> 8) & 0xFF) * 587 + (b & 0xFF) * 114;
        _ruler.SetTheme(dark: luminance < 128_000, _theme.Background, _theme.Foreground);
        _ruler.SetFontFamily(_fontFamily);
        lock (_renderGate)
            _marginColor = null; // the next frame reapplies an extended margin over the new theme
        ApplyTextInputStyle();
    }

    // ---- options --------------------------------------------------------------------------

    public override void SetInitialOptions(int fontSize, string fontFamily, TerminalTheme theme, bool copyOnSelect,
        bool rightClickPaste, int scrollback, IReadOnlyList<TerminalHighlight>? highlights = null, bool readOnly = false,
        bool fixed80Columns = false)
    {
        _fontSize = fontSize > 0 ? fontSize : TerminalDefaults.FontSize;
        _fontFamily = string.IsNullOrWhiteSpace(fontFamily) ? _fontFamily : fontFamily;
        _theme = theme;
        _copyOnSelect = copyOnSelect;
        _rightClickPaste = rightClickPaste;
        _scrollback = scrollback;
        _readOnly = readOnly;
        _fixed80Columns = fixed80Columns;
        lock (_renderGate)
            _highlighter.SetRules(highlights);
        Background = new SolidColorBrush(RgbColor.ToColor(_theme.Background));
    }

    public override void ApplyOptions(int? fontSize = null, string? fontFamily = null, TerminalTheme? theme = null,
        bool? copyOnSelect = null, bool? rightClickPaste = null, int? scrollback = null)
    {
        var relayout = false;
        if (fontSize is > 0 && fontSize != _fontSize) { _fontSize = fontSize.Value; relayout = true; }
        var fontChanged = !string.IsNullOrWhiteSpace(fontFamily) && fontFamily != _fontFamily;
        if (fontChanged) { _fontFamily = fontFamily!; relayout = true; }
        if (theme is not null)
        {
            _theme = theme;
            ApplyColors(); // repaints the panels in the new font too
        }
        else if (fontChanged)
        {
            // The commands panel and the ruler's card show commands in the terminal's font.
            _commandsPanel.ApplyTheme(_theme, _fontFamily);
            _ruler.SetFontFamily(_fontFamily);
        }
        if (copyOnSelect is { } c) _copyOnSelect = c;
        if (rightClickPaste is { } r) _rightClickPaste = r;
        if (scrollback is { } s && s != _scrollback)
        {
            _scrollback = s;
            if (_term != IntPtr.Zero)
                GhosttyNative.rvt_set_scrollback(_term, (nuint)Math.Max(0, s));
        }
        if (relayout)
            _fontScale = 0; // forces SetFont on the next layout pass
        ForceFull();
        Relayout();
        RequestFrame();
    }

    private void SetZoom(int delta)
    {
        var before = EffectiveFontSize;
        _zoomDelta = Math.Clamp(_fontSize + delta, 6, 72) - _fontSize;
        if (EffectiveFontSize == before)
            return;
        _fontScale = 0;
        Relayout();
    }

    // ---- focus ----------------------------------------------------------------------------

    public override bool IsTerminalFocused =>
        !_disposed && _textInput.FocusState != FocusState.Unfocused;

    public override bool HasSurfaceFocus =>
        !_disposed && ((_findOpen && IsFocusInside(_findBar)) || (_commandsPanelOpen && IsFocusInside(_commandsPanel)));

    private bool IsFocusInside(DependencyObject ancestor)
    {
        for (var element = XamlFocus.GetFocusedElement(XamlRoot) as DependencyObject;
            element is not null;
            element = VisualTreeHelper.GetParent(element))
        {
            if (ReferenceEquals(element, ancestor))
                return true;
        }
        return false;
    }

    public override bool FocusTerminal()
    {
        if (_disposed || !IsLoaded || !_textInput.IsLoaded || Visibility != Visibility.Visible)
            return false;
        if (_textInput.FocusState != FocusState.Unfocused)
            return true;
        return _textInput.Focus(FocusState.Programmatic);
    }

    private void SetFocused(bool focused)
    {
        _focused = focused;
        if (focused)
            RefreshCaretBlinkPreference();
        // Settles first: focus moving between the surface, its text box and the find field
        // raises a lost/got pair that is not a focus change for the program.
        DispatcherQueue.TryPost(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, ReportFocus);
        _cursorBlinkOn = true;
        SyncBlinkTimer();
        if (!focused)
        {
            FlushTextInput();
            _suppressedKey.Clear();
            ReleaseHeldWin32Keys();
        }
        else if (EffectiveFocused && !_renderingPaused && _visible) PlaceTextInput();
        MarkCursorDirty();
        RequestFrame();
    }

    /// <summary>Focus reporting (mode 1004): vim, tmux and others refresh or redraw on it.</summary>
    private void ReportFocus()
    {
        var effective = EffectiveFocused;
        if (effective == _reportedFocus || _disposed || _term == IntPtr.Zero || _readOnly || !_connection.IsLive)
            return;
        _reportedFocus = effective;
        var report = stackalloc byte[8];
        var n = GhosttyNative.rvt_focus(_term, effective ? 1 : 0, report, 8);
        if (n > 0)
            InputReceived?.Invoke(new ReadOnlySpan<byte>(report, n).ToArray());
    }

    /// <summary>Off while a tab is locked or behind the rewind player: keys, text, pointer and
    /// wheel all stop.</summary>
    public override void SetInputEnabled(bool enabled)
    {
        _inputEnabled = enabled;
        IsHitTestVisible = enabled;
        // No release would arrive while disabled: end a drag or held button now.
        if (!enabled)
        {
            CancelPointerGesture();
            ReleaseHeldWin32Keys();
        }
    }

    public override void SetRulerPresentation(bool isSplit, bool isGroupFocused)
    {
        _isSplit = isSplit;
        _ruler.SetPresentation(isSplit, isGroupFocused);
    }

    // ---- keyboard -------------------------------------------------------------------------

    [LibraryImport("user32.dll")] private static partial short GetKeyState(int virtualKey);
    [LibraryImport("user32.dll")] private static partial IntPtr GetKeyboardLayout(uint thread);
    [LibraryImport("user32.dll")] private static partial uint MapVirtualKeyExW(uint code, uint mapType, IntPtr layout);
    [LibraryImport("user32.dll")]
    private static partial int ToUnicodeEx(uint virtualKey, uint scanCode, byte* keyState, char* buffer, int capacity,
        uint flags, IntPtr layout);

    private static bool Down(int virtualKey) => (GetKeyState(virtualKey) & 0x8000) != 0;
    private static bool Toggled(int virtualKey) => (GetKeyState(virtualKey) & 1) != 0;

    private static int CurrentKeyMods(bool shift, bool control, bool alt) =>
        Win32KeyInput.BuildMods(
            shift, rightShift: Down(0xA1) && !Down(0xA0),
            control, rightControl: Down(0xA3) && !Down(0xA2),
            alt, rightAlt: Down(0xA5) && !Down(0xA4),
            super: Down(0x5B) || Down(0x5C), rightSuper: Down(0x5C) && !Down(0x5B),
            capsLock: Toggled(0x14),
            numLock: Toggled(0x90));

    private static bool IsModifierKey(VirtualKey key) => key is VirtualKey.Shift or VirtualKey.Control or VirtualKey.Menu
        or VirtualKey.LeftShift or VirtualKey.RightShift or VirtualKey.LeftControl or VirtualKey.RightControl
        or VirtualKey.LeftMenu or VirtualKey.RightMenu or VirtualKey.LeftWindows or VirtualKey.RightWindows
        or VirtualKey.CapitalLock or VirtualKey.NumberKeyLock or VirtualKey.Scroll;

    /// <summary>The text a key types in the current layout with only Shift and Caps Lock
    /// applied (so Ctrl/Alt chords can still be encoded as the character they modify).
    /// Dead keys and unmapped keys return an empty string.</summary>
    private static string TextFor(uint virtualKey, uint scanCode, bool shift)
    {
        var state = stackalloc byte[256];
        if (shift) { state[0x10] = 0x80; state[0xA0] = 0x80; }
        state[0x14] = (byte)(GetKeyState(0x14) & 1);
        var buffer = stackalloc char[8];
        // Flag 4: do not change the keyboard state (keeps pending dead keys intact).
        var n = ToUnicodeEx(virtualKey, scanCode, state, buffer, 8, 4, GetKeyboardLayout(0));
        return n > 0 ? new string(buffer, 0, n) : string.Empty;
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetKeyboardState(byte* keyState);

    /// <summary>What the key's WM_CHAR will carry, from the full keyboard state (Ctrl and Alt
    /// included, as TranslateMessage sees them); null for a dead key or an unreadable state.</summary>
    private static string? CharactersTypedBy(uint virtualKey, uint scanCode)
    {
        var state = stackalloc byte[256];
        if (!GetKeyboardState(state))
            return null;
        var buffer = stackalloc char[8];
        var n = ToUnicodeEx(virtualKey, scanCode, state, buffer, 8, 4, GetKeyboardLayout(0));
        return n >= 0 ? new string(buffer, 0, n) : null;
    }

    private void SuppressCharactersOf(ushort virtualKey, uint scanCode) =>
        _suppressedKey.Suppress(virtualKey, CharactersTypedBy(virtualKey, scanCode));

    /// <summary>Input aimed at the find bar or scroll bar is theirs, not the shell's.</summary>
    private bool FromTerminal(RoutedEventArgs args) =>
        ReferenceEquals(args.OriginalSource, this) || ReferenceEquals(args.OriginalSource, _textInput);

    private void OnKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (_disposed || !_inputEnabled || _term == IntPtr.Zero || !FromTerminal(args))
            return;
        // While an IME composes, every key (Enter commits, arrows pick candidates) is its own;
        // VK_PROCESSKEY marks a key the IME already took.
        if (_composing || (int)args.Key == 229)
            return;
        var virtualKey = (ushort)args.Key;
        var scanCode = args.KeyStatus.ScanCode;
        var extended = args.KeyStatus.IsExtendedKey;
        // Flush before moving suppression to the new key so a WM_CHAR from the previous key
        // (fast typing / key rollover) is still filtered by that key's suppression.
        FlushTextInput();
        _suppressedKey.KeyDown(virtualKey);
        if (TryHandleShortcut(virtualKey))
        {
            SuppressCharactersOf(virtualKey, scanCode);
            args.Handled = true;
            return;
        }
        var isModifier = IsModifierKey(args.Key);
        var win32Input = _connection.IsLive && GhosttyNative.rvt_win32_input(_term) != 0;
        if (isModifier && !win32Input)
            return;
        if (!_connection.IsLive)
        {
            // Not live again until the host says so: input meanwhile is dropped.
            if (args.Key == VirtualKey.Enter && _connection.RequestReconnect())
                ReconnectRequested?.Invoke();
            args.Handled = true;
            SuppressCharactersOf(virtualKey, scanCode);
            return;
        }

        var shift = Down(0x10);
        var control = Down(0x11);
        var alt = Down(0x12);
        var altGr = control && alt && Down(0xA5);

        if (win32Input)
        {
            HandleWin32KeyDown(args, virtualKey, scanCode, extended, isModifier, shift, control, alt, altGr);
            return;
        }

        var text = TextFor(virtualKey, scanCode, shift);
        var printable = text.Length > 0 && !char.IsControl(text[0]);
        // Plain and AltGr text reaches the text box, which knows dead keys, layouts and IMEs.
        if (printable && (!control && !alt || altGr))
            return;

        // Shift+Enter sends ESC CR (Meta+Enter), the newline chord Claude Code and similar
        // prompts read in legacy keyboard mode (terminal.html does the same). Full-screen
        // programs keep plain Enter, and a program that enabled the kitty keyboard protocol
        // or modifyOtherKeys state 2 gets the encoder's exact Shift+Enter instead.
        if (args.Key == VirtualKey.Enter && shift && !control && !alt
            && RefreshCommands() is not null && !_commandBuffer!.IsAlternate
            && GhosttyNative.rvt_kitty_flags(_term) == 0
            && GhosttyNative.rvt_modify_other_keys_state_2(_term) == 0)
        {
            args.Handled = true;
            SuppressCharactersOf(virtualKey, scanCode);
            SendUserInput([0x1B, 0x0D]);
            return;
        }

        var mods = CurrentKeyMods(shift, control, alt);
        var unshiftedText = TextFor(virtualKey, scanCode, shift: false);
        var unshifted = unshiftedText.Length > 0 ? (uint)char.ConvertToUtf32(unshiftedText, 0) : 0;
        var utf8 = printable ? Encoding.UTF8.GetBytes(text) : [];
        var output = stackalloc byte[128];
        int written;
        fixed (byte* u = utf8)
        {
            written = GhosttyNative.rvt_encode_key(_term, virtualKey, mods,
                args.KeyStatus.WasKeyDown ? GhosttyNative.KeyRepeat : GhosttyNative.KeyPress,
                u, (nuint)utf8.Length, unshifted, output, 128);
        }
        if (written < 0)
            return; // a key libghostty-vt does not know: leave it to XAML
        // Enter on a prompt-shaped line becomes a discovered command mark; checked before the
        // input round-trips, while the typed command is echoed but its newline is not.
        // Shift/Alt+Enter insert a newline rather than submit.
        if (args.Key == VirtualKey.Enter && !shift && !alt && !control)
            RefreshCommands()?.NotifyEnter();
        args.Handled = true; // also keeps Tab and the arrows from moving XAML focus
        SuppressCharactersOf(virtualKey, scanCode);
        if (written > 0)
            SendUserInput(new ReadOnlySpan<byte>(output, written).ToArray(),
                isEscape: args.Key == VirtualKey.Escape && !shift && !control && !alt);
    }

    private void HandleWin32KeyDown(KeyRoutedEventArgs args, ushort virtualKey, uint scanCode, bool extended,
        bool isModifier, bool shift, bool control, bool alt, bool altGr)
    {
        var scan = (ushort)Math.Min(scanCode, ushort.MaxValue);
        var action = args.KeyStatus.WasKeyDown ? GhosttyNative.KeyRepeat : GhosttyNative.KeyPress;
        var mods = CurrentKeyMods(shift, control, alt);

        if (isModifier)
        {
            // Keep dead-key composition undisturbed (e.g. ' then Shift+E -> É) and leave
            // args.Handled false so Windows still processes Alt/Win and lock-key toggles.
            if (_win32Input.PendingDeadKey || _readOnly)
                return;
            var modOutput = stackalloc byte[128];
            int usedWin32 = 0;
            var modWritten = GhosttyNative.rvt_encode_key_win32(_term, virtualKey, scan, extended ? 1 : 0, mods,
                action, null, 0, 0, 1, 0, 0, &usedWin32, modOutput, 128);
            if (modWritten > 0)
            {
                if (usedWin32 != 0)
                    _win32Input.RecordPress(new Win32PressedKey(virtualKey, scan, extended, true, 0, "", 0));
                InputReceived?.Invoke(new ReadOnlySpan<byte>(modOutput, modWritten).ToArray());
            }
            return;
        }

        var typed = CharactersTypedBy(virtualKey, scanCode);
        if (typed is null)
        {
            // Dead key: let TranslateMessage + _textInput compose it and flush UTF-8 to ConPTY.
            _win32Input.NoteDeadKey();
            return;
        }
        if (_win32Input.ConsumePendingDeadKey() && (!control && !alt || altGr)
            && typed.Length > 0 && !char.IsControl(typed[0]))
            return;

        var shiftOnlyText = TextFor(virtualKey, scanCode, shift);
        var unshiftedText = TextFor(virtualKey, scanCode, shift: false);
        var unshifted = unshiftedText.Length > 0 ? (uint)char.ConvertToUtf32(unshiftedText, 0) : 0;
        var (hasUnicode, unicodeChar, utf8Text) = Win32KeyInput.ResolveUnicodeChar(typed, shiftOnlyText, control, alt);
        var utf8 = utf8Text.Length > 0 ? Encoding.UTF8.GetBytes(utf8Text) : [];
        var output = stackalloc byte[128];
        int usedWin32Key = 0;
        int written;
        fixed (byte* u = utf8)
        {
            written = GhosttyNative.rvt_encode_key_win32(_term, virtualKey, scan, extended ? 1 : 0, mods,
                action, u, (nuint)utf8.Length, unshifted, hasUnicode ? 1 : 0, unicodeChar, 0, &usedWin32Key, output, 128);
        }
        if (written < 0)
            return;
        if (args.Key == VirtualKey.Enter && !shift && !alt && !control)
            RefreshCommands()?.NotifyEnter();
        args.Handled = true;
        _suppressedKey.Suppress(virtualKey, typed);
        if (written > 0)
        {
            var isEscape = args.Key == VirtualKey.Escape && !shift && !control && !alt;
            if (SendUserInput(new ReadOnlySpan<byte>(output, written).ToArray(), isEscape: isEscape) && usedWin32Key != 0)
                _win32Input.RecordPress(new Win32PressedKey(virtualKey, scan, extended, hasUnicode, unicodeChar, utf8Text, unshifted));
        }
    }

    private void OnKeyUp(object sender, KeyRoutedEventArgs args)
    {
        if (_disposed)
            return;
        var virtualKey = (ushort)args.Key;
        // Flush before clearing suppression so a WM_CHAR posted on KeyDown is still filtered
        // if KeyUp arrives before the queued FlushTextInput runs.
        FlushTextInput();
        _suppressedKey.KeyUp(virtualKey);
        if (!_inputEnabled || _term == IntPtr.Zero || !_connection.IsLive || !FromTerminal(args))
            return;
        var scan = (ushort)Math.Min(args.KeyStatus.ScanCode, ushort.MaxValue);
        if (!_win32Input.TryRelease(virtualKey, scan, args.KeyStatus.IsExtendedKey, out var pressed))
            return;
        SendWin32KeyRelease(pressed, scan != 0 ? scan : pressed.ScanCode, args.KeyStatus.IsExtendedKey,
            CurrentKeyMods(Down(0x10), Down(0x11), Down(0x12)));
    }

    private void ReleaseHeldWin32Keys()
    {
        var held = _win32Input.DrainAll();
        if (held.Length == 0 || _disposed || _readOnly || _term == IntPtr.Zero || !_connection.IsLive)
            return;
        var lockMods = Win32KeyInput.BuildMods(false, false, false, false, false, false, false, false,
            capsLock: Toggled(0x14), numLock: Toggled(0x90));
        foreach (var pressed in held)
            SendWin32KeyRelease(pressed, pressed.ScanCode, pressed.Extended, lockMods);
    }

    private void SendWin32KeyRelease(Win32PressedKey pressed, ushort scanCode, bool extended, int mods)
    {
        if (_readOnly)
            return;
        var utf8 = pressed.Utf8.Length > 0 ? Encoding.UTF8.GetBytes(pressed.Utf8) : [];
        var output = stackalloc byte[128];
        int written;
        fixed (byte* u = utf8)
        {
            // Force win32-input-mode while mode 9001 is still set so a release always pairs with
            // its press even if Kitty flags or modifyOtherKeys state 2 turned on meanwhile.
            written = GhosttyNative.rvt_encode_key_win32(_term, pressed.VirtualKey, scanCode, extended ? 1 : 0, mods,
                GhosttyNative.KeyRelease, u, (nuint)utf8.Length, pressed.UnshiftedCodepoint,
                pressed.HasUnicodeChar ? 1 : 0, pressed.UnicodeChar, 1, null, output, 128);
        }
        if (written > 0)
            InputReceived?.Invoke(new ReadOnlySpan<byte>(output, written).ToArray());
    }

    /// <summary>Sends input and scrolls to the bottom, returning whether bytes were forwarded.
    /// <paramref name="typed"/> is false for bytes the app sends on the user's behalf, which
    /// skip <see cref="TerminalSurface.TypedInputFilter"/>.</summary>
    private bool SendUserInput(byte[] bytes, bool typed = true, bool isEscape = false)
    {
        if (_readOnly || bytes.Length == 0)
            return false;
        if (typed && TypedInputFilter?.Invoke(bytes, isEscape) == true)
            return false;
        InputReceived?.Invoke(bytes);
        UserInputSent?.Invoke();
        if (_lastInfo.ScrollOffset + _lastInfo.ScrollLength < _lastInfo.ScrollTotal)
        {
            GhosttyNative.rvt_scroll(_term, GhosttyNative.ScrollBottom, 0);
            RequestFrame();
        }
        return true;
    }

    private bool TryHandleShortcut(ushort virtualKey)
    {
        if (MatchShortcut(virtualKey, Down(0x11), Down(0x10), Down(0x12)) is not var (shortcut, chord))
            return false;
        if (shortcut.WhenSplit && !_isSplit)
            return false;
        if (shortcut.Forward)
            ShortcutRequested?.Invoke(shortcut.Id, chord);
        else if (!RunTerminalShortcut(shortcut.Id))
            return false;
        return true;
    }

    public override bool InvokeShortcut(string id) => RunTerminalShortcut(id);

    private bool RunTerminalShortcut(string id)
    {
        switch (id)
        {
            case "terminal.find":
                OpenFind();
                return true;
            case "terminal.commandsPanel":
                ToggleCommandsPanel();
                return true;
            case "terminal.bookmark":
                RefreshCommands()?.ToggleBookmark();
                return true;
            case "terminal.previousCommand" or "terminal.nextCommand":
                if (RefreshCommands()?.JumpTarget(id == "terminal.nextCommand" ? 1 : -1) is { } line)
                    ScrollLineToCenter(line);
                return true;
            case "terminal.copy":
                return CopySelection();
            case "terminal.selectAll":
                if (_term != IntPtr.Zero && GhosttyNative.rvt_select_all(_term) == 0)
                {
                    if (_copyOnSelect)
                        CopySelection();
                    RequestFrame();
                }
                return true;
            case "terminal.clearScrollback":
                // ED 3 drops the scrollback and keeps the screen, like xterm's clear() keeping
                // the prompt; marks on dropped lines go with them.
                WriteToTerminal("\u001b[3J"u8);
                return true;
            case "terminal.scrollPageUp" or "terminal.scrollPageDown":
                if (_term != IntPtr.Zero)
                {
                    var page = Math.Max(1, Rows - 1);
                    GhosttyNative.rvt_scroll(_term, GhosttyNative.ScrollDelta, id == "terminal.scrollPageUp" ? -page : page);
                    RequestFrame();
                }
                return true;
            case "terminal.scrollToTop" or "terminal.scrollToBottom":
                if (_term != IntPtr.Zero)
                {
                    GhosttyNative.rvt_scroll(_term, id == "terminal.scrollToTop" ? GhosttyNative.ScrollTop : GhosttyNative.ScrollBottom, 0);
                    RequestFrame();
                }
                return true;
            case "terminal.paste":
                _ = PasteFromClipboardAsync();
                return true;
            case "terminal.zoomIn":
                SetZoom(_zoomDelta + 1);
                return true;
            case "terminal.zoomOut":
                SetZoom(_zoomDelta - 1);
                return true;
            case "terminal.zoomReset":
                SetZoom(0);
                return true;
            default:
                return false;
        }
    }

    // ---- find -----------------------------------------------------------------------------

    private void ConfigureFindBar()
    {
        _findInput.Width = 200;
        _findInput.PlaceholderText = "Find";
        _findInput.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetName(_findInput, "Find in terminal");
        _findCount.VerticalAlignment = VerticalAlignment.Center;
        _findCount.Margin = new Thickness(8, 0, 4, 0);
        _findCount.MinWidth = 64;
        _findCount.Opacity = 0.8;
        Button Glyph(string glyph, string name, RoutedEventHandler click)
        {
            var button = new Button
            {
                Content = new FontIcon { Glyph = glyph, FontSize = 12 },
                Padding = new Thickness(6),
                Margin = new Thickness(2, 0, 0, 0),
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                BorderThickness = new Thickness(0),
            };
            AutomationProperties.SetName(button, name);
            ToolTipService.SetToolTip(button, name);
            button.Click += click;
            return button;
        }
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(_findInput);
        row.Children.Add(_findCount);
        row.Children.Add(Glyph("\uE70E", "Older match, above (Enter)", (_, _) => StepFind(1)));
        row.Children.Add(Glyph("\uE70D", "Newer match, below (Shift+Enter)", (_, _) => StepFind(-1)));
        row.Children.Add(Glyph("\uE711", "Close (Esc)", (_, _) => CloseFind()));
        _findBar.Child = row;
        _findBar.Padding = new Thickness(6, 4, 6, 4);
        _findBar.CornerRadius = new CornerRadius(0, 0, 6, 6);
        _findBar.BorderThickness = new Thickness(1, 0, 1, 1);
        _findBar.HorizontalAlignment = HorizontalAlignment.Right;
        _findBar.VerticalAlignment = VerticalAlignment.Top;
        _findBar.Margin = new Thickness(0, 0, 8, 0);
        _findBar.Visibility = Visibility.Collapsed;
        _findBar.Background = (Brush)Application.Current.Resources["SolidBackgroundFillColorSecondaryBrush"];
        _findBar.BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"];
        Children.Add(_findBar);
        _findBar.SizeChanged += (_, _) => UpdateCommandsPanelPresentation();

        _findInput.TextChanged += (_, _) => RunFind();
        _findInput.KeyDown += (_, args) =>
        {
            if (args.Key == VirtualKey.Enter)
            {
                StepFind(Down(0x10) ? -1 : 1);
                args.Handled = true;
            }
            else if (args.Key == VirtualKey.Escape)
            {
                CloseFind();
                args.Handled = true;
            }
        };
    }

    private void OpenFind()
    {
        if (!_findOpen)
        {
            _findOpen = true;
            _findBar.Visibility = Visibility.Visible;
            UpdateCommandsPanelPresentation();
            // Seed with the selected text, like most find bars.
            var selected = SelectionText();
            if (!string.IsNullOrEmpty(selected) && !selected.Contains('\n'))
                _findInput.Text = selected;
            RunFind();
        }
        _findInput.Focus(FocusState.Programmatic);
        _findInput.SelectAll();
    }

    private void CloseFind()
    {
        if (!_findOpen)
            return;
        _findOpen = false;
        _findBar.Visibility = Visibility.Collapsed;
        UpdateCommandsPanelPresentation();
        if (_term != IntPtr.Zero)
            GhosttyNative.rvt_search_set(_term, null, 0);
        RequestFrame();
        QueueAnnotations();
        FocusTerminal();
    }

    private void RunFind()
    {
        if (_term == IntPtr.Zero)
            return;
        var needle = Encoding.UTF8.GetBytes(_findInput.Text);
        fixed (byte* p = needle)
            GhosttyNative.rvt_search_set(_term, p, (nuint)needle.Length);
        if (needle.Length > 0)
            GhosttyNative.rvt_search_step(_term, 1); // select the newest match
        UpdateFindCount();
        RequestFrame();
        QueueAnnotations();
    }

    private void StepFind(int direction)
    {
        if (_term == IntPtr.Zero || _findInput.Text.Length == 0)
            return;
        GhosttyNative.rvt_search_step(_term, direction);
        UpdateFindCount();
        RequestFrame();
        QueueAnnotations();
    }

    private void UpdateFindCount()
    {
        if (_term == IntPtr.Zero)
            return;
        GhosttyNative.rvt_search_status(_term, out var total, out var current);
        _findCount.Text = _findInput.Text.Length == 0 ? ""
            : total == 0 ? "No results"
            : current == 0 ? $"{total} found"
            : $"{current} of {total}";
    }

    private string? SelectionText()
    {
        if (_term == IntPtr.Zero)
            return null;
        var buffer = GhosttyNative.rvt_selection_text(_term, out var length);
        if (buffer == null)
            return null;
        try
        {
            return Encoding.UTF8.GetString(buffer, checked((int)length));
        }
        finally
        {
            GhosttyNative.rvt_free_buffer(buffer, length);
        }
    }

    // ---- mouse, selection, clipboard ------------------------------------------------------

    private (float X, float Y) PixelPosition(PointerRoutedEventArgs args)
    {
        var point = args.GetCurrentPoint(this).Position;
        return ((float)(point.X * _fontScale), (float)(point.Y * _fontScale));
    }

    /// <summary>Pointer position in the grid's pixel space, as the mouse encoder expects.</summary>
    private (float X, float Y) GridPosition(PointerRoutedEventArgs args)
    {
        var (x, y) = PixelPosition(args);
        return (Math.Max(0, x - _renderer.OriginX), y);
    }

    private (int X, int Y) CellAt(float x, float y) =>
        (Math.Clamp((int)((x - _renderer.OriginX) / _renderer.CellWidth), 0, Columns - 1), Math.Clamp((int)(y / _renderer.CellHeight), 0, Rows - 1));

    private static int Mods(PointerRoutedEventArgs args)
    {
        var m = args.KeyModifiers;
        return (m.HasFlag(VirtualKeyModifiers.Shift) ? GhosttyNative.ModShift : 0)
            | (m.HasFlag(VirtualKeyModifiers.Control) ? GhosttyNative.ModCtrl : 0)
            | (m.HasFlag(VirtualKeyModifiers.Menu) ? GhosttyNative.ModAlt : 0);
    }

    /// <summary>Whether this pointer event goes to the program rather than the terminal. Only
    /// when the program tracks the mouse, and then by <see cref="_mouseCapture"/>: Shift
    /// swaps the two sides, so whichever one the mode leaves out is still a Shift away.</summary>
    private bool ReportsMouse(PointerRoutedEventArgs args, bool wheel = false)
    {
        if (_term == IntPtr.Zero || !_connection.IsLive || _mouseCapture == TerminalMouseCapture.Never
            || GhosttyNative.rvt_mouse_tracking(_term) == 0)
            return false;
        var program = _mouseCapture == TerminalMouseCapture.Always || wheel;
        return program != args.KeyModifiers.HasFlag(VirtualKeyModifiers.Shift);
    }

    /// <summary>True when only Shift selects, because the program gets plain clicks.</summary>
    private bool ShiftSelects =>
        _connection.IsLive && _mouseCapture == TerminalMouseCapture.Always && GhosttyNative.rvt_mouse_tracking(_term) != 0;

    private void SendMouse(int action, int button, PointerRoutedEventArgs args)
    {
        _lastMouseReport = GridPosition(args);
        SendMouse(action, button, Mods(args), _lastMouseReport);
    }

    private void SendMouse(int action, int button, int mods, (float X, float Y) position)
    {
        if (!_connection.IsLive)
            return;
        var output = stackalloc byte[64];
        var n = GhosttyNative.rvt_encode_mouse(_term, action, button, mods, position.X, position.Y, _buttonsDown != 0 ? 1 : 0, output, 64);
        if (n > 0)
            InputReceived?.Invoke(new ReadOnlySpan<byte>(output, n).ToArray());
    }

    /// <summary>
    /// Ends a pointer gesture that will get no release of its own. Buttons the program saw go
    /// down are released to it (where the pointer was last reported, without modifiers: the
    /// encoder drops reports the program's mouse mode does not want), or every later move would
    /// still be sent as a drag and selection and link hover would stop working. A selection ends
    /// where it stands, without opening a link.
    /// </summary>
    private void CancelPointerGesture()
    {
        if (_buttonsDown != 0)
        {
            var held = _buttonsDown;
            for (var button = 1; button <= 3; button++)
            {
                if ((held & (1u << button)) == 0)
                    continue;
                _buttonsDown &= ~(1u << button);
                if (!_disposed && _term != IntPtr.Zero)
                    SendMouse(GhosttyNative.MouseRelease, button, 0, _lastMouseReport);
            }
            _buttonsDown = 0;
        }
        EndSelectionGesture(null);
        SetAutoscroll(0);
    }

    private static int ButtonOf(PointerPointProperties p) =>
        p.PointerUpdateKind switch
        {
            PointerUpdateKind.LeftButtonPressed or PointerUpdateKind.LeftButtonReleased => 1,
            PointerUpdateKind.RightButtonPressed or PointerUpdateKind.RightButtonReleased => 2,
            PointerUpdateKind.MiddleButtonPressed or PointerUpdateKind.MiddleButtonReleased => 3,
            _ => 0,
        };

    private void OnPointerPressed(object sender, PointerRoutedEventArgs args)
    {
        if (_disposed || _term == IntPtr.Zero || !FromTerminal(args))
            return;
        _textInput.Focus(FocusState.Pointer);
        var props = args.GetCurrentPoint(this).Properties;
        var button = ButtonOf(props);
        CapturePointer(args.Pointer);
        args.Handled = true;
        // One gesture at a time: another button joins the one in progress, whichever it is.
        if (button != 0 && (_buttonsDown != 0 || (!_selecting && ReportsMouse(args))))
        {
            _buttonsDown |= 1u << button;
            SendMouse(GhosttyNative.MousePress, button, args);
            return;
        }
        if (button == 1 && !_selecting)
        {
            _selecting = true;
            _pressClicks = Gesture(GestureKind.Press, PixelPosition(args)).Clicks;
        }
        else if (button == 2 && _rightClickPaste)
        {
            if (!CopySelection(clear: true))
                _ = PasteFromClipboardAsync();
        }
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs args)
    {
        if (_disposed || _term == IntPtr.Zero)
            return;
        if (_buttonsDown != 0 || (ReportsMouse(args) && !_selecting))
        {
            UpdateHoverLink(null);
            SendMouse(GhosttyNative.MouseMotion, GhosttyNative.MouseMotionButton(_buttonsDown), args);
            return;
        }
        if (!_selecting)
        {
            var position = PixelPosition(args);
            UpdateHoverLink(CellAt(position.X, position.Y));
            return;
        }
        Gesture(GestureKind.Drag, PixelPosition(args));
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs args)
    {
        if (_disposed || _term == IntPtr.Zero)
            return;
        var button = ButtonOf(args.GetCurrentPoint(this).Properties);
        if (button != 0 && (_buttonsDown & (1u << button)) != 0)
        {
            _buttonsDown &= ~(1u << button);
            SendMouse(GhosttyNative.MouseRelease, button, args);
        }
        else if (_selecting && button == 1)
        {
            EndSelectionGesture(PixelPosition(args));
        }
        // Last: releasing capture raises PointerCaptureLost at once, which would end the
        // gesture without a position (and so without opening a link). Not while the program
        // still holds other buttons: losing capture would cancel those.
        if (_buttonsDown == 0)
            ReleasePointerCapture(args.Pointer);
    }

    private enum GestureKind { Press = 0, Release = 1, Drag = 2, AutoscrollTick = 3 }

    /// <summary>Feeds libghostty-vt's selection gesture: it counts clicks (word on double,
    /// line on triple), extends by the same unit while dragging, and asks for autoscroll
    /// when the pointer leaves the grid.</summary>
    private (int Clicks, bool Dragged) Gesture(GestureKind kind, (float X, float Y) position, (int X, int Y)? cell = null)
    {
        _lastPointer = position;
        var (x, y) = cell ?? CellAt(position.X, position.Y);
        var nanoseconds = (ulong)(System.Diagnostics.Stopwatch.GetTimestamp() * (1_000_000_000.0 / System.Diagnostics.Stopwatch.Frequency));
        // Alt+drag selects a rectangle (columns of show output); Shift+click extends, except
        // while the program gets plain clicks: there Shift is what selects at all, so every
        // new selection would otherwise merge into the last one.
        var extend = kind == GestureKind.Press && Down(0x10) && !ShiftSelects;
        var flags = (Down(0x12) ? 1 : 0) | (extend ? 2 : 0);
        GhosttyNative.rvt_gesture(_term, (int)kind, position.X, position.Y, (ushort)x, (ushort)y, nanoseconds,
            (uint)_renderer.OriginX, flags, out var autoscroll, out var clicks, out var dragged);
        SetAutoscroll(kind is GestureKind.Drag or GestureKind.AutoscrollTick ? autoscroll : 0);
        RequestFrame();
        return (clicks, dragged != 0);
    }

    private void EndSelectionGesture((float X, float Y)? position)
    {
        if (!_selecting || _term == IntPtr.Zero)
            return;
        _selecting = false;
        SetAutoscroll(0);
        var (clicks, dragged) = Gesture(GestureKind.Release, position ?? _lastPointer);
        if (position is not null && Math.Max(clicks, _pressClicks) == 1 && !dragged && _hoverUri is { } uri)
        {
            TerminalLinkPolicy.Open(uri, TerminalSurface.TraceHook);
            return;
        }
        // A plain click selects nothing; a drag or a word/line click copies when asked to.
        if (_copyOnSelect && (dragged || clicks >= 2))
            CopySelection();
    }

    private void SetAutoscroll(int direction)
    {
        _autoscroll = direction;
        if (direction == 0)
        {
            _autoscrollTimer?.Stop();
            return;
        }
        if (_autoscrollTimer is null)
        {
            _autoscrollTimer = DispatcherQueue.CreateTimer();
            _autoscrollTimer.Interval = TimeSpan.FromMilliseconds(50);
            _autoscrollTimer.OnTick(() =>
            {
                if (!_selecting || _autoscroll == 0 || _term == IntPtr.Zero)
                {
                    _autoscrollTimer.Stop();
                    return;
                }
                GhosttyNative.rvt_scroll(_term, GhosttyNative.ScrollDelta, _autoscroll == 1 ? -1 : 1);
                var edge = (CellAt(_lastPointer.X, 0).X, _autoscroll == 1 ? 0 : Rows - 1);
                Gesture(GestureKind.AutoscrollTick, _lastPointer, edge);
            });
        }
        if (!_autoscrollTimer.IsRunning)
            _autoscrollTimer.Start();
    }

    private void OnPointerWheelChanged(object sender, PointerRoutedEventArgs args)
    {
        if (_disposed || _term == IntPtr.Zero)
            return;
        args.Handled = true;
        var delta = args.GetCurrentPoint(this).Properties.MouseWheelDelta;
        if (delta == 0)
            return;
        // Precision touchpads send small deltas: accumulate them into notches (120) and lines
        // (3 per notch) instead of rounding every event up to a whole notch.
        if (Math.Sign(delta) != Math.Sign(_wheelAccumulated))
            _wheelAccumulated = 0;
        _wheelAccumulated += delta;
        if (Down(0x11))
        {
            // Ctrl+wheel zooms, as in terminal.html, even in programs that track the mouse.
            var steps = (int)(_wheelAccumulated / 120);
            if (steps == 0)
                return;
            _wheelAccumulated -= steps * 120;
            SetZoom(_zoomDelta + steps);
            return;
        }
        if (ReportsMouse(args, wheel: true))
        {
            var notches = (int)(_wheelAccumulated / 120);
            _wheelAccumulated -= notches * 120;
            for (var i = 0; i < Math.Abs(notches); i++)
                SendMouse(GhosttyNative.MousePress, notches > 0 ? 4 : 5, args);
            return;
        }
        var lines = (int)(_wheelAccumulated * 3 / 120);
        if (lines == 0)
            return;
        _wheelAccumulated -= lines * 120 / 3.0;
        if (_lastInfo.Alternate != 0)
        {
            // No scrollback on the alternate screen: less, man and similar scroll by arrow keys,
            // as xterm.js sends them (the encoder honors application cursor mode).
            SendArrows((ushort)(lines > 0 ? 0x26 : 0x28), Math.Abs(lines));
            return;
        }
        if (Down(0x12))
            lines *= 5; // Alt scrolls fast, as the ruler's wheel handling did
        GhosttyNative.rvt_scroll(_term, GhosttyNative.ScrollDelta, -lines);
        RequestFrame();
    }

    private void SendArrows(ushort virtualKey, int count)
    {
        if (_readOnly || !_connection.IsLive || !_inputEnabled)
            return;
        var output = stackalloc byte[16];
        var written = GhosttyNative.rvt_encode_key(_term, virtualKey, 0, GhosttyNative.KeyPress, null, 0, 0, output, 16);
        if (written <= 0)
            return;
        var one = new ReadOnlySpan<byte>(output, written);
        var bytes = new byte[written * Math.Min(count, 50)];
        for (var i = 0; i < bytes.Length; i += written)
            one.CopyTo(bytes.AsSpan(i));
        InputReceived?.Invoke(bytes);
    }

    private bool CopySelection(bool clear = false)
    {
        if (_term == IntPtr.Zero)
            return false;
        var buffer = GhosttyNative.rvt_selection_text(_term, out var length);
        if (buffer == null)
            return false;
        try
        {
            var text = Encoding.UTF8.GetString(buffer, checked((int)length));
            if (text.Length == 0)
                return false;
            CopyText(text);
        }
        finally
        {
            GhosttyNative.rvt_free_buffer(buffer, length);
        }
        if (clear)
        {
            GhosttyNative.rvt_select_clear(_term);
            RequestFrame();
        }
        return true;
    }

    private static void CopyText(string text) => TextClipboard.TryCopy(text);

    private Task PasteFromClipboardAsync() => TerminalClipboard.PasteIntoAsync(text =>
    {
        if (_disposed || _readOnly || !_connection.IsLive || !_inputEnabled || string.IsNullOrEmpty(text))
            return;
        if (PasteInterceptor?.Invoke(text) == true)
            return;
        PasteText(text);
    });

    public override bool BracketedPaste =>
        !_disposed && _term != IntPtr.Zero && GhosttyNative.rvt_bracketed_paste(_term) == 1;

    public override void SendInput(byte[] data, bool pressesEnter = false)
    {
        if (_disposed || !_connection.IsLive || !_inputEnabled || _term == IntPtr.Zero)
            return;
        // As for a typed Enter: checked before the input round-trips.
        if (pressesEnter)
            RefreshCommands()?.NotifyEnter();
        SendUserInput(data, typed: false);
    }

    /// <summary>Bracketed when the program enabled mode 2004; the encoded bytes come back
    /// through the PTY event and leave as <see cref="InputReceived"/>.</summary>
    public override void PasteText(string text)
    {
        if (_disposed || _readOnly || !_connection.IsLive || !_inputEnabled || _term == IntPtr.Zero || string.IsNullOrEmpty(text))
            return;
        text = TerminalPaste.Normalize(text);
        if (text.Contains('\n'))
            RefreshCommands()?.NotifyEnter();
        var bytes = Encoding.UTF8.GetBytes(text);
        fixed (byte* p = bytes)
            GhosttyNative.rvt_paste(_term, p, (nuint)bytes.Length);
        UserInputSent?.Invoke();
        GhosttyNative.rvt_scroll(_term, GhosttyNative.ScrollBottom, 0);
        RequestFrame();
    }

    // ---- commands panel and history ------------------------------------------------------

    public override void ToggleCommandsPanel() => SetCommandsPanelOpen(!_commandsPanelOpen);

    public override void SetMouseCapture(TerminalMouseCapture mode) => _mouseCapture = mode;

    public override void SetHistoryCapture(bool enabled)
    {
        _historyCapture = enabled && !_readOnly;
        _commands?.SetHistoryCapture(_historyCapture);
    }

    public override void FlushHistory() => RefreshCommands()?.FlushHistory();

    public override void ScrollToCommand(long id)
    {
        if (RefreshCommands()?.LineForExecution(id) is { } line)
            ScrollLineToCenter(line);
    }

    public override void SetPromptPlatform(string? platform)
    {
        _promptPlatform = platform;
        RefreshCommands()?.SetPromptPlatform(platform);
    }

    public override void SetAgentRunning(bool running)
    {
        if (running == _agentRunning)
            return;
        _agentRunning = running;
        // Often called from inside the tracker's own events (the command that starts or ends
        // the agent), so only the flag changes: no buffer refresh under the running handler.
        _commands?.SetAgentRunning(running);
        QueueAnnotations(); // the ruler hides while an agent runs
    }

    public override void ApplyHighlights(IReadOnlyList<TerminalHighlight> rules)
    {
        lock (_renderGate)
            _highlighter.SetRules(rules);
        _annotations?.ResetOverview();
        QueueAnnotations();
        ForceFull(); // re-read every row so old highlights go and new ones appear
        RequestFrame();
    }

    public override Task<(string Context, string? Platform)?> RequestPromptContextAsync() =>
        Task.FromResult(RefreshCommands()?.ReportPromptContext(force: true));

    // ---- command marks ------------------------------------------------------------------

    private void CreateCommandTracker()
    {
        // Wait for any in-flight pass to finish and detach its markers so an orphaned worker
        // can never outlive this surface's Dispose() and call rvt_marker_free on a freed _term.
        _annotations?.Dispose(wait: true);
        _commandScheduleTimer?.Stop();
        _commandScheduleAction = null;
        _commandScheduleBuffer = null;
        _commandBuffer?.Detach();
        var commandBuffer = new TerminalCommandBuffer(() => _disposed ? IntPtr.Zero : _term);
        _commandBuffer = commandBuffer;
        _commands = new CommandTracker(_commandBuffer)
        {
            Schedule = (delay, action) =>
            {
                if (_disposed)
                    return;
                _commandScheduleAction = action;
                _commandScheduleBuffer = commandBuffer;
                if (_commandScheduleTimer is null)
                {
                    _commandScheduleTimer = DispatcherQueue.CreateTimer();
                    _commandScheduleTimer.IsRepeating = false;
                    _commandScheduleTimer.OnTick(() =>
                    {
                        var pending = _commandScheduleAction;
                        var expectedBuffer = _commandScheduleBuffer;
                        _commandScheduleAction = null;
                        _commandScheduleBuffer = null;
                        if (_disposed || _commands is null || _commandBuffer != expectedBuffer || pending is null)
                            return;
                        _commandBuffer?.Refresh();
                        pending();
                    });
                }
                _commandScheduleTimer.Stop();
                _commandScheduleTimer.Interval = delay;
                _commandScheduleTimer.Start();
            },
        };
        _commands.RunningCommand += (text, exact) => CommandChanged?.Invoke(Cap(text), exact);
        _commands.CommandExecution += execution => CommandExecutionChanged?.Invoke(execution);
        _commands.CommandRecorded += record => CommandRecorded?.Invoke(record);
        _commands.PromptContext += (context, platform) => PromptContextChanged?.Invoke(context, platform);
        _commands.CommandMarked += command => CommandObserved?.Invoke(Cap(command));
        _commands.Changed += QueueAnnotations;
        // Its own buffer: the worker's reads and markers never meet the UI thread's.
        var workerBuffer = new TerminalCommandBuffer(() => _disposed ? IntPtr.Zero : _term);
        _annotations = new AnnotationWorker(workerBuffer, _highlighter, PostRulerRefresh,
            refresh: workerBuffer.Refresh, detach: workerBuffer.Detach,
            trace: message => TerminalSurface.TraceHook?.Invoke(message));
        _commands.SetHistoryCapture(_historyCapture);
        if (_promptPlatform is not null)
            _commands.SetPromptPlatform(_promptPlatform);
        _commands.SetAgentRunning(_agentRunning);
        if (_connection.IsLive && !_readOnly)
            _commands.SetExecutionReporting(true);
    }

    /// <summary>The tracker with a fresh buffer snapshot, or null before the terminal exists.</summary>
    private CommandTracker? RefreshCommands()
    {
        if (_commands is null || _disposed)
            return null;
        _commandBuffer!.Refresh();
        return _commands;
    }

    private void OnSemanticEvent(byte[] data)
    {
        if (data.Length < sizeof(GhosttySemanticEvent))
            return;
        GhosttySemanticEvent e;
        fixed (byte* p = data)
            e = *(GhosttySemanticEvent*)p;
        if (RefreshCommands() is not { } commands)
        {
            // No tracker (a replay is rebuilding it): the marker made for this event is ours.
            if (e.Marker != 0 && _term != IntPtr.Zero)
                GhosttyNative.rvt_marker_free(_term, e.Marker);
            return;
        }
        var commandLength = (int)Math.Min(e.CommandLength, (uint)(data.Length - sizeof(GhosttySemanticEvent)));
        var command = commandLength > 0 ? Encoding.UTF8.GetString(data, sizeof(GhosttySemanticEvent), commandLength) : "";
        commands.OnSemanticPrompt(e.Kind, e.PromptKind, e.HasExit != 0 ? e.ExitCode : null,
            _commandBuffer!.Adopt(e.Marker), e.CursorX, command);
    }

    /// <summary>Notifies command tracking for output arriving on a paused or collapsed
    /// terminal without waking the render thread; coalesces across chunks until the next
    /// annotation pass runs.</summary>
    private void QueuePausedAnnotation()
    {
        if (_disposed || Interlocked.Exchange(ref _pausedAnnotationQueued, 1) != 0)
            return;
        if (!DispatcherQueue.TryPost(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, QueueAnnotations))
            Volatile.Write(ref _pausedAnnotationQueued, 0);
    }

    /// <summary>Coalesces ruler/panel refreshes and the tracker's after-output work to one
    /// pass per dispatcher turn, and at most one per 100 ms: streaming output asks every frame.</summary>
    private void QueueAnnotations()
    {
        if (_annotationsPending || _disposed)
            return;
        _annotationsPending = true;
        var wait = _lastAnnotationsMs + AnnotationIntervalMs - Environment.TickCount64;
        if (wait > 0)
        {
            if (_annotationTimer is null)
            {
                _annotationTimer = DispatcherQueue.CreateTimer();
                _annotationTimer.IsRepeating = false;
                _annotationTimer.OnTick(EnqueueAnnotations);
            }
            _annotationTimer.Interval = TimeSpan.FromMilliseconds(wait);
            _annotationTimer.Start();
            return;
        }
        EnqueueAnnotations();
    }

    /// <summary>The dispatcher refuses work while it shuts down: then nothing is pending, or
    /// QueueAnnotations would wait forever for a pass that never runs.</summary>
    private void EnqueueAnnotations()
    {
        if (!DispatcherQueue.TryPost(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, RunAnnotations))
        {
            _annotationsPending = false;
            Volatile.Write(ref _pausedAnnotationQueued, 0);
        }
    }

    private void RunAnnotations()
    {
        if (!FrameStats.Enabled)
        {
            RunAnnotationsCore();
            return;
        }
        var start = FrameStats.Now();
        RunAnnotationsCore();
        Interlocked.Add(ref _statsAnnotationTicks, FrameStats.Now() - start);
    }

    private void RunAnnotationsCore()
    {
        _annotationsPending = false;
        Volatile.Write(ref _pausedAnnotationQueued, 0);
        _lastAnnotationsMs = Environment.TickCount64;
        if (_disposed || RefreshCommands() is not { } commands)
            return;
        commands.NoteOutput(_lastObservedMs);
        commands.OnOutputParsed();
        if (_renderingPaused || !_visible)
        {
            // Keep command tracking live in the background, but defer ruler repaints and
            // scrollback highlight scans until the terminal is back on screen.
            _visualAnnotationsStale = true;
            return;
        }
        _annotations?.Request(!_replaying && _lastObservedMs > 0 ? _lastObservedMs : 0);
        var marks = commands.Commands();
        // A full-screen program's screen has no scrollback to map, and an agent's transcript
        // has no shell commands in it: its marks would only be noise beside the scroll bar.
        _ruler.Visibility = _commandBuffer!.IsAlternate || _agentRunning ? Visibility.Collapsed : Visibility.Visible;
        _rulerMarks = marks;
        _rulerBookmarks = commands.BookmarkLines();
        UpdateRuler();
        UpdateCommandsPanelPresentation();
        if (_commandsPanel.IsOpen)
            _commandsPanel.SetCommands(marks);
    }

    /// <summary>Repaints the ruler from the last annotation pass and the worker's latest ticks.</summary>
    private void UpdateRuler()
    {
        if (_disposed || _commandBuffer is null)
            return;
        _ruler.Update(_rulerMarks, _rulerBookmarks, _commandBuffer.Length,
            _annotations?.Ticks ?? [], SearchLines(out var currentSearchLine), currentSearchLine);
    }

    /// <summary>Called on the annotation worker when the highlight lane changed.</summary>
    private void PostRulerRefresh()
    {
        if (_disposed || Interlocked.Exchange(ref _rulerRefreshPosted, 1) == 1)
            return;
        if (!DispatcherQueue.TryPost(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                Volatile.Write(ref _rulerRefreshPosted, 0);
                UpdateRuler();
            }))
            Volatile.Write(ref _rulerRefreshPosted, 0);
    }

    private int[] SearchLines(out int current)
    {
        current = -1;
        if (!_findOpen || _term == IntPtr.Zero)
            return [];
        int count;
        fixed (int* lines = _searchLineBuffer)
            count = GhosttyNative.rvt_search_lines(_term, lines, _searchLineBuffer.Length, out current);
        return _searchLineBuffer[..count];
    }

    /// <summary>Titles and commands reach tab labels and the agent tracker: bounded, as
    /// terminal.html bounded them (512 characters).</summary>
    private static string Cap(string text) => text.Length > 512 ? text[..512] : text;

    private void SetCommandsPanelOpen(bool open)
    {
        if (open == _commandsPanelOpen)
            return;
        _commandsPanelOpen = open;
        UpdateCommandsPanelPresentation();
        if (open && RefreshCommands() is { } commands)
            _commandsPanel.SetCommands(commands.Commands());
        if (!open)
            FocusTerminal();
        CommandsPanelOpenChanged?.Invoke(open);
    }

    /// <summary>The panel stays open across full-screen programs but hides while one runs (its
    /// marks describe the normal screen), and sits below the find bar while that is open.</summary>
    private void UpdateCommandsPanelPresentation()
    {
        var visible = _commandsPanelOpen && !(_commandBuffer?.IsAlternate ?? false);
        var visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (_commandsPanel.Visibility != visibility)
            _commandsPanel.Visibility = visibility;
        var top = _findOpen ? Math.Max(_findBar.ActualHeight, 36) + 8 : 8;
        if (_commandsPanel.Margin.Top != top)
            _commandsPanel.Margin = new Thickness(0, top, 22, 0);
    }

    /// <summary>Brief "Copied" / "No output" confirmation for the copy-output actions.</summary>
    private void ShowToast(string text)
    {
        if (_toast.Child is not TextBlock label)
        {
            label = new TextBlock { FontSize = 12 };
            _toast.Child = label;
            _toast.Padding = new Thickness(10, 4, 10, 4);
            _toast.CornerRadius = new CornerRadius(4);
            _toast.HorizontalAlignment = HorizontalAlignment.Center;
            _toast.VerticalAlignment = VerticalAlignment.Top;
            _toast.Margin = new Thickness(0, 8, 0, 0);
            _toast.IsHitTestVisible = false;
            _toast.Background = (Brush)Application.Current.Resources["SolidBackgroundFillColorSecondaryBrush"];
            _toast.BorderBrush = (Brush)Application.Current.Resources["CardStrokeColorDefaultBrush"];
            _toast.BorderThickness = new Thickness(1);
            Children.Add(_toast);
            _toastTimer = DispatcherQueue.CreateTimer();
            _toastTimer.Interval = TimeSpan.FromMilliseconds(1200);
            _toastTimer.IsRepeating = false;
            _toastTimer.OnTick(() => _toast.Visibility = Visibility.Collapsed);
        }
        label.Text = text;
        _toast.Visibility = Visibility.Visible;
        _toastTimer!.Stop();
        _toastTimer.Start();
    }

    private void JumpToMark(long id)
    {
        if (RefreshCommands()?.LineForMark(id) is { } line)
            ScrollLineToCenter(line);
        FocusTerminal();
    }

    private void CopyMarkOutput(long id)
    {
        if (RefreshCommands() is not { } commands || commands.LineForMark(id) is not { } line)
            return;
        var text = commands.CommandOutput(line);
        if (text.Length > 0)
            CopyText(text);
        ShowToast(text.Length > 0 ? "Copied" : "No output");
    }

    /// <summary>Scrolls a line to the middle of the viewport and flashes it.</summary>
    private void ScrollLineToCenter(int line)
    {
        if (_term == IntPtr.Zero || _commandBuffer is null)
            return;
        var top = Math.Max(0, line - Rows / 2);
        GhosttyNative.rvt_scroll(_term, GhosttyNative.ScrollRow, top);
        _commandBuffer.Refresh();
        var visibleRow = line - _commandBuffer.ViewportTop;
        if (visibleRow >= 0 && visibleRow < Rows && _fontScale > 0)
        {
            var rowHeight = _renderer.CellHeight / _fontScale;
            _flash.Height = rowHeight;
            _flash.Margin = new Thickness(0, visibleRow * rowHeight, 0, 0);
            _flash.Visibility = Visibility.Visible;
            _flashTimer.Stop();
            _flashTimer.Start();
        }
        RequestFrame();
    }
    private void WriteLocked(ReadOnlySpan<byte> data)
    {
        fixed (byte* p = data)
            GhosttyNative.rvt_write(_term, p, (nuint)data.Length);
    }

    private byte[] FormatVtLocked()
    {
        var buffer = GhosttyNative.rvt_format_vt(_term, out var length);
        try
        {
            return buffer == null ? [] : new ReadOnlySpan<byte>(buffer, checked((int)length)).ToArray();
        }
        finally
        {
            GhosttyNative.rvt_free_buffer(buffer, length);
        }
    }
}
