// -----------------------------------------------------------------------------
//  OrbitLevels.cs — NinjaTrader 8 chart indicator
//
//  Pure display tool. Reads pre-computed values from the OrbitLevelCache
//  snapshot (published by the StructuralOrbitOptions AddOn) and draws them
//  on the ES chart. No computation, no interpretation — the AddOn does the
//  thinking, this indicator displays the result.
//
//  Every published level gets a line with an independent show/hide toggle.
//  Every profile array is available as a histogram view mode. The trader
//  controls what appears through the property grid, not through code.
//
//  Levels (all consumed directly from the snapshot, each toggleable):
//    Call Wall, Put Wall, 2nd Call Wall, 2nd Put Wall,
//    Gamma Flip, VEX Flip, Max Pain, Implied High, Implied Low,
//    Charm Zero, Charm Upper, Charm Lower
//
//  Histogram: right-edge per-strike profile with view-mode toggle
//    (GEX, Charm, Vanna, Combined, Volume, OI), spot marker, inline labels.
//
//  Basis: lines are SPX strikes; basis uses the chart's current ES/MES
//    contract price minus the fresh snapshot SPX price. A different futures
//    contract or an old /ES fallback never supplies a fabricated current basis.
//
//  Requirement: StructuralOrbitOptions AddOn must be running.
//  Installation: Documents\NinjaTrader 8\bin\Custom\Indicators\
// -----------------------------------------------------------------------------
#region Using declarations
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using System.Xml.Serialization;
using NinjaTrader.Cbi;
using NinjaTrader.Data;
using NinjaTrader.Gui;
using NinjaTrader.Gui.Chart;
using NinjaTrader.NinjaScript;
using NinjaTrader.NinjaScript.AddOns; // OrbitLevelCache
using SharpDX;
#endregion

// NT8 auto-generated code region cannot resolve namespaced enums.
// Property-grid-exposed enums must be in the global namespace.
public enum ProfileViewMode
{
    GEX,
    Charm,
    Vanna,
    Combined,
    Volume,
    OpenInterest
}

namespace NinjaTrader.NinjaScript.Indicators
{
    public class OrbitLevels : Indicator
    {
        //=====================================================================
        #region Types & Constants
        //=====================================================================
        private struct LevelDef
        {
            public string Name;
            public double ESPrice;     // basis-adjusted
            public double SPXStrike;   // raw from snapshot
            public bool   Valid;       // snapshot Has* flag
            public bool   Show;        // user toggle
            public int    BrushIndex;  // index into _dxBrushes
            public int    Width;
            public double GexNotional; // dollar gamma notional, walls only (0 = none)
        }

        private const int NUM_LEVELS    = 12;
        private const int IDX_CALLWALL  = 0;
        private const int IDX_PUTWALL   = 1;
        private const int IDX_SECONDCW  = 2;
        private const int IDX_SECONDPW  = 3;
        private const int IDX_FLIP      = 4;
        private const int IDX_VEXFLIP   = 5;
        private const int IDX_MAXPAIN   = 6;
        private const int IDX_IMPHIGH   = 7;
        private const int IDX_IMPLOW    = 8;
        private const int IDX_CHARMZERO = 9;
        private const int IDX_CHARMUP   = 10;
        private const int IDX_CHARMLOW  = 11;

        // Brush slots: 0=CW 1=PW 2=Flip 3=VexFlip 4=MaxPain 5=Implied 6=Charm
        private const int NUM_BRUSHES = 7;

        private const int   MIN_BAR_HEIGHT_PX   = 2;
        private const float BAR_HEIGHT_FRACTION = 0.55f;
        #endregion

        //=====================================================================
        #region Settings — Level visibility toggles
        //=====================================================================
        private bool showCallWall    = true;
        private bool showPutWall     = true;
        private bool showSecondCW    = true;
        private bool showSecondPW    = true;
        private bool showGammaFlip   = true;
        private bool showVexFlip     = true;
        private bool showMaxPain     = true;
        private bool showImplied     = true;
        private bool showCharmZero   = true;
        private bool showCharmBounds = true;
        #endregion

        //=====================================================================
        #region Settings — Level colors, widths, styles
        //=====================================================================
        private System.Windows.Media.Brush callWallBrush  = Brushes.Red;
        private System.Windows.Media.Brush putWallBrush    = Brushes.Green;
        private System.Windows.Media.Brush gammaFlipBrush  = Brushes.Gold;
        private System.Windows.Media.Brush vexFlipBrush    = Brushes.DodgerBlue;
        private System.Windows.Media.Brush maxPainBrush    = Brushes.MediumPurple;
        private System.Windows.Media.Brush impliedBrush    = Brushes.Cyan;
        private System.Windows.Media.Brush charmBrush      = Brushes.Orange;

        private int callWallWidth      = 3;
        private int putWallWidth       = 3;
        private int secondaryWallWidth = 1;
        private int gammaFlipWidth     = 3;
        private int vexFlipWidth       = 1;
        private int maxPainWidth       = 2;
        private int impliedWidth       = 1;
        private int charmWidth         = 1;

        private DashStyleHelper callWallStyle      = DashStyleHelper.Solid;
        private DashStyleHelper putWallStyle       = DashStyleHelper.Solid;
        private DashStyleHelper secondaryWallStyle = DashStyleHelper.Dash;
        private DashStyleHelper gammaFlipStyle     = DashStyleHelper.Solid;
        private DashStyleHelper vexFlipStyle       = DashStyleHelper.DashDot;
        private DashStyleHelper maxPainStyle       = DashStyleHelper.Dot;
        private DashStyleHelper impliedStyle       = DashStyleHelper.Dot;
        private DashStyleHelper charmStyle         = DashStyleHelper.DashDot;

        private bool showLabels     = true;
        private int  labelFontSize  = 11;
        private int  pollIntervalMs = 500;
        #endregion

        //=====================================================================
        #region Settings — Profile histogram
        //=====================================================================
        private bool showProfile        = true;
        private int  maxBarWidthPercent = 35;
        private int  heatmapMaxOpacity  = 50;
        private double minBarWidthPct   = 2.0;
        private bool showInlineExposure = true;
        private bool showSpotMarker     = true;
        private int  profileLabelFontSize = 14;
        private ProfileViewMode configuredProfileView = ProfileViewMode.GEX;
        private ProfileViewMode profileViewMode = ProfileViewMode.GEX;
        private ProfileViewMode? restoredProfileKey;
        private ProfileViewMode restoredProfileChoice;

        private System.Windows.Media.Brush gexPosBrush   = Brushes.DodgerBlue;
        private System.Windows.Media.Brush gexNegBrush   = Brushes.Firebrick;
        private System.Windows.Media.Brush vannaPosBrush = Brushes.MediumPurple;
        private System.Windows.Media.Brush vannaNegBrush = Brushes.Goldenrod;
        private System.Windows.Media.Brush charmPosBrush = Brushes.MediumSeaGreen;
        private System.Windows.Media.Brush charmNegBrush = Brushes.DeepPink;
        #endregion

        //=====================================================================
        #region State
        //=====================================================================
        private DispatcherTimer _timer;
        private volatile bool _terminated; // blocks queued InvokeAsync callbacks after State.Terminated
        private LevelDef[] _levels = new LevelDef[NUM_LEVELS];
        private long _lastVersion;
        private double _basis;
        private bool _basisCaptured;
        private const double MaxSourceAgeSeconds = 30.0;
        private sealed class ChartQuote
        {
            public double Price;
            public DateTime ReceivedUtc;
            public string InstrumentName;
        }
        private sealed class PlotVector
        {
            public readonly double[] Prices;
            public readonly DateTime SourceTime;
            public readonly DateTime BasisTime;
            public readonly long SourceEpoch;
            public PlotVector(double[] prices, DateTime sourceTime, DateTime basisTime, long sourceEpoch)
            { Prices = prices; SourceTime = sourceTime; BasisTime = basisTime; SourceEpoch = sourceEpoch; }
        }
        private volatile ChartQuote _chartQuote;
        private volatile PlotVector _plotVector;
        private long _sourceEpoch;
        private bool _inlineLabelsDirty = true;
        private string _statusText = "Waiting for fresh SPX structure";
        private string _cachedStatusText;
        private SharpDX.DirectWrite.TextLayout _statusLayout;
        private bool _keyboardHooked;
        private ChartControl _hookedChart; // the chart instance OnKeyDown was attached to — unhook THIS, not the live property

        // Profile arrays — captured from snapshot each tick (immutable refs, no copy)
        private double[] _profStrikes;
        private double[] _profGEX;
        private double[] _profCharm;
        private double[] _profVanna;
        private double[] _profCombined;
        private double[] _profVolume;
        private double[] _profOI;
        private double _maxAbsGEX, _maxAbsCharm, _maxAbsVanna, _maxAbsCombined, _maxAbsVolume, _maxAbsOI;
        private double _spxPrice;
        private bool   _hasProfile;

        // SharpDX level resources
        private SharpDX.Direct2D1.SolidColorBrush[] _dxBrushes = new SharpDX.Direct2D1.SolidColorBrush[NUM_BRUSHES];
        private System.Windows.Media.Brush[] _wpfBrushRefs = new System.Windows.Media.Brush[NUM_BRUSHES];
        private SharpDX.Direct2D1.StrokeStyle[] _dxStrokes = new SharpDX.Direct2D1.StrokeStyle[NUM_BRUSHES];
        private DashStyleHelper[] _lastStyles = new DashStyleHelper[NUM_BRUSHES];
        private SharpDX.Direct2D1.StrokeStyle _dxSecondaryStroke;
        private DashStyleHelper _lastSecondaryStyle;
        private SharpDX.Direct2D1.SolidColorBrush _dxTextBrush;
        private SharpDX.Direct2D1.SolidColorBrush _dxBgBrush;
        private SharpDX.DirectWrite.TextFormat _dxTextFormat;
        private int _lastFontSize;
        private SharpDX.DirectWrite.TextLayout[] _dxLayouts = new SharpDX.DirectWrite.TextLayout[NUM_LEVELS];
        private double[] _cachedLayoutPrices = new double[NUM_LEVELS];
        private double[] _cachedGexNotionals = new double[NUM_LEVELS];
        private double[] _cachedSpxStrikes   = new double[NUM_LEVELS];
        private float[] _cachedLabelWidths = new float[NUM_LEVELS];
        private float[] _fullLabelWidths = new float[NUM_LEVELS];
        private float[] _compactLabelWidths = new float[NUM_LEVELS];
        private int _hiddenLevelLabels;
        private SharpDX.DirectWrite.TextLayout _overflowLayout;
        private string _overflowText;
        private float _overflowWidth;
        private bool[] _cachedLabelCompact = new bool[NUM_LEVELS];
        private static readonly string[] CompactNames =
            { "CW", "PW", "CW2", "PW2", "Flip", "VEX", "MP", "EM+", "EM-", "Charm", "Ch+", "Ch-" };

        // SharpDX profile resources — pairs: [0]=GEX+ [1]=GEX- [2]=Vanna+ [3]=Vanna- [4]=Charm+ [5]=Charm-
        private SharpDX.Direct2D1.SolidColorBrush[] _dxProfBrushes = new SharpDX.Direct2D1.SolidColorBrush[6];
        private System.Windows.Media.Brush[] _wpfProfBrushRefs = new System.Windows.Media.Brush[6];
        private int _lastHeatmapMaxOpacity;
        private SharpDX.DirectWrite.TextFormat _dxProfLabelFmt;
        private int _lastProfLabelFontSize;
        private float[] _histYValues;

        // Cached inline labels (top-5 by magnitude) — rebuilt on tick, not per-frame
        private int[]    _cachedTopIdx;
        private SharpDX.DirectWrite.TextLayout[] _cachedTopLayouts;
        private double[] _cachedTopRawVals;
        private int      _cachedTopCount;
        private int      _cachedTopBrushBase;

        // Cached spot marker geometry
        private SharpDX.Direct2D1.PathGeometry _cachedSpotGeo;
        private float _cachedSpotY = float.NaN;
        private float _cachedSpotXRight = float.NaN;

        // Cached view-mode badge
        private SharpDX.DirectWrite.TextLayout _cachedModeBadge;
        private ProfileViewMode _cachedModeBadgeMode = (ProfileViewMode)(-1);
        #endregion

        //=====================================================================
        #region Lifecycle
        //=====================================================================
        protected override void OnStateChange()
        {
            if (State == State.SetDefaults)
            {
                Description = "Displays structural options levels and per-strike exposure profile " +
                              "from the StructuralOrbitOptions AddOn. Pure snapshot consumer.";
                Name                 = "Orbit Levels";
                Calculate            = Calculate.OnEachTick;
                IsOverlay            = true;
                DisplayInDataBox     = true;
                ShowTransparentPlotsInDataBox = true;
                DrawOnPricePanel     = true;
                IsSuspendedWhileInactive = false;

                AddPlot(Brushes.Transparent, "CallWall");
                AddPlot(Brushes.Transparent, "PutWall");
                AddPlot(Brushes.Transparent, "SecondCallWall");
                AddPlot(Brushes.Transparent, "SecondPutWall");
                AddPlot(Brushes.Transparent, "GammaFlip");
                AddPlot(Brushes.Transparent, "VexFlip");
                AddPlot(Brushes.Transparent, "MaxPain");
                AddPlot(Brushes.Transparent, "ImpliedHigh");
                AddPlot(Brushes.Transparent, "ImpliedLow");
                AddPlot(Brushes.Transparent, "CharmZero");
                AddPlot(Brushes.Transparent, "CharmUpper");
                AddPlot(Brushes.Transparent, "CharmLower");
            }
            else if (State == State.DataLoaded)
            {
                restoredProfileKey = null;
                for (int pi = 0; pi < NUM_LEVELS; pi++)
                    Plots[pi].Brush = Brushes.Transparent;

                InitLevelNames();
            }
            else if (State == State.Historical)
            {
                // ChartControl access is only sanctioned from State.Historical onward
                // (helpguide ChartControl page, Warning box). Historical can run more
                // than once — both methods are idempotent via re-checks in their lambdas.
                InitTimer();
                HookKeyboard();
            }
            else if (State == State.Terminated)
            {
                _terminated = true; // set FIRST — queued dispatcher callbacks check this
                var cleanupChart = ChartControl ?? _hookedChart;
                var cleanupTimer = _timer;
                var cleanupDispatcher = cleanupChart != null ? cleanupChart.Dispatcher
                    : (cleanupTimer != null ? cleanupTimer.Dispatcher : null);
                UnhookKeyboard();
                ShutdownTimer();
                // Keep Direct2D resource disposal on the chart dispatcher, after
                // any in-flight render. Terminated may arrive on a script thread.
                if (cleanupDispatcher != null && !cleanupDispatcher.CheckAccess())
                    cleanupDispatcher.InvokeAsync(() => DisposeDxResources());
                else
                    DisposeDxResources();
                _plotVector = null;
                _chartQuote = null;
            }
        }

        private void InitLevelNames()
        {
            _levels[IDX_CALLWALL]  = new LevelDef { Name = "Call Wall",    BrushIndex = 0 };
            _levels[IDX_PUTWALL]   = new LevelDef { Name = "Put Wall",     BrushIndex = 1 };
            _levels[IDX_SECONDCW]  = new LevelDef { Name = "2nd CW",       BrushIndex = 0 };
            _levels[IDX_SECONDPW]  = new LevelDef { Name = "2nd PW",       BrushIndex = 1 };
            _levels[IDX_FLIP]      = new LevelDef { Name = "Gamma Flip",   BrushIndex = 2 };
            _levels[IDX_VEXFLIP]   = new LevelDef { Name = "VEX Flip",     BrushIndex = 3 };
            _levels[IDX_MAXPAIN]   = new LevelDef { Name = "Max Pain",     BrushIndex = 4 };
            _levels[IDX_IMPHIGH]   = new LevelDef { Name = "Implied High", BrushIndex = 5 };
            _levels[IDX_IMPLOW]    = new LevelDef { Name = "Implied Low",  BrushIndex = 5 };
            _levels[IDX_CHARMZERO] = new LevelDef { Name = "Charm Zero",   BrushIndex = 6 };
            _levels[IDX_CHARMUP]   = new LevelDef { Name = "Charm Upper",  BrushIndex = 6 };
            _levels[IDX_CHARMLOW]  = new LevelDef { Name = "Charm Lower",  BrushIndex = 6 };
        }

        protected override void OnBarUpdate()
        {
            if (CurrentBar < 0) return;
            DateTime now = DateTime.UtcNow;
            // Historical bars must never be filled with today's live structure.
            // Capture only a current quote for this chart's exact ES/MES contract.
            if (!_terminated && State == State.Realtime && IsSupportedChart() && FinitePositive(Close[0]))
                _chartQuote = new ChartQuote { Price = Close[0], ReceivedUtc = now,
                    InstrumentName = Instrument.FullName };
            PlotVector vector = _plotVector; // one coherent generation for all 12 plots
            var current = OrbitLevelCache.Current;
            now = DateTime.UtcNow; // sample after reading evidence; a concurrent publication is not future data
            bool valid = !_terminated && State == State.Realtime && vector != null && current != null
                && IsSupportedChart() && string.Equals(current.Underlying, "SPX", StringComparison.OrdinalIgnoreCase)
                && current.SourceEpoch == vector.SourceEpoch && IsFresh(current.Timestamp, now)
                && IsFresh(vector.SourceTime, now) && IsFresh(vector.BasisTime, now);
            for (int i = 0; i < NUM_LEVELS; i++)
                Values[i][0] = valid ? vector.Prices[i] : double.NaN;
        }

        private static bool Finite(double value)
        { return !double.IsNaN(value) && !double.IsInfinity(value); }

        private static bool FinitePositive(double value)
        { return value > 0 && Finite(value); }

        private static bool IsFresh(DateTime timestamp, DateTime now)
        {
            double age = (now - timestamp).TotalSeconds;
            return timestamp != DateTime.MinValue && age >= 0 && age <= MaxSourceAgeSeconds;
        }

        private bool IsSupportedChart()
        {
            if (Instrument == null || Instrument.MasterInstrument == null) return false;
            string name = Instrument.MasterInstrument.Name;
            return string.Equals(name, "ES", StringComparison.OrdinalIgnoreCase)
                || string.Equals(name, "MES", StringComparison.OrdinalIgnoreCase);
        }

        private void ClearConsumedState(string status)
        {
            _plotVector = null;
            _basis = 0; _basisCaptured = false; _lastVersion = 0;
            _hasProfile = false; _spxPrice = 0;
            _profStrikes = _profGEX = _profCharm = _profVanna = _profCombined = _profVolume = _profOI = null;
            _cachedTopCount = 0;
            for (int i = 0; i < NUM_LEVELS; i++)
            { _levels[i].Valid = false; _levels[i].ESPrice = 0; }
            _inlineLabelsDirty = true;
            _statusText = status;
            if (ChartControl != null) ForceRefresh();
        }
        #endregion

        //=====================================================================
        #region Keyboard — View Mode Cycling (Shift+V)
        //=====================================================================
        private void HookKeyboard()
        {
            var cc = ChartControl;
            if (_keyboardHooked || cc == null) return;
            cc.Dispatcher.InvokeAsync(() =>
            {
                if (_terminated || _keyboardHooked) return; // died first, or Historical ran twice
                cc.PreviewKeyDown += OnKeyDown;
                System.Threading.Interlocked.Exchange(ref _hookedChart, cc);
                _keyboardHooked = true;
                // Terminated may have raced the event add before we recorded it.
                if (_terminated) UnhookKeyboard();
            });
        }

        private void UnhookKeyboard()
        {
            var cc = System.Threading.Interlocked.Exchange(ref _hookedChart, null);
            _keyboardHooked = false;
            if (cc == null) return;
            try
            {
                // Unhook the captured instance — the ChartControl property can null
                // out during teardown before this queued callback runs, which would
                // leave a zombie handler on a chart that survives (e.g. F5 reload).
                cc.Dispatcher.InvokeAsync(() => cc.PreviewKeyDown -= OnKeyDown);
            }
            catch { }
        }

        private void OnKeyDown(object sender, KeyEventArgs e)
        {
            if (_terminated || e.Handled || e.Key != Key.V || Keyboard.Modifiers != ModifierKeys.Shift) return;
            for (int source = 0; source < 2; source++)
                for (DependencyObject d = source == 0 ? e.OriginalSource as DependencyObject
                    : Keyboard.FocusedElement as DependencyObject; d != null; d = ParentOf(d))
                    if (d is TextBoxBase || d is PasswordBox || d is ComboBox) return;
            switch (profileViewMode)
            {
                case ProfileViewMode.GEX:          profileViewMode = ProfileViewMode.Charm;        break;
                case ProfileViewMode.Charm:        profileViewMode = ProfileViewMode.Vanna;        break;
                case ProfileViewMode.Vanna:        profileViewMode = ProfileViewMode.Combined;     break;
                case ProfileViewMode.Combined:     profileViewMode = ProfileViewMode.Volume;       break;
                case ProfileViewMode.Volume:       profileViewMode = ProfileViewMode.OpenInterest; break;
                case ProfileViewMode.OpenInterest: profileViewMode = ProfileViewMode.GEX;          break;
            }
            e.Handled = true;
            _inlineLabelsDirty = true;
            if (ChartControl != null) ForceRefresh();
        }

        private static DependencyObject ParentOf(DependencyObject child)
        {
            if (child is Visual || child is System.Windows.Media.Media3D.Visual3D)
                return VisualTreeHelper.GetParent(child);
            return LogicalTreeHelper.GetParent(child);
        }
        #endregion

        //=====================================================================
        #region Timer & Data Consumption
        //=====================================================================
        private void InitTimer()
        {
            var cc = ChartControl;
            if (_timer != null || cc == null) return;
            cc.Dispatcher.InvokeAsync(() =>
            {
                if (_terminated || _timer != null) return; // indicator died before this callback ran
                var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(pollIntervalMs) };
                timer.Tick += TimerTick;
                timer.Start();
                // Publish only a complete timer. Either thread can retire it once.
                System.Threading.Interlocked.Exchange(ref _timer, timer);
                if (_terminated) ShutdownTimer();
            });
        }

        private void ShutdownTimer()
        {
            var t = System.Threading.Interlocked.Exchange(ref _timer, null);
            if (t == null) return;
            // Stop on the timer's own dispatcher — thread-safe regardless of which
            // thread Terminated runs on, and works even when ChartControl is null
            // at Terminated (tab close, template load).
            t.Dispatcher.InvokeAsync(() => { t.Stop(); t.Tick -= TimerTick; });
        }

        private void TimerTick(object sender, EventArgs e)
        {
            if (_terminated) return;
            var snap = OrbitLevelCache.Current;
            DateTime now = DateTime.UtcNow;
            if (!IsSupportedChart()) { ClearConsumedState("ES or MES chart required"); return; }
            if (snap == null || !IsFresh(snap.Timestamp, now))
            { ClearConsumedState("Waiting for fresh SPX structure"); return; }
            if (!string.Equals(snap.Underlying, "SPX", StringComparison.OrdinalIgnoreCase))
            { ClearConsumedState("SPX structure required"); return; }
            if (_sourceEpoch != snap.SourceEpoch)
            { ClearConsumedState("Waiting for current contract price"); _sourceEpoch = snap.SourceEpoch; }

            // Match the exact chart contract. /ES fallback is not an identity for
            // an arbitrary quarterly chart; its own current quote is authoritative.
            ChartQuote quote = _chartQuote;
            now = DateTime.UtcNow;
            double es = 0;
            DateTime basisTime = DateTime.MinValue;
            if (quote != null && IsFresh(quote.ReceivedUtc, now)
                && string.Equals(quote.InstrumentName, Instrument.FullName, StringComparison.OrdinalIgnoreCase))
            { es = quote.Price; basisTime = quote.ReceivedUtc; }
            double nb;
            if (!TryBasis(es, snap.SpxPrice, out nb))
            { ClearConsumedState("Waiting for current contract price"); return; }
            bool basisChanged = !_basisCaptured || nb != _basis;
            _basis = nb; _basisCaptured = true;
            _statusText = null;
            if (snap.Version == _lastVersion && !basisChanged)
            {
                // Renew the coherent vector's quote time without mutating its values.
                PlotVector previous = _plotVector;
                if (previous != null)
                    _plotVector = new PlotVector(previous.Prices, snap.Timestamp, basisTime, snap.SourceEpoch);
                return;
            }
            _lastVersion = snap.Version;
            double b = _basis;

            // ── Levels: pure snapshot reads, value + flag → line ──
            SetLevel(IDX_CALLWALL,  snap.CallWall,        snap.HasCallWall,       showCallWall,    snap.CallWallGexNotional, b);
            SetLevel(IDX_PUTWALL,   snap.PutWall,         snap.HasPutWall,        showPutWall,     snap.PutWallGexNotional,  b);
            SetLevel(IDX_SECONDCW,  snap.SecondCallWall,  snap.HasSecondCallWall, showSecondCW,    0, b);
            SetLevel(IDX_SECONDPW,  snap.SecondPutWall,   snap.HasSecondPutWall,  showSecondPW,    0, b);
            SetLevel(IDX_FLIP,      snap.GammaFlip,       snap.HasGammaFlip,      showGammaFlip,   0, b);
            SetLevel(IDX_VEXFLIP,   snap.VexFlip,         snap.HasVexFlip,        showVexFlip,     0, b);
            SetLevel(IDX_MAXPAIN,   snap.MaxPain,         snap.HasMaxPain,        showMaxPain,     0, b);
            SetLevel(IDX_IMPHIGH,   snap.ImpliedHigh,     snap.HasExpectedMove,   showImplied,     0, b);
            SetLevel(IDX_IMPLOW,    snap.ImpliedLow,      snap.HasExpectedMove,   showImplied,     0, b);
            SetLevel(IDX_CHARMZERO, snap.CharmZero,       snap.HasCharmZero,      showCharmZero,   0, b);
            SetLevel(IDX_CHARMUP,   snap.CharmUpperBound, snap.HasCharmZero,      showCharmBounds, 0, b);
            SetLevel(IDX_CHARMLOW,  snap.CharmLowerBound, snap.HasCharmZero,      showCharmBounds, 0, b);

            // ── Profile arrays + normalization scalars: straight from snapshot ──
            _profStrikes    = snap.ProfileStrikes;
            _profGEX        = snap.ProfileGEX;
            _profCharm      = snap.ProfileCharm;
            _profVanna      = snap.ProfileVanna;
            _profCombined   = snap.ProfileCombined;
            _profVolume     = snap.ProfileVolume;
            _profOI         = snap.ProfileOI;
            _maxAbsGEX      = snap.MaxAbsGEX;
            _maxAbsCharm    = snap.MaxAbsCharm;
            _maxAbsVanna    = snap.MaxAbsVanna;
            _maxAbsCombined = snap.MaxAbsCombined;
            _maxAbsVolume   = MaxAbs(_profVolume);
            _maxAbsOI       = MaxAbs(_profOI);
            _spxPrice       = snap.SpxPrice;
            _hasProfile     = _profStrikes != null && _profStrikes.Length > 0;

            double[] plotPrices = new double[NUM_LEVELS];
            for (int i = 0; i < NUM_LEVELS; i++)
                plotPrices[i] = _levels[i].Valid ? _levels[i].ESPrice : double.NaN;
            _plotVector = new PlotVector(plotPrices, snap.Timestamp, basisTime, snap.SourceEpoch);
            _inlineLabelsDirty = true;
            if (ChartControl != null) ForceRefresh();
        }

        private static bool TryBasis(double es, double spx, out double basis)
        {
            basis = 0;
            if (!FinitePositive(es) || !FinitePositive(spx)) return false;
            double candidate = es - spx;
            if (!Finite(candidate) || Math.Abs(candidate) >= spx * 0.01) return false;
            basis = candidate;
            return true;
        }

        private void SetLevel(int idx, double strike, bool valid, bool show, double gexNotional, double basis)
        {
            valid = valid && FinitePositive(strike) && Finite(strike + basis) && strike + basis > 0;
            _levels[idx].SPXStrike   = valid ? strike : 0;
            _levels[idx].ESPrice     = valid ? strike + basis : 0;
            _levels[idx].Valid       = valid;
            _levels[idx].Show        = show;
            _levels[idx].GexNotional = Finite(gexNotional) ? gexNotional : 0;
        }

        private static double MaxAbs(double[] a)
        {
            if (a == null) return 0;
            double m = 0;
            for (int i = 0; i < a.Length; i++) { double v = Math.Abs(a[i]); if (Finite(v) && v > m) m = v; }
            return m;
        }
        #endregion

        //=====================================================================
        #region SharpDX Resource Management
        //=====================================================================
        private bool _dxReady;

        public override void OnRenderTargetChanged()
        {
            DisposeDxResources();
            _lastVersion = 0;
            if (!_terminated && RenderTarget != null) EnsureDxResources();
        }

        private bool EnsureDxResources()
        {
            try
            {
                if (_dxReady) HotReloadBrushes();
                else CreateDxResources();
                _dxReady = true;
                return true;
            }
            catch (Exception ex)
            {
                // Any failed allocation invalidates the entire target-specific
                // set. A later frame can retry even if the target never changes.
                DisposeDxResources();
                try { System.Diagnostics.Trace.TraceError("OrbitLevels resources: " + ex.Message); }
                catch { }
                return false;
            }
        }

        private void CreateDxResources()
        {
            System.Windows.Media.Brush[] wpf = { callWallBrush, putWallBrush, gammaFlipBrush, vexFlipBrush, maxPainBrush, impliedBrush, charmBrush };
            DashStyleHelper[] styles = { callWallStyle, putWallStyle, gammaFlipStyle, vexFlipStyle, maxPainStyle, impliedStyle, charmStyle };
            for (int i = 0; i < NUM_BRUSHES; i++)
            {
                _dxBrushes[i] = new SharpDX.Direct2D1.SolidColorBrush(RenderTarget, WpfToSharpDx(wpf[i]));
                _wpfBrushRefs[i] = wpf[i];
                _dxStrokes[i] = CreateStrokeStyle(styles[i]);
                _lastStyles[i] = styles[i];
            }
            _dxSecondaryStroke = CreateStrokeStyle(secondaryWallStyle);
            _lastSecondaryStyle = secondaryWallStyle;

            _dxTextBrush = new SharpDX.Direct2D1.SolidColorBrush(RenderTarget,
                new SharpDX.Color((byte)255, (byte)255, (byte)255, (byte)230));
            _dxBgBrush = new SharpDX.Direct2D1.SolidColorBrush(RenderTarget,
                new SharpDX.Color((byte)20, (byte)20, (byte)20, (byte)190));
            _dxTextFormat = new SharpDX.DirectWrite.TextFormat(
                NinjaTrader.Core.Globals.DirectWriteFactory, "Arial", labelFontSize);
            _lastFontSize = labelFontSize;

            CreateProfileBrushes();
        }

        private void CreateProfileBrushes()
        {
            DisposeProfileBrushes();
            if (RenderTarget == null) return;
            System.Windows.Media.Brush[] wpf = { gexPosBrush, gexNegBrush, vannaPosBrush, vannaNegBrush, charmPosBrush, charmNegBrush };
            for (int i = 0; i < 6; i++)
            {
                var c = WpfToSharpDx(wpf[i]);
                _dxProfBrushes[i] = new SharpDX.Direct2D1.SolidColorBrush(RenderTarget,
                    new SharpDX.Color4(c.R / 255f, c.G / 255f, c.B / 255f, c.A / 255f));
                _wpfProfBrushRefs[i] = wpf[i];
            }
            _lastHeatmapMaxOpacity = heatmapMaxOpacity;
            _dxProfLabelFmt = new SharpDX.DirectWrite.TextFormat(
                NinjaTrader.Core.Globals.DirectWriteFactory, "Consolas", profileLabelFontSize);
            _lastProfLabelFontSize = profileLabelFontSize;
            DisposeCachedTopLayouts();
            if (_cachedModeBadge != null) { _cachedModeBadge.Dispose(); _cachedModeBadge = null; }
            _inlineLabelsDirty = true;
        }

        private void DisposeProfileBrushes()
        {
            for (int i = 0; i < 6; i++)
                if (_dxProfBrushes[i] != null) { _dxProfBrushes[i].Dispose(); _dxProfBrushes[i] = null; }
            if (_dxProfLabelFmt != null) { _dxProfLabelFmt.Dispose(); _dxProfLabelFmt = null; }
        }

        private SharpDX.Direct2D1.StrokeStyle CreateStrokeStyle(DashStyleHelper dash)
        {
            SharpDX.Direct2D1.DashStyle ds = SharpDX.Direct2D1.DashStyle.Solid;
            switch (dash)
            {
                case DashStyleHelper.Dash:       ds = SharpDX.Direct2D1.DashStyle.Dash; break;
                case DashStyleHelper.Dot:        ds = SharpDX.Direct2D1.DashStyle.Dot; break;
                case DashStyleHelper.DashDot:    ds = SharpDX.Direct2D1.DashStyle.DashDot; break;
                case DashStyleHelper.DashDotDot: ds = SharpDX.Direct2D1.DashStyle.DashDotDot; break;
            }
            if (ds == SharpDX.Direct2D1.DashStyle.Solid) return null;
            return new SharpDX.Direct2D1.StrokeStyle(RenderTarget.Factory,
                new SharpDX.Direct2D1.StrokeStyleProperties { DashStyle = ds });
        }

        private void HotReloadBrushes()
        {
            // Level brushes — reference equality, no per-frame allocation
            if (!ReferenceEquals(callWallBrush, _wpfBrushRefs[0]) || !ReferenceEquals(putWallBrush, _wpfBrushRefs[1]) ||
                !ReferenceEquals(gammaFlipBrush, _wpfBrushRefs[2]) || !ReferenceEquals(vexFlipBrush, _wpfBrushRefs[3]) ||
                !ReferenceEquals(maxPainBrush, _wpfBrushRefs[4]) || !ReferenceEquals(impliedBrush, _wpfBrushRefs[5]) ||
                !ReferenceEquals(charmBrush, _wpfBrushRefs[6]))
            {
                System.Windows.Media.Brush[] src = { callWallBrush, putWallBrush, gammaFlipBrush, vexFlipBrush, maxPainBrush, impliedBrush, charmBrush };
                for (int i = 0; i < NUM_BRUSHES; i++)
                {
                    if (!ReferenceEquals(src[i], _wpfBrushRefs[i]))
                    {
                        if (_dxBrushes[i] != null) { _dxBrushes[i].Dispose(); _dxBrushes[i] = null; }
                        _dxBrushes[i] = new SharpDX.Direct2D1.SolidColorBrush(RenderTarget, WpfToSharpDx(src[i]));
                        _wpfBrushRefs[i] = src[i];
                    }
                }
            }

            DashStyleHelper[] cur = { callWallStyle, putWallStyle, gammaFlipStyle, vexFlipStyle, maxPainStyle, impliedStyle, charmStyle };
            for (int i = 0; i < NUM_BRUSHES; i++)
            {
                if (cur[i] != _lastStyles[i])
                {
                    if (_dxStrokes[i] != null) { _dxStrokes[i].Dispose(); _dxStrokes[i] = null; }
                    _dxStrokes[i] = CreateStrokeStyle(cur[i]);
                    _lastStyles[i] = cur[i];
                }
            }
            if (secondaryWallStyle != _lastSecondaryStyle)
            {
                if (_dxSecondaryStroke != null) { _dxSecondaryStroke.Dispose(); _dxSecondaryStroke = null; }
                _dxSecondaryStroke = CreateStrokeStyle(secondaryWallStyle);
                _lastSecondaryStyle = secondaryWallStyle;
            }

            if (_lastFontSize != labelFontSize && _dxTextFormat != null)
            {
                _dxTextFormat.Dispose();
                _dxTextFormat = null;
                _dxTextFormat = new SharpDX.DirectWrite.TextFormat(
                    NinjaTrader.Core.Globals.DirectWriteFactory, "Arial", labelFontSize);
                _lastFontSize = labelFontSize;
                DisposeLayouts();
                if (_statusLayout != null) { _statusLayout.Dispose(); _statusLayout = null; }
                if (_overflowLayout != null) { _overflowLayout.Dispose(); _overflowLayout = null; }
            }

            bool profDirty = heatmapMaxOpacity != _lastHeatmapMaxOpacity || profileLabelFontSize != _lastProfLabelFontSize;
            if (!profDirty)
            {
                if (!ReferenceEquals(gexPosBrush, _wpfProfBrushRefs[0]) || !ReferenceEquals(gexNegBrush, _wpfProfBrushRefs[1]) ||
                    !ReferenceEquals(vannaPosBrush, _wpfProfBrushRefs[2]) || !ReferenceEquals(vannaNegBrush, _wpfProfBrushRefs[3]) ||
                    !ReferenceEquals(charmPosBrush, _wpfProfBrushRefs[4]) || !ReferenceEquals(charmNegBrush, _wpfProfBrushRefs[5]))
                    profDirty = true;
            }
            if (profDirty) CreateProfileBrushes();
        }

        private void DisposeLayouts()
        {
            for (int i = 0; i < NUM_LEVELS; i++)
            {
                if (_dxLayouts[i] != null) { _dxLayouts[i].Dispose(); _dxLayouts[i] = null; }
                _cachedLayoutPrices[i] = 0;
                _cachedGexNotionals[i] = 0;
                _cachedSpxStrikes[i]   = 0;
                _fullLabelWidths[i] = 0;
                _compactLabelWidths[i] = 0;
            }
        }

        private void DisposeCachedTopLayouts()
        {
            if (_cachedTopLayouts == null) return;
            for (int i = 0; i < _cachedTopLayouts.Length; i++)
                if (_cachedTopLayouts[i] != null) { _cachedTopLayouts[i].Dispose(); _cachedTopLayouts[i] = null; }
        }

        private void DisposeDxResources()
        {
            _dxReady = false;
            for (int i = 0; i < NUM_BRUSHES; i++)
            {
                if (_dxBrushes[i] != null) { _dxBrushes[i].Dispose(); _dxBrushes[i] = null; }
                if (_dxStrokes[i] != null) { _dxStrokes[i].Dispose(); _dxStrokes[i] = null; }
            }
            if (_dxSecondaryStroke != null) { _dxSecondaryStroke.Dispose(); _dxSecondaryStroke = null; }
            if (_dxTextBrush  != null) { _dxTextBrush.Dispose();  _dxTextBrush  = null; }
            if (_dxBgBrush    != null) { _dxBgBrush.Dispose();    _dxBgBrush    = null; }
            if (_dxTextFormat != null) { _dxTextFormat.Dispose(); _dxTextFormat = null; }
            DisposeLayouts();
            DisposeProfileBrushes();
            DisposeCachedTopLayouts();
            if (_cachedModeBadge != null) { _cachedModeBadge.Dispose(); _cachedModeBadge = null; }
            _cachedModeBadgeMode = (ProfileViewMode)(-1);
            if (_cachedSpotGeo != null) { _cachedSpotGeo.Dispose(); _cachedSpotGeo = null; }
            _cachedSpotY = float.NaN;
            _cachedSpotXRight = float.NaN;
            if (_statusLayout != null) { _statusLayout.Dispose(); _statusLayout = null; }
            _cachedStatusText = null;
            if (_overflowLayout != null) { _overflowLayout.Dispose(); _overflowLayout = null; }
            _overflowText = null;
            _hiddenLevelLabels = 0;
            _inlineLabelsDirty = true;
        }
        #endregion

        //=====================================================================
        #region Rendering
        //=====================================================================
        protected override void OnRender(ChartControl chartControl, ChartScale chartScale)
        {
            base.OnRender(chartControl, chartScale);
            if (_terminated || RenderTarget == null || chartControl == null || chartScale == null || ChartPanel == null) return;

            if (!EnsureDxResources()) return;
            if (_inlineLabelsDirty)
            {
                try { PrecomputeInlineLabels(); _inlineLabelsDirty = false; }
                catch
                {
                    // A partial batch has no matching index/value set. Retry the
                    // whole batch on the next frame and propagate the draw fault.
                    _cachedTopCount = 0;
                    DisposeCachedTopLayouts();
                    throw;
                }
            }
            DrawStatus();
            _hiddenLevelLabels = 0;
            if (showLabels && _dxTextFormat != null) LayoutLevelLabels(chartControl, chartScale, false);

            // Profile histogram (behind level lines)
            if (showProfile && _hasProfile && _basisCaptured)
            {
                DrawHistogramBars(chartControl, chartScale);
                if (showSpotMarker && _spxPrice > 0)
                    DrawSpotMarker(chartControl, chartScale);
                if (showInlineExposure)
                    DrawInlineExposure(chartControl, chartScale);
                DrawViewModeLabel(chartControl);
            }

            // Level lines
            float x1 = ChartPanel.X;
            float x2 = (float)chartControl.CanvasRight;
            _levels[IDX_CALLWALL].Width  = callWallWidth;
            _levels[IDX_PUTWALL].Width   = putWallWidth;
            _levels[IDX_SECONDCW].Width  = secondaryWallWidth;
            _levels[IDX_SECONDPW].Width  = secondaryWallWidth;
            _levels[IDX_FLIP].Width      = gammaFlipWidth;
            _levels[IDX_VEXFLIP].Width   = vexFlipWidth;
            _levels[IDX_MAXPAIN].Width   = maxPainWidth;
            _levels[IDX_IMPHIGH].Width   = impliedWidth;
            _levels[IDX_IMPLOW].Width    = impliedWidth;
            _levels[IDX_CHARMZERO].Width = charmWidth;
            _levels[IDX_CHARMUP].Width   = charmWidth;
            _levels[IDX_CHARMLOW].Width  = charmWidth;

            float topClip = ChartPanel.Y - 5;
            float botClip = ChartPanel.Y + ChartPanel.H + 5;

            for (int i = 0; i < NUM_LEVELS; i++)
            {
                if (!_levels[i].Valid || !IsLevelShown(i) || _levels[i].ESPrice <= 0) continue;

                float y = chartScale.GetYByValue(_levels[i].ESPrice);
                if (y < topClip || y > botClip) continue;

                int bi = _levels[i].BrushIndex;
                if (_dxBrushes[bi] == null) continue;

                var p1 = new SharpDX.Vector2(x1, y);
                var p2 = new SharpDX.Vector2(x2, y);

                bool isSecondary = (i == IDX_SECONDCW || i == IDX_SECONDPW);
                if (isSecondary)
                {
                    float saved = _dxBrushes[bi].Opacity;
                    try
                    {
                        _dxBrushes[bi].Opacity = saved * 0.55f;
                        if (_dxSecondaryStroke != null)
                            RenderTarget.DrawLine(p1, p2, _dxBrushes[bi], _levels[i].Width, _dxSecondaryStroke);
                        else
                            RenderTarget.DrawLine(p1, p2, _dxBrushes[bi], _levels[i].Width);
                    }
                    finally { _dxBrushes[bi].Opacity = saved; }
                }
                else
                {
                    if (_dxStrokes[bi] != null)
                        RenderTarget.DrawLine(p1, p2, _dxBrushes[bi], _levels[i].Width, _dxStrokes[bi]);
                    else
                        RenderTarget.DrawLine(p1, p2, _dxBrushes[bi], _levels[i].Width);
                }

            }
            if (showLabels && _dxTextFormat != null)
                DrawLevelLabels(chartControl, chartScale);
        }

        private void DrawStatus()
        {
            if (string.IsNullOrEmpty(_statusText) || _dxTextFormat == null || _dxTextBrush == null) return;
            float availableWidth = ChartPanel.W - 12;
            float availableHeight = Math.Min(32, ChartPanel.H - 12);
            if (availableWidth <= 0 || availableHeight <= 0) return;
            if (_statusLayout == null || _cachedStatusText != _statusText)
            {
                var previous = _statusLayout;
                _statusLayout = new SharpDX.DirectWrite.TextLayout(NinjaTrader.Core.Globals.DirectWriteFactory,
                    _statusText, _dxTextFormat, availableWidth, availableHeight);
                _cachedStatusText = _statusText;
                if (previous != null) previous.Dispose();
            }
            // The status can remain unchanged through a resize; its layout cannot.
            _statusLayout.MaxWidth = availableWidth;
            _statusLayout.MaxHeight = availableHeight;
            RenderTarget.DrawTextLayout(new SharpDX.Vector2(ChartPanel.X + 6, ChartPanel.Y + 6), _statusLayout,
                _dxTextBrush, SharpDX.Direct2D1.DrawTextOptions.Clip);
        }

        private void DrawLevelLabels(ChartControl cc, ChartScale cs)
        { LayoutLevelLabels(cc, cs, true); }

        // The same placement calculation reserves space before inline profile
        // text is drawn and later draws level labels. Neither layer guesses the
        // other's bounds or depends on a previous frame's layout.
        private float LayoutLevelLabels(ChartControl cc, ChartScale cs, bool draw)
        {
            _hiddenLevelLabels = 0;
            var indices = new List<int>();
            var anchors = new List<float>();
            for (int i = 0; i < NUM_LEVELS; i++)
            {
                if (!_levels[i].Valid || !IsLevelShown(i)) continue;
                float y = cs.GetYByValue(_levels[i].ESPrice);
                if (float.IsNaN(y) || float.IsInfinity(y) || y < ChartPanel.Y || y > ChartPanel.Y + ChartPanel.H) continue;
                int at = 0;
                while (at < anchors.Count && anchors[at] <= y) at++;
                indices.Insert(at, i); anchors.Insert(at, y);
            }
            if (indices.Count == 0) return float.PositiveInfinity;
            float left = ChartPanel.X + 2;
            float right = Math.Min((float)cc.CanvasRight, ChartPanel.X + ChartPanel.W) - 2;
            float headerTop = ChartPanel.Y + 2;
            float top = headerTop, bottom = ChartPanel.Y + ChartPanel.H - 2;
            SharpDX.RectangleF badgeRect;
            if (showProfile && _hasProfile && _basisCaptured && TryGetModeBadgeRect(cc, out badgeRect))
                top = Math.Max(top, badgeRect.Y + badgeRect.Height + 2);
            float availableWidth = right - left;
            if (availableWidth <= 0 || bottom <= headerTop) { _hiddenLevelLabels = indices.Count; return left; }

            float inlineReserve = 0;
            if (showProfile && showInlineExposure && _hasProfile && _cachedTopLayouts != null)
            {
                float widestInline = 0;
                for (int i = 0; i < _cachedTopCount; i++)
                    if (_cachedTopLayouts[i] != null)
                        widestInline = Math.Max(widestInline, _cachedTopLayouts[i].Metrics.Width);
                inlineReserve = Math.Min(availableWidth * 0.5f, widestInline + 12);
            }
            float maxHeight = 0, minColumnWidth = 0;
            foreach (int idx in indices)
            {
                if (_compactLabelWidths[idx] <= 0 || _cachedLayoutPrices[idx] != _levels[idx].ESPrice
                    || _cachedGexNotionals[idx] != _levels[idx].GexNotional || _cachedSpxStrikes[idx] != _levels[idx].SPXStrike)
                    EnsureLevelLayout(idx, true, Math.Max(1, availableWidth - 12));
                maxHeight = Math.Max(maxHeight, _dxLayouts[idx].Metrics.Height + 6);
                minColumnWidth = Math.Max(minColumnWidth, _compactLabelWidths[idx] + 20);
            }
            int maxColumns = minColumnWidth > 0 ? (int)((availableWidth - inlineReserve) / minColumnWidth) : 0;
            int rowsPerColumn = maxHeight > 0 ? (int)((bottom - top + 2) / (maxHeight + 2)) : 0;
            int shown = Math.Min(indices.Count, Math.Max(0, maxColumns * rowsPerColumn));
            float leftmostLabel = float.PositiveInfinity;
            if (shown < indices.Count)
            {
                // First release the optional inline-text reservation. If all level
                // captions now fit below the mode badge, no overflow notice exists.
                inlineReserve = 0;
                maxColumns = minColumnWidth > 0 ? (int)(availableWidth / minColumnWidth) : 0;
                shown = Math.Min(indices.Count, Math.Max(0, maxColumns * rowsPerColumn));
                if (shown < indices.Count)
                {
                    // A positive hidden count replaces the mode badge/captions.
                    // Keep the same shared header band (or enlarge it for the
                    // notice), so replacing a badge never creates a zero-count
                    // notice or permits captions to paint into either header.
                    EnsureOverflowLayout(indices.Count - shown, Math.Max(1, availableWidth - 12));
                    float noticeHeight = Math.Min(Math.Max(0, bottom - headerTop), _overflowLayout.Metrics.Height + 6);
                    float contentTop = Math.Max(top, headerTop + noticeHeight + 2);
                    rowsPerColumn = maxHeight > 0 ? Math.Max(0, (int)((bottom - contentTop + 2) / (maxHeight + 2))) : 0;
                    shown = Math.Min(indices.Count, Math.Max(0, maxColumns * rowsPerColumn));
                    _hiddenLevelLabels = indices.Count - shown;
                    EnsureOverflowLayout(_hiddenLevelLabels, Math.Max(1, availableWidth - 12));
                    float noticeWidth = Math.Min(availableWidth, _overflowLayout.Metrics.Width + 12);
                    float noticeX = right - noticeWidth;
                    leftmostLabel = noticeX;
                    if (draw && _hiddenLevelLabels > 0 && noticeHeight >= 6 && _dxBgBrush != null && _dxTextBrush != null)
                    {
                        _overflowLayout.MaxHeight = Math.Max(1, noticeHeight - 6);
                        RenderTarget.FillRectangle(new SharpDX.RectangleF(noticeX, headerTop, noticeWidth, noticeHeight), _dxBgBrush);
                        RenderTarget.DrawTextLayout(new SharpDX.Vector2(noticeX + 6, headerTop + 3), _overflowLayout,
                            _dxTextBrush, SharpDX.Direct2D1.DrawTextOptions.Clip);
                    }
                    top = contentTop;
                    var priority = new List<int>(indices);
                    priority.Sort();
                    var keep = new HashSet<int>(priority.GetRange(0, shown));
                    for (int i = indices.Count - 1; i >= 0; i--)
                        if (!keep.Contains(indices[i])) { indices.RemoveAt(i); anchors.RemoveAt(i); }
                }
            }
            if (shown == 0 || rowsPerColumn == 0 || maxColumns == 0) return leftmostLabel;
            int columns = Math.Min(maxColumns, (shown + rowsPerColumn - 1) / rowsPerColumn);
            float columnWidth = (availableWidth - inlineReserve) / columns;
            for (int column = 0; column < columns; column++)
            {
                int first = column * rowsPerColumn;
                int count = Math.Min(rowsPerColumn, indices.Count - first);
                if (count <= 0) break;
                float[] desired = new float[count], heights = new float[count];
                for (int i = 0; i < count; i++)
                {
                    int idx = indices[first + i];
                    float width = Math.Max(1, columnWidth - 20);
                    if (_fullLabelWidths[idx] <= 0 || _cachedLayoutPrices[idx] != _levels[idx].ESPrice
                        || _cachedGexNotionals[idx] != _levels[idx].GexNotional || _cachedSpxStrikes[idx] != _levels[idx].SPXStrike)
                        EnsureLevelLayout(idx, false, width);
                    EnsureLevelLayout(idx, columns > 1 || _fullLabelWidths[idx] > width, width);
                    heights[i] = _dxLayouts[idx].Metrics.Height + 6;
                    desired[i] = anchors[first + i] - heights[i] - 2;
                }
                float[] rows = PackLabelRows(desired, heights, top, bottom);
                for (int i = 0; i < count; i++)
                {
                    int idx = indices[first + i];
                    bool secondary = idx == IDX_SECONDCW || idx == IDX_SECONDPW;
                    float columnRight = right - column * columnWidth;
                    float textWidth = Math.Min(_dxLayouts[idx].Metrics.Width, _cachedLabelWidths[idx]) + 12;
                    float labelLeft = columnRight - textWidth - 8;
                    leftmostLabel = Math.Min(leftmostLabel, labelLeft);
                    if (draw)
                        DrawLabel(cc, idx, anchors[first + i], rows[i], columnRight,
                            _dxBrushes[_levels[idx].BrushIndex], secondary);
                }
            }
            return leftmostLabel;
        }

        private void EnsureOverflowLayout(int count, float width)
        {
            string text = count.ToString(CultureInfo.InvariantCulture) + " hidden";
            if (_overflowLayout != null && _overflowText == text && _overflowWidth == width)
            { _overflowLayout.MaxHeight = 30; return; }
            var layout = new SharpDX.DirectWrite.TextLayout(NinjaTrader.Core.Globals.DirectWriteFactory,
                text, _dxTextFormat, width, 30);
            try { layout.WordWrapping = SharpDX.DirectWrite.WordWrapping.NoWrap; }
            catch { layout.Dispose(); throw; }
            var previous = _overflowLayout;
            _overflowLayout = layout;
            _overflowText = text; _overflowWidth = width;
            if (previous != null) previous.Dispose();
        }

        private bool IsLevelShown(int idx)
        {
            switch (idx)
            {
                case IDX_CALLWALL: return showCallWall;
                case IDX_PUTWALL: return showPutWall;
                case IDX_SECONDCW: return showSecondCW;
                case IDX_SECONDPW: return showSecondPW;
                case IDX_FLIP: return showGammaFlip;
                case IDX_VEXFLIP: return showVexFlip;
                case IDX_MAXPAIN: return showMaxPain;
                case IDX_IMPHIGH: case IDX_IMPLOW: return showImplied;
                case IDX_CHARMZERO: return showCharmZero;
                default: return showCharmBounds;
            }
        }

        private static float[] PackLabelRows(float[] desired, float[] heights, float top, float bottom)
        {
            float[] rows = new float[desired.Length];
            for (int i = 0; i < rows.Length; i++)
                rows[i] = Math.Max(top, Math.Max(desired[i], i == 0 ? top : rows[i - 1] + heights[i - 1] + 2));
            if (rows.Length > 0 && rows[rows.Length - 1] + heights[rows.Length - 1] > bottom)
            {
                rows[rows.Length - 1] = bottom - heights[rows.Length - 1];
                for (int i = rows.Length - 2; i >= 0; i--)
                    rows[i] = Math.Min(rows[i], rows[i + 1] - heights[i] - 2);
            }
            return rows;
        }

        private void EnsureLevelLayout(int idx, bool compact, float availableWidth)
        {
            double esPrice = _levels[idx].ESPrice;
            double gexN = _levels[idx].GexNotional;
            double spx = _levels[idx].SPXStrike;
            if (_cachedLayoutPrices[idx] == esPrice && _cachedGexNotionals[idx] == gexN
                && _cachedSpxStrikes[idx] == spx && _cachedLabelCompact[idx] == compact
                && _cachedLabelWidths[idx] == availableWidth && _dxLayouts[idx] != null) return;
            string text;
            if (compact)
                text = string.Format("{0} {1:F2}", CompactNames[idx], esPrice);
            else if ((idx == IDX_CALLWALL || idx == IDX_PUTWALL) && Math.Abs(gexN) > 0)
                text = string.Format("{0}  {1:F2}  (SPX {2:0.########})  {3}", _levels[idx].Name, esPrice, spx, FormatDollar(gexN));
            else
                text = string.Format("{0}  {1:F2}  (SPX {2:0.########})", _levels[idx].Name, esPrice, spx);
            var layout = new SharpDX.DirectWrite.TextLayout(NinjaTrader.Core.Globals.DirectWriteFactory,
                text, _dxTextFormat, availableWidth, 30);
            float width;
            try
            {
                layout.WordWrapping = SharpDX.DirectWrite.WordWrapping.NoWrap;
                width = layout.Metrics.Width;
            }
            catch { layout.Dispose(); throw; }

            // Publish the replacement and all matching measurements together.
            var previous = _dxLayouts[idx];
            _dxLayouts[idx] = layout;
            if (_cachedLayoutPrices[idx] != esPrice || _cachedGexNotionals[idx] != gexN || _cachedSpxStrikes[idx] != spx)
            { _fullLabelWidths[idx] = 0; _compactLabelWidths[idx] = 0; }
            if (!compact) _fullLabelWidths[idx] = width;
            else _compactLabelWidths[idx] = width;
            _cachedLayoutPrices[idx] = esPrice; _cachedGexNotionals[idx] = gexN; _cachedSpxStrikes[idx] = spx;
            _cachedLabelCompact[idx] = compact; _cachedLabelWidths[idx] = availableWidth;
            if (previous != null) previous.Dispose();
        }

        private void DrawLabel(ChartControl cc, int idx, float anchorY, float labelY, float columnRight,
            SharpDX.Direct2D1.SolidColorBrush accent, bool dim)
        {
            var layout = _dxLayouts[idx];
            if (layout == null) return;

            float textW = Math.Min(layout.Metrics.Width, _cachedLabelWidths[idx]) + 12;
            float textH = layout.Metrics.Height + 6;
            float tx = Math.Max(ChartPanel.X + 2, columnRight - textW - 8);
            float ty = labelY;
            // Physical viewport capacity can be smaller than all enabled labels.
            // Never paint outside the chart; the corresponding lines stay visible.
            if (ty < ChartPanel.Y || ty + textH > ChartPanel.Y + ChartPanel.H) return;
            if (Math.Abs(ty + textH * 0.5f - anchorY) > textH * 0.5f)
                RenderTarget.DrawLine(new SharpDX.Vector2(tx - 5, anchorY),
                    new SharpDX.Vector2(tx, ty + textH * 0.5f), accent, 1f);

            float savedAcc = dim ? accent.Opacity : 0, savedTxt = dim ? _dxTextBrush.Opacity : 0;
            try
            {
                if (dim) { accent.Opacity = savedAcc * 0.55f; _dxTextBrush.Opacity = savedTxt * 0.55f; }
                RenderTarget.FillRectangle(new SharpDX.RectangleF(tx, ty, textW, textH), _dxBgBrush);
                RenderTarget.FillRectangle(new SharpDX.RectangleF(tx, ty, 3, textH), accent);
                RenderTarget.DrawTextLayout(new SharpDX.Vector2(tx + 8, ty + 3), layout, _dxTextBrush,
                    SharpDX.Direct2D1.DrawTextOptions.Clip);
            }
            finally
            {
                if (dim)
                {
                    try { accent.Opacity = savedAcc; }
                    finally { _dxTextBrush.Opacity = savedTxt; }
                }
            }
        }

        private void SelectProfileData(out double[] data, out double maxAbs, out int brushBase)
        {
            switch (profileViewMode)
            {
                case ProfileViewMode.Charm:        data = _profCharm;    maxAbs = _maxAbsCharm;    brushBase = 4; return;
                case ProfileViewMode.Vanna:        data = _profVanna;    maxAbs = _maxAbsVanna;    brushBase = 2; return;
                case ProfileViewMode.Combined:     data = _profCombined; maxAbs = _maxAbsCombined; brushBase = 0; return;
                case ProfileViewMode.Volume:       data = _profVolume;   maxAbs = _maxAbsVolume;   brushBase = 0; return;
                case ProfileViewMode.OpenInterest: data = _profOI;       maxAbs = _maxAbsOI;       brushBase = 2; return;
                default:                           data = _profGEX;      maxAbs = _maxAbsGEX;      brushBase = 0; return;
            }
        }

        private void DrawHistogramBars(ChartControl cc, ChartScale cs)
        {
            double[] strikes = _profStrikes;
            if (strikes == null) return;
            int n = strikes.Length;

            double[] data; double maxAbs; int brushBase;
            SelectProfileData(out data, out maxAbs, out brushBase);
            if (data == null || data.Length != n || !FinitePositive(maxAbs)) return;

            var posBrush = _dxProfBrushes[brushBase];
            var negBrush = _dxProfBrushes[brushBase + 1];
            if (posBrush == null || negBrush == null) return;

            float maxWidth = ChartPanel.W * Math.Max(1, Math.Min(100, maxBarWidthPercent)) / 100.0f;
            float maxOpacity = Math.Max(0.01f, Math.Min(1f, heatmapMaxOpacity / 100.0f));
            float xRight  = (float)cc.CanvasRight;
            float topClip = ChartPanel.Y - 5;
            float botClip = ChartPanel.Y + ChartPanel.H + 5;

            if (_histYValues == null || _histYValues.Length < n)
                _histYValues = new float[n];
            for (int i = 0; i < n; i++)
                _histYValues[i] = FinitePositive(strikes[i]) ? cs.GetYByValue(strikes[i] + _basis) : float.NaN;

            for (int i = 0; i < n; i++)
            {
                double val = data[i];
                if (val == 0 || !Finite(val)) continue;

                float y = _histYValues[i];
                if (float.IsNaN(y) || float.IsInfinity(y)) continue;
                float yPrev = i > 0     ? _histYValues[i - 1] : y - 6f;
                float yNext = i < n - 1 ? _histYValues[i + 1] : y + 6f;
                if (float.IsNaN(yPrev) || float.IsInfinity(yPrev)) yPrev = y - 6f;
                if (float.IsNaN(yNext) || float.IsInfinity(yNext)) yNext = y + 6f;
                float spacing = (Math.Abs(y - yPrev) + Math.Abs(yNext - y)) * 0.5f;
                if (spacing < 1f) spacing = 6f;
                float h = Math.Max(MIN_BAR_HEIGHT_PX, spacing * BAR_HEIGHT_FRACTION);

                float yTop = y - h * 0.5f;
                if (yTop > botClip) continue;
                if (yTop + h < topClip) break;

                double intensity = Math.Min(1.0, Math.Abs(val) / maxAbs);
                if (minBarWidthPct > 0 && intensity * 100.0 < minBarWidthPct) continue;

                float w = Math.Max(2f, (float)(intensity * maxWidth));
                float x = xRight - w;
                var brush = val > 0 ? posBrush : negBrush;
                brush.Opacity = HistogramOpacity(intensity, maxOpacity);
                RenderTarget.FillRectangle(new SharpDX.RectangleF(x, yTop, w, h), brush);
            }
        }

        private static float HistogramOpacity(double intensity, float maximum)
        {
            if (!Finite(intensity) || intensity <= 0) return 0;
            maximum = Math.Max(0, Math.Min(1, maximum));
            return Math.Min(maximum, Math.Max(Math.Min(0.08f, maximum), (float)(Math.Min(1, intensity) * maximum)));
        }

        private void DrawSpotMarker(ChartControl cc, ChartScale cs)
        {
            float xRight = (float)cc.CanvasRight;
            float y = cs.GetYByValue((float)(_spxPrice + _basis));
            float topClip = ChartPanel.Y - 5;
            float botClip = ChartPanel.Y + ChartPanel.H + 5;
            if (y < topClip || y > botClip || _dxTextBrush == null) return;

            float viewportLeft = ChartPanel.X;
            float viewportRight = Math.Min(xRight, ChartPanel.X + ChartPanel.W);
            if (viewportRight - viewportLeft < 10 || ChartPanel.H < 6) return;
            y = Math.Max(ChartPanel.Y + 3, Math.Min(ChartPanel.Y + ChartPanel.H - 3, y));
            float triRight = Math.Max(viewportLeft + 9, Math.Min(viewportRight - 1, xRight - GetProfileMaxWidth() - 4));
            if (_cachedSpotGeo == null || float.IsNaN(_cachedSpotY)
                || Math.Abs(y - _cachedSpotY) > 0.5f || Math.Abs(triRight - _cachedSpotXRight) > 0.5f)
            {
                float triLeft = triRight - 8;
                var geometry = new SharpDX.Direct2D1.PathGeometry(RenderTarget.Factory as SharpDX.Direct2D1.Factory);
                try
                {
                    using (var sink = geometry.Open())
                    {
                        sink.BeginFigure(new SharpDX.Vector2(triLeft, y - 3), SharpDX.Direct2D1.FigureBegin.Filled);
                        sink.AddLine(new SharpDX.Vector2(triRight, y));
                        sink.AddLine(new SharpDX.Vector2(triLeft, y + 3));
                        sink.EndFigure(SharpDX.Direct2D1.FigureEnd.Closed);
                        sink.Close();
                    }
                }
                catch { geometry.Dispose(); throw; }
                var previous = _cachedSpotGeo;
                _cachedSpotGeo = geometry;
                _cachedSpotY = y;
                _cachedSpotXRight = triRight;
                if (previous != null) previous.Dispose();
            }
            RenderTarget.FillGeometry(_cachedSpotGeo, _dxTextBrush);
        }

        private void PrecomputeInlineLabels()
        {
            if (!showInlineExposure || !_hasProfile) { _cachedTopCount = 0; return; }
            double[] strikes = _profStrikes;
            if (strikes == null || _dxProfLabelFmt == null) { _cachedTopCount = 0; return; }
            int n = strikes.Length;

            double[] data; double maxAbs; int brushBase;
            SelectProfileData(out data, out maxAbs, out brushBase);
            if (data == null || data.Length != n || !FinitePositive(maxAbs)) { _cachedTopCount = 0; return; }

            if (_cachedTopIdx == null || _cachedTopIdx.Length < 5)
            {
                _cachedTopIdx     = new int[5];
                _cachedTopRawVals = new double[5];
            }

            int topN = Math.Min(5, n);
            double[] topAbs = new double[5];
            for (int i = 0; i < 5; i++) topAbs[i] = -1;
            for (int i = 0; i < n; i++)
            {
                double a = Math.Abs(data[i]);
                if (a <= 0 || !Finite(a) || !FinitePositive(strikes[i])) continue;
                for (int k = 0; k < topN; k++)
                {
                    if (a > topAbs[k])
                    {
                        for (int m = topN - 1; m > k; m--)
                        { topAbs[m] = topAbs[m - 1]; _cachedTopIdx[m] = _cachedTopIdx[m - 1]; }
                        topAbs[k] = a; _cachedTopIdx[k] = i;
                        break;
                    }
                }
            }

            // Display multiplier per mode. GEX→$gamma, Charm→×S, Vanna/Combined→already scaled,
            // Volume/OI→raw contract counts (no dollar conversion).
            double S = _spxPrice > 0 ? _spxPrice : 1;
            double mult;
            bool isContracts = false;
            switch (profileViewMode)
            {
                case ProfileViewMode.Charm:        mult = S;            break;
                case ProfileViewMode.Vanna:        mult = 1.0;          break;
                case ProfileViewMode.Combined:     mult = 1.0;          break;
                case ProfileViewMode.Volume:       mult = 1.0; isContracts = true; break;
                case ProfileViewMode.OpenInterest: mult = 1.0; isContracts = true; break;
                default:                           mult = S * S * 0.01; break;
            }
            double esDiv = _spxPrice > 0 ? 50.0 * _spxPrice : 1;

            DisposeCachedTopLayouts();
            _cachedTopLayouts = new SharpDX.DirectWrite.TextLayout[topN];

            int count = 0;
            for (int k = 0; k < topN; k++)
            {
                if (topAbs[k] <= 0) continue;
                int si = _cachedTopIdx[k];
                double raw = data[si];
                string label;
                if (isContracts)
                    label = FormatContracts(raw) + (profileViewMode == ProfileViewMode.Volume ? " vol" : " OI");
                else
                {
                    double dollarVal = raw * mult;
                    label = FormatDollar(dollarVal) + "  " + FormatContracts(dollarVal / esDiv) + " ES eq";
                }
                _cachedTopRawVals[count] = raw;
                _cachedTopIdx[count] = si;
                _cachedTopLayouts[count] = new SharpDX.DirectWrite.TextLayout(
                    NinjaTrader.Core.Globals.DirectWriteFactory,
                    label, _dxProfLabelFmt, 350, profileLabelFontSize + 8);
                _cachedTopLayouts[count].WordWrapping = SharpDX.DirectWrite.WordWrapping.NoWrap;
                count++;
            }
            _cachedTopCount = count;
            _cachedTopBrushBase = brushBase;
        }

        private void DrawInlineExposure(ChartControl cc, ChartScale cs)
        {
            if (_cachedTopCount <= 0 || _cachedTopLayouts == null || _profStrikes == null
                || (showLabels && _hiddenLevelLabels > 0)) return;
            float left = ChartPanel.X + 2;
            float right = Math.Min((float)cc.CanvasRight, ChartPanel.X + ChartPanel.W) - 2;
            if (showLabels && _dxTextFormat != null)
                right = Math.Min(right, LayoutLevelLabels(cc, cs, false) - 6);
            float top = ChartPanel.Y + 2;
            float bottom = ChartPanel.Y + ChartPanel.H - 2;
            float availableWidth = right - left;
            if (availableWidth <= 0 || bottom <= top) return;
            float profileLeft = (float)cc.CanvasRight - GetProfileMaxWidth();
            SharpDX.RectangleF badgeRect;
            if (showProfile && _hasProfile && _basisCaptured && TryGetModeBadgeRect(cc, out badgeRect))
            {
                float widest = 0;
                for (int k = 0; k < _cachedTopCount; k++)
                    if (_cachedTopLayouts[k] != null) widest = Math.Max(widest, _cachedTopLayouts[k].Metrics.Width);
                float possibleRight = Math.Min(right, Math.Max(profileLeft - 6, left + Math.Min(availableWidth, widest)));
                // Reserve the actual badge header whenever its horizontal span
                // meets this text column. Separate columns need no vertical loss.
                if (possibleRight > badgeRect.X)
                    top = Math.Max(top, badgeRect.Y + badgeRect.Height + 2);
            }
            if (bottom <= top) return;
            var visible = new List<int>();
            var anchors = new List<float>();
            float usedHeight = 0;

            // Cached labels are ranked by exposure magnitude. If a very short
            // viewport cannot hold all five, retain the highest ranked visible
            // labels that fit; their bars remain at their true strike positions.
            for (int k = 0; k < _cachedTopCount; k++)
            {
                var layout = _cachedTopLayouts[k];
                if (layout == null) continue;
                int si = _cachedTopIdx[k];
                if (si < 0 || si >= _profStrikes.Length) continue;
                float y = cs.GetYByValue(_profStrikes[si] + _basis);
                if (float.IsNaN(y) || float.IsInfinity(y)
                    || y < ChartPanel.Y || y > ChartPanel.Y + ChartPanel.H) continue;
                layout.MaxWidth = availableWidth;
                float height = layout.Metrics.Height;
                float required = height + (visible.Count == 0 ? 0 : 2);
                if (height <= 0 || usedHeight + required > bottom - top) continue;
                usedHeight += required;
                int at = 0;
                while (at < anchors.Count && anchors[at] <= y) at++;
                visible.Insert(at, k); anchors.Insert(at, y);
            }
            if (visible.Count == 0) return;
            float[] desired = new float[visible.Count], heights = new float[visible.Count];
            for (int i = 0; i < visible.Count; i++)
            {
                heights[i] = _cachedTopLayouts[visible[i]].Metrics.Height;
                desired[i] = anchors[i] - heights[i] * 0.5f;
            }
            float[] rows = PackLabelRows(desired, heights, top, bottom);
            for (int i = 0; i < visible.Count; i++)
            {
                int k = visible[i];
                var layout = _cachedTopLayouts[k];
                float width = Math.Min(availableWidth, layout.Metrics.Width);
                float lx = Math.Max(left, Math.Min(profileLeft - 6 - width, right - width));
                float ly = rows[i];
                var brush = _cachedTopRawVals[k] >= 0 ? _dxProfBrushes[_cachedTopBrushBase]
                    : _dxProfBrushes[_cachedTopBrushBase + 1];
                if (brush == null) continue;
                float savedOpacity = brush.Opacity;
                try
                {
                    brush.Opacity = 1f;
                    float labelCenter = ly + heights[i] * 0.5f;
                    if (Math.Abs(labelCenter - anchors[i]) > 0.5f)
                        RenderTarget.DrawLine(new SharpDX.Vector2(Math.Min(right, lx + width + 2), labelCenter),
                            new SharpDX.Vector2(Math.Max(left, Math.Min(right, profileLeft)), anchors[i]), brush, 1f);
                    RenderTarget.DrawTextLayout(new SharpDX.Vector2(lx, ly), layout, brush,
                        SharpDX.Direct2D1.DrawTextOptions.Clip);
                }
                finally { brush.Opacity = savedOpacity; }
            }
        }

        private void DrawViewModeLabel(ChartControl cc)
        {
            if (_dxBgBrush == null || _dxTextBrush == null || (showLabels && _hiddenLevelLabels > 0)) return;
            SharpDX.RectangleF rectangle;
            if (!TryGetModeBadgeRect(cc, out rectangle)) return;
            var rounded = new SharpDX.Direct2D1.RoundedRectangle { Rect = rectangle, RadiusX = 3f, RadiusY = 3f };
            RenderTarget.FillRoundedRectangle(rounded, _dxBgBrush);
            RenderTarget.DrawTextLayout(new SharpDX.Vector2(rectangle.X + 5, rectangle.Y + 2), _cachedModeBadge, _dxTextBrush,
                SharpDX.Direct2D1.DrawTextOptions.Clip);
        }

        // Layout and draw share this exact rectangle. Level captions reserve its
        // actual font/viewport height before packing; no fixed-height guess is used.
        private bool TryGetModeBadgeRect(ChartControl cc, out SharpDX.RectangleF rectangle)
        {
            rectangle = new SharpDX.RectangleF();
            if (_dxProfLabelFmt == null || ChartPanel == null || cc == null) return false;
            if (_cachedModeBadgeMode != profileViewMode || _cachedModeBadge == null)
            {
                string modeText;
                switch (profileViewMode)
                {
                    case ProfileViewMode.Charm:        modeText = "CHARM";    break;
                    case ProfileViewMode.Vanna:        modeText = "VANNA";    break;
                    case ProfileViewMode.Combined:     modeText = "COMBINED"; break;
                    case ProfileViewMode.Volume:       modeText = "VOLUME";   break;
                    case ProfileViewMode.OpenInterest: modeText = "OI";       break;
                    default:                           modeText = "GEX";      break;
                }
                var previous = _cachedModeBadge;
                _cachedModeBadge = new SharpDX.DirectWrite.TextLayout(
                    NinjaTrader.Core.Globals.DirectWriteFactory, modeText, _dxProfLabelFmt, 200, profileLabelFontSize + 8);
                _cachedModeBadgeMode = profileViewMode;
                if (previous != null) previous.Dispose();
            }
            float left = ChartPanel.X + 2;
            float right = Math.Min((float)cc.CanvasRight, ChartPanel.X + ChartPanel.W) - 2;
            float available = right - left;
            if (available <= 10 || ChartPanel.H <= 8) return false;
            _cachedModeBadge.WordWrapping = SharpDX.DirectWrite.WordWrapping.NoWrap;
            _cachedModeBadge.MaxWidth = available - 10;
            _cachedModeBadge.MaxHeight = Math.Max(1, ChartPanel.H - 8);
            float textW = Math.Min(available, _cachedModeBadge.Metrics.Width + 10);
            float textH = Math.Min(ChartPanel.H - 4, _cachedModeBadge.Metrics.Height + 4);
            float xRight = (float)cc.CanvasRight;
            float profMaxW = GetProfileMaxWidth();
            float tx = Math.Max(left, Math.Min(right - textW, xRight - profMaxW + (profMaxW - textW) * 0.5f));
            float ty = Math.Max(ChartPanel.Y + 2, Math.Min(ChartPanel.Y + 6, ChartPanel.Y + ChartPanel.H - textH - 2));
            rectangle = new SharpDX.RectangleF(tx, ty, textW, textH);
            return true;
        }
        #endregion

        //=====================================================================
        #region Helpers
        //=====================================================================
        private static SharpDX.Color WpfToSharpDx(System.Windows.Media.Brush brush)
        {
            var scb = brush as System.Windows.Media.SolidColorBrush;
            if (scb == null) return new SharpDX.Color(255, 255, 255, 255);
            var c = scb.Color;
            byte alpha = (byte)Math.Round(c.A * Math.Max(0, Math.Min(1, scb.Opacity)));
            return new SharpDX.Color(c.R, c.G, c.B, alpha);
        }

        private float GetProfileMaxWidth()
        {
            return ChartPanel != null
                ? ChartPanel.W * Math.Max(1, Math.Min(100, maxBarWidthPercent)) / 100.0f
                : 90f;
        }

        private static string FormatDollar(double dollars)
        {
            double a = Math.Abs(dollars);
            string sign = dollars < 0 ? "-" : "";
            if (a >= 1e9) return sign + "$" + (a / 1e9).ToString("F1", CultureInfo.InvariantCulture) + "B";
            if (a >= 1e6) return sign + "$" + (a / 1e6).ToString("F0", CultureInfo.InvariantCulture) + "M";
            if (a >= 1e3) return sign + "$" + (a / 1e3).ToString("F0", CultureInfo.InvariantCulture) + "K";
            return sign + "$" + a.ToString("F0", CultureInfo.InvariantCulture);
        }

        private static string FormatContracts(double contracts)
        {
            double a = Math.Abs(contracts);
            if (a >= 1e6) return (a / 1e6).ToString("F1", CultureInfo.InvariantCulture) + "M";
            if (a >= 1e3) return (a / 1e3).ToString("F1", CultureInfo.InvariantCulture) + "K";
            return a.ToString("F0", CultureInfo.InvariantCulture);
        }
        #endregion

        //=====================================================================
        #region Properties — Visibility toggles
        //=====================================================================
        [NinjaScriptProperty] [Display(Name = "Show Call Wall", Order = 1, GroupName = "1. Levels Shown")]
        public bool ShowCallWall { get { return showCallWall; } set { showCallWall = value; } }
        [NinjaScriptProperty] [Display(Name = "Show Put Wall", Order = 2, GroupName = "1. Levels Shown")]
        public bool ShowPutWall { get { return showPutWall; } set { showPutWall = value; } }
        [NinjaScriptProperty] [Display(Name = "Show 2nd Call Wall", Order = 3, GroupName = "1. Levels Shown")]
        public bool ShowSecondCW { get { return showSecondCW; } set { showSecondCW = value; } }
        [NinjaScriptProperty] [Display(Name = "Show 2nd Put Wall", Order = 4, GroupName = "1. Levels Shown")]
        public bool ShowSecondPW { get { return showSecondPW; } set { showSecondPW = value; } }
        [NinjaScriptProperty] [Display(Name = "Show Gamma Flip", Order = 5, GroupName = "1. Levels Shown")]
        public bool ShowGammaFlip { get { return showGammaFlip; } set { showGammaFlip = value; } }
        [NinjaScriptProperty] [Display(Name = "Show VEX Flip", Order = 6, GroupName = "1. Levels Shown")]
        public bool ShowVexFlip { get { return showVexFlip; } set { showVexFlip = value; } }
        [NinjaScriptProperty] [Display(Name = "Show Max Pain", Order = 7, GroupName = "1. Levels Shown")]
        public bool ShowMaxPain { get { return showMaxPain; } set { showMaxPain = value; } }
        [NinjaScriptProperty] [Display(Name = "Show Implied Move", Order = 8, GroupName = "1. Levels Shown")]
        public bool ShowImplied { get { return showImplied; } set { showImplied = value; } }
        [NinjaScriptProperty] [Display(Name = "Show Charm Zero", Order = 9, GroupName = "1. Levels Shown")]
        public bool ShowCharmZero { get { return showCharmZero; } set { showCharmZero = value; } }
        [NinjaScriptProperty] [Display(Name = "Show Charm Bounds", Order = 10, GroupName = "1. Levels Shown")]
        public bool ShowCharmBounds { get { return showCharmBounds; } set { showCharmBounds = value; } }
        #endregion

        //=====================================================================
        #region Properties — Level colors
        //=====================================================================
        [XmlIgnore] [Display(Name = "Call Wall color", Order = 1, GroupName = "2. Level Colors")]
        public System.Windows.Media.Brush CallWallBrush { get { return callWallBrush; } set { callWallBrush = value; } }
        [Browsable(false)] public string CallWallBrushSerialize { get { return Serialize.BrushToString(callWallBrush); } set { callWallBrush = Serialize.StringToBrush(value); } }

        [XmlIgnore] [Display(Name = "Put Wall color", Order = 2, GroupName = "2. Level Colors")]
        public System.Windows.Media.Brush PutWallBrush { get { return putWallBrush; } set { putWallBrush = value; } }
        [Browsable(false)] public string PutWallBrushSerialize { get { return Serialize.BrushToString(putWallBrush); } set { putWallBrush = Serialize.StringToBrush(value); } }

        [XmlIgnore] [Display(Name = "Gamma Flip color", Order = 3, GroupName = "2. Level Colors")]
        public System.Windows.Media.Brush GammaFlipBrush { get { return gammaFlipBrush; } set { gammaFlipBrush = value; } }
        [Browsable(false)] public string GammaFlipBrushSerialize { get { return Serialize.BrushToString(gammaFlipBrush); } set { gammaFlipBrush = Serialize.StringToBrush(value); } }

        [XmlIgnore] [Display(Name = "VEX Flip color", Order = 4, GroupName = "2. Level Colors")]
        public System.Windows.Media.Brush VexFlipBrush { get { return vexFlipBrush; } set { vexFlipBrush = value; } }
        [Browsable(false)] public string VexFlipBrushSerialize { get { return Serialize.BrushToString(vexFlipBrush); } set { vexFlipBrush = Serialize.StringToBrush(value); } }

        [XmlIgnore] [Display(Name = "Max Pain color", Order = 5, GroupName = "2. Level Colors")]
        public System.Windows.Media.Brush MaxPainBrush { get { return maxPainBrush; } set { maxPainBrush = value; } }
        [Browsable(false)] public string MaxPainBrushSerialize { get { return Serialize.BrushToString(maxPainBrush); } set { maxPainBrush = Serialize.StringToBrush(value); } }

        [XmlIgnore] [Display(Name = "Implied Move color", Order = 6, GroupName = "2. Level Colors")]
        public System.Windows.Media.Brush ImpliedBrush { get { return impliedBrush; } set { impliedBrush = value; } }
        [Browsable(false)] public string ImpliedBrushSerialize { get { return Serialize.BrushToString(impliedBrush); } set { impliedBrush = Serialize.StringToBrush(value); } }

        [XmlIgnore] [Display(Name = "Charm color", Order = 7, GroupName = "2. Level Colors")]
        public System.Windows.Media.Brush CharmBrush { get { return charmBrush; } set { charmBrush = value; } }
        [Browsable(false)] public string CharmBrushSerialize { get { return Serialize.BrushToString(charmBrush); } set { charmBrush = Serialize.StringToBrush(value); } }
        #endregion

        //=====================================================================
        #region Properties — Line widths & styles
        //=====================================================================
        [NinjaScriptProperty] [Range(1, 10)] [Display(Name = "Call Wall width", Order = 1, GroupName = "3. Line Styles")]
        public int CallWallWidth { get { return callWallWidth; } set { callWallWidth = Math.Max(1, value); } }
        [NinjaScriptProperty] [Display(Name = "Call Wall style", Order = 2, GroupName = "3. Line Styles")]
        public DashStyleHelper CallWallStyle { get { return callWallStyle; } set { callWallStyle = value; } }

        [NinjaScriptProperty] [Range(1, 10)] [Display(Name = "Put Wall width", Order = 3, GroupName = "3. Line Styles")]
        public int PutWallWidth { get { return putWallWidth; } set { putWallWidth = Math.Max(1, value); } }
        [NinjaScriptProperty] [Display(Name = "Put Wall style", Order = 4, GroupName = "3. Line Styles")]
        public DashStyleHelper PutWallStyle { get { return putWallStyle; } set { putWallStyle = value; } }

        [NinjaScriptProperty] [Range(1, 10)] [Display(Name = "Secondary Wall width", Order = 5, GroupName = "3. Line Styles")]
        public int SecondaryWallWidth { get { return secondaryWallWidth; } set { secondaryWallWidth = Math.Max(1, value); } }
        [NinjaScriptProperty] [Display(Name = "Secondary Wall style", Order = 6, GroupName = "3. Line Styles")]
        public DashStyleHelper SecondaryWallStyle { get { return secondaryWallStyle; } set { secondaryWallStyle = value; } }

        [NinjaScriptProperty] [Range(1, 10)] [Display(Name = "Gamma Flip width", Order = 7, GroupName = "3. Line Styles")]
        public int GammaFlipWidth { get { return gammaFlipWidth; } set { gammaFlipWidth = Math.Max(1, value); } }
        [NinjaScriptProperty] [Display(Name = "Gamma Flip style", Order = 8, GroupName = "3. Line Styles")]
        public DashStyleHelper GammaFlipStyle { get { return gammaFlipStyle; } set { gammaFlipStyle = value; } }

        [NinjaScriptProperty] [Range(1, 10)] [Display(Name = "VEX Flip width", Order = 9, GroupName = "3. Line Styles")]
        public int VexFlipWidth { get { return vexFlipWidth; } set { vexFlipWidth = Math.Max(1, value); } }
        [NinjaScriptProperty] [Display(Name = "VEX Flip style", Order = 10, GroupName = "3. Line Styles")]
        public DashStyleHelper VexFlipStyle { get { return vexFlipStyle; } set { vexFlipStyle = value; } }

        [NinjaScriptProperty] [Range(1, 10)] [Display(Name = "Max Pain width", Order = 11, GroupName = "3. Line Styles")]
        public int MaxPainWidth { get { return maxPainWidth; } set { maxPainWidth = Math.Max(1, value); } }
        [NinjaScriptProperty] [Display(Name = "Max Pain style", Order = 12, GroupName = "3. Line Styles")]
        public DashStyleHelper MaxPainStyle { get { return maxPainStyle; } set { maxPainStyle = value; } }

        [NinjaScriptProperty] [Range(1, 10)] [Display(Name = "Implied Move width", Order = 13, GroupName = "3. Line Styles")]
        public int ImpliedWidth { get { return impliedWidth; } set { impliedWidth = Math.Max(1, value); } }
        [NinjaScriptProperty] [Display(Name = "Implied Move style", Order = 14, GroupName = "3. Line Styles")]
        public DashStyleHelper ImpliedStyle { get { return impliedStyle; } set { impliedStyle = value; } }

        [NinjaScriptProperty] [Range(1, 10)] [Display(Name = "Charm Channel width", Order = 15, GroupName = "3. Line Styles")]
        public int CharmWidth { get { return charmWidth; } set { charmWidth = Math.Max(1, value); } }
        [NinjaScriptProperty] [Display(Name = "Charm Channel style", Order = 16, GroupName = "3. Line Styles")]
        public DashStyleHelper CharmStyle { get { return charmStyle; } set { charmStyle = value; } }
        #endregion

        //=====================================================================
        #region Properties — Display & Profile
        //=====================================================================
        [NinjaScriptProperty] [Display(Name = "Show labels", Order = 1, GroupName = "4. Display")]
        public bool ShowLabels { get { return showLabels; } set { showLabels = value; } }
        [NinjaScriptProperty] [Range(8, 20)] [Display(Name = "Label font size", Order = 2, GroupName = "4. Display")]
        public int LabelFontSize { get { return labelFontSize; } set { labelFontSize = Math.Max(8, Math.Min(20, value)); } }
        [NinjaScriptProperty] [Range(100, 5000)] [Display(Name = "Poll interval (ms)", Order = 3, GroupName = "4. Display")]
        public int PollIntervalMs
        {
            get { return pollIntervalMs; }
            set
            {
                pollIntervalMs = Math.Max(100, Math.Min(5000, value));
                var timer = _timer;
                if (timer != null) timer.Dispatcher.InvokeAsync(() =>
                { if (!_terminated && ReferenceEquals(timer, _timer)) timer.Interval = TimeSpan.FromMilliseconds(pollIntervalMs); });
            }
        }

        [NinjaScriptProperty] [Display(Name = "Show profile histogram", Order = 1, GroupName = "5. Profile")]
        public bool ShowProfile { get { return showProfile; } set { showProfile = value; } }
        [NinjaScriptProperty] [Display(Name = "View mode", Order = 2, GroupName = "5. Profile")]
        public ProfileViewMode ProfileView
        {
            // This property participates in generated indicator lookups. Shift+V
            // changes the active display only, leaving this configured key stable.
            get { return configuredProfileView; }
            set
            {
                configuredProfileView = Enum.IsDefined(typeof(ProfileViewMode), value) ? value : ProfileViewMode.GEX;
                profileViewMode = restoredProfileKey == configuredProfileView ? restoredProfileChoice : configuredProfileView;
                restoredProfileKey = null;
                _inlineLabelsDirty = true;
            }
        }

        // Preserve the active display through workspace/template restore. The
        // saved key prevents an old selection from overriding a changed setting.
        [Browsable(false)]
        public string ProfileViewSelection
        {
            get { return configuredProfileView + "|" + profileViewMode; }
            set
            {
                restoredProfileKey = null;
                if (string.IsNullOrEmpty(value)) return;
                string[] pair = value.Split('|');
                ProfileViewMode key, choice;
                if (pair.Length != 2 || !Enum.TryParse(pair[0], out key) || !Enum.TryParse(pair[1], out choice)
                    || !Enum.IsDefined(typeof(ProfileViewMode), key) || !Enum.IsDefined(typeof(ProfileViewMode), choice)
                    || pair[0] != key.ToString() || pair[1] != choice.ToString()) return;

                if (State == State.SetDefaults)
                {
                    // Either property can be deserialized first.
                    restoredProfileKey = key;
                    restoredProfileChoice = choice;
                }
                if (configuredProfileView == key)
                {
                    profileViewMode = choice;
                    _inlineLabelsDirty = true;
                }
            }
        }

        [NinjaScriptProperty] [Range(5, 100)] [Display(Name = "Max bar width %", Order = 3, GroupName = "5. Profile")]
        public int MaxBarWidthPercent { get { return maxBarWidthPercent; } set { maxBarWidthPercent = Math.Max(5, Math.Min(100, value)); } }
        [NinjaScriptProperty] [Range(1, 100)] [Display(Name = "Max bar opacity %", Order = 4, GroupName = "5. Profile")]
        public int HeatmapMaxOpacity { get { return heatmapMaxOpacity; } set { heatmapMaxOpacity = Math.Max(1, Math.Min(100, value)); } }
        [NinjaScriptProperty] [Range(0, 50)] [Display(Name = "Min bar width %", Order = 5, GroupName = "5. Profile")]
        public double MinBarWidthPct { get { return minBarWidthPct; } set { minBarWidthPct = Finite(value) ? Math.Max(0, Math.Min(50, value)) : 2.0; } }
        [NinjaScriptProperty] [Display(Name = "Show inline labels", Order = 6, GroupName = "5. Profile")]
        public bool ShowInlineExposure { get { return showInlineExposure; } set { showInlineExposure = value; _inlineLabelsDirty = true; } }
        [NinjaScriptProperty] [Display(Name = "Show spot marker", Order = 7, GroupName = "5. Profile")]
        public bool ShowSpotMarker { get { return showSpotMarker; } set { showSpotMarker = value; } }
        [NinjaScriptProperty] [Range(8, 24)] [Display(Name = "Inline label font size", Order = 8, GroupName = "5. Profile")]
        public int ProfileLabelFontSize { get { return profileLabelFontSize; } set { profileLabelFontSize = Math.Max(8, Math.Min(24, value)); } }
        #endregion

        //=====================================================================
        #region Properties — Profile colors
        //=====================================================================
        [XmlIgnore] [Display(Name = "GEX positive", Order = 1, GroupName = "6. Profile Colors")]
        public System.Windows.Media.Brush GexPosBrush { get { return gexPosBrush; } set { gexPosBrush = value; } }
        [Browsable(false)] public string GexPosBrushSerialize { get { return Serialize.BrushToString(gexPosBrush); } set { gexPosBrush = Serialize.StringToBrush(value); } }

        [XmlIgnore] [Display(Name = "GEX negative", Order = 2, GroupName = "6. Profile Colors")]
        public System.Windows.Media.Brush GexNegBrush { get { return gexNegBrush; } set { gexNegBrush = value; } }
        [Browsable(false)] public string GexNegBrushSerialize { get { return Serialize.BrushToString(gexNegBrush); } set { gexNegBrush = Serialize.StringToBrush(value); } }

        [XmlIgnore] [Display(Name = "Vanna positive", Order = 3, GroupName = "6. Profile Colors")]
        public System.Windows.Media.Brush VannaPosBrush { get { return vannaPosBrush; } set { vannaPosBrush = value; } }
        [Browsable(false)] public string VannaPosBrushSerialize { get { return Serialize.BrushToString(vannaPosBrush); } set { vannaPosBrush = Serialize.StringToBrush(value); } }

        [XmlIgnore] [Display(Name = "Vanna negative", Order = 4, GroupName = "6. Profile Colors")]
        public System.Windows.Media.Brush VannaNegBrush { get { return vannaNegBrush; } set { vannaNegBrush = value; } }
        [Browsable(false)] public string VannaNegBrushSerialize { get { return Serialize.BrushToString(vannaNegBrush); } set { vannaNegBrush = Serialize.StringToBrush(value); } }

        [XmlIgnore] [Display(Name = "Charm positive", Order = 5, GroupName = "6. Profile Colors")]
        public System.Windows.Media.Brush CharmPosBrush { get { return charmPosBrush; } set { charmPosBrush = value; } }
        [Browsable(false)] public string CharmPosBrushSerialize { get { return Serialize.BrushToString(charmPosBrush); } set { charmPosBrush = Serialize.StringToBrush(value); } }

        [XmlIgnore] [Display(Name = "Charm negative", Order = 6, GroupName = "6. Profile Colors")]
        public System.Windows.Media.Brush CharmNegBrush { get { return charmNegBrush; } set { charmNegBrush = value; } }
        [Browsable(false)] public string CharmNegBrushSerialize { get { return Serialize.BrushToString(charmNegBrush); } set { charmNegBrush = Serialize.StringToBrush(value); } }
        #endregion
    }
}
