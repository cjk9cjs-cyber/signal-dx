using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace SignalDx.Controls;

public sealed class FrequencyPickEventArgs : EventArgs
{
    public required int Hz { get; init; }
    public required bool SetRx { get; init; }
    public required bool SetTx { get; init; }
    /// <summary>True only when the pointer clicked a callsign label, not while sliding the bars.</summary>
    public required bool SnapToDecode { get; init; }
    /// <summary>True for press and move. False on release, when the receive list should refresh once.</summary>
    public bool Dragging { get; init; }
}

/// <summary>Call-sign label styling on the waterfall; higher values draw first and win overlaps.</summary>
public enum CallSignTone
{
    Normal,
    Active,
    Wanted
}

/// <summary>Trace drawn in the spectrum plot above the waterfall.</summary>
public enum SpectrumTrace
{
    Current,
    Cumulative,
    LinearAverage
}

public sealed class WaterfallControl : FrameworkElement
{
    const double ScaleBarHeight = 26;
    const double MinWaterfallHeight = 120;
    const double MinPlotHeight = 48;
    const double MaxPlotHeight = 150;
    const int MinBitmapWidth = 800;
    const int MaxBitmapWidth = 2800;
    const int MinBitmapHeight = 320;
    const int MaxBitmapHeight = 640;
    /// <summary>dB above the quiet-floor before a pixel can leave the solid background (FT8/FT4).</summary>
    const float SignalGateDb = 10f;
    /// <summary>Lower gate so weak WSPR traces (−28 dB class) can still accumulate.</summary>
    const float WsprSignalGateDb = 4.5f;
    /// <summary>Frames a bin must stay hot before it is drawn. Noise peaks fail this; a real trace does not.</summary>
    const int TraceHold = 4;
    /// <summary>Horizontal time-mark period (15 FT8, 7.5 FT4, 120 WSPR-2).</summary>
    double _slotSeconds = 15;
    bool _wsprDisplay;

    WriteableBitmap _bitmap;
    int _width;
    int _height;
    byte[] _pixels;
    float[] _column;
    float[] _display;
    float[] _noiseScratch;
    byte[] _hold;
    double[] _prefix = [];
    float[][]? _avgPower;
    int _avgPos;
    int _avgFill;
    int _gain = 20;
    int _zero;
    bool _flatten;
    int _averageCount = 1;
    float _noiseFloor = -90;
    float _signalCeil = -25;
    float _plotFloor = -90;
    float _plotCeil = -30;
    bool _plotScaleInit;
    float[] _specRaw;
    float[] _specShown;
    double[] _specAcc;
    float[] _specSmooth;
    int _specCount;
    long _specSlot = -1;
    long _lastRowTicks;
    int _rowsPerSecond = 25;
    bool _showSpectrum = true;
    SpectrumTrace _spectrumMode = SpectrumTrace.Current;
    int _spectrumSmooth = 1;
    long? _lastSlotIndex;
    readonly List<(int AgeRows, DateTime SlotLocal)> _timeMarks = new();
    readonly List<CallSignMark> _callSigns = new();
    readonly List<(Rect Box, int Hz)> _callSignHits = new();
    const int MaxCallSignMarks = 400;
    static readonly Color CallSignTextColor = Color.FromRgb(0xE7, 0xEE, 0xF8);
    static readonly Color CallSignActiveColor = Color.FromRgb(0x1F, 0x7A, 0x3A);
    static readonly Color CallSignWantedColor = Color.FromRgb(0xC6, 0x28, 0x28);
    bool _showCallSigns = true;

    bool _dragging;
    bool _dragSetsTx;
    bool _dragMoved;
    Point _dragStart;
    /// <summary>Pixels of movement before a press is treated as a slide (no decode snap).</summary>
    const double DragSnapSlopPx = 4;
    int? _hoverHz;
    int? _previewHz;

    public static readonly DependencyProperty TxHzProperty =
        DependencyProperty.Register(nameof(TxHz), typeof(int), typeof(WaterfallControl),
            new FrameworkPropertyMetadata(1500, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty RxHzProperty =
        DependencyProperty.Register(nameof(RxHz), typeof(int), typeof(WaterfallControl),
            new FrameworkPropertyMetadata(1500, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty LockTxToRxProperty =
        DependencyProperty.Register(nameof(LockTxToRx), typeof(bool), typeof(WaterfallControl),
            new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ChannelWidthHzProperty =
        DependencyProperty.Register(nameof(ChannelWidthHz), typeof(double), typeof(WaterfallControl),
            new FrameworkPropertyMetadata(50.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty PaletteKindProperty =
        DependencyProperty.Register(nameof(PaletteKind), typeof(WaterfallPaletteKind), typeof(WaterfallControl),
            new FrameworkPropertyMetadata(WaterfallPaletteKind.Classic, OnPaletteChanged));

    public WaterfallControl()
    {
        _width = 1920;
        _height = 480;
        _bitmap = CreateBitmap(_width, _height);
        _pixels = new byte[_width * _height * 4];
        _column = new float[_width];
        _display = new float[_width];
        _noiseScratch = new float[_width];
        _hold = new byte[_width];
        _specRaw = new float[_width];
        _specShown = new float[_width];
        _specSmooth = new float[_width];
        _specAcc = new double[_width];
        FillBackground();

        Focusable = true;
        Cursor = Cursors.Cross;
        // High quality scaling so a trace that is a few pixels off the bitmap grid
        // doesn't stair-step. Empty pixels stay the solid background color.
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.HighQuality);
        RenderOptions.SetEdgeMode(this, EdgeMode.Aliased);
        ToolTip = "Left-click: set Rx (+ Tx if locked)\nRight-click / Shift+click: set Tx only\nDrag to slide anywhere (1 Hz)\nClick a callsign to select that station";
        SizeChanged += (_, _) => EnsureBitmapMatchesLayout();
        Loaded += (_, _) =>
        {
            EnsureBitmapMatchesLayout();
            ThemeService.Changed -= OnThemeChanged;
            ThemeService.Changed += OnThemeChanged;
        };
        Unloaded += (_, _) => ThemeService.Changed -= OnThemeChanged;
    }

    void OnThemeChanged() => InvalidateVisual();

    static Color ThemeColor(string key, Color fallback) => ThemeService.ColorOf(key, fallback);

    static SolidColorBrush ThemeBrush(string key, Color fallback) => new(ThemeColor(key, fallback));

    static Color RxMarkerColor => ThemeService.IsLight
        ? Color.FromRgb(0x0C, 0x6F, 0x8A)
        : Color.FromRgb(0x3F, 0xC0, 0xE0);

    static Color TxMarkerColor => ThemeService.IsLight
        ? Color.FromRgb(0xB8, 0x4A, 0x16)
        : Color.FromRgb(0xE0, 0x6C, 0x3F);

    static WriteableBitmap CreateBitmap(int w, int h) =>
        new(w, h, 96, 96, PixelFormats.Bgra32, null);

    static void OnPaletteChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is WaterfallControl wf)
            wf.FillBackground();
    }

    public event EventHandler<FrequencyPickEventArgs>? FrequencyPicked;

    public int TxHz
    {
        get => (int)GetValue(TxHzProperty);
        set => SetValue(TxHzProperty, value);
    }

    public int RxHz
    {
        get => (int)GetValue(RxHzProperty);
        set => SetValue(RxHzProperty, value);
    }

    public bool LockTxToRx
    {
        get => (bool)GetValue(LockTxToRxProperty);
        set => SetValue(LockTxToRxProperty, value);
    }

    public double ChannelWidthHz
    {
        get => (double)GetValue(ChannelWidthHzProperty);
        set => SetValue(ChannelWidthHzProperty, value);
    }

    public WaterfallPaletteKind PaletteKind
    {
        get => (WaterfallPaletteKind)GetValue(PaletteKindProperty);
        set => SetValue(PaletteKindProperty, value);
    }

    public int SampleRate { get; set; } = 48000;
    public int FftSize { get; set; } = 4096;
    public double MinHz { get; set; } = 200;
    public double MaxHz { get; set; } = 3000;
    /// <summary>Hz grid for pointer picks. 1 = continuous 1 Hz; ≤0 disables grid snap.</summary>
    public double SnapHz { get; set; } = 1;

    public double SlotSeconds
    {
        get => _slotSeconds;
        set => _slotSeconds = Math.Max(0.5, value);
    }

    /// <summary>WSPR-2 display: interpolated narrow band, soft traces, 2-min marks.</summary>
    public bool WsprDisplayMode
    {
        get => _wsprDisplay;
        set
        {
            if (_wsprDisplay == value) return;
            _wsprDisplay = value;
            ToolTip = value
                ? "WSPR-2 passband (1400–1600 Hz)\nLeft-click: set Tx/Rx\nRight-click / Shift: Tx only"
                : "Left-click: set Rx (+ Tx if locked)\nRight-click / Shift+click: set Tx only\nDrag to slide anywhere (1 Hz)\nClick a callsign to select that station";
        }
    }

    /// <summary>WSJT-X Gain, 0–80. Higher brightens traces. 40 stays in the palette; 80 can reach white.</summary>
    public int Gain
    {
        get => _gain;
        set => _gain = Math.Clamp(value, 0, 80);
    }

    /// <summary>WSJT-X Zero, 0–30 dB above the noise gate. Higher hides weaker traces.</summary>
    public int Zero
    {
        get => _zero;
        set => _zero = Math.Clamp(value, 0, 30);
    }

    /// <summary>WSJT-X Flatten. Pulls a tilted or humped noise floor flat.</summary>
    public bool Flatten
    {
        get => _flatten;
        set => _flatten = value;
    }

    /// <summary>WSJT-X N Avg. 1 draws every spectrum; higher values smooth traces.</summary>
    public int AverageCount
    {
        get => _averageCount;
        set
        {
            int v = Math.Clamp(value, 1, 8);
            if (v == _averageCount) return;
            _averageCount = v;
            _avgPower = null;
            _avgFill = 0;
            _avgPos = 0;
        }
    }

    /// <summary>Waterfall scroll speed in rows per second. Spectra between rows still feed the plot and averaging.</summary>
    public int RowsPerSecond
    {
        get => _rowsPerSecond;
        set => _rowsPerSecond = Math.Clamp(value, 1, 25);
    }

    /// <summary>Spectrum plot above the waterfall (WSJT-X Wide Graph spectrum).</summary>
    public bool ShowSpectrum
    {
        get => _showSpectrum;
        set
        {
            if (_showSpectrum == value) return;
            _showSpectrum = value;
            EnsureBitmapMatchesLayout();
            InvalidateVisual();
        }
    }

    public SpectrumTrace SpectrumMode
    {
        get => _spectrumMode;
        set
        {
            if (_spectrumMode == value) return;
            _spectrumMode = value;
            _specCount = 0;
            Array.Clear(_specAcc);
            InvalidateVisual();
        }
    }

    /// <summary>Spectrum plot smoothing, 1 = off.</summary>
    public int SpectrumSmooth
    {
        get => _spectrumSmooth;
        set => _spectrumSmooth = Math.Clamp(value, 1, 9);
    }

    public bool ShowCallSigns
    {
        get => _showCallSigns;
        set
        {
            if (_showCallSigns == value) return;
            _showCallSigns = value;
            if (!value) _callSigns.Clear();
            InvalidateVisual();
        }
    }

    float ActiveGateDb => _wsprDisplay ? WsprSignalGateDb : SignalGateDb;

    /// <summary>Clear history and AGC when switching modes / bands.</summary>
    public void ResetDisplay()
    {
        _noiseFloor = -90;
        _signalCeil = -25;
        _plotScaleInit = false;
        FillBackground(resetTimeMarks: true);
    }

    public void PushSpectrum(IReadOnlyList<float> magnitudesDb)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => PushSpectrum(magnitudesDb), DispatcherPriority.Render);
            return;
        }

        EnsureBitmapMatchesLayout();
        MapColumn(magnitudesDb);
        BuildDisplayColumn();

        var now = DateTime.Now;
        UpdateSpectrumPlot(SlotIndex(now));

        long rowInterval = TimeSpan.TicksPerSecond / Math.Max(1, _rowsPerSecond);
        // Allow a little jitter so 25 rows/s is not throttled to 20 by the 40 ms timer.
        if (_lastRowTicks != 0 && now.Ticks - _lastRowTicks < rowInterval - TimeSpan.TicksPerMillisecond * 8)
        {
            InvalidateVisual();
            return;
        }
        _lastRowTicks = now.Ticks;

        long slot = SlotIndex(now);
        bool slotBoundary = _lastSlotIndex is long prev && prev != slot;
        _lastSlotIndex = slot;
        AgeTimeMarks();

        ScrollUp();
        WriteColumn(_height - 1, _display);
        if (slotBoundary)
        {
            var aligned = AlignToSlot(now);
            // WSPR slots are already 2 minutes — every mark is a major boundary.
            bool major = _wsprDisplay || IsMinuteBoundary(aligned);
            PaintTimeLine(_height - 1, major);
            _timeMarks.Add((0, aligned));
        }

        _bitmap.WritePixels(new Int32Rect(0, 0, _width, _height), _pixels, _width * 4, 0);
        InvalidateVisual();
    }

    long SlotTicks =>
        Math.Max(1, (long)Math.Round(_slotSeconds * TimeSpan.TicksPerSecond));

    long SlotIndex(DateTime local) =>
        local.Ticks / SlotTicks;

    /// <summary>Record a decoded call at its audio frequency for the slot it was heard in.</summary>
    public void AddCallSign(string call, int hz, DateTime slotUtc, CallSignTone tone)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => AddCallSign(call, hz, slotUtc, tone), DispatcherPriority.Render);
            return;
        }
        if (!_showCallSigns || _wsprDisplay || string.IsNullOrWhiteSpace(call)) return;

        DateTime slotLocal = AlignToSlot(slotUtc.ToLocalTime());
        string text = call.Trim().ToUpperInvariant();
        if (_callSigns.Any(c => c.SlotLocal == slotLocal && c.Call == text)) return;

        _callSigns.Add(new CallSignMark
        {
            Call = text,
            Hz = hz,
            SlotLocal = slotLocal,
            Tone = tone
        });
        if (_callSigns.Count > MaxCallSignMarks)
            _callSigns.RemoveAt(0);
        InvalidateVisual();
    }

    DateTime AlignToSlot(DateTime local)
    {
        long ticks = SlotTicks;
        long aligned = local.Ticks - (local.Ticks % ticks);
        return new DateTime(aligned, local.Kind);
    }

    static bool IsMinuteBoundary(DateTime slotLocal) => slotLocal.Second == 0;

    void AgeTimeMarks()
    {
        for (int i = _timeMarks.Count - 1; i >= 0; i--)
        {
            var (age, stamp) = _timeMarks[i];
            age++;
            if (age >= _height)
                _timeMarks.RemoveAt(i);
            else
                _timeMarks[i] = (age, stamp);
        }
    }

    void ClearTimeMarks()
    {
        _timeMarks.Clear();
        _callSigns.Clear();
        _lastSlotIndex = null;
    }

    void PaintTimeLine(int y, bool minute)
    {
        // Dim gray for :15/:30/:45; brighter for :00 so minute ticks stand out.
        byte r = minute ? (byte)0xC8 : (byte)0x7A;
        byte g = minute ? (byte)0xD4 : (byte)0x8C;
        byte b = minute ? (byte)0xE8 : (byte)0xA0;
        int row = y * _width * 4;
        for (int x = 0; x < _width; x++)
        {
            int i = row + x * 4;
            // Lighten toward the marker so strong traces still peek through a bit.
            _pixels[i] = (byte)Math.Min(255, (_pixels[i] * 2 + b * 3) / 5);
            _pixels[i + 1] = (byte)Math.Min(255, (_pixels[i + 1] * 2 + g * 3) / 5);
            _pixels[i + 2] = (byte)Math.Min(255, (_pixels[i + 2] * 2 + r * 3) / 5);
            _pixels[i + 3] = 255;
        }
    }

    void EnsureBitmapMatchesLayout()
    {
        if (ActualWidth < 32 || ActualHeight < 32) return;

        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        // Match on-screen pixels 1:1 so the solid background doesn't get stretched into blocks.
        int wantW = (int)Math.Clamp(Math.Round(ActualWidth * dpi), MinBitmapWidth, MaxBitmapWidth);
        int wantH = (int)Math.Clamp(Math.Round(Math.Max(WaterfallHeight, 180) * dpi), MinBitmapHeight, MaxBitmapHeight);
        if ((wantW & 1) != 0) wantW++;
        if ((wantH & 1) != 0) wantH++;

        if (wantW == _width && wantH == _height) return;

        var oldPixels = _pixels;
        int oldW = _width;
        int oldH = _height;

        _width = wantW;
        _height = wantH;
        _bitmap = CreateBitmap(_width, _height);
        _pixels = new byte[_width * _height * 4];
        _column = new float[_width];
        _display = new float[_width];
        _noiseScratch = new float[_width];
        _hold = new byte[_width];
        _specRaw = new float[_width];
        _specShown = new float[_width];
        _specSmooth = new float[_width];
        _specAcc = new double[_width];
        _specCount = 0;
        FillBackground(resetTimeMarks: false);

        // Preserve as much history as possible when resizing.
        int copyH = Math.Min(oldH, _height);
        int copyW = Math.Min(oldW, _width);
        for (int y = 0; y < copyH; y++)
        {
            int srcY = oldH - copyH + y;
            int dstY = _height - copyH + y;
            Buffer.BlockCopy(
                oldPixels, (srcY * oldW) * 4,
                _pixels, (dstY * _width) * 4,
                copyW * 4);
        }
        // Drop marks that scrolled off the shorter bitmap.
        for (int i = _timeMarks.Count - 1; i >= 0; i--)
        {
            if (_timeMarks[i].AgeRows >= _height)
                _timeMarks.RemoveAt(i);
        }
        _bitmap.WritePixels(new Int32Rect(0, 0, _width, _height), _pixels, _width * 4, 0);
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        Focus();
        CaptureMouse();
        BeginDrag(e.GetPosition(this), setsTx: (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift);
        ApplyPointer(_dragStart, setRx: !_dragSetsTx, setTx: _dragSetsTx || LockTxToRx, snap: false, dragging: true);
        e.Handled = true;
        base.OnMouseLeftButtonDown(e);
    }

    protected override void OnMouseRightButtonDown(MouseButtonEventArgs e)
    {
        Focus();
        CaptureMouse();
        BeginDrag(e.GetPosition(this), setsTx: true);
        ApplyPointer(_dragStart, setRx: false, setTx: true, snap: false, dragging: true);
        e.Handled = true;
        base.OnMouseRightButtonDown(e);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var pos = e.GetPosition(this);
        _hoverHz = XToHz(pos.X);

        if (_dragging && e.LeftButton == MouseButtonState.Pressed)
        {
            NoteDragMove(pos);
            ApplyPointer(pos, setRx: !_dragSetsTx, setTx: _dragSetsTx || LockTxToRx, snap: false, dragging: true);
        }
        else if (_dragging && e.RightButton == MouseButtonState.Pressed)
        {
            NoteDragMove(pos);
            ApplyPointer(pos, setRx: false, setTx: true, snap: false, dragging: true);
        }
        else
        {
            _previewHz = _hoverHz;
            InvalidateVisual();
        }

        base.OnMouseMove(e);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (_dragging)
        {
            // A slide stays on the Hz under the pointer. Only a click on a callsign label selects that station.
            var pos = e.GetPosition(this);
            int callHz = 0;
            bool select = !_dragMoved && TryHitCallSign(pos, out callHz);
            ApplyPointer(pos, setRx: !_dragSetsTx, setTx: _dragSetsTx || LockTxToRx,
                snap: select, dragging: false, hzOverride: select ? callHz : null);
            EndDrag();
            e.Handled = true;
        }
        base.OnMouseLeftButtonUp(e);
    }

    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
    {
        if (_dragging)
        {
            var pos = e.GetPosition(this);
            int callHz = 0;
            bool select = !_dragMoved && TryHitCallSign(pos, out callHz);
            ApplyPointer(pos, setRx: false, setTx: true,
                snap: select, dragging: false, hzOverride: select ? callHz : null);
            EndDrag();
            e.Handled = true;
        }
        base.OnMouseRightButtonUp(e);
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        if (!_dragging)
        {
            _hoverHz = null;
            _previewHz = null;
            InvalidateVisual();
        }
        base.OnMouseLeave(e);
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        if (_dragging)
        {
            ApplyPointer(e.GetPosition(this),
                setRx: !_dragSetsTx, setTx: _dragSetsTx || LockTxToRx,
                snap: false, dragging: false);
        }
        EndDrag();
        base.OnLostMouseCapture(e);
    }

    void BeginDrag(Point start, bool setsTx)
    {
        _dragging = true;
        _dragSetsTx = setsTx;
        _dragMoved = false;
        _dragStart = start;
    }

    void NoteDragMove(Point pos)
    {
        if (_dragMoved) return;
        double dx = pos.X - _dragStart.X;
        double dy = pos.Y - _dragStart.Y;
        if ((dx * dx) + (dy * dy) >= DragSnapSlopPx * DragSnapSlopPx)
            _dragMoved = true;
    }

    void EndDrag()
    {
        _dragging = false;
        _dragMoved = false;
        if (IsMouseCaptured)
            ReleaseMouseCapture();
    }

    void ApplyPointer(Point pos, bool setRx, bool setTx, bool snap, bool dragging, int? hzOverride = null)
    {
        int hz = hzOverride ?? Snap(XToHz(pos.X));
        _previewHz = hz;
        FrequencyPicked?.Invoke(this, new FrequencyPickEventArgs
        {
            Hz = hz,
            SetRx = setRx,
            SetTx = setTx,
            SnapToDecode = snap,
            Dragging = dragging
        });
        InvalidateVisual();
    }

    /// <summary>Callsign labels are drawn in waterfall space, below the spectrum plot.</summary>
    bool TryHitCallSign(Point controlPos, out int hz)
    {
        hz = 0;
        var p = new Point(controlPos.X, controlPos.Y - PlotHeight);
        for (int i = _callSignHits.Count - 1; i >= 0; i--)
        {
            if (!_callSignHits[i].Box.Contains(p)) continue;
            hz = _callSignHits[i].Hz;
            return true;
        }
        return false;
    }

    double PlotHeight
    {
        get
        {
            if (!_showSpectrum) return 0;
            double room = ActualHeight - ScaleBarHeight - MinWaterfallHeight;
            if (room < MinPlotHeight) return 0;
            return Math.Min(room, Math.Clamp(ActualHeight * 0.22, MinPlotHeight, MaxPlotHeight));
        }
    }

    double WaterfallHeight => Math.Max(1, ActualHeight - ScaleBarHeight - PlotHeight);

    int XToHz(double x)
    {
        if (ActualWidth <= 0) return RxHz;
        double t = Math.Clamp(x / ActualWidth, 0, 1);
        return (int)Math.Round(MinHz + t * (MaxHz - MinHz));
    }

    double HzToX(double hz)
    {
        double span = MaxHz - MinHz;
        if (span <= 0 || ActualWidth <= 0) return 0;
        return (hz - MinHz) / span * ActualWidth;
    }

    int Snap(int hz)
    {
        if (SnapHz <= 0) return Math.Clamp(hz, (int)MinHz, (int)MaxHz);
        double snapped = Math.Round(hz / SnapHz) * SnapHz;
        return (int)Math.Clamp(Math.Round(snapped), MinHz, MaxHz);
    }

    protected override void OnRender(DrawingContext dc)
    {
        double plotH = PlotHeight;
        if (plotH > 0)
            DrawSpectrumPlot(dc, plotH);

        dc.PushTransform(new TranslateTransform(0, plotH));
        RenderWaterfall(dc);
        dc.Pop();
    }

    void DrawSpectrumPlot(DrawingContext dc, double plotH)
    {
        double w = ActualWidth;
        if (w <= 0 || _width < 2) return;

        dc.DrawRectangle(ThemeBrush("PlotBgBrush", Color.FromRgb(0x08, 0x10, 0x1C)), null, new Rect(0, 0, w, plotH));
        dc.DrawLine(new Pen(ThemeBrush("BorderBrush", Color.FromRgb(0x1E, 0x2C, 0x44)), 1),
            new Point(0, plotH - 0.5), new Point(w, plotH - 0.5));

        double span = MaxHz - MinHz;
        if (span <= 0) return;

        var gridPen = new Pen(new SolidColorBrush(Color.FromArgb(60, 0x6F, 0x86, 0xA8)), 1);
        gridPen.Freeze();
        int gridStep = _wsprDisplay || span <= 400 ? 20 : 100;
        for (int hz = (int)Math.Ceiling(MinHz / gridStep) * gridStep; hz <= MaxHz; hz += gridStep)
        {
            double gx = HzToX(hz);
            dc.DrawLine(gridPen, new Point(gx, 0), new Point(gx, plotH));
        }
        for (int i = 1; i < 4; i++)
        {
            double gy = plotH * i / 4.0;
            dc.DrawLine(gridPen, new Point(0, gy), new Point(w, gy));
        }

        const double pad = 4;
        float bottom = _plotFloor - 3f;
        float top = Math.Max(_plotCeil + 3f, bottom + 20f);
        double usable = Math.Max(1, plotH - pad * 2);

        double Y(float db)
        {
            double t = Math.Clamp((db - bottom) / (top - bottom), 0, 1);
            return plotH - pad - t * usable;
        }

        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            ctx.BeginFigure(new Point(0, plotH - pad), true, true);
            for (int x = 0; x < _width; x++)
                ctx.LineTo(new Point(x * w / (_width - 1), Y(_specSmooth[x])), true, false);
            ctx.LineTo(new Point(w, plotH - pad), true, false);
        }
        geo.Freeze();

        var lineGeo = new StreamGeometry();
        using (var ctx = lineGeo.Open())
        {
            ctx.BeginFigure(new Point(0, Y(_specSmooth[0])), false, false);
            for (int x = 1; x < _width; x++)
                ctx.LineTo(new Point(x * w / (_width - 1), Y(_specSmooth[x])), true, false);
        }
        lineGeo.Freeze();

        var fill = new SolidColorBrush(Color.FromArgb(46, 0x3F, 0xC0, 0xE0));
        fill.Freeze();
        var linePen = new Pen(new SolidColorBrush(Color.FromRgb(0x7F, 0xD8, 0xF0)), 1.1);
        linePen.Freeze();
        dc.DrawGeometry(fill, null, geo);
        dc.DrawGeometry(null, linePen, lineGeo);

        var rxPen = new Pen(new SolidColorBrush(RxMarkerColor), 1.4);
        dc.DrawLine(rxPen, new Point(HzToX(RxHz), 0), new Point(HzToX(RxHz), plotH));
        if (!LockTxToRx || Math.Abs(TxHz - RxHz) > 1)
        {
            var txPen = new Pen(new SolidColorBrush(TxMarkerColor), 1.4);
            dc.DrawLine(txPen, new Point(HzToX(TxHz), 0), new Point(HzToX(TxHz), plotH));
        }

        string modeText = _spectrumMode switch
        {
            SpectrumTrace.Cumulative => "Cumulative",
            SpectrumTrace.LinearAverage => "Linear Avg",
            _ => "Current"
        };
        var ft = new FormattedText(
            $"SPECTRUM — {modeText}",
            System.Globalization.CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            new Typeface("Cascadia Mono"),
            10,
            ThemeBrush("ScaleMutedBrush", Color.FromRgb(0x6F, 0x86, 0xA8)),
            VisualTreeHelper.GetDpi(this).PixelsPerDip);
        dc.DrawText(ft, new Point(Math.Max(6, w - ft.Width - 8), 3));
    }

    void RenderWaterfall(DrawingContext dc)
    {
        double wfH = WaterfallHeight;
        // Draw onto a solid backdrop so empty/noise areas never show through as checker/pixel dirt.
        var bg = WaterfallPalette.Background(PaletteKind);
        dc.DrawRectangle(new SolidColorBrush(bg), null, new Rect(0, 0, ActualWidth, wfH));
        dc.DrawImage(_bitmap, new Rect(0, 0, ActualWidth, wfH));
        DrawTimeMarkLabels(dc, wfH);
        DrawCallSigns(dc, wfH);

        double span = MaxHz - MinHz;
        if (span <= 0 || ActualWidth <= 0) return;

        Color rx = RxMarkerColor;
        Color tx = TxMarkerColor;
        DrawChannel(dc, RxHz, Color.FromArgb(55, rx.R, rx.G, rx.B), rx, "RX", wfH);
        if (!LockTxToRx || Math.Abs(TxHz - RxHz) > 1)
            DrawChannel(dc, TxHz, Color.FromArgb(45, tx.R, tx.G, tx.B), tx, "TX", wfH);
        else
            DrawCenterLine(dc, TxHz, new Pen(new SolidColorBrush(tx), 1.2), wfH);

        if (_previewHz is int preview && (!_dragging || preview != RxHz))
        {
            double x = HzToX(preview);
            var hoverPen = new Pen(new SolidColorBrush(Color.FromArgb(180, 0xF0, 0xC1, 0x4A)), 1)
            {
                DashStyle = DashStyles.Dot
            };
            dc.DrawLine(hoverPen, new Point(x, 0), new Point(x, wfH));

            var label = FormatHz(preview);
            var ft = new FormattedText(
                label,
                System.Globalization.CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                new Typeface("Cascadia Mono"),
                11,
                new SolidColorBrush(Color.FromRgb(0xF0, 0xC1, 0x4A)),
                VisualTreeHelper.GetDpi(this).PixelsPerDip);
            double lx = Math.Clamp(x + 6, 0, Math.Max(0, ActualWidth - ft.Width - 4));
            dc.DrawText(ft, new Point(lx, 4));
        }

        DrawFrequencyScaleBar(dc);
    }

    void DrawTimeMarkLabels(DrawingContext dc, double wfH)
    {
        if (_timeMarks.Count == 0 || _height <= 1 || ActualWidth <= 0) return;

        double dip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var brush = new SolidColorBrush(Color.FromArgb(210, 0xD0, 0xDC, 0xEC));
        brush.Freeze();
        var minuteBrush = new SolidColorBrush(Color.FromArgb(230, 0xF0, 0xF4, 0xFA));
        minuteBrush.Freeze();
        var shadow = new SolidColorBrush(Color.FromArgb(160, 0x05, 0x08, 0x10));
        shadow.Freeze();

        foreach (var (ageRows, stamp) in _timeMarks)
        {
            int bitmapY = _height - 1 - ageRows;
            if (bitmapY < 0 || bitmapY >= _height) continue;

            double y = (bitmapY + 0.5) / _height * wfH;
            bool minute = _wsprDisplay || IsMinuteBoundary(stamp);
            // WSPR 2-minute marks: HH:mm is enough; FT8 keeps seconds.
            string text = _wsprDisplay ? stamp.ToString("HH:mm") : stamp.ToString("HH:mm:ss");
            var ft = new FormattedText(
                text,
                System.Globalization.CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                new Typeface("Cascadia Mono"),
                minute ? 11 : 10,
                minute ? minuteBrush : brush,
                dip);

            double ty = Math.Clamp(y - ft.Height - 1, 1, Math.Max(1, wfH - ft.Height - 1));
            // Soft backdrop so labels stay readable over bright traces.
            dc.DrawRectangle(shadow, null, new Rect(3, ty - 1, ft.Width + 6, ft.Height + 2));
            dc.DrawText(ft, new Point(6, ty));
        }
    }

    /// <summary>
    /// Call signs pinned along the bottom edge at their audio frequency. Only the two most recent
    /// decode slots are shown; the older one is dimmed.
    /// </summary>
    void DrawCallSigns(DrawingContext dc, double wfH)
    {
        if (!_showCallSigns || _callSigns.Count == 0 || ActualWidth <= 0 || wfH < 20)
        {
            _callSignHits.Clear();
            return;
        }

        var recentSlots = _callSigns
            .Select(m => m.SlotLocal)
            .Distinct()
            .OrderByDescending(s => s)
            .Take(2)
            .ToList();
        if (recentSlots.Count == 0)
        {
            _callSignHits.Clear();
            return;
        }

        double dip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var placed = new List<Rect>();
        _callSignHits.Clear();
        var visible = _callSigns
            .Where(m => recentSlots.Contains(m.SlotLocal))
            .OrderByDescending(m => m.Tone)
            .ThenByDescending(m => m.SlotLocal);

        foreach (var mark in visible)
        {
            byte alpha = recentSlots[0] == mark.SlotLocal ? (byte)255 : (byte)150;
            Color textColor = mark.Tone == CallSignTone.Normal ? CallSignTextColor : Colors.White;
            var textBrush = new SolidColorBrush(Color.FromArgb(alpha, textColor.R, textColor.G, textColor.B));
            textBrush.Freeze();
            var ft = new FormattedText(
                mark.Call,
                System.Globalization.CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                new Typeface("Cascadia Mono"),
                11,
                textBrush,
                dip);

            double lx = Math.Clamp(HzToX(mark.Hz) - ft.Width / 2, 2, Math.Max(2, ActualWidth - ft.Width - 2));
            double ly = wfH - ft.Height - 4;
            var box = new Rect(lx - 3, ly - 1, ft.Width + 6, ft.Height + 2);
            if (placed.Any(r => r.IntersectsWith(box))) continue;
            placed.Add(box);
            _callSignHits.Add((box, mark.Hz));

            var boxBrush = mark.Tone switch
            {
                CallSignTone.Wanted => new SolidColorBrush(Color.FromArgb(alpha, CallSignWantedColor.R, CallSignWantedColor.G, CallSignWantedColor.B)),
                CallSignTone.Active => new SolidColorBrush(Color.FromArgb(alpha, CallSignActiveColor.R, CallSignActiveColor.G, CallSignActiveColor.B)),
                _ => new SolidColorBrush(Color.FromArgb((byte)(alpha * 160 / 255), 0x05, 0x08, 0x10))
            };
            boxBrush.Freeze();
            dc.DrawRectangle(boxBrush, null, box);
            dc.DrawText(ft, new Point(lx, ly));
        }
    }

    void DrawFrequencyScaleBar(DrawingContext dc)
    {
        double y0 = WaterfallHeight;
        double h = ScaleBarHeight;
        if (h < 4 || ActualWidth <= 0) return;

        dc.DrawRectangle(ThemeBrush("ScaleBgBrush", Color.FromRgb(0x0A, 0x12, 0x20)), null,
            new Rect(0, y0, ActualWidth, h));
        dc.DrawLine(new Pen(ThemeBrush("BorderBrush", Color.FromRgb(0x1E, 0x2C, 0x44)), 1),
            new Point(0, y0), new Point(ActualWidth, y0));

        Color muted = ThemeColor("ScaleMutedBrush", Color.FromRgb(0x6F, 0x86, 0xA8));
        var minorPen = new Pen(new SolidColorBrush(Color.FromArgb(140, muted.R, muted.G, muted.B)), 1);
        var majorPen = new Pen(ThemeBrush("ScaleTickBrush", Color.FromRgb(0xC8, 0xD6, 0xE8)), 1.2);
        double dip = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        // WSPR ~200 Hz span → 20 Hz minors / 100 Hz majors; FT8 keeps 100 / 500.
        double spanHz = Math.Max(1, MaxHz - MinHz);
        int minorStep = _wsprDisplay || spanHz <= 400 ? 20 : 100;
        int majorStep = _wsprDisplay || spanHz <= 400 ? 100 : 500;
        int min = (int)Math.Ceiling(MinHz / minorStep) * minorStep;
        int max = (int)Math.Floor(MaxHz / minorStep) * minorStep;
        for (int hz = min; hz <= max; hz += minorStep)
        {
            double x = HzToX(hz);
            bool major = hz % majorStep == 0;
            double tickTop = major ? y0 + 2 : y0 + 10;
            dc.DrawLine(major ? majorPen : minorPen, new Point(x, tickTop), new Point(x, y0 + h - 2));

            if (!major) continue;

            string label = _wsprDisplay
                ? $"{hz}"
                : hz >= 1000 ? $"{hz / 1000.0:0.###}k" : $"{hz}";
            var ft = new FormattedText(
                label,
                System.Globalization.CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                new Typeface("Cascadia Mono"),
                11,
                ThemeBrush("TextBrush", Color.FromRgb(0xE7, 0xEE, 0xF8)),
                dip);
            double lx = Math.Clamp(x - ft.Width / 2, 2, Math.Max(2, ActualWidth - ft.Width - 2));
            dc.DrawText(ft, new Point(lx, y0 + 3));
        }

        double rxX = HzToX(RxHz);
        var rxBrush = new SolidColorBrush(RxMarkerColor);
        var rxGeo = new StreamGeometry();
        using (var ctx = rxGeo.Open())
        {
            ctx.BeginFigure(new Point(rxX, y0 + 1), true, true);
            ctx.LineTo(new Point(rxX - 5, y0 + 9), true, false);
            ctx.LineTo(new Point(rxX + 5, y0 + 9), true, false);
        }
        rxGeo.Freeze();
        dc.DrawGeometry(rxBrush, null, rxGeo);

        if (!LockTxToRx || Math.Abs(TxHz - RxHz) > 1)
        {
            double txX = HzToX(TxHz);
            var txBrush = new SolidColorBrush(TxMarkerColor);
            var txGeo = new StreamGeometry();
            using (var ctx = txGeo.Open())
            {
                ctx.BeginFigure(new Point(txX, y0 + h - 1), true, true);
                ctx.LineTo(new Point(txX - 5, y0 + h - 9), true, false);
                ctx.LineTo(new Point(txX + 5, y0 + h - 9), true, false);
            }
            txGeo.Freeze();
            dc.DrawGeometry(txBrush, null, txGeo);
        }
    }

    void DrawChannel(DrawingContext dc, int centerHz, Color fill, Color edge, string tag, double wfH)
    {
        double half = ChannelWidthHz / 2.0;
        double x0 = HzToX(centerHz - half);
        double x1 = HzToX(centerHz + half);
        if (x1 < x0) (x0, x1) = (x1, x0);

        var band = new Rect(x0, 0, Math.Max(1, x1 - x0), wfH);
        dc.DrawRectangle(new SolidColorBrush(fill), null, band);
        DrawCenterLine(dc, centerHz, new Pen(new SolidColorBrush(edge), 1.6), wfH);

        var ft = new FormattedText(
            $"{tag} {FormatHz(centerHz)}",
            System.Globalization.CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            new Typeface("Cascadia Mono"),
            11,
            new SolidColorBrush(edge),
            VisualTreeHelper.GetDpi(this).PixelsPerDip);
        double lx = Math.Clamp(HzToX(centerHz) + 5, 0, Math.Max(0, ActualWidth - ft.Width - 4));
        double ly = tag == "TX" ? Math.Max(18, wfH - ft.Height - 6) : 18;
        dc.DrawText(ft, new Point(lx, ly));
    }

    void DrawCenterLine(DrawingContext dc, int hz, Pen pen, double wfH)
    {
        double x = HzToX(hz);
        dc.DrawLine(pen, new Point(x, 0), new Point(x, wfH));
    }

    static string FormatHz(int hz) => $"{hz} Hz";

    protected override Size MeasureOverride(Size availableSize) =>
        new(
            double.IsInfinity(availableSize.Width) ? _width : availableSize.Width,
            double.IsInfinity(availableSize.Height) ? _height + ScaleBarHeight : availableSize.Height);

    void MapColumn(IReadOnlyList<float> magnitudesDb)
    {
        int bins = magnitudesDb.Count;
        if (bins < 2) return;

        float peak = -120;
        for (int x = 0; x < _width; x++)
        {
            double hz = MinHz + (MaxHz - MinHz) * x / Math.Max(1, _width - 1);
            double bin = hz * FftSize / (double)SampleRate;
            // Fractional bins, so a tone ramps across pixels instead of a flat rectangle.
            float db = SampleBinInterpolated(magnitudesDb, bin);
            _column[x] = db;
            if (db > peak) peak = db;
        }

        Array.Copy(_column, _specRaw, _width);
        AverageColumn();

        // Round the ridge. A whole FFT bin is several pixels wide; without this the
        // trace is a stack of hard blocks.
        if (_width >= 5)
        {
            peak = -120;
            for (int x = 2; x < _width - 2; x++)
            {
                float sm = (_column[x - 2] + 2f * _column[x - 1] + 3f * _column[x]
                            + 2f * _column[x + 1] + _column[x + 2]) / 9f;
                _noiseScratch[x] = sm;
                if (sm > peak) peak = sm;
            }
            _noiseScratch[0] = _column[0];
            _noiseScratch[1] = _column[1];
            _noiseScratch[_width - 2] = _column[_width - 2];
            _noiseScratch[_width - 1] = _column[_width - 1];
            Array.Copy(_noiseScratch, _column, _width);
        }

        if (_flatten)
            FlattenColumn();

        // Quiet percentile, not the average. Signals and noise peaks sit above it,
        // so the floor stays put and the empty band stays one solid color.
        float quiet = QuietFloor(_column);
        _noiseFloor = _noiseFloor * 0.90f + quiet * 0.10f;
        _signalCeil = Math.Max(peak, _signalCeil * 0.97f + peak * 0.03f);
        if (_signalCeil < _noiseFloor + ActiveGateDb + 12f)
            _signalCeil = _noiseFloor + ActiveGateDb + 12f;
    }

    void UpdateSpectrumPlot(long slotIndex)
    {
        if (!_showSpectrum || _width < 2) return;
        BuildSpectrumTrace(slotIndex);
        UpdatePlotScale();
    }

    void UpdatePlotScale()
    {
        int n = _width;
        Array.Copy(_specSmooth, _noiseScratch, n);
        Array.Sort(_noiseScratch, 0, n);
        float low = _noiseScratch[(int)(n * 0.20)];
        float high = _noiseScratch[n - 1];
        if (!_plotScaleInit)
        {
            _plotFloor = low;
            _plotCeil = high;
            _plotScaleInit = true;
            return;
        }
        _plotFloor = _plotFloor * 0.90f + low * 0.10f;
        _plotCeil = high > _plotCeil ? high : _plotCeil * 0.97f + high * 0.03f;
    }

    void BuildSpectrumTrace(long slotIndex)
    {

        if (slotIndex != _specSlot)
        {
            _specSlot = slotIndex;
            if (_spectrumMode == SpectrumTrace.Cumulative)
            {
                _specCount = 0;
                Array.Clear(_specAcc);
            }
        }

        switch (_spectrumMode)
        {
            case SpectrumTrace.Cumulative:
                _specCount++;
                for (int x = 0; x < _width; x++)
                    _specAcc[x] += Math.Pow(10.0, _specRaw[x] / 10.0);
                for (int x = 0; x < _width; x++)
                    _specShown[x] = (float)(10.0 * Math.Log10(_specAcc[x] / _specCount + 1e-20));
                break;
            case SpectrumTrace.LinearAverage:
                {
                    const double alpha = 0.12;
                    for (int x = 0; x < _width; x++)
                    {
                        double p = Math.Pow(10.0, _specRaw[x] / 10.0);
                        _specAcc[x] = _specCount == 0 ? p : _specAcc[x] + alpha * (p - _specAcc[x]);
                        _specShown[x] = (float)(10.0 * Math.Log10(_specAcc[x] + 1e-20));
                    }
                    _specCount = 1;
                    break;
                }
            default:
                Array.Copy(_specRaw, _specShown, _width);
                break;
        }

        int radius = (_spectrumSmooth - 1) * 2;
        if (radius <= 0)
        {
            Array.Copy(_specShown, _specSmooth, _width);
            return;
        }

        if (_prefix.Length < _width + 1)
            _prefix = new double[_width + 1];
        _prefix[0] = 0;
        for (int i = 0; i < _width; i++)
            _prefix[i + 1] = _prefix[i] + _specShown[i];
        for (int x = 0; x < _width; x++)
        {
            int a = Math.Max(0, x - radius);
            int b = Math.Min(_width - 1, x + radius);
            _specSmooth[x] = (float)((_prefix[b + 1] - _prefix[a]) / (b - a + 1));
        }
    }

    void AverageColumn()
    {
        if (_averageCount <= 1 || _width < 2) return;
        if (_avgPower is null || _avgPower.Length != _averageCount || _avgPower[0].Length != _width)
        {
            _avgPower = new float[_averageCount][];
            for (int i = 0; i < _averageCount; i++)
                _avgPower[i] = new float[_width];
            _avgPos = 0;
            _avgFill = 0;
        }

        float[] slot = _avgPower[_avgPos];
        for (int x = 0; x < _width; x++)
            slot[x] = MathF.Pow(10f, _column[x] / 10f);
        _avgPos = (_avgPos + 1) % _averageCount;
        if (_avgFill < _averageCount) _avgFill++;

        for (int x = 0; x < _width; x++)
        {
            double sum = 0;
            for (int i = 0; i < _avgFill; i++)
                sum += _avgPower[i][x];
            _column[x] = 10f * MathF.Log10((float)(sum / _avgFill) + 1e-20f);
        }
    }

    void FlattenColumn()
    {
        int n = _width;
        if (n < 32) return;
        int radius = Math.Max(24, n / 14);
        if (_prefix.Length < n + 1)
            _prefix = new double[n + 1];
        _prefix[0] = 0;
        for (int i = 0; i < n; i++)
            _prefix[i + 1] = _prefix[i] + _column[i];
        for (int x = 0; x < n; x++)
        {
            int a = Math.Max(0, x - radius);
            int b = Math.Min(n - 1, x + radius);
            float avg = (float)((_prefix[b + 1] - _prefix[a]) / (b - a + 1));
            _column[x] -= avg;
        }
    }

    float QuietFloor(float[] column)
    {
        int n = 0;
        for (int x = 0; x < _width; x++)
            _noiseScratch[n++] = column[x];
        if (n == 0) return _noiseFloor;
        Array.Sort(_noiseScratch, 0, n);
        return _noiseScratch[(int)(n * 0.30)];
    }

    static float SampleBinInterpolated(IReadOnlyList<float> magnitudesDb, double bin)
    {
        int bins = magnitudesDb.Count;
        if (bin <= 0) return magnitudesDb[0];
        if (bin >= bins - 1) return magnitudesDb[bins - 1];
        int i0 = (int)bin;
        float t = (float)(bin - i0);
        return magnitudesDb[i0] * (1f - t) + magnitudesDb[i0 + 1] * t;
    }

    /// <summary>
    /// Solid background everywhere a bin is not a lasting trace. A noise peak is one frame;
    /// an FT8/WSPR tone stays on the same pixels and is drawn as a continuous wave.
    /// </summary>
    void BuildDisplayColumn()
    {
        float gate = _noiseFloor + GateLift() + _zero;
        float instant = gate + (_wsprDisplay ? 8f : 9f);
        for (int x = 0; x < _width; x++)
        {
            if (_column[x] >= gate)
                _hold[x] = (byte)Math.Min(8, _hold[x] + 2);
            else if (_hold[x] > 0)
                _hold[x]--;
        }

        for (int x = 0; x < _width; x++)
        {
            float v = _column[x];
            bool lasting = _hold[x] >= TraceHold || v >= instant;
            if (!lasting && v >= gate - 2f)
            {
                int left = x > 0 ? _hold[x - 1] : 0;
                int right = x + 1 < _width ? _hold[x + 1] : 0;
                // Shoulder of an established trace, so the wave stays continuous as it drifts.
                lasting = left >= TraceHold + 2 || right >= TraceHold + 2;
            }

            _display[x] = lasting ? v : float.NegativeInfinity;
        }
    }

    void ScrollUp()
    {
        int stride = _width * 4;
        Buffer.BlockCopy(_pixels, stride, _pixels, 0, (_height - 1) * stride);
    }

    void WriteColumn(int y, float[] column)
    {
        // dB above the noise floor that reaches the white end of the palette.
        // A short span (the previous /10 dB scale) clipped every painted bin to white
        // as soon as Gain left 0. 0 → 40 dB, 40 → 28 dB, 80 → 16 dB.
        float baseline = _noiseFloor + _zero;
        float gateLevel = baseline + GateLift();
        float fullScaleDb = Math.Max(16f, 40f - _gain * 0.30f);
        var bg = WaterfallPalette.Background(PaletteKind);
        double gamma = _wsprDisplay ? 0.9 : 0.85;
        for (int x = 0; x < _width; x++)
        {
            Color c;
            float v = column[x];
            if (float.IsNegativeInfinity(v) || v < gateLevel)
            {
                c = bg;
            }
            else
            {
                float linear = Math.Clamp((v - baseline) / fullScaleDb, 0f, 1f);
                float n = (float)Math.Pow(linear, gamma);
                float mapped = Math.Clamp(0.10f + 0.90f * n, 0f, 1f);
                c = WaterfallPalette.Map(PaletteKind, mapped);
                if (y > 0)
                    c = BlendWithPixelAbove(c, y, x);
            }

            int i = (y * _width + x) * 4;
            _pixels[i] = c.B;
            _pixels[i + 1] = c.G;
            _pixels[i + 2] = c.R;
            _pixels[i + 3] = 255;
        }
    }

    /// <summary>dB above the noise floor a bin must reach before it can leave the solid background. Higher Gain lowers this.</summary>
    float GateLift() => Math.Max(3.5f, ActiveGateDb - _gain * 0.12f);

    /// <summary>Soften the horizontal stripe between spectrum rows without tinting empty background.</summary>
    Color BlendWithPixelAbove(Color current, int y, int x)
    {
        int i = ((y - 1) * _width + x) * 4;
        const float keep = 0.72f;
        return Color.FromRgb(
            (byte)(current.R * keep + _pixels[i + 2] * (1f - keep)),
            (byte)(current.G * keep + _pixels[i + 1] * (1f - keep)),
            (byte)(current.B * keep + _pixels[i] * (1f - keep)));
    }

    sealed class CallSignMark
    {
        public required string Call { get; init; }
        public required int Hz { get; init; }
        public required DateTime SlotLocal { get; init; }
        public required CallSignTone Tone { get; init; }
    }

    void FillBackground(bool resetTimeMarks = true)
    {
        var bg = WaterfallPalette.Background(PaletteKind);
        for (int i = 0; i < _pixels.Length; i += 4)
        {
            _pixels[i] = bg.B;
            _pixels[i + 1] = bg.G;
            _pixels[i + 2] = bg.R;
            _pixels[i + 3] = 255;
        }
        if (resetTimeMarks)
            ClearTimeMarks();
        if (_hold is not null)
            Array.Clear(_hold);
        _avgPower = null;
        _avgFill = 0;
        _avgPos = 0;
        _bitmap.WritePixels(new Int32Rect(0, 0, _width, _height), _pixels, _width * 4, 0);
        InvalidateVisual();
    }
}
