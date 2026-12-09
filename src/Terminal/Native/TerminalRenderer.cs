using System.Numerics;
using Vortice.Direct2D1;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DirectWrite;
using Vortice.DXGI;
using Vortice.Mathematics;
using D2DFactoryType = Vortice.Direct2D1.FactoryType;
using DWFactoryType = Vortice.DirectWrite.FactoryType;
using DxgiAlphaMode = Vortice.DXGI.AlphaMode;
using FeatureLevel = Vortice.Direct3D.FeatureLevel;
using MeasuringMode = Vortice.DCommon.MeasuringMode;

namespace Resesh.Terminal.Native;

/// <summary>
/// Draws a flattened libghostty-vt grid with Direct2D/DirectWrite into a composition swap chain
/// for a SwapChainPanel. Dirty rows are drawn into a retained canvas texture; each present copies
/// the canvas to the back buffer, because flip-model buffers do not keep their contents.
/// Thread-safe: every entry point holds <see cref="DeviceGate"/>, because all terminals share
/// one D3D device and single-threaded Direct2D factory. Each surface draws from its own render
/// thread, and the UI thread draws directly during layout.
/// </summary>
internal sealed unsafe partial class TerminalRenderer : IDisposable
{
    // One device for every terminal: D2D objects are cheap per surface, devices are not.
    private static ID3D11Device? s_device;
    private static ID3D11DeviceContext? s_context;
    private static ID2D1Factory1? s_d2dFactory;
    private static ID2D1Device? s_d2dDevice;
    private static IDWriteFactory2? s_dwrite;
    private static IDXGIFactory2? s_dxgiFactory;
    private static readonly HashSet<TerminalRenderer> s_renderers = [];
    /// <summary>Serializes all use of the shared device, its immediate context and every
    /// renderer's Direct2D objects. Taken after a surface's own render lock, never before.</summary>
    internal static readonly object DeviceGate = new();
    private static int s_generation;
    private static bool s_recovering;

    // Shipped beside the app for the Nerd Font icons prompts and status lines use. An installed
    // copy of the family wins; either way it sits ahead of Segoe UI Symbol, which has unrelated
    // glyphs on some of the same private-use codepoints.
    private const string SymbolsFamily = "Symbols Nerd Font Mono";
    private static readonly string SymbolsFontPath =
        Path.Combine(AppContext.BaseDirectory, "Fonts", "SymbolsNerdFontMono-Regular.ttf");

    // Starts with the default list's fonts, so the XAML text TerminalDefaults.PrimaryFamily
    // picks for a list is the font drawn here.
    private static readonly string[] FallbackFamilies =
    [
        .. TerminalDefaults.FamilyNames(TerminalDefaults.FontFamily), SymbolsFamily, "Segoe UI Symbol", "Segoe UI Emoji", "Yu Gothic", "Microsoft YaHei",
        "Malgun Gothic", "Nirmala UI", "Ebrima", "Segoe UI Historic", "Cambria Math", "Segoe UI",
    ];

    private ID2D1DeviceContext _dc = null!;
    private ID2D1SolidColorBrush _brush = null!;
    private IDXGISwapChain1? _swapChain;
    private ID3D11Texture2D? _canvas;
    private ID2D1Bitmap1? _canvasBitmap;
    private const int SwapChainBuffers = 2;
    // The canvas bands each present copies, instead of the whole window-sized canvas.
    private readonly PresentRegions _regions = new(SwapChainBuffers);

    private static readonly (FontWeight Weight, FontStyle Style)[] Styles =
    [
        (FontWeight.Normal, FontStyle.Normal), (FontWeight.Bold, FontStyle.Normal),
        (FontWeight.Normal, FontStyle.Italic), (FontWeight.Bold, FontStyle.Italic),
    ];

    // Faces per style (0 regular, 1 bold, 2 italic, 3 bold italic), each a fallback chain. The
    // chain starts as the configured families plus FallbackFamilies and grows by whatever the
    // system's font fallback finds for characters none of those cover.
    private readonly List<IDWriteFontFace>[] _faces = new List<IDWriteFontFace>[4];
    private readonly List<string> _families = [];
    private readonly List<bool> _isEmojiFace = [];
    private IDWriteTextFormat? _emojiFormat;
    private IDWriteTextFormat? _clusterFormat;
    private int _emojiFace = -1;
    private int _symbolsFace = -1;
    private IDWriteRenderingParams? _symbolParams;
    private readonly Dictionary<ulong, (int Face, ushort Glyph)> _glyphs = [];
    private ushort[] _runGlyphs = [];
    private float[] _runAdvances = [];
    private float _emSize;
    private float _baseline;
    private string? _fontFamilyList;
    private float _compositionScaleX = 1;
    private float _compositionScaleY = 1;
    private int _generation;
    private bool _disposed;

    /// <summary>Left padding in pixels before column 0 (terminal.html uses 6 CSS px).</summary>
    public int OriginX { get; set; }
    public int CellWidth { get; private set; } = 8;
    public int CellHeight { get; private set; } = 17;
    public int PixelWidth { get; private set; }
    public int PixelHeight { get; private set; }
    private int _bufferWidth;
    private int _bufferHeight;
    private int _capacityWidth;
    private int _capacityHeight;
    /// <summary>Read under <see cref="DeviceGate"/>: device recovery replaces it from whichever
    /// thread notices the loss.</summary>
    public IDXGISwapChain1? SwapChain => _swapChain;
    public event Action? SwapChainChanged;

    /// <summary>Text for a cell whose grapheme has more than one codepoint (emoji sequences,
    /// combining marks). Set by the surface, which owns the terminal.</summary>
    public Func<int, int, string?>? GraphemeAt { get; set; }

    public TerminalRenderer()
    {
        lock (DeviceGate)
        {
            EnsureShared();
            CreateDeviceResources();
            s_renderers.Add(this);
        }
        if (FrameStats.Enabled)
            StatsSurface = FrameStats.NextSurfaceId();
    }

    /// <summary>The renderer has no usable device objects: a device loss tore them down and
    /// rebuilding failed, or another renderer recreated the shared device since they were made.
    /// Under <see cref="DeviceGate"/>.</summary>
    private bool NeedsResources => _dc is null || _generation != s_generation || s_device is null;

    /// <summary>Makes sure the device objects exist, rebuilding them (and the shared device)
    /// when a device loss left them missing. False when they could not be made; the caller
    /// skips the frame and tries again later (<see cref="RetryDelay"/>).</summary>
    public bool EnsureResources()
    {
        lock (DeviceGate)
            return EnsureResourcesLocked(notify: true);
    }

    /// <summary>How long a caller waits before trying again after <see cref="EnsureResources"/>
    /// failed: device creation is what failed, and it is not cheap.</summary>
    public static TimeSpan RetryDelay => TimeSpan.FromMilliseconds(SharedRetryMs);

    private const int SharedRetryMs = 1000;
    private static long s_nextSharedAttemptMs;

    private bool EnsureResourcesLocked(bool notify)
    {
        if (_disposed)
            return false;
        if (!NeedsResources)
            return true;
        if (s_device is null && Environment.TickCount64 < s_nextSharedAttemptMs)
            return false;
        try
        {
            if (s_device is null)
            {
                try
                {
                    EnsureShared();
                }
                catch
                {
                    s_nextSharedAttemptMs = Environment.TickCount64 + SharedRetryMs;
                    throw;
                }
            }
            DisposeDeviceResources();
            CreateDeviceResources();
            if (_fontFamilyList is { } family)
                SetFontLocked(family, _emSize);
            if (PixelWidth > 0 && PixelHeight > 0)
            {
                // The swap chain is gone: ResizeLocked makes a new one at the same size.
                ResizeLocked(PixelWidth, PixelHeight, 0, 0);
                SetCompositionScaleLocked(_compositionScaleX, _compositionScaleY);
            }
        }
        catch (Exception exception)
        {
            // Leave nothing half-built: the next attempt starts over.
            DisposeDeviceResources();
            TerminalSurface.TraceHook?.Invoke($"renderer resources could not be rebuilt: {exception.Message}");
            return false;
        }
        if (notify)
            SwapChainChanged?.Invoke();
        return true;
    }

    private void CreateDeviceResources()
    {
        _dc = s_d2dDevice!.CreateDeviceContext(DeviceContextOptions.None);
        _dc.TextAntialiasMode = Vortice.Direct2D1.TextAntialiasMode.Cleartype;
        _brushColor = new Color4(1, 1, 1, 1);
        _brush = _dc.CreateSolidColorBrush(_brushColor);
        _generation = s_generation;
    }

    /// <summary>When true, creates a software WARP D3D11 device for headless rendering tests.</summary>
    internal static bool UseWarpDevice { get; set; }

    private static void EnsureShared()
    {
        System.Diagnostics.Debug.Assert(Monitor.IsEntered(DeviceGate));
        if (s_device is not null)
            return;
        try
        {
            var driver = UseWarpDevice ? DriverType.Warp : DriverType.Hardware;
            D3D11.D3D11CreateDevice(null, driver, DeviceCreationFlags.BgraSupport,
                [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0, FeatureLevel.Level_10_1],
                out ID3D11Device device, out ID3D11DeviceContext context).CheckError();
            s_device = device;
            s_context = context;
            s_d2dFactory = D2D1.D2D1CreateFactory<ID2D1Factory1>(D2DFactoryType.SingleThreaded);
            using var dxgiDevice = device.QueryInterface<IDXGIDevice>();
            s_d2dDevice = s_d2dFactory.CreateDevice(dxgiDevice);
            using var adapter = dxgiDevice.GetAdapter();
            s_dxgiFactory = adapter.GetParent<IDXGIFactory2>();
            if (FrameStats.Enabled)
                FrameStats.Info($"adapter: {adapter.Description.Description}");
            s_dwrite = DWrite.DWriteCreateFactory<IDWriteFactory2>(DWFactoryType.Shared);
            s_generation++;
        }
        catch
        {
            DisposeShared();
            throw;
        }
    }

    private static void DisposeShared()
    {
        DisposeSharedEmojiAtlas();
        s_context?.ClearState();
        s_context?.Flush();
        s_dwrite?.Dispose();
        s_dwrite = null;
        s_d2dDevice?.Dispose();
        s_d2dDevice = null;
        s_d2dFactory?.Dispose();
        s_d2dFactory = null;
        s_dxgiFactory?.Dispose();
        s_dxgiFactory = null;
        s_context?.Dispose();
        s_context = null;
        s_device?.Dispose();
        s_device = null;
    }

    private static void RecoverShared(int observedGeneration)
    {
        System.Diagnostics.Debug.Assert(Monitor.IsEntered(DeviceGate));
        if (s_recovering || observedGeneration != s_generation)
            return;
        s_recovering = true;
        var renderers = s_renderers.ToArray();
        try
        {
            foreach (var renderer in renderers)
            {
                if (renderer._disposed)
                    continue;
                renderer.DisposeDeviceResources();
                renderer.SwapChainChanged?.Invoke();
            }
            DisposeShared();
            s_nextSharedAttemptMs = 0; // a fresh loss tries at once
            // Each renderer rebuilds on its own and survives its own failure (and the shared
            // device's): one that fails here is left needing resources, and rebuilds when its
            // surface next draws, resizes or sets a font.
            foreach (var renderer in renderers)
                renderer.EnsureResourcesLocked(notify: false);
            // Notify only after every renderer is rebuilt; callbacks can schedule another frame.
            // A renderer that failed is notified too: its panel must let go of the old chain.
            foreach (var renderer in renderers)
                if (!renderer._disposed)
                    renderer.SwapChainChanged?.Invoke();
        }
        finally
        {
            s_recovering = false;
        }
    }

    /// <summary>Loads the font chain and measures the cell. <paramref name="emPixels"/> is the
    /// font size in physical pixels (CSS px times the rasterization scale).</summary>
    public void SetFont(string fontFamilyList, float emPixels)
    {
        lock (DeviceGate)
        {
            if (NeedsResources)
            {
                // Kept for the rebuild, which loads it; without one, nothing can measure yet
                // and the cell keeps its last size until a rebuild succeeds.
                _fontFamilyList = fontFamilyList;
                _emSize = emPixels;
                EnsureResourcesLocked(notify: true);
                return;
            }
            var observedGeneration = s_generation;
            try
            {
                SetFontLocked(fontFamilyList, emPixels);
            }
            catch (SharpGen.Runtime.SharpGenException ex) when (IsDeviceLost(ex))
            {
                RecoverShared(observedGeneration);
            }
        }
    }

    private void SetFontLocked(string fontFamilyList, float emPixels)
    {
        DisposeFaces();
        _fontFamilyList = fontFamilyList;
        _emSize = emPixels;
        _glyphs.Clear();
        using var collection = s_dwrite!.GetSystemFontCollection(false);
        var families = TerminalDefaults.FamilyNames(fontFamilyList).Concat(FallbackFamilies)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(f => collection.FindFamilyName(f, out _) || (f == SymbolsFamily && File.Exists(SymbolsFontPath)))
            .ToArray();
        if (families.Length == 0)
            throw new InvalidOperationException("No usable terminal font installed.");

        foreach (var name in families)
        {
            if (!collection.FindFamilyName(name, out var index))
            {
                AddSymbolsFont();
                continue;
            }
            using var family = collection.GetFontFamily(index);
            AddFamily(name, family);
        }
        _emojiFace = _isEmojiFace.IndexOf(true);
        _symbolsFace = _families.FindIndex(f => f.Equals(SymbolsFamily, StringComparison.OrdinalIgnoreCase));
        if (_symbolParams is null)
        {
            // The icon font is unhinted, and at text sizes DirectWrite's default mode smooths
            // only horizontally, which leaves icon curves and diagonals stair-stepped. Icons
            // draw smoothed both ways, in grayscale: ClearType fringes their solid shapes.
            using var defaults = s_dwrite.CreateRenderingParams();
            _symbolParams = s_dwrite.CreateCustomRenderingParams(defaults.Gamma, defaults.EnhancedContrast,
                defaults.ClearTypeLevel, defaults.PixelGeometry, RenderingMode.NaturalSymmetric);
        }

        var primary = _faces[0][0];
        var metrics = primary.Metrics;
        var scale = emPixels / metrics.DesignUnitsPerEm;
        var zero = primary.GetGlyphIndices([(uint)'0']);
        var advance = primary.GetDesignGlyphMetrics(zero, false)[0].AdvanceWidth * scale;
        CellWidth = Math.Max(1, (int)MathF.Round(advance));
        CellHeight = Math.Max(1, (int)MathF.Ceiling((metrics.Ascent + metrics.Descent + metrics.LineGap) * scale));
        _baseline = MathF.Round(metrics.Ascent * scale + metrics.LineGap * scale / 2);
        // Rounded up as Ghostty does, which keeps lines from going thin as the font grows. A
        // double line is three of these wide, so keep it to a fifth of the cell.
        _boxThickness = Math.Clamp((int)MathF.Ceiling(metrics.UnderlineThickness * scale), 1, Math.Max(1, CellWidth / 5));
        DisposeGlyphGeometries();
        ResetClusterCaches();
        ResetLigatures();

        _emojiFormat?.Dispose();
        _emojiFormat = s_dwrite.CreateTextFormat("Segoe UI Emoji", FontWeight.Normal, FontStyle.Normal, emPixels * 0.9f);
        _emojiFormat.TextAlignment = TextAlignment.Center;
        _emojiFormat.ParagraphAlignment = ParagraphAlignment.Center;
        _emojiFormat.WordWrapping = WordWrapping.NoWrap;
        _clusterFormat?.Dispose();
        _clusterFormat = s_dwrite.CreateTextFormat(families[0], FontWeight.Normal, FontStyle.Normal, emPixels);
        _clusterFormat.TextAlignment = TextAlignment.Leading;
        _clusterFormat.ParagraphAlignment = ParagraphAlignment.Near;
        _clusterFormat.WordWrapping = WordWrapping.NoWrap;
    }

    private int AddFamily(string name, IDWriteFontFamily family)
    {
        for (var s = 0; s < Styles.Length; s++)
        {
            using var font = family.GetFirstMatchingFont(Styles[s].Weight, FontStretch.Normal, Styles[s].Style);
            _faces[s].Add(font.CreateFontFace());
        }
        _families.Add(name);
        _isEmojiFace.Add(name.Equals("Segoe UI Emoji", StringComparison.OrdinalIgnoreCase));
        return _families.Count - 1;
    }

    /// <summary>The bundled icon font, loaded straight from its file. Icons have one design, so
    /// every style uses it unchanged.</summary>
    private void AddSymbolsFont()
    {
        using var file = s_dwrite!.CreateFontFileReference(SymbolsFontPath);
        foreach (var chain in _faces)
            chain.Add(s_dwrite.CreateFontFace(FontFaceType.Truetype, [file], 0, FontSimulations.None)!);
        _families.Add(SymbolsFamily);
        _isEmojiFace.Add(false);
    }

    /// <summary>The face for a character nothing in the chain covers: the font Windows itself
    /// would fall back to, added to the chain on first use. -1 when no installed font has it.</summary>
    private int FallbackFace(uint codepoint)
    {
        using var family = SystemFontFallback.Map(s_dwrite!, codepoint, _families[0]);
        if (family is null)
            return -1;
        var name = SystemFontFallback.NameOf(family);
        var index = _families.FindIndex(f => f.Equals(name, StringComparison.OrdinalIgnoreCase));
        return index >= 0 ? index : AddFamily(name, family);
    }

    /// <summary>Sizes the drawn area in physical pixels. Returns true when the swap chain
    /// was created (the caller must attach it to the panel once a frame has been presented).</summary>
    /// <remarks>Buffers only grow, to at least <paramref name="capacityWidth"/> by
    /// <paramref name="capacityHeight"/> (the window), and the whole buffer is always shown;
    /// the panel clips it to the pane. Nothing about the chain's on-screen size then changes
    /// with the layout: ResizeBuffers and SetSourceSize both reach the screen apart from the
    /// XAML commit that moves the pane, which showed black for a frame on splits and zooms.
    /// Full frames fill the whole buffer, so the part past the grid is always background.</remarks>
    public bool Resize(int pixelWidth, int pixelHeight, int capacityWidth = 0, int capacityHeight = 0)
    {
        lock (DeviceGate)
        {
            if (NeedsResources)
            {
                // Recorded for the rebuild, which makes the swap chain at this size and
                // announces it through SwapChainChanged.
                PixelWidth = Math.Max(1, pixelWidth);
                PixelHeight = Math.Max(1, pixelHeight);
                _capacityWidth = Math.Max(_capacityWidth, capacityWidth);
                _capacityHeight = Math.Max(_capacityHeight, capacityHeight);
                EnsureResourcesLocked(notify: true);
                return false;
            }
            var observedGeneration = s_generation;
            try
            {
                return ResizeLocked(pixelWidth, pixelHeight, capacityWidth, capacityHeight);
            }
            catch (SharpGen.Runtime.SharpGenException ex) when (IsDeviceLost(ex))
            {
                RecoverShared(observedGeneration);
                return false;
            }
        }
    }

    private bool ResizeLocked(int pixelWidth, int pixelHeight, int capacityWidth, int capacityHeight)
    {
        pixelWidth = Math.Max(1, pixelWidth);
        pixelHeight = Math.Max(1, pixelHeight);
        _capacityWidth = Math.Max(_capacityWidth, capacityWidth);
        _capacityHeight = Math.Max(_capacityHeight, capacityHeight);
        if (pixelWidth == PixelWidth && pixelHeight == PixelHeight && _swapChain is not null)
            return false;
        PixelWidth = pixelWidth;
        PixelHeight = pixelHeight;
        if (_swapChain is not null && pixelWidth <= _bufferWidth && pixelHeight <= _bufferHeight)
            return false;
        var bufferWidth = RoundUpBuffer(Math.Max(Math.Max(pixelWidth, _capacityWidth), _bufferWidth));
        var bufferHeight = RoundUpBuffer(Math.Max(Math.Max(pixelHeight, _capacityHeight), _bufferHeight));
        var created = AllocateBuffers(bufferWidth, bufferHeight);
        ApplyTransform();
        return created;
    }

    // Window-resize drags grow in small steps; round up so they reallocate rarely.
    private static int RoundUpBuffer(int pixels) => (pixels + 255) / 256 * 256;

    private bool AllocateBuffers(int bufferWidth, int bufferHeight)
    {
        _bufferWidth = bufferWidth;
        _bufferHeight = bufferHeight;
        _dc.Target = null;
        _canvasBitmap?.Dispose();
        _canvasBitmap = null;
        _canvas?.Dispose();
        _canvas = null;
        EnsureCanvasLocked();

        if (_swapChain is null)
        {
            _swapChain = s_dxgiFactory!.CreateSwapChainForComposition(s_device, new SwapChainDescription1
            {
                Width = (uint)bufferWidth,
                Height = (uint)bufferHeight,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                BufferUsage = Usage.RenderTargetOutput,
                BufferCount = SwapChainBuffers,
                Scaling = Scaling.Stretch,
                SwapEffect = SwapEffect.FlipSequential,
                AlphaMode = DxgiAlphaMode.Ignore,
            });
            return true;
        }
        _swapChain.ResizeBuffers(SwapChainBuffers, (uint)bufferWidth, (uint)bufferHeight, Format.B8G8R8A8_UNorm, SwapChainFlags.None).CheckError();
        return false;
    }

    private bool EnsureCanvasLocked()
    {
        if (_canvas is not null && _canvasBitmap is not null)
            return true;
        if (s_device is null || _dc is null || _bufferWidth <= 0 || _bufferHeight <= 0)
            return false;
        _canvasBitmap?.Dispose();
        _canvas?.Dispose();
        _canvas = s_device.CreateTexture2D(new Texture2DDescription(Format.B8G8R8A8_UNorm,
            (uint)_bufferWidth, (uint)_bufferHeight, 1, 1, BindFlags.RenderTarget | BindFlags.ShaderResource));
        using (var surface = _canvas.QueryInterface<IDXGISurface>())
            _canvasBitmap = _dc.CreateBitmapFromDxgiSurface(surface, new BitmapProperties1(
                new Vortice.DCommon.PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Ignore), 96, 96,
                BitmapOptions.Target | BitmapOptions.CannotDraw));
        _dc.Target = _canvasBitmap;
        _regions.InvalidateAll(); // new buffers hold nothing yet
        return true;
    }

    /// <summary>Reads back the visible <c>PixelWidth × PixelHeight</c> region of the retained
    /// BGRA canvas texture for headless pixel-equivalence and golden rendering tests.</summary>
    internal byte[] ReadCanvasBgra()
    {
        lock (DeviceGate)
        {
            if (_canvas is null || s_device is null || s_context is null || PixelWidth <= 0 || PixelHeight <= 0)
                return [];
            using var staging = s_device.CreateTexture2D(new Texture2DDescription
            {
                Width = (uint)PixelWidth,
                Height = (uint)PixelHeight,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Staging,
                BindFlags = BindFlags.None,
                CPUAccessFlags = CpuAccessFlags.Read,
            });
            s_context.CopySubresourceRegion(staging, 0, 0, 0, 0, _canvas, 0,
                new Box(0, 0, 0, PixelWidth, PixelHeight, 1));
            var mapped = s_context.Map(staging, 0, MapMode.Read);
            try
            {
                var rowBytes = PixelWidth * 4;
                var result = new byte[rowBytes * PixelHeight];
                for (var y = 0; y < PixelHeight; y++)
                {
                    var src = new ReadOnlySpan<byte>((byte*)mapped.DataPointer + y * mapped.RowPitch, rowBytes);
                    src.CopyTo(result.AsSpan(y * rowBytes, rowBytes));
                }
                return result;
            }
            finally
            {
                s_context.Unmap(staging, 0);
            }
        }
    }

    /// <summary>Releases offscreen render targets while the surface is hidden, keeping the
    /// swap chain so revealing the tab does not re-attach or flash.</summary>
    public void Trim()
    {
        lock (DeviceGate)
            TrimLocked();
    }

    private void TrimLocked()
    {
        if (_dc is not null)
            _dc.Target = null;
        _canvasBitmap?.Dispose();
        _canvasBitmap = null;
        _canvas?.Dispose();
        _canvas = null;
        DisposeBackgrounds();
        ResetClusterCaches();
    }

    /// <summary>Presents a frame of one color: what the chain shows before its first real draw.</summary>
    public void Clear(uint color)
    {
        lock (DeviceGate)
            ClearLocked(color);
    }

    private void ClearLocked(uint color)
    {
        if (_disposed || NeedsResources || _swapChain is null || !EnsureCanvasLocked())
            return;
        _dc.BeginDraw();
        SetBrush(Rgb(color));
        _dc.FillRectangle(new Rect(0, 0, _bufferWidth, _bufferHeight), _brush);
        if (_dc.EndDraw().Failure)
            return; // the next real draw recovers the device
        using (var backBuffer = GetBackBufferLocked())
            s_context!.CopyResource(backBuffer, _canvas!);
        _swapChain.Present(1, PresentFlags.None);
        _regions.InvalidateAll(); // the other buffer still holds what was there before
    }

    /// <summary>Maps the physical-pixel swap chain onto the panel's DIP layout.</summary>
    public void SetCompositionScale(float scaleX, float scaleY)
    {
        lock (DeviceGate)
        {
            var observedGeneration = s_generation;
            try
            {
                SetCompositionScaleLocked(scaleX, scaleY);
            }
            catch (SharpGen.Runtime.SharpGenException ex) when (IsDeviceLost(ex))
            {
                RecoverShared(observedGeneration);
            }
        }
    }

    private static bool IsDeviceLost(SharpGen.Runtime.SharpGenException exception) =>
        exception.ResultCode == Vortice.Direct2D1.ResultCode.RecreateTarget
        || exception.ResultCode == Vortice.DXGI.ResultCode.DeviceRemoved
        || exception.ResultCode == Vortice.DXGI.ResultCode.DeviceReset
        || exception.ResultCode == Vortice.DXGI.ResultCode.DeviceHung;

    private void SetCompositionScaleLocked(float scaleX, float scaleY)
    {
        _compositionScaleX = scaleX;
        _compositionScaleY = scaleY;
        ApplyTransform();
    }

    private void ApplyTransform()
    {
        if (_swapChain is null || _compositionScaleX <= 0 || _compositionScaleY <= 0)
            return;
        using var chain2 = _swapChain.QueryInterface<IDXGISwapChain2>();
        chain2.MatrixTransform = Matrix3x2.CreateScale(1 / _compositionScaleX, 1 / _compositionScaleY);
    }

    private void ReleaseSwapChain()
    {
        if (_dc is not null)
            _dc.Target = null;
        _canvasBitmap?.Dispose();
        _canvasBitmap = null;
        _canvas?.Dispose();
        _canvas = null;
        _swapChain?.Dispose();
        _swapChain = null;
        _bufferWidth = 0;
        _bufferHeight = 0;
    }

    private (int Face, ushort Glyph) Lookup(uint codepoint, int style)
    {
        var key = ((ulong)(uint)style << 32) | codepoint;
        if (_glyphs.TryGetValue(key, out var hit))
            return hit;
        var faces = _faces[style];
        (int, ushort) result = (0, 0);
        // Pictographs default to emoji presentation: take the color font before symbol fonts
        // that carry monochrome versions of the same codepoints.
        if (IsEmojiPresentation(codepoint) && _emojiFace >= 0)
        {
            var glyph = faces[_emojiFace].GetGlyphIndices([codepoint])[0];
            if (glyph != 0)
            {
                _glyphs[key] = (_emojiFace, glyph);
                return (_emojiFace, glyph);
            }
        }
        for (var i = 0; i < faces.Count; i++)
        {
            var glyph = faces[i].GetGlyphIndices([codepoint])[0];
            if (glyph != 0) { result = (i, glyph); break; }
        }
        if (result.Item2 == 0 && FallbackFace(codepoint) is >= 0 and var fallback)
        {
            var glyph = faces[fallback].GetGlyphIndices([codepoint])[0];
            if (glyph != 0) result = (fallback, glyph);
        }
        _glyphs[key] = result;
        return result;
    }

    // The brush's Color setter is a COM call; consecutive runs mostly share a color.
    private Color4 _brushColor = new(1, 1, 1, 1);

    private void SetBrush(Color4 color)
    {
        if (color.Equals(_brushColor))
            return;
        _brushColor = color;
        _brush.Color = color;
    }

    private static Color4 Rgb(uint c, float alpha = 1f) =>
        new(((c >> 16) & 0xFF) / 255f, ((c >> 8) & 0xFF) / 255f, (c & 0xFF) / 255f, alpha);

    /// <summary>Draws the rows flagged in <paramref name="dirty"/> (clearing the flags), then
    /// presents. <paramref name="full"/> also repaints the margin outside the grid.</summary>
    /// <summary>Find highlight colors (terminal.html's search decorations).</summary>
    private const uint MatchColor = 0x515C6A, CurrentMatchColor = 0xF2CC60;

    private bool _extendedMargin;

    /// <summary>The one background the last column carries on every row while the margin is
    /// extended, or null. The surface continues it across the ruler lane and scroll bar,
    /// which sit outside the swap chain.</summary>
    public uint? MarginColor { get; private set; }

    public bool Draw(TerminalCell* cells, int cols, int rows, byte* dirty, in GhosttyFrameInfo info,
        bool cursorShown, bool focused, uint selectionColor, uint? selectionForeground, bool full)
    {
        lock (DeviceGate)
        {
            // Resources a device loss left missing, or made on a device since replaced, are rebuilt
            // first; a renderer that missed a recovery (or whose rebuild failed) catches up here.
            if (!EnsureResourcesLocked(notify: true) || _swapChain is null)
                return false;
            var observedGeneration = s_generation;
            try
            {
                return DrawLocked(cells, cols, rows, dirty, info, cursorShown, focused, selectionColor, selectionForeground, full);
            }
            catch (SharpGen.Runtime.SharpGenException ex) when (IsDeviceLost(ex))
            {
                RecoverShared(observedGeneration);
                return false;
            }
        }
    }

    /// <summary>The theme's color for selected text during the frame being drawn; null keeps
    /// each cell's own. Themes with a selection as bright as their text need it to stay legible.</summary>
    private uint? _selectionForeground;

    private uint ForegroundOf(in TerminalCell c) =>
        (c.Flags & TerminalCell.Selected) != 0 && _selectionForeground is { } selected ? selected : c.Foreground;

    private bool DrawLocked(TerminalCell* cells, int cols, int rows, byte* dirty, in GhosttyFrameInfo info,
        bool cursorShown, bool focused, uint selectionColor, uint? selectionForeground, bool full)
    {
        _selectionForeground = selectionForeground;
        if (_swapChain is null)
            return false;
        if (_canvas is null)
            full = true;
        if (!EnsureCanvasLocked())
            return false;
        var observedGeneration = _generation;
        EnsureRunCapacity(cols, keep: 0);
        // Ligatures break at the cursor's cell whether or not it is in a blink's off phase,
        // so they do not change shape as it blinks.
        _cursorRow = info.CursorVisible != 0 ? info.CursorY : -1;
        _cursorColumn = info.CursorX;

        var stats = FrameStats.Enabled;
        var gpuSlot = stats ? BeginGpuTiming() : -1;
        var recordStart = stats ? FrameStats.Now() : 0;
        var rowsDrawn = 0;
        _dc.BeginDraw();
        if (full)
        {
            // The whole buffer: the panel shows past the grid while a resize settles.
            SetBrush(Rgb(info.DefaultBackground));
            _dc.FillRectangle(new Rect(0, 0, _bufferWidth, _bufferHeight), _brush);
        }
        // A full-screen app paints its own background on every cell, which leaves the margin
        // around the grid as a frame in the theme color, so the edge cells extend into it
        // instead. That applies on the alternate screen, and whenever both edge columns are
        // painted on every row: tmux persistence keeps the outer alternate screen off, so a
        // full-screen app inside it is only recognizable by what it paints. A shell keeps the
        // theme color, so a colored prompt segment at column 0 does not bleed outward.
        var extend = info.Alternate != 0;
        uint? rightEdge = null;
        if (rows > 0 && cols > 0)
        {
            var painted = true;
            var uniform = true;
            rightEdge = MarginBackgroundOf(cells[cols - 1]);
            for (var y = 0; y < rows; y++)
            {
                var right = MarginBackgroundOf(cells[y * cols + cols - 1]);
                painted &= right is not null && MarginBackgroundOf(cells[y * cols]) is not null;
                uniform &= right == rightEdge;
            }
            extend |= painted;
            if (!uniform)
                rightEdge = null;
        }
        MarginColor = extend ? rightEdge : null;
        if (extend != _extendedMargin)
        {
            // Starting or stopping the extension changes every row's margin.
            _extendedMargin = extend;
            full = true;
        }
        if (full)
            _regions.InvalidateAll();
        _bitmapBackgrounds = UpdateBackgrounds(cells, cols, rows, dirty, full, info.DefaultBackground, selectionColor);
        if (rows > 0 && (full || dirty[rows - 1] != 0))
        {
            DrawBottomMargin(cells + (rows - 1) * cols, cols, rows, info.DefaultBackground, extend);
            _regions.Add(rows * CellHeight, PixelHeight);
        }
        // Pass 1: draw margins and cell backgrounds for every contiguous dirty band before
        // drawing any glyphs, so a row's background never paints over its neighbor's descenders.
        for (var y = 0; y < rows;)
        {
            if (dirty[y] == 0 && !full)
            {
                y++;
                continue;
            }
            var first = y;
            while (y < rows && (full || dirty[y] != 0))
                y++;
            DrawBandBackgrounds(cells, cols, first, y, info.DefaultBackground, selectionColor, extend);
        }
        // Pass 2: draw glyphs and decorations for each dirty row after all dirty backgrounds
        // are in place.
        for (var y = 0; y < rows; y++)
        {
            if (dirty[y] == 0 && !full)
                continue;
            dirty[y] = 0;
            rowsDrawn++;
            DrawRowForeground(cells + y * cols, cols, y, info.DefaultBackground, selectionColor);
            AddRowRegion(y);
        }
        if (cursorShown && info.CursorVisible != 0 && info.CursorY < rows && info.CursorX < cols)
        {
            DrawCursor(cells + info.CursorY * cols + info.CursorX, info, focused);
            AddRowRegion(info.CursorY);
        }
        var endDrawStart = stats ? FrameStats.Now() : 0;
        var endDraw = _dc.EndDraw();
        if (endDraw == Vortice.Direct2D1.ResultCode.RecreateTarget)
        {
            RecoverShared(observedGeneration);
            return false;
        }
        endDraw.CheckError();

        var copyStart = stats ? FrameStats.Now() : 0;
        using (var backBuffer = GetBackBufferLocked())
            CopyToBackBuffer(backBuffer);
        if (stats)
            EndGpuTiming(gpuSlot);
        var presentStart = stats ? FrameStats.Now() : 0;
        var present = _swapChain.Present(1, PresentFlags.None);
        if (stats)
        {
            var presentEnd = FrameStats.Now();
            LastTimings = (rowsDrawn, FrameStats.Microseconds(recordStart, endDrawStart),
                FrameStats.Microseconds(endDrawStart, copyStart), FrameStats.Microseconds(copyStart, presentStart),
                FrameStats.Microseconds(presentStart, presentEnd));
        }
        FrameNumber++;
        if (present == Vortice.DXGI.ResultCode.DeviceRemoved
            || present == Vortice.DXGI.ResultCode.DeviceReset
            || present == Vortice.DXGI.ResultCode.DeviceHung)
        {
            RecoverShared(observedGeneration);
            return false;
        }
        present.CheckError();
        return true;
    }

    private static readonly Guid BackBufferIid = typeof(ID3D11Texture2D).GUID;

    /// <summary>Gets buffer 0 via IDXGISwapChain::GetBuffer (vtable slot 9), avoiding
    /// Vortice's reflection-based <c>GetBuffer&lt;T&gt;</c> path on every frame.</summary>
    private ID3D11Texture2D GetBackBufferLocked()
    {
        var swapChain = _swapChain!.NativePointer;
        var iid = BackBufferIid;
        IntPtr surface = IntPtr.Zero;
        var getBuffer = (delegate* unmanaged[Stdcall]<IntPtr, uint, Guid*, IntPtr*, int>)(*(IntPtr**)swapChain)[9];
        var hr = getBuffer(swapChain, 0, &iid, &surface);
        new SharpGen.Runtime.Result(hr).CheckError();
        return new ID3D11Texture2D(surface);
    }

    /// <summary>A drawn row's band, with a row of slack each side: glyphs that overhang their
    /// cell (italics, tall fallback fonts) draw into the neighbors on the canvas.</summary>
    private void AddRowRegion(int y) => _regions.Add((y - 1) * CellHeight, (y + 2) * CellHeight);

    /// <summary>Brings the back buffer up to date with the canvas: only the bands drawn since
    /// this buffer was last presented, or all of it after anything that touched the whole
    /// canvas. Copying the window-sized canvas every frame cost ~33 MB of bandwidth at 4K
    /// per surface even when one row changed.</summary>
    private void CopyToBackBuffer(ID3D11Texture2D backBuffer)
    {
        var bands = _regions.Take(_bufferHeight);
        if (bands is null)
        {
            s_context!.CopyResource(backBuffer, _canvas);
            return;
        }
        var width = Math.Min(_bufferWidth, Math.Max(PixelWidth, 1));
        foreach (var (top, bottom) in bands)
            s_context!.CopySubresourceRegion(backBuffer, 0, 0, (uint)top, 0, _canvas, 0, new Box(0, top, 0, width, bottom, 1));
    }

    /// <summary>The strip below the last row, which no row repaint covers. When extending,
    /// each column continues the last row's background and the corners follow the end cells.</summary>
    private void DrawBottomMargin(TerminalCell* row, int cols, int rows, uint defaultBackground, bool extend)
    {
        float top = rows * CellHeight, height = PixelHeight - top;
        if (height <= 0)
            return;
        SetBrush(Rgb(defaultBackground));
        _dc.FillRectangle(new Rect(0, top, PixelWidth, height), _brush);
        if (!extend)
            return;
        for (var x = 0; x < cols;)
        {
            if (MarginBackgroundOf(row[x]) is not { } bg) { x++; continue; }
            var start = x;
            while (x < cols && MarginBackgroundOf(row[x]) == bg)
                x++;
            float left = start == 0 ? 0 : OriginX + start * CellWidth;
            float right = x == cols ? PixelWidth : OriginX + x * CellWidth;
            SetBrush(Rgb(bg));
            _dc.FillRectangle(new Rect(left, top, right - left, height), _brush);
        }
    }

    /// <summary>This frame's cell backgrounds come from the background bitmap.</summary>
    private bool _bitmapBackgrounds;

    /// <summary>Draws the left/right margins and cell backgrounds for contiguous dirty rows
    /// [<paramref name="firstRow"/>, <paramref name="endRow"/>).</summary>
    private void DrawBandBackgrounds(TerminalCell* cells, int cols, int firstRow, int endRow,
        uint defaultBackground, uint selectionColor, bool extend)
    {
        float gridRight = OriginX + cols * CellWidth;
        if (OriginX > 0)
        {
            for (var y = firstRow; y < endRow;)
            {
                var bg = extend && cols > 0 && MarginBackgroundOf(cells[y * cols]) is { } leftBg ? leftBg : defaultBackground;
                var start = y++;
                while (y < endRow && (extend && cols > 0 && MarginBackgroundOf(cells[y * cols]) is { } nextBg ? nextBg : defaultBackground) == bg)
                    y++;
                SetBrush(Rgb(bg));
                _dc.FillRectangle(new Rect(0, start * CellHeight, OriginX, (y - start) * CellHeight), _brush);
            }
        }
        if (gridRight < PixelWidth)
        {
            for (var y = firstRow; y < endRow;)
            {
                var bg = extend && cols > 0 && MarginBackgroundOf(cells[y * cols + cols - 1]) is { } rightBg ? rightBg : defaultBackground;
                var start = y++;
                while (y < endRow && (extend && cols > 0 && MarginBackgroundOf(cells[y * cols + cols - 1]) is { } nextBg ? nextBg : defaultBackground) == bg)
                    y++;
                SetBrush(Rgb(bg));
                _dc.FillRectangle(new Rect(gridRight, start * CellHeight, PixelWidth - gridRight, (y - start) * CellHeight), _brush);
            }
        }

        if (_bitmapBackgrounds)
        {
            DrawBandBackground(cols, firstRow, endRow);
            return;
        }

        SetBrush(Rgb(defaultBackground));
        _dc.FillRectangle(new Rect(OriginX, firstRow * CellHeight, cols * CellWidth, (endRow - firstRow) * CellHeight), _brush);
        for (var y = firstRow; y < endRow; y++)
        {
            var row = cells + y * cols;
            float top = y * CellHeight;
            // Background runs: selection, then find matches, override the cell background.
            for (var x = 0; x < cols;)
            {
                if (BackgroundOf(row[x], selectionColor) is not { } bg) { x++; continue; }
                var start = x;
                while (x < cols && BackgroundOf(row[x], selectionColor) == bg)
                    x++;
                SetBrush(Rgb(bg));
                _dc.FillRectangle(new Rect(OriginX + start * CellWidth, top, (x - start) * CellWidth, CellHeight), _brush);
            }
        }
    }

    private void DrawRowForeground(TerminalCell* row, int cols, int y, uint defaultBackground, uint selectionColor)
    {
        float top = y * CellHeight;
        // Glyph runs: same face, style and color; every glyph advances whole cells.
        var baseline = top + _baseline;
        for (var x = 0; x < cols;)
        {
            ref var c = ref row[x];
            if (c.Codepoint is 0 or ' ' || c.Wide == TerminalCell.SpacerTail || (c.Flags & TerminalCell.Invisible) != 0)
            {
                x++;
                continue;
            }
            if (c.GraphemeLength > 1 || IsEmojiCell(c))
            {
                DrawCluster(x, y, c);
                x += c.Wide == TerminalCell.WideChar ? 2 : 1;
                continue;
            }
            var fg = ForegroundOf(c);
            var faint = (c.Flags & TerminalCell.Faint) != 0;
            if (BuiltinGlyphs.Covers(c.Codepoint))
            {
                DrawBuiltinGlyph(c.Codepoint, OriginX + x * CellWidth, top, fg,
                    BackgroundOf(c, selectionColor) ?? defaultBackground, faint ? 0.55f : 1f);
                x++;
                continue;
            }
            var style = StyleOf(c.Flags);
            var (face, _) = Lookup(c.Codepoint, style);
            var start = x;
            var n = 0;
            var shaped = false;
            var scannedTo = 0; // where the last ligature scan stopped: a new one may start there
            while (x < cols)
            {
                ref var d = ref row[x];
                if (d.Wide == TerminalCell.SpacerTail) { x++; continue; }
                if (d.Codepoint is 0 or ' ')
                {
                    if (n > 0) { _runAdvances[n - 1] += CellWidth; x++; continue; }
                    break;
                }
                if (!SameRun(d, fg, style, faint))
                    break;
                var (f, g) = Lookup(d.Codepoint, style);
                if (f != face || _isEmojiFace[f]) break;
                if (IsPunctuation(d.Codepoint) && x >= scannedTo && (x == start || x == scannedTo || !IsPunctuation(row[x - 1].Codepoint)))
                {
                    var cells = ShapeWordAt(row, cols, y, x, fg, style, faint, face, selectionColor, ref n, out var scanned);
                    scannedTo = x + scanned;
                    if (cells > 0)
                    {
                        shaped = true;
                        x += cells;
                        continue;
                    }
                }
                // A shaped word can hold more glyphs than cells, so the run can outgrow the row.
                EnsureRunCapacity(n + 1, keep: n);
                _runGlyphs[n] = g;
                _runAdvances[n] = d.Wide == TerminalCell.WideChar ? 2 * CellWidth : CellWidth;
                _runOffsets[n] = default;
                n++;
                x++;
            }
            if (n == 0) { x++; continue; }
            SetBrush(Rgb(fg, faint ? 0.55f : 1f));
            fixed (ushort* glyphs = _runGlyphs)
            fixed (float* advances = _runAdvances)
            fixed (GlyphOffset* offsets = _runOffsets)
                DrawRun(new Vector2(OriginX + start * CellWidth, baseline), style, face, glyphs, advances, shaped ? offsets : null, n);
        }
        DrawDecorations(row, cols, top, baseline);
    }

    /// <summary>Whether a cell continues a glyph run of this color and style.</summary>
    private bool SameRun(in TerminalCell d, uint fg, int style, bool faint) =>
        ForegroundOf(d) == fg && StyleOf(d.Flags) == style && ((d.Flags & TerminalCell.Faint) != 0) == faint
        && d.GraphemeLength <= 1 && (d.Flags & TerminalCell.Invisible) == 0 && !BuiltinGlyphs.Covers(d.Codepoint);

    private int _cursorRow = -1;
    private int _cursorColumn;

    /// <summary>When the run of punctuation starting at <paramref name="x"/> shapes into
    /// ligatures, appends its glyphs to the run and returns the cells it covers; 0 to draw it
    /// cell by cell. It stops at a change of background as well as of color or style, so a
    /// ligature never straddles two highlights. <paramref name="scanned"/> is how many cells
    /// the run covered (at least one), so the next run can start right after it.</summary>
    private int ShapeWordAt(TerminalCell* row, int cols, int y, int x, uint fg, int style, bool faint, int face,
        uint selectionColor, ref int n, out int scanned)
    {
        scanned = 1;
        var end = y == _cursorRow && _cursorColumn > x ? Math.Min(cols, _cursorColumn) : cols;
        if (y == _cursorRow && _cursorColumn == x)
            return 0;
        Span<char> text = stackalloc char[MaxShapedLength];
        var length = 0;
        var background = BackgroundOf(row[x], selectionColor);
        for (var i = x; i < end && length < MaxShapedLength; i++)
        {
            ref var d = ref row[i];
            if (d.Wide != TerminalCell.Narrow || !IsPunctuation(d.Codepoint) || !SameRun(d, fg, style, faint)
                || BackgroundOf(d, selectionColor) != background || Lookup(d.Codepoint, style).Face != face)
                break;
            text[length++] = (char)d.Codepoint;
        }
        scanned = Math.Max(1, length);
        if (length < 2 || ShapedWordFor(style, face, text[..length]) is not { } word)
            return 0;
        EnsureRunCapacity(n + word.Glyphs.Length, keep: n);
        word.Glyphs.CopyTo(_runGlyphs.AsSpan(n));
        word.Advances.CopyTo(_runAdvances.AsSpan(n));
        word.Offsets.CopyTo(_runOffsets.AsSpan(n));
        n += word.Glyphs.Length;
        return length;
    }

    /// <summary>Grows the run buffers to <paramref name="capacity"/>, keeping the first
    /// <paramref name="keep"/> entries.</summary>
    private void EnsureRunCapacity(int capacity, int keep)
    {
        if (_runGlyphs.Length >= capacity)
            return;
        capacity = Math.Max(capacity, _runGlyphs.Length * 2);
        var glyphs = new ushort[capacity];
        var advances = new float[capacity];
        var offsets = new GlyphOffset[capacity];
        _runGlyphs.AsSpan(0, keep).CopyTo(glyphs);
        _runAdvances.AsSpan(0, keep).CopyTo(advances);
        _runOffsets.AsSpan(0, keep).CopyTo(offsets);
        (_runGlyphs, _runAdvances, _runOffsets) = (glyphs, advances, offsets);
    }

    private const ushort DecorationFlags = TerminalCell.Underline | TerminalCell.Strike | TerminalCell.Overline;

    /// <summary>Underlines (single, double, curly, dotted, dashed; SGR 58 colors), overlines and
    /// strikethrough for every cell, blanks included (links and highlights underline spaces too),
    /// coalesced into horizontal spans of matching style and color.</summary>
    private void DrawDecorations(TerminalCell* row, int cols, float top, float baseline)
    {
        float thickness = Math.Max(1, (int)Math.Round(CellHeight / 16f));
        var underlineY = Math.Min(baseline + 2, top + CellHeight - 2 * thickness);

        // Pass 1: Underline spans.
        for (var x = 0; x < cols;)
        {
            ref var c = ref row[x];
            if ((c.Flags & TerminalCell.Underline) == 0 || c.Wide == TerminalCell.SpacerTail || (c.Flags & TerminalCell.Invisible) != 0)
            {
                x++;
                continue;
            }
            var style = c.UnderlineStyle <= 1 ? 1 : c.UnderlineStyle;
            var color = c.UnderlineColor == TerminalCell.DefaultUnderlineColor ? ForegroundOf(c) : c.UnderlineColor;
            var faint = (c.Flags & TerminalCell.Faint) != 0;
            var start = x;
            x += c.Wide == TerminalCell.WideChar ? 2 : 1;
            while (x < cols)
            {
                ref var d = ref row[x];
                if (d.Wide == TerminalCell.SpacerTail) { x++; continue; }
                if ((d.Flags & TerminalCell.Underline) == 0 || (d.Flags & TerminalCell.Invisible) != 0)
                    break;
                var dStyle = d.UnderlineStyle <= 1 ? 1 : d.UnderlineStyle;
                var dColor = d.UnderlineColor == TerminalCell.DefaultUnderlineColor ? ForegroundOf(d) : d.UnderlineColor;
                var dFaint = (d.Flags & TerminalCell.Faint) != 0;
                if (dStyle != style || dColor != color || dFaint != faint)
                    break;
                x += d.Wide == TerminalCell.WideChar ? 2 : 1;
            }
            var end = Math.Min(x, cols);
            float left = OriginX + start * CellWidth;
            float width = (end - start) * CellWidth;
            SetBrush(Rgb(color, faint ? 0.55f : 1f));
            switch (style)
            {
                case 2: // double
                    _dc.FillRectangle(new Rect(left, underlineY - thickness, width, thickness), _brush);
                    _dc.FillRectangle(new Rect(left, underlineY + thickness, width, thickness), _brush);
                    break;
                case 3: // curly: one wave per cell, continuous across the span
                {
                    var amplitude = Math.Max(1f, thickness);
                    var stepsPerCell = Math.Max(4, CellWidth / 2);
                    var steps = (end - start) * stepsPerCell;
                    var previous = new Vector2(left, underlineY);
                    for (var i = 1; i <= steps; i++)
                    {
                        var px = left + width * i / steps;
                        var phase = (px - OriginX) / CellWidth * 2 * MathF.PI;
                        var next = new Vector2(px, underlineY + amplitude * MathF.Sin(phase));
                        _dc.DrawLine(previous, next, _brush, thickness);
                        previous = next;
                    }
                    break;
                }
                case 4: // dotted
                    for (var col = start; col < end; col++)
                    {
                        float cellLeft = OriginX + col * CellWidth;
                        for (var dx = 0f; dx < CellWidth; dx += 2 * thickness)
                            _dc.FillRectangle(new Rect(cellLeft + dx, underlineY, thickness, thickness), _brush);
                    }
                    break;
                case 5: // dashed
                    var dash = Math.Max(2f, CellWidth / 2f);
                    for (var dx = 0f; dx < width; dx += CellWidth)
                        _dc.FillRectangle(new Rect(left + dx, underlineY, Math.Min(dash, width - dx), thickness), _brush);
                    break;
                default: // single
                    _dc.FillRectangle(new Rect(left, underlineY, width, thickness), _brush);
                    break;
            }
        }

        // Pass 2: Strikethrough and overline spans.
        const ushort LineMask = TerminalCell.Strike | TerminalCell.Overline;
        for (var x = 0; x < cols;)
        {
            ref var c = ref row[x];
            var lines = (ushort)(c.Flags & LineMask);
            if (lines == 0 || c.Wide == TerminalCell.SpacerTail || (c.Flags & TerminalCell.Invisible) != 0)
            {
                x++;
                continue;
            }
            var fg = ForegroundOf(c);
            var faint = (c.Flags & TerminalCell.Faint) != 0;
            var start = x;
            x += c.Wide == TerminalCell.WideChar ? 2 : 1;
            while (x < cols)
            {
                ref var d = ref row[x];
                if (d.Wide == TerminalCell.SpacerTail) { x++; continue; }
                if ((d.Flags & LineMask) != lines || (d.Flags & TerminalCell.Invisible) != 0
                    || ForegroundOf(d) != fg || ((d.Flags & TerminalCell.Faint) != 0) != faint)
                    break;
                x += d.Wide == TerminalCell.WideChar ? 2 : 1;
            }
            var end = Math.Min(x, cols);
            float left = OriginX + start * CellWidth;
            float width = (end - start) * CellWidth;
            SetBrush(Rgb(fg, faint ? 0.55f : 1f));
            if ((lines & TerminalCell.Strike) != 0)
                _dc.FillRectangle(new Rect(left, top + CellHeight / 2, width, thickness), _brush);
            if ((lines & TerminalCell.Overline) != 0)
                _dc.FillRectangle(new Rect(left, top, width, thickness), _brush);
        }
    }

    private static bool IsEmojiPresentation(uint codepoint) => codepoint is >= 0x1F000 and <= 0x1FAFF;

    private static uint? BackgroundOf(in TerminalCell c, uint selectionColor) =>
        (c.Flags & TerminalCell.Selected) != 0 ? selectionColor
        : (c.Flags & TerminalCell.MatchCurrent) != 0 ? CurrentMatchColor
        : (c.Flags & TerminalCell.Match) != 0 ? MatchColor
        : (c.Flags & TerminalCell.DefaultBackground) != 0 ? null
        : c.Background;

    /// <summary>The background a cell lends to the margin beside it: the app's own color only,
    /// so a selection or find match at the edge does not spill out of the grid.</summary>
    private static uint? MarginBackgroundOf(in TerminalCell c) =>
        (c.Flags & TerminalCell.DefaultBackground) != 0 ? null : c.Background;

    private bool IsEmojiCell(in TerminalCell c) =>
        _isEmojiFace[Lookup(c.Codepoint, StyleOf(c.Flags)).Face];

    private static int StyleOf(ushort flags) =>
        ((flags & TerminalCell.Bold) != 0 ? 1 : 0) | ((flags & TerminalCell.Italic) != 0 ? 2 : 0);

    /// <summary>Grapheme clusters and color emoji go through DirectWrite layout, centered on
    /// their cells, so shaping and color fonts work without a glyph-run path for them.</summary>
    private void DrawCluster(int x, int y, in TerminalCell c, uint? foregroundOverride = null)
    {
        var text = c.GraphemeLength > 1 ? GraphemeAt?.Invoke(x, y) : null;
        text ??= GraphemeText.Intern(c.Codepoint);
        var width = (c.Wide == TerminalCell.WideChar ? 2 : 1) * CellWidth;
        var foreground = foregroundOverride ?? ForegroundOf(c);
        SetBrush(Rgb(foreground));
        var emoji = IsEmojiPresentation(c.Codepoint) || text.Contains('\uFE0F')
            || _isEmojiFace[Lookup(c.Codepoint, StyleOf(c.Flags)).Face];
        float left = OriginX + x * CellWidth, top = y * CellHeight;
        if (emoji)
            DrawEmoji(text, width / CellWidth, foreground, new Vortice.RawRectF(left, top, left + width, top + CellHeight));
        else
            DrawCombiningCluster(text, width, new Vector2(left, top));
    }

    private void DrawCursor(TerminalCell* cell, in GhosttyFrameInfo info, bool focused)
    {
        float left = OriginX + info.CursorX * CellWidth, top = info.CursorY * CellHeight;
        var width = cell->Wide == TerminalCell.WideChar ? 2 * CellWidth : CellWidth;
        SetBrush(Rgb(info.CursorColor));
        if (!focused || info.CursorStyle == 3)
        {
            _dc.DrawRectangle(new Rect(left + 0.5f, top + 0.5f, width - 1, CellHeight - 1), _brush, 1);
            return;
        }
        switch (info.CursorStyle)
        {
            case 1:
                _dc.FillRectangle(new Rect(left, top, Math.Max(2, CellWidth / 8), CellHeight), _brush);
                return;
            case 2:
                _dc.FillRectangle(new Rect(left, top + CellHeight - 2, width, 2), _brush);
                return;
        }
        _dc.FillRectangle(new Rect(left, top, width, CellHeight), _brush);
        if (cell->Codepoint is 0 or ' ')
            return;
        // Re-draw the covered glyph in the background color so it stays readable.
        if (BuiltinGlyphs.Covers(cell->Codepoint))
        {
            DrawBuiltinGlyph(cell->Codepoint, left, top, info.DefaultBackground, info.CursorColor, 1f);
            return;
        }
        var style = StyleOf(cell->Flags);
        var (face, glyph) = Lookup(cell->Codepoint, style);
        if (_isEmojiFace[face] || cell->GraphemeLength > 1)
        {
            DrawCluster(info.CursorX, info.CursorY, *cell, info.DefaultBackground);
            return;
        }
        SetBrush(Rgb(info.DefaultBackground));
        float advance = width;
        DrawRun(new Vector2(left, top + _baseline), style, face, &glyph, &advance, null, 1);
    }

    private void DisposeFaces()
    {
        for (var i = 0; i < _faces.Length; i++)
        {
            if (_faces[i] is { } chain)
                foreach (var face in chain)
                    face.Dispose();
            _faces[i] = [];
        }
        _families.Clear();
        _isEmojiFace.Clear();
    }

    private void DisposeDeviceResources()
    {
        DisposeGpuQueries();
        ResetClusterCaches();
        ResetLigatures();
        DisposeBackgrounds();
        ReleaseSwapChain();
        DisposeFaces();
        DisposeGlyphGeometries();
        _emojiFormat?.Dispose();
        _emojiFormat = null;
        _clusterFormat?.Dispose();
        _clusterFormat = null;
        _symbolParams?.Dispose();
        _symbolParams = null;
        _glyphs.Clear();
        _emojiFace = -1;
        _symbolsFace = -1;
        _brush?.Dispose();
        _brush = null!;
        _dc?.Dispose();
        _dc = null!;
    }

    public void Dispose()
    {
        lock (DeviceGate)
            DisposeLocked();
    }

    private void DisposeLocked()
    {
        if (_disposed)
            return;
        _disposed = true;
        s_renderers.Remove(this);
        SwapChainChanged = null;
        DisposeDeviceResources();
        if (s_renderers.Count == 0)
            DisposeShared();
    }
}
