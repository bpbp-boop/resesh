using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace Resesh.Terminal.Native;

/// <summary>
/// Frames are drawn on one shared render thread, so output never holds up input and layout on
/// the UI thread and multiple panes never contend on the shared Direct2D device lock from
/// separate render threads. The UI thread still draws directly when layout needs a frame in the
/// same pass (a resize, a tab shown). Both hold <see cref="_renderGate"/> while they read the
/// grid and draw; the renderer serializes the shared device itself.
/// What a frame changes in XAML (scroll bar, IME box, pointer, blink, annotations, margin)
/// goes back to the UI thread as <see cref="FrameEffects"/>, merged until it runs.
/// </summary>
public sealed unsafe partial class NativeTerminalSurface
{
    private static readonly object s_renderListGate = new();
    private static readonly List<NativeTerminalSurface> s_renderSurfaces = [];
    private static readonly AutoResetEvent s_renderWake = new(false);
    private static Thread? s_renderThread;

    // Guards the cell buffers, Columns/Rows as the frame sees them, the highlighter's row state,
    // the hover underline and the render-side frame state below.
    private readonly object _renderGate = new();
    private int _frameRequested;
    private int _idleReads;

    // XAML state the render thread can't read itself, mirrored by the UI thread.
    private volatile bool _visible = true;
    private volatile bool _loaded;
    private volatile bool _renderingPaused;

    // Set from any thread; the next frame takes them.
    private int _forceFull = 1;
    private int _cursorRowDirty;
    private int _pausedAnnotationQueued;
    private volatile bool _cursorBlinkOn = true;
    private volatile bool _focused;
    private volatile bool _windowActive = true;
    private bool _visualAnnotationsStale;

    private bool EffectiveFocused => _focused && _windowActive;

    // Render-side frame state (under _renderGate).
    private GhosttyFrameInfo _renderInfo = new() { MouseShape = GhosttyNative.MouseShapeText };
    private int _lastCursorRow = -1;
    private long _frameSequence; // stamps each drawn frame's effects, in drawing order

    private readonly object _effectsGate = new();
    private FrameEffects _pendingEffects;
    private bool _effectsPosted;
    // UI thread: the newest frame whose metadata and margin are on screen. Effects posted by the
    // render thread can arrive after a newer frame the UI thread drew itself (DrawFrame).
    private long _appliedInfoSequence;
    private long _appliedMarginSequence;

    /// <summary>What a frame needs done on the UI thread.</summary>
    private struct FrameEffects
    {
        public bool HasInfo;          // Info is a new frame's metadata
        public GhosttyFrameInfo Info;
        public long Sequence;         // the frame Info came from
        public bool CursorMoved;
        public bool Annotate;         // output arrived: command marks and ruler follow it
        public bool HoverMoved;       // output moved under the hovered link
        public bool MarginChanged;
        public uint? Margin;
        public long MarginSequence;   // the frame Margin came from
        public bool Poll;             // synchronized output is holding the frame
        public bool Drew;             // a frame was presented (render loop only; not merged)

        public readonly bool Any => HasInfo || Annotate || HoverMoved || MarginChanged || Poll;

        public void Merge(in FrameEffects next)
        {
            if (next.HasInfo && next.Sequence >= Sequence)
            {
                HasInfo = true;
                Info = next.Info;
                Sequence = next.Sequence;
            }
            CursorMoved |= next.CursorMoved;
            Annotate |= next.Annotate;
            HoverMoved |= next.HoverMoved;
            if (next.MarginChanged && next.MarginSequence >= MarginSequence)
            {
                MarginChanged = true;
                Margin = next.Margin;
                MarginSequence = next.MarginSequence;
            }
            Poll |= next.Poll;
        }
    }

    private void ForceFull() => Volatile.Write(ref _forceFull, 1);

    private Timer? _rendererRetry;

    private void ScheduleRendererRetry()
    {
        if (_disposed)
            return;
        _rendererRetry ??= new Timer(_ =>
        {
            ForceFull();
            RequestFrame();
        });
        try
        {
            _rendererRetry.Change(TerminalRenderer.RetryDelay, Timeout.InfiniteTimeSpan);
        }
        catch (ObjectDisposedException)
        {
            // Disposed meanwhile.
        }
    }

    private void RegisterRenderSurface()
    {
        lock (s_renderListGate)
        {
            if (_disposed || s_renderSurfaces.Contains(this))
                return;
            s_renderSurfaces.Add(this);
            if (s_renderThread is not { IsAlive: true })
            {
                s_renderThread = new Thread(RenderLoop, 256 * 1024)
                {
                    IsBackground = true,
                    Name = "Terminal render",
                    Priority = ThreadPriority.AboveNormal,
                };
                s_renderThread.Start();
            }
        }
    }

    private void UnregisterRenderSurface()
    {
        Interlocked.Exchange(ref _frameRequested, 0);
        lock (s_renderListGate)
            s_renderSurfaces.Remove(this);
        s_renderWake.Set();
    }

    /// <summary>Asks for a frame. Safe from any thread; requests before the frame coalesce,
    /// and paused or collapsed surfaces skip waking the shared render thread.</summary>
    private void RequestFrame()
    {
        if (_disposed || _renderingPaused || !_visible)
            return;
        Interlocked.Exchange(ref _frameRequested, 1);
        s_renderWake.Set();
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmFlush();

    [DllImport("user32.dll")]
    private static extern uint GetCaretBlinkTime();

    // Cached so ApplyEffects doesn't P/Invoke on every frame; refreshed on focus/activation.
    private bool _caretBlinkEnabled = GetCaretBlinkTime() != uint.MaxValue;

    private void RefreshCaretBlinkPreference() => _caretBlinkEnabled = GetCaretBlinkTime() != uint.MaxValue;

    private bool ShouldBlink(in GhosttyFrameInfo info) =>
        !_disposed && !_renderingPaused && _visible && _loaded
        && EffectiveFocused && info.CursorBlinking != 0 && info.CursorVisible != 0
        && _caretBlinkEnabled;

    private void SyncBlinkTimer()
    {
        var blink = ShouldBlink(_lastInfo);
        if (blink == _blinkTimer.IsRunning)
            return;
        if (blink)
        {
            _blinkTimer.Start();
        }
        else
        {
            _blinkTimer.Stop();
            _cursorBlinkOn = true;
        }
    }

    private static void RenderLoop()
    {
        var snapshot = new List<NativeTerminalSurface>();
        while (true)
        {
            s_renderWake.WaitOne();
            snapshot.Clear();
            lock (s_renderListGate)
            {
                if (s_renderSurfaces.Count == 0)
                {
                    s_renderThread = null;
                    return;
                }
                snapshot.AddRange(s_renderSurfaces);
            }
            var pace = false;
            var pollAny = false;
            foreach (var surface in snapshot)
            {
                if (surface._disposed || Interlocked.Exchange(ref surface._frameRequested, 0) == 0)
                    continue;
                var (stepPace, poll) = surface.RenderStep();
                pace |= stepPace;
                if (poll && !surface._disposed)
                {
                    Interlocked.Exchange(ref surface._frameRequested, 1);
                    pollAny = true;
                }
            }
            if (pace && DwmFlush() < 0)
                Thread.Sleep(4);
            if (pollAny)
                s_renderWake.Set();
        }
    }

    private (bool Pace, bool Poll) RenderStep()
    {
        FrameEffects effects;
        lock (_renderGate)
            effects = RenderFrameSafely();
        // A held frame (synchronized output) is polled from here, once per composition.
        var poll = effects.Poll;
        effects.Poll = false;
        if (effects.Any)
            PostEffects(effects);
        // At most one frame per composition: the first request after a quiet spell (a
        // keystroke's echo) draws at once, and output that keeps coming gathers here. A read
        // that drew nothing presented nothing, so waiting out a composition after it would
        // only delay the next frame (an echo landing just after it); a run of them, from
        // output that changes nothing on screen, is still paced.
        _idleReads = effects.HasInfo && !effects.Drew ? _idleReads + 1 : 0;
        var pace = effects.Drew || poll || _idleReads > 1;
        if (pace)
            _idleReads = 0;
        return (pace, poll);
    }

    /// <summary>Draws on the UI thread now, for layout that must show the frame in the same
    /// pass: the effects apply directly.</summary>
    private void DrawFrame()
    {
        FrameEffects effects;
        lock (_renderGate)
            effects = RenderFrameSafely();
        if (effects.Any)
            ApplyEffects(effects);
    }

    private FrameEffects RenderFrameSafely()
    {
        try
        {
            return RenderFrameLocked();
        }
        catch (Exception exception)
        {
            TerminalSurface.TraceHook?.Invoke($"ghostty render failed: {exception}");
            ForceFull();
            return default;
        }
    }

    private void PostEffects(in FrameEffects effects)
    {
        lock (_effectsGate)
        {
            _pendingEffects.Merge(effects);
            if (_effectsPosted)
                return;
            _effectsPosted = true;
        }
        if (!DispatcherQueue.TryPost(ApplyPendingEffects))
        {
            lock (_effectsGate)
                _effectsPosted = false;
        }
    }

    private void ApplyPendingEffects()
    {
        FrameEffects effects;
        lock (_effectsGate)
        {
            effects = _pendingEffects;
            _pendingEffects = default;
            _effectsPosted = false;
        }
        ApplyEffects(effects);
    }

    /// <summary>UI thread: the XAML side of the frames drawn since the last call.</summary>
    private void ApplyEffects(in FrameEffects effects)
    {
        if (_disposed)
            return;
        // Effects posted by the render thread can arrive after the UI thread drew a newer frame
        // itself and applied its effects (DrawFrame): their scroll position, IME place, pointer
        // shape and margin are then stale and must not overwrite the newer ones.
        if (effects.HasInfo && effects.Sequence > _appliedInfoSequence)
        {
            _appliedInfoSequence = effects.Sequence;
            var info = effects.Info;
            _lastInfo = info;
            SyncBlinkTimer();
            UpdatePointerCursor();
            if (effects.CursorMoved && EffectiveFocused && !_renderingPaused && _visible)
                PlaceTextInput();
            UpdateScrollBar(info);
            if (_findOpen)
                UpdateFindCount();
        }
        if (effects.Annotate)
            QueueAnnotations();
        if (effects.HoverMoved)
            UpdateHoverLink(_hoverCell, force: true);
        if (effects.MarginChanged && effects.MarginSequence > _appliedMarginSequence)
        {
            _appliedMarginSequence = effects.MarginSequence;
            var color = effects.Margin ?? _theme.Background;
            Background = new SolidColorBrush(RgbColor.ToColor(color));
            _ruler.SetLaneBackground(color);
        }
        if (effects.Poll)
            RequestFrame(); // a draw from layout hit a held frame: the render thread polls it
    }

    public override void SetRenderingPaused(bool paused)
    {
        if (_renderingPaused == paused || _disposed)
            return;
        _renderingPaused = paused;
        if (paused)
        {
            SyncBlinkTimer();
            lock (_renderGate)
                _renderer.Trim();
            return;
        }
        ForceFull();
        if (_loaded && _visible)
        {
            PrimeSwapChain();
            DrawFrame();
            if (EffectiveFocused)
                PlaceTextInput();
            if (_visualAnnotationsStale)
            {
                _visualAnnotationsStale = false;
                QueueAnnotations();
            }
        }
        SyncBlinkTimer();
        RequestFrame();
    }

    public override void SetWindowActive(bool active)
    {
        if (_windowActive == active || _disposed)
            return;
        _windowActive = active;
        if (active)
            RefreshCaretBlinkPreference();
        _cursorBlinkOn = true;
        SyncBlinkTimer();
        DispatcherQueue.TryPost(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, ReportFocus);
        if (!active)
            _suppressedKey.Clear();
        else if (_focused && !_renderingPaused && _visible)
            PlaceTextInput();
        if (_focused && !_renderingPaused && _visible)
        {
            MarkCursorDirty();
            RequestFrame();
        }
    }

    /// <summary>Reads the dirty rows, highlights them and draws. Under <see cref="_renderGate"/>,
    /// on the render thread or the UI thread; touches no XAML.</summary>
    private FrameEffects RenderFrameLocked()
    {
        if (_disposed || _term == IntPtr.Zero || _renderingPaused)
            return default;
        if (!_loaded || _replaying || !_visible || _cells == null)
            return default;
        if (!_renderer.EnsureResources())
        {
            // A device loss whose rebuild failed: nothing else asks for frames while this
            // terminal is blank, so come back for another attempt.
            ScheduleRendererRetry();
            return default;
        }
        if (_renderer.SwapChain is null)
            return default;
        if ((long)Columns * Rows > _cellCapacity || Rows > _dirtyCapacity)
            return default; // a failed resize must not read a frame into the previous, smaller buffers
        var info = _renderInfo;
        var full = Interlocked.Exchange(ref _forceFull, 0) != 0;
        var frameStart = FrameStats.Enabled ? FrameStats.Now() : 0;
        var rows = GhosttyNative.rvt_read_frame(_term, _cells, (ushort)Columns, (ushort)Rows, _dirty, full ? 1 : 0, &info);
        var readEnd = FrameStats.Enabled ? FrameStats.Now() : 0;
        var stats = CaptureFrameStats();
        // Synchronized output: poll through the native timeout even without more output.
        // Rows read during a hold are a frame that completed before the current one began
        // (back-to-back frames); with none, nothing is published, not even cursor/scroll metadata.
        var held = info.RenderHeld != 0;
        if (held && rows == 0)
        {
            if (full)
                ForceFull();
            return new FrameEffects { Poll = true };
        }
        if (rows > 0)
        {
            for (var y = 0; y < Rows; y++)
            {
                if (_dirty[y] != 0 && (y + 1) * Columns <= _cellGraphemes.Length)
                    Array.Clear(_cellGraphemes, y * Columns, Columns);
            }
        }
        // Highlight only the rows just read: their cells are fresh, so tints never compound.
        // The alternate screen (vim, htop) is never highlighted, as in terminal.html.
        if (rows > 0 && _highlighter.HasRules && info.Alternate == 0)
        {
            for (var y = 0; y < Rows; y++)
            {
                if (_dirty[y] == 0)
                    continue;
                _highlightRow = y;
                _highlighter.ApplyRow(new Span<TerminalCell>(_cells + y * Columns, Columns), _highlightGrapheme ??= x => GraphemeAt(x, _highlightRow));
            }
        }
        // Stamped in drawing order (under _renderGate): see ApplyEffects.
        var effects = new FrameEffects { HasInfo = true, Annotate = rows > 0 || full, Poll = held, Sequence = ++_frameSequence };
        var hoverSpans = _hoverSpans;
        if (rows > 0 && hoverSpans.Length > 0)
        {
            ApplyHoverLink(hoverSpans);
            foreach (var span in hoverSpans)
                effects.HoverMoved |= span.Row < Rows && _dirty[span.Row] != 0; // output moved under the pointer
        }

        var cursorMoved = info.CursorY != _renderInfo.CursorY || info.CursorX != _renderInfo.CursorX
            || info.CursorVisible != _renderInfo.CursorVisible || info.CursorStyle != _renderInfo.CursorStyle;
        if (cursorMoved)
        {
            _cursorBlinkOn = true;
            MarkCursorDirty();
        }
        _renderInfo = info;
        effects.Info = info;
        effects.CursorMoved = cursorMoved;
        var cursorDirty = Interlocked.Exchange(ref _cursorRowDirty, 0) != 0;
        if (rows == 0 && !full && !cursorMoved && !cursorDirty)
            return effects;
        if (info.CursorVisible != 0 && info.CursorY < Rows)
            _dirty[info.CursorY] = 1;
        if (_lastCursorRow >= 0 && _lastCursorRow < Rows)
            _dirty[_lastCursorRow] = 1;

        var drawStart = FrameStats.Enabled ? FrameStats.Now() : 0;
        if (!_renderer.Draw(_cells, Columns, Rows, _dirty, info, _cursorBlinkOn, EffectiveFocused, _theme.Selection, _theme.SelectionForeground, full))
        {
            ForceFull(); // recovery needs a full frame
            return effects;
        }
        effects.Drew = true;
        if (FrameStats.Enabled)
            RecordFrameStats(frameStart, readEnd, drawStart, full, stats);
        if (_renderer.MarginColor != _marginColor)
        {
            _marginColor = _renderer.MarginColor;
            effects.MarginChanged = true;
            effects.Margin = _marginColor;
            effects.MarginSequence = effects.Sequence;
        }
        _lastCursorRow = info.CursorVisible != 0 ? info.CursorY : -1;
        return effects;
    }

    private readonly record struct FrameStatsSnapshot(long ParsedBytes, long ParseTicks, long AnnotationTicks,
        long KeyframeTicks, long PendingInputTicks);

    private FrameStatsSnapshot CaptureFrameStats() => new(
        Interlocked.Read(ref _statsParsedBytes),
        Interlocked.Read(ref _statsParseTicks),
        Interlocked.Read(ref _statsAnnotationTicks),
        Interlocked.Read(ref _statsKeyframeTicks),
        Volatile.Read(ref _statsPendingInputTicks));

    private void RecordFrameStats(long frameStart, long readEnd, long drawStart, bool full, FrameStatsSnapshot stats)
    {
        var end = FrameStats.Now();
        var timings = _renderer.LastTimings;
        var parsedBytes = stats.ParsedBytes - _statsRecordedParsedBytes;
        var parseTicks = stats.ParseTicks - _statsRecordedParseTicks;
        var annotationTicks = stats.AnnotationTicks - _statsRecordedAnnotationTicks;
        var keyframeTicks = stats.KeyframeTicks - _statsRecordedKeyframeTicks;
        _statsRecordedParsedBytes = stats.ParsedBytes;
        _statsRecordedParseTicks = stats.ParseTicks;
        _statsRecordedAnnotationTicks = stats.AnnotationTicks;
        _statsRecordedKeyframeTicks = stats.KeyframeTicks;
        var frameNumber = _renderer.FrameNumber - 1;
        FrameStats.Frame(new FrameRecord
        {
            Surface = _renderer.StatsSurface,
            Frame = frameNumber,
            Started = frameStart,
            IntervalMs = _statsLastFrame == 0 ? 0 : FrameStats.Microseconds(_statsLastFrame, frameStart) / 1000,
            Columns = Columns,
            Rows = Rows,
            RowsDrawn = timings.RowsDrawn,
            Full = full,
            BufferWidth = _renderer.BufferWidth,
            BufferHeight = _renderer.BufferHeight,
            ReadUs = FrameStats.Microseconds(frameStart, readEnd),
            PrepUs = FrameStats.Microseconds(readEnd, drawStart),
            RecordUs = timings.RecordUs,
            EndDrawUs = timings.EndDrawUs,
            CopyUs = timings.CopyUs,
            PresentUs = timings.PresentUs,
            TotalUs = FrameStats.Microseconds(frameStart, end),
            ParsedBytes = parsedBytes,
            ParseUs = FrameStats.Microseconds(0, parseTicks),
            AnnotationsUs = FrameStats.Microseconds(0, annotationTicks),
            KeyframeUs = FrameStats.Microseconds(0, keyframeTicks),
        });
        if (parsedBytes > 0 && stats.PendingInputTicks != 0 && stats.PendingInputTicks <= readEnd)
        {
            // A key typed during Draw belongs to the next frame, but this sample is still valid.
            Interlocked.CompareExchange(ref _statsPendingInputTicks, 0, stats.PendingInputTicks);
            FrameStats.InputLatency(_renderer.StatsSurface, frameNumber, stats.PendingInputTicks, end);
        }
        _statsLastFrame = frameStart;
    }
}
