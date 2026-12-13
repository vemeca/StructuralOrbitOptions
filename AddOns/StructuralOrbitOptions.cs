//
// Structural Orbit — Options Edition
//
// Polar coordinate visualization of Options Market Microstructure.
// Direct COM interop with thinkorswim RTD server (tos.rtd) — no Excel bridge.
//
// Geometric Blueprint:
//   Origin (0,0) = ATM strike (~0.50 Delta)
//   Radius (r)   = Moneyness / |Delta| displacement from ATM
//   Angle  (θ)   = Session progression (0° = Open, 360° = Close)
//   X = r·cos(θ),  Y = r·sin(θ)
//
// Structural Intelligence:
//   GEX Heatmap  — Gamma × DealerContracts × 100 per strike, rendered as radial heat clusters
//   SWEEP        — High volume turnover at high-GEX wall
//   EXHAUST      — IV at ±2σ limit (IV percentile extreme)
//   DECAY        — Centripetal theta pull toward ATM anchor
//
// Controls:
//   Space       — Cycle render mode (Combined → Heatmap → Trace → Calls → Puts → Split)
//   +/-/Wheel   — Zoom radius scale
//   Home        — Toggle auto-fit vs full range
//   L           — Toggle legend
//   S           — Toggle sound alerts
//   B           — Toggle ES/SPX display mode (price labels shift by live basis)
//   T           — Toggle ES trace trail visibility
//   U           — Toggle strip view (unwrapped time-vs-distance Cartesian chart)
//   R           — Reset readiness (trace preserved during RTH)
//   Shift+R     — Force-clear trace, event log, and all session state
//   F           — Toggle full-session trace view (no fade) vs tactical view (5m fade)
//   P           — Toggle structural panel visibility
//   Hover       — Inspect nearest trace dot, structural ring, strike node, or area context
//
// Installation: Documents\NinjaTrader 8\bin\Custom\AddOns\
// Access via New → Structural Orbit Options
//
// Requirements: thinkorswim desktop running with RTD enabled,
//               option symbols loaded in MarketWatch > Quotes watchlist.
//               TOSDataManager.cs in the same AddOns folder (shared RTD client and option data model).
//
#region Using declarations
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using System.Xml.Linq;
using NinjaTrader.Cbi;
using NinjaTrader.Data;
using NinjaTrader.Gui;
using NinjaTrader.Gui.Tools;
using NinjaTrader.NinjaScript;
#endregion

namespace NinjaTrader.NinjaScript.AddOns
{
	#region Orbit Level Cache — structural levels published for chart indicators

	/// <summary>
	/// Static cache that publishes computed structural levels for consumption by
	/// chart indicators. Chart indicators read this cache — they never touch
	/// OptionsChainState or TOSDataManager directly.
	///
	/// Thread-safe: the AddOn writes from its timer thread, chart indicators
	/// read from their UI threads. Volatile reference swap ensures consistency.
	/// No locks needed — single writer, multiple readers, immutable snapshots.
	/// </summary>
	internal static class OrbitLevelCache
	{
		public class Snapshot
		{
			// SPX strike prices (not ES-adjusted — chart indicator applies basis)
			public double CallWall;
			public double PutWall;
			public double SecondCallWall;
			public double SecondPutWall;
			public double GammaFlip;
			public double MaxPain;
			public double ImpliedHigh;      // ExpectedMoveUpper
			public double ImpliedLow;       // ExpectedMoveLower
			public double SpxPrice;         // UnderlyingPrice — for basis (ES - SPX)
			public double EsPrice;          // live ES futures price — authoritative for basis computation
			public double ExpectedMove;     // 1σ move in points

			// Validity flags
			public bool HasCallWall;
			public bool HasPutWall;
			public bool HasSecondCallWall;
			public bool HasSecondPutWall;
			public bool HasGammaFlip;
			public bool HasMaxPain;
			public bool HasExpectedMove;
			public bool HasCharmZero;
			public bool HasVexFlip;

			// Charm channel
			public double CharmZero;
			public double CharmUpperBound;
			public double CharmLowerBound;

			// Vanna/VEX flip
			public double VexFlip;

			// GEX dollar notional (hedging flow per 1% move)
			public double CallWallGexNotional;
			public double PutWallGexNotional;

			// ── Per-strike profile arrays (aligned to ProfileStrikes) ──
			// Raw units from OptionsChainState — consumers convert as needed.
			// Null until AddOn has computed at least one profile cycle.
			// Immutable copies — safe for concurrent indicator reads.
			public double[] ProfileStrikes;
			public double[] ProfileGEX;
			public double[] ProfileCharm;
			public double[] ProfileVanna;
			public double[] ProfileCombined;
			public double[] ProfileVolume;
			public double[] ProfileOI;

			// Normalization maxima (raw units, for histogram bar scaling)
			public double MaxAbsGEX;
			public double MaxAbsCharm;
			public double MaxAbsVanna;
			public double MaxAbsCombined;

			// Net totals
			public double NetGEX;
			public double NetCharm;
			public double NetVEX;

			// Aggregates
			public double TotalCallGEX;
			public double TotalPutGEX;
			public double TotalCallVolume;
			public double TotalPutVolume;
			public double AtmIV;          // paired IV at exact ATM strike; 0 when either side is unavailable
			public double MeanIV;         // current cross-sectional mean when >2 eligible IVs; 0 when unavailable
			public double RthMinutesRemaining;
			public bool   PriceAboveFlip;

			// Metadata: source identity and data time, never publication wall-clock time.
			public string Underlying;
			public DateTime Expiration;
			public string EsInstrumentName;
			public long SourceEpoch;
			public DateTime Timestamp;
			public long Version;
		}

		private static Snapshot _current;
		private static long _version;

		/// <summary>
		/// Read by chart indicators. Returns null if the AddOn hasn't published yet.
		/// Thread-safe — volatile read of an immutable reference.
		/// </summary>
		public static Snapshot Current { get { return Volatile.Read(ref _current); } }

		public static void Clear() { Volatile.Write(ref _current, null); }

		// A disconnected tab owns no publication. Compare the exact snapshot
		// so a subsequent publication cannot be erased between check and clear.
		internal static void ClearFor(OptionsChainState chain)
		{
			var current = Current;
			if (chain != null && current != null && current.SourceEpoch == chain.SourceEpoch)
				Interlocked.CompareExchange(ref _current, null, current);
		}

		/// <summary>
		/// Called by StructuralOrbitOptions after each RecomputeDerivedMetrics().
		/// Publishes a new immutable snapshot. Chart indicators see the update
		/// on their next read — no locks needed (volatile reference swap).
		/// Arrays are defensively copied so the snapshot stays immutable.
		/// </summary>
		public static void Publish(OptionsChainState chain, double esPrice = 0, string esInstrumentName = null)
		{
			if (chain == null) { Clear(); return; } // Explicit API reset, independent of tab lifetime.
			if (!chain.HasUsableData || !chain.HasFiniteData
				|| !chain.HasFiniteCalculatedMetrics() || !TOSDataManager.IsConnected) { ClearFor(chain); return; }
			double callNotional = chain.MaxAbsGEX > 0 ? Math.Abs(chain.CallWallGEX) * chain.UnderlyingPrice * chain.UnderlyingPrice / 100.0 : 0;
			double putNotional = chain.MaxAbsGEX > 0 ? Math.Abs(chain.PutWallGEX) * chain.UnderlyingPrice * chain.UnderlyingPrice / 100.0 : 0;
			if (double.IsNaN(callNotional) || double.IsInfinity(callNotional)
				|| double.IsNaN(putNotional) || double.IsInfinity(putNotional)
				|| double.IsNaN(esPrice) || double.IsInfinity(esPrice)) { ClearFor(chain); return; }

			// Defensive array copies — snapshot must be immutable
			double[] strikes  = CopyArray(chain.GEXProfileStrikes);
			double[] gex      = CopyArray(chain.GEXProfileValues);
			double[] charm    = CopyArray(chain.CharmProfileValues);
			double[] vanna    = CopyArray(chain.VannaProfileValues);
			double[] combined = CopyArray(chain.CombinedProfileValues);
			double[] vol      = CopyArray(chain.ProfileVolume);
			double[] oi       = CopyArray(chain.ProfileOI);

			Volatile.Write(ref _current, new Snapshot
			{
				CallWall       = chain.CallWallStrike,
				PutWall        = chain.PutWallStrike,
				SecondCallWall = chain.SecondCallWallStrike,
				SecondPutWall  = chain.SecondPutWallStrike,
				GammaFlip      = chain.GammaFlipStrike,
				MaxPain        = chain.MaxPainStrike,
				ImpliedHigh    = chain.ExpectedMoveUpper,
				ImpliedLow     = chain.ExpectedMoveLower,
				SpxPrice       = chain.UnderlyingPrice,
				EsPrice        = esPrice,
				ExpectedMove   = chain.ExpectedMove,

				HasCallWall     = chain.HasCallWall,
				HasPutWall      = chain.HasPutWall,
				HasSecondCallWall = chain.HasSecondCallWall,
				HasSecondPutWall  = chain.HasSecondPutWall,
				HasGammaFlip    = chain.HasGammaFlip,
				HasExpectedMove = chain.HasExpectedMove,
				HasMaxPain      = chain.HasMaxPain,
				HasCharmZero    = chain.HasCharmZero,
				HasVexFlip      = chain.HasVexFlip,

				CharmZero       = chain.CharmZeroStrike,
				CharmUpperBound = chain.CharmUpperBound,
				CharmLowerBound = chain.CharmLowerBound,
				VexFlip         = chain.VexFlipStrike,

				CallWallGexNotional = callNotional,
				PutWallGexNotional  = putNotional,

				// Per-strike profile arrays (raw units)
				ProfileStrikes  = strikes,
				ProfileGEX      = gex,
				ProfileCharm    = charm,
				ProfileVanna    = vanna,
				ProfileCombined = combined,
				ProfileVolume   = vol,
				ProfileOI       = oi,

				MaxAbsGEX      = chain.GEXProfileMax,
				MaxAbsCharm    = chain.CharmProfileMax,
				MaxAbsVanna    = chain.VannaProfileMax,
				MaxAbsCombined = chain.CombinedProfileMax,

				NetGEX       = chain.NetGEX,
				NetCharm     = chain.NetCharmFlow,
				NetVEX       = chain.NetVEX,

				TotalCallGEX    = chain.TotalCallGEX,
				TotalPutGEX     = chain.TotalPutGEX,
				TotalCallVolume = chain.TotalCallVolume,
				TotalPutVolume  = chain.TotalPutVolume,
				AtmIV           = ExactAtmIV(chain),
				MeanIV          = chain.MeanIV,
				RthMinutesRemaining = chain.RthMinutesRemaining,
				PriceAboveFlip  = chain.PriceAboveFlip,

				Underlying = chain.Underlying,
				Expiration = chain.ExpirationDate,
				EsInstrumentName = esInstrumentName ?? string.Empty,
				SourceEpoch = chain.SourceEpoch,
				Timestamp = chain.DataTimestampUtc,
				Version   = Interlocked.Increment(ref _version)
			});
		}

		private static double ExactAtmIV(OptionsChainState chain)
		{
			double callIV = 0, putIV = 0;
			for (int i = 0; i < chain.AllStrikes.Count; i++)
			{
				var strike = chain.AllStrikes[i];
				if (strike.Strike != chain.ATMStrike || strike.IV <= 0
					|| double.IsNaN(strike.IV) || double.IsInfinity(strike.IV)) continue;
				if (strike.IsCall) callIV = strike.IV;
				else putIV = strike.IV;
			}
			return callIV > 0 && putIV > 0 ? callIV * 0.5 + putIV * 0.5 : 0;
		}

		private static double[] CopyArray(double[] src)
		{
			if (src == null || src.Length == 0) return null;
			double[] dst = new double[src.Length];
			Array.Copy(src, dst, src.Length);
			return dst;
		}
	}

	#endregion

	#region Options Chain Manager

	/// <summary>
	/// Manages the full options chain: subscribes to RTD topics for each strike,
	/// computes Greek aggregates, GEX map, and classifies structural states.
	/// </summary>
	public class OptionsChainState
	{
		public string Underlying;
		public DateTime ExpirationDate;
		private static long _nextSourceEpoch;
		public long SourceEpoch { get; private set; }
		public double UnderlyingPrice;
		public double ATMStrike;
		public double OrbitCenter;  // Fixed at initialization — visual center of the orbit
		public int StrikeCount;
		public double StrikeSpacing;

		public readonly List<StrikeData> Calls = new List<StrikeData>(128);
		public readonly List<StrikeData> Puts = new List<StrikeData>(128);
		public readonly List<StrikeData> AllStrikes = new List<StrikeData>(256);

		// Aggregates
		public double MaxAbsGEX;
		public double TotalCallGEX, TotalPutGEX, NetGEX;
		public double GammaFlipStrike;
		public double MaxPainStrike;
		public bool HasMaxPain;            // true only when positive OI supports a max-pain calculation
		public double MeanIV, StdDevIV;
		public bool HasIVStatistics { get; private set; }
		public double TotalCallOI, TotalPutOI, PutCallRatio;
		// A measured zero is distinct from a contract still waiting for its first OI.
		private readonly HashSet<string> _observedOI = new HashSet<string>(StringComparer.Ordinal);
		internal bool HasCallOI { get; private set; }
		internal bool HasPutOI { get; private set; }
		internal bool HasOpenInterest(StrikeData strike) { return _observedOI.Contains(strike.Symbol); }
		public double TotalCallVolume, TotalPutVolume;

		// Wall identification — highest |GEX| call strike and put strike
		public double CallWallStrike, CallWallGEX;
		public double PutWallStrike, PutWallGEX;
		public bool   HasCallWall, HasPutWall;     // true only when real GEX data exists
		// Secondary walls — runner-up GEX concentration on each side
		public double SecondCallWallStrike, SecondCallWallGEX;
		public double SecondPutWallStrike, SecondPutWallGEX;
		public bool   HasSecondCallWall, HasSecondPutWall;
		public double DistToCallWall;
		public double DistToPutWall;
		public double NearestWallDist;
		public string NearestWallLabel;
		public double NearestWallStrike;    // raw strike for DP() at display time
		public bool NearestWallIsCall;      // true = call wall, false = put wall
		public bool   PriceAboveFlip;
		public bool   HasGammaFlip;                // true only when cumulative GEX actually crosses zero
		public bool   HasExpectedMove;             // true only when ATM marks are populated

		// IV Skew — ATM call IV vs put IV
		public double ATMCallIV, ATMPutIV, IVSkew;
		internal bool HasIVSkew { get { return ATMCallIV > 0.001 && ATMPutIV > 0.001; } }

		// Expected Move — ATM straddle defines today's statistical boundary
		public double ExpectedMove;        // ATM call mark + ATM put mark
		public double ExpectedMoveUpper;   // spot + EM
		public double ExpectedMoveLower;   // spot - EM

		// Dealer Delta Exposure — net directional pressure from dealer hedging
		public double DealerNetDelta;      // positive = dealers long delta (sell pressure)
		                                   // negative = dealers short delta (buy pressure)

		// Charm — dDelta/dTime across the chain
		public double CharmZeroStrike;    // price where net charm-weighted flow crosses zero
		public double CharmUpperBound;    // upper edge of charm concentration bubble
		public double CharmLowerBound;    // lower edge of charm concentration bubble
		public double NetCharmFlow;       // aggregate charm × DealerContracts × 100 (Δ change per trading year)
		public bool   HasCharmZero;

		// Vanna Exposure (VEX) — dDelta/dIV across the chain
		public double VexFlipStrike;      // price where aggregate vanna-driven flow crosses zero
		public double NetVEX;             // aggregate dollar VEX (positive = dealer delta rises → destabilizing)
		public bool   HasVexFlip;

		// GEX Profile — per-strike net GEX for the profile bar
		public double[] GEXProfileStrikes;
		public double[] GEXProfileValues;
		public double GEXProfileMax;       // for normalization

		// Charm Profile — per-strike charm exposure (aligned to GEXProfileStrikes)
		public double[] CharmProfileValues;
		public double CharmProfileMax;

		// Vanna Profile — per-strike VEX (aligned to GEXProfileStrikes)
		public double[] VannaProfileValues;
		public double VannaProfileMax;

		// Combined Profile — GEX + charm×S + vanna (aligned to GEXProfileStrikes)
		public double[] CombinedProfileValues;
		public double CombinedProfileMax;

		// Per-strike volume and OI (aligned to GEXProfileStrikes)
		public double[] ProfileVolume;
		public double[] ProfileOI;

		// 0DTE Decay acceleration — gamma/theta intensity relative to session position
		public double DecayIntensity;      // 0-1, accelerates nonlinearly toward close

		// ═══════════════════════════════════════════════════════════
		// STRUCTURAL TILT — Directional propensity composite
		// Negative = pulled toward put wall.  Positive = pulled toward call wall.
		// Range: approximately -1.0 to +1.0
		// ═══════════════════════════════════════════════════════════
		public double StructuralTilt;       // composite score
		public string TiltReason;           // dominant factor driving the tilt

		// Component scores (each normalized -1 to +1)
		public double TiltGEXAsymmetry;     // GEX mass above vs below price
		public double TiltDealerDelta;      // dealer hedging directional pressure
		public double TiltIVSkew;           // put/call IV imbalance
		public double TiltVolumeFlow;       // call vs put volume ratio
		public double TiltProximity;        // which wall is closer (gravitational pull)
		public double TiltGammaRegime;      // above/below flip = regime character

		// GEX mass split — for display
		public double GEXAbovePrice;        // total positive GEX above current price
		public double GEXBelowPrice;        // total positive GEX below current price
		public double GEXNegAbove;          // total negative GEX above (amplification above)
		public double GEXNegBelow;          // total negative GEX below (amplification below)

		// Path of least resistance
		public string PathOfLeastResistance; // "UPWARD" / "DOWNWARD" / "BALANCED"
		public string PathReason;

		// Session timing
		public double RthMinutesRemaining;

		// Session — all times in Eastern (market timezone)
		public TimeSpan RthOpen = new TimeSpan(9, 30, 0);
		public TimeSpan RthClose = new TimeSpan(16, 0, 0);
		private static readonly TimeZoneInfo _easternTZ;
		public static TimeZoneInfo EasternTZ { get { return _easternTZ; } }

		static OptionsChainState()
		{
			try { _easternTZ = TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time"); }
			catch { try { _easternTZ = TimeZoneInfo.FindSystemTimeZoneById("America/New_York"); } catch { _easternTZ = TimeZoneInfo.Local; } }
		}

		/// <summary>Get current time in Eastern timezone.</summary>
		public static DateTime NowEastern
		{
			get { return TimeZoneInfo.ConvertTime(DateTime.Now, _easternTZ); }
		}

		private static readonly string[] _fields =
			{ "DELTA", "GAMMA", "THETA", "VEGA", "IMPL_VOL", "OPEN_INT", "VOLUME",
			  "LAST", "BID", "ASK", "MARK" };

		// Pre-computed RTD key for the underlying LAST price
		private string _underlyingLastKey;
		public DateTime DataTimestampUtc { get; private set; }
		public DateTime OptionDataTimestampUtc { get; private set; }
		public bool HasUsableData { get; private set; }
		public bool HasFiniteData { get; private set; } = true;
		private bool _numericalRecoveryPending;

		// Reusable dictionaries — avoid per-tick allocation
		private readonly SortedDictionary<double, double> _sortedGexByStrike = new SortedDictionary<double, double>();
		private readonly SortedDictionary<double, double> _sortedCharmByStrike = new SortedDictionary<double, double>();
		private readonly SortedDictionary<double, double> _sortedVexByStrike = new SortedDictionary<double, double>();
		// OI-only GEX/Charm/VEX for cumulative boundary scans (flip, charm zero, VEX flip)
		// Per SqueezeMetrics framework: regime boundaries derive from established positioning (OI), not intraday flow
		private readonly SortedDictionary<double, double> _sortedOiGexByStrike = new SortedDictionary<double, double>();
		private readonly SortedDictionary<double, double> _sortedOiCharmByStrike = new SortedDictionary<double, double>();
		private readonly SortedDictionary<double, double> _sortedOiVexByStrike = new SortedDictionary<double, double>();
		private readonly SortedDictionary<double, bool> _maxPainCandidates = new SortedDictionary<double, bool>();

		// Throttle timestamps for expensive computations
		private DateTime _lastGexProfileTime, _lastTiltTime;
		private const double SLOW_COMPUTE_INTERVAL_SEC = 1.0;  // 1/sec for expensive ops

		/// <summary>
		/// Build OCC option symbol for TOS RTD.
		/// Format: .{ROOT}{YYMMDD}{C/P}{STRIKE}
		/// SPX always uses the SPXW (PM-settled) root: SPXW lists on every trading day
		/// including third Fridays (Cboe Expiration Friday P.M. program), while the
		/// AM-settled traditional SPX series stops trading the Thursday BEFORE its own
		/// expiration — subscribing it on a third-Friday 0DTE yields a dead chain.
		/// </summary>
		public static string BuildOptionSymbol(string root, DateTime expiration,
			bool isCall, double strike)
		{
			string prefix = root;
			if (root == "SPX")
				prefix = "SPXW";

			return string.Format(".{0}{1}{2}{3}",
				prefix,
				expiration.ToString("yyMMdd", CultureInfo.InvariantCulture),
				isCall ? "C" : "P",
				strike.ToString("0.########", CultureInfo.InvariantCulture));
		}

		internal string FormatStrike(double price)
		{
			// The seed and an ES-adjusted level can be fractional on a whole-point grid.
			return price.ToString("0.########", CultureInfo.CurrentCulture);
		}

		public static bool TryValidateStrikeGridInputs(int count, double spacing, out string error)
		{
			error = null;
			if (count < 1 || count > 100) { error = "Strike count must be between 1 and 100"; return false; }
			if (!IsFinitePositive(spacing) || !IsFinitePositive((count + 1.0) * spacing) || !IsRepresentableStrike(spacing))
			{ error = "Spacing cannot form distinct finite option strikes"; return false; }
			return true;
		}

		// Use the same decimal identity for both sides of a provider contract,
		// including an ATM that moves onto an already subscribed strike.
		private static double EncodedPrice(double price, string format = "0.########")
		{
			double encoded;
			return double.TryParse(price.ToString(format, CultureInfo.InvariantCulture),
				NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out encoded) ? encoded : double.NaN;
		}

		private static double GridCenterIndex(double price, double spacing)
		{
			double units = price / spacing;
			double lower = Math.Floor(units);
			// A decimal half-cell needs one more place than the symbol itself.
			// Compare the unrounded spot, so the two neighbors of a tie stay distinct.
			if (spacing != Math.Truncate(spacing) && Math.Abs(units - lower - 0.5) < 0.25)
			{
				double midpoint = EncodedPrice((lower + 0.5) * spacing, "0.#########");
				if (price < midpoint) return lower;
				if (price > midpoint) return lower + 1;
				if (price == midpoint) return Math.Round(lower + 0.5);
			}
			return Math.Round(units);
		}

		private static bool IsRepresentableStrike(double strike)
		{
			if (!IsFinitePositive(strike)) return false;
			double encoded = EncodedPrice(strike);
			if (!IsFinitePositive(encoded)) return false;
			// Permit ordinary binary rounding noise, but not loss of strike precision in the RTD symbol.
			double tolerance = Math.Abs(strike) * (8.0 * 2.2204460492503131e-16);
			return Math.Abs(encoded - strike) <= tolerance;
		}

		public static bool TryValidateStrikeGrid(string underlying, double price, DateTime expiration,
			int count, double spacing, out string error)
		{
			if (!TryValidateStrikeGridInputs(count, spacing, out error)) return false;
			if (string.IsNullOrWhiteSpace(underlying) || !IsFinitePositive(price))
			{ error = "A valid underlying and positive finite price are required"; return false; }
			// Offset the grid index before scaling. Subtracting two large prices
			// can otherwise destroy precision at the low end of a valid grid.
			double centerIndex = GridCenterIndex(price, spacing);
			double center = centerIndex * spacing;
			double lower = (centerIndex - count) * spacing, upper = (centerIndex + count) * spacing;
			if (!IsFinitePositive(center) || double.IsNaN(lower) || double.IsInfinity(lower) || !IsFinitePositive(upper))
			{ error = "Spacing produces an invalid center or endpoint"; return false; }
			var strikes = new HashSet<double>();
			var symbols = new HashSet<string>(StringComparer.Ordinal);
			for (int index = -count; index <= count; index++)
			{
				double strike = (centerIndex + index) * spacing;
				if (double.IsNaN(strike) || double.IsInfinity(strike))
				{ error = "Spacing produces a nonfinite strike"; return false; }
				if (strike <= 0) continue; // Preserve the established omission of nonpositive strikes.
				double encoded = EncodedPrice(strike);
				if (!IsRepresentableStrike(strike) || !strikes.Add(encoded)
					|| !symbols.Add(BuildOptionSymbol(underlying, expiration, true, encoded))
					|| !symbols.Add(BuildOptionSymbol(underlying, expiration, false, encoded)))
				{ error = "Spacing produces duplicate or unrepresentable option strikes"; return false; }
			}
			if (strikes.Count == 0) { error = "No positive option strikes were generated"; return false; }
			return true;
		}

		/// <summary>
		/// Initialize the chain: generate strikes around ATM, subscribe to all RTD topics.
		/// </summary>
		public void Initialize(string underlying, double price, DateTime expiration,
			int numStrikes, double strikeSpacing)
		{
			string gridError;
			if (!TryValidateStrikeGrid(underlying, price, expiration, numStrikes, strikeSpacing, out gridError))
				throw new ArgumentException(gridError, "strikeSpacing");
			Underlying = underlying;
			ExpirationDate = expiration.Date;
			SourceEpoch = Interlocked.Increment(ref _nextSourceEpoch);
			UnderlyingPrice = price;
			StrikeCount = numStrikes;
			StrikeSpacing = strikeSpacing;

			double centerIndex = GridCenterIndex(price, strikeSpacing);
			ATMStrike = EncodedPrice(centerIndex * strikeSpacing);
			OrbitCenter = ATMStrike;  // Lock visual center for the session

			// Pre-compute the underlying LAST key
			_underlyingLastKey = "LAST|" + underlying;

			Calls.Clear();
			Puts.Clear();
			AllStrikes.Clear();
			_observedOI.Clear();
			HasCallOI = HasPutOI = false;

			for (int i = -numStrikes; i <= numStrikes; i++)
			{
				double strike = (centerIndex + i) * strikeSpacing;
				if (strike <= 0) continue;
				strike = EncodedPrice(strike);

				int dte = Math.Max(0, (int)(expiration.Date - NowEastern.Date).TotalDays);

				var call = new StrikeData
				{
					Strike = strike, IsCall = true,
					Symbol = BuildOptionSymbol(underlying, expiration, true, strike),
					Expiration = expiration, DTE = dte
				};
				// Pre-compute RTD lookup keys — one-time cost, eliminates 11 string allocs per strike per tick
				call.RtdKeys = new string[_fields.Length];
				for (int f = 0; f < _fields.Length; f++)
					call.RtdKeys[f] = _fields[f] + "|" + call.Symbol;
				Calls.Add(call);
				AllStrikes.Add(call);

				var put = new StrikeData
				{
					Strike = strike, IsCall = false,
					Symbol = BuildOptionSymbol(underlying, expiration, false, strike),
					Expiration = expiration, DTE = dte
				};
				put.RtdKeys = new string[_fields.Length];
				for (int f = 0; f < _fields.Length; f++)
					put.RtdKeys[f] = _fields[f] + "|" + put.Symbol;
				Puts.Add(put);
				AllStrikes.Add(put);

				// Subscribe to all RTD fields for both call and put
				for (int f = 0; f < _fields.Length; f++)
				{
					TOSDataManager.Subscribe(_fields[f], call.Symbol, this);
					TOSDataManager.Subscribe(_fields[f], put.Symbol, this);
				}
			}

			// Subscribe to underlying price
			TOSDataManager.Subscribe("LAST", underlying, this);

		}

		/// <summary>
		/// Re-request every topic of this chain that is not registered with the RTD server:
		/// a subscription the server refused, or all of them after another tool restarted the
		/// shared connection. Nothing else retries them. Returns the number re-requested.
		/// </summary>
		public int ResubscribeMissing()
		{
			if (!TOSDataManager.IsConnected) return 0;
			int requested = 0;
			for (int i = 0; i < AllStrikes.Count; i++)
			{
				var s = AllStrikes[i];
				for (int f = 0; f < s.RtdKeys.Length; f++)
				{
					if (TOSDataManager.IsSubscribed(s.RtdKeys[f], this)) continue;
					TOSDataManager.Subscribe(_fields[f], s.Symbol, this);
					requested++;
				}
			}
			if (_underlyingLastKey != null && !TOSDataManager.IsSubscribed(_underlyingLastKey, this))
			{ TOSDataManager.Subscribe("LAST", Underlying, this); requested++; }
			return requested;
		}

		/// <summary>Read raw RTD values into strike fields. Does NOT compute derived metrics.</summary>
		public void RefreshRawRTD(bool readGreeks, bool readOI)
		{
			// Update underlying price AND ATMStrike (for analytical calculations)
			// OrbitCenter stays locked (for visual positioning)
			double up = TOSDataManager.GetDoubleByKey(_underlyingLastKey, UnderlyingPrice);
			if (up > 0) UnderlyingPrice = up;
			if (StrikeSpacing > 0)
				ATMStrike = EncodedPrice(GridCenterIndex(UnderlyingPrice, StrikeSpacing) * StrikeSpacing);

			// Hoist volume weight — compute once, not per-strike
			// (avoids 102 timezone conversions per tick)
			DateTime easternNow = NowEastern;
			double volumeWeight0DTE;
			{
				double hour = easternNow.Hour + easternNow.Minute / 60.0;
				double sessionProgress = Math.Max(0, Math.Min(1, (hour - 9.5) / 6.5));
				volumeWeight0DTE = 0.85 - sessionProgress * 0.50;
			}

			DateTime underlyingStamp = TOSDataManager.GetLastUpdateUtc(_underlyingLastKey);
			DateTime optionStamp = default(DateTime);
			int validContributors = 0;
			double sumIV = 0, sumIV2 = 0, firstIV = 0; int ivCount = 0;
			bool uniformIV = true;
			MaxAbsGEX = 0;
			TotalCallGEX = 0; TotalPutGEX = 0;
			TotalCallOI = 0; TotalPutOI = 0;
			TotalCallVolume = 0; TotalPutVolume = 0;

			for (int i = 0; i < AllStrikes.Count; i++)
			{
				var s = AllStrikes[i];
				s.DTE = Math.Max(0, (int)(s.Expiration.Date - easternNow.Date).TotalDays);
				bool coreValid = s.Expiration.Date >= easternNow.Date;
				for (int f = 0; f < s.RtdKeys.Length; f++)
				{
					DateTime updated = TOSDataManager.GetLastUpdateUtc(s.RtdKeys[f]);
					if (updated > optionStamp) optionStamp = updated;
					if (f <= 6 && !TOSDataManager.IsValueValid(s.RtdKeys[f])) coreValid = false;
				}
				bool refreshStrike = coreValid && !s.HasValidCoreData;
				s.HasValidCoreData = coreValid;
				// A strike with an unusable field keeps its last good values (every read below
				// retains them) and never disqualifies the chain: far-from-the-money contracts
				// routinely report no implied volatility, and TOS blanks single fields for a tick.
				if (coreValid) { s.HadValidCoreData = true; validContributors++; }

				// ── Fast fields — every tick (250ms) ──
				s.Volume       = TOSDataManager.GetDoubleByKey(s.RtdKeys[6], s.Volume);
				s.Last         = TOSDataManager.GetDoubleByKey(s.RtdKeys[7], s.Last);
				s.Bid          = TOSDataManager.GetDoubleByKey(s.RtdKeys[8], s.Bid);
				s.Ask          = TOSDataManager.GetDoubleByKey(s.RtdKeys[9], s.Ask);
				s.Mark         = TOSDataManager.GetDoubleByKey(s.RtdKeys[10], s.Mark);

				s.HasValidQuote = TOSDataManager.IsValueValid(s.RtdKeys[8]) && TOSDataManager.IsValueValid(s.RtdKeys[9])
					&& s.Bid >= 0 && s.Ask > 0 && s.Ask >= s.Bid;

				// ── Slow fields — every 4th tick (~1s) ──
				if (readGreeks || refreshStrike)
				{
					s.Delta    = TOSDataManager.GetDoubleByKey(s.RtdKeys[0], s.Delta);
					s.Gamma    = TOSDataManager.GetDoubleByKey(s.RtdKeys[1], s.Gamma);
					s.Theta    = TOSDataManager.GetDoubleByKey(s.RtdKeys[2], s.Theta);
					s.Vega     = TOSDataManager.GetDoubleByKey(s.RtdKeys[3], s.Vega);
					s.IV       = TOSDataManager.GetDoubleByKey(s.RtdKeys[4], s.IV);
					if (s.IV < 0.001) s.IV = s.PrevIV;  // keep last valid IV if TOS flickers
					else s.PrevIV = s.IV;
				}

				// ── OI field — every 40th tick (~10s) ──
				if (readOI || refreshStrike)
				{
					double oi = TOSDataManager.GetDoubleByKey(s.RtdKeys[5], double.NaN);
					if (FiniteValue(oi) && oi >= 0)
					{
						s.OpenInterest = oi;
						_observedOI.Add(s.Symbol);
						if (s.IsCall) HasCallOI = true;
						else HasPutOI = true;
					}
				}

				bool volumeValid = TOSDataManager.IsValueValid(s.RtdKeys[6]);
				s.VolumeDelta = (s.HasVolumeBaseline && volumeValid && s.Volume >= s.PrevVolume)
					? s.Volume - s.PrevVolume : 0;
				if (volumeValid)
				{
					s.PrevVolume = s.Volume;
					s.HasVolumeBaseline = true;
				}

				// ── Flow-implied dealer position (stateless, every tick) ──
				// Uses cached Greeks + fresh Volume. Weight hoisted above.
				double weight = s.DTE == 0 ? volumeWeight0DTE : 0.10;
				s.DealerContracts = s.OpenInterest + s.Volume * weight;

				s.ComputeGEX();

				double absGex = Math.Abs(s.GEX);
				if (absGex > MaxAbsGEX) MaxAbsGEX = absGex;

				if (s.IsCall)
				{ TotalCallGEX += s.GEX; TotalCallOI += s.OpenInterest; TotalCallVolume += s.Volume; }
				else
				{ TotalPutGEX += s.GEX; TotalPutOI += s.OpenInterest; TotalPutVolume += s.Volume; }

				if (s.IV > 0.001)
				{
					if (ivCount == 0) firstIV = s.IV;
					else if (s.IV != firstIV) uniformIV = false;
					sumIV += s.IV; sumIV2 += s.IV * s.IV; ivCount++;
				}
			}

			OptionDataTimestampUtc = optionStamp;
			// Data time = the most recent accepted update on any topic of this chain. RTD delivers
			// changes only, so the index and the options each go quiet on their own schedule.
			DataTimestampUtc = underlyingStamp > optionStamp ? underlyingStamp : optionStamp;
			// Usable = a valid underlying and at least one fully valid contract. One contract with
			// an unusable field no longer disqualifies every other contract.
			HasUsableData = TOSDataManager.IsConnected && TOSDataManager.IsValueValid(_underlyingLastKey)
				&& UnderlyingPrice > 0 && validContributors > 0;
			// A brief gap must not carry throttled profiles across the recovery tick.
			if (!HasUsableData) _lastTiltTime = _lastGexProfileTime = default(DateTime);
			NetGEX = TotalCallGEX + TotalPutGEX;
			PutCallRatio = TotalCallOI > 0 ? TotalPutOI / TotalCallOI : 0;

			HasIVStatistics = ivCount > 2;
			if (HasIVStatistics)
			{
				// Preserve exact equality in a flat population despite summation roundoff.
				MeanIV = uniformIV ? firstIV : sumIV / ivCount;
				double variance = uniformIV ? 0 : sumIV2 / ivCount - MeanIV * MeanIV;
				StdDevIV = variance > 0 ? Math.Sqrt(variance) : 0;
			}
			else { MeanIV = 0; StdDevIV = 0; }
			HasFiniteData = HasFiniteRawMetrics() && FiniteValue(sumIV) && FiniteValue(sumIV2);
			if (!HasFiniteData) RejectNonfiniteMetrics();
		}

		private static bool FiniteValue(double value)
		{ return !double.IsNaN(value) && !double.IsInfinity(value); }

		private static bool FiniteArray(double[] values)
		{
			if (values != null)
				for (int i = 0; i < values.Length; i++) if (!FiniteValue(values[i])) return false;
			return true;
		}

		private static bool FiniteMap(SortedDictionary<double, double> values)
		{
			double cumulative = 0;
			foreach (var value in values)
			{
				cumulative += value.Value;
				if (!FiniteValue(value.Key) || !FiniteValue(value.Value) || !FiniteValue(cumulative)) return false;
			}
			return true;
		}

		private bool HasFiniteRawMetrics()
		{
			if (!FiniteValue(UnderlyingPrice * UnderlyingPrice)
				|| !FiniteValue(TotalCallVolume + TotalPutVolume)
				|| !FiniteValue(TotalCallOI + TotalPutOI)
				|| !FiniteValue(TotalCallGEX - TotalPutGEX)
				|| !FiniteValue(UnderlyingPrice)
				|| !FiniteValue(ATMStrike)
				|| !FiniteValue(OrbitCenter)
				|| !FiniteValue(StrikeSpacing)
				|| !FiniteValue(MaxAbsGEX)
				|| !FiniteValue(TotalCallGEX)
				|| !FiniteValue(TotalPutGEX)
				|| !FiniteValue(NetGEX)
				|| !FiniteValue(MeanIV)
				|| !FiniteValue(StdDevIV)
				|| !FiniteValue(TotalCallOI)
				|| !FiniteValue(TotalPutOI)
				|| !FiniteValue(PutCallRatio)
				|| !FiniteValue(TotalCallVolume)
				|| !FiniteValue(TotalPutVolume)) return false;
			double grossDealerContracts = 0;
			for (int i = 0; i < AllStrikes.Count; i++)
			{
				var strike = AllStrikes[i];
				if (!FiniteValue(strike.Strike)
					|| !FiniteValue(strike.Delta)
					|| !FiniteValue(strike.Gamma)
					|| !FiniteValue(strike.Theta)
					|| !FiniteValue(strike.Vega)
					|| !FiniteValue(strike.IV)
					|| !FiniteValue(strike.OpenInterest)
					|| !FiniteValue(strike.Volume)
					|| !FiniteValue(strike.Last)
					|| !FiniteValue(strike.Bid)
					|| !FiniteValue(strike.Ask)
					|| !FiniteValue(strike.Mark)
					|| !FiniteValue(strike.PrevVolume)
					|| !FiniteValue(strike.PrevIV)
					|| !FiniteValue(strike.VolumeDelta)
					|| !FiniteValue(strike.DealerContracts)
					|| !FiniteValue(strike.GEX)) return false;
				grossDealerContracts += strike.DealerContracts;
			}
			return FiniteValue(grossDealerContracts * 100);
		}

		internal bool HasFiniteCalculatedMetrics()
		{
			if (!HasFiniteRawMetrics()
				|| !FiniteValue(Math.Abs(CallWallGEX) * UnderlyingPrice * UnderlyingPrice / 100.0)
				|| !FiniteValue(Math.Abs(PutWallGEX) * UnderlyingPrice * UnderlyingPrice / 100.0)
				|| !FiniteValue(GammaFlipStrike)
				|| !FiniteValue(MaxPainStrike)
				|| !FiniteValue(CallWallStrike)
				|| !FiniteValue(CallWallGEX)
				|| !FiniteValue(PutWallStrike)
				|| !FiniteValue(PutWallGEX)
				|| !FiniteValue(SecondCallWallStrike)
				|| !FiniteValue(SecondCallWallGEX)
				|| !FiniteValue(SecondPutWallStrike)
				|| !FiniteValue(SecondPutWallGEX)
				|| !FiniteValue(DistToCallWall)
				|| !FiniteValue(DistToPutWall)
				|| !FiniteValue(NearestWallDist)
				|| !FiniteValue(NearestWallStrike)
				|| !FiniteValue(ATMCallIV)
				|| !FiniteValue(ATMPutIV)
				|| !FiniteValue(IVSkew)
				|| !FiniteValue(ExpectedMove)
				|| !FiniteValue(ExpectedMoveUpper)
				|| !FiniteValue(ExpectedMoveLower)
				|| !FiniteValue(DealerNetDelta)
				|| !FiniteValue(CharmZeroStrike)
				|| !FiniteValue(CharmUpperBound)
				|| !FiniteValue(CharmLowerBound)
				|| !FiniteValue(NetCharmFlow)
				|| !FiniteValue(VexFlipStrike)
				|| !FiniteValue(NetVEX)
				|| !FiniteValue(GEXProfileMax)
				|| !FiniteValue(CharmProfileMax)
				|| !FiniteValue(VannaProfileMax)
				|| !FiniteValue(CombinedProfileMax)
				|| !FiniteValue(DecayIntensity)
				|| !FiniteValue(StructuralTilt)
				|| !FiniteValue(TiltGEXAsymmetry)
				|| !FiniteValue(TiltDealerDelta)
				|| !FiniteValue(TiltIVSkew)
				|| !FiniteValue(TiltVolumeFlow)
				|| !FiniteValue(TiltProximity)
				|| !FiniteValue(TiltGammaRegime)
				|| !FiniteValue(GEXAbovePrice)
				|| !FiniteValue(GEXBelowPrice)
				|| !FiniteValue(GEXNegAbove)
				|| !FiniteValue(GEXNegBelow)
				|| !FiniteValue(RthMinutesRemaining)
				|| !FiniteArray(GEXProfileStrikes)
				|| !FiniteArray(GEXProfileValues)
				|| !FiniteArray(CharmProfileValues)
				|| !FiniteArray(VannaProfileValues)
				|| !FiniteArray(CombinedProfileValues)
				|| !FiniteArray(ProfileVolume)
				|| !FiniteArray(ProfileOI)
				|| !FiniteMap(_sortedGexByStrike)
				|| !FiniteMap(_sortedOiGexByStrike)
				|| !FiniteMap(_sortedCharmByStrike)
				|| !FiniteMap(_sortedOiCharmByStrike)
				|| !FiniteMap(_sortedVexByStrike)
				|| !FiniteMap(_sortedOiVexByStrike)) return false;
			for (int i = 0; i < AllStrikes.Count; i++)
			{
				var strike = AllStrikes[i];
				if (!FiniteValue(strike.Charm) || !FiniteValue(strike.Vanna)
					|| !FiniteValue(strike.Moneyness) || !FiniteValue(strike.AbsDelta)) return false;
			}
			return true;
		}

		internal void RejectNonfiniteMetrics()
		{
			HasFiniteData = false;
			HasUsableData = false;
			_numericalRecoveryPending = true;
			_lastTiltTime = _lastGexProfileTime = default(DateTime);
			// Re-read every tier after a numerical fault; retained overflowed values
			// must not delay recovery when valid replacements are already available.
			for (int i = 0; i < AllStrikes.Count; i++) AllStrikes[i].HasValidCoreData = false;
		}

		/// <summary>Recompute all metrics that depend on UnderlyingPrice.
		/// Call AFTER spot price is finalized (ES-derived or RTD).</summary>
		public void RecomputeDerivedMetrics(bool computeMaxPain = true)
		{
			if (!HasFiniteData || !HasFiniteRawMetrics()) { RejectNonfiniteMetrics(); return; }
			// Recompute ATMStrike from final spot
			if (StrikeSpacing > 0)
				ATMStrike = EncodedPrice(GridCenterIndex(UnderlyingPrice, StrikeSpacing) * StrikeSpacing);

			// Recompute per-strike moneyness with final spot
			for (int i = 0; i < AllStrikes.Count; i++)
				AllStrikes[i].ComputeMoneyness(UnderlyingPrice);

			// Derived analytics — all use UnderlyingPrice
			ComputeGammaFlip();
			ComputeWalls();
			ComputeIVSkew();
			ComputeDistances();
			ComputeSessionTiming();
			ComputeExpectedMove();
			ComputeDealerDelta();

			// MaxPain — OI-dependent, only recompute on OI tick
			if (computeMaxPain)
				ComputeMaxPain();

			ClassifyAll();

			// Throttled computations
			DateTime now = DateTime.UtcNow;
			if ((now - _lastTiltTime).TotalSeconds >= SLOW_COMPUTE_INTERVAL_SEC)
			{ ComputeDecayIntensity(); ComputeStructuralTilt(); ComputeCharmLevels(); ComputeVannaLevels(); _lastTiltTime = now; }
			if ((now - _lastGexProfileTime).TotalSeconds >= SLOW_COMPUTE_INTERVAL_SEC)
			{ ComputeGEXProfile(); _lastGexProfileTime = now; }
			if (!HasFiniteCalculatedMetrics()) RejectNonfiniteMetrics();
			else if (HasFiniteData) _numericalRecoveryPending = false;
		}

		/// <summary>Legacy combined method — calls both raw + derived.</summary>
		public void RefreshFromRTD()
		{
			RefreshRawRTD(true, true);  // full refresh
			RecomputeDerivedMetrics();
		}

		/// <summary>Fast-path recomputation — DealerNetDelta + distances (for trace dots on every tick).
		/// Uses cached Delta + fresh DealerContracts from fast field refresh.</summary>
		public void RecomputeFastMetrics()
		{
			if (!HasFiniteData || !HasFiniteRawMetrics()) { RejectNonfiniteMetrics(); return; }
			if (_numericalRecoveryPending) { RecomputeDerivedMetrics(); return; }
			ComputeDealerDelta();
			ComputeDistances();
			if (!HasFiniteCalculatedMetrics()) RejectNonfiniteMetrics();
		}

		private void ComputeWalls()
		{
			CallWallStrike = ATMStrike; CallWallGEX = 0; HasCallWall = false;
			PutWallStrike = ATMStrike; PutWallGEX = 0; HasPutWall = false;
			SecondCallWallStrike = 0; SecondCallWallGEX = 0; HasSecondCallWall = false;
			SecondPutWallStrike = 0; SecondPutWallGEX = 0; HasSecondPutWall = false;

			// Reuse _sortedGexByStrike from ComputeGammaFlip (same tick, same data)
			double bestCallGex = 0, bestPutGex = 0;
			double secondCallGex = 0, secondPutGex = 0;
			foreach (var kv in _sortedGexByStrike)
			{
				if (kv.Key >= UnderlyingPrice && kv.Value > 0)
				{
					if (kv.Value > bestCallGex)
					{
						// Current best becomes second
						secondCallGex = bestCallGex;
						SecondCallWallStrike = CallWallStrike;
						SecondCallWallGEX = CallWallGEX;
						if (bestCallGex > 0) HasSecondCallWall = true;
						// New best
						bestCallGex = kv.Value;
						CallWallStrike = kv.Key; CallWallGEX = kv.Value; HasCallWall = true;
					}
					else if (kv.Value > secondCallGex)
					{
						secondCallGex = kv.Value;
						SecondCallWallStrike = kv.Key; SecondCallWallGEX = kv.Value; HasSecondCallWall = true;
					}
				}
				if (kv.Key <= UnderlyingPrice && kv.Value < 0)
				{
					if (kv.Value < bestPutGex)
					{
						secondPutGex = bestPutGex;
						SecondPutWallStrike = PutWallStrike;
						SecondPutWallGEX = PutWallGEX;
						if (bestPutGex < 0) HasSecondPutWall = true;
						bestPutGex = kv.Value;
						PutWallStrike = kv.Key; PutWallGEX = kv.Value; HasPutWall = true;
					}
					else if (kv.Value < secondPutGex)
					{
						secondPutGex = kv.Value;
						SecondPutWallStrike = kv.Key; SecondPutWallGEX = kv.Value; HasSecondPutWall = true;
					}
				}
			}
		}

		private void ComputeIVSkew()
		{
			ATMCallIV = 0; ATMPutIV = 0; IVSkew = 0;
			double bestCallDist = double.MaxValue, bestPutDist = double.MaxValue;

			for (int i = 0; i < AllStrikes.Count; i++)
			{
				var s = AllStrikes[i];
				double dist = Math.Abs(s.Strike - ATMStrike);
				if (s.IsCall && dist < bestCallDist && s.IV > 0.001)
				{ bestCallDist = dist; ATMCallIV = s.IV; }
				else if (!s.IsCall && dist < bestPutDist && s.IV > 0.001)
				{ bestPutDist = dist; ATMPutIV = s.IV; }
			}
			// Skew = put IV - call IV (positive = fear skew, puts more expensive)
			// Only compute when both sides have IV data — otherwise 0 vs value is misleading
			if (HasIVSkew)
				IVSkew = ATMPutIV - ATMCallIV;
		}

		private void ComputeDistances()
		{
			DistToCallWall = HasCallWall ? CallWallStrike - UnderlyingPrice : double.MaxValue;
			DistToPutWall = HasPutWall ? UnderlyingPrice - PutWallStrike : double.MaxValue;
			PriceAboveFlip = UnderlyingPrice >= GammaFlipStrike;

			if (HasCallWall && HasPutWall)
			{
				if (Math.Abs(DistToCallWall) <= Math.Abs(DistToPutWall))
				{ NearestWallDist = Math.Abs(DistToCallWall); NearestWallStrike = CallWallStrike; NearestWallIsCall = true; NearestWallLabel = "CALL " + FormatStrike(CallWallStrike); }
				else
				{ NearestWallDist = Math.Abs(DistToPutWall); NearestWallStrike = PutWallStrike; NearestWallIsCall = false; NearestWallLabel = "PUT " + FormatStrike(PutWallStrike); }
			}
			else if (HasCallWall)
			{ NearestWallDist = Math.Abs(DistToCallWall); NearestWallStrike = CallWallStrike; NearestWallIsCall = true; NearestWallLabel = "CALL " + FormatStrike(CallWallStrike); }
			else if (HasPutWall)
			{ NearestWallDist = Math.Abs(DistToPutWall); NearestWallStrike = PutWallStrike; NearestWallIsCall = false; NearestWallLabel = "PUT " + FormatStrike(PutWallStrike); }
			else
			{ NearestWallDist = 0; NearestWallStrike = 0; NearestWallIsCall = false; NearestWallLabel = "—"; }
		}

		private void ComputeSessionTiming()
		{
			TimeSpan now = NowEastern.TimeOfDay;  // RTH times are Eastern
			if (now >= RthOpen && now < RthClose)
				RthMinutesRemaining = (RthClose - now).TotalMinutes;
			else if (now < RthOpen)
				RthMinutesRemaining = (RthClose - RthOpen).TotalMinutes;
			else
				RthMinutesRemaining = 0;
		}

		private void ComputeExpectedMove()
		{
			// A straddle requires both marks at the SAME strike and expiration.
			// Select the nearest complete pair; a missing leg is not an expected move.
			ExpectedMove = 0;
			ExpectedMoveUpper = 0;
			ExpectedMoveLower = 0;
			HasExpectedMove = false;
			if (!IsFinitePositive(UnderlyingPrice)) return;

			double bestDist = double.MaxValue;
			for (int i = 0; i < AllStrikes.Count; i++)
			{
				var call = AllStrikes[i];
				if (!call.IsCall || !HasUsableMark(call)) continue;
				double dist = Math.Abs(call.Strike - ATMStrike);
				if (dist >= bestDist) continue;
				for (int j = 0; j < AllStrikes.Count; j++)
				{
					var put = AllStrikes[j];
					if (put.IsCall || put.Strike != call.Strike
						|| put.Expiration.Date != call.Expiration.Date || !HasUsableMark(put)) continue;
					double straddle = call.Mark + put.Mark;
					if (!IsFinitePositive(straddle)) continue;
					ExpectedMove = straddle;
					bestDist = dist;
					break;
				}
			}
			HasExpectedMove = ExpectedMove > 0.01;
			if (HasExpectedMove)
			{
				ExpectedMoveUpper = UnderlyingPrice + ExpectedMove;
				ExpectedMoveLower = UnderlyingPrice - ExpectedMove;
			}
		}

		private static bool IsFinitePositive(double value)
		{
			return value > 0 && !double.IsNaN(value) && !double.IsInfinity(value);
		}

		private static bool HasUsableMark(StrikeData strike)
		{
			if (!IsFinitePositive(strike.Mark)) return false;
			// Retained last-good marks remain visible, but an invalid current RTD payload
			// cannot establish a complete live straddle. Detached fixtures have no RTD keys.
			return strike.RtdKeys == null || (strike.RtdKeys.Length > 10
				&& TOSDataManager.IsValueValid(strike.RtdKeys[10]));
		}

		private void ComputeDealerDelta()
		{
			// Dealer delta = sum of (delta × DealerContracts × 100) across all strikes
			// DealerContracts = OI baseline + volume-weighted intraday exposure (unsigned, sign in formula)
			// Convention: negative = dealers short delta (will buy to hedge)
			//             positive = dealers long delta (will sell to hedge)
			double netDelta = 0;
			for (int i = 0; i < AllStrikes.Count; i++)
			{
				var s = AllStrikes[i];
				netDelta -= s.Delta * s.DealerContracts * 100;
			}
			DealerNetDelta = netDelta;
		}

		private void ComputeCharmLevels()
		{
			// Charm = dDelta/dt (how delta changes as calendar time advances)
			// Formula (Black-Scholes, r≈0, q=0 for 0DTE):
			//   charm = N'(d1) × d2 / (2T)
			// where T = time to expiry in years, d1/d2 = standard BS terms
			//
			// Sign convention:
			//   OTM calls (d2 < 0): charm < 0 → delta decays → dealers sell hedge → selling pressure
			//   OTM puts  (d2 > 0): charm > 0 → |delta| decays → dealers buy back hedge → buying pressure
			//   Both forces push price TOWARD the charm zero line
			//
			// Charm exposure per strike = charm × DealerContracts × 100 (same scale as GEX)

			HasCharmZero = false;
			CharmZeroStrike = ATMStrike;
			CharmUpperBound = ATMStrike;
			CharmLowerBound = ATMStrike;
			NetCharmFlow = 0;
			_sortedCharmByStrike.Clear();
			_sortedOiCharmByStrike.Clear();
			for (int i = 0; i < AllStrikes.Count; i++) AllStrikes[i].Charm = 0;
			if (!IsFinitePositive(UnderlyingPrice) || AllStrikes.Count == 0) return;

			// Preserve the 252-day / 390-minute model, including the selected expiry.
			DateTime easternNow = NowEastern;
			double sqrt2pi = Math.Sqrt(2.0 * Math.PI);
			double S = UnderlyingPrice;

			// Compute charm per strike and build aggregated charm-by-strike
			double totalCharmFlow = 0;

			for (int i = 0; i < AllStrikes.Count; i++)
			{
				var s = AllStrikes[i];
				double K = s.Strike;
				double sigma = s.IV;
				double minsLeft = MinutesToExpiration(s.Expiration, easternNow);
				if (!IsFinitePositive(sigma) || sigma < 0.001 || !IsFinitePositive(K)
					|| !IsFinitePositive(s.DealerContracts) || minsLeft < 1) continue;
				double T = minsLeft / (390.0 * 252.0);
				double sqrtT = Math.Sqrt(T);

				double d1 = (Math.Log(S / K) + 0.5 * sigma * sigma * T) / (sigma * sqrtT);
				double d2 = d1 - sigma * sqrtT;
				double nPrimeD1 = Math.Exp(-0.5 * d1 * d1) / sqrt2pi;

				// charm = N'(d1) × d2 / (2T) — same for call and put at same strike
				s.Charm = nPrimeD1 * d2 / (2.0 * T);

				// Charm exposure: charm × DealerContracts × 100 (flow-adjusted dealer hedge change rate)
				double charmExp = s.Charm * s.DealerContracts * 100.0;
				totalCharmFlow += charmExp;

				// Aggregate by strike price (call + put at same strike) — DealerContracts-based for panel/display
				double prev;
				_sortedCharmByStrike.TryGetValue(s.Strike, out prev);
				_sortedCharmByStrike[s.Strike] = prev + charmExp;

				// OI-only charm for boundary scans (charm zero, charm bounds)
				if (s.OpenInterest > 0)
				{
					double oiCharmExp = s.Charm * s.OpenInterest * 100.0;
					double prevOi;
					_sortedOiCharmByStrike.TryGetValue(s.Strike, out prevOi);
					_sortedOiCharmByStrike[s.Strike] = prevOi + oiCharmExp;
				}
			}
			NetCharmFlow = totalCharmFlow;

			// Charm zero: cumulative scan from lowest strike — find sign change
			// Uses OI-only charm — per SM framework, structural boundaries = established positioning
			double charmCrossing;
			HasCharmZero = TryCumulativeCrossing(_sortedOiCharmByStrike, out charmCrossing);
			if (HasCharmZero) CharmZeroStrike = charmCrossing;

			// Charm bubble boundaries: strikes where |OI-only charm exposure| exceeds 10% of max
			double maxCharmExp = 0;
			foreach (var kv in _sortedOiCharmByStrike)
			{
				double absV = Math.Abs(kv.Value);
				if (absV > maxCharmExp) maxCharmExp = absV;
			}
			double boundaryThresh = maxCharmExp * 0.10;
			CharmUpperBound = ATMStrike;
			CharmLowerBound = ATMStrike;
			bool foundLower = false;
			foreach (var kv in _sortedOiCharmByStrike)
			{
				if (maxCharmExp > 0 && Math.Abs(kv.Value) >= boundaryThresh)
				{
					if (!foundLower) { CharmLowerBound = kv.Key; foundLower = true; }
					CharmUpperBound = kv.Key;
				}
			}
		}

		/// <summary>Standard normal CDF — Abramowitz & Stegun approximation (7 decimal precision).</summary>
		private static double NormCDF(double x)
		{
			if (x >= 6) return 1.0;
			if (x <= -6) return 0.0;
			bool neg = x < 0;
			if (neg) x = -x;
			double t = 1.0 / (1.0 + 0.2316419 * x);
			double nPrime = Math.Exp(-0.5 * x * x) / Math.Sqrt(2.0 * Math.PI);
			double poly = t * (0.319381530 + t * (-0.356563782 + t * (1.781477937 + t * (-1.821255978 + t * 1.330274429))));
			double cdf = 1.0 - nPrime * poly;
			return neg ? 1.0 - cdf : cdf;
		}

		/// <summary>Black-Scholes delta (r=0, q=0).</summary>
		private static double BSDelta(bool isCall, double S, double K, double T, double sigma)
		{
			if (T < 1e-10 || sigma < 0.001 || K <= 0 || S <= 0) return isCall ? (S > K ? 1.0 : 0.0) : (S < K ? -1.0 : 0.0);
			double sqrtT = Math.Sqrt(T);
			double d1 = (Math.Log(S / K) + 0.5 * sigma * sigma * T) / (sigma * sqrtT);
			return isCall ? NormCDF(d1) : NormCDF(d1) - 1.0;
		}

		private void ComputeVannaLevels()
		{
			// VEX = Vanna Exposure: how dealer delta changes when IV moves.
			// Numerical approach per SqueezeMetrics: shift IV by 1%, measure delta change.
			// Positive NetVEX = dealer option delta rises on IV increase → hedge selling / destabilizing.
			// Negative NetVEX = dealer option delta falls on IV increase → hedge buying / stabilizing.
			//
			// Convention: same as DealerNetDelta — dealer short customer's position.
			// Dealer's vanna response = -(delta_shifted - delta_current) × DealerContracts × 100 × S

			HasVexFlip = false;
			VexFlipStrike = ATMStrike;
			NetVEX = 0;
			_sortedVexByStrike.Clear();
			_sortedOiVexByStrike.Clear();
			for (int i = 0; i < AllStrikes.Count; i++) AllStrikes[i].Vanna = 0;
			if (!IsFinitePositive(UnderlyingPrice) || AllStrikes.Count == 0) return;

			double S = UnderlyingPrice;
			DateTime easternNow = NowEastern;
			double totalVEX = 0;
			const double IV_SHIFT = 0.01;  // 1% absolute IV shift

			for (int i = 0; i < AllStrikes.Count; i++)
			{
				var s = AllStrikes[i];
				double minsLeft = MinutesToExpiration(s.Expiration, easternNow);
				if (!IsFinitePositive(s.IV) || s.IV < 0.001 || !IsFinitePositive(s.DealerContracts)
					|| !IsFinitePositive(s.Strike) || minsLeft <= 0) continue;
				// Retain the prior one-minute numerical floor while the option is unexpired.
				double T = Math.Max(1.0, minsLeft) / (390.0 * 252.0);

				double deltaNow = BSDelta(s.IsCall, S, s.Strike, T, s.IV);
				double deltaShifted = BSDelta(s.IsCall, S, s.Strike, T, s.IV + IV_SHIFT);
				double vanna = deltaShifted - deltaNow;  // delta change per 1% IV increase
				s.Vanna = vanna;

				// Dealer exposure: flow-adjusted position × vanna sensitivity
				double dealerVex = -vanna * s.DealerContracts * 100.0 * S;  // dollar terms
				totalVEX += dealerVex;

				// Aggregate by strike — DealerContracts-based for panel/display
				double prev;
				_sortedVexByStrike.TryGetValue(s.Strike, out prev);
				_sortedVexByStrike[s.Strike] = prev + dealerVex;

				// OI-only VEX for flip scan
				if (s.OpenInterest > 0)
				{
					double oiVex = -vanna * s.OpenInterest * 100.0 * S;
					double prevOi;
					_sortedOiVexByStrike.TryGetValue(s.Strike, out prevOi);
					_sortedOiVexByStrike[s.Strike] = prevOi + oiVex;
				}
			}
			NetVEX = totalVEX;

			// VEX flip: cumulative scan for sign change — uses OI-only VEX
			// Per SM framework, regime boundaries = established positioning
			double vexCrossing;
			HasVexFlip = TryCumulativeCrossing(_sortedOiVexByStrike, out vexCrossing);
			if (HasVexFlip) VexFlipStrike = vexCrossing;
		}

		private void ComputeGEXProfile()
		{
			// Reuse _sortedGexByStrike from ComputeGammaFlip (same tick data)
			// It's already sorted and populated
			int n = _sortedGexByStrike.Count;

			// Reuse arrays if same size — avoid allocation
			if (GEXProfileStrikes == null || GEXProfileStrikes.Length != n)
			{
				GEXProfileStrikes     = new double[n];
				GEXProfileValues      = new double[n];
				CharmProfileValues    = new double[n];
				VannaProfileValues    = new double[n];
				CombinedProfileValues = new double[n];
				ProfileVolume         = new double[n];
				ProfileOI             = new double[n];
			}
			GEXProfileMax = 0;
			CharmProfileMax = 0;
			VannaProfileMax = 0;
			CombinedProfileMax = 0;

			double S = UnderlyingPrice > 0 ? UnderlyingPrice : 1;
			int idx = 0;
			foreach (var kv in _sortedGexByStrike)
			{
				double strike = kv.Key;
				GEXProfileStrikes[idx] = strike;
				GEXProfileValues[idx]  = kv.Value;   // raw GEX — unchanged

				double absGex = Math.Abs(kv.Value);
				if (absGex > GEXProfileMax) GEXProfileMax = absGex;

				// Charm: raw value from sorted dictionary (0 if not yet populated)
				double charmVal = 0;
				if (_sortedCharmByStrike != null)
					_sortedCharmByStrike.TryGetValue(strike, out charmVal);
				CharmProfileValues[idx] = charmVal;
				double absCharm = Math.Abs(charmVal);
				if (absCharm > CharmProfileMax) CharmProfileMax = absCharm;

				// Vanna/VEX: raw value from sorted dictionary (0 if not yet populated)
				double vannaVal = 0;
				if (_sortedVexByStrike != null)
					_sortedVexByStrike.TryGetValue(strike, out vannaVal);
				VannaProfileValues[idx] = vannaVal;
				double absVanna = Math.Abs(vannaVal);
				if (absVanna > VannaProfileMax) VannaProfileMax = absVanna;

				// Combined: dollar order book — GEX×S²/100 + Charm×S + Vanna (all $)
				double combined = kv.Value * S * S * 0.01 + charmVal * S + vannaVal;
				CombinedProfileValues[idx] = combined;
				double absCombined = Math.Abs(combined);
				if (absCombined > CombinedProfileMax) CombinedProfileMax = absCombined;

				ProfileVolume[idx] = 0;
				ProfileOI[idx]     = 0;

				idx++;
			}

			// Per-strike volume and OI from AllStrikes
			for (int i = 0; i < AllStrikes.Count; i++)
			{
				var s = AllStrikes[i];
				int si = Array.BinarySearch(GEXProfileStrikes, 0, n, s.Strike);
				if (si >= 0)
				{
					ProfileVolume[si] += s.Volume;
					ProfileOI[si]     += s.OpenInterest;
				}
			}
		}

		private void ComputeDecayIntensity()
		{
			// Decay intensity accelerates nonlinearly toward close
			// 0DTE gamma spikes exponentially in the last hour
			double totalSession = (RthClose - RthOpen).TotalMinutes;
			if (totalSession <= 0 || RthMinutesRemaining <= 0)
			{ DecayIntensity = 1.0; return; }

			double elapsed = totalSession - RthMinutesRemaining;
			double frac = elapsed / totalSession;
			// Cubic acceleration: 2·frac³ clamped to 1.0
			// At 50% elapsed: 25%. At 75%: 84%. At ~79%: saturates.
			DecayIntensity = Math.Min(1.0, Math.Pow(frac, 3) * 2.0);
		}

		private void ComputeStructuralTilt()
		{
			// ═══════════════════════════════════════════════════════
			// STRUCTURAL TILT — 6-component directional composite
			//
			// Each component is normalized to -1..+1 where:
			//   Positive = propensity toward CALL wall (upward)
			//   Negative = propensity toward PUT wall (downward)
			//
			// The composite is a weighted average of all components.
			// ═══════════════════════════════════════════════════════

			// --- Component 1: GEX Asymmetry ---
			// More positive GEX above = more resistance above = easier path DOWN
			// Negative GEX below = amplification below = extends moves DOWN
			// These are DIFFERENT forces — friction vs acceleration — computed separately
			GEXAbovePrice = 0; GEXBelowPrice = 0;
			GEXNegAbove = 0; GEXNegBelow = 0;

			// Reuse _sortedGexByStrike already built by ComputeGammaFlip (same tick)
			foreach (var kv in _sortedGexByStrike)
			{
				if (kv.Key > UnderlyingPrice)
				{
					if (kv.Value > 0) GEXAbovePrice += kv.Value;
					else GEXNegAbove += kv.Value;
				}
				else
				{
					if (kv.Value > 0) GEXBelowPrice += kv.Value;
					else GEXNegBelow += kv.Value;
				}
			}

			// Friction tilt: positive GEX only (resistance above vs support below)
			// More support below than resistance above → easier path up → positive
			double frictionAbove = GEXAbovePrice;    // resistance above
			double frictionBelow = GEXBelowPrice;    // support below
			double totalFriction = frictionAbove + frictionBelow;
			double frictionTilt = totalFriction > 0
				? (frictionBelow - frictionAbove) / totalFriction
				: 0;

			// Amplification tilt: negative GEX only
			// More amplification below → downside extends further → negative tilt
			// More amplification above → upside extends further → positive tilt
			double ampAbove = Math.Abs(GEXNegAbove);
			double ampBelow = Math.Abs(GEXNegBelow);
			double totalAmp = ampAbove + ampBelow;
			double ampTilt = totalAmp > 0
				? (ampAbove - ampBelow) / totalAmp   // more amp above = upside runs = positive
				: 0;

			// Combined: friction dominates the read, amplification modifies
			TiltGEXAsymmetry = frictionTilt * 0.6 + ampTilt * 0.4;

			// --- Component 2: Dealer Delta ---
			// Negative dealer delta = dealers need to BUY = supportive = upward tilt
			// Positive dealer delta = dealers need to SELL = resistive = downward tilt
			// Normalized against gross flow-adjusted dealer exposure
			double grossDealerContracts = 0;
			for (int i = 0; i < AllStrikes.Count; i++)
				grossDealerContracts += AllStrikes[i].DealerContracts;
			double grossDelta = grossDealerContracts > 0
				? grossDealerContracts * 100
				: (TotalCallOI + TotalPutOI) * 100;  // fallback to raw OI if no flow data
			TiltDealerDelta = grossDelta > 0
				? Math.Max(-1, Math.Min(1, -DealerNetDelta / grossDelta))
				: 0;

			// --- Component 3: IV Skew ---
			// Put skew (IVSkew > 0) = market fears downside = contrarian upward signal
			// Call skew (IVSkew < 0) = market fears upside = contrarian downward signal
			double skewMag = Math.Max(ATMCallIV, ATMPutIV);
			TiltIVSkew = skewMag > 0.001
				? Math.Max(-1, Math.Min(1, IVSkew / (skewMag * 0.5)))  // normalize by half of ATM IV
				: 0;

			// --- Component 4: Volume Flow ---
			// Call volume > put volume = bullish flow = upward tilt
			double totalVol = TotalCallVolume + TotalPutVolume;
			TiltVolumeFlow = totalVol > 0
				? Math.Max(-1, Math.Min(1, (TotalCallVolume - TotalPutVolume) / totalVol))
				: 0;

			// --- Component 5: Proximity ---
			// Closer wall exerts stronger gravitational pull
			// Only compute when both walls exist; single wall = moderate pull toward it
			if (HasCallWall && HasPutWall)
			{
				double cDist = Math.Abs(DistToCallWall);
				double pDist = Math.Abs(DistToPutWall);
				double totalDist = cDist + pDist;
				if (totalDist > 0)
				{
					double callProx = 1.0 - (cDist / totalDist);
					double putProx = 1.0 - (pDist / totalDist);
					TiltProximity = callProx - putProx;
				}
				else TiltProximity = 0;
			}
			else if (HasCallWall && !HasPutWall)
				TiltProximity = 0.3;   // only call wall exists — moderate upward pull
			else if (!HasCallWall && HasPutWall)
				TiltProximity = -0.3;  // only put wall exists — moderate downward pull
			else
				TiltProximity = 0;     // no walls — no proximity signal

			// --- Component 6: Gamma Regime ---
			// Only meaningful when a real gamma flip crossing exists
			if (HasGammaFlip)
			{
				double distToFlip = UnderlyingPrice - GammaFlipStrike;
				double flipNorm = StrikeSpacing * StrikeCount;
				// Positive above flip (+Γ dampening), negative below (−Γ amplifying)
				TiltGammaRegime = flipNorm > 0
					? Math.Max(-1, Math.Min(1, distToFlip / flipNorm)) : 0;
			}
			else
			{
				TiltGammaRegime = 0;  // no real flip = no regime signal
			}

			// ═══════════════════════════════════════════════════════
			// COMPOSITE — weighted average
			// Weights reflect relative predictive value for ES pullback trading:
			//   GEX Asymmetry: 0.30 — this is the structural terrain
			//   Dealer Delta:  0.25 — this is the hedging machine
			//   Proximity:     0.20 — closer wall pulls harder
			//   Volume Flow:   0.10 — today's directional intent
			//   IV Skew:       0.10 — fear direction (contrarian)
			//   Gamma Regime:  0.05 — regime character modifier
			// ═══════════════════════════════════════════════════════
			StructuralTilt =
				TiltGEXAsymmetry * 0.30 +
				TiltDealerDelta  * 0.25 +
				TiltProximity    * 0.20 +
				TiltVolumeFlow   * 0.10 +
				TiltIVSkew       * 0.10 +
				TiltGammaRegime  * 0.05;

			// Clamp
			StructuralTilt = Math.Max(-1, Math.Min(1, StructuralTilt));

			// Identify dominant factor
			double maxComponent = 0; string maxName = "BALANCED";
			var components = new double[] { Math.Abs(TiltGEXAsymmetry * 0.30), Math.Abs(TiltDealerDelta * 0.25),
				Math.Abs(TiltProximity * 0.20), Math.Abs(TiltVolumeFlow * 0.10), Math.Abs(TiltIVSkew * 0.10), Math.Abs(TiltGammaRegime * 0.05) };
			var names = new string[] { "GEX ASYMMETRY", "DEALER HEDGING", "PROXIMITY",
				"VOLUME FLOW", "IV SKEW", "GAMMA REGIME" };
			for (int i = 0; i < components.Length; i++)
			{
				if (components[i] > maxComponent) { maxComponent = components[i]; maxName = names[i]; }
			}
			TiltReason = maxName;

			// Path of least resistance
			// Combines GEX asymmetry with dealer delta for the directional vacuum assessment
			double pathScore = TiltGEXAsymmetry * 0.6 + TiltDealerDelta * 0.4;
			if (pathScore > 0.1)
				PathOfLeastResistance = "UPWARD";
			else if (pathScore < -0.1)
				PathOfLeastResistance = "DOWNWARD";
			else
				PathOfLeastResistance = "BALANCED";

			// Dynamic reason: describe what each force is actually doing
			string gexForce = TiltGEXAsymmetry < -0.3 ? "Heavy friction above"
				: TiltGEXAsymmetry < -0.1 ? "More friction above"
				: TiltGEXAsymmetry > 0.3 ? "Heavy friction below"
				: TiltGEXAsymmetry > 0.1 ? "More friction below"
				: "Balanced friction";
			string dealerForce = TiltDealerDelta > 0.1 ? "dealer support below"
				: TiltDealerDelta < -0.1 ? "dealer resistance above"
				: "dealer neutral";
			PathReason = PathOfLeastResistance == "BALANCED"
				? "Symmetric structural friction"
				: string.Format("{0}, {1}", gexForce, dealerForce);
		}

		private void ComputeGammaFlip()
		{
			HasGammaFlip = false;
			_sortedGexByStrike.Clear();
			_sortedOiGexByStrike.Clear();
			for (int i = 0; i < AllStrikes.Count; i++)
			{
				var s = AllStrikes[i];
				// DealerContracts-based GEX (for walls, profile, gradient, everything except flip)
				double prev;
				_sortedGexByStrike.TryGetValue(s.Strike, out prev);
				_sortedGexByStrike[s.Strike] = prev + s.GEX;

				// OI-only GEX (for flip scan — per SM framework, regime boundaries = established positioning)
				double oiGex = s.Gamma * s.OpenInterest * 100.0;
				if (!s.IsCall) oiGex = -oiGex;
				double prevOi;
				_sortedOiGexByStrike.TryGetValue(s.Strike, out prevOi);
				_sortedOiGexByStrike[s.Strike] = prevOi + oiGex;
			}

			// Flip scan uses OI-only GEX — not volume-weighted DealerContracts
			double flipStrike;
			HasGammaFlip = TryCumulativeCrossing(_sortedOiGexByStrike, out flipStrike);
			GammaFlipStrike = HasGammaFlip ? flipStrike : ATMStrike;
		}

		// Preserve first cumulative sign-crossing semantics even when the sum lands
		// exactly on zero. A touch that returns to the same sign is not a crossing.
		private static bool TryCumulativeCrossing(SortedDictionary<double, double> values, out double strike)
		{
			strike = 0;
			double cumulative = 0, lastNonzero = 0, firstZeroStrike = 0;
			bool zeroPlateau = false;
			foreach (var kv in values)
			{
				cumulative += kv.Value;
				if (cumulative == 0)
				{
					if (lastNonzero != 0 && !zeroPlateau)
					{ firstZeroStrike = kv.Key; zeroPlateau = true; }
					continue;
				}
				if ((lastNonzero < 0 && cumulative > 0) || (lastNonzero > 0 && cumulative < 0))
				{
					strike = zeroPlateau ? firstZeroStrike : kv.Key;
					return true;
				}
				lastNonzero = cumulative;
				zeroPlateau = false;
			}
			return false;
		}

		// Trading-time convention retained: today contributes its remaining RTH
		// minutes, and each later weekday through expiry contributes one session.
		// This intentionally does not introduce a new exchange-holiday calendar.
		private double MinutesToExpiration(DateTime expiration, DateTime easternNow)
		{
			DateTime today = easternNow.Date;
			DateTime expiry = expiration.Date;
			if (expiry < today) return 0;
			double minutes = Math.Max(0, RthMinutesRemaining);
			if (today.DayOfWeek == DayOfWeek.Saturday || today.DayOfWeek == DayOfWeek.Sunday)
				minutes = 0;
			for (DateTime date = today.AddDays(1); date <= expiry; date = date.AddDays(1))
				if (date.DayOfWeek != DayOfWeek.Saturday && date.DayOfWeek != DayOfWeek.Sunday)
					minutes += 390.0;
			return minutes;
		}

		private void ComputeMaxPain()
		{
			HasMaxPain = false;
			MaxPainStrike = 0;
			if (AllStrikes.Count == 0) return;

			_maxPainCandidates.Clear();
			bool hasPositiveOI = false;
			for (int i = 0; i < AllStrikes.Count; i++)
			{
				_maxPainCandidates[AllStrikes[i].Strike] = true;
				if (IsFinitePositive(AllStrikes[i].OpenInterest)) hasPositiveOI = true;
			}
			if (!hasPositiveOI) return;

			double minValue = double.MaxValue;
			double bestStrike = ATMStrike;

			foreach (double settlement in _maxPainCandidates.Keys)
			{
				double totalValue = 0;
				for (int i = 0; i < AllStrikes.Count; i++)
				{
					var s = AllStrikes[i];
					if (s.OpenInterest <= 0) continue;
					if (s.IsCall && settlement > s.Strike)
						totalValue += (settlement - s.Strike) * s.OpenInterest * 100;
					else if (!s.IsCall && settlement < s.Strike)
						totalValue += (s.Strike - settlement) * s.OpenInterest * 100;
				}
				if (!FiniteValue(totalValue)) { RejectNonfiniteMetrics(); return; }
				if (totalValue < minValue)
				{ minValue = totalValue; bestStrike = settlement; }
			}
			MaxPainStrike = bestStrike;
			HasMaxPain = true;
		}

		private void ClassifyAll()
		{
			for (int i = 0; i < AllStrikes.Count; i++)
				AllStrikes[i].State = ClassifyStrike(AllStrikes[i]);
		}

		private OptionsState ClassifyStrike(StrikeData s)
		{
			double absGex = Math.Abs(s.GEX);
			bool highGEX = MaxAbsGEX > 0 && absGex / MaxAbsGEX >= 0.60;

			// WALL — very high GEX concentration (structural friction)
			if (highGEX && absGex / MaxAbsGEX >= 0.85)
				return OptionsState.Wall;

			// EXHAUST — IV at ±2σ from mean
			if (HasIVStatistics && StdDevIV > 0.001 && s.IV > 0)
			{
				double zScore = (s.IV - MeanIV) / StdDevIV;
				if (Math.Abs(zScore) >= 2.0) return OptionsState.Exhaust;
			}

			// SWEEP — unusual activity: today's volume exceeds standing OI, near GEX wall
			// Also detects 0DTE volume-driven exposure at strikes with no prior OI
			if (highGEX && ((s.OpenInterest > 0 && s.Volume / s.OpenInterest > 1.0)
				|| (s.DTE == 0 && s.OpenInterest == 0 && s.Volume > 0 && HasOpenInterest(s))))
				return OptionsState.Sweep;

			// DECAY — strong theta pull: |theta| dominates near ATM
			if (s.AbsDelta > 0.01 && Math.Abs(s.Theta) > s.AbsDelta * 0.5
				&& s.Moneyness < 0.03)
				return OptionsState.Decay;

			// PINNING — data-driven: strike near Max Pain + high GEX + ES actually near Max Pain
			// + theta dominates delta at this strike (decay is the dominant force, not direction)
			if (HasMaxPain && Math.Abs(s.Strike - MaxPainStrike) < StrikeSpacing * 1.5
				&& highGEX
				&& Math.Abs(UnderlyingPrice - MaxPainStrike) < StrikeSpacing * 3
				&& s.AbsDelta > 0.001 && Math.Abs(s.Theta) > s.AbsDelta * 0.3)
				return OptionsState.Pinning;

			// ACCUMULATION — above-average OI with below-average IV
			double avgOI = (TotalCallOI + TotalPutOI) / Math.Max(1, AllStrikes.Count);
			if (HasIVStatistics && s.IV >= 0.001 && s.OpenInterest > avgOI * 1.5 && s.IV < MeanIV - StdDevIV * 0.5)
				return OptionsState.Accumulation;

			// DISTRIBUTION — elevated IV with active volume
			if (HasIVStatistics && s.Volume > 0 && s.IV > MeanIV + StdDevIV * 0.5)
				return OptionsState.Distribution;

			if (s.Volume > 0 || s.OpenInterest > 0) return OptionsState.Balanced;
			return OptionsState.None;
		}

		/// <summary>
		/// Compute polar coordinates for each strike.
		/// Delta mode: ATM (|δ|=0.50) at center, OTM/ITM radiate outward.
		/// Session mode: angle = time of day progression.
		/// </summary>
		public void ComputePolarCoordinates(bool useDeltaRadius, bool useDTEAngle)
		{
			// Pass local time — GetSessionFraction handles Eastern conversion internally
			double sessionFrac = GetSessionFraction(DateTime.Now);

			for (int i = 0; i < AllStrikes.Count; i++)
			{
				var s = AllStrikes[i];

				// --- Radius ---
				if (useDeltaRadius)
				{
					// |delta|=0.50 → r=0 (center), |delta|=0 or 1 → r=1 (edge)
					s.Radius = Math.Abs(s.AbsDelta - 0.50) * 2.0;
				}
				else
				{
					// Moneyness relative to FIXED OrbitCenter — terrain doesn't shift
					s.Radius = OrbitCenter > 0
						? Math.Abs(s.Strike - OrbitCenter) / OrbitCenter * 100
						: s.Moneyness * 100;
				}

				// --- Angle ---
				if (useDTEAngle)
				{
					double maxDTE = 45.0;
					double dteFrac = Math.Min(1.0, s.DTE / maxDTE);
					s.PolarAngle = dteFrac * 2 * Math.PI + Math.PI / 2;
				}
				else
				{
					// Session progression + angular spread by strike (relative to fixed OrbitCenter)
					double strikeOffset = StrikeCount > 0
						? (s.Strike - OrbitCenter) / (StrikeSpacing * StrikeCount * 2) * Math.PI * 0.8
						: 0;
					double cpOffset = s.IsCall ? -0.04 : 0.04;
					s.PolarAngle = SessionFA(sessionFrac) + strikeOffset + cpOffset;
				}
			}
		}

		public double GetSessionFraction(DateTime t)
		{
			double sessionDur = (RthClose - RthOpen).TotalSeconds;
			if (sessionDur <= 0) sessionDur = 23400;

			// Convert to Eastern — RTH times are Eastern
			DateTime eastern = TimeZoneInfo.ConvertTime(t, _easternTZ);
			TimeSpan tod = eastern.TimeOfDay;
			double elapsed;
			if (tod >= RthOpen && tod < RthClose) elapsed = (tod - RthOpen).TotalSeconds;
			else if (tod < RthOpen) elapsed = 0;
			else elapsed = sessionDur;

			return Math.Max(0, Math.Min(1, elapsed / sessionDur));
		}

		private static double SessionFA(double f) { return f * 2 * Math.PI + Math.PI / 2; }

		/// <summary>
		/// Build the structural sentence — dynamic text summarizing the current regime.
		/// Pass basis > 0 for ES-adjusted strike values.
		/// </summary>
		public string BuildStructuralSentence(double basis = 0)
		{
			OptionsState nearATMState = OptionsState.None;
			double nearATMGEX = 0;
			string wallStrike = "";

			for (int i = 0; i < AllStrikes.Count; i++)
			{
				var s = AllStrikes[i];
				if (Math.Abs(s.Strike - UnderlyingPrice) < StrikeSpacing * 2)
				{
					if (s.State != OptionsState.None && s.State != OptionsState.Balanced
						&& Math.Abs(s.GEX) > Math.Abs(nearATMGEX))
					{
						nearATMState = s.State; nearATMGEX = s.GEX;
					}
				}
				if (s.State == OptionsState.Wall)
					wallStrike = FormatStrike(s.Strike + basis);
			}

			string regime = HasGammaFlip
				? (PriceAboveFlip
					? "POSITIVE GAMMA — Dealer hedging dampens moves"
					: "NEGATIVE GAMMA — Dealer hedging amplifies moves")
				: "GAMMA REGIME UNKNOWN";

			string stateStr = nearATMState.ToString().ToUpper();
			string sentence = stateStr;
			if (!string.IsNullOrEmpty(wallStrike))
				sentence += " — GEX wall at " + wallStrike;
			if (nearATMState == OptionsState.Sweep)
				sentence += " — High turnover at GEX wall";
			else if (nearATMState == OptionsState.Exhaust)
				sentence += " — IV at 2σ extreme";
			else if (nearATMState == OptionsState.Decay)
				sentence += " — Theta pull toward ATM";

			string flipStr = HasGammaFlip ? "Flip: " + FormatStrike(GammaFlipStrike + basis) : "Flip: —";
			sentence += " | " + flipStr + " | " + regime;
			return sentence;
		}

		public void Cleanup()
		{
			for (int i = 0; i < AllStrikes.Count; i++)
			{
				for (int f = 0; f < _fields.Length; f++)
					TOSDataManager.Unsubscribe(_fields[f], AllStrikes[i].Symbol, this);
			}
			TOSDataManager.Unsubscribe("LAST", Underlying, this);
			Calls.Clear(); Puts.Clear(); AllStrikes.Clear();
			_observedOI.Clear();
			HasCallOI = HasPutOI = false;
		}
	}

	#endregion

	#region AddOn Registration

	public class StructuralOrbitOptionsAddOn : AddOnBase
	{
		private const string MenuCaption = "Structural Orbit Options";
		private const string MenuName = "StructuralOrbitOptions_OpenWindow";
		private const string OwnerKey = "StructuralOrbitOptions.ControlCenter.New.Registration";
		private readonly Dictionary<ControlCenter, Registration> _registrations =
			new Dictionary<ControlCenter, Registration>();
		private bool _terminated;

		// UI state belongs to this Control Center's dispatcher. Only the lifetime
		// flag and row identity cross dispatchers, never WPF property access.
		private sealed class Registration
		{
			public readonly ControlCenter Center;
			public volatile bool Active = true;
			private readonly Action retire;
			private NTMenuItem menu;
			private volatile NTMenuItem row;
			private bool installed, updating, pending;

			public Registration(ControlCenter center)
			{
				Center = center;
				retire = Detach;
			}

			private static bool IsOptionsRow(object entry)
			{
				// The original AddOn inserted anonymous NTMenuItem leaves. Reserve
				// only that exact legacy shape and our own stable identifier.
				var item = entry as NTMenuItem;
				return item != null && item.GetType() == typeof(NTMenuItem)
					&& (item.Name == MenuName || string.IsNullOrEmpty(item.Name))
					&& item.Tag == null && item.Command == null && item.Items.Count == 0
					&& (item.Header as string) == MenuCaption;
			}

			private void SetRowPresent(NTMenuItem parent, NTMenuItem item, bool present, int position = 0)
			{
				// An observer can throw after the edit has committed. Check the
				// same item's membership before making one bounded retry.
				for (int attempt = 0; attempt < 2; ++attempt)
				{
					if (present && (!Active || !ReferenceEquals(item, row))) return;
					try
					{
						if (parent.Items.Contains(item) == present) return;
						if (present) parent.Items.Insert(Math.Min(position, parent.Items.Count), item);
						else parent.Items.Remove(item);
						return;
					}
					catch (Exception ex) { Report(ex); }
				}
			}

			public void Refresh(bool retryIfMissing)
			{
				if (!Active || updating) return;
				updating = true;
				try
				{
					var parent = Center.FindFirst("ControlCenterMenuItemNew") as NTMenuItem;
					int position = 0;
					if (parent != null)
						while (position < parent.Items.Count && !IsOptionsRow(parent.Items[position])) ++position;

					if (!installed)
					{
						// A BCL Action is callable across NinjaScript assembly generations.
						// Capture the old slot before its owner releases the row.
						var previous = Center.Resources[OwnerKey] as Action;
						if (previous != null) previous();
						if (!Active) return;
						Center.Resources[OwnerKey] = retire;
						Center.Loaded += OnLoaded;
						installed = true;
					}
					if (!ReferenceEquals(Center.Resources[OwnerKey], retire)) return;
					if (!ReferenceEquals(menu, parent)) Unhook();
					if (parent == null)
					{
						if (retryIfMissing) ScheduleRefresh();
						return;
					}

					if (menu == null)
					{
						var item = new NTMenuItem { Name = MenuName, Header = MenuCaption };
						try { item.Style = Application.Current.TryFindResource("MainMenuItem") as Style; }
						catch (Exception ex) { Report(ex); }
						menu = parent;
						row = item;
						item.Click += OnClick;
						menu.SubmenuOpened += OnOpened;
						menu.Unloaded += OnUnloaded;
						((System.Collections.Specialized.INotifyCollectionChanged)menu.Items).CollectionChanged += OnChanged;
					}

					for (int i = menu.Items.Count - 1; i >= 0; --i)
						if (!ReferenceEquals(menu.Items[i], row) && IsOptionsRow(menu.Items[i]))
							SetRowPresent(menu, (NTMenuItem)menu.Items[i], false);
					SetRowPresent(menu, row, true, position);
				}
				finally { updating = false; }
			}

			private void OnLoaded(object sender, RoutedEventArgs e) { Refresh(true); }
			private void OnOpened(object sender, RoutedEventArgs e) { Refresh(false); }
			private void OnUnloaded(object sender, RoutedEventArgs e)
			{
				if (!Active || !ReferenceEquals(sender, menu)) return;
				// Retire a replaced parent before another dispatcher can run its
				// pending clicks. A transient unload of the same menu keeps them.
				if (!ReferenceEquals(Center.FindFirst("ControlCenterMenuItemNew"), menu)) Unhook();
				ScheduleRefresh();
			}

			private void OnChanged(object sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
			{
				// A late legacy insertion or a host rebuild may still be notifying
				// other observers. Coalesce the batch and edit after notification.
				if (!updating) ScheduleRefresh();
			}

			private void ScheduleRefresh()
			{
				if (!Active || pending) return;
				pending = true;
				try
				{
					Center.Dispatcher.BeginInvoke(new Action(() =>
					{
						pending = false;
						Refresh(false);
					}));
				}
				catch (Exception ex) { pending = false; Report(ex); }
			}

			private void OnClick(object sender, RoutedEventArgs e)
			{
				if (!Active || !ReferenceEquals(sender, row) || !menu.Items.Contains(row)
					|| !ReferenceEquals(Center.Resources[OwnerKey], retire)) return;
				try
				{
					Core.Globals.RandomDispatcher.BeginInvoke(new Action(() =>
					{
						if (!Active || !ReferenceEquals(sender, row)) return;
						StructuralOrbitOptionsWindow window = null;
						try
						{
							window = new StructuralOrbitOptionsWindow();
							window.Show();
						}
						catch (Exception ex)
						{
							// A constructed WPF window is already owned by Application.
							try { if (window != null) window.Close(); }
							catch (Exception closeEx) { Report(closeEx); }
							Report(ex);
						}
					}));
				}
				catch (Exception ex) { Report(ex); }
			}

			private static void Report(Exception ex)
			{
				try { NinjaTrader.Code.Output.Process("StructuralOrbitOptions menu: " + ex.Message, PrintTo.OutputTab1); }
				catch { }
			}

			private void Unhook()
			{
				if (menu == null) return;
				var old = row;
				row = null;
				old.Click -= OnClick;
				menu.SubmenuOpened -= OnOpened;
				menu.Unloaded -= OnUnloaded;
				((System.Collections.Specialized.INotifyCollectionChanged)menu.Items).CollectionChanged -= OnChanged;
				SetRowPresent(menu, old, false);
				menu = null;
			}

			public void Detach()
			{
				Active = false;
				if (!installed) return;
				installed = false;
				Center.Loaded -= OnLoaded;
				if (ReferenceEquals(Center.Resources[OwnerKey], retire)) Center.Resources.Remove(OwnerKey);
				Unhook();
			}
		}

		protected override void OnStateChange()
		{
			if (State == State.SetDefaults)
			{
				Description = "Polar coordinate options microstructure visualization";
				Name = "StructuralOrbitOptions";
			}
			else if (State == State.Terminated)
			{
				List<Registration> registrations;
				lock (_registrations)
				{
					_terminated = true;
					registrations = new List<Registration>(_registrations.Values);
					foreach (var registration in registrations) registration.Active = false;
					_registrations.Clear();
				}
				foreach (var registration in registrations)
				{
					var dispatcher = registration.Center.Dispatcher;
					if (dispatcher.CheckAccess()) registration.Detach();
					else dispatcher.BeginInvoke(new Action(registration.Detach));
				}
			}
		}

		protected override void OnWindowCreated(Window window)
		{
			var center = window as ControlCenter;
			if (center == null) return;
			Registration registration;
			lock (_registrations)
			{
				if (_terminated) return;
				if (!_registrations.TryGetValue(center, out registration))
					_registrations[center] = registration = new Registration(center);
			}
			// NinjaTrader invokes both window callbacks on the window's thread.
			registration.Refresh(true);
		}

		protected override void OnWindowDestroyed(Window window)
		{
			var center = window as ControlCenter;
			if (center == null) return;
			Registration registration;
			lock (_registrations)
			{
				if (!_registrations.TryGetValue(center, out registration)) return;
				_registrations.Remove(center);
			}
			registration.Detach();
		}
	}

	#endregion

	#region NTWindow + Factory

	public class StructuralOrbitOptionsWindow : NTWindow, IWorkspacePersistence
	{
		public StructuralOrbitOptionsWindow()
		{
			Caption = "Structural Orbit — Options"; Width = 1050; Height = 1050;
			TabControl tc = new TabControl();
			TabControlManager.SetIsMovable(tc, false);
			TabControlManager.SetCanAddTabs(tc, false);
			TabControlManager.SetCanRemoveTabs(tc, false);
			TabControlManager.SetFactory(tc, new StructuralOrbitOptionsWindowFactory());
			Content = tc;
			tc.AddNTTabPage(new StructuralOrbitOptionsTab());
			Loaded += (o, e) =>
			{
				if (WorkspaceOptions == null)
					WorkspaceOptions = new WorkspaceOptions(
						"StructuralOrbitOptions-" + Guid.NewGuid().ToString("N"), this);
			};
		}

		public void Restore(XDocument d, XElement e)
		{ if (MainTabControl != null) MainTabControl.RestoreFromXElement(e); }
		public void Save(XDocument d, XElement e)
		{ if (MainTabControl != null) MainTabControl.SaveToXElement(e); }
		public WorkspaceOptions WorkspaceOptions { get; set; }
	}

	public class StructuralOrbitOptionsWindowFactory : INTTabFactory
	{
		public NTWindow CreateParentWindow()
		{ return new StructuralOrbitOptionsWindow(); }
		public NTTabPage CreateTabPage(string typeName, bool isNewWindow)
		{ return new StructuralOrbitOptionsTab(); }
	}

	#endregion

	#region Main Tab — StructuralOrbitOptionsTab

	public class StructuralOrbitOptionsTab : NTTabPage
	{
		#region Inner Types

		public enum RadiusMode { Delta, Moneyness }
		public enum AngleMode { Session, DTE }
		public enum ViewMode { Combined, Heatmap, Trace, CallsOnly, PutsOnly, Split }

		// Optional diagnostics must not interrupt persistence, cleanup or data processing.
		private static void LogDiagnostic(string message, PrintTo output)
		{
			try { NinjaTrader.Code.Output.Process(message, output); }
			catch { }
		}

		private static string ModeDisplayName(ViewMode m)
		{
			switch (m)
			{
				case ViewMode.CallsOnly: return "CALLS ONLY";
				case ViewMode.PutsOnly: return "PUTS ONLY";
				default: return m.ToString().ToUpper();
			}
		}

		private class OrbitCanvas : FrameworkElement
		{
			public Action<DrawingContext, double, double> RenderCallback;
			protected override void OnRender(DrawingContext dc)
			{ base.OnRender(dc); RenderCallback?.Invoke(dc, ActualWidth, ActualHeight); }
		}

		/// <summary>
		/// ComboBox item wrapping a DateTime with a human-readable label.
		/// ToString() drives what the ComboBox displays.
		/// </summary>
		private class ExpirationEntry
		{
			public string Label;
			public DateTime Date;
			public override string ToString() { return Label; }
		}

		/// <summary>
		/// Build the list of relevant expiration dates for the ComboBox.
		/// SPX has 0DTE every trading day (Mon–Fri), so all trading days are valid.
		/// </summary>
		private static List<ExpirationEntry> BuildExpirationList()
		{
			var list = new List<ExpirationEntry>(8);
			DateTime today = OptionsChainState.NowEastern.Date;

			// Skip weekends for "today" — if Saturday/Sunday, show next Monday
			DateTime effectiveToday = SkipWeekend(today);

			// 0DTE — today (or next trading day if weekend)
			if (effectiveToday == today)
				list.Add(new ExpirationEntry { Label = string.Format("TODAY  0DTE   {0:ddd MMM d}", today), Date = today });
			else
				list.Add(new ExpirationEntry { Label = string.Format("NEXT   0DTE   {0:ddd MMM d}", effectiveToday), Date = effectiveToday });

			// Tomorrow (next trading day)
			DateTime tomorrow = SkipWeekend(effectiveToday.AddDays(1));
			list.Add(new ExpirationEntry { Label = string.Format("TOMORROW      {0:ddd MMM d}", tomorrow), Date = tomorrow });

			// Day after tomorrow
			DateTime dayAfter = SkipWeekend(tomorrow.AddDays(1));
			if (dayAfter != tomorrow)
				list.Add(new ExpirationEntry { Label = string.Format("+2 DAYS       {0:ddd MMM d}", dayAfter), Date = dayAfter });

			// This Friday (if not already today/tomorrow)
			DateTime thisFri = today;
			while (thisFri.DayOfWeek != DayOfWeek.Friday)
				thisFri = thisFri.AddDays(1);
			if (thisFri > dayAfter)
				list.Add(new ExpirationEntry { Label = string.Format("THIS FRI      {0:ddd MMM d}", thisFri), Date = thisFri });

			// Next Friday
			DateTime nextFri = thisFri.AddDays(7);
			list.Add(new ExpirationEntry { Label = string.Format("NEXT FRI      {0:ddd MMM d}", nextFri), Date = nextFri });

			// Monthly — 3rd Friday of current month (or next month if past)
			DateTime monthly = ThirdFriday(today.Year, today.Month);
			if (monthly <= today)
			{
				int y = today.Month == 12 ? today.Year + 1 : today.Year;
				int m = today.Month == 12 ? 1 : today.Month + 1;
				monthly = ThirdFriday(y, m);
			}
			// Only add if not already in the list
			bool alreadyListed = false;
			foreach (var entry in list)
				if (entry.Date == monthly) { alreadyListed = true; break; }
			if (!alreadyListed)
				list.Add(new ExpirationEntry { Label = string.Format("MONTHLY       {0:ddd MMM d}", monthly), Date = monthly });

			return list;
		}

		private static DateTime SkipWeekend(DateTime d)
		{
			if (d.DayOfWeek == DayOfWeek.Saturday) return d.AddDays(2);
			if (d.DayOfWeek == DayOfWeek.Sunday)   return d.AddDays(1);
			return d;
		}

		private static DateTime ThirdFriday(int year, int month)
		{
			DateTime first = new DateTime(year, month, 1);
			while (first.DayOfWeek != DayOfWeek.Friday)
				first = first.AddDays(1);
			return first.AddDays(14);
		}

		#endregion

		#region Fields

		public string UnderlyingSymbol = "SPX";
		public RadiusMode RadiusMapping = RadiusMode.Delta;
		public AngleMode AngleMapping = AngleMode.Session;
		public ViewMode Mode = ViewMode.Combined;
		public int NumStrikes = 25;
		public double StrikeSpacing = 5;
		public DateTime Expiration = OptionsChainState.NowEastern.Date;

		private OptionsChainState _chain;
		private bool _initialized, _cleanedUp, _closed, _workspaceRestored;
		private bool _hasLoaded, _resumeConnectionOnLoad, _updatingExpirations;
		private DateTime _expirationListDate, _dataUnavailableSinceUtc, _disconnectedSinceUtc;
		private const double DATA_STALE_SECONDS = 30.0; // Display only: no accepted update for this long reads STALE. Not a trading threshold.
		private const double DATA_UNAVAILABLE_GRACE_SECONDS = 10.0; // An unusable chain holds its last good state this long before it is declared.
		private const double CHAIN_SETTLE_SECONDS = 3.0; // Lets the subscription burst deliver before the first structure is computed.
		private const double ES_QUOTE_STALE_SECONDS = 45.0; // An ES quote unchanged this long is a dead leg (Option Profile's bound).
		private const double SUBSCRIPTION_HEAL_SECONDS = 10.0; // Base interval for re-requesting unregistered topics.
		private const double RECONNECT_DELAY_SECONDS = 5.0; // Lets another tool's restart of the shared connection finish first.
		private double _ntEsSeenPrice, _healIntervalSeconds = SUBSCRIPTION_HEAL_SECONDS;
		private DateTime _ntEsSeenTime, _ntEsChangedUtc, _lastSubscriptionHealUtc;
		private string _esInstrumentName = string.Empty;
		private bool _esBasisValid;
		private bool UseEsDisplay { get { return _esDisplayMode && _esBasisValid; } }
		private bool HasCurrentEsData { get { return _esBasisValid && IsFinite(_esPrice) && _esPrice > 0; } }
		private double _zoomFactor = 1.0;
		private bool _autoFit = true, _showLegend = true, _showPanel = true;
		private bool _stripMode;  // U hotkey — unwrapped time-vs-distance view
		private bool _fullSessionTrace;  // F hotkey — no fade, full session
		private const int ES_TRACE_MAX_SESSION = 4000;  // full session capacity

		// Session statistics accumulator
		private struct SessionStats
		{
			public int WallTouches;         // discrete entries, not samples
			public bool WasNearWall;        // tracks transition state
			public double MaxRadiusFromATM;
			public double SamplesInPosGamma;
			public double SamplesInNegGamma;
			public int RegimeTransitions;
			public bool LastRegimePositive;
			public double PrevCallWallStrike;
			public double PrevPutWallStrike;
			public double PrevFlipStrike;
		}
		private SessionStats _sessionStats;
		private DateTime _lastStaleReconnect;  // auto-reconnect throttle
		private DispatcherTimer _connectTimer;  // tracked to prevent double-click race
		private string _pendingUnderlyingSymbol;
		private DateTime _chainInitUtc;  // when chain was last built
		private bool _hasComputedChain;  // first settled, successful structural computation
		private bool _hasStructuralSnapshot;
		private double _previousTraceFlipStrike;
		private DateTime _lastStructuralShiftUtc;  // when walls/flip last migrated

		// Structural readiness state (stateless per-tick evaluation → label + brush)
		private string _readinessLabel = "";
		private Brush _readinessBrush;
		private string _structuralSentence = "";

		// QoL — Sound alerts
		private bool _soundEnabled = true;
		private string _prevStructuralState = "";
		private DateTime _lastProxSoundTime;
		private DateTime _lastStateSoundTime;

		// Decorations measure elapsed time. Session dates, receipt times and
		// analytical windows continue to use their own clocks.
		private static long PresentationNow { get { return System.Diagnostics.Stopwatch.GetTimestamp(); } }

		private static double PresentationAge(long now, long start)
		{
			return start == 0 ? double.PositiveInfinity
				: Math.Max(0, now - start) / (double)System.Diagnostics.Stopwatch.Frequency;
		}

		// QoL — State transition flash (bright white for 2 seconds on change)
		private long _stateTransitionTicks;
		private string _lastFlashState = "";

		// QoL — Auto-refresh spot price from NinjaTrader
		private Instrument _ntEsInstrument;

		// QoL — GEX trend tracking (compare current vs prior snapshot)
		private double _prevNetGEX;
		private int _gexTrend;

		// QoL — Wall proximity alert
		private const double PROXIMITY_ALERT_PTS = 15.0;
		private bool _nearCallWall, _nearPutWall;
		private bool _prevNearCallWall, _prevNearPutWall;

		// QoL — Adaptive timer (10fps active, 2fps idle)
		private int _idleTickCount;
		private const int IDLE_THRESHOLD = 30;
		// Tiered refresh cadence — separate data acquisition, computation, and rendering clocks
		private int _tickCount;
		private bool _forceFullRefresh;
		// Event log scroll state
		private Rect _eventLogRect;       // hit-test area for mouse wheel routing
		private int _eventLogScrollPos;    // events scrolled up from bottom (0 = most recent visible)
		private Rect _panelRect;
		private double _panelScrollOffset, _panelContentHeight;

		// ═══ ES Integration — live futures price on SPX options terrain ═══
		private double _esPrice;                   // live /ES last from NT or TOS RTD
		private double _basis;                     // ES - SPX (live, for display mapping)
		private bool _esDisplayMode;               // true = all prices shown in ES terms (B hotkey)
		private bool _showEsTrace = true;          // true = ES path trail visible (T hotkey)
		private string _esRtdKey;                  // pre-computed "LAST|/ES"

		// ES trace buffer — circular array of recent positions with terrain classification
		private struct EsTracePoint
		{
			public double Price;            // ES price at capture
			public double SpxEquiv;         // SPX-equivalent at capture (ES - basis at that moment)
			public DateTime Time;
			public bool InPositiveGamma;
			public bool NearWall;
			public double LocalGEXNorm;
			public string TerrainLabel;
			public double SessionFraction;  // cached at recording time — avoids timezone conversion per hover
			public double HedgeDeltaChange;  // raw |ΔDealerNetDelta| — normalized at render time
			public double HedgeDeltaSigned;  // signed ΔDealerNetDelta: >0 = dealers sell to hedge, <0 = dealers buy to hedge
			public double PriceChangePts;    // ES price change since last trace point (signed)
			public double GammaContrib;      // gamma's contribution to HedgeDeltaSigned — residual = HedgeDeltaSigned - GammaContrib
			public bool IsHedgeReversal;     // true on the dot that triggered a hedge reversal detection
			public long ReversalTicks;     // when this dot's reversal was detected — drives flash ring decay
		}

		private struct WallSegment
		{
			public double Strike;       // SPX strike price
			public DateTime StartUtc;   // when this wall level became active
			public DateTime EndUtc;     // when it migrated (DateTime.MaxValue = still active)
			public bool IsCallWall;     // true = CW, false = PW
			public bool IsPrimary;      // true = primary wall, false = secondary
		}

		// ── Static trace state: intentionally shared across multiple chart windows ──
		// One /ES feed produces one unified trace. Multiple Structural Orbit windows
		// share the same trace buffer and event log. Reset in any window clears all.
		private static List<EsTracePoint> _esTrace = new List<EsTracePoint>(512);
		private const double ES_TRACE_DECAY_SEC = 300;  // 5 min fade window
		private static double _prevEsPrice;
		private static double _prevTraceDealerDelta;
		// Wall segment tracking (instance-scoped — each window tracks its own chain's wall history)
		private List<WallSegment> _wallSegments = new List<WallSegment>(64);
		private double _prevSegmentCWStrike;     // primary CW
		private double _prevSegmentPWStrike;     // primary PW
		private double _prevSegmentCW2Strike;    // secondary CW
		private double _prevSegmentPW2Strike;    // secondary PW
		// Hedge reversal detection (static — shared across windows, cached per trace addition)
		private static string _hedgeReversalLabel;      // null = none active
		private static Brush _hedgeReversalBrush;       // green (sell exhausted) or red (buy exhausted)
		private static long _hedgeReversalTicks;      // when detected — drives flash decay and callout expiry
		private static DateTime _lastAutoResetDate;  // tracks daily auto-reset at 9:30 ET (static resources)
		private DateTime _instanceResetDate;           // per-window PrevVolume reset gate

		// ═══ Mini Event Log — lightweight structural event recorder ═══
		private struct EventEntry
		{
			public DateTime Time;
			public string Text;
			public Brush Color;
		}
		private static List<EventEntry> _eventLog = new List<EventEntry>(64);
		private const int EVENT_LOG_MAX = 40;
		private string _prevRegimeLabel = "";
		private string _prevSweepState = "";
		private bool _prevDataStale;
		private DateTime _lastPatternTime;
		private string _cachedPattern = "";
		private Brush _cachedPatternBrush;
		private string _prevPattern = "";
		private long _patternChangeTicks;
		private long _regimeTransitionTicks;
		private double _cachedMFP;
		private string _cachedMFPLabel = "";
		private Brush _cachedMFPBrush;
		private double _cachedResistance;   // rolling avg Δ/pt across last 5 valid trace dots
		private string _cachedResistArrow = "—";  // ↑ escalating, ↓ decelerating, — stable
		private Brush _cachedResistArrowBrush;
		private string _cachedResistText;     // pre-formatted "   Resistance: X Δ/pt (Y ES)"
		private double _cachedResistWidth;    // measured text width for dynamic arrow positioning
		private Brush _cachedResistBrush;     // cyan/magenta/bright based on threshold
		private string _cachedContrailSummary = "";
		private Brush _cachedContrailBrush;
		private int _lastMFPCounter;  // monotonic: tracks trace ADDS, not Count
		private static int _traceAddCounter;  // increments on every trace add, even at cap

		// ── Wall Flow gauge — rolling 5-minute flow at nearest wall ──
		private struct WallFlowEntry { public DateTime Time; public double DeltaFlow; }
		private readonly List<WallFlowEntry> _wallFlowEntries = new List<WallFlowEntry>(256);
		private double _wallFlowNorm;         // 0-1 gauge fill
		private int _wallFlowDirection;       // +1 reinforcing, -1 weakening, 0 quiet
		private string _wallFlowLabel = "QUIET";  // REINFORCING/HOLDING/QUIET/WEAKENING/BREAKING
		private Brush _wallFlowBrush;
		private string _wallFlowContext = "";  // "CW 7308: +420δ (12 samples)"
		private double _wallFlowPrevWallStrike;  // tracks which wall the buffer belongs to
		private const double WALL_FLOW_WINDOW_SEC = 300.0;  // 5-minute rolling window

		// ── Structural Response — wall test analytics for panel ──
		private bool _inWallTest;                  // true during wall proximity episode
		private double _wallTestDeepestPrice;      // closest price to wall during test
		private double _wallTestStartGEX;          // wall GEX at test start
		private double _wallTestStrike;            // frozen wall strike at test entry
		private bool _wallTestIsCall;              // frozen wall type at test entry
		private int _wallTestDotCount;             // dots since entering wall proximity
		private int _wallTestRespondDots;          // dots until resistance > 500K (0 = not yet)
		private double _cachedWallElasticity;      // bounce distance from last completed wall test
		private string _cachedElasticityLabel = "—";  // SPRING / CATCH / SPONGE
		private Brush _cachedElasticityBrush;
		private double _cachedWallGexChange;       // % change in wall GEX during test
		private string _cachedMomentumLabel = "—"; // BUILDING / FADING / STEADY
		private Brush _cachedMomentumBrush;
		private int _cachedTimeToRespond;          // dots from NearWall entry to 500K resistance
		private string _cachedResponseLabel = "—"; // FAST / MODERATE / SLOW
		private Brush _cachedResponseBrush;

		// ── Dealer Drift — rolling 15-minute rate of change in DealerNetDelta ──
		private struct DealerDriftEntry { public DateTime Time; public double DealerNetDelta; }
		private readonly List<DealerDriftEntry> _dealerDriftEntries = new List<DealerDriftEntry>(128);
		private double _dealerDriftPerHour;   // Δ/hr (negative = buying pressure, positive = selling)
		private string _dealerDriftLabel = "NEUTRAL";  // BUYING TAILWIND / SELLING HEADWIND / NEUTRAL
		private Brush _dealerDriftBrush;
		private const double DEALER_DRIFT_WINDOW_SEC = 900.0;  // 15-minute rolling window

		// ── IV Velocity — rolling 15-minute rate of change in MeanIV ──
		private struct IVSnapshotEntry { public DateTime Time; public double MeanIV; }
		private readonly List<IVSnapshotEntry> _ivSnapshots = new List<IVSnapshotEntry>(128);
		private double _ivVelocityPerHour;   // absolute IV change per hour (e.g., 0.003 = +0.3%/hr)
		private const double IV_VELOCITY_WINDOW_SEC = 900.0;  // 15-minute rolling window

		// ── Flow decomposition — three forces driving dealer hedging ──
		private double _gammaFlowDollars;  // $/hr from gamma (price-driven)
		private double _vannaFlowDollars;  // $/hr from vanna (IV-driven)
		private double _charmFlowDollars;  // $/hr from charm (time-driven)
		// Convention: positive = buying pressure on ES = green
		//             negative = selling pressure on ES = red

		// ── QoL: Regime bar — thin strip at bottom, all views ──
		private Brush _regimeBarBrush;  // updated per tick, rendered per frame

		// ── QoL: Flip crossing counter ──
		private int _flipCrossCount;
		private bool _prevPriceAboveFlip;
		private bool _prevPriceAboveFlipInit;  // gate for first-tick initialization

		// ── QoL: Greek Wind trend arrow ──
		private double _prevDriftMagnitude;   // magnitude snapshot from 5 min ago
		private DateTime _prevDriftSnapshotUtc;
		private string _driftTrendArrow = "";  // "▲" / "▼" / "▬"

		// ── QoL: Wall migration velocity ──
		private readonly List<DateTime> _cwShiftTimes = new List<DateTime>(16);
		private readonly List<DateTime> _pwShiftTimes = new List<DateTime>(16);
		private string _cwMigrationLabel = "ANCHORED";  // "ANCHORED" / "SETTLED" / "MIGRATING"
		private string _pwMigrationLabel = "ANCHORED";

		// ── QoL: Structural weather report ──
		private bool _weatherReportFired;
		private string _weatherLine1 = "";  // narrative overlay line 1
		private string _weatherLine2 = "";  // narrative overlay line 2
		private long _weatherTicks;       // when weather was generated

		// ── QoL: Structural divergence flash ──
		private double _divergenceEsSnapshot;     // ES price 5 min ago
		private DateTime _divergenceSnapshotUtc;
		private DateTime _divergenceFlashUtc;      // when divergence started
		private bool _divergenceActive;
		private Brush[] _divergenceFlashBrushes;   // pre-computed alpha bands (8 steps)
		private Brush[] _regimeFlashGreenBrushes;  // pre-computed alpha bands for +Γ flash (8 steps)
		private Brush[] _regimeFlashRedBrushes;    // pre-computed alpha bands for −Γ flash (8 steps)
		private Brush[] _patternFlashBrushes;      // pre-computed alpha bands for pattern alert (8 steps)
		private Brush[] _weatherTextBrushes;       // pre-computed alpha bands for weather overlay text (16 steps)
		private Brush[] _weatherBgBrushes;         // pre-computed alpha bands for weather overlay bg (16 steps)

		private DispatcherTimer _renderTimer;
		private bool _needsRepaint;
		private double _lastRenderedEsPrice;   // ES price at last InvalidateVisual — repaint gate
		// ── Perf instrumentation — engine-tick vs render cost, 30s windows ──
		// Both mutated on the owning UI thread only (timer tick + render pass) — no races.
		private readonly Stopwatch _perfSwEngine = new Stopwatch();
		private readonly Stopwatch _perfSwRender = new Stopwatch();
		private double _perfEngineMsSum, _perfEngineMsMax; private int _perfEngineSamples;
		private double _perfRenderMsSum, _perfRenderMsMax; private int _perfRenderSamples;
		private DateTime _lastPerfLogUtc;
		private string _perfLine = "measuring…";
		private OrbitCanvas _orbitCanvas;
		private TextBlock _statusBlock, _infoBlock, _modeBlock, _sentenceBlock;
		private Button _connectBtn;
		private TextBox _symbolBox, _strikesBox, _spacingBox;
		private ComboBox _radiusCombo, _angleCombo, _expCombo, _templateCombo;
		private Point _mousePos;
		private bool _mouseInCanvas;
		private DrawingGroup _tooltipDrawing;
		private string _tooltipKey;
		private double _tooltipWidth, _tooltipHeight, _tooltipScrollOffset, _tooltipScrollMax;
		private Point _tooltipAnchor;
		private DateTime _lastMouseRepaint;  // throttle mouse-triggered repaints
		private string _cachedInfoText = "";
		private readonly List<double> _scratchDisps = new List<double>(256);

		// ── Performance: FormattedText cache ──
		private struct FtEntry { public string Text; public double Size; public Brush Brush; public FormattedText Ft; }
		private readonly Dictionary<int, FtEntry> _ftCache = new Dictionary<int, FtEntry>(256);
		private int _ftCacheFrameCount;

		// ── Performance: DateTime hoisting (1 call per frame instead of 21) ──
		private long _renderTicks;
		private DateTime _renderUtcNow;
		private DateTime _renderNow;
		private double _visibleHedgeMax;  // per-frame: max HedgeDeltaChange among visible trace points

		// ── Performance: structural sentence throttle ──
		private DateTime _lastSentenceBuildUtc;
		private string _cachedStateToken = "";  // SWEEP/EXHAUST/DECAY/WALL/BALANCED

		// ── Performance: dashboard strip arrays (hoisted from per-frame) ──
		private readonly string[] _dashParts = new string[10];
		private readonly Brush[] _dashBrushes = new Brush[10];

		// Render resources
		private static readonly Typeface _tf = new Typeface(
			new FontFamily("Consolas"), FontStyles.Normal,
			FontWeights.Normal, FontStretches.Normal);
		private Brush _bgBrush, _labelDim, _labelBright, _anchorBrush;
		private Brush _callBrush, _putBrush, _gexPosBrush, _gexNegBrush;
		private Brush _sweepBrush, _exhaustBrush, _decayBrush, _wallBrush;
		private Brush _pinningBrush, _accumBrush, _distBrush, _balancedBrush;
		private Brush _hoverBg;
		private Brush _regimePosGamma, _regimeNegGamma;
		private Brush _regimeLabelPos, _regimeLabelNeg;  // dim labels for regime fill
		private Brush _readyBrush;  // distinct bright green for DECLARED state
		private Brush _wallGlowBrush;
		private Brush _emBrush, _emFillBrush, _meterBgBrush;
		private Pen _cardBorderPen;
		private Brush _resistCyanBrush, _resistMagentaBrush;  // resistance callout colors
		private Brush _gexBarPosBrush, _gexBarNegBrush;  // GEX profile bar colors
		private Pen _gridPen, _highlightPen, _progressPen, _ringHighlightPen;
		private Pen _leaderPen;  // subtle but visible callout lines
		private Pen _nodeOutlinePen;  // distinct ring around GEX nodes — separates from trace dots
		private Pen _gammaFlipPen, _maxPainPen, _emRingPen;
		private Pen _deltaRing10, _deltaRing25;
		private Pen _wallGlowPen, _callWallPen, _putWallPen;
		// Pre-computed segment pens at historical/dashed opacity (eliminates PushOpacity/Pop per segment)
		private Pen _cwPenHist, _pwPenHist;       // primary historical (50% alpha)
		private Pen _cwPenDash, _pwPenDash;       // primary dashed extension (40% alpha)
		private Pen _cw2PenHist, _pw2PenHist;     // secondary historical (30% alpha)
		private Pen _cw2PenDash, _pw2PenDash;     // secondary dashed extension (25% alpha)
		private Pen _cw2PenActive, _pw2PenActive;  // secondary active (55% alpha)

		// Strip view GEX intensity gradient background
		private LinearGradientBrush _stripGreenGrad, _stripRedGrad;
		private int _lastGradientVersion;
		private double[] _stripProfileStrikes, _stripProfileValues;
		private double _stripProfileMax, _stripProfileCenter, _stripProfileDist;

		// Pre-computed volume pulse brushes (white at 8 alpha levels)
		private Brush[] _pulseBands;
		// Pre-computed tilt arrow pens + label brushes
		private Pen[] _tiltPenCall, _tiltPenPut;  // 8 alpha levels each
		private Brush[] _tiltBrCall, _tiltBrPut;
		// Cached session progress arc
		private StreamGeometry _cachedProgressArc;
		private double _cachedProgressCx, _cachedProgressCy;
		private double _cachedProgressFrac = -1;
		private double _cachedProgressMaxRR;

		// ═══ Grid layer cache — spokes, rings, time labels ═══
		private DrawingGroup _cachedGrid;
		private double _cachedGridCx, _cachedGridCy, _cachedGridMaxRR, _cachedGridScale;
		private RadiusMode _cachedGridRadMode;
		private AngleMode _cachedGridAngMode;
		private double _cachedGridZoom;  // proximity wall pens
		private FormattedText _ftNoData, _ftOpen, _ftClose;
		private FormattedText[] _legendLabels, _hourLabels;
		private Brush _legendBg; private Pen _legendBorderPen, _legendSepPen;
		private Rect _legendRect;
		private double _legendScrollOffset, _legendScrollMax;
		private FormattedText[] _dteLabels;   // "0d","7d","14d","21d","30d","45d"
		private FormattedText _ftD10, _ftD25; // "Δ10", "Δ25"
		private FormattedText[] _moneyLabels; // "1%","2%","5%","10%"
		// Pre-computed static panel labels (never change)
		private FormattedText _plStructOverview, _plGexExposure, _plEventLog;
		private FormattedText _plTilt, _plCallWall, _plPutWall, _plFlip, _plMaxPain;
		private FormattedText _plEM, _plRegime, _plDealer, _plSkew, _plDecay, _plPath, _plData, _plRTH, _plWallFlow, _plDealerDrift, _plCharmPull, _plVannaExp, _plGammaFlow, _plVannaFlow, _plCharmFlow;
		private FormattedText _plCallGex, _plPutGex, _plNetGex;

		#endregion

		#region Constructor

		public StructuralOrbitOptionsTab()
		{
			InitBrushes();
			var root = new DockPanel();

			root.Children.Add(BuildToolbar());
			DockPanel.SetDock(root.Children[root.Children.Count - 1], Dock.Top);

			_sentenceBlock = new TextBlock
			{
				Text = "—", FontSize = 14,
				FontFamily = new FontFamily("Consolas"),
				Foreground = _labelBright,
				Background = Frz(18, 18, 22),
				Padding = new Thickness(10, 4, 10, 4),
				TextTrimming = TextTrimming.CharacterEllipsis
			};
			root.Children.Add(_sentenceBlock);
			DockPanel.SetDock(_sentenceBlock, Dock.Bottom);

			_infoBlock = new TextBlock
			{
				Text = "", FontSize = 12,
				FontFamily = new FontFamily("Consolas"),
				Foreground = _labelDim,
				Background = Frz(18, 18, 22),
				Padding = new Thickness(10, 2, 10, 2)
			};
			root.Children.Add(_infoBlock);
			DockPanel.SetDock(_infoBlock, Dock.Bottom);

			_orbitCanvas = new OrbitCanvas
			{ ClipToBounds = true, Focusable = true, RenderCallback = RenderRoot };
			_orbitCanvas.MouseMove += (s, e) =>
			{
				var p = e.GetPosition(_orbitCanvas);
				_mouseInCanvas = true;
				// Debounce: only repaint if mouse moved >4px AND 66ms since last repaint (15fps max)
				if (Math.Abs(p.X - _mousePos.X) > 4 || Math.Abs(p.Y - _mousePos.Y) > 4)
				{
					_mousePos = p;
					if ((DateTime.UtcNow - _lastMouseRepaint).TotalMilliseconds > 66)
					{
						_lastMouseRepaint = DateTime.UtcNow;
						_orbitCanvas.InvalidateVisual();
					}
				}
			};
			_orbitCanvas.MouseLeave += (s, e) => { _mouseInCanvas = false; _orbitCanvas.InvalidateVisual(); };
			_orbitCanvas.MouseWheel += (s, e) =>
			{
				Point wheelPoint = e.GetPosition(_orbitCanvas);
				_mousePos = wheelPoint;
				bool eventHit = _showPanel && _eventLog.Count > 0 && _eventLogRect.Width > 0
					&& _eventLogRect.Contains(wheelPoint);
				int maxEventScroll = Math.Max(0, _eventLog.Count - 1);
				bool canScrollEvents = e.Delta > 0 ? _eventLogScrollPos < maxEventScroll : _eventLogScrollPos > 0;
				if (_showLegend && _legendRect.Width > 0 && _legendRect.Contains(wheelPoint))
				{
					if ((Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.None)
						_legendScrollOffset = Math.Max(0, Math.Min(_legendScrollMax,
							_legendScrollOffset + (e.Delta > 0 ? -48 : 48)));
					else
						_zoomFactor = Math.Max(0.3, Math.Min(5,
							_zoomFactor + (e.Delta > 0 ? 0.15 : -0.15)));
				}
				else if (eventHit && canScrollEvents && (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.None)
				{
					_eventLogScrollPos = Math.Max(0, Math.Min(maxEventScroll,
						_eventLogScrollPos + (e.Delta > 0 ? 2 : -2)));
				}
				else if (_showPanel && _panelRect.Width > 0 && _panelRect.Contains(wheelPoint))
				{
					_panelScrollOffset = Math.Max(0, Math.Min(Math.Max(0, _panelContentHeight - _panelRect.Height),
						_panelScrollOffset + (e.Delta > 0 ? -60 : 60)));
				}
				else if (_tooltipScrollMax > 0 && _mouseInCanvas
					&& Math.Abs(wheelPoint.X - _tooltipAnchor.X) <= 6 && Math.Abs(wheelPoint.Y - _tooltipAnchor.Y) <= 6
					&& (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.None)
				{
					_tooltipScrollOffset = Math.Max(0, Math.Min(_tooltipScrollMax,
						_tooltipScrollOffset + (e.Delta > 0 ? -48 : 48)));
				}
				else
				{
					_zoomFactor = Math.Max(0.3, Math.Min(5,
						_zoomFactor + (e.Delta > 0 ? 0.15 : -0.15)));
				}
				_orbitCanvas.InvalidateVisual();
				e.Handled = true;
			};
			_orbitCanvas.MouseLeftButtonDown += (s, e) => _orbitCanvas.Focus();
			root.Children.Add(_orbitCanvas);

			Content = root;
			KeyDown += OnKeyDown;
			Focusable = true;

			Loaded += (sender, e) =>
			{
				if (_closed) return;
				_cleanedUp = false;
				EnsureRenderTimer();
				Focus();
				if (!_hasLoaded && !_workspaceRestored)
					LoadSettingsFromFile(GetDefaultSettingsPath());
				_hasLoaded = true;
				PopulateExpirations();
				if (_resumeConnectionOnLoad)
				{
					_resumeConnectionOnLoad = false;
					if (Expiration.Date >= OptionsChainState.NowEastern.Date) InitializeChain();
					else _statusBlock.Text = "Select a current expiration and Connect";
				}
			};
			Unloaded += (sender, e) =>
			{
				if (_closed || _cleanedUp) return;
				_resumeConnectionOnLoad = _initialized || _chain != null;
				if (_hasLoaded) SaveSettingsToFile(GetDefaultSettingsPath());
				ReleaseTabResources();
			};
		}

		#endregion

		#region Toolbar

		private FrameworkElement BuildToolbar()
		{
			var bar = new WrapPanel { Background = Frz(22, 22, 26), VerticalAlignment = VerticalAlignment.Center };
			var toolbarBorder = new Border { Child = bar, Background = Frz(22, 22, 26), MinHeight = 48, Padding = new Thickness(0, 4, 0, 4) };
			var ibg = Frz(30, 32, 38); var ibr = Frz(50, 55, 65);
			var dim = Frz(160, 170, 185);
			var sep = Frz(45, 48, 56);  // separator color

			Action<string> addLabel = (text) =>
				bar.Children.Add(new TextBlock
				{
					Text = text, FontSize = 12, Foreground = dim,
					VerticalAlignment = VerticalAlignment.Center,
					Margin = new Thickness(10, 0, 4, 0)
				});

			// Vertical separator between groups
			Action addSep = () =>
				bar.Children.Add(new Border
				{
					Width = 1, Height = 28, Background = sep,
					VerticalAlignment = VerticalAlignment.Center,
					Margin = new Thickness(12, 0, 4, 0)
				});

			// ── Group 1: Chain Config ──
			addLabel("SYM");
			_symbolBox = new TextBox
			{
				Text = UnderlyingSymbol, Width = 70, Height = 30, FontSize = 14,
				FontFamily = new FontFamily("Consolas"),
				Background = ibg, Foreground = Brushes.White, BorderBrush = ibr,
				CaretBrush = Brushes.White, VerticalContentAlignment = VerticalAlignment.Center,
				Padding = new Thickness(5, 0, 5, 0)
			};
			bar.Children.Add(_symbolBox);

			addLabel("#STK");
			_strikesBox = new TextBox
			{
				Text = NumStrikes.ToString(), Width = 44, Height = 30, FontSize = 14,
				FontFamily = new FontFamily("Consolas"),
				Background = ibg, Foreground = Brushes.White, BorderBrush = ibr,
				CaretBrush = Brushes.White, VerticalContentAlignment = VerticalAlignment.Center,
				Padding = new Thickness(5, 0, 5, 0)
			};
			bar.Children.Add(_strikesBox);

			addLabel("SPC");
			_spacingBox = new TextBox
			{
				Text = StrikeSpacing.ToString("G", CultureInfo.CurrentCulture), Width = 44, Height = 30, FontSize = 14,
				FontFamily = new FontFamily("Consolas"),
				Background = ibg, Foreground = Brushes.White, BorderBrush = ibr,
				CaretBrush = Brushes.White, VerticalContentAlignment = VerticalAlignment.Center,
				Padding = new Thickness(5, 0, 5, 0)
			};
			bar.Children.Add(_spacingBox);

			addLabel("EXP");
			_expCombo = new ComboBox
			{
				Width = 210, Height = 30, FontSize = 12,
				FontFamily = new FontFamily("Consolas"),
				Background = ibg, Foreground = Brushes.White, BorderBrush = ibr,
				VerticalContentAlignment = VerticalAlignment.Center
			};
			PopulateExpirations();
			_expCombo.DropDownOpened += (sender, e) => PopulateExpirations();
			_expCombo.SelectionChanged += (sender, e) =>
			{
				if (_updatingExpirations) return;
				// Live expiration switch — rebuild chain with new expiration if already connected
				if (_chain == null) return;  // not connected yet, Connect button will handle it
				var entry = _expCombo.SelectedItem as ExpirationEntry;
				if (entry == null || entry.Date == Expiration) return;  // same selection or null
				Expiration = entry.Date;
				_statusBlock.Text = string.Format("Switching to {0:ddd MMM d}...", entry.Date);
				InitializeChain();
			};
			bar.Children.Add(_expCombo);

			addSep();

			// ── Group 2: Mapping ──
			addLabel("RAD");
			_radiusCombo = new ComboBox
			{
				Width = 110, Height = 30, FontSize = 12,
				FontFamily = new FontFamily("Consolas"),
				Background = ibg, Foreground = Brushes.White, BorderBrush = ibr,
				VerticalContentAlignment = VerticalAlignment.Center
			};
			_radiusCombo.Items.Add("DELTA");
			_radiusCombo.Items.Add("MONEYNESS");
			_radiusCombo.SelectedIndex = 0;
			_radiusCombo.SelectionChanged += (s, e) =>
			{ RadiusMapping = (RadiusMode)_radiusCombo.SelectedIndex; _needsRepaint = true; };
			bar.Children.Add(_radiusCombo);

			addLabel("ANG");
			_angleCombo = new ComboBox
			{
				Width = 100, Height = 30, FontSize = 12,
				FontFamily = new FontFamily("Consolas"),
				Background = ibg, Foreground = Brushes.White, BorderBrush = ibr,
				VerticalContentAlignment = VerticalAlignment.Center
			};
			_angleCombo.Items.Add("SESSION");
			_angleCombo.Items.Add("DTE");
			_angleCombo.SelectedIndex = 0;
			_angleCombo.SelectionChanged += (s, e) =>
			{ AngleMapping = (AngleMode)_angleCombo.SelectedIndex; _needsRepaint = true; };
			bar.Children.Add(_angleCombo);

			addSep();

			// ── Group 3: Action ──
			_connectBtn = new Button
			{
				Content = "CONNECT", Width = 105, Height = 30, FontSize = 13,
				FontWeight = FontWeights.Bold,
				Background = Frz(0, 100, 0), Foreground = Brushes.White,
				Margin = new Thickness(6, 0, 0, 0), Cursor = Cursors.Hand,
				Focusable = false
			};
			_connectBtn.Click += OnConnectClick;
			bar.Children.Add(_connectBtn);

			_modeBlock = new TextBlock
			{
				Text = ModeDisplayName(Mode), FontSize = 14,
				Foreground = Brushes.White, FontWeight = FontWeights.Bold,
				VerticalAlignment = VerticalAlignment.Center,
				Margin = new Thickness(10, 0, 0, 0)
			};
			bar.Children.Add(_modeBlock);

			_statusBlock = new TextBlock
			{
				Text = "Ready", FontSize = 12,
				Foreground = dim, VerticalAlignment = VerticalAlignment.Center,
				Margin = new Thickness(10, 0, 0, 0)
			};
			bar.Children.Add(_statusBlock);

			addSep();

			// ── Group 4: Templates ──
			var saveBtn = new Button
			{
				Content = "SAVE", Width = 55, Height = 30, FontSize = 12,
				Background = ibg, Foreground = Brushes.White, BorderBrush = ibr,
				Margin = new Thickness(6, 0, 0, 0), Cursor = Cursors.Hand,
				Focusable = false, ToolTip = "Save Template"
			};
			saveBtn.Click += OnSaveTemplateClick;
			bar.Children.Add(saveBtn);

			_templateCombo = new ComboBox
			{
				Width = 130, Height = 30, FontSize = 12,
				FontFamily = new FontFamily("Consolas"),
				Background = ibg, Foreground = Brushes.White, BorderBrush = ibr,
				VerticalContentAlignment = VerticalAlignment.Center,
				Margin = new Thickness(4, 0, 8, 0), ToolTip = "Load Template"
			};
			_templateCombo.Items.Add("— Templates —");
			_templateCombo.SelectedIndex = 0;
			_templateCombo.DropDownOpened += (s, ev) => RefreshTemplateList();
			_templateCombo.SelectionChanged += OnLoadTemplateSelected;
			bar.Children.Add(_templateCombo);

			return toolbarBorder;
		}

		private void PopulateExpirations()
		{
			DateTime today = OptionsChainState.NowEastern.Date;
			if (_expCombo == null || (_expirationListDate == today && _expCombo.Items.Count > 0)) return;
			var selected = _expCombo.SelectedItem as ExpirationEntry;
			DateTime selectedDate = selected != null ? selected.Date : Expiration.Date;
			_updatingExpirations = true;
			try
			{
				_expCombo.Items.Clear();
				var entries = BuildExpirationList();
				ExpirationEntry keep = null;
				foreach (var entry in entries)
				{
					_expCombo.Items.Add(entry);
					if (entry.Date == selectedDate) keep = entry;
				}
				if (keep == null && selectedDate >= today)
				{
					keep = new ExpirationEntry { Date = selectedDate, Label = string.Format("SELECTED     {0:ddd MMM d}", selectedDate) };
					_expCombo.Items.Add(keep);
				}
				if (keep != null) _expCombo.SelectedItem = keep;
				else if (_chain == null && !_resumeConnectionOnLoad && _expCombo.Items.Count > 0) _expCombo.SelectedIndex = 0;
				else _expCombo.SelectedIndex = -1; // An expired active chain needs an explicit new selection.
				_expirationListDate = today;
			}
			finally { _updatingExpirations = false; }
		}

		#endregion

		#region Connect

		private bool ValidateRequestedGrid(string symbol, DateTime expiration, int count, double spacing, out string error)
		{
			if (!OptionsChainState.TryValidateStrikeGridInputs(count, spacing, out error)) return false;
			double price = _chain != null && _chain.Underlying == symbol ? _chain.UnderlyingPrice : 0;
			string key = "LAST|" + symbol;
			if (TOSDataManager.IsValueValid(key))
				price = TOSDataManager.GetDoubleByKey(key, price);
			// Initial connection may have no quote yet. Its timer validates the full grid
			// against a recent seed before replacing any current chain or subscribing options.
			return price <= 0 || OptionsChainState.TryValidateStrikeGrid(symbol, price, expiration, count, spacing, out error);
		}

		private void RestoreActiveChainConfiguration()
		{
			if (_chain == null) return;
			UnderlyingSymbol = _chain.Underlying; NumStrikes = _chain.StrikeCount;
			StrikeSpacing = _chain.StrikeSpacing; Expiration = _chain.ExpirationDate;
			_symbolBox.Text = UnderlyingSymbol; _strikesBox.Text = NumStrikes.ToString(CultureInfo.CurrentCulture);
			_spacingBox.Text = StrikeSpacing.ToString("G", CultureInfo.CurrentCulture);
			_updatingExpirations = true;
			try
			{
				foreach (object item in _expCombo.Items)
				{
					var entry = item as ExpirationEntry;
					if (entry != null && entry.Date == Expiration) { _expCombo.SelectedItem = entry; break; }
				}
			}
			finally { _updatingExpirations = false; }
			_connectBtn.Content = TOSDataManager.IsConnected ? "CONNECTED" : "CONNECT";
			_connectBtn.Background = TOSDataManager.IsConnected ? Frz(0, 140, 0) : Frz(100, 0, 0);
		}

		private void OnConnectClick(object sender, RoutedEventArgs e)
		{
			string sym = _symbolBox.Text.Trim().ToUpperInvariant();
			if (string.IsNullOrEmpty(sym)) { _statusBlock.Text = "Enter a symbol"; return; }

			int strikes;
			if (!int.TryParse(_strikesBox.Text, out strikes) || strikes < 1 || strikes > 100)
			{ _statusBlock.Text = "Invalid strike count"; return; }

			double spacing;
			if (!double.TryParse(_spacingBox.Text, out spacing) || !IsFinite(spacing) || spacing <= 0)
			{ _statusBlock.Text = "Invalid spacing"; return; }

			DateTime exp;
			var expEntry = _expCombo.SelectedItem as ExpirationEntry;
			if (expEntry != null)
				exp = expEntry.Date;
			else
			{
				_statusBlock.Text = "Select an expiration";
				return;
			}
			if (exp.Date < OptionsChainState.NowEastern.Date) { _statusBlock.Text = "Exp must be today or later"; return; }

			string gridError;
			if (!ValidateRequestedGrid(sym, exp, strikes, spacing, out gridError))
			{ _statusBlock.Text = "Invalid chain: " + gridError; return; }
			UnderlyingSymbol = sym; NumStrikes = strikes;
			StrikeSpacing = spacing; Expiration = exp;
			InitializeChain();
		}

		private void CancelPendingConnection()
		{
			if (_connectTimer != null) { _connectTimer.Stop(); _connectTimer = null; }
			// The seed subscription is this tab's own; the chain holds its own interest in the same topic.
			if (!string.IsNullOrEmpty(_pendingUnderlyingSymbol))
				TOSDataManager.Unsubscribe("LAST", _pendingUnderlyingSymbol, this);
			_pendingUnderlyingSymbol = null;
		}

		private void InitializeChain()
		{
			if (_cleanedUp) return;
			string requestedSymbol = UnderlyingSymbol;
			DateTime requestedExpiration = Expiration;
			int requestedCount = NumStrikes;
			double requestedSpacing = StrikeSpacing;
			string gridError;
			if (!ValidateRequestedGrid(requestedSymbol, requestedExpiration, requestedCount, requestedSpacing, out gridError))
			{ _statusBlock.Text = "Invalid chain: " + gridError; RestoreActiveChainConfiguration(); return; }
			RestoreActiveChainConfiguration();
			// Hold one reference for the life of this tab and restart a dead connection in place.
			// An existing tab can request recovery without dropping its interest or
			// disturbing the reference counts of other clients.
			try
			{
				if (!_initialized) { TOSDataManager.AddRef(); _initialized = true; }
				else if (!TOSDataManager.IsConnected) TOSDataManager.RestartIfDisconnected();
			}
			catch (Exception ex)
			{
				CancelPendingConnection();
				if (_chain == null && _initialized) { TOSDataManager.Release(); _initialized = false; }
				_statusBlock.Text = "Failed to start tos.rtd: " + ex.Message;
				_connectBtn.Content = "CONNECT";
				_connectBtn.Background = Frz(100, 0, 0);
				LogDiagnostic("StructuralOrbitOptions: " + _statusBlock.Text, PrintTo.OutputTab1);
				return;
			}

			_statusBlock.Text = "Connecting to tos.rtd...";
			_connectBtn.Content = "CONNECT";
			_connectBtn.Background = Frz(0, 100, 0);

			// Stop any prior connect timer (prevents double-click race)
			CancelPendingConnection();

			// Pre-subscribe to underlying LAST so price arrives before chain build
			_pendingUnderlyingSymbol = requestedSymbol;
			TOSDataManager.Subscribe("LAST", requestedSymbol, this);

			var timer = _connectTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
			int attempts = 0;
			timer.Tick += (s2, e2) =>
			{
				if (_closed || _cleanedUp || !ReferenceEquals(_connectTimer, timer)) return;
				attempts++;
				if (TOSDataManager.IsConnected)
				{
					// Poll to pull any pending data including LAST|SPX
					TOSDataManager.PollRefresh();

					// Try TOS RTD first (authoritative for SPX)
					string underlyingKey = "LAST|" + requestedSymbol;
					// thinkorswim refuses single subscriptions transiently, notably just after it
					// starts. Re-request the seed on every pass until it registers (idempotent).
					if (!TOSDataManager.IsSubscribed(underlyingKey, this))
						TOSDataManager.Subscribe("LAST", requestedSymbol, this);
					// This is thinkorswim's current last on this connection. It stops changing
					// whenever the market is closed, so its age is no reason to refuse it.
					double initPrice = TOSDataManager.IsValueValid(underlyingKey)
						? TOSDataManager.GetDouble("LAST", requestedSymbol, 0) : 0;
					if (!IsFinite(initPrice)) initPrice = 0;

					// Fallback: try NinjaTrader instrument
					if (initPrice <= 0)
					{
						try
						{
							var inst = Instrument.GetInstrument(requestedSymbol);
							if (inst?.MarketData?.Last?.Price > 0 && IsFinite(inst.MarketData.Last.Price))
								initPrice = inst.MarketData.Last.Price;
						}
						catch { }
					}

					// Keep waiting if no price yet (up to 30 attempts = 15 seconds)
					if (initPrice <= 0 && attempts < 30)
					{
						_statusBlock.Text = string.Format("Waiting for {0} price ({1})...",
							requestedSymbol, attempts);
						return;
					}

					// Final fallback — no price from TOS RTD or NinjaTrader after 15 seconds
					if (initPrice <= 0)
					{
						CancelPendingConnection();
						_statusBlock.Text = "No data: is thinkorswim running and logged in?";
						_connectBtn.Content = "CONNECT";
						_connectBtn.Background = Frz(100, 0, 0);
						if (_chain == null)
						{ TOSDataManager.Release(); _initialized = false; }
						else
						{
								RestoreActiveChainConfiguration();
						}
						return;
					}

					CancelPendingConnection();
					string validatedGridError;
					if (!OptionsChainState.TryValidateStrikeGrid(requestedSymbol, initPrice, requestedExpiration, requestedCount, requestedSpacing, out validatedGridError))
					{
						_statusBlock.Text = "Invalid chain: " + validatedGridError;
						if (_chain == null && _initialized) { TOSDataManager.Release(); _initialized = false; }
						RestoreActiveChainConfiguration();
						return;
					}
					OrbitLevelCache.ClearFor(_chain);
					ResetChainDependentState();
					_dataUnavailableSinceUtc = _disconnectedSinceUtc = default(DateTime);
					_prevDataStale = false;
					if (_chain != null) { _chain.Cleanup(); _chain = null; }
					// Clear cached gradient brushes — old GEX profile is stale
					_stripGreenGrad = null; _stripRedGrad = null; _lastGradientVersion = 0;
					_forceFullRefresh = true;  // first tick after rebuild must read all fields

					_chain = new OptionsChainState();
					_chain.Initialize(requestedSymbol,
						initPrice, requestedExpiration, requestedCount, requestedSpacing);
					RestoreActiveChainConfiguration();
					_chainInitUtc = DateTime.UtcNow;
					_lastSubscriptionHealUtc = default(DateTime); _healIntervalSeconds = SUBSCRIPTION_HEAL_SECONDS;
					_lastStructuralShiftUtc = default(DateTime);  // fresh readiness
					_cachedPattern = "";  // clear stale pattern
					_cachedPatternBrush = null;
					_prevPattern = "";
					_patternChangeTicks = 0;
					_regimeTransitionTicks = 0;
					_cachedGrid = null;  // force grid rebuild with new chain
				_ftCache.Clear();    // force text cache rebuild

					// Get NinjaTrader ES instrument for authoritative futures price
					// Uses MasterInstrument.GetNextExpiry — respects NT's rollover dates from CME,
					// so the front month switches automatically at rollover (e.g. ES 06 → ES 09 on roll date)
					_ntEsInstrument = null;
					_ntEsSeenPrice = 0; _ntEsSeenTime = default(DateTime); _ntEsChangedUtc = default(DateTime);
					try
					{
						// Bootstrap: any valid ES expiry gives access to the MasterInstrument
						int[] qMonths = { 3, 6, 9, 12 };
						int yr = DateTime.Now.Year;
						int mo = DateTime.Now.Month;
						Instrument bootstrap = null;
						for (int qi = 0; qi < qMonths.Length && bootstrap == null; qi++)
						{
							if (qMonths[qi] >= mo)
								bootstrap = Instrument.GetInstrument(string.Format(CultureInfo.InvariantCulture, "ES {0:D2}-{1:D2}", qMonths[qi], yr % 100));
						}
						if (bootstrap == null)
							bootstrap = Instrument.GetInstrument(string.Format(CultureInfo.InvariantCulture, "ES 03-{0:D2}", (yr + 1) % 100));

						if (bootstrap != null)
						{
							// Resolve actual front month via rollover-aware expiry lookup
							DateTime nextExpiry = bootstrap.MasterInstrument.GetNextExpiry(DateTime.Now);
							string frontName = "ES " + nextExpiry.ToString("MM-yy", CultureInfo.InvariantCulture);
							_ntEsInstrument = Instrument.GetInstrument(frontName);
							LogDiagnostic(
								"StructuralOrbitOptions: Front month '" + frontName + "' → " +
								(_ntEsInstrument != null ? "FOUND" : "null"), PrintTo.OutputTab1);
							if (_ntEsInstrument != null)
							{
								double testPrice = _ntEsInstrument.MarketData?.Last?.Price ?? 0;
								LogDiagnostic(
									"StructuralOrbitOptions: ES MarketData.Last.Price = " + testPrice, PrintTo.OutputTab1);
							}
						}
						// Fallback: bootstrap contract itself if front-month resolution failed
						if (_ntEsInstrument == null && bootstrap != null)
							_ntEsInstrument = bootstrap;
					}
					catch (Exception ex)
					{
						LogDiagnostic(
							"StructuralOrbitOptions: ES lookup error: " + ex.Message, PrintTo.OutputTab1);
						_ntEsInstrument = null;
					}

					// Subscribe to /ES for live futures price overlay
					TOSDataManager.Subscribe("LAST", "/ES", this);
					_esRtdKey = "LAST|/ES";
					_esTrace.Clear();
					_cachedResistance = 0; _cachedResistText = null; _cachedResistWidth = 0; _cachedResistArrow = "—";
					_cachedContrailSummary = ""; _cachedContrailBrush = null; _cachedMFP = 0; _cachedMFPLabel = ""; _cachedMFPBrush = null; _lastMFPCounter = 0;
					_prevEsPrice = 0;
					_prevTraceDealerDelta = double.NaN;
					_hedgeReversalLabel = null;
					_inWallTest = false; _cachedWallElasticity = 0; _cachedElasticityLabel = "—"; _cachedWallGexChange = 0; _cachedMomentumLabel = "—"; _cachedTimeToRespond = 0; _cachedResponseLabel = "—";
					_wallSegments.Clear(); _prevSegmentCWStrike = 0; _prevSegmentPWStrike = 0; _prevSegmentCW2Strike = 0; _prevSegmentPW2Strike = 0;
					// Reset volume baselines for clean start (DealerContracts recalculated stateless on next tick)
					for (int di = 0; di < _chain.AllStrikes.Count; di++)
						{ _chain.AllStrikes[di].PrevVolume = 0; _chain.AllStrikes[di].HasVolumeBaseline = false; }
					_sessionStats = new SessionStats(); _hasStructuralSnapshot = false;
					_gexTrend = 0;
					_prevNetGEX = 0;

					_statusBlock.Text = string.Format("{0} — Connected ({1} strikes{2}) [init: {3}]",
						requestedSymbol, _chain.AllStrikes.Count,
						_ntEsInstrument != null ? ", ES via NT" : ", ES via RTD",
						_chain.FormatStrike(initPrice));
					_connectBtn.Content = "CONNECTED";
					_connectBtn.Background = Frz(0, 140, 0);
					_needsRepaint = true;
					// WPF render tier diagnostic — Tier 0 = software rendering (all rasterization on CPU)
					int wpfTier = RenderCapability.Tier >> 16;
					LogDiagnostic(
						"StructuralOrbitOptions: WPF render tier " + wpfTier +
						(wpfTier == 0 ? " — SOFTWARE rendering, all rasterization on CPU (check GPU/driver/RDP)"
						 : " — hardware accelerated"), PrintTo.OutputTab1);
					if (wpfTier == 0)
						LogEvent("WPF SOFTWARE RENDERING — GPU off, high CPU", _putBrush);
				}
				else if (attempts > 20)
				{
					CancelPendingConnection();
					if (_chain == null) { TOSDataManager.Release(); _initialized = false; }
					RestoreActiveChainConfiguration();
					_statusBlock.Text = "Failed: " + TOSDataManager.LastError;
				}
				else { _statusBlock.Text = "Waiting for tos.rtd (" + attempts + ")..."; }
			};
			_connectTimer.Start();
		}

		#endregion

		private static bool IsFinite(double value)
		{ return !double.IsNaN(value) && !double.IsInfinity(value); }

		private static bool IsRecent(DateTime timestamp, DateTime utcNow)
		{
			// Stamps are taken from this machine's clock; a small backward step of it is not staleness.
			double age = (utcNow - timestamp).TotalSeconds;
			return timestamp != default(DateTime) && age >= -5.0 && age <= DATA_STALE_SECONDS;
		}

		private void EnsureRenderTimer()
		{
			if (_renderTimer != null) return;
			_renderTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
			_renderTimer.Tick += OnRenderTick;
			_renderTimer.Start();
		}

		private void CaptureEsQuote()
		{
			_esPrice = 0;
			_esInstrumentName = string.Empty;
			DateTime now = DateTime.UtcNow;
			if (_ntEsInstrument != null)
			{
				try
				{
					var last = _ntEsInstrument.MarketData != null ? _ntEsInstrument.MarketData.Last : null;
					if (last != null && IsFinite(last.Price) && last.Price > 0)
					{
						// Liveness is observed, never converted. A new print changes the event's
						// price or its time, and that change is stamped with this machine's clock.
						// The event time itself is in NinjaTrader's configured zone and on the
						// exchange's clock: comparing it with local UTC refuses live quotes on any
						// zone or clock difference. A quote that never changes (an expired
						// contract's last print) is never live.
						if (last.Price != _ntEsSeenPrice || last.Time != _ntEsSeenTime)
						{
							if (_ntEsSeenPrice > 0) _ntEsChangedUtc = now; // the first sight proves nothing
							_ntEsSeenPrice = last.Price; _ntEsSeenTime = last.Time;
						}
						if (IsQuoteLive(_ntEsChangedUtc, now))
						{ _esPrice = last.Price; _esInstrumentName = _ntEsInstrument.FullName; }
					}
				}
				catch { }
			}
			// RTD delivers changes only, so the last accepted update is the same observed liveness.
			if (_esPrice <= 0 && _esRtdKey != null && TOSDataManager.IsValueValid(_esRtdKey)
				&& IsQuoteLive(TOSDataManager.GetLastUpdateUtc(_esRtdKey), now))
			{
				double value = TOSDataManager.GetDoubleByKey(_esRtdKey);
				if (IsFinite(value) && value > 0) _esPrice = value;
			}
		}

		private static bool IsQuoteLive(DateTime changedUtc, DateTime utcNow)
		{
			double age = (utcNow - changedUtc).TotalSeconds;
			return changedUtc != default(DateTime) && age >= -5.0 && age <= ES_QUOTE_STALE_SECONDS;
		}

		// A missing ES quote cannot supply a zero-price observation or a live response verdict.
		// Preserve SPX-only structure and historical trace while cancelling ES-dependent episodes.
		private void ClearUnavailableEsState()
		{
			if (HasCurrentEsData) return;
			_divergenceEsSnapshot = 0; _divergenceSnapshotUtc = default(DateTime);
			_divergenceFlashUtc = default(DateTime); _divergenceActive = false;
			_inWallTest = false; _wallTestDotCount = 0; _wallTestRespondDots = 0;
			_cachedWallElasticity = 0; _cachedWallGexChange = 0; _cachedTimeToRespond = 0;
			_cachedElasticityLabel = "—"; _cachedMomentumLabel = "—"; _cachedResponseLabel = "—";
			_cachedElasticityBrush = _labelDim; _cachedMomentumBrush = _labelDim; _cachedResponseBrush = _labelDim;
			_cachedPattern = ""; _prevPattern = ""; _cachedPatternBrush = null;
			_cachedResistance = 0; _cachedResistText = null; _cachedResistWidth = 0; _cachedResistArrow = "—";
			_cachedMFP = 0; _cachedMFPLabel = ""; _cachedContrailSummary = "";
			_prevEsPrice = 0; _prevTraceDealerDelta = double.NaN;
		}

		private void UpdateEsDivergence(DateTime now3)
		{
			if (!HasCurrentEsData)
			{
				_divergenceEsSnapshot = 0; _divergenceSnapshotUtc = default(DateTime);
				_divergenceFlashUtc = default(DateTime); _divergenceActive = false;
				return;
			}
			if (_divergenceSnapshotUtc == default(DateTime) || (now3 - _divergenceSnapshotUtc).TotalSeconds >= 300)
			{
				_divergenceEsSnapshot = _esPrice;
				_divergenceSnapshotUtc = now3;
			}
			if (_divergenceEsSnapshot > 0 && (now3 - _divergenceSnapshotUtc).TotalSeconds >= 30)
			{
				double priceChange = _esPrice - _divergenceEsSnapshot;
				// Hysteresis: once flash is active, use wider tilt threshold to prevent flicker
				double tiltThresh = _divergenceActive ? 0.10 : 0.15;
				bool tiltBull = _chain.StructuralTilt > tiltThresh;
				bool tiltBear = _chain.StructuralTilt < -tiltThresh;
				bool priceFalling = priceChange < -2.0;
				bool priceRising = priceChange > 2.0;
				bool divergent = (tiltBull && priceFalling) || (tiltBear && priceRising);
				if (divergent && !_divergenceActive)
				{
					// Require 30s of persistent divergence before flashing
					if (_divergenceFlashUtc == default(DateTime))
						_divergenceFlashUtc = now3;  // first detection — start timer
					else if ((now3 - _divergenceFlashUtc).TotalSeconds >= 30)
						{ _divergenceActive = true; _divergenceFlashUtc = now3; }  // flash starts NOW
				}
				else if (!divergent)
				{
					_divergenceActive = false;
					_divergenceFlashUtc = default(DateTime);  // reset persistence timer
				}
			}
		}

		private void UpdateStructuralReadiness(DateTime now)
		{
			double secSinceShift = _lastStructuralShiftUtc != default(DateTime)
				? (now - _lastStructuralShiftUtc).TotalSeconds : 999;
			double secSinceInit = (now - _chainInitUtc).TotalSeconds;
			bool hasPattern = !string.IsNullOrEmpty(_cachedPattern) && _cachedPattern != "TRANSITIONAL";
			bool hasTilt = Math.Abs(_chain.StructuralTilt) > 0.10;
			bool hasRegime = _chain.NetGEX != 0;

			if (!HasCurrentEsData)
			{
				_readinessLabel = "ES DATA UNAVAILABLE — awaiting current ES/SPX basis";
				_readinessBrush = _exhaustBrush;
			}
			else if (secSinceShift < 180 || secSinceInit < 60)
			{
				// Shifted in last 3 minutes OR just initialized
				int secLeft = (int)(180 - secSinceShift);
				_readinessLabel = secSinceShift < 60
					? string.Format("⬤ STRUCTURE SHIFTING ({0}s ago)", (int)secSinceShift)
					: string.Format("⬤ STRUCTURE SHIFTING (settling {0}s)", secLeft > 0 ? secLeft : 0);
				_readinessBrush = _putBrush;
			}
			else if (secSinceShift < 300 || !hasPattern)
			{
				// 3-5 minutes since last shift, or no clear pattern yet
				_readinessLabel = "⬤ STABILIZING — watch for confirmation";
				_readinessBrush = _exhaustBrush;
			}
			else if (hasRegime && (hasTilt || hasPattern))
			{
				// 5+ minutes stable, regime clear, pattern or tilt declared
				// Now check if ALL signals are aligned in one direction
				bool tiltBearish = _chain.StructuralTilt < -0.10;
				bool tiltBullish = _chain.StructuralTilt > 0.10;
				bool dealerSell = _chain.DealerNetDelta > 0;   // positive delta = dealers sell to hedge
				bool dealerBuy = _chain.DealerNetDelta < 0;    // negative delta = dealers buy to hedge
				bool pathDown = _chain.PathOfLeastResistance == "DOWNWARD";
				bool pathUp = _chain.PathOfLeastResistance == "UPWARD";
				bool negGamma = _chain.NetGEX < 0;
				bool posGamma = _chain.NetGEX > 0;

				// Count directional signals (regime is behavioral, not directional)
				int bearishCount = 0;
				if (tiltBearish) bearishCount++;
				if (dealerSell) bearishCount++;
				if (pathDown) bearishCount++;

				// Count bullish signals
				int bullishCount = 0;
				if (tiltBullish) bullishCount++;
				if (dealerBuy) bullishCount++;
				if (pathUp) bullishCount++;

				int maxSignals = Math.Max(bearishCount, bullishCount);
				bool isBearishAligned = bearishCount >= 2;
				bool isBullishAligned = bullishCount >= 2;

				if (isBearishAligned || isBullishAligned)
				{
					// 2+ of 3 directional signals agree — ALIGNED
					string dir = isBearishAligned ? "SHORT" : "LONG";
					string signals = string.Format("{0}/3 signals",
						isBearishAligned ? bearishCount : bullishCount);
					_readinessLabel = string.Format("⬤ ALIGNED — {0} ({1})", dir, signals);
					_readinessBrush = _readyBrush;  // bright green = go
				}
				else
				{
					// Stable but signals conflict
					string dir = _chain.StructuralTilt > 0.10 ? "BULLISH LEAN"
						: _chain.StructuralTilt < -0.10 ? "BEARISH LEAN" : "MIXED";
					_readinessLabel = string.Format("⬤ DECLARED — {0} ({1}/3 aligned)", dir, maxSignals);
					_readinessBrush = _labelBright;  // white = stable but not aligned
				}
			}
			else
			{
				_readinessLabel = "⬤ STABILIZING — no clear pattern";
				_readinessBrush = _exhaustBrush;
			}
		}

		private bool CheckFiniteDecisionValues(params double[] values)
		{
			for (int i = 0; i < values.Length; i++)
				if (!IsFinite(values[i]))
				{
					_chain.RejectNonfiniteMetrics();
					CheckChainAvailability();
					return false;
				}
			return true;
		}

		private bool CheckChainAvailability()
		{
			DateTime now = DateTime.UtcNow;
			bool expired = _chain.ExpirationDate < OptionsChainState.NowEastern.Date;
			bool connected = TOSDataManager.IsConnected;
			// Connected but incomplete data never earns time toward a transport restart.
			if (connected) _disconnectedSinceUtc = default(DateTime);
			else if (_disconnectedSinceUtc == default(DateTime)) _disconnectedSinceUtc = now;
			bool settled = (now - _chainInitUtc).TotalSeconds >= CHAIN_SETTLE_SECONDS;
			if (!expired && connected && settled && _chain.HasUsableData)
			{
				if (_prevDataStale)
				{
					LogEvent("DATA LIVE", _callBrush); _statusBlock.Text = _chain.Underlying + " — DATA LIVE";
					// Volume traded during the outage is not one burst of flow on the first live tick.
					for (int i = 0; i < _chain.AllStrikes.Count; i++) _chain.AllStrikes[i].VolumeDelta = 0;
					_lastSentenceBuildUtc = default(DateTime);
					_forceFullRefresh = true;
				}
				else if (_hasComputedChain && _dataUnavailableSinceUtc != default(DateTime))
				{
					_statusBlock.Text = _chain.Underlying + " — Connected";
					_lastSentenceBuildUtc = default(DateTime);
				}
				_prevDataStale = false;
				_dataUnavailableSinceUtc = default(DateTime);
				return true;
			}
			if (_dataUnavailableSinceUtc == default(DateTime)) _dataUnavailableSinceUtc = now;
			double unavailableSeconds = (now - _dataUnavailableSinceUtc).TotalSeconds;
			// An ended expiration, a dead connection and a numerical fault are declared at once.
			// Anything else (a field blanked for a tick, a chain still loading, topics dropped by
			// another tool's restart and re-requested below) holds the last good state through a
			// short grace period, so that a momentary gap is not an outage.
			bool declared = expired || !connected || !_chain.HasFiniteData
				|| unavailableSeconds >= DATA_UNAVAILABLE_GRACE_SECONDS;
			// Only the last published snapshot is immutable during a grace period.
			// The current raw chain and the new ES quote cannot back a live display.
			_esBasisValid = false;
			_basis = 0;
			if (declared)
			{
				OrbitLevelCache.ClearFor(_chain);
				if (!_prevDataStale)
					LogEvent(expired ? "EXPIRATION ENDED" : "DATA UNAVAILABLE", _putBrush);
				_prevDataStale = true;
				_readinessLabel = expired ? "EXPIRATION ENDED — select a current chain" : "DATA UNAVAILABLE — waiting for valid options data";
				_readinessBrush = _exhaustBrush;
				_structuralSentence = _readinessLabel;
				_statusBlock.Text = _readinessLabel;
				// The trace, the event log and the session statistics describe the session and
				// survive an outage. Only the ES-dependent episodes in flight are cancelled.
				ClearUnavailableEsState();
			}
			else if (_hasComputedChain)
				_statusBlock.Text = "DATA HOLD — waiting for valid options data";
			if (!expired && connected) HealSubscriptions(true);
			// Only a dead COM connection is rebuilt, and only once it has stayed dead long enough
			// for another tool's restart of the shared connection to finish. A live connection
			// with no usable values has nothing a reconnect can supply.
			else if (!expired && (now - _disconnectedSinceUtc).TotalSeconds >= RECONNECT_DELAY_SECONDS
				&& (now - _lastStaleReconnect).TotalSeconds >= 90)
			{
				_lastStaleReconnect = now;
				InitializeChain();
			}
			_perfSwEngine.Stop();
			_orbitCanvas.InvalidateVisual();
			return false;
		}

		/// <summary>
		/// Re-request RTD topics that are not registered: a subscription the server refused, or
		/// every topic after another tool restarted the shared connection. Session state is
		/// untouched. Backs off while the same topics keep being refused.
		/// </summary>
		private void HealSubscriptions(bool urgent)
		{
			if (_chain == null || !TOSDataManager.IsConnected) return;
			DateTime now = DateTime.UtcNow;
			// Right after a build the subscription burst is still being delivered.
			if ((now - _chainInitUtc).TotalSeconds < SUBSCRIPTION_HEAL_SECONDS * 0.5) return;
			// 10 s, doubling to 5 min while the same topics keep being refused. An unusable chain
			// is retried sooner: at once the first time, then every 30 s at most.
			double wait = _healIntervalSeconds;
			if (urgent) wait = Math.Min(wait, _healIntervalSeconds <= SUBSCRIPTION_HEAL_SECONDS ? 2.0 : 30.0);
			if ((now - _lastSubscriptionHealUtc).TotalSeconds < wait) return;
			_lastSubscriptionHealUtc = now;
			int requested = _chain.ResubscribeMissing();
			if (_esRtdKey != null && !TOSDataManager.IsSubscribed(_esRtdKey, this))
			{ TOSDataManager.Subscribe("LAST", "/ES", this); requested++; }
			if (requested == 0) { _healIntervalSeconds = SUBSCRIPTION_HEAL_SECONDS; return; }
			_healIntervalSeconds = Math.Min(_healIntervalSeconds * 2, 300.0);
			_forceFullRefresh = true; // read every tier once the re-requested topics deliver
			LogDiagnostic("StructuralOrbitOptions: re-requested " + requested + " RTD topic(s)", PrintTo.OutputTab1);
		}

		private void ResetChainDependentState()
		{
			_hasComputedChain = false;
			_esTrace.Clear(); _eventLog.Clear(); _eventLogScrollPos = 0;
			_traceAddCounter = 0; _lastMFPCounter = 0;
			_prevEsPrice = 0; _prevTraceDealerDelta = double.NaN; _previousTraceFlipStrike = 0;
			_esPrice = 0; _basis = 0; _esBasisValid = false; _esInstrumentName = string.Empty;
			_cachedResistance = 0; _cachedResistText = null; _cachedResistWidth = 0; _cachedResistArrow = "—";
			_cachedContrailSummary = ""; _cachedContrailBrush = null; _cachedMFP = 0; _cachedMFPLabel = ""; _cachedMFPBrush = null;
			_hedgeReversalLabel = null; _hedgeReversalTicks = 0;
			_inWallTest = false; _wallTestDotCount = 0; _wallTestRespondDots = 0;
			_cachedWallElasticity = 0; _cachedElasticityLabel = "—"; _cachedWallGexChange = 0;
			_cachedMomentumLabel = "—"; _cachedTimeToRespond = 0; _cachedResponseLabel = "—";
			_wallSegments.Clear(); _prevSegmentCWStrike = 0; _prevSegmentPWStrike = 0; _prevSegmentCW2Strike = 0; _prevSegmentPW2Strike = 0;
			_sessionStats = new SessionStats(); _hasStructuralSnapshot = false; _prevNetGEX = 0; _gexTrend = 0;
			_lastStructuralShiftUtc = DateTime.UtcNow;
			_cachedPattern = ""; _cachedPatternBrush = null; _prevPattern = ""; _lastPatternTime = default(DateTime);
			_patternChangeTicks = 0; _regimeTransitionTicks = 0;
			_wallFlowEntries.Clear(); _wallFlowNorm = 0; _wallFlowDirection = 0;
			_wallFlowLabel = "QUIET"; _wallFlowBrush = _labelDim; _wallFlowContext = ""; _wallFlowPrevWallStrike = 0;
			_dealerDriftEntries.Clear(); _dealerDriftPerHour = 0; _dealerDriftLabel = "NEUTRAL"; _dealerDriftBrush = _labelDim;
			_ivSnapshots.Clear(); _ivVelocityPerHour = 0; _gammaFlowDollars = 0; _vannaFlowDollars = 0; _charmFlowDollars = 0;
			_flipCrossCount = 0; _prevPriceAboveFlipInit = false;
			_prevDriftMagnitude = 0; _prevDriftSnapshotUtc = default(DateTime); _driftTrendArrow = "";
			_cwShiftTimes.Clear(); _pwShiftTimes.Clear(); _cwMigrationLabel = "ANCHORED"; _pwMigrationLabel = "ANCHORED";
			_weatherReportFired = false; _weatherLine1 = ""; _weatherLine2 = ""; _weatherTicks = 0;
			_divergenceEsSnapshot = 0; _divergenceSnapshotUtc = default(DateTime); _divergenceFlashUtc = default(DateTime); _divergenceActive = false;
			_nearCallWall = false; _nearPutWall = false; _prevNearCallWall = false; _prevNearPutWall = false;
			_prevRegimeLabel = ""; _prevSweepState = ""; _prevStructuralState = ""; _lastFlashState = "";
			_readinessLabel = ""; _structuralSentence = ""; _cachedStateToken = ""; _regimeBarBrush = null;
			_lastSentenceBuildUtc = default(DateTime); _stateTransitionTicks = 0;
			_idleTickCount = 0; _tickCount = 0; _forceFullRefresh = true; _needsRepaint = true;
		}

		private static bool CanClassifyWallFlow(StrikeData strike)
		{
			return strike != null && strike.VolumeDelta > 0 && strike.HasValidQuote
				&& IsFinite(strike.Last) && strike.Last > 0 && strike.Bid <= strike.Ask
				&& strike.RtdKeys != null && strike.RtdKeys.Length > 7
				&& TOSDataManager.IsValueValid(strike.RtdKeys[7]);
		}

		private void UpdateStructuralChanges()
		{
			DateTime now = DateTime.UtcNow;
			double callWall = _chain.HasCallWall ? _chain.CallWallStrike : 0;
			double putWall = _chain.HasPutWall ? _chain.PutWallStrike : 0;
			double flip = _chain.HasGammaFlip ? _chain.GammaFlipStrike : 0;
			bool positive = _chain.HasGammaFlip ? _chain.PriceAboveFlip : _chain.NetGEX >= 0;
			if (_hasStructuralSnapshot)
			{
				if (LevelChanged(_sessionStats.PrevCallWallStrike, callWall, _chain.StrikeSpacing))
				{
					LogEvent(callWall > 0 ? "CW CHANGED → " + StrikeText(callWall) : "CW unavailable", _callBrush);
					_lastStructuralShiftUtc = now;
					_cwShiftTimes.Add(now);
				}
				if (LevelChanged(_sessionStats.PrevPutWallStrike, putWall, _chain.StrikeSpacing))
				{
					LogEvent(putWall > 0 ? "PW CHANGED → " + StrikeText(putWall) : "PW unavailable", _putBrush);
					_lastStructuralShiftUtc = now;
					_pwShiftTimes.Add(now);
				}
				if (LevelChanged(_sessionStats.PrevFlipStrike, flip, _chain.StrikeSpacing))
				{
					LogEvent(flip > 0 ? "FLIP CHANGED → " + StrikeText(flip) : "FLIP unavailable", _gammaFlipPen.Brush);
					_lastStructuralShiftUtc = now;
				}
				if (positive != _sessionStats.LastRegimePositive)
				{
					_sessionStats.RegimeTransitions++;
					LogEvent(string.Format("Regime → {0}", positive ? "+Γ" : "−Γ"), positive ? _callBrush : _putBrush);
					_lastStructuralShiftUtc = now; _regimeTransitionTicks = PresentationNow;
				}
			}
			_hasStructuralSnapshot = true;
			_sessionStats.PrevCallWallStrike = callWall; _sessionStats.PrevPutWallStrike = putWall; _sessionStats.PrevFlipStrike = flip;
			_sessionStats.LastRegimePositive = positive;
			while (_cwShiftTimes.Count > 0 && (now - _cwShiftTimes[0]).TotalMinutes > 30) _cwShiftTimes.RemoveAt(0);
			while (_pwShiftTimes.Count > 0 && (now - _pwShiftTimes[0]).TotalMinutes > 30) _pwShiftTimes.RemoveAt(0);
			_cwMigrationLabel = _cwShiftTimes.Count == 0 ? "ANCHORED" : (_cwShiftTimes.Count == 1 ? "SETTLED" : "MIGRATING");
			_pwMigrationLabel = _pwShiftTimes.Count == 0 ? "ANCHORED" : (_pwShiftTimes.Count == 1 ? "SETTLED" : "MIGRATING");
		}

		private static bool LevelChanged(double previous, double current, double spacing)
		{
			if (previous <= 0 || current <= 0) return (previous > 0) != (current > 0);
			// Subtracting two decimal strike prices can round one cell slightly short.
			double roundoff = Math.Max(previous, current) * (2.0 * 2.2204460492503131e-16);
			return Math.Abs(current - previous) >= spacing - Math.Min(roundoff, spacing * 0.25);
		}

		private void UpdateTraceAnalytics()
		{
			if (_esTrace.Count < 20 || _traceAddCounter == _lastMFPCounter) return;
			_lastMFPCounter = _traceAddCounter;

			// Mean Free Path: average distance between color transitions
			int colorChanges = 0;
			double distAccum = 0;
			int lastChangeIdx = 0;
			bool lastPosGamma = _esTrace[0].InPositiveGamma;
			bool lastWall = _esTrace[0].NearWall;
			string lastTerrain = _esTrace[0].TerrainLabel ?? "";
			for (int mi = 1; mi < _esTrace.Count; mi++)
			{
				var tp = _esTrace[mi];
				bool colorChanged = tp.InPositiveGamma != lastPosGamma
					|| tp.NearWall != lastWall
					|| (tp.TerrainLabel ?? "") != lastTerrain;
				if (colorChanged)
				{
					distAccum += Math.Abs(tp.SpxEquiv - _esTrace[lastChangeIdx].SpxEquiv);
					colorChanges++;
					lastChangeIdx = mi;
					lastPosGamma = tp.InPositiveGamma;
					lastWall = tp.NearWall;
					lastTerrain = tp.TerrainLabel ?? "";
				}
			}
			_cachedMFP = colorChanges > 0 ? distAccum / colorChanges : 0;
			_cachedMFPLabel = _cachedMFP > 15 ? "SPARSE" : (_cachedMFP > 5 ? "MODERATE" : "DENSE");
			_cachedMFPBrush = _cachedMFP > 15 ? _putBrush : (_cachedMFP > 5 ? _exhaustBrush : _callBrush);

			// Rolling resistance: avg Δ/pt across last 5 valid dots + acceleration arrow
			double resistSum = 0; int resistCount = 0;
			double r1 = 0, r2 = 0, r3 = 0; int rSlot = 0;
			for (int ri = _esTrace.Count - 1; ri >= Math.Max(0, _esTrace.Count - 5); ri--)
			{
				var rp = _esTrace[ri];
				if (Math.Abs(rp.PriceChangePts) >= 0.25 && rp.HedgeDeltaChange >= 1)
				{
					double rv = rp.HedgeDeltaChange / Math.Abs(rp.PriceChangePts);
					resistSum += rv; resistCount++;
					// Track last 3 for slope (r1=newest, r3=oldest)
					if (rSlot == 0) r1 = rv;
					else if (rSlot == 1) r2 = rv;
					else if (rSlot == 2) r3 = rv;
					rSlot++;
				}
			}
			_cachedResistance = resistCount > 0 ? resistSum / resistCount : 0;
			_cachedResistArrow = (rSlot >= 3 && r3 > 0)
				? (r1 > r2 && r2 > r3 ? "↑" : (r1 < r2 && r2 < r3 ? "↓" : "—"))
				: "—";
			_cachedResistArrowBrush = _cachedResistArrow == "↑" ? _resistCyanBrush
				: _cachedResistArrow == "↓" ? _resistMagentaBrush : _labelDim;

			// Pre-format resistance text and measure width (avoids per-frame string.Format + FtC)
			if (_cachedResistance > 0)
			{
				string rStr = _cachedResistance >= 1e6
					? string.Format("{0:F1}M", _cachedResistance / 1e6)
					: _cachedResistance >= 1e3
					? string.Format("{0:F0}K", _cachedResistance / 1e3)
					: string.Format("{0:F0}", _cachedResistance);
				double esC = _cachedResistance / 50.0;
				string esS = esC >= 1000
					? string.Format("{0:F1}K", esC / 1000)
					: string.Format("{0:F0}", esC);
				_cachedResistBrush = _cachedResistance >= 2e6 ? _resistMagentaBrush
					: _cachedResistance >= 500000 ? _resistCyanBrush : _labelBright;
				_cachedResistText = string.Format("   Resistance: {0} Δ/pt ({1} ES)", rStr, esS);
				_cachedResistWidth = FtC(_cachedResistText, 14, _cachedResistBrush).Width;
			}
			else { _cachedResistText = null; }

			// Contrail Summary: derive from recent trace shape
			int recentN = Math.Min(40, _esTrace.Count);
			int startIdx = _esTrace.Count - recentN;
			int greenCount = 0, redCount = 0, yellowCount = 0, purpleCount = 0;
			double recentRadiusTrend = 0;
			for (int ci = startIdx; ci < _esTrace.Count; ci++)
			{
				var tp = _esTrace[ci];
				if (tp.TerrainLabel == "FLIP ZONE") yellowCount++;
				else if (tp.NearWall) redCount++;
				else if (tp.InPositiveGamma) greenCount++;
				else purpleCount++;
				if (ci > startIdx)
					recentRadiusTrend += (tp.SpxEquiv - _esTrace[ci - 1].SpxEquiv);
			}
			if (yellowCount > recentN * 0.3)
			{ _cachedContrailSummary = "At regime boundary"; _cachedContrailBrush = _gammaFlipPen.Brush; }
			else if (redCount > recentN * 0.4)
			{ _cachedContrailSummary = "Wall friction dominant"; _cachedContrailBrush = _wallBrush; }
			else if (greenCount > recentN * 0.6 && Math.Abs(recentRadiusTrend) < 5)
			{ _cachedContrailSummary = "Dampening caught → reverting"; _cachedContrailBrush = _callBrush; }
			else if (greenCount > recentN * 0.6)
			{ _cachedContrailSummary = "Dampening active, drifting"; _cachedContrailBrush = _callBrush; }
			else if (purpleCount > recentN * 0.6)
			{ _cachedContrailSummary = "Amplifying → trend extending"; _cachedContrailBrush = _putBrush; }
			else if (greenCount + redCount > recentN * 0.7)
			{ _cachedContrailSummary = "Contained between walls"; _cachedContrailBrush = _exhaustBrush; }
			else
			{ _cachedContrailSummary = "Mixed terrain"; _cachedContrailBrush = _labelDim; }
		}

		#region Render Timer

		private void OnRenderTick(object sender, EventArgs e)
		{
			if (_cleanedUp) return;
			_perfSwEngine.Restart();
			if (_hedgeReversalLabel != null && PresentationAge(PresentationNow, _hedgeReversalTicks) >= 60)
				_hedgeReversalLabel = null;
			PopulateExpirations();
			TOSDataManager.PollRefresh();

			// Adaptive timer: slow to 1500ms when idle, 250ms when active
			_idleTickCount++;
			bool forceActive = _divergenceActive;  // keep timer fast during flash animation
			int target = (_idleTickCount > IDLE_THRESHOLD && !forceActive) ? 1500 : 250;
			if ((int)_renderTimer.Interval.TotalMilliseconds != target)
				_renderTimer.Interval = TimeSpan.FromMilliseconds(target);

			if (_chain != null && _chain.AllStrikes.Count > 0)
			{
				// ── Auto-reset at 9:30 ET — clear pre-market trace for clean RTH start ──
				DateTime eastern = OptionsChainState.NowEastern;
				bool pastOpen = eastern.Hour > 9 || (eastern.Hour == 9 && eastern.Minute >= 30);
				if (pastOpen && eastern.Date != _lastAutoResetDate)
				{
					_esTrace.Clear();
					_cachedResistance = 0; _cachedResistText = null; _cachedResistWidth = 0; _cachedResistArrow = "—";
					_cachedContrailSummary = ""; _cachedContrailBrush = null; _cachedMFP = 0; _cachedMFPLabel = ""; _cachedMFPBrush = null; _lastMFPCounter = 0;
					_eventLog.Clear(); _eventLogScrollPos = 0;
					_prevEsPrice = 0;
					_prevTraceDealerDelta = double.NaN;
					_hedgeReversalLabel = null;
					_lastAutoResetDate = eastern.Date;
					_inWallTest = false; _cachedWallElasticity = 0; _cachedElasticityLabel = "—"; _cachedWallGexChange = 0; _cachedMomentumLabel = "—"; _cachedTimeToRespond = 0; _cachedResponseLabel = "—";
					_wallSegments.Clear(); _prevSegmentCWStrike = 0; _prevSegmentPWStrike = 0; _prevSegmentCW2Strike = 0; _prevSegmentPW2Strike = 0;
				}
				// Per-instance reset — ensures each window's chain and flow state resets
				if (pastOpen && eastern.Date != _instanceResetDate)
				{
					_disconnectedSinceUtc = default(DateTime);
					_sessionStats = new SessionStats(); _hasStructuralSnapshot = false;
					_lastStructuralShiftUtc = DateTime.UtcNow;
					_cachedPattern = "";
					_cachedPatternBrush = null;
					_prevPattern = "";
					_patternChangeTicks = 0;
					_regimeTransitionTicks = 0;
					_wallFlowEntries.Clear(); _wallFlowNorm = 0;
					_wallFlowDirection = 0; _wallFlowLabel = "QUIET"; _wallFlowContext = ""; _wallFlowPrevWallStrike = 0;
					_dealerDriftEntries.Clear(); _dealerDriftPerHour = 0;
					_dealerDriftLabel = "NEUTRAL"; _dealerDriftBrush = _labelDim;
					_ivSnapshots.Clear(); _ivVelocityPerHour = 0;
					_gammaFlowDollars = 0; _vannaFlowDollars = 0; _charmFlowDollars = 0;
					_flipCrossCount = 0; _prevPriceAboveFlipInit = false;
					_prevDriftMagnitude = 0; _prevDriftSnapshotUtc = default(DateTime); _driftTrendArrow = "";
					_cwShiftTimes.Clear(); _pwShiftTimes.Clear();
					_cwMigrationLabel = "ANCHORED"; _pwMigrationLabel = "ANCHORED";
					_weatherReportFired = false;
					_weatherLine1 = ""; _weatherLine2 = ""; _weatherTicks = 0;
					_divergenceEsSnapshot = 0; _divergenceSnapshotUtc = default(DateTime);
					_divergenceFlashUtc = default(DateTime); _divergenceActive = false;
					_instanceResetDate = eastern.Date;
					_wallSegments.Clear(); _prevSegmentCWStrike = 0; _prevSegmentPWStrike = 0; _prevSegmentCW2Strike = 0; _prevSegmentPW2Strike = 0;
					// Reset volume baselines for clean session start (DealerContracts recalculated stateless)
					if (_chain != null)
						for (int i = 0; i < _chain.AllStrikes.Count; i++)
							{ _chain.AllStrikes[i].PrevVolume = 0; _chain.AllStrikes[i].HasVolumeBaseline = false; }
					LogEvent("Auto-reset at RTH open", _readyBrush);
					_statusBlock.Text = "Auto-reset: RTH session started";
				}

				// Reset idle only when RTD actually delivered new data
				if (TOSDataManager.LastRefreshUtc != default(DateTime)
					&& (DateTime.UtcNow - TOSDataManager.LastRefreshUtc).TotalSeconds < 2)
					_idleTickCount = 0;
				// Stay active during visual animations (state flash)
				if (PresentationAge(PresentationNow, _stateTransitionTicks) < 2.5)
					_idleTickCount = 0;

				// Capture a recent quote and its actual contract identity.
				CaptureEsQuote();

				// Re-request any topic the server refused or another tool's restart dropped.
				HealSubscriptions(false);

				// ── Tiered refresh cadence — fast/slow/OI clocks ──
				_tickCount++;
				// Rebuild every tier on the first usable reading after an interruption.
				bool forceFull = _forceFullRefresh || (_hasComputedChain
					&& _dataUnavailableSinceUtc != default(DateTime) && TOSDataManager.IsConnected);
				bool slowTick = forceFull || (_tickCount % 4 == 0);
				bool oiTick   = forceFull || (_tickCount % 40 == 0);
				_forceFullRefresh = false;

				// ── Refresh options data from TOS RTD (tiered field reading) ──
				_chain.RefreshRawRTD(slowTick, oiTick);

				// Source availability is based on option+underlying updates, never /ES traffic.
				if (!CheckChainAvailability()) return;
				_esBasisValid = false;
				if (_esPrice > 0 && _chain.UnderlyingPrice > 0 && _chain.Underlying == "SPX")
				{
					double liveBasis = _esPrice - _chain.UnderlyingPrice;
					if (IsFinite(liveBasis) && Math.Abs(liveBasis) < _chain.UnderlyingPrice * 0.01)
					{ _basis = liveBasis; _esBasisValid = true; }
				}
				if (!_esBasisValid) _basis = 0;
				ClearUnavailableEsState();

				// ── Fast path — DealerNetDelta for trace dots (every tick) ──
				// Uses cached Delta + fresh DealerContracts from fast field refresh
				_chain.RecomputeFastMetrics();
				if (!CheckChainAvailability()) return;

				// ── Slow path — full structural recomputation (every 4th tick, ~1s) ──
				// The initial forced refresh often falls inside the settle period.
				// Finish all derived metrics on the first usable tick, even if off cadence.
				if (!_hasComputedChain) slowTick = oiTick = true;
				if (slowTick)
				{
					_chain.RecomputeDerivedMetrics(oiTick);
					if (!CheckChainAvailability()) return;
					_hasComputedChain = true;

				// Publish structural levels to static cache for chart indicator consumption
				// Guard: only publish when GEX is computed from real positioning data (prevents empty snapshots during seeding)
				if (_chain.MaxAbsGEX > 0)
					OrbitLevelCache.Publish(_chain, _esBasisValid ? _esPrice : 0, _esBasisValid ? _esInstrumentName : string.Empty);
				else OrbitLevelCache.ClearFor(_chain);

				UpdateStructuralChanges();

				// ── Wall segment tracking — record wall migrations as time-bounded segments ──
				// Primary walls
				if (_chain.HasCallWall)
				{
					double cwStrike = _chain.CallWallStrike;
					if (_prevSegmentCWStrike == 0)
					{
						_prevSegmentCWStrike = cwStrike;
						_wallSegments.Add(new WallSegment { Strike = cwStrike, StartUtc = DateTime.UtcNow, EndUtc = DateTime.MaxValue, IsCallWall = true, IsPrimary = true });
					}
					else if (cwStrike != _prevSegmentCWStrike)
					{
						for (int wsi = _wallSegments.Count - 1; wsi >= 0; wsi--)
						{
							if (_wallSegments[wsi].IsCallWall && _wallSegments[wsi].IsPrimary && _wallSegments[wsi].EndUtc == DateTime.MaxValue)
							{ var wc = _wallSegments[wsi]; wc.EndUtc = DateTime.UtcNow; _wallSegments[wsi] = wc; break; }
						}
						_prevSegmentCWStrike = cwStrike;
						_wallSegments.Add(new WallSegment { Strike = cwStrike, StartUtc = DateTime.UtcNow, EndUtc = DateTime.MaxValue, IsCallWall = true, IsPrimary = true });
					}
				}
				else if (_prevSegmentCWStrike != 0)
				{
					// Wall disappeared — close active segment
					for (int wsi = _wallSegments.Count - 1; wsi >= 0; wsi--)
					{
						if (_wallSegments[wsi].IsCallWall && _wallSegments[wsi].IsPrimary && _wallSegments[wsi].EndUtc == DateTime.MaxValue)
						{ var wc = _wallSegments[wsi]; wc.EndUtc = DateTime.UtcNow; _wallSegments[wsi] = wc; break; }
					}
					_prevSegmentCWStrike = 0;
				}
				if (_chain.HasPutWall)
				{
					double pwStrike = _chain.PutWallStrike;
					if (_prevSegmentPWStrike == 0)
					{
						_prevSegmentPWStrike = pwStrike;
						_wallSegments.Add(new WallSegment { Strike = pwStrike, StartUtc = DateTime.UtcNow, EndUtc = DateTime.MaxValue, IsCallWall = false, IsPrimary = true });
					}
					else if (pwStrike != _prevSegmentPWStrike)
					{
						for (int wsi = _wallSegments.Count - 1; wsi >= 0; wsi--)
						{
							if (!_wallSegments[wsi].IsCallWall && _wallSegments[wsi].IsPrimary && _wallSegments[wsi].EndUtc == DateTime.MaxValue)
							{ var wc = _wallSegments[wsi]; wc.EndUtc = DateTime.UtcNow; _wallSegments[wsi] = wc; break; }
						}
						_prevSegmentPWStrike = pwStrike;
						_wallSegments.Add(new WallSegment { Strike = pwStrike, StartUtc = DateTime.UtcNow, EndUtc = DateTime.MaxValue, IsCallWall = false, IsPrimary = true });
					}
				}
				else if (_prevSegmentPWStrike != 0)
				{
					for (int wsi = _wallSegments.Count - 1; wsi >= 0; wsi--)
					{
						if (!_wallSegments[wsi].IsCallWall && _wallSegments[wsi].IsPrimary && _wallSegments[wsi].EndUtc == DateTime.MaxValue)
						{ var wc = _wallSegments[wsi]; wc.EndUtc = DateTime.UtcNow; _wallSegments[wsi] = wc; break; }
					}
					_prevSegmentPWStrike = 0;
				}
				// Secondary walls
				if (_chain.HasSecondCallWall)
				{
					double cw2Strike = _chain.SecondCallWallStrike;
					if (_prevSegmentCW2Strike == 0)
					{
						_prevSegmentCW2Strike = cw2Strike;
						_wallSegments.Add(new WallSegment { Strike = cw2Strike, StartUtc = DateTime.UtcNow, EndUtc = DateTime.MaxValue, IsCallWall = true, IsPrimary = false });
					}
					else if (cw2Strike != _prevSegmentCW2Strike)
					{
						for (int wsi = _wallSegments.Count - 1; wsi >= 0; wsi--)
						{
							if (_wallSegments[wsi].IsCallWall && !_wallSegments[wsi].IsPrimary && _wallSegments[wsi].EndUtc == DateTime.MaxValue)
							{ var wc = _wallSegments[wsi]; wc.EndUtc = DateTime.UtcNow; _wallSegments[wsi] = wc; break; }
						}
						_prevSegmentCW2Strike = cw2Strike;
						_wallSegments.Add(new WallSegment { Strike = cw2Strike, StartUtc = DateTime.UtcNow, EndUtc = DateTime.MaxValue, IsCallWall = true, IsPrimary = false });
					}
				}
				else if (_prevSegmentCW2Strike != 0)
				{
					for (int wsi = _wallSegments.Count - 1; wsi >= 0; wsi--)
					{
						if (_wallSegments[wsi].IsCallWall && !_wallSegments[wsi].IsPrimary && _wallSegments[wsi].EndUtc == DateTime.MaxValue)
						{ var wc = _wallSegments[wsi]; wc.EndUtc = DateTime.UtcNow; _wallSegments[wsi] = wc; break; }
					}
					_prevSegmentCW2Strike = 0;
				}
				if (_chain.HasSecondPutWall)
				{
					double pw2Strike = _chain.SecondPutWallStrike;
					if (_prevSegmentPW2Strike == 0)
					{
						_prevSegmentPW2Strike = pw2Strike;
						_wallSegments.Add(new WallSegment { Strike = pw2Strike, StartUtc = DateTime.UtcNow, EndUtc = DateTime.MaxValue, IsCallWall = false, IsPrimary = false });
					}
					else if (pw2Strike != _prevSegmentPW2Strike)
					{
						for (int wsi = _wallSegments.Count - 1; wsi >= 0; wsi--)
						{
							if (!_wallSegments[wsi].IsCallWall && !_wallSegments[wsi].IsPrimary && _wallSegments[wsi].EndUtc == DateTime.MaxValue)
							{ var wc = _wallSegments[wsi]; wc.EndUtc = DateTime.UtcNow; _wallSegments[wsi] = wc; break; }
						}
						_prevSegmentPW2Strike = pw2Strike;
						_wallSegments.Add(new WallSegment { Strike = pw2Strike, StartUtc = DateTime.UtcNow, EndUtc = DateTime.MaxValue, IsCallWall = false, IsPrimary = false });
					}
				}
				else if (_prevSegmentPW2Strike != 0)
				{
					for (int wsi = _wallSegments.Count - 1; wsi >= 0; wsi--)
					{
						if (!_wallSegments[wsi].IsCallWall && !_wallSegments[wsi].IsPrimary && _wallSegments[wsi].EndUtc == DateTime.MaxValue)
						{ var wc = _wallSegments[wsi]; wc.EndUtc = DateTime.UtcNow; _wallSegments[wsi] = wc; break; }
					}
					_prevSegmentPW2Strike = 0;
				}

				_chain.ComputePolarCoordinates(
					RadiusMapping == RadiusMode.Delta,
					AngleMapping == AngleMode.DTE);
				} // end slowTick

				// ── Wall Flow gauge — accumulate delta-weighted flow at nearest wall ──
				{
					DateTime now = DateTime.UtcNow;
					// Determine nearest wall and proximity threshold
					double nearestWallStrike = _chain.NearestWallStrike;
					double flowProximity = _chain.StrikeSpacing * 2;
					bool hasWall = _chain.HasCallWall || _chain.HasPutWall;

					// Clear buffer when nearest wall identity changes — old flow is irrelevant
					if (hasWall && nearestWallStrike != _wallFlowPrevWallStrike && _wallFlowPrevWallStrike > 0)
					{
						_wallFlowEntries.Clear();
					}
					if (!hasWall)
					{ _wallFlowEntries.Clear(); _wallFlowPrevWallStrike = 0; }
					else _wallFlowPrevWallStrike = nearestWallStrike;

					// Scan strikes near the nearest wall for volume delta
					if (hasWall)
					{
						for (int fi = 0; fi < _chain.AllStrikes.Count; fi++)
						{
							var fs = _chain.AllStrikes[fi];
							if (!CanClassifyWallFlow(fs)) continue;
							if (Math.Abs(fs.Strike - nearestWallStrike) > flowProximity) continue;

							// Classify: aggressive buyer or seller
							double mid = fs.Bid * 0.5 + fs.Ask * 0.5;
							bool aggressive = mid > 0 && fs.Last >= mid;

							// Flow direction: +1 = reinforcing wall, -1 = weakening wall
							// Dealer-gamma defense logic (uniform across call/put and wall type):
							//   Customer buys aggressively (at/above mid) → dealer sells option → dealer loses gamma → wall weakens
							//   Customer sells / below-mid print           → dealer buys option → dealer gains gamma → wall strengthens
							double dir = aggressive ? -1 : 1;

							double flow = dir * Math.Abs(fs.Delta) * fs.VolumeDelta * 100;
							if (!CheckFiniteDecisionValues(flow)) return;
							_wallFlowEntries.Add(new WallFlowEntry { Time = now, DeltaFlow = flow });
						}
					}

					// Trim entries older than 5 minutes
					while (_wallFlowEntries.Count > 0 && (now - _wallFlowEntries[0].Time).TotalSeconds > WALL_FLOW_WINDOW_SEC)
						_wallFlowEntries.RemoveAt(0);

					// Sum and classify
					double totalFlow = 0;
					double absFlow = 0;
					int tradeCount = _wallFlowEntries.Count;
					for (int fi = 0; fi < _wallFlowEntries.Count; fi++)
					{
						totalFlow += _wallFlowEntries[fi].DeltaFlow;
						absFlow += Math.Abs(_wallFlowEntries[fi].DeltaFlow);
					}


					if (!CheckFiniteDecisionValues(totalFlow, absFlow)) return;
					// Normalize: gauge shows how one-sided the flow is (0 = balanced, 1 = fully one-sided)
					_wallFlowNorm = absFlow > 0 ? Math.Min(1.0, Math.Abs(totalFlow) / (absFlow * 0.5 + 1)) : 0;

					// Direction and label
					if (_wallFlowNorm < 0.10 || !hasWall)
					{
						_wallFlowDirection = 0; _wallFlowLabel = "QUIET"; _wallFlowBrush = _labelDim;
					}
					else if (totalFlow > 0)
					{
						_wallFlowDirection = 1;
						_wallFlowLabel = _wallFlowNorm >= 0.60 ? "REINFORCING" : "HOLDING";
						_wallFlowBrush = _callBrush;
					}
					else
					{
						_wallFlowDirection = -1;
						_wallFlowLabel = _wallFlowNorm >= 0.60 ? "BREAKING" : "WEAKENING";
						_wallFlowBrush = _putBrush;
					}

					// Context line
					if (hasWall)
					{
						string wallTag = _chain.NearestWallIsCall
							? "CW " + StrikeText(_chain.CallWallStrike)
							: "PW " + StrikeText(_chain.PutWallStrike);
						string trend = _wallFlowDirection > 0 ? "▲" : (_wallFlowDirection < 0 ? "▼" : "—");
						_wallFlowContext = string.Format("{0}: {1:+#,##0;-#,##0}δ ({2} samples)  {3}",
							wallTag, Math.Abs(totalFlow) < 1 ? 0.0 : Math.Truncate(totalFlow), tradeCount, trend);
					}
					else
					{
						_wallFlowContext = "No wall detected";
					}
				}

				// ── Dealer Drift — rolling 15-minute rate of change in DealerNetDelta ──
				{
					DateTime now = DateTime.UtcNow;
					_dealerDriftEntries.Add(new DealerDriftEntry { Time = now, DealerNetDelta = _chain.DealerNetDelta });

					// Trim entries older than 15 minutes
					while (_dealerDriftEntries.Count > 0 && (now - _dealerDriftEntries[0].Time).TotalSeconds > DEALER_DRIFT_WINDOW_SEC)
						_dealerDriftEntries.RemoveAt(0);

					// Rebuild the rate only from observations still in the window.
					_dealerDriftPerHour = 0; _dealerDriftLabel = "NEUTRAL"; _dealerDriftBrush = _labelDim;
					if (_dealerDriftEntries.Count >= 2)
					{
						var oldest = _dealerDriftEntries[0];
						var newest = _dealerDriftEntries[_dealerDriftEntries.Count - 1];
						double elapsedHours = (newest.Time - oldest.Time).TotalHours;
						if (elapsedHours > 0.01)  // at least ~36 seconds of data
						{
							double drift = (newest.DealerNetDelta - oldest.DealerNetDelta) / elapsedHours;
							if (!CheckFiniteDecisionValues(drift)) return;
							_dealerDriftPerHour = drift;

							// Negative drift = DealerNetDelta becoming more negative = dealers buying = BUYING TAILWIND
							// Positive drift = DealerNetDelta becoming more positive = dealers selling = SELLING HEADWIND
							if (Math.Abs(drift) < 50000)
							{
								_dealerDriftLabel = "NEUTRAL"; _dealerDriftBrush = _labelDim;
							}
							else if (drift < 0)
							{
								_dealerDriftLabel = "BUYING TAILWIND"; _dealerDriftBrush = _callBrush;
							}
							else
							{
								_dealerDriftLabel = "SELLING HEADWIND"; _dealerDriftBrush = _putBrush;
							}
						}
					}
				}

				// ── Greek Wind trend arrow — snapshot every 5 min, compare magnitude ──
				{
					double currentMag = Math.Abs(_dealerDriftPerHour);
					DateTime now2 = DateTime.UtcNow;
					if (_prevDriftSnapshotUtc == default(DateTime))
					{
						_prevDriftMagnitude = currentMag;
						_prevDriftSnapshotUtc = now2;
					}
					else if ((now2 - _prevDriftSnapshotUtc).TotalSeconds >= 300)
					{
						double delta = currentMag - _prevDriftMagnitude;
						if (!CheckFiniteDecisionValues(delta)) return;
						if (delta > 50000) _driftTrendArrow = "▲";
						else if (delta < -50000) _driftTrendArrow = "▼";
						else _driftTrendArrow = "▬";
						_prevDriftMagnitude = currentMag;
						_prevDriftSnapshotUtc = now2;
					}
				}

				// ── IV Velocity — rolling 15-minute rate of change in MeanIV ──
				// Sample on slow ticks. Expire stale support even on a fast tick
				// immediately after a dispatcher gap.
				{
					DateTime ivNow = DateTime.UtcNow;
					if (slowTick)
					{
						if (_chain.HasIVStatistics && _chain.MeanIV > 0.001)
							_ivSnapshots.Add(new IVSnapshotEntry { Time = ivNow, MeanIV = _chain.MeanIV });
						else
							_ivSnapshots.Clear();
					}
					int beforeTrim = _ivSnapshots.Count;
					while (_ivSnapshots.Count > 0 && (ivNow - _ivSnapshots[0].Time).TotalSeconds > IV_VELOCITY_WINDOW_SEC)
						_ivSnapshots.RemoveAt(0);
					if (slowTick || beforeTrim != _ivSnapshots.Count)
					{
						_ivVelocityPerHour = 0;
						if (_ivSnapshots.Count >= 2)
						{
							var ivOldest = _ivSnapshots[0];
							var ivNewest = _ivSnapshots[_ivSnapshots.Count - 1];
							double ivElapsed = (ivNewest.Time - ivOldest.Time).TotalHours;
							if (ivElapsed > 0.01)
								_ivVelocityPerHour = (ivNewest.MeanIV - ivOldest.MeanIV) / ivElapsed;
						}
					}
				}

				// ── Flow decomposition — three forces driving dealer hedging ──
				{
					double S = _chain.UnderlyingPrice;
					if (S > 0)
					{
						// Total flow (Greek Wind in $/hr). Negate: drift negative = buying → positive display.
						double totalFlowDollars = -_dealerDriftPerHour * S;

						// Charm flow: NetCharmFlow is raw delta change (customer convention).
						// DealerNetDelta = -Σ(delta × DealerContracts × 100), so charm's contribution to
						// dealer delta change = -NetCharmFlow. Hedge flow = -(dealer delta change)
						// = -(-NetCharmFlow) = NetCharmFlow. Divide by 1638 for /hr, × S for $.
						_charmFlowDollars = (_chain.NetCharmFlow / 1638.0) * S;

						// Vanna flow: NetVEX is dealer delta-change convention ($ per 0.01 IV shift).
						// Dealer HEDGE is opposite of delta change: delta up → sell, delta down → buy.
						// Negate to convert from delta-change to hedge-flow convention.
						_vannaFlowDollars = -_chain.NetVEX * (_ivVelocityPerHour / 0.01);

						// Gamma flow: residual after subtracting vanna and charm from total.
						_gammaFlowDollars = totalFlowDollars - _vannaFlowDollars - _charmFlowDollars;
					}
				}

				if (!CheckFiniteDecisionValues(_ivVelocityPerHour, _gammaFlowDollars, _vannaFlowDollars, _charmFlowDollars)) return;

				// ── Structural weather report — fires once after fully populated chain ──
				if (!_weatherReportFired && _chain.AllStrikes.Count > 10
					&& _chain.MaxAbsGEX > 0  // proves GEX computed from real positioning data
					&& _chain.DataTimestampUtc != default(DateTime)
					&& (DateTime.UtcNow - _chain.DataTimestampUtc).TotalSeconds <= DATA_STALE_SECONDS)
				{
					_weatherReportFired = true;
					_weatherTicks = PresentationNow;

					// GEX balance
					double callPct = (_chain.TotalCallGEX + Math.Abs(_chain.TotalPutGEX)) > 0
						? Math.Abs(_chain.TotalCallGEX) / (Math.Abs(_chain.TotalCallGEX) + Math.Abs(_chain.TotalPutGEX))
						: 0.5;
					string density = callPct > 0.7 ? "Dense +Γ above ATM, thin below"
						: (callPct < 0.3 ? "Dense −Γ below ATM, thin above"
						: "Balanced +Γ/−Γ distribution");

					// Wall proximity
					string cwNote = _chain.HasCallWall
						? (Math.Abs(_chain.DistToCallWall) < 10 ? string.Format("CW tight at {0:+0;-0;+0}pts", _chain.DistToCallWall)
						: string.Format("CW at {0:+0;-0;+0}pts", _chain.DistToCallWall))
						: "No CW within range";
					string pwNote = _chain.HasPutWall
						? (Math.Abs(_chain.DistToPutWall) < 10 ? string.Format("PW tight at {0:+0;-0;+0}pts", _chain.DistToPutWall)
						: string.Format("PW at {0:+0;-0;+0}pts", _chain.DistToPutWall))
						: "No PW within range";

					// Net GEX character
					string gexChar = callPct > 0.7 ? "Net GEX heavy call-sided"
						: (callPct < 0.3 ? "Net GEX heavy put-sided" : "Net GEX balanced");

					// Structural expectation
					string expectation;
					if (callPct > 0.7 && !_chain.HasPutWall)
						expectation = "Expect dampened upside, open downside";
					else if (callPct < 0.3 && !_chain.HasCallWall)
						expectation = "Expect dampened downside, open upside";
					else if (callPct > 0.7)
						expectation = "Expect dampened upside, cushioned downside";
					else if (callPct < 0.3)
						expectation = "Expect dampened downside, cushioned upside";
					else
						expectation = "Expect structural friction in both directions";

					_weatherLine1 = string.Format("{0}. {1}. {2}.", density, cwNote, pwNote);
					_weatherLine2 = string.Format("{0}. {1}.", gexChar, expectation);

					// Compact event log entry
					string cw = _chain.HasCallWall ? string.Format("CW{0:+0;-0;+0}", _chain.DistToCallWall) : "NoCW";
					string pw = _chain.HasPutWall ? string.Format("PW{0:+0;-0;+0}", _chain.DistToPutWall) : "NoPW";
					string fl = _chain.HasGammaFlip ? "F" + StrikeText(_chain.GammaFlipStrike) : "NoFlip";
					string em = _chain.HasExpectedMove ? string.Format("EM±{0:0.########}", _chain.ExpectedMove) : "";
					string bal = callPct > 0.7 ? "Call-heavy" : (callPct < 0.3 ? "Put-heavy" : "Balanced");
					LogEvent(string.Format("{0} {1} {2} {3} {4}", bal, cw, pw, fl, em), _labelBright);
				}

				UpdateEsDivergence(DateTime.UtcNow);

				// Throttle sentence build to 1Hz — iterates all strikes, output rarely changes
				if ((DateTime.UtcNow - _lastSentenceBuildUtc).TotalSeconds >= 1.0)
				{
					_lastSentenceBuildUtc = DateTime.UtcNow;
					_structuralSentence = _chain.BuildStructuralSentence(UseEsDisplay ? _basis : 0);
					// Cache dominant state token — eliminates 8 Contains() calls per tick
					if (_structuralSentence.Contains("SWEEP")) _cachedStateToken = "SWEEP";
					else if (_structuralSentence.Contains("EXHAUST")) _cachedStateToken = "EXHAUST";
					else if (_structuralSentence.Contains("DECAY")) _cachedStateToken = "DECAY";
					else if (_structuralSentence.Contains("WALL")) _cachedStateToken = "WALL";
					else _cachedStateToken = "BALANCED";
				}

				// ── SESSION PATTERN CLASSIFICATION — throttled to once per 2 seconds ──
				// Runs in timer tick so strip/0DTE views get fresh pattern data
				if (HasCurrentEsData && _esTrace.Count > 20
					&& (DateTime.UtcNow - _lastPatternTime).TotalSeconds >= 2.0)
				{
					_lastPatternTime = DateTime.UtcNow;
					DateTime trNow2 = DateTime.Now;
					double sumRadius = 0, sumRadiusSq = 0;
					int wallTouches = 0, traceActive = 0;
					double maxTraceR = 0;

					for (int ti = 0; ti < _esTrace.Count; ti++)
					{
						var tp = _esTrace[ti];
						double age = (trNow2 - tp.Time).TotalSeconds;
						if (!_fullSessionTrace && age > ES_TRACE_DECAY_SEC) continue;
						traceActive++;
						double tR = Math.Abs(tp.SpxEquiv - _chain.OrbitCenter);
						sumRadius += tR;
						sumRadiusSq += tR * tR;
						if (tR > maxTraceR) maxTraceR = tR;
						if (tp.NearWall) wallTouches++;
					}

					if (traceActive > 10)
					{
						double meanR = sumRadius / traceActive;
						double variance = sumRadiusSq / traceActive - meanR * meanR;
						double stdR = variance > 0 ? Math.Sqrt(variance) : 0;
						double wallPct = (double)wallTouches / traceActive;

						string pattern;
						Brush patternBr;
						if (wallPct > 0.25 && stdR < meanR * 0.4)
						{ pattern = "WALL-BOUNDED RANGE — LOW EDGE"; patternBr = _exhaustBrush; }
						else if (stdR > meanR * 0.6 && maxTraceR > _chain.StrikeSpacing * 4)
						{ pattern = "TREND EXPANSION — MONITOR"; patternBr = _putBrush; }
						else if (meanR < _chain.StrikeSpacing * 1.5 && stdR < _chain.StrikeSpacing)
						{ pattern = "ATM PINNING — DECAY ZONE"; patternBr = _decayBrush; }
						else
						{ pattern = "TRANSITIONAL"; patternBr = _labelDim; }

						if (!string.IsNullOrEmpty(pattern) && pattern != _prevPattern
							&& !string.IsNullOrEmpty(_prevPattern))
						{
							_patternChangeTicks = PresentationNow;
							LogEvent(string.Format("Pattern: {0}", pattern), patternBr ?? _labelBright);
						}
						_prevPattern = pattern;
						_cachedPattern = pattern;
						_cachedPatternBrush = patternBr;
					}
					else { _cachedPattern = ""; _prevPattern = ""; _cachedPatternBrush = null; }
				}
				else if (!HasCurrentEsData || _esTrace.Count <= 20)
				{ _cachedPattern = ""; _prevPattern = ""; _cachedPatternBrush = null; }

				// ES trace recording — AFTER derived metrics (needs updated chain data)
				if (_esBasisValid && _esPrice > 0 && _chain.UnderlyingPrice > 0
					&& Math.Abs(_esPrice - _prevEsPrice) > 0.25)
				{
					double esSpxEquiv = _esPrice - _basis;
					bool nearCW = _chain.HasCallWall && Math.Abs(esSpxEquiv - _chain.CallWallStrike) < PROXIMITY_ALERT_PTS;
					bool nearPW = _chain.HasPutWall && Math.Abs(esSpxEquiv - _chain.PutWallStrike) < PROXIMITY_ALERT_PTS;
					bool nearFlip = _chain.HasGammaFlip && Math.Abs(esSpxEquiv - _chain.GammaFlipStrike) < _chain.StrikeSpacing * 2;
					bool inPosGamma = _chain.HasGammaFlip ? _chain.PriceAboveFlip : (_chain.NetGEX >= 0);

					string terrain;
					if (nearFlip) terrain = "FLIP ZONE";
					else if (nearCW || nearPW) terrain = "WALL ZONE";
					else if (inPosGamma) terrain = "+Γ FRICTION";
					else terrain = "−Γ AMPLIFICATION";

					double localGex = 0;
					for (int gi = 0; gi < _chain.AllStrikes.Count; gi++)
					{
						var gs = _chain.AllStrikes[gi];
						if (Math.Abs(gs.Strike - esSpxEquiv) < _chain.StrikeSpacing)
							localGex += gs.GEX;
					}
					double localNorm = _chain.MaxAbsGEX > 0 ? Math.Abs(localGex) / _chain.MaxAbsGEX : 0;

					double deltaSigned = double.IsNaN(_prevTraceDealerDelta)
						? 0 : (_chain.DealerNetDelta - _prevTraceDealerDelta);
					double deltaChange = Math.Abs(deltaSigned);
					_prevTraceDealerDelta = _chain.DealerNetDelta;
					double priceChange = _prevEsPrice > 0 ? (_esPrice - _prevEsPrice) : 0;

					// Hedge force decomposition: gamma vs non-gamma (residual computed at render time)
					double gammaC = 0;
					if (Math.Abs(deltaSigned) > 0)
					{
						double grossGamma = _chain.TotalCallGEX - _chain.TotalPutGEX;  // unsigned Σ(Gamma × DealerContracts × 100)
						gammaC = -priceChange * grossGamma;
					}

					if (!CheckFiniteDecisionValues(esSpxEquiv, localGex, localNorm, deltaSigned, deltaChange, priceChange, gammaC)) return;
					_esTrace.Add(new EsTracePoint
					{
						Price = _esPrice, SpxEquiv = esSpxEquiv, Time = DateTime.Now,
						InPositiveGamma = inPosGamma,
						NearWall = nearCW || nearPW,
						LocalGEXNorm = localNorm,
						TerrainLabel = terrain,
						SessionFraction = _chain.GetSessionFraction(DateTime.Now),
						HedgeDeltaChange = deltaChange,
						HedgeDeltaSigned = deltaSigned,
						PriceChangePts = priceChange,
						GammaContrib = gammaC
					});
					_traceAddCounter++;
					int traceMax = ES_TRACE_MAX_SESSION;  // always retain full session — F is a view-only toggle
					if (_esTrace.Count > traceMax)
						_esTrace.RemoveRange(0, _esTrace.Count - traceMax);
					_prevEsPrice = _esPrice;
					UpdateTraceAnalytics();
					if (!CheckFiniteDecisionValues(_cachedResistance, _cachedMFP)) return;

					// ── Hedge reversal detection ──
					// Scan for sustained one-directional hedge pressure followed by sign flip in both hedge and price
					// Expire the label after 60 seconds — do NOT clear on every trace update
					if (_hedgeReversalLabel != null && PresentationAge(PresentationNow, _hedgeReversalTicks) > 60)
						_hedgeReversalLabel = null;
					if (_esTrace.Count >= 8)
					{
						int lastIdx = _esTrace.Count - 1;
						var latest = _esTrace[lastIdx];

						int runCount = 0;
						double runMagSum = 0;
						double runPriceSum = 0;
						double runSign = 0;

						for (int ri = lastIdx - 1; ri >= Math.Max(0, lastIdx - 20); ri--)
						{
							var rp = _esTrace[ri];
							if (rp.HedgeDeltaChange < 50000) break;  // noise floor

							if (runCount == 0)
							{
								// First dot of potential sustained phase — must be opposite sign from latest
								if (rp.HedgeDeltaSigned * latest.HedgeDeltaSigned >= 0) break;
								runSign = Math.Sign(rp.HedgeDeltaSigned);
								runCount = 1;
								runMagSum = rp.HedgeDeltaChange;
								runPriceSum = rp.PriceChangePts;
							}
							else
							{
								if (Math.Sign(rp.HedgeDeltaSigned) != (int)runSign) break;
								runCount++;
								runMagSum += rp.HedgeDeltaChange;
								runPriceSum += rp.PriceChangePts;
							}
						}

						if (!CheckFiniteDecisionValues(runMagSum, runPriceSum)) return;
						double avgMag = runCount > 0 ? runMagSum / runCount : 0;
						bool priceFlipped = (runPriceSum < 0 && latest.PriceChangePts > 0)
							|| (runPriceSum > 0 && latest.PriceChangePts < 0);

						if (runCount >= 5 && avgMag >= 200000 && Math.Abs(runPriceSum) >= 2.0 && priceFlipped)
						{
							bool wasSelling = runSign > 0;
							_hedgeReversalLabel = string.Format("{0} exhausted ({1} dots, avg {2}, {3:+0.0;-0.0}pts)",
								wasSelling ? "Sell pressure" : "Buy pressure",
								runCount,
								avgMag >= 1e6 ? string.Format("{0:F1}M", avgMag / 1e6) : string.Format("{0:F0}K", avgMag / 1e3),
								runPriceSum);
							_hedgeReversalBrush = wasSelling ? _callBrush : _putBrush;
							_hedgeReversalTicks = PresentationNow;

							// Mark the reversal dot
							var marked = _esTrace[lastIdx];
							marked.IsHedgeReversal = true;
							marked.ReversalTicks = _hedgeReversalTicks;
							_esTrace[lastIdx] = marked;

							LogEvent("HEDGE REVERSAL — " + _hedgeReversalLabel, _hedgeReversalBrush);
						}
					}

					// ── Wall test tracking — structural response analytics ──
					{
						bool isNearWallNow = nearCW || nearPW;
						if (isNearWallNow && !_inWallTest)
						{
							// Entering wall proximity — freeze wall identity and start tracking
							_inWallTest = true;
							_wallTestDeepestPrice = _esPrice;
							_wallTestDotCount = 1;
							_wallTestRespondDots = 0;
							_wallTestIsCall = _chain.NearestWallIsCall;
							_wallTestStrike = _wallTestIsCall ? _chain.CallWallStrike : _chain.PutWallStrike;
							_wallTestStartGEX = _wallTestIsCall ? Math.Abs(_chain.CallWallGEX) : Math.Abs(_chain.PutWallGEX);
						}
						else if (isNearWallNow && _inWallTest)
						{
							// Inside wall test — update tracking using frozen wall identity
							_wallTestDotCount++;
							double spxPrice = _esPrice - _basis;
							if (Math.Abs(spxPrice - _wallTestStrike) < Math.Abs((_wallTestDeepestPrice - _basis) - _wallTestStrike))
								_wallTestDeepestPrice = _esPrice;

							// Check time-to-respond
							if (_wallTestRespondDots == 0 && _cachedResistance >= 500000)
								_wallTestRespondDots = _wallTestDotCount;
						}
						else if (!isNearWallNow && _inWallTest)
						{
							// Exiting wall proximity — compute elasticity and GEX change using frozen wall
							_inWallTest = false;
							_cachedWallElasticity = Math.Abs(_esPrice - _wallTestDeepestPrice);
							_cachedElasticityLabel = _cachedWallElasticity > 4 ? "SPRING" : (_cachedWallElasticity > 2 ? "CATCH" : "SPONGE");
							_cachedElasticityBrush = _cachedWallElasticity > 4 ? _resistCyanBrush : (_cachedWallElasticity > 2 ? _labelBright : _resistMagentaBrush);

							// Compare net GEX at the SAME strike that was tested (both call + put at strike)
							double currentWallGEX = 0;
							for (int gi = 0; gi < _chain.AllStrikes.Count; gi++)
							{
								var gs = _chain.AllStrikes[gi];
								if (gs.Strike == _wallTestStrike)
									currentWallGEX += gs.GEX;
							}
							currentWallGEX = Math.Abs(currentWallGEX);
							_cachedWallGexChange = _wallTestStartGEX > 0
								? (currentWallGEX - _wallTestStartGEX) / _wallTestStartGEX
								: 0;

							if (!CheckFiniteDecisionValues(_cachedWallElasticity, _cachedWallGexChange)) return;
							_cachedTimeToRespond = _wallTestRespondDots;
							_cachedResponseLabel = _cachedTimeToRespond == 0 ? "NO RESPONSE"
								: (_cachedTimeToRespond <= 2 ? "FAST" : (_cachedTimeToRespond <= 4 ? "MODERATE" : "SLOW"));
							_cachedResponseBrush = _cachedTimeToRespond == 0 ? _labelDim
								: (_cachedTimeToRespond <= 2 ? _resistCyanBrush : (_cachedTimeToRespond <= 4 ? _labelBright : _resistMagentaBrush));

							LogEvent(string.Format("Wall test: {0} ({1:F1}pts, {2:+0%;-0%} GEX, {3})",
								_cachedElasticityLabel, _cachedWallElasticity, _cachedWallGexChange, _cachedResponseLabel), _cachedElasticityBrush);
						}

						// Hedge momentum — trend of last 3 dot magnitudes
						if (_esTrace.Count >= 3)
						{
							double m1 = _esTrace[_esTrace.Count - 1].HedgeDeltaChange;
							double m2 = _esTrace[_esTrace.Count - 2].HedgeDeltaChange;
							double m3 = _esTrace[_esTrace.Count - 3].HedgeDeltaChange;
							_cachedMomentumLabel = (m1 > m2 && m2 > m3) ? "BUILDING ↑"
								: (m1 < m2 && m2 < m3) ? "FADING ↓" : "STEADY —";
							_cachedMomentumBrush = _cachedMomentumLabel.Contains("↑") ? _resistCyanBrush
								: _cachedMomentumLabel.Contains("↓") ? _resistMagentaBrush : _labelDim;
						}
					}

					// ── Session statistics accumulation ──
					double radiusFromATM = Math.Abs(esSpxEquiv - _chain.OrbitCenter);
					if (radiusFromATM > _sessionStats.MaxRadiusFromATM)
						_sessionStats.MaxRadiusFromATM = radiusFromATM;
					// Count discrete wall zone ENTRIES (transition only, not every tick inside)
					bool isNearWall = nearCW || nearPW;
					if (isNearWall && !_sessionStats.WasNearWall)
						_sessionStats.WallTouches++;
					_sessionStats.WasNearWall = isNearWall;
					if (inPosGamma) _sessionStats.SamplesInPosGamma++;
					else _sessionStats.SamplesInNegGamma++;

					// Flip crossing counter — only counts ES crossing a STABLE flip (not flip shifting past ES)
					if (!_prevPriceAboveFlipInit && _chain.HasGammaFlip)
					{
						_prevPriceAboveFlip = _chain.PriceAboveFlip;
						_prevPriceAboveFlipInit = true;
					}
					else if (_chain.HasGammaFlip && _chain.PriceAboveFlip != _prevPriceAboveFlip)
					{
						// Only count if flip strike hasn't moved (stable flip = ES crossed, not flip shifted)
						bool flipStable = _previousTraceFlipStrike > 0
							&& !LevelChanged(_previousTraceFlipStrike, _chain.GammaFlipStrike, _chain.StrikeSpacing);
						if (flipStable) _flipCrossCount++;
						_prevPriceAboveFlip = _chain.PriceAboveFlip;
					}
					_previousTraceFlipStrike = _chain.HasGammaFlip ? _chain.GammaFlipStrike : 0;


				}

				// Regime bar brush — runs every tick, not gated by ES movement
				if (_chain.HasGammaFlip)
				{
					bool nearFlipBar = Math.Abs(_chain.UnderlyingPrice - _chain.GammaFlipStrike) < _chain.StrikeSpacing * 2;
					_regimeBarBrush = nearFlipBar ? _traceBands[3, TRACE_ALPHA_BANDS - 1]  // yellow
						: _chain.PriceAboveFlip ? _traceBands[0, TRACE_ALPHA_BANDS - 1]    // green
						: _traceBands[1, TRACE_ALPHA_BANDS - 1];                           // purple
				}
				else _regimeBarBrush = null;  // no flip = no regime bar

				// GEX trend tracking
				double currentGEX = _chain.NetGEX;
				if (Math.Abs(currentGEX - _prevNetGEX) > Math.Abs(_prevNetGEX) * 0.02)
				{ _gexTrend = currentGEX > _prevNetGEX ? 1 : -1; }
				else { _gexTrend = 0; }
				_prevNetGEX = currentGEX;

				UpdateStructuralReadiness(DateTime.UtcNow);

				// Wall proximity detection
				_nearCallWall = _chain.HasCallWall && _chain.DistToCallWall >= 0 && _chain.DistToCallWall < PROXIMITY_ALERT_PTS;
				_nearPutWall = _chain.HasPutWall && _chain.DistToPutWall >= 0 && _chain.DistToPutWall < PROXIMITY_ALERT_PTS;

				// Compute transition booleans ONCE — shared by sound and event log
				bool callWallEntered = _nearCallWall && !_prevNearCallWall;
				bool putWallEntered = _nearPutWall && !_prevNearPutWall;
				bool callWallLeft = !_nearCallWall && _prevNearCallWall;
				bool putWallLeft = !_nearPutWall && _prevNearPutWall;

				// Sound alerts
				if (_soundEnabled)
				{
					if ((callWallEntered || putWallEntered) && (DateTime.UtcNow - _lastProxSoundTime).TotalSeconds > 3)
					{
						try { System.Media.SystemSounds.Asterisk.Play(); } catch { }
						_lastProxSoundTime = DateTime.UtcNow;
					}

					string stateKey = _cachedStateToken;

					if (!string.IsNullOrEmpty(stateKey) && stateKey != _prevStructuralState
						&& (DateTime.UtcNow - _lastStateSoundTime).TotalSeconds > 5)
					{
						try { System.Media.SystemSounds.Exclamation.Play(); } catch { }
						_lastStateSoundTime = DateTime.UtcNow;
					}
					_prevStructuralState = stateKey;
				}

				// ── Event logging (uses same transition booleans) ──
				if (callWallEntered)
					LogEvent("Near Call Wall " + StrikeText(_chain.CallWallStrike), _callBrush);
				if (putWallEntered)
					LogEvent("Near Put Wall " + StrikeText(_chain.PutWallStrike), _putBrush);
				if (callWallLeft)
					LogEvent("Left Call Wall zone", _labelDim);
				if (putWallLeft)
					LogEvent("Left Put Wall zone", _labelDim);

				// Update prev flags ONCE at the end
				_prevNearCallWall = _nearCallWall;
				_prevNearPutWall = _nearPutWall;

				// Regime transitions
				string regimeLabel = _chain.HasGammaFlip
					? (_chain.PriceAboveFlip ? "+Γ" : "−Γ") : "";
				if (!string.IsNullOrEmpty(regimeLabel) && regimeLabel != _prevRegimeLabel && !string.IsNullOrEmpty(_prevRegimeLabel))
					LogEvent(string.Format("Entered {0} zone", regimeLabel), regimeLabel == "+Γ" ? _callBrush : _putBrush);
				_prevRegimeLabel = regimeLabel;

				// SWEEP/EXHAUST state transitions
				{
					string sweepKey = (_cachedStateToken == "SWEEP" || _cachedStateToken == "EXHAUST") ? _cachedStateToken : "";
					if (!string.IsNullOrEmpty(sweepKey) && sweepKey != _prevSweepState)
						LogEvent(sweepKey + " detected near ATM", sweepKey == "SWEEP" ? _sweepBrush : _exhaustBrush);
					_prevSweepState = sweepKey;
				}


				// State transition flash — track when the dominant near-ATM state changes
				string flashState = _structuralSentence.Length > 0
					? _structuralSentence.Substring(0, Math.Min(10, _structuralSentence.Length)).Trim()
					: "";
				if (flashState != _lastFlashState && !string.IsNullOrEmpty(flashState))
				{
					_stateTransitionTicks = PresentationNow;
					_lastFlashState = flashState;
				}

				// ── Repaint gate — render only when something visual changed ──
				// slowTick:  structure, panel numbers, countdowns, gauges (1Hz baseline)
				// esMoved:   ES marker, callout price, wall distances (tracks every tick that prints)
				// animActive: time-driven flashes/fades that evolve without new data
				//             (windows match render code: state 2.0s→gate 2.5s, regime 5s,
				//              pattern 30s, weather 60s, divergence while active, reversal 60s)
				// mouse:     hover tooltips track live values under the cursor
				// UI/log:    combo changes, LoadSettings, LogEvent set _needsRepaint directly
				{
					long gateNow = PresentationNow;
					bool esMoved = Math.Abs(_esPrice - _lastRenderedEsPrice) > 0.001;
					bool animActive =
						PresentationAge(gateNow, _stateTransitionTicks) < 2.5
						|| PresentationAge(gateNow, _regimeTransitionTicks) < 5.0
						|| PresentationAge(gateNow, _patternChangeTicks) < 30.0
						|| PresentationAge(gateNow, _weatherTicks) < 60.0
						|| _divergenceActive
						|| _hedgeReversalLabel != null;
					if (slowTick || esMoved || animActive || _mouseInCanvas)
						_needsRepaint = true;
				}
			}

			// ── Perf instrumentation — engine tick complete ──
			_perfSwEngine.Stop();
			{
				double ems = _perfSwEngine.Elapsed.TotalMilliseconds;
				_perfEngineMsSum += ems;
				if (ems > _perfEngineMsMax) _perfEngineMsMax = ems;
				_perfEngineSamples++;
				if ((DateTime.UtcNow - _lastPerfLogUtc).TotalSeconds >= 30 && _perfEngineSamples > 0)
				{
					double eAvg = _perfEngineMsSum / _perfEngineSamples;
					double rAvg = _perfRenderSamples > 0 ? _perfRenderMsSum / _perfRenderSamples : 0;
					_perfLine = string.Format("engine {0:F1}/{1:F0}ms  render {2:F1}/{3:F0}ms  drawn {4}/{5}",
						eAvg, _perfEngineMsMax, rAvg, _perfRenderMsMax, _perfRenderSamples, _perfEngineSamples);
					LogDiagnostic("StructuralOrbitOptions PERF: " + _perfLine, PrintTo.OutputTab1);
					if (_perfEngineMsMax > 100 || _perfRenderMsMax > 100)
						LogEvent(string.Format("PERF: slow {0} {1:F0}ms max",
							_perfEngineMsMax >= _perfRenderMsMax ? "engine" : "render",
							Math.Max(_perfEngineMsMax, _perfRenderMsMax)), _putBrush);
					_perfEngineMsSum = 0; _perfEngineMsMax = 0; _perfEngineSamples = 0;
					_perfRenderMsSum = 0; _perfRenderMsMax = 0; _perfRenderSamples = 0;
					_lastPerfLogUtc = DateTime.UtcNow;
				}
			}

			if (_needsRepaint)
			{ _orbitCanvas.InvalidateVisual(); _needsRepaint = false; _lastRenderedEsPrice = _esPrice; }
		}

		#endregion

		#region Input

		private void OnKeyDown(object sender, KeyEventArgs e)
		{
			if ((_orbitCanvas == null || !_orbitCanvas.IsKeyboardFocusWithin) && !IsKeyboardFocused) return;
			if ((Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Windows)) != ModifierKeys.None) return;
			switch (e.Key)
			{
				case Key.Space:
					Mode = (ViewMode)(((int)Mode + 1) % 6);
					_modeBlock.Text = ModeDisplayName(Mode);
					_orbitCanvas.InvalidateVisual(); e.Handled = true; break;
				case Key.Add: case Key.OemPlus:
					_zoomFactor = Math.Min(5, _zoomFactor + 0.15);
					_orbitCanvas.InvalidateVisual(); e.Handled = true; break;
				case Key.Subtract: case Key.OemMinus:
					_zoomFactor = Math.Max(0.3, _zoomFactor - 0.15);
					_orbitCanvas.InvalidateVisual(); e.Handled = true; break;
				case Key.Home:
					_autoFit = !_autoFit;
					_orbitCanvas.InvalidateVisual(); e.Handled = true; break;
				case Key.L:
					_showLegend = !_showLegend;
					_orbitCanvas.InvalidateVisual(); e.Handled = true; break;
				case Key.S:
					_soundEnabled = !_soundEnabled;
					_statusBlock.Text = _soundEnabled ? "Sound alerts ON" : "Sound alerts OFF";
					_orbitCanvas.InvalidateVisual(); e.Handled = true; break;
				case Key.B:
					_esDisplayMode = !_esDisplayMode;
					_statusBlock.Text = _esDisplayMode
						? (_esBasisValid ? string.Format("ES mode (basis {0:+0.0;-0.0})", _basis) : "ES display selected — awaiting a current ES/SPX basis")
						: "Underlying price mode";
					_orbitCanvas.InvalidateVisual(); e.Handled = true; break;
				case Key.T:
					_showEsTrace = !_showEsTrace;
					_statusBlock.Text = _showEsTrace ? "ES trace ON" : "ES trace OFF";
					_orbitCanvas.InvalidateVisual(); e.Handled = true; break;
				case Key.U:
					_stripMode = !_stripMode;
					_statusBlock.Text = _stripMode ? "Strip view (unwrapped)" : "Orbit view (polar)";
					_orbitCanvas.InvalidateVisual(); e.Handled = true; break;
				case Key.R:
					DateTime rEastern = OptionsChainState.NowEastern;
					bool isRTH = rEastern.Hour >= 9 && (rEastern.Hour > 9 || rEastern.Minute >= 30)
						&& rEastern.Hour < 16;
					bool forceReset = (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift;

					if (!isRTH || forceReset)
					{
						// Full reset — pre-market or Shift+R override
						_esTrace.Clear();
					_cachedResistance = 0; _cachedResistText = null; _cachedResistWidth = 0; _cachedResistArrow = "—";
					_cachedContrailSummary = ""; _cachedContrailBrush = null; _cachedMFP = 0; _cachedMFPLabel = ""; _cachedMFPBrush = null; _lastMFPCounter = 0;
						_eventLog.Clear(); _eventLogScrollPos = 0;
						_prevEsPrice = 0;
						_prevTraceDealerDelta = double.NaN;
					_hedgeReversalLabel = null;
						_sessionStats = new SessionStats(); _hasStructuralSnapshot = false;
					_inWallTest = false; _cachedWallElasticity = 0; _cachedElasticityLabel = "—"; _cachedWallGexChange = 0; _cachedMomentumLabel = "—"; _cachedTimeToRespond = 0; _cachedResponseLabel = "—";
					_wallSegments.Clear(); _prevSegmentCWStrike = 0; _prevSegmentPWStrike = 0; _prevSegmentCW2Strike = 0; _prevSegmentPW2Strike = 0;
						_lastStructuralShiftUtc = DateTime.UtcNow;
						_cachedPattern = "";
						_cachedPatternBrush = null;
						_prevPattern = "";
						_patternChangeTicks = 0;
						_regimeTransitionTicks = 0;
						// QoL resets — full clear
						_flipCrossCount = 0; _prevPriceAboveFlipInit = false;
						_cwShiftTimes.Clear(); _pwShiftTimes.Clear();
						_cwMigrationLabel = "ANCHORED"; _pwMigrationLabel = "ANCHORED";
						_divergenceActive = false; _divergenceFlashUtc = default(DateTime);
						_divergenceEsSnapshot = 0; _divergenceSnapshotUtc = default(DateTime);
						_prevDriftMagnitude = 0; _prevDriftSnapshotUtc = default(DateTime);
						_driftTrendArrow = "";
						_weatherReportFired = false;
						_weatherLine1 = ""; _weatherLine2 = ""; _weatherTicks = 0;
						_wallFlowEntries.Clear(); _wallFlowNorm = 0;
						_wallFlowDirection = 0; _wallFlowLabel = "QUIET"; _wallFlowContext = ""; _wallFlowPrevWallStrike = 0;
						_dealerDriftEntries.Clear(); _dealerDriftPerHour = 0;
						_dealerDriftLabel = "NEUTRAL"; _dealerDriftBrush = _labelDim;
						_ivSnapshots.Clear(); _ivVelocityPerHour = 0;
						_gammaFlowDollars = 0; _vannaFlowDollars = 0; _charmFlowDollars = 0;
						// Reset volume baselines (DealerContracts recalculated stateless on next tick)
						if (_chain != null)
							for (int di = 0; di < _chain.AllStrikes.Count; di++)
								{ _chain.AllStrikes[di].PrevVolume = 0; _chain.AllStrikes[di].HasVolumeBaseline = false; }
						LogEvent("Full reset — trace + log cleared", _labelBright);
						_statusBlock.Text = "Full reset: trace and log cleared";
					}
					else
					{
						// RTH-safe reset — keep trace, reset readiness
						_sessionStats = new SessionStats(); _hasStructuralSnapshot = false;
						_lastStructuralShiftUtc = DateTime.UtcNow;
						_cachedPattern = "";
						_cachedPatternBrush = null;
						_prevPattern = "";
						_patternChangeTicks = 0;
						_regimeTransitionTicks = 0;
						// QoL resets — partial (keep migration history, drift arrow)
						_flipCrossCount = 0; _prevPriceAboveFlipInit = false;
						_divergenceActive = false; _divergenceFlashUtc = default(DateTime);
						_divergenceEsSnapshot = 0; _divergenceSnapshotUtc = default(DateTime);
						LogEvent("Readiness reset — trace preserved", _labelBright);
						_statusBlock.Text = "Readiness reset (Shift+R to clear trace)";
					}
					_orbitCanvas.InvalidateVisual(); e.Handled = true; break;
				case Key.F:
					_fullSessionTrace = !_fullSessionTrace;
					_statusBlock.Text = _fullSessionTrace
						? "Full session trace (no fade)"
						: "Tactical trace (5 min fade)";
					_orbitCanvas.InvalidateVisual(); e.Handled = true; break;
				case Key.P:
					_showPanel = !_showPanel;
					_statusBlock.Text = _showPanel ? "Panel visible" : "Panel hidden";
					_orbitCanvas.InvalidateVisual(); e.Handled = true; break;
			}
		}

		#endregion

		#region Render Resources

		private void InitBrushes()
		{
			_bgBrush = Frz(12, 12, 15); _anchorBrush = Brushes.White;
			_labelDim = Frz(90, 100, 120); _labelBright = Frz(200, 210, 220);
			_hoverBg = FrzA(210, 22, 22, 28);
			_legendBg = Frz(16, 16, 21);                       // opaque — no bleed-through
			_legendBorderPen = FP(58, 60, 72, 1.0);
			_legendSepPen = FP(42, 44, 54, 1.0);
			_regimePosGamma = FrzA(12, 0, 200, 83);
			_regimeNegGamma = FrzA(12, 255, 50, 50);
			_regimeLabelPos = FrzA(50, 0, 200, 83);
			_regimeLabelNeg = FrzA(50, 255, 50, 50);
			_readyBrush = FrzA(255, 80, 255, 120);  // bright green — distinct from call green
			_wallGlowBrush = FrzA(60, 255, 215, 0);
			_emBrush = FrzA(200, 120, 180, 255);
			_emFillBrush = FrzA(8, 120, 180, 255);
			_meterBgBrush = FrzA(40, 60, 60, 70);
			_resistCyanBrush = FrzA(255, 0, 220, 255);      // cyan — dense friction (≥500K)
			_resistMagentaBrush = FrzA(255, 220, 0, 220);    // magenta — extreme absorption (≥2M)
			var cardBorderBrush = FrzA(80, 55, 60, 75); _cardBorderPen = new Pen(cardBorderBrush, 1); _cardBorderPen.Freeze();
			_gexBarPosBrush = FrzA(160, 0, 200, 83);
			_gexBarNegBrush = FrzA(160, 255, 80, 80);

			// ES marker — bright cyan, high visibility against dark bg
			_esMarkerPen = FPA(0, 220, 255, 220, 2.5);
			_esMarkerBrush = FrzA(220, 0, 220, 255);

			// Pre-compute trace dot brushes: 4 terrain colors × 8 alpha bands
			byte[,] traceRGB = { {0,200,120}, {160,80,220}, {255,80,80}, {255,255,0} };
			_traceBands = new Brush[4, TRACE_ALPHA_BANDS];
			for (int ci = 0; ci < 4; ci++)
				for (int ai = 0; ai < TRACE_ALPHA_BANDS; ai++)
				{
					byte a = (byte)(30 + ai * 180 / (TRACE_ALPHA_BANDS - 1));
					_traceBands[ci, ai] = FrzA(a, traceRGB[ci, 0], traceRGB[ci, 1], traceRGB[ci, 2]);
				}

			// Pre-compute heatmap node brushes: 11 colors × 8 alpha bands
			// 0=Wall, 1=Sweep, 2=Exhaust, 3=Decay, 4=Pinning, 5=Accum, 6=Distrib, 7=Balanced, 8=None, 9=GEX+, 10=GEX-
			byte[,] nodeRGB = {
				{255,0,80}, {255,50,150}, {255,255,0}, {180,120,255}, {255,215,0},
				{0,180,255}, {255,100,50}, {70,110,150}, {90,100,120},
				{0,255,200}, {255,140,0}
			};
			_nodeBands = new Brush[NODE_COLORS, NODE_ALPHA_BANDS];
			for (int ci = 0; ci < NODE_COLORS; ci++)
				for (int ai = 0; ai < NODE_ALPHA_BANDS; ai++)
				{
					byte a = (byte)(40 + ai * 180 / (NODE_ALPHA_BANDS - 1));
					_nodeBands[ci, ai] = FrzA(a, nodeRGB[ci, 0], nodeRGB[ci, 1], nodeRGB[ci, 2]);
				}

			// Pre-compute volume pulse brushes (white at 8 alpha levels)
			_pulseBands = new Brush[8];
			for (int pi = 0; pi < 8; pi++)
				_pulseBands[pi] = FrzA((byte)(15 + pi * 15), 255, 255, 255);

			// Pre-compute tilt arrow pens and label brushes (8 alpha levels each direction)
			_tiltPenCall = new Pen[8]; _tiltPenPut = new Pen[8];
			_tiltBrCall = new Brush[8]; _tiltBrPut = new Brush[8];
			for (int ti = 0; ti < 8; ti++)
			{
				byte ta = (byte)(100 + ti * 155 / 7);
				_tiltPenCall[ti] = FPA(0, 200, 83, ta, 2.5);
				_tiltPenPut[ti] = FPA(255, 80, 80, ta, 2.5);
				_tiltBrCall[ti] = FrzA(ta, 0, 200, 83);
				_tiltBrPut[ti] = FrzA(ta, 255, 80, 80);
			}

			_callBrush = Frz(0, 200, 83); _putBrush = Frz(255, 80, 80);
			_gexPosBrush = Frz(0, 255, 200); _gexNegBrush = Frz(255, 140, 0);
			_sweepBrush = Frz(255, 50, 150); _exhaustBrush = Frz(255, 255, 0);
			_decayBrush = Frz(180, 120, 255); _wallBrush = Frz(255, 0, 80);
			_pinningBrush = Frz(255, 215, 0); _accumBrush = Frz(0, 180, 255);
			_distBrush = Frz(255, 100, 50); _balancedBrush = Frz(70, 110, 150);

			_gridPen = FP(26, 26, 34, 0.5);
			_leaderPen = FPA(255, 255, 255, 140, 1.0);  // white, visible on dark and yellow
			_nodeOutlinePen = FPA(255, 255, 255, 100, 1.2);  // node outline — distinguishes nodes from trace dots
			_highlightPen = FP(255, 255, 255, 1.5);
			_ringHighlightPen = FPA(255, 255, 255, 160, 2.4);
			_progressPen = FPA(255, 255, 255, 160, 2.5);
			_gammaFlipPen = FPD(255, 215, 0, 1.5);
			_maxPainPen = FPDot(255, 100, 50, 1.2);
			_emRingPen = FPDot(120, 180, 255, 1.2);
			_deltaRing10 = FPDot(80, 90, 110, 0.8);
			_deltaRing25 = FPDot(90, 100, 120, 0.8);
			_wallGlowPen = FPA(255, 215, 0, 120, 4.0);
			_callWallPen = FPA(0, 200, 83, 180, 2.5);
			_putWallPen = FPA(255, 80, 80, 180, 2.5);
			// Pre-computed segment pens at baked opacity (eliminates PushOpacity/Pop per segment)
			_cwPenHist = FPA(0, 200, 83, 90, 2.5);       // primary historical: 180 × 0.5
			_pwPenHist = FPA(255, 80, 80, 90, 2.5);
			_cwPenDash = FPA(0, 200, 83, 72, 2.5);       // primary dashed: 180 × 0.4
			_pwPenDash = FPA(255, 80, 80, 72, 2.5);
			_cw2PenActive = FPA(0, 200, 83, 66, 1.5);    // secondary active: 120 × 0.55
			_pw2PenActive = FPA(255, 80, 80, 66, 1.5);
			_cw2PenHist = FPA(0, 200, 83, 36, 1.5);      // secondary historical: 120 × 0.3
			_pw2PenHist = FPA(255, 80, 80, 36, 1.5);
			_cw2PenDash = FPA(0, 200, 83, 30, 1.5);      // secondary dashed: 120 × 0.25
			_pw2PenDash = FPA(255, 80, 80, 30, 1.5);

			_ftNoData = Ft("Click CONNECT to begin", 22, _labelDim);
			_ftOpen = Ft("OPEN", 14, _callBrush);
			_ftClose = Ft("CLOSE", 14, _putBrush);
			_hourLabels = new FormattedText[24];
			for (int h = 0; h < 24; h++)
				_hourLabels[h] = Ft(string.Format("{0}:00", h), 16, _labelDim);

			// Pre-computed ring labels
			int[] dteVals = { 0, 7, 14, 21, 30, 45 };
			_dteLabels = new FormattedText[dteVals.Length];
			for (int di = 0; di < dteVals.Length; di++)
				_dteLabels[di] = Ft(dteVals[di] + "d", 14, _labelDim);
			_ftD10 = Ft("Δ10", 16, _labelDim);
			_ftD25 = Ft("Δ25", 16, _labelDim);
			int[] moneyVals = { 1, 2, 5, 10 };
			_moneyLabels = new FormattedText[moneyVals.Length];
			for (int mi = 0; mi < moneyVals.Length; mi++)
				_moneyLabels[mi] = Ft(moneyVals[mi] + "%", 14, _labelDim);

			string[] ln = { "WALL", "SWEEP", "EXHAUST", "DECAY", "PINNING",
				"ACCUM", "DISTRIB", "BALANCED", "CALL", "PUT" };
			Brush[] lb = { _wallBrush, _sweepBrush, _exhaustBrush, _decayBrush,
				_pinningBrush, _accumBrush, _distBrush, _balancedBrush, _callBrush, _putBrush };
			_legendLabels = new FormattedText[ln.Length];
			for (int i = 0; i < ln.Length; i++)
				_legendLabels[i] = Ft(ln[i], 14, lb[i]);

			// Pre-compute static panel labels — eliminates 18 Ft() calls per frame
			_plStructOverview = Ft("STRUCTURAL OVERVIEW", 18, _labelBright);
			_plGexExposure = Ft("GEX EXPOSURE", 18, _labelBright);
			_plEventLog = Ft("EVENT LOG", 18, _labelDim);
			_plTilt = Ft("Tilt", 16, _labelDim);
			_plCallWall = Ft("Call Wall", 16, _labelDim);
			_plPutWall = Ft("Put Wall", 16, _labelDim);
			_plFlip = Ft("Flip", 16, _labelDim);
			_plMaxPain = Ft("Max Pain", 16, _labelDim);
			_plEM = Ft("Expected Move", 16, _labelDim);
			_plRegime = Ft("Regime", 16, _labelDim);
			_plDealer = Ft("Dealer", 16, _labelDim);
			_plWallFlow = Ft("Wall Flow", 16, _labelDim);
			_plDealerDrift = Ft("Greek Wind", 16, _labelDim);
			_plCharmPull = Ft("Charm Pull", 16, _labelDim);
			_plVannaExp = Ft("Vanna Exp", 16, _labelDim);
			_plGammaFlow = Ft("  Gamma Flow", 15, _labelDim);
			_plVannaFlow = Ft("  Vanna Flow", 15, _labelDim);
			_plCharmFlow = Ft("  Charm Flow", 15, _labelDim);

			// Pre-compute divergence flash brushes (8 alpha bands) — zero per-frame allocation
			_divergenceFlashBrushes = new Brush[8];
			for (int di = 0; di < 8; di++)
			{
				byte a = (byte)(40 + di * 24);  // 40 to 208
				_divergenceFlashBrushes[di] = FrzA(a, 255, 200, 0);  // warm amber
			}

			// Pre-compute regime flash brushes (8 alpha bands each) — eliminates ~600 FrzA per transition
			_regimeFlashGreenBrushes = new Brush[8];
			_regimeFlashRedBrushes = new Brush[8];
			for (int ri = 0; ri < 8; ri++)
			{
				byte a = (byte)(ri * 28);  // 0 to 196
				_regimeFlashGreenBrushes[ri] = FrzA(a, 0, 220, 120);
				_regimeFlashRedBrushes[ri] = FrzA(a, 220, 60, 60);
			}

			// Pre-compute pattern alert brushes (8 alpha bands) — eliminates ~1800 FrzA per pattern
			_patternFlashBrushes = new Brush[8];
			for (int pi = 0; pi < 8; pi++)
			{
				byte a = (byte)(pi * 31);  // 0 to 217
				_patternFlashBrushes[pi] = FrzA(a, 255, 200, 50);
			}

			// Pre-compute weather overlay brushes (16 alpha bands) — eliminates ~7200 FrzA per session
			_weatherTextBrushes = new Brush[16];
			_weatherBgBrushes = new Brush[16];
			for (int wi = 0; wi < 16; wi++)
			{
				byte ta = (byte)(wi * 13);   // 0 to 195
				byte ba = (byte)(wi * 12);   // 0 to 180
				_weatherTextBrushes[wi] = FrzA(ta, 200, 210, 220);
				_weatherBgBrushes[wi] = FrzA(ba, 18, 18, 22);
			}
			_plSkew = Ft("IV Skew", 16, _labelDim);
			_plDecay = Ft("Decay", 16, _labelDim);
			_plPath = Ft("Path", 16, _labelDim);
			_plData = Ft("Data", 16, _labelDim);
			_plRTH = Ft("RTH", 16, _labelDim);
			_plCallGex = Ft("CALL GEX", 16, _labelDim);
			_plPutGex = Ft("PUT GEX", 16, _labelDim);
			_plNetGex = Ft("NET GEX", 16, _labelDim);
		}

		private static Brush Frz(byte r, byte g, byte b)
		{ var x = new SolidColorBrush(Color.FromRgb(r, g, b)); x.Freeze(); return x; }
		private static Brush FrzA(byte a, byte r, byte g, byte b)
		{ var x = new SolidColorBrush(Color.FromArgb(a, r, g, b)); x.Freeze(); return x; }
		private static Pen FP(byte r, byte g, byte b, double w)
		{ var x = new SolidColorBrush(Color.FromRgb(r, g, b)); x.Freeze(); var p = new Pen(x, w); p.Freeze(); return p; }
		private static Pen FPA(byte r, byte g, byte b, byte a, double w)
		{ var x = new SolidColorBrush(Color.FromArgb(a, r, g, b)); x.Freeze(); var p = new Pen(x, w); p.Freeze(); return p; }
		private static Pen FPD(byte r, byte g, byte b, double w)
		{ var x = new SolidColorBrush(Color.FromRgb(r, g, b)); x.Freeze(); var p = new Pen(x, w) { DashStyle = DashStyles.Dash }; p.Freeze(); return p; }
		private static Pen FPDot(byte r, byte g, byte b, double w)
		{ var x = new SolidColorBrush(Color.FromRgb(r, g, b)); x.Freeze(); var p = new Pen(x, w) { DashStyle = DashStyles.Dot }; p.Freeze(); return p; }
		private static FormattedText Ft(string t, double sz, Brush br)
		{ return new FormattedText(t, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, _tf, sz, br, 1.0); }

		/// <summary>Cached FormattedText — avoids WPF text layout on repeated strings.
		/// Keyed by (text hash, size, brush identity). Immutable after creation.</summary>
		private FormattedText FtC(string t, double sz, Brush br)
		{
			int hash = t.GetHashCode() ^ sz.GetHashCode() ^ br.GetHashCode();
			FtEntry entry;
			if (_ftCache.TryGetValue(hash, out entry) && entry.Text == t
				&& entry.Size == sz && object.ReferenceEquals(entry.Brush, br))
				return entry.Ft;
			var ft = new FormattedText(t, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, _tf, sz, br, 1.0);
			_ftCache[hash] = new FtEntry { Text = t, Size = sz, Brush = br, Ft = ft };
			return ft;
		}

		/// <summary>Panel row value with collision management. Right-aligns at valX; if the
		/// value would invade the row's label (label right edge + 8px minimum gap), steps the
		/// font down to a 10pt floor until it fits. Values never truncate — information wins;
		/// reduced text is bottom-aligned to the original row baseline. Fixes the class of
		/// label/value overlap (e.g. "Vanna Exp$2.6B…") for every converted row.</summary>
		private void DrawValFit(DrawingContext dc, string txt, double size, Brush br,
			FormattedText rowLabel, double labelX, double valX, double y)
		{
			var ft = FtC(txt, size, br);
			double limit = valX - (labelX + rowLabel.Width) - 8;
			if (ft.Width > limit)
			{
				double h0 = ft.Height, s = size;
				while (s > 10 && ft.Width > limit) { s -= 1; ft = FtC(txt, s, br); }
				y += h0 - ft.Height;   // bottom-align shrunken value on the row baseline
			}
			dc.DrawText(ft, new Point(Math.Max(labelX + rowLabel.Width + 8, valX - ft.Width), y));
		}
		private static void P2S(double r, double th, double cx, double cy,
			out double sx, out double sy)
		{ sx = cx + r * Math.Cos(th); sy = cy + r * Math.Sin(th); }
		private static double FA(double f) { return f * 2 * Math.PI + Math.PI / 2; }

		/// <summary>Display price: SPX price + basis when ES mode is active.</summary>
		private double DP(double spxPrice)
		{ return UseEsDisplay ? spxPrice + _basis : spxPrice; }
		private string StrikeText(double strike) { return _chain.FormatStrike(DP(strike)); }
		/// <summary>Display label prefix: "ES" or "SPX".</summary>
		private string DPLabel { get { return UseEsDisplay ? "ES" : (_chain != null ? _chain.Underlying : UnderlyingSymbol); } }

		/// <summary>Format a signed delta value as ±K/M notation.</summary>
		private static string FormatSignedKM(double v)
		{
			string sign = v >= 0 ? "+" : "-";
			double abs = Math.Abs(v);
			if (abs >= 1e6) return string.Format("{0}{1:F1}M", sign, abs / 1e6);
			if (abs >= 1e3) return string.Format("{0}{1:F0}K", sign, abs / 1e3);
			return string.Format("{0}{1:F0}", sign, abs);
		}

		/// <summary>Record a structural event in the mini log.</summary>
		private void LogEvent(string text, Brush color)
		{
			_eventLog.Add(new EventEntry { Time = OptionsChainState.NowEastern, Text = text, Color = color });
			if (_eventLog.Count > EVENT_LOG_MAX) _eventLog.RemoveAt(0);
			_needsRepaint = true;  // new event must appear on next render check
		}

		/// <summary>Visible trace dots for render decimation: total count in full-session mode,
		/// unexpired (≤5min) count in tactical mode. Reverse scan — dots are time-ascending.</summary>
		private int VisibleTraceDots(DateTime now)
		{
			if (_fullSessionTrace) return _esTrace.Count;
			int n = 0;
			for (int vi = _esTrace.Count - 1; vi >= 0; vi--)
			{ if ((now - _esTrace[vi].Time).TotalSeconds > ES_TRACE_DECAY_SEC) break; n++; }
			return n;
		}

		// ES marker brushes (pre-initialized)
		private Pen _esMarkerPen;
		private Brush _esMarkerBrush;
		// Pre-computed trace color bands: [4 colors × 8 alpha levels]
		// Colors: 0=+Γ green, 1=−Γ red, 2=wall gold, 3=flip yellow
		private Brush[,] _traceBands;
		private const int TRACE_ALPHA_BANDS = 8;

		// Pre-computed heatmap node bands: [11 colors × 8 alpha levels]
		// Eliminates ~102 FrzA allocations per frame
		private Brush[,] _nodeBands;
		private const int NODE_ALPHA_BANDS = 8;
		private const int NODE_COLORS = 11;  // 9 states + GEX+ + GEX-
		// Pre-computed heatmap node brushes: [10 colors × 8 alpha levels]

		private Brush GetStateBrush(OptionsState state)
		{
			switch (state)
			{
				case OptionsState.Wall: return _wallBrush;
				case OptionsState.Sweep: return _sweepBrush;
				case OptionsState.Exhaust: return _exhaustBrush;
				case OptionsState.Decay: return _decayBrush;
				case OptionsState.Pinning: return _pinningBrush;
				case OptionsState.Accumulation: return _accumBrush;
				case OptionsState.Distribution: return _distBrush;
				case OptionsState.Balanced: return _balancedBrush;
				default: return _labelDim;
			}
		}

		private Color GetStateColor(OptionsState st)
		{
			switch (st)
			{
				case OptionsState.Wall: return Color.FromRgb(255, 0, 80);
				case OptionsState.Sweep: return Color.FromRgb(255, 50, 150);
				case OptionsState.Exhaust: return Color.FromRgb(255, 255, 0);
				case OptionsState.Decay: return Color.FromRgb(180, 120, 255);
				case OptionsState.Pinning: return Color.FromRgb(255, 215, 0);
				case OptionsState.Accumulation: return Color.FromRgb(0, 180, 255);
				case OptionsState.Distribution: return Color.FromRgb(255, 100, 50);
				case OptionsState.Balanced: return Color.FromRgb(70, 110, 150);
				default: return Color.FromRgb(90, 100, 120);
			}
		}

		/// <summary>Map state + GEX sign to pre-computed node brush band index.</summary>
		private static int GetNodeColorIndex(OptionsState st, bool gexPositive)
		{
			switch (st)
			{
				case OptionsState.Wall: return 0;
				case OptionsState.Sweep: return 1;
				case OptionsState.Exhaust: return 2;
				case OptionsState.Decay: return 3;
				case OptionsState.Pinning: return 4;
				case OptionsState.Accumulation: return 5;
				case OptionsState.Distribution: return 6;
				case OptionsState.Balanced: return 7;
				case OptionsState.None: return gexPositive ? 9 : 10;
				default: return gexPositive ? 9 : 10;
			}
		}

		#endregion

		#region Rendering

		private string PutCallRatioText
		{
			get { return _chain.TotalCallOI > 0 && _chain.HasPutOI ? _chain.PutCallRatio.ToString("F2") : "—"; }
		}

		private string SideVolumeText(bool isCall)
		{
			for (int i = 0; i < _chain.AllStrikes.Count; i++)
			{
				var leg = _chain.AllStrikes[i];
				if (leg.IsCall == isCall && leg.HasVolumeBaseline)
					return (isCall ? _chain.TotalCallVolume : _chain.TotalPutVolume).ToString("N0");
			}
			return "—";
		}

		private string StrikeActivityText(StrikeData leg)
		{
			return string.Format("OI:{0}  Vol:{1}",
				_chain.HasOpenInterest(leg) ? leg.OpenInterest.ToString("N0") : "—",
				leg.HasVolumeBaseline ? leg.Volume.ToString("N0") : "—");
		}

		private string WallActivityText(double strike, bool isCall)
		{
			// OI and volume are strike totals. IV belongs to the specified side.
			double oi = 0, volume = 0, iv = 0;
			bool callOI = false, putOI = false, callVol = false, putVol = false;
			for (int i = 0; i < _chain.AllStrikes.Count; i++)
			{
				var leg = _chain.AllStrikes[i];
				if (leg.Strike != strike) continue;
				oi += leg.OpenInterest;
				if (leg.IsCall) { callOI = _chain.HasOpenInterest(leg); callVol = leg.HasVolumeBaseline; }
				else { putOI = _chain.HasOpenInterest(leg); putVol = leg.HasVolumeBaseline; }
				volume += leg.Volume;
				if (leg.IsCall == isCall) iv = leg.IV;
			}
			return string.Format("OI: {0}  Vol: {1}  IV: {2}", callOI && putOI ? oi.ToString("N0") : "—",
				callVol && putVol ? volume.ToString("N0") : "—", iv >= 0.001 ? iv.ToString("P1") : "—");
		}

		private string StrikeIVText(StrikeData strike)
		{
			if (strike.IV < 0.001) return "IV:—  z:—";
			return string.Format("IV:{0:P2}  z:{1}", strike.IV,
				_chain.HasIVStatistics && _chain.StdDevIV > 0
					? ((strike.IV - _chain.MeanIV) / _chain.StdDevIV).ToString("+0.0;-0.0") : "—");
		}

		// Keep the original text and colors; measure the full drawing before constraining its viewport.
		private void QueueHoverTooltip(double preferredWidth, double preferredHeight, string key, Action<DrawingContext> drawContent)
		{
			var drawing = new DrawingGroup();
			using (DrawingContext tooltipDc = drawing.Open()) drawContent(tooltipDc);
			Rect bounds = drawing.Bounds;
			_tooltipWidth = Math.Max(preferredWidth, bounds.Right + 10);
			_tooltipHeight = Math.Max(preferredHeight, bounds.Bottom + 8);
			if (_tooltipKey != key) _tooltipScrollOffset = 0;
			_tooltipKey = key; _tooltipDrawing = drawing; _tooltipAnchor = _mousePos;
		}

		private void RenderHoverTooltip(DrawingContext dc, double w, double h)
		{
			// Width-only scaling keeps normal text size in short windows; excess height scrolls.
			double availableW = Math.Max(1, w - 20), availableH = Math.Max(1, h - 20);
			double tooltipScale = Math.Min(1, availableW / _tooltipWidth);
			double viewportW = _tooltipWidth * tooltipScale;
			double viewportH = Math.Min(_tooltipHeight * tooltipScale, availableH);
			bool canScroll = _tooltipHeight * tooltipScale > viewportH;
			double hintHeight = canScroll ? Math.Min(20, viewportH / 3) : 0;
			double visibleHeight = viewportH - hintHeight;
			_tooltipScrollMax = Math.Max(0, _tooltipHeight - visibleHeight / tooltipScale);
			_tooltipScrollOffset = Math.Max(0, Math.Min(_tooltipScrollMax, _tooltipScrollOffset));
			double x = Math.Max(10, Math.Min(_tooltipAnchor.X + 16, w - viewportW - 10));
			double y = Math.Max(10, Math.Min(_tooltipAnchor.Y - 10, h - viewportH - 10));
			dc.DrawRoundedRectangle(_hoverBg, null, new Rect(x, y, viewportW, viewportH), 4, 4);
			dc.PushClip(new RectangleGeometry(new Rect(x, y, viewportW, visibleHeight)));
			dc.PushTransform(new TranslateTransform(x, y - _tooltipScrollOffset * tooltipScale));
			dc.PushTransform(new ScaleTransform(tooltipScale, tooltipScale));
			try { dc.DrawDrawing(_tooltipDrawing); }
			finally { dc.Pop(); dc.Pop(); dc.Pop(); }
			if (canScroll)
			{
				string scrollHint = (_tooltipScrollOffset > 0 ? "↑ " : "") + "Wheel scrolls · Ctrl+wheel zooms"
					+ (_tooltipScrollOffset < _tooltipScrollMax ? " ↓" : "");
				dc.DrawText(FtC(scrollHint, 12, _labelBright), new Point(x + 8, y + visibleHeight + 2));
			}
		}

		/// <summary>False while the current reading is unusable, even inside the publication grace period. A quiet
		/// but usable chain stays current and is labelled STALE by its data age instead.</summary>
		private bool IsChainDataCurrent(DateTime utcNow)
		{
			return _chain != null && _hasComputedChain && _chain.ExpirationDate >= OptionsChainState.NowEastern.Date
				&& TOSDataManager.IsConnected && _chain.HasUsableData && _chain.HasFiniteData && !_prevDataStale;
		}

		/// <summary>Render entry shim — measures the full WPF render pass around RenderOrbit.
		/// Runs on the owning UI thread (same as the timer) — counter access is race-free.</summary>
		private void RenderRoot(DrawingContext dc, double w, double h)
		{
			_perfSwRender.Restart();
			_tooltipDrawing = null; _tooltipScrollMax = 0;
			RenderOrbit(dc, w, h);
			if (_tooltipDrawing != null) RenderHoverTooltip(dc, w, h);
			else { _tooltipKey = null; _tooltipScrollOffset = 0; }
			_perfSwRender.Stop();
			double rms = _perfSwRender.Elapsed.TotalMilliseconds;
			_perfRenderMsSum += rms;
			if (rms > _perfRenderMsMax) _perfRenderMsMax = rms;
			_perfRenderSamples++;
		}

		private void UpdatePresentationStatus()
		{
			_renderTicks = PresentationNow;
			_renderUtcNow = DateTime.UtcNow;
			_renderNow = DateTime.Now;
			if (_chain == null || _chain.AllStrikes.Count == 0 || !_chain.HasFiniteData)
			{
				string unavailable = _chain != null && !_chain.HasFiniteData
					? "DATA: UNAVAILABLE — numerical range exceeded" : "DATA: UNAVAILABLE";
				if (_cachedInfoText != unavailable) { _infoBlock.Text = unavailable; _cachedInfoText = unavailable; }
				_sentenceBlock.Text = "DATA UNAVAILABLE — waiting for valid options data";
				_sentenceBlock.Foreground = Brushes.Silver;
				return;
			}
			if (!IsChainDataCurrent(_renderUtcNow))
			{
				bool expired = _chain.ExpirationDate < OptionsChainState.NowEastern.Date;
				bool waiting = !expired && TOSDataManager.IsConnected && !_prevDataStale;
				string status = !waiting ? "UNAVAILABLE" : (_hasComputedChain ? "HOLD" : "LOADING");
				_infoBlock.Text = _cachedInfoText = "DATA: " + status;
				_sentenceBlock.Text = expired ? "EXPIRATION ENDED — select a current chain"
					: "DATA " + status + " — waiting for valid options data";
				_sentenceBlock.Foreground = Brushes.Silver;
				return;
			}
			double datAge = _chain.DataTimestampUtc != default(DateTime)
				? (_renderUtcNow - _chain.DataTimestampUtc).TotalSeconds : -1;
			// A quiet but still usable chain retains its structure.
			string freshness = !IsRecent(_chain.DataTimestampUtc, _renderUtcNow) ? "DATA: STALE"
				: (datAge < 2 ? "DATA: LIVE" : string.Format("DATA: {0:F0}s", datAge));

			string esInfo = _esPrice > 0 && !UseEsDisplay
				? (_esBasisValid ? string.Format(" | ES {0:F2} (b{1:+0.0;-0.0})", _esPrice, _basis)
					: string.Format(" | ES {0:F2} (basis unavailable)", _esPrice))
				: "";

			string info = string.Format(
				"{0} {1:F2}{2} | GEX: {3:+#,##0;-#,##0} | P/C: {4} | Flip: {5} | {6} | {7}",
				UseEsDisplay ? "ES" : _chain.Underlying,
				UseEsDisplay ? _esPrice : _chain.UnderlyingPrice,
				UseEsDisplay ? string.Format(" (SPX {0:F2})", _chain.UnderlyingPrice) : esInfo,
				_chain.NetGEX, PutCallRatioText,
				_chain.HasGammaFlip ? StrikeText(_chain.GammaFlipStrike) : "—",
				_autoFit ? "AUTO-FIT" : string.Format("Zoom: {0:F1}x", _zoomFactor),
				freshness);
			if (info != _cachedInfoText) { _infoBlock.Text = info; _cachedInfoText = info; }
			_sentenceBlock.Text = _structuralSentence;
			// State transition flash — bright white for 2 seconds
			bool isFlashing = PresentationAge(_renderTicks, _stateTransitionTicks) < 2.0;
			_sentenceBlock.Foreground = isFlashing ? Brushes.White : Brushes.Silver;

		}

		private void RenderOrbit(DrawingContext dc, double w, double h)
		{
			try
			{
				_panelRect = default(Rect); _eventLogRect = default(Rect);
				_legendRect = default(Rect); _legendScrollMax = 0;
				UpdatePresentationStatus();
				if (double.IsNaN(w) || double.IsInfinity(w) || double.IsNaN(h) || double.IsInfinity(h) || w < 10 || h < 10) return;
				dc.DrawRectangle(_bgBrush, null, new Rect(0, 0, w, h));

				if (_chain == null || _chain.AllStrikes.Count == 0)
				{
					dc.DrawText(_ftNoData, new Point(w / 2 - _ftNoData.Width / 2, h / 2));
					var csFt = FtC(TOSDataManager.IsConnected
						? "tos.rtd: Connected" : "tos.rtd: " + TOSDataManager.LastError,
						14, _labelDim);
					dc.DrawText(csFt, new Point(w / 2 - csFt.Width / 2, h / 2 + 30));
					return;
				}

				if (!_chain.HasFiniteData)
				{
					var numericHint = Ft("DATA UNAVAILABLE — numerical range exceeded", 14, _labelDim);
					numericHint.MaxTextWidth = Math.Max(1, w - 20);
					dc.DrawText(numericHint, new Point(10, 10));
					return;
				}

				if (!IsChainDataCurrent(_renderUtcNow))
				{
					var pending = Ft(_sentenceBlock.Text, 14, _labelDim);
					pending.MaxTextWidth = Math.Max(1, w - 20);
					dc.DrawText(pending, new Point(10, 10));
					return;
				}

				// Reserve a positive drawable region in every polar/split mode.
				if (w < 420 || h < 190)
				{
					var sizeHint = Ft("Enlarge this window to view the chart.", 14, _labelDim);
					sizeHint.MaxTextWidth = Math.Max(1, w - 20);
					dc.DrawText(sizeHint, new Point(10, 10));
					return;
				}
				// Guard: OrbitCenter must be positive and finite for all radius calculations.
				if (_chain.OrbitCenter <= 0 || double.IsNaN(_chain.OrbitCenter) || double.IsInfinity(_chain.OrbitCenter)) return;

				// Cache eviction: clear FtC cache every 500 frames (~2min at 4fps)
				if (++_ftCacheFrameCount > 500) { _ftCache.Clear(); _ftCacheFrameCount = 0; }


				// Pre-scan: visible hedge max for render-time normalization (all view paths use this)
				_visibleHedgeMax = 0;
				if (_esBasisValid && _showEsTrace && _esTrace.Count > 1)
				{
					DateTime preNow = _renderNow;
					for (int i = 0; i < _esTrace.Count; i++)
					{
						if (!_fullSessionTrace && (preNow - _esTrace[i].Time).TotalSeconds > ES_TRACE_DECAY_SEC) continue;
						if (_esTrace[i].HedgeDeltaChange > _visibleHedgeMax) _visibleHedgeMax = _esTrace[i].HedgeDeltaChange;
					}
				}

				// ═══ Strip mode: unwrapped time-vs-distance Cartesian view ═══
				if (_stripMode)
				{
					RenderStripView(dc, w, h);
					return;
				}

				UpdateLegendViewport(w, h);
				double margin = 85, cx = w / 2, cy = h / 2;
				double maxRR = Math.Min(cx, cy) - margin;

				// Invalidate cached progress arc on resize
				if (_cachedProgressArc != null && (Math.Abs(maxRR - _cachedProgressMaxRR) > 1
					|| Math.Abs(cx - _cachedProgressCx) > 1 || Math.Abs(cy - _cachedProgressCy) > 1))
					_cachedProgressArc = null;

				// --- Regime background tint (subtle radial gradient) ---
				if (_chain.HasGammaFlip)
				{
					Brush tint = _chain.PriceAboveFlip ? _regimePosGamma : _regimeNegGamma;
					dc.DrawEllipse(tint, null, new Point(cx, cy), maxRR * 0.9, maxRR * 0.9);

					// ── REGIME LABEL — persistent, dim, always visible on the fill ──
					string regimeText = _chain.PriceAboveFlip
						? "+Γ  DAMPENING" : "−Γ  AMPLIFYING";
					Brush regimeLabelBr = _chain.PriceAboveFlip ? _regimeLabelPos : _regimeLabelNeg;
					var regFt = FtC(regimeText, 22, regimeLabelBr);
					dc.DrawText(regFt, new Point(cx - regFt.Width / 2, cy - maxRR * 0.75));

					// ── REGIME TRANSITION FLASH — pulses for 5 seconds after +Γ ↔ −Γ flip ──
					double regimeFlashAge = PresentationAge(_renderTicks, _regimeTransitionTicks);
					if (regimeFlashAge < 5.0 && _regimeTransitionTicks != 0)
					{
						double flashIntensity = 1.0 - regimeFlashAge / 5.0;
						int flashIdx = Math.Min(7, (int)(flashIntensity * 7));
						Brush flashBr = _chain.PriceAboveFlip
							? _regimeFlashGreenBrushes[flashIdx]
							: _regimeFlashRedBrushes[flashIdx];
						string flashText = _chain.PriceAboveFlip ? "→ REGIME: +Γ DAMPENING" : "→ REGIME: −Γ AMPLIFYING";
						var flashFt = FtC(flashText, 18, flashBr);
						dc.DrawText(flashFt, new Point(cx - flashFt.Width / 2, cy - maxRR * 0.75 - 24));
					}

					// ── STRUCTURAL READINESS — large, prominent, impossible to miss ──
					if (!string.IsNullOrEmpty(_readinessLabel) && _readinessBrush != null)
					{
						var rdFt = FtC(_readinessLabel, 18, _readinessBrush);
						dc.DrawText(rdFt, new Point(cx - rdFt.Width / 2, cy - maxRR * 0.75 + 28));
					}

					// ── PATTERN CHANGE ALERT — prominent for 30 seconds ──
					// Suppressed at small orbit sizes to avoid overlapping flip proximity warning
					double patternAge = PresentationAge(_renderTicks, _patternChangeTicks);
					if (patternAge < 30.0 && _patternChangeTicks != 0
						&& !string.IsNullOrEmpty(_cachedPattern) && maxRR > 180)
					{
						double fadeP = Math.Min(1.0, 1.0 - (patternAge - 20) / 10.0); // fade last 10s
						if (fadeP > 0)
						{
							byte pAlpha = (byte)(220 * fadeP);
							int pIdx = Math.Min(7, (int)(fadeP * 7));
							var pFt = FtC("PATTERN: " + _cachedPattern, 16,
								_patternFlashBrushes[pIdx]);
							dc.DrawText(pFt, new Point(cx - pFt.Width / 2, cy - maxRR * 0.75 + 50));
						}
					}
				}

				// ── FLIP PROXIMITY WARNING — escalating urgency as ES approaches ──
				if (_esBasisValid && _chain.HasGammaFlip && _esPrice > 0 && _chain.UnderlyingPrice > 0)
				{
					double distToFlip = Math.Abs(_chain.UnderlyingPrice - _chain.GammaFlipStrike);
					double flipProxPts = 15;  // start warning within 15 pts
					if (distToFlip < flipProxPts)
					{
						double urgency = 1.0 - distToFlip / flipProxPts;  // 0→1 as price approaches
						int flipIdx = Math.Max(0, Math.Min(7, (int)(urgency * 7)));
						string flipWarn = string.Format("⚠ REGIME BOUNDARY — {0:F1} pts", distToFlip);
						Brush flipWarnBr = _chain.PriceAboveFlip
							? _tiltBrPut[flipIdx]   // red warning: about to enter −Γ
							: _tiltBrCall[flipIdx];  // green: about to enter +Γ
						string flipContext = _chain.PriceAboveFlip
							? "↓ Below = AMPLIFICATION (moves extend)"
							: "↑ Above = DAMPENING (moves revert)";
						double flipLabelSize = 14 + urgency * 6;  // 14→20pt as urgency increases

						// Position the warning inside the orbit
						double warnY = cy - maxRR * 0.35;  // upper area of orbit
						var warnFt = Ft(flipWarn, flipLabelSize, flipWarnBr);
						dc.DrawText(warnFt, new Point(cx - warnFt.Width / 2, warnY));
						var ctxFt = Ft(flipContext, 14, flipWarnBr);
						dc.DrawText(ctxFt, new Point(cx - ctxFt.Width / 2, warnY + 22));
					}
				}

				// Max radius for scaling
				double maxR = 1.0;
				for (int i = 0; i < _chain.AllStrikes.Count; i++)
				{
					double r = _chain.AllStrikes[i].Radius;
					if (r > maxR) maxR = r;
				}
				if (_autoFit && _chain.AllStrikes.Count > 5)
				{
					_scratchDisps.Clear();
					for (int i = 0; i < _chain.AllStrikes.Count; i++)
						_scratchDisps.Add(_chain.AllStrikes[i].Radius);
					_scratchDisps.Sort();
					maxR = _scratchDisps[(int)(_scratchDisps.Count * 0.95)];
				}
				maxR = Math.Max(0.1, maxR);
				double scale = (maxRR / maxR) * _zoomFactor;

				// ═══════════════════════════════════════════════════
				// SPLIT VIEW — separate above/below halves
				// ═══════════════════════════════════════════════════
				if (Mode == ViewMode.Split)
				{
					RenderSplitView(dc, w, h, cx, cy, maxRR, scale, maxR);
					// Still render dashboard strip, legend, and hover in split mode
					goto renderOverlays;
				}

				// --- Grid layer (cached — rebuilds only when zoom/center/mode changes) ---
				bool gridDirty = _cachedGrid == null
					|| Math.Abs(cx - _cachedGridCx) > 1
					|| Math.Abs(cy - _cachedGridCy) > 1
					|| Math.Abs(maxRR - _cachedGridMaxRR) > 1
					|| Math.Abs(scale - _cachedGridScale) > 0.001
					|| _cachedGridRadMode != RadiusMapping
					|| _cachedGridAngMode != AngleMapping
					|| Math.Abs(_zoomFactor - _cachedGridZoom) > 0.001;

				if (gridDirty)
				{
					var dg = new DrawingGroup();
					using (var gdc = dg.Open())
					{
						// Radial spokes
						for (int d = 0; d < 360; d += 30)
						{
							double a = d / 360.0 * 2 * Math.PI + Math.PI / 2;
							double ex, ey; P2S(maxRR + 5, a, cx, cy, out ex, out ey);
							gdc.DrawLine(_gridPen, new Point(cx, cy), new Point(ex, ey));
						}

						// Distance rings
						if (RadiusMapping == RadiusMode.Delta)
						{
							double r10 = Math.Abs(0.10 - 0.50) * 2.0 * scale;
							double r25 = Math.Abs(0.25 - 0.50) * 2.0 * scale;
							if (r10 > 2 && r10 < maxRR)
							{
								gdc.DrawEllipse(null, _deltaRing10, new Point(cx, cy), r10, r10);
								gdc.DrawText(_ftD10, new Point(cx + 6, cy - r10 - 6));
							}
							if (r25 > 2 && r25 < maxRR)
							{
								gdc.DrawEllipse(null, _deltaRing25, new Point(cx, cy), r25, r25);
								gdc.DrawText(_ftD25, new Point(cx + 6, cy - r25 - 6));
							}
						}
						else
						{
							double[] mRings = { 1, 2, 5, 10 };
							for (int mi = 0; mi < mRings.Length; mi++)
							{
								double rPx = mRings[mi] * scale;
								if (rPx > 2 && rPx < maxRR)
								{
									gdc.DrawEllipse(null, _gridPen, new Point(cx, cy), rPx, rPx);
									gdc.DrawText(_moneyLabels[mi], new Point(cx + 6, cy - rPx - 6));
								}
							}
						}

						// Time / DTE labels
						if (AngleMapping == AngleMode.Session)
						{
							for (int hr = 11; hr <= 15; hr++)
							{
								double frac = (hr - 9.5) / 6.5;
								double a = FA(frac); double lx, ly;
								P2S(maxRR + 35, a, cx, cy, out lx, out ly);
								var ft = _hourLabels[hr % 24];
								gdc.DrawText(ft, new Point(lx - ft.Width / 2, ly - ft.Height / 2));
							}
							gdc.DrawText(_ftOpen, new Point(cx - _ftOpen.Width / 2, cy + maxRR + 32));
							gdc.DrawText(_ftClose, new Point(cx - _ftClose.Width / 2, cy + maxRR + 56));
						}
						else
						{
							double[] dtes = { 0, 7, 14, 21, 30, 45 };
							for (int di = 0; di < dtes.Length; di++)
							{
								double frac = Math.Min(1, dtes[di] / 45.0);
								double a = FA(frac); double lx, ly;
								P2S(maxRR + 35, a, cx, cy, out lx, out ly);
								gdc.DrawText(_dteLabels[di], new Point(lx - _dteLabels[di].Width / 2, ly - _dteLabels[di].Height / 2
									+ (di == dtes.Length - 1 ? _dteLabels[di].Height + 4 : 0)));
							}
						}
					}
					dg.Freeze();
					_cachedGrid = dg;
					_cachedGridCx = cx;
					_cachedGridCy = cy;
					_cachedGridMaxRR = maxRR;
					_cachedGridScale = scale;
					_cachedGridRadMode = RadiusMapping;
					_cachedGridAngMode = AngleMapping;
					_cachedGridZoom = _zoomFactor;
				}
				dc.DrawDrawing(_cachedGrid);

				// --- Session progress arc (cached — rebuilds only when fraction changes) ---
				if (AngleMapping == AngleMode.Session)
				{
					double sessFrac = _chain.GetSessionFraction(_renderNow);
					if (sessFrac > 0.01 && sessFrac < 0.99)
					{
						if (_cachedProgressArc == null || Math.Abs(sessFrac - _cachedProgressFrac) > 0.003)
						{
							double progR = maxRR + 8;
							double startA = FA(0), endA = FA(sessFrac);
							double cos0 = Math.Cos(startA), sin0 = Math.Sin(startA);
							double cosE = Math.Cos(endA), sinE = Math.Sin(endA);
							double sweep = sessFrac * 2 * Math.PI;
							var progSg = new StreamGeometry();
							using (var ctx = progSg.Open())
							{
								ctx.BeginFigure(new Point(cx + progR * cos0, cy + progR * sin0), false, false);
								ctx.ArcTo(new Point(cx + progR * cosE, cy + progR * sinE),
									new Size(progR, progR), 0, sweep > Math.PI, SweepDirection.Clockwise, true, false);
							}
							progSg.Freeze();
							_cachedProgressArc = progSg;
							_cachedProgressFrac = sessFrac;
							_cachedProgressMaxRR = maxRR;
							_cachedProgressCx = cx; _cachedProgressCy = cy;
						}
						dc.DrawGeometry(null, _progressPen, _cachedProgressArc);
					}
				}

				// --- GEX Heatmap (Structural Friction) ---
				if (Mode != ViewMode.Trace)
				{
					for (int i = 0; i < _chain.AllStrikes.Count; i++)
					{
						var s = _chain.AllStrikes[i];
						if (Mode == ViewMode.CallsOnly && !s.IsCall) continue;
						if (Mode == ViewMode.PutsOnly && s.IsCall) continue;

						double rPx = s.Radius * scale;
						if (rPx > maxRR + 20) continue;

						double sx, sy; P2S(rPx, s.PolarAngle, cx, cy, out sx, out sy);

						double gexNorm = _chain.MaxAbsGEX > 0
							? Math.Abs(s.GEX) / _chain.MaxAbsGEX : 0;
						double baseSize = 4 + gexNorm * 20;

						int nci = (s.State != OptionsState.None && s.State != OptionsState.Balanced)
							? GetNodeColorIndex(s.State, true)
							: GetNodeColorIndex(OptionsState.None, s.GEX >= 0);
						int nai = Math.Max(0, Math.Min(NODE_ALPHA_BANDS - 1,
							(int)(gexNorm * (NODE_ALPHA_BANDS - 1))));

						dc.DrawEllipse(_nodeBands[nci, nai], null, new Point(sx, sy), baseSize, baseSize);
						dc.DrawEllipse(null, _nodeOutlinePen, new Point(sx, sy), baseSize + 2, baseSize + 2);

						// Leader-line callout for significant GEX nodes
						if (gexNorm > 0.35 && s.State != OptionsState.None && s.State != OptionsState.Balanced)
						{
							string stateAbbr;
							switch (s.State)
							{
								case OptionsState.Wall: stateAbbr = "WALL"; break;
								case OptionsState.Sweep: stateAbbr = "SWEEP"; break;
								case OptionsState.Exhaust: stateAbbr = "EXHST"; break;
								case OptionsState.Decay: stateAbbr = "DECAY"; break;
								case OptionsState.Pinning: stateAbbr = "PIN"; break;
								case OptionsState.Accumulation: stateAbbr = "ACCUM"; break;
								case OptionsState.Distribution: stateAbbr = "DIST"; break;
								default: stateAbbr = ""; break;
							}
							if (!string.IsNullOrEmpty(stateAbbr))
							{
								// Leader line direction: calls go right, puts go left
								double lDir = s.IsCall ? 1 : -1;
								double lx2 = sx + lDir * (baseSize + 25);
								double ly2 = sy - 8;
								dc.DrawLine(_leaderPen, new Point(sx + lDir * baseSize, sy),
									new Point(lx2, ly2));

								string nodeInfo = string.Format("{0} {1}",
									stateAbbr, StrikeText(s.Strike));
								string gexInfo = string.Format("GEX:{0:+#,##0;-#,##0} ({1:P0})",
									s.GEX, gexNorm);

								double textX = s.IsCall ? lx2 + 4 : lx2 - 4;
								if (!s.IsCall)
								{
									var nFt = FtC(nodeInfo, 14, GetStateBrush(s.State));
									textX = lx2 - nFt.Width - 4;
									dc.DrawText(nFt, new Point(textX, ly2 - 8));
									var gFt = FtC(gexInfo, 14, _labelDim);
									dc.DrawText(gFt, new Point(lx2 - gFt.Width - 4, ly2 + 10));
								}
								else
								{
									dc.DrawText(FtC(nodeInfo, 14, GetStateBrush(s.State)),
										new Point(textX, ly2 - 8));
									dc.DrawText(FtC(gexInfo, 14, _labelDim),
										new Point(textX, ly2 + 10));
								}
							}
						}

						// Volume activity pulse — glow ring when strike has recent trading activity
						if (s.VolumeDelta > 0 && s.OpenInterest > 0)
						{
							double volIntensity = Math.Min(1.0, s.VolumeDelta / Math.Max(1, s.OpenInterest * 0.05));
							if (volIntensity > 0.1)
							{
								int pi = Math.Max(0, Math.Min(7, (int)(volIntensity * 7)));
								double pulseR = baseSize + 3 + volIntensity * 8;
								dc.DrawEllipse(_pulseBands[pi], null,
									new Point(sx, sy), pulseR, pulseR);
							}
						}
					}
				}

				// --- Strike trace markers ---
				if (Mode != ViewMode.Heatmap)
				{
					for (int i = 0; i < _chain.AllStrikes.Count; i++)
					{
						var s = _chain.AllStrikes[i];
						if (Mode == ViewMode.CallsOnly && !s.IsCall) continue;
						if (Mode == ViewMode.PutsOnly && s.IsCall) continue;

						double rPx = s.Radius * scale;
						if (rPx > maxRR + 20) continue;

						double sx, sy; P2S(rPx, s.PolarAngle, cx, cy, out sx, out sy);
						double sz = 3 + (s.Volume > 0 ? Math.Log(Math.Max(1, s.Volume), 10) * 0.8 : 0);
						Brush trBrush = s.State != OptionsState.None && s.State != OptionsState.Balanced
							? GetStateBrush(s.State) : (s.IsCall ? _callBrush : _putBrush);
						dc.DrawEllipse(trBrush, null, new Point(sx, sy), sz, sz);
					}
				}

				// --- Gamma Flip ring ---
				if (_chain.HasGammaFlip && _chain.GammaFlipStrike > 0 && _chain.UnderlyingPrice > 0)
				{
					double gfDisp = RadiusMapping == RadiusMode.Delta ? 0.1
						: Math.Abs(_chain.GammaFlipStrike - _chain.OrbitCenter) / _chain.OrbitCenter * 100;
					double gfR = gfDisp * scale;
					if (gfR > 2 && gfR < maxRR + 10)
					{
						dc.DrawEllipse(null, _gammaFlipPen, new Point(cx, cy), gfR, gfR);
						// Label at 10 o'clock position
						double gfLx, gfLy; P2S(gfR + 6, Math.PI * 1.25, cx, cy, out gfLx, out gfLy);
						dc.DrawText(FtC("FLIP " + StrikeText(_chain.GammaFlipStrike), 14, _gammaFlipPen.Brush),
							new Point(gfLx - 80, gfLy - 7));
					}
				}

				// --- Max Pain ring ---
				if (_chain.HasMaxPain && _chain.MaxPainStrike > 0 && _chain.UnderlyingPrice > 0)
				{
					double mpDisp = RadiusMapping == RadiusMode.Delta ? 0.15
						: Math.Abs(_chain.MaxPainStrike - _chain.OrbitCenter) / _chain.OrbitCenter * 100;
					double mpR = mpDisp * scale;
					if (mpR > 2 && mpR < maxRR + 10)
					{
						dc.DrawEllipse(null, _maxPainPen, new Point(cx, cy), mpR, mpR);
						// Label at 2 o'clock position
						double mpLx, mpLy; P2S(mpR + 6, -Math.PI * 0.25, cx, cy, out mpLx, out mpLy);
						dc.DrawText(FtC("MP " + StrikeText(_chain.MaxPainStrike), 14, _maxPainPen.Brush),
							new Point(mpLx, mpLy - 7));
					}
				}

				// --- Center anchor ---
				dc.DrawEllipse(_anchorBrush, null, new Point(cx, cy), 4, 4);
				{
					// Leader-line callout: ATM label offset lower-left from center dot
					double atmLx = cx - 160, atmLy = cy + 45;
					dc.DrawLine(_leaderPen, new Point(cx, cy + 4), new Point(atmLx + 150, atmLy + 4));
					var atmFt = FtC(string.Format("◆ ATM {0}  ({1:F2})",
						StrikeText(_chain.OrbitCenter), DP(_chain.UnderlyingPrice)), 14, _labelBright);
					dc.DrawText(atmFt, new Point(atmLx, atmLy));

					// Tilt text below ATM callout
					string tiltDir = _chain.StructuralTilt > 0.15 ? "BULLISH"
						: _chain.StructuralTilt < -0.15 ? "BEARISH" : "NEUTRAL";
					Brush tiltBr = _chain.StructuralTilt > 0.15 ? _callBrush
						: _chain.StructuralTilt < -0.15 ? _putBrush : _labelDim;
					dc.DrawText(FtC(string.Format("   → {0} ({1:P0})", tiltDir,
						Math.Abs(_chain.StructuralTilt)), 14, tiltBr),
						new Point(atmLx, atmLy + 20));
				}

				// --- Structural Tilt gravity arrow (visual only — label is in center stack) ---
				if (Math.Abs(_chain.StructuralTilt) > 0.08)
				{
					double tiltMag = Math.Abs(_chain.StructuralTilt);
					double arrowLen = 25 + tiltMag * 55;  // 25-80px
					double arrowAngle = _chain.StructuralTilt > 0 ? -Math.PI / 2 : Math.PI / 2;
					double ax = cx + arrowLen * Math.Cos(arrowAngle);
					double ay = cy + arrowLen * Math.Sin(arrowAngle);

					int tiltIdx = Math.Max(0, Math.Min(7, (int)(tiltMag * 7)));
					bool tiltUp = _chain.StructuralTilt > 0;
					var arrowPen = tiltUp ? _tiltPenCall[tiltIdx] : _tiltPenPut[tiltIdx];

					dc.DrawLine(arrowPen, new Point(cx, cy), new Point(ax, ay));
					double headLen = 10, headAngle2 = 0.4;
					double h1x = ax - headLen * Math.Cos(arrowAngle - headAngle2);
					double h1y = ay - headLen * Math.Sin(arrowAngle - headAngle2);
					double h2x = ax - headLen * Math.Cos(arrowAngle + headAngle2);
					double h2y = ay - headLen * Math.Sin(arrowAngle + headAngle2);
					dc.DrawLine(arrowPen, new Point(ax, ay), new Point(h1x, h1y));
					dc.DrawLine(arrowPen, new Point(ax, ay), new Point(h2x, h2y));
				}

				// --- Call Wall ring ---
				if (_chain.HasCallWall)
				{
					double cwDisp = RadiusMapping == RadiusMode.Delta ? 0.2
						: Math.Abs(_chain.CallWallStrike - _chain.OrbitCenter) / _chain.OrbitCenter * 100;
					double cwR = cwDisp * scale;
					if (cwR > 2 && cwR < maxRR + 15)
					{
						// Proximity glow — brighter when price is close
						if (_nearCallWall)
						{
							dc.DrawEllipse(_wallGlowBrush, _wallGlowPen, new Point(cx, cy), cwR, cwR);
						}
						dc.DrawEllipse(null, _callWallPen, new Point(cx, cy), cwR, cwR);
						string cwLabel = string.Format("▲ CW {0}  {1:F1}pts",
							StrikeText(_chain.CallWallStrike), Math.Abs(_chain.DistToCallWall));
						// Label at 1 o'clock
						double cwLx, cwLy; P2S(cwR + 6, -Math.PI / 3, cx, cy, out cwLx, out cwLy);
						dc.DrawText(FtC(cwLabel, 14, _callBrush), new Point(cwLx, cwLy - 7));
					}
				}

				// --- Put Wall ring ---
				if (_chain.HasPutWall)
				{
					double pwDisp = RadiusMapping == RadiusMode.Delta ? 0.2
						: Math.Abs(_chain.PutWallStrike - _chain.OrbitCenter) / _chain.OrbitCenter * 100;
					double pwR = pwDisp * scale;
					if (pwR > 2 && pwR < maxRR + 15)
					{
						if (_nearPutWall)
						{
							dc.DrawEllipse(_wallGlowBrush, _wallGlowPen, new Point(cx, cy), pwR, pwR);
						}
						dc.DrawEllipse(null, _putWallPen, new Point(cx, cy), pwR, pwR);
						string pwLabel = string.Format("▼ PW {0}  {1:F1}pts",
							StrikeText(_chain.PutWallStrike), Math.Abs(_chain.DistToPutWall));
						// Label at 7 o'clock
						double pwLx, pwLy; P2S(pwR + 6, Math.PI * 0.75, cx, cy, out pwLx, out pwLy);
						dc.DrawText(FtC(pwLabel, 14, _putBrush), new Point(pwLx - 160, pwLy - 7));
					}
				}

				// --- Expected Move ring (ATM straddle boundary) ---
				if (_chain.ExpectedMove > 0 && _chain.UnderlyingPrice > 0)
				{
					double emDisp = RadiusMapping == RadiusMode.Delta ? 0.45
						: _chain.ExpectedMove / _chain.OrbitCenter * 100;
					double emR = emDisp * scale;
					if (emR > 5 && emR < maxRR + 20)
					{
						var emPen = _emRingPen;
						dc.DrawEllipse(null, emPen, new Point(cx, cy), emR, emR);
						var emFill = _emFillBrush;
						dc.DrawEllipse(emFill, null, new Point(cx, cy), emR, emR);
						dc.DrawText(FtC(string.Format("EM ±{0:0.########}", _chain.ExpectedMove), 14,
							_emBrush),
							new Point(cx + emR * 0.7 + 6, cy - emR * 0.7 - 14));
					}
				}

				// --- ES Price Marker + Trace (live futures on SPX terrain) ---
				if (_esBasisValid && _esPrice > 0 && _chain.UnderlyingPrice > 0)
				{
					double oldestTrX = 0, oldestTrY = 0, newestTrX = 0, newestTrY = 0;
					bool foundFirstVisible = false;

					// ES trace trail — terrain-classified, fading dots with GEX halo
					if (_esBasisValid && _showEsTrace && _esTrace.Count > 1)
					{
						DateTime now = _renderNow;
						// Downsample when the VISIBLE dot set gets large (tactical counts unexpired only);
						// reversal X markers are never dropped by the stride
						int visDots = VisibleTraceDots(now);
						int traceStep = visDots > 2000 ? 3 : (visDots > 1000 ? 2 : 1);

						for (int i = 0; i < _esTrace.Count; i++)
						{
							var tp = _esTrace[i];
							if (traceStep > 1 && (i % traceStep) != 0 && !tp.IsHedgeReversal) continue;
							double age = (now - tp.Time).TotalSeconds;
							if (!_fullSessionTrace && age > ES_TRACE_DECAY_SEC) continue;
							double fade = _fullSessionTrace ? 1.0 : (1.0 - age / ES_TRACE_DECAY_SEC);

							double spxEquiv = tp.SpxEquiv;
							double tDisp = Math.Abs(spxEquiv - _chain.OrbitCenter) / _chain.OrbitCenter * 100;
							double tR = tDisp * scale;
							if (tR > maxRR + 15) continue;

							double tFrac = tp.SessionFraction;  // cached at recording time
							double tAngle = FA(tFrac);
							double tsx, tsy; P2S(tR, tAngle, cx, cy, out tsx, out tsy);

							// Track oldest/newest for ES TRAIL / NOW labels
							if (!foundFirstVisible) { oldestTrX = tsx; oldestTrY = tsy; foundFirstVisible = true; }
							newestTrX = tsx; newestTrY = tsy;

							// Terrain color index: 0=+Γ, 1=−Γ, 2=wall, 3=flip
							int colorIdx;
							if (tp.TerrainLabel == "FLIP ZONE") colorIdx = 3;
							else if (tp.NearWall) colorIdx = 2;
							else if (tp.InPositiveGamma) colorIdx = 0;
							else colorIdx = 1;

							int alphaIdx = Math.Max(0, Math.Min(TRACE_ALPHA_BANDS - 1,
								(int)(fade * (TRACE_ALPHA_BANDS - 1))));
							double hedgeNorm = _visibleHedgeMax > 0 ? Math.Pow(tp.HedgeDeltaChange / _visibleHedgeMax, 0.4) : 0;
							double tSz = 1.5 + fade * (1.0 + hedgeNorm * 7.5);
							dc.DrawEllipse(_traceBands[colorIdx, alphaIdx], null,
								new Point(tsx, tsy), tSz, tSz);

							// GEX halo — brighter/larger near high-GEX zones (use same cached brush)
							if (tp.LocalGEXNorm > 0.3 && fade > 0.3)
							{
								int haloIdx = Math.Max(0, Math.Min(TRACE_ALPHA_BANDS - 1,
									(int)(tp.LocalGEXNorm * fade * (TRACE_ALPHA_BANDS - 1) * 0.3)));
								double haloR = tSz + 2 + tp.LocalGEXNorm * 4;
								dc.DrawEllipse(_traceBands[colorIdx, haloIdx], null,
									new Point(tsx, tsy), haloR, haloR);
							}

							// Hedge reversal markers
							if (tp.IsHedgeReversal)
							{
								// Persistent X marker
								double cm = tSz + 4;
								dc.DrawLine(_leaderPen, new Point(tsx - cm, tsy - cm), new Point(tsx + cm, tsy + cm));
								dc.DrawLine(_leaderPen, new Point(tsx - cm, tsy + cm), new Point(tsx + cm, tsy - cm));

								// Flash ring (expanding, fading over 5 seconds)
								double flashAge = PresentationAge(_renderTicks, tp.ReversalTicks);
								if (flashAge < 5.0)
								{
									double flashAlpha = 1.0 - flashAge / 5.0;
									double flashR = tSz + 4 + flashAge * 6;
									dc.DrawEllipse(null, FPA(255, 255, 255, (byte)(flashAlpha * 200), 2.0),
										new Point(tsx, tsy), flashR, flashR);
								}
							}
						}
					}

					// ES TRAIL / NOW labels using positions tracked during the render loop
					if (foundFirstVisible)
					{
						dc.DrawText(FtC("ES TRAIL ›", 14, _labelDim), new Point(oldestTrX - 60, oldestTrY - 5));
						dc.DrawText(FtC("NOW", 14, _esMarkerBrush), new Point(newestTrX + 12, newestTrY - 5));
					}

					// ES current price marker — bright cyan dot
					{
						double esSpx = _esPrice - _basis;
						// Always use moneyness radius for ES marker (matches trace — Delta mode clusters at center)
						double esDisp = _chain.UnderlyingPrice > 0
							? Math.Abs(esSpx - _chain.OrbitCenter) / _chain.OrbitCenter * 100 : 0;
						double esR = esDisp * scale;
						double esFrac = _chain.GetSessionFraction(_renderNow);
						double esAngle = FA(esFrac);
						double esx, esy; P2S(Math.Min(esR, maxRR + 10), esAngle, cx, cy, out esx, out esy);

						// Outer ring + inner dot
						dc.DrawEllipse(null, _esMarkerPen, new Point(esx, esy), 8, 8);
						dc.DrawEllipse(_esMarkerBrush, null, new Point(esx, esy), 3, 3);

						// Leader-line callout: ES label — flip above when near bottom
						bool esCalloutAbove = esy > cy + maxRR * 0.25;
						double esLx = esx + 55;
						double esLy = esCalloutAbove ? esy - 145 : esy - 45;
						double leaderEndY = esLy + 14;  // connects to first line of callout text
						dc.DrawLine(_leaderPen, new Point(esx + 8, esy - 4), new Point(esLx - 2, leaderEndY));
						dc.DrawText(FtC(string.Format("● ES {0:F2}", _esPrice), 14, _esMarkerBrush),
							new Point(esLx, esLy));

						// Structural distances below ES callout
						double esLabelY = esLy + 18;
						if (_chain.HasCallWall)
						{
							dc.DrawText(FtC(string.Format("   ▲ CW {0}  {1:F0}pts",
								StrikeText(_chain.CallWallStrike), Math.Abs(_chain.DistToCallWall)), 14,
								Math.Abs(_chain.DistToCallWall) < PROXIMITY_ALERT_PTS ? _wallBrush : _callBrush),
								new Point(esLx, esLabelY)); esLabelY += 15;
						}
						if (_chain.HasPutWall)
						{
							dc.DrawText(FtC(string.Format("   ▼ PW {0}  {1:F0}pts",
								StrikeText(_chain.PutWallStrike), Math.Abs(_chain.DistToPutWall)), 14,
								Math.Abs(_chain.DistToPutWall) < PROXIMITY_ALERT_PTS ? _wallBrush : _putBrush),
								new Point(esLx, esLabelY)); esLabelY += 15;
						}
						if (_chain.HasGammaFlip)
						{
							double flipDist = Math.Abs(_chain.UnderlyingPrice - _chain.GammaFlipStrike);
							dc.DrawText(FtC(string.Format("   ◆ FLIP {0}  {1:F0}pts",
								StrikeText(_chain.GammaFlipStrike), flipDist), 14,
								flipDist < 15 ? _gammaFlipPen.Brush : _labelDim),
								new Point(esLx, esLabelY)); esLabelY += 15;
						}

						// Local vs Aggregate regime indicator
						double localGEX = 0;
						foreach (var s in _chain.AllStrikes)
						{
							if (Math.Abs(s.Strike - _chain.UnderlyingPrice) <= StrikeSpacing * 3)
								localGEX += s.GEX;
						}
						bool localPositive = localGEX >= 0;
						bool aggPositive = _chain.NetGEX >= 0;
						string localLabel = localPositive ? "+Γ" : "−Γ";
						string aggLabel = aggPositive ? "+Γ" : "−Γ";
						Brush localBr = localPositive ? _callBrush : _putBrush;

						if (localPositive != aggPositive)
						{
							// Disagreement — highlight the conflict
							dc.DrawText(FtC(string.Format("   Local: {0}  Agg: {1}", localLabel, aggLabel),
								14, _exhaustBrush), new Point(esLx, esLabelY));
						}
						else
						{
							// Agreement — show in regime color
							dc.DrawText(FtC(string.Format("   Local: {0}  Agg: {1}", localLabel, aggLabel),
								14, localBr), new Point(esLx, esLabelY));
						}
						esLabelY += 15;

						// ── Escape velocity — derived from structural relationships ──
						// Physics: escape_vel = sqrt(2 * well_strength * distance_to_edge)
						// Well strength = local GEX / max GEX (how deep the well)
						// Distance to edge = nearest negative-GEX strike or flip (how far to freedom)
						// No constants — entirely data-driven from the chain
						if (localPositive && _esTrace.Count >= 10)
						{
							var evRecent = _esTrace[_esTrace.Count - 1];
							var evOlder = _esTrace[Math.Max(0, _esTrace.Count - 40)];
							double evElapsed = (evRecent.Time - evOlder.Time).TotalMinutes;
							if (evElapsed > 0.1)
							{
								double currentVel = Math.Abs(evRecent.SpxEquiv - evOlder.SpxEquiv) / evElapsed;
								double localNorm = _chain.MaxAbsGEX > 0 ? localGEX / _chain.MaxAbsGEX : 0;

								// Find distance to edge of dampening pocket:
								// Use GEX profile (net call+put GEX per price level)
								// to find nearest price where NET structural force is negative
								double distToEdge = 999;
								double esSpxHere = _chain.UnderlyingPrice;
								if (_chain.GEXProfileStrikes != null)
								{
									for (int ei = 0; ei < _chain.GEXProfileStrikes.Length; ei++)
									{
										if (_chain.GEXProfileValues[ei] < 0)
										{
											double d = Math.Abs(_chain.GEXProfileStrikes[ei] - esSpxHere);
											if (d > 0.1 && d < distToEdge)
												distToEdge = d;
										}
									}
								}
								// Also check flip distance — regime boundary is a natural edge
								if (_chain.HasGammaFlip)
								{
									double flipD = Math.Abs(esSpxHere - _chain.GammaFlipStrike);
									if (flipD > 0.1 && flipD < distToEdge)
										distToEdge = flipD;
								}
								// Clamp distToEdge to reasonable range
								if (distToEdge > 100) distToEdge = 100;
								if (distToEdge < 1) distToEdge = 1;

								// Escape velocity: sqrt(2 × well_strength × distance_to_edge)
								double escapeVel = Math.Sqrt(2.0 * localNorm * distToEdge);

								string evStatus; Brush evBrush;
								if (escapeVel > 0 && currentVel >= escapeVel)
								{ evStatus = "ESCAPING"; evBrush = _putBrush; }
								else if (escapeVel > 0 && currentVel >= escapeVel * 0.5)
								{ evStatus = "BUILDING"; evBrush = _exhaustBrush; }
								else
								{ evStatus = "CONTAINED"; evBrush = _callBrush; }

								dc.DrawText(FtC(string.Format("   Esc: {0:F1}/min  Now: {1:F1}  {2}",
									escapeVel, currentVel, evStatus), 14, evBrush),
									new Point(esLx, esLabelY));
								esLabelY += 15;
							}
						}

						// Resistance — structural friction density (cached text from MFP block)
						if (_cachedResistText != null && _esTrace.Count >= 3)
						{
							dc.DrawText(FtC(_cachedResistText, 14, _cachedResistBrush), new Point(esLx, esLabelY));
							double afterResistX = esLx + _cachedResistWidth + 4;
							if (_cachedResistArrow != "—")
							{
								dc.DrawText(FtC("  " + _cachedResistArrow, 14, _cachedResistArrowBrush), new Point(afterResistX, esLabelY));
								afterResistX += 24;
							}
							if (_esTrace.Count > 0)
							{
								var lastTp = _esTrace[_esTrace.Count - 1];
								if (Math.Abs(lastTp.HedgeDeltaSigned) > 1000)
								{
									bool sold = lastTp.HedgeDeltaSigned > 0;
									string dirStr = sold ? "  SOLD ↓" : "  BOUGHT ↑";
									dc.DrawText(FtC(dirStr, 14, sold ? _putBrush : _callBrush), new Point(afterResistX, esLabelY));
								}
							}
							esLabelY += 15;
						}

						// ── Contrail Summary + Mean Free Path — trace analytics ──
						// Cached: only recompute when trace grows (not every frame)
						if (_esTrace.Count >= 20)
						{


							// Draw from cache
							dc.DrawText(FtC(string.Format("   MFP: {0:F1}pts ({1})", _cachedMFP, _cachedMFPLabel),
								14, _cachedMFPBrush ?? _labelDim), new Point(esLx, esLabelY));
							esLabelY += 15;
							dc.DrawText(FtC("   " + _cachedContrailSummary, 14, _cachedContrailBrush ?? _labelDim),
								new Point(esLx, esLabelY));
							esLabelY += 15;
						}

						// Hedge reversal status (visible for 60 seconds after detection)
						if (_hedgeReversalLabel != null
							&& PresentationAge(_renderTicks, _hedgeReversalTicks) < 60)
						{
							dc.DrawText(FtC("   ⚡ " + _hedgeReversalLabel, 14, _hedgeReversalBrush ?? _labelBright),
								new Point(esLx, esLabelY));
						}
					}
				}

				// --- GEX Profile bar (left side vertical bar chart) ---
				if (_chain.GEXProfileStrikes != null && _chain.GEXProfileStrikes.Length > 2
					&& _chain.GEXProfileMax > 0)
				{
					double profX = 12, profW = 80;  // left edge, max bar width
					int profCount = _chain.GEXProfileStrikes.Length;
					double profTop = cy - maxRR * 0.7, profBot = cy + maxRR * 0.7;
					double profH = profBot - profTop;
					double barHeight = Math.Max(1, profH / profCount - 1);
					double minStrike = _chain.GEXProfileStrikes[0];
					double maxStrike = _chain.GEXProfileStrikes[profCount - 1];
					double strikeRange = maxStrike - minStrike;

					// Background
					dc.DrawRoundedRectangle(_hoverBg, null,
						new Rect(profX - 4, profTop - 16, profW + 50, profH + 30), 4, 4);
					dc.DrawText(FtC("GEX PROFILE", 14, _labelDim), new Point(profX, profTop - 14));

					for (int i = 0; i < profCount; i++)
					{
						double strike = _chain.GEXProfileStrikes[i];
						double gex = _chain.GEXProfileValues[i];
						if (Math.Abs(gex) < 1) continue;

						double yFrac = strikeRange > 0 ? (maxStrike - strike) / strikeRange : 0.5;
						double barY = profTop + yFrac * profH;
						double barW = Math.Abs(gex) / _chain.GEXProfileMax * profW;

						Brush barBrush = gex >= 0 ? _gexBarPosBrush : _gexBarNegBrush;

						// Draw bar from center baseline
						double baseX = profX + profW * 0.5;
						if (gex >= 0)
							dc.DrawRectangle(barBrush, null, new Rect(baseX, barY, barW * 0.5, barHeight));
						else
							dc.DrawRectangle(barBrush, null, new Rect(baseX - barW * 0.5, barY, barW * 0.5, barHeight));

						// Strike label for significant bars
						if (Math.Abs(gex) / _chain.GEXProfileMax > 0.4)
						{
							dc.DrawText(FtC(StrikeText(strike), 14, _labelDim),
								new Point(profX + profW + 4, barY - 2));
						}
					}

					// Current price marker on profile
					if (strikeRange > 0)
					{
						double priceFrac = (maxStrike - _chain.UnderlyingPrice) / strikeRange;
						double priceY = profTop + priceFrac * profH;
						dc.DrawLine(_highlightPen,
							new Point(profX - 2, priceY), new Point(profX + profW + 2, priceY));
					}
				}

				// ── STRUCTURAL WEATHER REPORT OVERLAY — fades over 60 seconds ──
				if (!string.IsNullOrEmpty(_weatherLine1) && _weatherTicks != 0)
				{
					double weatherAge = PresentationAge(_renderTicks, _weatherTicks);
					if (weatherAge < 60.0)
					{
						double fadeAlpha = weatherAge < 50 ? 1.0 : (1.0 - (weatherAge - 50) / 10.0);
						int wIdx = Math.Min(15, (int)(fadeAlpha * 15));
						Brush wBr = _weatherTextBrushes[wIdx];
						Brush wBg = _weatherBgBrushes[wIdx];
						var wt1 = FtC(_weatherLine1, 16, wBr);
						var wt2 = FtC(_weatherLine2, 16, wBr);
						double wtW = Math.Min(w - 20, Math.Max(wt1.Width, wt2.Width) + 32);
						double wtH = 56;
						double wtX = (w - wtW) / 2;
						double wtY = h * 0.12;
						dc.DrawRoundedRectangle(wBg, null, new Rect(wtX, wtY, wtW, wtH), 6, 6);
						dc.DrawText(wt1, new Point(wtX + 16, wtY + 8));
						dc.DrawText(wt2, new Point(wtX + 16, wtY + 30));
					}
				}

				// --- Regime Dashboard strip (top, below toolbar) ---
				renderOverlays:
				{
					double dashY = 4, dashX = 10;
					string gammaRegime = _chain.HasGammaFlip
						? (_chain.PriceAboveFlip ? "+Γ" : "−Γ")
						: "Γ?";
					Brush regBr = _chain.HasGammaFlip
						? (_chain.PriceAboveFlip ? _callBrush : _putBrush)
						: _labelDim;
					string dealerDir = _chain.DealerNetDelta > 0 ? "SELL PRESSURE" :
						(_chain.DealerNetDelta < 0 ? "BUY PRESSURE" : "NEUTRAL");
					Brush dealerBr = _chain.DealerNetDelta > 0 ? _putBrush :
						(_chain.DealerNetDelta < 0 ? _callBrush : _labelDim);

					string decayLabel = _chain.DecayIntensity > 0.7 ? "HIGH DECAY" :
						(_chain.DecayIntensity > 0.3 ? "MODERATE" : "LOW");
					Brush decayBr = _chain.DecayIntensity > 0.7 ? _decayBrush :
						(_chain.DecayIntensity > 0.3 ? _exhaustBrush : _labelDim);

					string tiltDir = _chain.StructuralTilt > 0.15
						? string.Format("TILT ▲{0:P0}", Math.Abs(_chain.StructuralTilt))
						: (_chain.StructuralTilt < -0.15
							? string.Format("TILT ▼{0:P0}", Math.Abs(_chain.StructuralTilt))
							: "TILT ◆");
					Brush tiltDashBr = _chain.StructuralTilt > 0.15 ? _callBrush :
						(_chain.StructuralTilt < -0.15 ? _putBrush : _labelDim);

					// Build the strip
					string cwStr = _chain.HasCallWall
						? string.Format("CW {0} ↑{1:F0}", StrikeText(_chain.CallWallStrike), Math.Abs(_chain.DistToCallWall))
						: "CW —";
					string pwStr = _chain.HasPutWall
						? string.Format("PW {0} ↓{1:F0}", StrikeText(_chain.PutWallStrike), Math.Abs(_chain.DistToPutWall))
						: "PW —";
					string emStr = _chain.HasExpectedMove
						? string.Format("EM ±{0:0.########}", _chain.ExpectedMove)
						: "EM —";

					string sessionPat = !string.IsNullOrEmpty(_cachedPattern) ? _cachedPattern : "";
					Brush sessionPatBr = _cachedPatternBrush != null ? _cachedPatternBrush : _labelDim;

					_dashParts[0] = _readinessLabel;
					_dashParts[1] = gammaRegime;
					_dashParts[2] = tiltDir;
					_dashParts[3] = cwStr;
					_dashParts[4] = pwStr;
					_dashParts[5] = emStr;
					_dashParts[6] = dealerDir;
					_dashParts[7] = string.Format("{0}h{1}m", (int)(_chain.RthMinutesRemaining / 60), (int)(_chain.RthMinutesRemaining % 60));
					_dashParts[8] = decayLabel;
					_dashParts[9] = sessionPat;
					Brush cwBr = _chain.HasCallWall ? _callBrush : _labelDim;
					Brush pwBr = _chain.HasPutWall ? _putBrush : _labelDim;
					Brush emBr = _chain.HasExpectedMove ? _emBrush : _labelDim;
					_dashBrushes[0] = _readinessBrush != null ? _readinessBrush : _labelDim;
					_dashBrushes[1] = regBr; _dashBrushes[2] = tiltDashBr;
					_dashBrushes[3] = cwBr; _dashBrushes[4] = pwBr; _dashBrushes[5] = emBr;
					_dashBrushes[6] = dealerBr; _dashBrushes[7] = _labelBright;
					_dashBrushes[8] = decayBr; _dashBrushes[9] = sessionPatBr;

					double px = dashX;
					for (int p = 0; p < _dashParts.Length; p++)
					{
						if (string.IsNullOrEmpty(_dashParts[p])) continue;
						var ft = FtC(_dashParts[p], 14, _dashBrushes[p]);
						dc.DrawText(ft, new Point(px, dashY));
						px += ft.Width + 16;
						if (p < _dashParts.Length - 1)
						{
							dc.DrawText(FtC("|", 14, _labelDim), new Point(px - 10, dashY));
						}
					}
				}

				if (_showPanel) RenderStructuralPanel(dc, w, h);

				// --- Hover ---
				// In split mode, adjust hover geometry to the correct half-sonar
				if (Mode == ViewMode.Split && _mouseInCanvas)
				{
					double halfH = h / 2;
					double splitMargin = 40;
					double splitMaxRR2 = Math.Min(w / 2 - 160, halfH / 2) - splitMargin;
					double splitScale2 = (splitMaxRR2 / maxR) * _zoomFactor;
					cx = cx - 60;  // hcx shift matches RenderSplitView
					cy = _mousePos.Y < halfH ? halfH / 2 : halfH + halfH / 2;
					maxRR = splitMaxRR2;
					scale = splitScale2;
				}

				if (_mouseInCanvas && _chain.AllStrikes.Count > 0
					&& !(_showPanel && _panelRect.Contains(_mousePos))
					&& !(_showLegend && _legendRect.Contains(_mousePos)))
				{
					// Mouse distance from center — used for ring proximity detection
					double mDx = _mousePos.X - cx, mDy = _mousePos.Y - cy;
					double mouseR = Math.Sqrt(mDx * mDx + mDy * mDy);
					double ringTol = 15;  // pixel tolerance for ring hover
					bool ringHovered = false;

					// ── Trace dot hover (check first — small targets need priority) ──
					bool traceHovered = false;
					if (_esBasisValid && _showEsTrace && _esTrace.Count > 0)
					{
						DateTime trNow = _renderNow;
						double bestTraceDist = 20;  // 20px hit radius
						int bestTraceIdx = -1;
						double bestTsx = 0, bestTsy = 0;
						for (int ti = _esTrace.Count - 1; ti >= 0; ti--)
						{
							var tp = _esTrace[ti];
							if (Mode == ViewMode.Split && (tp.SpxEquiv > _chain.UnderlyingPrice) != (_mousePos.Y < h / 2)) continue;
							double age = (trNow - tp.Time).TotalSeconds;
							if (!_fullSessionTrace && age > ES_TRACE_DECAY_SEC) continue;
							double tDisp = Math.Abs(tp.SpxEquiv - _chain.OrbitCenter) / _chain.OrbitCenter * 100;
							double tR = tDisp * scale;
							if (tR > maxRR + (Mode == ViewMode.Split ? 10 : 15)) continue;
							double tAngle = FA(tp.SessionFraction);  // cached — no timezone conversion
							double tsx, tsy; P2S(tR, tAngle, cx, cy, out tsx, out tsy);
							double dx = _mousePos.X - tsx, dy = _mousePos.Y - tsy;
							double dSq = dx * dx + dy * dy;
							if (dSq < bestTraceDist * bestTraceDist) { bestTraceDist = Math.Sqrt(dSq); bestTraceIdx = ti; bestTsx = tsx; bestTsy = tsy; }
						}
						if (bestTraceIdx >= 0)
						{
							traceHovered = true;
							var tp = _esTrace[bestTraceIdx];
							double distFromATM = Math.Abs(tp.SpxEquiv - _chain.OrbitCenter);

							// Terrain color for header
							Brush terrBr;
							if (tp.TerrainLabel == "FLIP ZONE") terrBr = _traceBands[3, TRACE_ALPHA_BANDS - 1];
							else if (tp.NearWall) terrBr = _traceBands[2, TRACE_ALPHA_BANDS - 1];
							else if (tp.InPositiveGamma) terrBr = _traceBands[0, TRACE_ALPHA_BANDS - 1];
							else terrBr = _traceBands[1, TRACE_ALPHA_BANDS - 1];

							QueueHoverTooltip(430, 430, "trace:" + tp.Time.Ticks, tipDc =>
							{
								double ttX = 0, ttY = 0;
								double fty = ttY + 8;
								
								tipDc.DrawText(FtC("ES TRACE POINT", 14, _esMarkerBrush), new Point(ttX + 10, fty)); fty += 20;
								tipDc.DrawText(FtC(string.Format("Time: {0:HH:mm:ss}", TimeZoneInfo.ConvertTime(tp.Time, OptionsChainState.EasternTZ)), 14, _labelBright), new Point(ttX + 10, fty)); fty += 20;
								tipDc.DrawText(FtC(string.Format("{0} Price: {1:F2}",
									UseEsDisplay ? "ES" : "SPX",
									UseEsDisplay ? tp.Price : tp.SpxEquiv), 14, _labelBright), new Point(ttX + 10, fty)); fty += 20;
								tipDc.DrawText(FtC(string.Format("Distance: {0:F1} pts from session anchor",
									distFromATM), 15, _labelDim), new Point(ttX + 10, fty)); fty += 20;
								
								// Color explanation — WHY this dot is this color
								tipDc.DrawText(FtC("─── DOT COLOR ───", 14, _labelDim), new Point(ttX + 10, fty)); fty += 16;
								string colorLine1, colorLine2;
								if (tp.TerrainLabel == "FLIP ZONE")
								{ colorLine1 = "GOLD — At regime boundary. The flip level"; colorLine2 = "where physics switch from friction to vacuum."; }
								else if (tp.NearWall)
								{ colorLine1 = "RED — At wall proximity. Maximum structural"; colorLine2 = "friction. Wall's friction zone was active."; }
								else if (tp.InPositiveGamma)
								{ colorLine1 = "GREEN — In +Γ dampening zone. Dealers"; colorLine2 = "opposing moves. Pullbacks caught here."; }
								else
								{ colorLine1 = "PURPLE — In −Γ amplification zone. Dealers"; colorLine2 = "extending moves. Pullbacks fail here."; }
								tipDc.DrawText(FtC(colorLine1, 14, terrBr), new Point(ttX + 10, fty)); fty += 14;
								tipDc.DrawText(FtC(colorLine2, 14, terrBr), new Point(ttX + 10, fty)); fty += 16;
								
								// Layered context — secondary structural features active at this point
								if (tp.TerrainLabel == "FLIP ZONE" && tp.NearWall)
								{
									tipDc.DrawText(FtC("+ WALL nearby — flip rejection has structural backing.", 14, _wallBrush),
										new Point(ttX + 10, fty)); fty += 16;
								}
								else if (tp.NearWall && tp.InPositiveGamma && tp.TerrainLabel != "FLIP ZONE")
								{
									tipDc.DrawText(FtC("+ Dampening active — wall friction reinforced by +Γ.", 14, _callBrush),
										new Point(ttX + 10, fty)); fty += 16;
								}
								
								// Size explanation — WHY this dot is this size
								tipDc.DrawText(FtC("─── DOT SIZE ───", 14, _labelDim), new Point(ttX + 10, fty)); fty += 16;
								double ttHedgeNorm = _visibleHedgeMax > 0 ? Math.Pow(tp.HedgeDeltaChange / _visibleHedgeMax, 0.4) : 0;
								string deltaStr = tp.HedgeDeltaChange >= 1e6 ? string.Format("{0:F1}M", tp.HedgeDeltaChange / 1e6)
									: tp.HedgeDeltaChange >= 1e3 ? string.Format("{0:F0}K", tp.HedgeDeltaChange / 1e3)
									: string.Format("{0:F0}", tp.HedgeDeltaChange);
								Brush szBr = ttHedgeNorm > 0.5 ? _wallBrush : _labelDim;
								string sizeLine1, sizeLine2;
								if (ttHedgeNorm > 0.7)
								{ sizeLine1 = string.Format("LARGE — ΔDealer {0} ({1:P0} of visible peak).", deltaStr, ttHedgeNorm); sizeLine2 = "Structural friction actively engaging."; }
								else if (ttHedgeNorm > 0.3)
								{ sizeLine1 = string.Format("MEDIUM — ΔDealer {0} ({1:P0} of visible peak).", deltaStr, ttHedgeNorm); sizeLine2 = "Structural friction moderate at this tick."; }
								else
								{ sizeLine1 = string.Format("SMALL — ΔDealer {0} ({1:P0} of visible peak).", deltaStr, ttHedgeNorm); sizeLine2 = "Low structural interaction at this tick."; }
								tipDc.DrawText(FtC(sizeLine1, 14, szBr), new Point(ttX + 10, fty)); fty += 14;
								tipDc.DrawText(FtC(sizeLine2, 14, szBr), new Point(ttX + 10, fty)); fty += 18;
								
								// Hedge direction — which way did dealer hedging pressure ES?
								tipDc.DrawText(FtC("─── HEDGE DIRECTION ───", 14, _labelDim), new Point(ttX + 10, fty)); fty += 16;
								if (Math.Abs(tp.HedgeDeltaSigned) < 1)
								{
									tipDc.DrawText(FtC("No hedge adjustment at this tick.", 14, _labelDim), new Point(ttX + 10, fty)); fty += 18;
								}
								else
								{
									bool dealersSold = tp.HedgeDeltaSigned > 0;
									string dirLabel = dealersSold
										? string.Format("Hedge flow: SOLD {0} Δ (↓ pressure on ES).", deltaStr)
										: string.Format("Hedge flow: BOUGHT {0} Δ (↑ pressure on ES).", deltaStr);
									tipDc.DrawText(FtC(dirLabel, 14, dealersSold ? _putBrush : _callBrush), new Point(ttX + 10, fty)); fty += 18;
								}
								
								// Hedge efficiency — structural resistance (hedge magnitude per point of price movement)
								tipDc.DrawText(FtC("─── HEDGE EFFICIENCY ───", 14, _labelDim), new Point(ttX + 10, fty)); fty += 16;
								double absPriceChg = Math.Abs(tp.PriceChangePts);
								if (absPriceChg < 0.01 || tp.HedgeDeltaChange < 1)
								{
									tipDc.DrawText(FtC("Insufficient movement for measurement.", 14, _labelDim), new Point(ttX + 10, fty)); fty += 18;
								}
								else
								{
									double efficiency = tp.HedgeDeltaChange / absPriceChg;
									string effStr = efficiency >= 1e6 ? string.Format("{0:F1}M", efficiency / 1e6)
										: efficiency >= 1e3 ? string.Format("{0:F0}K", efficiency / 1e3)
										: string.Format("{0:F0}", efficiency);
									tipDc.DrawText(FtC(string.Format("ΔPrice: {0:+0.00;-0.00}pts | Resistance: {1} Δ/pt", tp.PriceChangePts, effStr),
										14, _labelBright), new Point(ttX + 10, fty)); fty += 18;
								
									// Model accuracy: realized hedge vs implied from nearest strike GEX
									double nearGEX = 0; double nearSDist = double.MaxValue;
									for (int gi = 0; gi < _chain.AllStrikes.Count; gi++)
									{
										double gd = Math.Abs(_chain.AllStrikes[gi].Strike - tp.SpxEquiv);
										if (gd < nearSDist) { nearSDist = gd; nearGEX = Math.Abs(_chain.AllStrikes[gi].GEX); }
									}
									double impliedH = nearGEX * absPriceChg;
									if (impliedH > 100 && tp.HedgeDeltaChange > 100)
									{
										double mGap = tp.HedgeDeltaChange / impliedH;
										string gapStr = mGap >= 1.0
											? string.Format("Model vs current GEX: {0:F1}× (realized > implied)", mGap)
											: string.Format("Model vs current GEX: {0:F1}× (realized < implied)", mGap);
										Brush gapBr = (mGap >= 0.8 && mGap <= 1.3) ? _labelBright
											: mGap > 1.3 ? _resistCyanBrush : _resistMagentaBrush;
										tipDc.DrawText(FtC(gapStr, 14, gapBr), new Point(ttX + 10, fty)); fty += 18;
									}
								}
								
								// Hedge force decomposition — gamma vs non-gamma
								tipDc.DrawText(FtC("─── HEDGE FORCES ───", 14, _labelDim), new Point(ttX + 10, fty)); fty += 16;
								if (tp.HedgeDeltaChange < 100)
								{
									tipDc.DrawText(FtC("Insufficient magnitude for decomposition.", 14, _labelDim), new Point(ttX + 10, fty)); fty += 18;
								}
								else
								{
									double nonGamma = tp.HedgeDeltaSigned - tp.GammaContrib;
									string gStr = FormatSignedKM(tp.GammaContrib);
									string ngStr = FormatSignedKM(nonGamma);
									double absG = Math.Abs(tp.GammaContrib), absNG = Math.Abs(nonGamma);
									double larger = Math.Max(absG, absNG), smaller = Math.Min(absG, absNG);
									string forceLine; Brush forceBrush;
									if (larger > 0 && smaller / larger >= 0.4)
									{ forceLine = "Combined — price AND IV driving together"; forceBrush = _exhaustBrush; }
									else if (absG >= absNG)
									{ forceLine = "Price-driven event"; forceBrush = _esMarkerBrush; }
									else
									{ forceLine = "IV-driven event — structural map may have shifted"; forceBrush = _putBrush; }
									tipDc.DrawText(FtC(string.Format("Γ: {0}   Non-Γ: {1}", gStr, ngStr),
										14, _labelBright), new Point(ttX + 10, fty)); fty += 14;
									tipDc.DrawText(FtC(forceLine, 14, forceBrush), new Point(ttX + 10, fty)); fty += 18;
								}
								
								// Trading context
								string tradeCtx = tp.NearWall
									? (tp.InPositiveGamma ? "Wall bounce likely — fade the approach" : "Wall acceleration — trade toward wall")
									: (tp.InPositiveGamma ? "Dampened space — mean reversion works" : "Vacuum — trend continuation works");
								tipDc.DrawText(FtC(tradeCtx, 14, _labelBright), new Point(ttX + 10, fty));
							});

							// Highlight the hovered dot
							dc.DrawEllipse(null, _highlightPen, new Point(bestTsx, bestTsy), 8, 8);
						}
					}

					// ── Check structural rings for hover (only if no trace dot hovered) ──
					if (!traceHovered)
					{
					// Build ring radii (same formulas as the ring rendering)
					double cwR = 0, pwR = 0, gfR = 0, mpR = 0, emR = 0;
					bool hoverSplitMode = Mode == ViewMode.Split;
					bool hoverAboveHalf = hoverSplitMode && _mousePos.Y < h / 2;

					if (_chain.HasCallWall
						&& (!hoverSplitMode || (hoverAboveHalf && _chain.CallWallStrike > _chain.UnderlyingPrice)))
					{
						double cwDisp = RadiusMapping == RadiusMode.Delta ? 0.2
							: Math.Abs(_chain.CallWallStrike - _chain.OrbitCenter) / _chain.OrbitCenter * 100;
						cwR = cwDisp * scale;
					}
					if (_chain.HasPutWall
						&& (!hoverSplitMode || (!hoverAboveHalf && _chain.PutWallStrike < _chain.UnderlyingPrice)))
					{
						double pwDisp = RadiusMapping == RadiusMode.Delta ? 0.2
							: Math.Abs(_chain.PutWallStrike - _chain.OrbitCenter) / _chain.OrbitCenter * 100;
						pwR = pwDisp * scale;
					}
					if (_chain.HasGammaFlip && _chain.GammaFlipStrike > 0
						&& (!hoverSplitMode || (_chain.GammaFlipStrike > _chain.UnderlyingPrice) == hoverAboveHalf))
					{
						double gfDisp = RadiusMapping == RadiusMode.Delta ? 0.1
							: Math.Abs(_chain.GammaFlipStrike - _chain.OrbitCenter) / _chain.OrbitCenter * 100;
						gfR = gfDisp * scale;
					}
					if (_chain.HasMaxPain && _chain.MaxPainStrike > 0
						&& (!hoverSplitMode || (_chain.MaxPainStrike > _chain.UnderlyingPrice) == hoverAboveHalf))
					{
						double mpDisp = RadiusMapping == RadiusMode.Delta ? 0.15
							: Math.Abs(_chain.MaxPainStrike - _chain.OrbitCenter) / _chain.OrbitCenter * 100;
						mpR = mpDisp * scale;
					}
					if (_chain.ExpectedMove > 0)
					{
						double emDisp = RadiusMapping == RadiusMode.Delta ? 0.45
							: _chain.ExpectedMove / _chain.OrbitCenter * 100;
						emR = emDisp * scale;
					}

					// Find closest ring
					string ringName = null;
					string[] ringLines = null;
					Brush ringBrush = _labelBright;
					double matchedRingR = 0;

					if (cwR > 2 && cwR < maxRR + (hoverSplitMode ? 10 : 15) && Math.Abs(mouseR - cwR) < ringTol)
					{
						ringName = "CALL WALL";
						matchedRingR = cwR;
						ringBrush = _callBrush;
						ringLines = new string[]
						{
							"▲ CALL WALL — " + StrikeText(_chain.CallWallStrike),
							string.Format("GEX: {0:+#,##0;-#,##0} ({1:P0} of max)", _chain.CallWallGEX,
								_chain.MaxAbsGEX > 0 ? Math.Abs(_chain.CallWallGEX) / _chain.MaxAbsGEX : 0),
							WallActivityText(_chain.CallWallStrike, true),
							string.Format("Distance: {0:F1} pts from price", Math.Abs(_chain.DistToCallWall)),
							"",
							"WHAT IT MEANS: (inferred from dealer positioning)",
							"Dealers are likely LONG gamma here. As price",
							"approaches, they SELL to stay delta-neutral.",
							"This creates resistance — a structural ceiling.",
							"",
							"IF PRICE REACHES THIS LEVEL:",
							"Expect absorption. Pullback probability increases.",
							"Watch ES orderflow for ABSORB confirmation.",
							"",
							"IF PRICE BREAKS THROUGH:",
							"Wall is breached. Dealers must chase-buy.",
							"Next resistance = next highest GEX strike above.",
							_chain.GEXNegAbove < -1 ? "Negative GEX above = amplification risk on breakout." : "Positive GEX above = friction continues."
						};
					}
					else if (pwR > 2 && pwR < maxRR + (hoverSplitMode ? 10 : 15) && Math.Abs(mouseR - pwR) < ringTol)
					{
						ringName = "PUT WALL";
						matchedRingR = pwR;
						ringBrush = _putBrush;
						ringLines = new string[]
						{
							"▼ PUT WALL — " + StrikeText(_chain.PutWallStrike),
							string.Format("GEX: {0:+#,##0;-#,##0} ({1:P0} of max)", _chain.PutWallGEX,
								_chain.MaxAbsGEX > 0 ? Math.Abs(_chain.PutWallGEX) / _chain.MaxAbsGEX : 0),
							WallActivityText(_chain.PutWallStrike, false),
							string.Format("Distance: {0:F1} pts from price", Math.Abs(_chain.DistToPutWall)),
							"",
							"WHAT IT MEANS: (inferred from dealer positioning)",
							"Dealers are likely SHORT gamma here. As price",
							"drops toward this level, they SELL — amplifying it.",
							"This is NOT support. It is an acceleration zone.",
							"",
							"IF PRICE REACHES THIS LEVEL:",
							"Expect amplification then potential exhaustion.",
							"Reversal likely IF IV spikes to 2σ (EXHAUST state).",
							"",
							"IF PRICE BREAKS THROUGH:",
							"Acceleration continues to next negative GEX cluster.",
							Math.Abs(_chain.GEXNegBelow) > _chain.GEXBelowPrice ? "Air pocket below — minimal support until next wall." : "Some positive GEX below provides cushioning."
						};
					}
					else if (_chain.HasGammaFlip && gfR > 2 && gfR < maxRR + 10 && Math.Abs(mouseR - gfR) < ringTol)
					{
						ringName = "GAMMA FLIP";
						matchedRingR = gfR;
						ringBrush = _gammaFlipPen.Brush;
						ringLines = new string[]
						{
							"◆ GAMMA FLIP — " + StrikeText(_chain.GammaFlipStrike),
							string.Format("Price is {0} this level", _chain.PriceAboveFlip ? "ABOVE" : "BELOW"),
							"",
							"WHAT IT MEANS:",
							"This is the regime boundary. The market behaves",
							"fundamentally differently on each side.",
							"",
							"ABOVE FLIP (current: " + (_chain.PriceAboveFlip ? "YES" : "NO") + "):",
							"Positive gamma regime. Dealer hedging dampens moves.",
							"Pullbacks are shallow. Mean-reversion dominates.",
							"Walls above act as ceilings. Fade toward them.",
							"",
							"BELOW FLIP (current: " + (!_chain.PriceAboveFlip ? "YES" : "NO") + "):",
							"Negative gamma regime. Dealer hedging amplifies moves.",
							"Trends extend. Pullbacks are deeper and faster.",
							"Put walls below accelerate rather than support.",
							"",
							"CROSSING THIS LEVEL = REGIME CHANGE.",
							"Recalibrate your pullback depth expectations."
						};
					}
					else if (mpR > 2 && mpR < maxRR + 10 && Math.Abs(mouseR - mpR) < ringTol)
					{
						ringName = "MAX PAIN";
						matchedRingR = mpR;
						ringBrush = _maxPainPen.Brush;
						double minsLeft = _chain.RthMinutesRemaining;
						string urgency = minsLeft < 60 ? "HIGH — last hour, pinning intensifies"
							: (minsLeft < 120 ? "MODERATE — approaching decay zone" : "LOW — early session");
						ringLines = new string[]
						{
							"◎ MAX PAIN — " + StrikeText(_chain.MaxPainStrike),
							string.Format("Distance: {0:F1} pts from price",
								Math.Abs(_chain.MaxPainStrike - _chain.UnderlyingPrice)),
							string.Format("Gravitational urgency: {0}", urgency),
							"",
							"WHAT IT MEANS:",
							"The strike where total option-holder losses are",
							"maximized. Price gravitates here as options expire.",
							"",
							"FOR 0DTE:",
							"Gravity strengthens exponentially in the last hour.",
							"Theta decay collapses premium, pulling price inward.",
							minsLeft < 60
								? "YOU ARE IN THE DECAY ZONE. Fade moves away from this level."
								: "Pinning effect is present but not yet dominant.",
							"",
							"TRADING IMPLICATION:",
							"Expect price oscillation around this strike late session.",
							"Fade extremes. Target this level for mean-reversion."
						};
					}
					else if (emR > (hoverSplitMode ? 3 : 5) && emR < maxRR + (hoverSplitMode ? 15 : 20) && Math.Abs(mouseR - emR) < ringTol)
					{
						ringName = "EXPECTED MOVE";
						matchedRingR = emR;
						ringBrush = _emBrush;
						ringLines = new string[]
						{
							string.Format("⊘ EXPECTED MOVE — ±{0:0.0#######} pts", _chain.ExpectedMove),
							string.Format("Upper: {0}   Lower: {1}",
								DP(_chain.ExpectedMoveUpper).ToString("0.########"), DP(_chain.ExpectedMoveLower).ToString("0.########")),
							string.Format("ATM Straddle: {0:0.00######}", _chain.ExpectedMove),
							"",
							"WHAT IT MEANS:",
							"The options market is pricing that today's range",
							"stays within this boundary. This is the 1σ move",
							"implied by current ATM option premiums.",
							"",
							"INSIDE THE RING:",
							"Price is within the expected range. Normal activity.",
							"Options sellers are comfortable. IV is fairly priced.",
							"",
							"APPROACHING THE RING:",
							"Options are getting fully valued. The straddle buyer",
							"has gotten their money's worth. Reversal probability",
							"increases — the market rarely exceeds its own pricing.",
							"",
							"OUTSIDE THE RING:",
							"The move exceeded expectations. IV likely spiking.",
							"Watch for EXHAUST state. This is a statistical extreme."
						};
					}

					// Render structural ring tooltip
					if (ringLines != null)
					{
						ringHovered = true;

						// Highlight ring — bright overlay on the hovered ring
						if (matchedRingR > 2 && matchedRingR < maxRR + 20)
							dc.DrawEllipse(null, _ringHighlightPen, new Point(cx, cy), matchedRingR, matchedRingR);
						int lineCount = ringLines.Length;
						QueueHoverTooltip(430, lineCount * 15 + 16, "ring:" + ringName, tipDc =>
						{
							double ttX = 0, ttY = 0;
							double ty = ttY + 8;
							for (int li = 0; li < lineCount; li++)
							{
								if (string.IsNullOrEmpty(ringLines[li])) { ty += 6; continue; }
								bool isHeader = ringLines[li].StartsWith("▲") || ringLines[li].StartsWith("▼")
									|| ringLines[li].StartsWith("◆") || ringLines[li].StartsWith("◎")
									|| ringLines[li].StartsWith("⊘");
								bool isSectionTitle = ringLines[li] == ringLines[li].ToUpper()
									&& ringLines[li].EndsWith(":");
								Brush lb = isHeader ? ringBrush : (isSectionTitle ? _labelBright : _labelDim);
								double fs = isHeader ? 15 : (isSectionTitle ? 13 : 12);
								tipDc.DrawText(FtC(ringLines[li], fs, lb), new Point(ttX + 10, ty));
								ty += isHeader ? 18 : 15;
							}
						});
					}

					// ── Fall through to strike node hover if no ring was hovered ──
					if (!ringHovered)
					{
						double minDist = double.MaxValue; StrikeData nearest = null;
						bool splitFilter = Mode == ViewMode.Split;
						bool splitAbove = splitFilter && _mousePos.Y < h / 2;
						for (int i = 0; i < _chain.AllStrikes.Count; i++)
						{
							var s = _chain.AllStrikes[i];
							// View-mode filter: only target what's actually rendered
							if (Mode == ViewMode.CallsOnly && !s.IsCall) continue;
							if (Mode == ViewMode.PutsOnly && s.IsCall) continue;
							// In split mode, only consider strikes from the correct half
							if (splitFilter && (s.Strike > _chain.UnderlyingPrice) != splitAbove) continue;
							double rPx = s.Radius * scale;
							if (rPx > maxRR + (splitFilter ? 15 : 20)) continue;
							double sx, sy; P2S(rPx, s.PolarAngle, cx, cy, out sx, out sy);
							double dist = Math.Sqrt((_mousePos.X - sx) * (_mousePos.X - sx) + (_mousePos.Y - sy) * (_mousePos.Y - sy));
							if (dist < minDist) { minDist = dist; nearest = s; }
						}

						if (nearest != null && minDist < 40)
						{
							QueueHoverTooltip(440, 410, "node:" + nearest.Strike.ToString("R", CultureInfo.InvariantCulture) + (nearest.IsCall ? "C" : "P"), tipDc =>
							{
								double hpx = 0, hpy = 0;
								double tx = hpx + 10, ty = hpy + 8;
								
								Brush cpBr = nearest.IsCall ? _callBrush : _putBrush;
								tipDc.DrawText(FtC(string.Format("{0} {1}", nearest.IsCall ? "CALL" : "PUT", StrikeText(nearest.Strike)), 15, cpBr), new Point(tx, ty)); ty += 20;
								tipDc.DrawText(FtC("State: " + nearest.State.ToString().ToUpper(), 15, GetStateBrush(nearest.State)), new Point(tx, ty)); ty += 20;
								tipDc.DrawText(FtC(string.Format("Δ:{0:F4}  Γ:{1:F6}  Θ:{2:F4}  V:{3:F4}", nearest.Delta, nearest.Gamma, nearest.Theta, nearest.Vega), 14, _labelBright), new Point(tx, ty)); ty += 18;
								tipDc.DrawText(FtC(StrikeIVText(nearest), 14, _labelBright), new Point(tx, ty)); ty += 18;
								tipDc.DrawText(FtC(string.Format("GEX:{0:+#,##0;-#,##0} ({1:P1})", nearest.GEX, _chain.MaxAbsGEX > 0 ? Math.Abs(nearest.GEX) / _chain.MaxAbsGEX : 0), 14, nearest.GEX >= 0 ? _gexPosBrush : _gexNegBrush), new Point(tx, ty)); ty += 18;
								tipDc.DrawText(FtC(StrikeActivityText(nearest), 14, _labelDim), new Point(tx, ty)); ty += 18;
								tipDc.DrawText(FtC(string.Format("Mark:{0:F2}  Bid:{1:F2}  Ask:{2:F2}", nearest.Mark, nearest.Bid, nearest.Ask), 14, _labelDim), new Point(tx, ty)); ty += 18;
								tipDc.DrawText(FtC(string.Format("Moneyness:{0:P2}  {1:+0;-0} from ATM", nearest.Moneyness, (nearest.Strike - _chain.ATMStrike) / StrikeSpacing), 14, _labelDim), new Point(tx, ty)); ty += 18;
								string flipDist = _chain.HasGammaFlip
									? string.Format("→Flip:{0:+0;-0}", (nearest.Strike - _chain.GammaFlipStrike) / StrikeSpacing)
									: "→Flip:—";
								tipDc.DrawText(FtC(flipDist + (_chain.HasMaxPain ? string.Format("  →MP:{0:+0;-0}", (nearest.Strike - _chain.MaxPainStrike) / StrikeSpacing) : "  →MP:—"), 14, _labelDim), new Point(tx, ty)); ty += 22;
								
								// ─── STRUCTURAL PHYSICS ───
								tipDc.DrawText(FtC("─── STRUCTURAL PHYSICS ───", 14, _labelDim), new Point(tx, ty)); ty += 16;
								
								// Force: repel or pull based on GEX sign
								bool isPositiveGEX = nearest.GEX >= 0;
								string forceLine1 = isPositiveGEX
									? "REPELS — Positive GEX. Dealers sell rallies,"
									: "PULLS — Negative GEX. Dealers sell dips,";
								string forceLine2 = isPositiveGEX
									? "buy dips near this strike. Dampening nearby."
									: "buy rallies near this strike. Amplifying nearby.";
								tipDc.DrawText(FtC(forceLine1, 14, isPositiveGEX ? _callBrush : _putBrush), new Point(tx, ty)); ty += 14;
								tipDc.DrawText(FtC(forceLine2, 14, isPositiveGEX ? _callBrush : _putBrush), new Point(tx, ty)); ty += 16;
								
								// Strength context based on state
								string strengthLine;
								Brush strengthBr;
								switch (nearest.State)
								{
									case OptionsState.Wall:
										strengthLine = "WALL — Maximum structural force. Dominant level.";
										strengthBr = GetStateBrush(nearest.State); break;
									case OptionsState.Decay:
										strengthLine = "DECAYING — Force weakening through session.";
										strengthBr = GetStateBrush(nearest.State); break;
									case OptionsState.Sweep:
										strengthLine = "SWEEP — Active repositioning. Force may shift.";
										strengthBr = GetStateBrush(nearest.State); break;
									case OptionsState.Accumulation:
										strengthLine = "ACCUMULATING — Force building. Watch for upgrade.";
										strengthBr = GetStateBrush(nearest.State); break;
									case OptionsState.Distribution:
										strengthLine = "DISTRIBUTING — Force unwinding. Weakening.";
										strengthBr = GetStateBrush(nearest.State); break;
									case OptionsState.Pinning:
										strengthLine = "PINNING — Gravitational pull increasing with decay.";
										strengthBr = GetStateBrush(nearest.State); break;
									case OptionsState.Exhaust:
										strengthLine = "EXHAUSTED — IV extreme. Force may snap or collapse.";
										strengthBr = GetStateBrush(nearest.State); break;
									default:
										strengthLine = "BALANCED — Mild structural influence.";
										strengthBr = _labelDim; break;
								}
								tipDc.DrawText(FtC(strengthLine, 14, strengthBr), new Point(tx, ty)); ty += 16;
								
								// What to expect if ES approaches this strike
								double distToStrike = Math.Abs(_chain.UnderlyingPrice - nearest.Strike);
								string approachLine;
								if (distToStrike < StrikeSpacing * 2)
									approachLine = isPositiveGEX
										? "ES is NEAR — friction active NOW."
										: "ES is NEAR — acceleration active NOW.";
								else if (distToStrike < StrikeSpacing * 5)
									approachLine = isPositiveGEX
										? "ES approaching — friction will engage."
										: "ES approaching — acceleration will engage.";
								else
									approachLine = isPositiveGEX
										? "ES is far — dormant until approach."
										: "ES is far — dormant until approach.";
								tipDc.DrawText(FtC(approachLine, 14, _labelBright), new Point(tx, ty));
							});
							double hR = nearest.Radius * scale;
							double hsx, hsy; P2S(hR, nearest.PolarAngle, cx, cy, out hsx, out hsy);
							dc.DrawEllipse(null, _highlightPen, new Point(hsx, hsy), 10, 10);
						}
						else
						{
							// ── Fallback: general area context tooltip ──
							// Shows regime, position, and nearest structural levels
							double mouseMoneyness = mouseR / scale;
							string regime = _chain.HasGammaFlip
								? (_chain.PriceAboveFlip ? "+Γ POSITIVE — Dampening" : "−Γ NEGATIVE — Amplifying")
								: "No gamma flip detected";
							Brush regBr = _chain.HasGammaFlip
								? (_chain.PriceAboveFlip ? _callBrush : _putBrush) : _labelDim;

							QueueHoverTooltip(430, 180, "orbit-context", tipDc =>
							{
								double ttX = 0, ttY = 0;
								double fty = ttY + 8;
								
								tipDc.DrawText(FtC("STRUCTURAL CONTEXT", 14, _labelBright), new Point(ttX + 10, fty)); fty += 20;
								tipDc.DrawText(FtC(string.Format("Regime: {0}", regime), 14, regBr), new Point(ttX + 10, fty)); fty += 18;
								if (_chain.HasCallWall)
								{
									tipDc.DrawText(FtC(string.Format("▲ Call Wall: {0}  ({1:F1} pts away)",
										StrikeText(_chain.CallWallStrike), Math.Abs(_chain.DistToCallWall)), 14, _callBrush), new Point(ttX + 10, fty)); fty += 18;
								}
								if (_chain.HasPutWall)
								{
									tipDc.DrawText(FtC(string.Format("▼ Put Wall: {0}  ({1:F1} pts away)",
										StrikeText(_chain.PutWallStrike), Math.Abs(_chain.DistToPutWall)), 14, _putBrush), new Point(ttX + 10, fty)); fty += 18;
								}
								if (_chain.HasGammaFlip)
								{
									tipDc.DrawText(FtC(string.Format("◆ Flip: {0}  ({1})",
										StrikeText(_chain.GammaFlipStrike), _chain.PriceAboveFlip ? "ABOVE" : "BELOW"), 14, _gammaFlipPen.Brush), new Point(ttX + 10, fty)); fty += 18;
								}
								tipDc.DrawText(FtC(string.Format("Net GEX: {0:+#,##0;-#,##0}  P/C: {1}",
									_chain.NetGEX, PutCallRatioText), 14, _chain.NetGEX >= 0 ? _gexPosBrush : _gexNegBrush), new Point(ttX + 10, fty));
							});
						}
					}
					} // end if (!traceHovered)
				}

				// ═══════════════════════════════════════════════════════
				// Structural panel was drawn before hover overlays.


				// --- Legend ---
				RenderLegend(dc);

				// ── REGIME BAR — thin 5px strip at bottom of window ──
				if (_regimeBarBrush != null)
					dc.DrawRectangle(_regimeBarBrush, null, new Rect(0, h - 5, w, 5));
			}
			catch (Exception ex)
			{
				LogDiagnostic(
					"StructuralOrbitOptions: Render error: " + ex.Message,
					PrintTo.OutputTab1);
			}
		}

		#endregion

		private void UpdateLegendViewport(double w, double h)
		{
			if (!_showLegend || _stripMode) return;
			double height = Math.Min(486, Math.Max(0, h - 28));
			double width = Math.Min(322, Math.Max(0, w - 8));
			if (width <= 0 || height <= 0) return;
			_legendRect = new Rect(4, Math.Max(4, h - 510), width, height);
			_legendScrollMax = Math.Max(0, 486 - height);
			_legendScrollOffset = Math.Max(0, Math.Min(_legendScrollMax, _legendScrollOffset));
		}

		private void RenderLegend(DrawingContext dc)
		{
			if (!_showLegend || _legendRect.Width <= 0 || _legendRect.Height <= 0) return;
			dc.DrawRoundedRectangle(_legendBg, _legendBorderPen, _legendRect, 5, 5);
			dc.PushClip(new RectangleGeometry(_legendRect));
			try
			{
				Brush[] lbr = { _wallBrush, _sweepBrush, _exhaustBrush, _decayBrush,
					_pinningBrush, _accumBrush, _distBrush, _balancedBrush, _callBrush, _putBrush };
				double lgW = 322;
				double lx = 14, ly = _legendRect.Top + 10 - _legendScrollOffset;
				double col2 = lx + 152;                        // second column x

				// ── Title bar ──
				dc.DrawText(FtC("LEGEND", 15, _labelBright), new Point(lx, ly));
				var lHint = FtC("L to hide", 13, _labelDim);
				dc.DrawText(lHint, new Point(lx + lgW - 20 - lHint.Width, ly + 2));
				ly += 22;
				dc.DrawLine(_legendSepPen, new Point(lx - 4, ly), new Point(lx + lgW - 16, ly));
				ly += 10;

				// ── CLASSIFIER — two columns of five ──
				dc.DrawText(FtC("CLASSIFIER", 14, _labelDim), new Point(lx, ly)); ly += 20;
				for (int i = 0; i < 5 && i < _legendLabels.Length; i++)
				{
					double rowY = ly + i * 20;
					dc.DrawEllipse(lbr[i], null, new Point(lx + 7, rowY + 8), 5, 5);
					dc.DrawText(_legendLabels[i], new Point(lx + 18, rowY));
					int j = i + 5;
					if (j < _legendLabels.Length)
					{
						dc.DrawEllipse(lbr[j], null, new Point(col2 + 7, rowY + 8), 5, 5);
						dc.DrawText(_legendLabels[j], new Point(col2 + 18, rowY));
					}
				}
				ly += 5 * 20 + 8;
				dc.DrawLine(_legendSepPen, new Point(lx - 4, ly), new Point(lx + lgW - 16, ly));
				ly += 10;

				// ── ES TRACE DOTS — 2×2 grid ──
				dc.DrawText(FtC("ES TRACE DOTS", 14, _labelDim), new Point(lx, ly)); ly += 20;
				dc.DrawEllipse(_traceBands[0, TRACE_ALPHA_BANDS - 1], null, new Point(lx + 7, ly + 7), 4, 4);
				dc.DrawText(FtC("+Γ Zone", 14, _traceBands[0, TRACE_ALPHA_BANDS - 1]), new Point(lx + 18, ly));
				dc.DrawEllipse(_traceBands[2, TRACE_ALPHA_BANDS - 1], null, new Point(col2 + 7, ly + 7), 4, 4);
				dc.DrawText(FtC("Wall Zone", 14, _traceBands[2, TRACE_ALPHA_BANDS - 1]), new Point(col2 + 18, ly));
				ly += 19;
				dc.DrawEllipse(_traceBands[1, TRACE_ALPHA_BANDS - 1], null, new Point(lx + 7, ly + 7), 4, 4);
				dc.DrawText(FtC("−Γ Zone", 14, _traceBands[1, TRACE_ALPHA_BANDS - 1]), new Point(lx + 18, ly));
				dc.DrawEllipse(_traceBands[3, TRACE_ALPHA_BANDS - 1], null, new Point(col2 + 7, ly + 7), 4, 4);
				dc.DrawText(FtC("Flip Zone", 14, _traceBands[3, TRACE_ALPHA_BANDS - 1]), new Point(col2 + 18, ly));
				ly += 19 + 8;
				dc.DrawLine(_legendSepPen, new Point(lx - 4, ly), new Point(lx + lgW - 16, ly));
				ly += 10;

				// ── HOTKEYS — key column bright, action column dim ──
				dc.DrawText(FtC("HOTKEYS", 14, _labelDim), new Point(lx, ly)); ly += 20;
				string[] hkKeys = { "Space", "+/-", "Home", "L", "S", "B",
					"T", "U", "R", "Sh+R", "F", "P" };
				string[] hkActs = { "Mode", "Zoom", "Auto-fit", "Legend", "Sound", "ES/SPX mode",
					"ES trace", "Strip view", "Reset readiness (trace kept)",
					"Force-clear trace + log", "Full/5m trace", "Panel toggle" };
				for (int i = 0; i < hkKeys.Length; i++)
				{
					dc.DrawText(FtC(hkKeys[i], 14, _labelBright), new Point(lx, ly));
					dc.DrawText(FtC(hkActs[i], 14, _labelDim), new Point(lx + 58, ly));
					ly += 16;
				}
			}
			finally { dc.Pop(); }
		}

		#region Split View

		private void RenderSplitView(DrawingContext dc, double w, double h,
			double cx, double cy, double maxRR, double scale, double maxR)
		{
			double halfH = h / 2;
			double splitMargin = 40;
			double cyTop = halfH / 2, cyBot = halfH + halfH / 2;
			double splitMaxRR = Math.Min(w / 2 - 160, halfH / 2) - splitMargin;  // leave room for side labels
			double splitScale = (splitMaxRR / maxR) * _zoomFactor;

			// ── Dividing line ──
			dc.DrawLine(_highlightPen, new Point(0, halfH), new Point(w, halfH));
			var divFt = FtC(string.Format("{0} {1}  ({2:F2})",
				UseEsDisplay ? "ES" : "ATM", StrikeText(_chain.OrbitCenter), DP(_chain.UnderlyingPrice)), 16, _labelBright);
			dc.DrawText(divFt, new Point(cx - divFt.Width / 2, halfH - divFt.Height - 3));

			// ── Tilt meter on divider ──
			{
				double meterW = 200, meterH = 4;
				double meterX = cx - meterW / 2;
				dc.DrawRectangle(_meterBgBrush, null, new Rect(meterX, halfH + 2, meterW, meterH));
				double tiltPx = _chain.StructuralTilt * meterW / 2;
				if (tiltPx > 0)
					dc.DrawRectangle(_callBrush, null, new Rect(cx, halfH + 2, Math.Min(tiltPx, meterW / 2), meterH));
				else if (tiltPx < 0)
					dc.DrawRectangle(_putBrush, null, new Rect(cx + tiltPx, halfH + 2, Math.Min(-tiltPx, meterW / 2), meterH));
			}

			// ── ABOVE label / BELOW label ──
			dc.DrawText(FtC("▲ ABOVE — RESISTANCE", 14, _callBrush), new Point(12, halfH - 24));
			dc.DrawText(FtC("▼ BELOW — AMPLIFICATION", 14, _putBrush), new Point(12, halfH + 8));

			// ── RTH countdown on divider (right side) ──
			{
				double minsLeft = _chain.RthMinutesRemaining;
				string countdown;
				Brush countBr;
				if (minsLeft <= 0) { countdown = "ETH / CLOSED"; countBr = _labelDim; }
				else if (minsLeft < 30) { countdown = string.Format("{0:F0}m LEFT", minsLeft); countBr = _decayBrush; }
				else if (minsLeft < 60) { countdown = string.Format("{0:F0}m LEFT", minsLeft); countBr = _exhaustBrush; }
				else { countdown = string.Format("{0}h{1}m", (int)(minsLeft / 60), (int)(minsLeft % 60)); countBr = _labelBright; }
				var ctFt = FtC(countdown, 14, countBr);
				dc.DrawText(ctFt, new Point(w - ctFt.Width - 320, halfH - ctFt.Height - 3));
			}

			// ── Render each half ──
			for (int half = 0; half < 2; half++)
			{
				bool isAbove = half == 0;
				double hcx = cx - 60, hcy = isAbove ? cyTop : cyBot;  // shift left for side panel
				double hMaxRR = splitMaxRR;

				// Regime tint
				Brush halfTint = isAbove ? _regimePosGamma : _regimeNegGamma;
				dc.DrawEllipse(halfTint, null, new Point(hcx, hcy), hMaxRR * 0.8, hMaxRR * 0.8);

				// Grid
				for (int d = 0; d < 360; d += 30)
				{
					double a = d / 360.0 * 2 * Math.PI + Math.PI / 2;
					double ex2, ey2; P2S(hMaxRR + 5, a, hcx, hcy, out ex2, out ey2);
					dc.DrawLine(_gridPen, new Point(hcx, hcy), new Point(ex2, ey2));
				}

				// Concentric rings
				int sti = maxR <= 0.5 ? 1 : (maxR <= 2 ? 1 : 2);
				for (double mr = sti; mr <= maxR; mr += sti)
				{
					double rPx = mr * splitScale;
					if (rPx > hMaxRR) break;
					dc.DrawEllipse(null, _gridPen, new Point(hcx, hcy), rPx, rPx);
				}

				// Center dot
				dc.DrawEllipse(_anchorBrush, null, new Point(hcx, hcy), 3, 3);

				// ── Chronograph: hour labels around perimeter (skip 10:00 — too close to OPEN) ──
				if (AngleMapping == AngleMode.Session)
				{
					for (int hr = 11; hr <= 15; hr++)
					{
						double frac = (hr - 9.5) / 6.5;
						double a = FA(frac); double lx, ly;
						P2S(hMaxRR + 25, a, hcx, hcy, out lx, out ly);
						var ft = _hourLabels[hr % 24];
						dc.DrawText(ft, new Point(lx - ft.Width / 2, ly - ft.Height / 2));
					}

					// Session progress arc
					double sessFrac = _chain.GetSessionFraction(_renderNow);
					if (sessFrac > 0.01 && sessFrac < 0.99)
					{
						double progR = hMaxRR + 6;
						double startA = FA(0), endA = FA(sessFrac);
						double cos0 = Math.Cos(startA), sin0 = Math.Sin(startA);
						double cosE = Math.Cos(endA), sinE = Math.Sin(endA);
						double sweep = sessFrac * 2 * Math.PI;
						var progSg = new StreamGeometry();
						using (var ctx = progSg.Open())
						{
							ctx.BeginFigure(new Point(hcx + progR * cos0, hcy + progR * sin0), false, false);
							ctx.ArcTo(new Point(hcx + progR * cosE, hcy + progR * sinE),
								new Size(progR, progR), 0, sweep > Math.PI, SweepDirection.Clockwise, true, false);
						}
						progSg.Freeze();
						dc.DrawGeometry(null, _progressPen, progSg);
					}
				}

				// GEX nodes — filtered by side
				for (int i = 0; i < _chain.AllStrikes.Count; i++)
				{
					var s = _chain.AllStrikes[i];
					bool strikeAbove = s.Strike > _chain.UnderlyingPrice;
					if (strikeAbove != isAbove) continue;

					double rPx = s.Radius * splitScale;
					if (rPx > hMaxRR + 15) continue;

					double sx, sy; P2S(rPx, s.PolarAngle, hcx, hcy, out sx, out sy);
					double gexNorm = _chain.MaxAbsGEX > 0 ? Math.Abs(s.GEX) / _chain.MaxAbsGEX : 0;
					double baseSize = 4 + gexNorm * 20;

					int nci = (s.State != OptionsState.None && s.State != OptionsState.Balanced)
						? GetNodeColorIndex(s.State, true)
						: GetNodeColorIndex(OptionsState.None, s.GEX >= 0);
					int nai = Math.Max(0, Math.Min(NODE_ALPHA_BANDS - 1,
						(int)(gexNorm * (NODE_ALPHA_BANDS - 1))));

					dc.DrawEllipse(_nodeBands[nci, nai], null, new Point(sx, sy), baseSize, baseSize);
					dc.DrawEllipse(null, _nodeOutlinePen, new Point(sx, sy), baseSize + 2, baseSize + 2);
					if (gexNorm > 0.5)
					{
						dc.DrawText(FtC(StrikeText(s.Strike), 14, _labelBright),
							new Point(sx + baseSize + 2, sy - 5));
					}
				}

				// Wall ring for this half
				if (isAbove && _chain.HasCallWall && _chain.CallWallStrike > _chain.UnderlyingPrice)
				{
					double cwDisp = RadiusMapping == RadiusMode.Delta ? 0.2
						: Math.Abs(_chain.CallWallStrike - _chain.OrbitCenter) / _chain.OrbitCenter * 100;
					double cwR = cwDisp * splitScale;
					if (cwR > 2 && cwR < hMaxRR + 10)
					{
						if (_nearCallWall)
							dc.DrawEllipse(_wallGlowBrush, _wallGlowPen, new Point(hcx, hcy), cwR, cwR);
						dc.DrawEllipse(null, _callWallPen, new Point(hcx, hcy), cwR, cwR);
						dc.DrawText(FtC("▲CW " + StrikeText(_chain.CallWallStrike), 14, _callBrush),
							new Point(hcx + cwR + 4, hcy - 7));
					}
				}
				else if (!isAbove && _chain.HasPutWall && _chain.PutWallStrike < _chain.UnderlyingPrice)
				{
					double pwDisp = RadiusMapping == RadiusMode.Delta ? 0.2
						: Math.Abs(_chain.PutWallStrike - _chain.OrbitCenter) / _chain.OrbitCenter * 100;
					double pwR = pwDisp * splitScale;
					if (pwR > 2 && pwR < hMaxRR + 10)
					{
						if (_nearPutWall)
							dc.DrawEllipse(_wallGlowBrush, _wallGlowPen, new Point(hcx, hcy), pwR, pwR);
						dc.DrawEllipse(null, _putWallPen, new Point(hcx, hcy), pwR, pwR);
						dc.DrawText(FtC("▼PW " + StrikeText(_chain.PutWallStrike), 14, _putBrush),
							new Point(hcx + pwR + 4, hcy - 7));
					}
				}

				// Gamma Flip ring — in whichever half the flip strike falls
				if (_chain.HasGammaFlip && _chain.GammaFlipStrike > 0)
				{
					bool flipAbove = _chain.GammaFlipStrike > _chain.UnderlyingPrice;
					if (flipAbove == isAbove)
					{
						double gfDisp = RadiusMapping == RadiusMode.Delta ? 0.1
							: Math.Abs(_chain.GammaFlipStrike - _chain.OrbitCenter) / _chain.OrbitCenter * 100;
						double gfR = gfDisp * splitScale;
						if (gfR > 2 && gfR < hMaxRR + 10)
						{
							dc.DrawEllipse(null, _gammaFlipPen, new Point(hcx, hcy), gfR, gfR);
							dc.DrawText(FtC("FLIP " + StrikeText(_chain.GammaFlipStrike), 14, _gammaFlipPen.Brush),
								new Point(hcx - gfR - 70, hcy - 6));
						}
					}
				}

				// Max Pain ring — in whichever half it falls
				if (_chain.HasMaxPain && _chain.MaxPainStrike > 0)
				{
					bool mpAbove = _chain.MaxPainStrike > _chain.UnderlyingPrice;
					if (mpAbove == isAbove)
					{
						double mpDisp = RadiusMapping == RadiusMode.Delta ? 0.15
							: Math.Abs(_chain.MaxPainStrike - _chain.OrbitCenter) / _chain.OrbitCenter * 100;
						double mpR = mpDisp * splitScale;
						if (mpR > 2 && mpR < hMaxRR + 10)
						{
							dc.DrawEllipse(null, _maxPainPen, new Point(hcx, hcy), mpR, mpR);
							dc.DrawText(FtC("MP " + StrikeText(_chain.MaxPainStrike), 14, _maxPainPen.Brush),
								new Point(hcx + mpR + 4, hcy + 2));
						}
					}
				}

				// Expected Move boundary ring — appears in BOTH halves
				if (_chain.HasExpectedMove && _chain.ExpectedMove > 0)
				{
					double emDisp = RadiusMapping == RadiusMode.Delta ? 0.45
						: _chain.ExpectedMove / _chain.OrbitCenter * 100;
					double emR = emDisp * splitScale;
					if (emR > 3 && emR < hMaxRR + 15)
					{
						var emPen = _emRingPen;
						dc.DrawEllipse(null, emPen, new Point(hcx, hcy), emR, emR);
						string emLabel = isAbove
							? "EM ↑" + DP(_chain.ExpectedMoveUpper).ToString("0.########")
							: "EM ↓" + DP(_chain.ExpectedMoveLower).ToString("0.########");
						dc.DrawText(FtC(emLabel, 14, _emBrush),
							new Point(hcx - emR - 80, hcy + 4));
					}
				}

				// ES marker in this half (if ES price falls on this side)
				if (_esBasisValid && _esPrice > 0 && _chain.UnderlyingPrice > 0)
				{
					double esSpx = _esPrice - _basis;
					bool esAbove = esSpx > _chain.UnderlyingPrice;

					// Trace dots — terrain-classified, filtered by side
					if (_esBasisValid && _showEsTrace && _esTrace.Count > 1)
					{
						DateTime now = _renderNow;
						int visDots = VisibleTraceDots(now);
						int traceStep = visDots > 2000 ? 3 : (visDots > 1000 ? 2 : 1);
						for (int ti = 0; ti < _esTrace.Count; ti++)
						{
							var tp = _esTrace[ti];
							if (traceStep > 1 && (ti % traceStep) != 0 && !tp.IsHedgeReversal) continue;
							double tSpx = tp.SpxEquiv;  // captured at record time
							if ((tSpx > _chain.UnderlyingPrice) != isAbove) continue;
							double age = (now - tp.Time).TotalSeconds;
							if (!_fullSessionTrace && age > ES_TRACE_DECAY_SEC) continue;
							double fade = _fullSessionTrace ? 1.0 : (1.0 - age / ES_TRACE_DECAY_SEC);
							double tDisp = Math.Abs(tSpx - _chain.OrbitCenter) / _chain.OrbitCenter * 100;
							double tR = tDisp * splitScale;
							if (tR > hMaxRR + 10) continue;
							double tFrac = tp.SessionFraction;  // cached at recording time
							double tsx, tsy; P2S(tR, FA(tFrac), hcx, hcy, out tsx, out tsy);

							int colorIdx2;
							if (tp.TerrainLabel == "FLIP ZONE") colorIdx2 = 3;
							else if (tp.NearWall) colorIdx2 = 2;
							else if (tp.InPositiveGamma) colorIdx2 = 0;
							else colorIdx2 = 1;

							int alphaIdx2 = Math.Max(0, Math.Min(TRACE_ALPHA_BANDS - 1,
								(int)(fade * (TRACE_ALPHA_BANDS - 1))));
							double hedgeNorm2 = _visibleHedgeMax > 0 ? Math.Pow(tp.HedgeDeltaChange / _visibleHedgeMax, 0.4) : 0;
							double tSz = 1.2 + fade * (0.8 + hedgeNorm2 * 5.0);
							dc.DrawEllipse(_traceBands[colorIdx2, alphaIdx2], null, new Point(tsx, tsy), tSz, tSz);
							if (tp.LocalGEXNorm > 0.3 && fade > 0.3)
							{
								int hIdx = Math.Max(0, Math.Min(TRACE_ALPHA_BANDS - 1,
									(int)(tp.LocalGEXNorm * fade * (TRACE_ALPHA_BANDS - 1) * 0.3)));
								dc.DrawEllipse(_traceBands[colorIdx2, hIdx], null, new Point(tsx, tsy), tSz + 3, tSz + 3);
							}

							// Hedge reversal markers
							if (tp.IsHedgeReversal)
							{
								double cm = tSz + 4;
								dc.DrawLine(_leaderPen, new Point(tsx - cm, tsy - cm), new Point(tsx + cm, tsy + cm));
								dc.DrawLine(_leaderPen, new Point(tsx - cm, tsy + cm), new Point(tsx + cm, tsy - cm));
								double flashAge = PresentationAge(_renderTicks, tp.ReversalTicks);
								if (flashAge < 5.0)
								{
									double flashAlpha = 1.0 - flashAge / 5.0;
									double flashR = tSz + 4 + flashAge * 6;
									dc.DrawEllipse(null, FPA(255, 255, 255, (byte)(flashAlpha * 200), 2.0),
										new Point(tsx, tsy), flashR, flashR);
								}
							}
						}
					}

					// Current ES dot — only in the correct half
					if (esAbove == isAbove)
					{
						double esDisp = _chain.UnderlyingPrice > 0
							? Math.Abs(esSpx - _chain.OrbitCenter) / _chain.OrbitCenter * 100 : 0;
						double esR = Math.Min(esDisp * splitScale, hMaxRR + 8);
						double esFrac = _chain.GetSessionFraction(_renderNow);
						double esx, esy; P2S(esR, FA(esFrac), hcx, hcy, out esx, out esy);
						dc.DrawEllipse(null, _esMarkerPen, new Point(esx, esy), 7, 7);
						dc.DrawEllipse(_esMarkerBrush, null, new Point(esx, esy), 3, 3);
						dc.DrawText(FtC(string.Format("ES {0:F2}", _esPrice), 14, _esMarkerBrush),
							new Point(esx + 12, esy - 7));
					}
				}

				// ── Side panel for this half ──
				double spx = hcx + hMaxRR + 30, spy = isAbove ? 30 : halfH + 20;
				double panelW = w - spx - 10;
				if (panelW < 100) continue;

				dc.DrawRoundedRectangle(_hoverBg, null,
					new Rect(spx - 6, spy - 4, Math.Min(panelW, 320), isAbove ? halfH - 50 : halfH - 40), 4, 4);

				if (isAbove)
				{
					// ABOVE side panel
					dc.DrawText(FtC("CALL SIDE", 14, _callBrush), new Point(spx, spy)); spy += 20;
					dc.DrawText(FtC(string.Format("GEX mass: {0:+#,##0;-#,##0}", _chain.GEXAbovePrice), 14,
						_gexPosBrush), new Point(spx, spy)); spy += 17;
					dc.DrawText(FtC(string.Format("Neg GEX:  {0:+#,##0;-#,##0}", _chain.GEXNegAbove), 14,
						_gexNegBrush), new Point(spx, spy)); spy += 20;
					if (_chain.HasCallWall)
					{
						dc.DrawText(FtC("Call Wall: " + StrikeText(_chain.CallWallStrike), 14,
							_nearCallWall ? _wallBrush : _callBrush), new Point(spx, spy)); spy += 17;
						dc.DrawText(FtC(string.Format("Distance:  {0:F1} pts", Math.Abs(_chain.DistToCallWall)), 14,
							_labelBright), new Point(spx, spy)); spy += 20;
					}
					else
					{
						dc.DrawText(FtC("Call Wall: —", 14, _labelDim), new Point(spx, spy)); spy += 37;
					}
					if (_chain.HasExpectedMove)
						dc.DrawText(FtC("EM Upper:  " + DP(_chain.ExpectedMoveUpper).ToString("0.########"), 14,
							_emBrush), new Point(spx, spy));
					else
						dc.DrawText(FtC("EM Upper:  —", 14, _labelDim), new Point(spx, spy));
					spy += 17;
					dc.DrawText(FtC("Call OI:   " + (_chain.HasCallOI ? _chain.TotalCallOI.ToString("N0") : "—"), 14,
						_labelDim), new Point(spx, spy)); spy += 15;
					dc.DrawText(FtC("Call Vol:  " + SideVolumeText(true), 14,
						_labelDim), new Point(spx, spy)); spy += 20;

					// Friction assessment
					string friction = _chain.GEXAbovePrice > Math.Abs(_chain.GEXBelowPrice)
						? "HIGH FRICTION — walls hold" : "LOW FRICTION — breakout risk";
					dc.DrawText(FtC(friction, 14,
						_chain.GEXAbovePrice > Math.Abs(_chain.GEXBelowPrice) ? _callBrush : _exhaustBrush),
						new Point(spx, spy));
				}
				else
				{
					// BELOW side panel
					dc.DrawText(FtC("PUT SIDE", 14, _putBrush), new Point(spx, spy)); spy += 20;
					dc.DrawText(FtC(string.Format("GEX mass: {0:+#,##0;-#,##0}", _chain.GEXBelowPrice), 14,
						_gexPosBrush), new Point(spx, spy)); spy += 17;
					dc.DrawText(FtC(string.Format("Neg GEX:  {0:+#,##0;-#,##0}", _chain.GEXNegBelow), 14,
						_gexNegBrush), new Point(spx, spy)); spy += 20;
					if (_chain.HasPutWall)
					{
						dc.DrawText(FtC("Put Wall:  " + StrikeText(_chain.PutWallStrike), 14,
							_nearPutWall ? _wallBrush : _putBrush), new Point(spx, spy)); spy += 17;
						dc.DrawText(FtC(string.Format("Distance:  {0:F1} pts", Math.Abs(_chain.DistToPutWall)), 14,
							_labelBright), new Point(spx, spy)); spy += 20;
					}
					else
					{
						dc.DrawText(FtC("Put Wall:  —", 14, _labelDim), new Point(spx, spy)); spy += 37;
					}
					if (_chain.HasExpectedMove)
						dc.DrawText(FtC("EM Lower:  " + DP(_chain.ExpectedMoveLower).ToString("0.########"), 14,
							_emBrush), new Point(spx, spy));
					else
						dc.DrawText(FtC("EM Lower:  —", 14, _labelDim), new Point(spx, spy));
					spy += 17;
					dc.DrawText(FtC("Put OI:    " + (_chain.HasPutOI ? _chain.TotalPutOI.ToString("N0") : "—"), 14,
						_labelDim), new Point(spx, spy)); spy += 15;
					dc.DrawText(FtC("Put Vol:   " + SideVolumeText(false), 14,
						_labelDim), new Point(spx, spy)); spy += 20;

					// Amplification assessment
					double negBelow = Math.Abs(_chain.GEXNegBelow);
					string amp = negBelow > _chain.GEXBelowPrice
						? "HIGH AMPLIFICATION — trend extends" : "LOW AMPLIFICATION — cushioned";
					dc.DrawText(FtC(amp, 14,
						negBelow > _chain.GEXBelowPrice ? _putBrush : _callBrush),
						new Point(spx, spy));
				}
			}

			// ── REGIME BAR — thin 5px strip at bottom of window ──
			if (_regimeBarBrush != null)
				dc.DrawRectangle(_regimeBarBrush, null, new Rect(0, h - 5, w, 5));
		}

		#endregion

		#region Persistence

		public override string ToString() { return "Structural Orbit Options"; }
		protected override string GetHeaderPart(string v) { return "Structural Orbit Options"; }

		private sealed class OrbitSettings
		{
			public string Underlying;
			public int Strikes;
			public double Spacing, Zoom;
			public ViewMode View;
			public RadiusMode Radius;
			public AngleMode Angle;
			public bool AutoFit, Legend, Panel, Sound, EsDisplay, EsTrace, Strip, FullTrace;
			public double? Left, Top, Width, Height;
		}

		private OrbitSettings ReadSettings(XElement root, bool includeWindow)
		{
			if (root == null) throw new FormatException("Settings root is missing");
			var value = new OrbitSettings();
			value.Underlying = ((string)root.Element("Underlying") ?? UnderlyingSymbol).Trim().ToUpperInvariant();
			if (string.IsNullOrWhiteSpace(value.Underlying)) throw new FormatException("Underlying is empty");
			value.Strikes = ReadInt(root, "Strikes", NumStrikes, 1, 100);
			value.Spacing = ReadDouble(root, "Spacing", StrikeSpacing, double.Epsilon, double.MaxValue);
			string gridError;
			if (!ValidateRequestedGrid(value.Underlying, Expiration, value.Strikes, value.Spacing, out gridError))
				throw new FormatException(gridError);
			value.Zoom = ReadDouble(root, root.Element("ZoomFactor") != null ? "ZoomFactor" : "Zoom", _zoomFactor, 0.3, 5.0);
			value.View = ReadEnum(root, "Mode", Mode);
			value.Radius = ReadEnum(root, "RadiusMode", RadiusMapping);
			value.Angle = ReadEnum(root, "AngleMode", AngleMapping);
			value.AutoFit = ReadBool(root, "AutoFit", _autoFit);
			value.Legend = ReadBool(root, root.Element("ShowLegend") != null ? "ShowLegend" : "Legend", _showLegend);
			value.Panel = ReadBool(root, "ShowPanel", _showPanel);
			value.Sound = ReadBool(root, "Sound", _soundEnabled);
			value.EsDisplay = ReadBool(root, "ESDisplayMode", _esDisplayMode);
			value.EsTrace = ReadBool(root, "ShowEsTrace", _showEsTrace);
			value.Strip = ReadBool(root, "StripMode", _stripMode);
			value.FullTrace = ReadBool(root, "FullSessionTrace", _fullSessionTrace);
			if (includeWindow)
			{
				if (root.Element("WindowLeft") != null) value.Left = ReadDouble(root, "WindowLeft", 0, -double.MaxValue, double.MaxValue);
				if (root.Element("WindowTop") != null) value.Top = ReadDouble(root, "WindowTop", 0, -double.MaxValue, double.MaxValue);
				if (root.Element("WindowWidth") != null) value.Width = ReadDouble(root, "WindowWidth", 1050, 400, double.MaxValue);
				if (root.Element("WindowHeight") != null) value.Height = ReadDouble(root, "WindowHeight", 1050, 400, double.MaxValue);
			}
			return value;
		}

		private void ApplySettings(OrbitSettings value)
		{
			bool reconnect = (_chain != null || _initialized) &&
				(UnderlyingSymbol != value.Underlying || NumStrikes != value.Strikes || StrikeSpacing != value.Spacing);
			UnderlyingSymbol = value.Underlying; NumStrikes = value.Strikes; StrikeSpacing = value.Spacing;
			Mode = value.View; RadiusMapping = value.Radius; AngleMapping = value.Angle;
			_zoomFactor = value.Zoom; _autoFit = value.AutoFit; _showLegend = value.Legend; _showPanel = value.Panel;
			_soundEnabled = value.Sound; _esDisplayMode = value.EsDisplay; _showEsTrace = value.EsTrace;
			_stripMode = value.Strip; _fullSessionTrace = value.FullTrace;
			if (_symbolBox != null) _symbolBox.Text = UnderlyingSymbol;
			if (_strikesBox != null) _strikesBox.Text = NumStrikes.ToString(CultureInfo.CurrentCulture);
			if (_spacingBox != null) _spacingBox.Text = StrikeSpacing.ToString("G", CultureInfo.CurrentCulture);
			if (_modeBlock != null) _modeBlock.Text = ModeDisplayName(Mode);
			if (_radiusCombo != null) _radiusCombo.SelectedIndex = (int)RadiusMapping;
			if (_angleCombo != null) _angleCombo.SelectedIndex = (int)AngleMapping;
			var parentWin = Window.GetWindow(this);
			if (parentWin != null)
			{
				if (value.Left.HasValue) parentWin.Left = value.Left.Value;
				if (value.Top.HasValue) parentWin.Top = value.Top.Value;
				if (value.Width.HasValue) parentWin.Width = value.Width.Value;
				if (value.Height.HasValue) parentWin.Height = value.Height.Value;
			}
			_needsRepaint = true;
			if (reconnect) InitializeChain();
		}

		private void WriteSettings(XElement root)
		{
			root.Add(new XElement("Underlying", UnderlyingSymbol));
			root.Add(new XElement("Strikes", NumStrikes));
			root.Add(new XElement("Spacing", StrikeSpacing));
			root.Add(new XElement("Mode", Mode));
			root.Add(new XElement("RadiusMode", RadiusMapping));
			root.Add(new XElement("AngleMode", AngleMapping));
			root.Add(new XElement("ZoomFactor", _zoomFactor));
			root.Add(new XElement("AutoFit", _autoFit));
			root.Add(new XElement("ShowLegend", _showLegend));
			root.Add(new XElement("ShowPanel", _showPanel));
			root.Add(new XElement("Sound", _soundEnabled));
			root.Add(new XElement("ESDisplayMode", _esDisplayMode));
			root.Add(new XElement("ShowEsTrace", _showEsTrace));
			root.Add(new XElement("StripMode", _stripMode));
			root.Add(new XElement("FullSessionTrace", _fullSessionTrace));
		}

		protected override void Restore(XElement el)
		{
			try { ApplySettings(ReadSettings(el, false)); _workspaceRestored = true; }
			catch (Exception ex)
			{
				if (_statusBlock != null) _statusBlock.Text = "Workspace settings not restored: " + ex.Message;
				LogDiagnostic("StructuralOrbitOptions: Restore error: " + ex.Message, PrintTo.OutputTab1);
			}
		}

		protected override void Save(XElement el)
		{
			try { WriteSettings(el); }
			catch (Exception ex)
			{ LogDiagnostic("StructuralOrbitOptions: Workspace save error: " + ex.Message, PrintTo.OutputTab1); }
		}

		#endregion

		#region Template Management

		private static string GetTemplatesFolder()
		{
			return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
				"NinjaTrader 8", "templates", "StructuralOrbitOptions");
		}

		private static string GetDefaultSettingsPath() { return Path.Combine(GetTemplatesFolder(), "default.xml"); }

		private bool SaveSettingsToFile(string filePath)
		{
			string temporaryPath = null;
			try
			{
				string folder = Path.GetDirectoryName(filePath);
				if (!Directory.Exists(folder)) Directory.CreateDirectory(folder);
				var root = new XElement("StructuralOrbitOptionsSettings");
				WriteSettings(root);
				var parentWin = Window.GetWindow(this);
				if (parentWin != null)
				{
					if (IsFinite(parentWin.Left)) root.Add(new XElement("WindowLeft", parentWin.Left));
					if (IsFinite(parentWin.Top)) root.Add(new XElement("WindowTop", parentWin.Top));
					if (IsFinite(parentWin.Width) && parentWin.Width >= 400) root.Add(new XElement("WindowWidth", parentWin.Width));
					if (IsFinite(parentWin.Height) && parentWin.Height >= 400) root.Add(new XElement("WindowHeight", parentWin.Height));
				}
				temporaryPath = filePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
				new XDocument(root).Save(temporaryPath);
				if (File.Exists(filePath)) File.Replace(temporaryPath, filePath, null);
				else File.Move(temporaryPath, filePath);
				return true;
			}
			catch (Exception ex)
			{
				if (_statusBlock != null) _statusBlock.Text = "Settings not saved: " + ex.Message;
				LogDiagnostic("StructuralOrbitOptions: SaveSettings error: " + ex.Message, PrintTo.OutputTab1);
				return false;
			}
			finally
			{
				if (temporaryPath != null && File.Exists(temporaryPath))
				{ try { File.Delete(temporaryPath); } catch { } }
			}
		}

		private bool LoadSettingsFromFile(string filePath)
		{
			try
			{
				if (!File.Exists(filePath)) return false;
				var root = XDocument.Load(filePath).Root;
				if (root == null || root.Name != "StructuralOrbitOptionsSettings") throw new FormatException("Unrecognized settings document");
				// Parse and validate the complete document before mutating the running tab.
				OrbitSettings values = ReadSettings(root, true);
				ApplySettings(values);
				return true;
			}
			catch (Exception ex)
			{
				if (_statusBlock != null) _statusBlock.Text = "Settings not loaded: " + ex.Message;
				LogDiagnostic("StructuralOrbitOptions: LoadSettings error: " + ex.Message, PrintTo.OutputTab1);
				return false;
			}
		}

		private static int ReadInt(XElement root, string name, int fallback, int minimum, int maximum)
		{
			var element = root.Element(name); if (element == null) return fallback;
			int value;
			if (!int.TryParse(element.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out value) || value < minimum || value > maximum)
				throw new FormatException("Invalid " + name);
			return value;
		}

		private static double ReadDouble(XElement root, string name, double fallback, double minimum, double maximum)
		{
			var element = root.Element(name); if (element == null) return fallback;
			double value;
			if (!double.TryParse(element.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out value) || !IsFinite(value) || value < minimum || value > maximum)
				throw new FormatException("Invalid " + name);
			return value;
		}

		private static bool ReadBool(XElement root, string name, bool fallback)
		{
			var element = root.Element(name); if (element == null) return fallback;
			bool value; if (!bool.TryParse(element.Value, out value)) throw new FormatException("Invalid " + name);
			return value;
		}

		private static T ReadEnum<T>(XElement root, string name, T fallback) where T : struct
		{
			var element = root.Element(name); if (element == null) return fallback;
			T value;
			// These settings are scalar. TryParse otherwise ORs comma-separated members.
			if (element.Value.IndexOf(',') >= 0 || !Enum.TryParse(element.Value, out value)
				|| !Enum.IsDefined(typeof(T), value)) throw new FormatException("Invalid " + name);
			return value;
		}

		private void RefreshTemplateList()
		{
			if (_templateCombo == null) return;
			_templateCombo.Items.Clear();
			_templateCombo.Items.Add("— Templates —");
			try
			{
				string folder = GetTemplatesFolder();
				if (Directory.Exists(folder))
					foreach (string file in Directory.GetFiles(folder, "*.xml"))
					{
						string name = Path.GetFileNameWithoutExtension(file);
						if (!string.Equals(name, "default", StringComparison.OrdinalIgnoreCase)) _templateCombo.Items.Add(name);
					}
			}
			catch { }
			_templateCombo.SelectedIndex = 0;
		}

		private void OnSaveTemplateClick(object sender, RoutedEventArgs e)
		{
			var dlg = new Window
			{
				Title = "Save Options Orbit Template", Width = 500, Height = 220,
				WindowStartupLocation = WindowStartupLocation.CenterOwner,
				Owner = Window.GetWindow(this),
				Background = new SolidColorBrush(Color.FromRgb(30, 30, 35)),
				ResizeMode = ResizeMode.NoResize
			};
			var stack = new StackPanel { Margin = new Thickness(24) };
			stack.Children.Add(new TextBlock
			{
				Text = "Template Name:", Foreground = Brushes.White, FontSize = 16,
				Margin = new Thickness(0, 0, 0, 10)
			});
			var nameBox = new TextBox
			{
				Height = 36, FontSize = 18,
				Background = new SolidColorBrush(Color.FromRgb(40, 40, 45)),
				Foreground = Brushes.White, CaretBrush = Brushes.White,
				Padding = new Thickness(6, 2, 6, 2)
			};
			stack.Children.Add(nameBox);

			var btnPanel = new StackPanel
			{
				Orientation = Orientation.Horizontal,
				HorizontalAlignment = HorizontalAlignment.Right,
				Margin = new Thickness(0, 14, 0, 0)
			};
			var saveB = new Button
			{
				Content = "Save", Width = 110, Height = 36,
				Background = new SolidColorBrush(Color.FromRgb(0, 100, 0)),
				Foreground = Brushes.White, Margin = new Thickness(0, 0, 8, 0), Cursor = Cursors.Hand
			};
			saveB.Click += (s2, e2) =>
			{
				string name = nameBox.Text.Trim();
				if (string.IsNullOrEmpty(name)) { _statusBlock.Text = "Enter a template name"; return; }
				foreach (char c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
				if (string.Equals(name, "default", StringComparison.OrdinalIgnoreCase))
				{ dlg.Title = "Default is reserved for automatic settings"; return; }
				string path = Path.Combine(GetTemplatesFolder(), name + ".xml");
				if (SaveSettingsToFile(path))
				{ _statusBlock.Text = "Saved: " + name; dlg.Close(); }
			};
			btnPanel.Children.Add(saveB);
			var cancelB = new Button
			{
				Content = "Cancel", Width = 110, Height = 36,
				Background = new SolidColorBrush(Color.FromRgb(60, 60, 60)),
				Foreground = Brushes.White, Cursor = Cursors.Hand
			};
			cancelB.Click += (s2, e2) => dlg.Close();
			btnPanel.Children.Add(cancelB);
			stack.Children.Add(btnPanel);
			dlg.Content = stack;
			dlg.Loaded += (s3, e3) => nameBox.Focus();
			dlg.ShowDialog();
		}

		private void OnLoadTemplateSelected(object sender, SelectionChangedEventArgs e)
		{
			if (_templateCombo == null || _templateCombo.SelectedIndex <= 0) return;
			string name = _templateCombo.SelectedItem as string;
			if (string.IsNullOrEmpty(name)) return;
			string path = Path.Combine(GetTemplatesFolder(), name + ".xml");
			if (File.Exists(path))
			{ if (LoadSettingsFromFile(path)) _statusBlock.Text = "Loaded: " + name + (_chain == null && _initialized ? " — connecting" : ""); }
			else _statusBlock.Text = "Not found: " + name;
			_templateCombo.SelectedIndex = 0;
		}

		#endregion

		#region Strip View (Unwrapped)

		/// <summary>
		/// Unwrapped Cartesian view: X = session time, Y = distance from OrbitCenter.
		/// Same structural data as the orbit, presented as a familiar time-series chart.
		/// Toggle with U hotkey.
		/// </summary>
		private void RenderStripView(DrawingContext dc, double w, double h)
		{
			// Chart margins
			double left = 80, right = (_showPanel ? 410 : 0) + 120, top = 30, bot = 40;
			double chartW = w - left - right;
			double chartH = h - top - bot;
			if (chartW < 100 || chartH < 100)
			{
				dc.DrawText(FtC("Enlarge window or press P to hide the panel.", 14, _labelDim), new Point(10, 10));
				return;
			}

			// Y axis: auto-fit to actual structural range + padding
			double maxDist = 10;  // minimum ±10 pts
			if (_chain.HasCallWall)
				maxDist = Math.Max(maxDist, Math.Abs(_chain.CallWallStrike - _chain.OrbitCenter) * 1.3);
			if (_chain.HasPutWall)
				maxDist = Math.Max(maxDist, Math.Abs(_chain.PutWallStrike - _chain.OrbitCenter) * 1.3);
			if (_chain.HasGammaFlip)
				maxDist = Math.Max(maxDist, Math.Abs(_chain.GammaFlipStrike - _chain.OrbitCenter) * 1.3);
			if (_chain.HasExpectedMove)
				maxDist = Math.Max(maxDist, (_chain.ExpectedMove + Math.Abs(_chain.UnderlyingPrice - _chain.OrbitCenter)) * 1.3);
			if (_esBasisValid && _esPrice > 0)
				maxDist = Math.Max(maxDist, Math.Abs((_esPrice - _basis) - _chain.OrbitCenter) * 1.5);
			maxDist = Math.Max(maxDist, _chain.StrikeSpacing * 3);  // at least 3 strike spacings

			// Helper: time fraction to X pixel
			// Helper: point distance to Y pixel (positive = above ATM = upper half)
			double chartLeft = left, chartTop = top;
			double chartBot = top + chartH;
			double chartRight = left + chartW;
			double centerY = top + chartH / 2;  // ATM line

			// --- Background ---
			dc.DrawRectangle(_bgBrush, null, new Rect(0, 0, w, h));

			// --- GEX intensity gradient background ---
			// Per-strike GEX density as smooth gradient. Green for positive GEX, red for negative.
			// Opacity proportional to |GEX| / GEXProfileMax. Falls back to flat regime rects if no profile.
			if (_chain.GEXProfileStrikes != null && _chain.GEXProfileStrikes.Length >= 2 && _chain.GEXProfileMax > 0)
			{
				// Rebuild gradient brushes when profile or Y-mapping changes
				bool profileChanged = _stripProfileStrikes == null || _stripProfileValues == null
					|| _stripProfileStrikes.Length != _chain.GEXProfileStrikes.Length
					|| _stripProfileValues.Length != _chain.GEXProfileValues.Length
					|| _stripProfileMax != _chain.GEXProfileMax || _stripProfileCenter != _chain.OrbitCenter
					|| _stripProfileDist != maxDist;
				if (!profileChanged)
					for (int gi = 0; gi < _stripProfileStrikes.Length; gi++)
						if (_stripProfileStrikes[gi] != _chain.GEXProfileStrikes[gi] || _stripProfileValues[gi] != _chain.GEXProfileValues[gi])
						{ profileChanged = true; break; }
				if (_stripGreenGrad == null || _stripRedGrad == null || profileChanged)
				{
					_stripProfileStrikes = (double[])_chain.GEXProfileStrikes.Clone();
					_stripProfileValues = (double[])_chain.GEXProfileValues.Clone();
					_stripProfileMax = _chain.GEXProfileMax; _stripProfileCenter = _chain.OrbitCenter; _stripProfileDist = maxDist;
					var green = new LinearGradientBrush();
					green.StartPoint = new Point(0, 0);
					green.EndPoint = new Point(0, 1);
					green.GradientStops.Add(new GradientStop(Color.FromArgb(0, 0, 200, 100), 0.0));
					green.GradientStops.Add(new GradientStop(Color.FromArgb(0, 0, 200, 100), 1.0));

					var red = new LinearGradientBrush();
					red.StartPoint = new Point(0, 0);
					red.EndPoint = new Point(0, 1);
					red.GradientStops.Add(new GradientStop(Color.FromArgb(0, 200, 50, 50), 0.0));
					red.GradientStops.Add(new GradientStop(Color.FromArgb(0, 200, 50, 50), 1.0));

					for (int gi = 0; gi < _chain.GEXProfileStrikes.Length; gi++)
					{
						double strike = _chain.GEXProfileStrikes[gi];
						double gex = _chain.GEXProfileValues[gi];
						double dist = strike - _chain.OrbitCenter;
						double y = centerY - (dist / maxDist) * (chartH / 2);
						double yNorm = (y - chartTop) / chartH;
						if (yNorm < 0.001 || yNorm > 0.999) continue;

						double intensity = Math.Abs(gex) / _chain.GEXProfileMax;
						byte alpha = (byte)(intensity * 90);  // max ~35% opacity for subtlety

						if (gex >= 0)
							green.GradientStops.Add(new GradientStop(
								Color.FromArgb(alpha, 0, 200, 100), yNorm));
						else
							red.GradientStops.Add(new GradientStop(
								Color.FromArgb(alpha, 200, 50, 50), yNorm));
					}
					green.Freeze();
					red.Freeze();
					_stripGreenGrad = green;
					_stripRedGrad = red;
				}

				dc.DrawRectangle(_stripGreenGrad, null, new Rect(chartLeft, chartTop, chartW, chartH));
				dc.DrawRectangle(_stripRedGrad, null, new Rect(chartLeft, chartTop, chartW, chartH));

				// Flip line (still drawn on top of gradient)
				if (_chain.HasGammaFlip)
				{
					double flipDist = _chain.GammaFlipStrike - _chain.OrbitCenter;
					double flipY = centerY - (flipDist / maxDist) * (chartH / 2);
					flipY = Math.Max(chartTop, Math.Min(chartBot, flipY));
					dc.DrawLine(_gammaFlipPen, new Point(chartLeft, flipY), new Point(chartRight, flipY));
					dc.DrawText(FtC("FLIP " + StrikeText(_chain.GammaFlipStrike), 14, _gammaFlipPen.Brush),
						new Point(chartRight + 4, flipY - 7));
				}
			}
			else
			{
				// Fallback: flat regime rects (no profile data yet)
				if (_chain.HasGammaFlip)
				{
					double flipDist = _chain.GammaFlipStrike - _chain.OrbitCenter;
					double flipY = centerY - (flipDist / maxDist) * (chartH / 2);
					flipY = Math.Max(chartTop, Math.Min(chartBot, flipY));
					if (flipY > chartTop)
						dc.DrawRectangle(_regimePosGamma, null, new Rect(chartLeft, chartTop, chartW, flipY - chartTop));
					if (flipY < chartBot)
						dc.DrawRectangle(_regimeNegGamma, null, new Rect(chartLeft, flipY, chartW, chartBot - flipY));
					dc.DrawLine(_gammaFlipPen, new Point(chartLeft, flipY), new Point(chartRight, flipY));
					dc.DrawText(FtC("FLIP " + StrikeText(_chain.GammaFlipStrike), 14, _gammaFlipPen.Brush),
						new Point(chartRight + 4, flipY - 7));
				}
				else
				{
					Brush regime = _chain.NetGEX > 0 ? _regimePosGamma : _regimeNegGamma;
					dc.DrawRectangle(regime, null, new Rect(chartLeft, chartTop, chartW, chartH));
				}
			}

			// --- ATM center line ---
			dc.DrawLine(_gridPen, new Point(chartLeft, centerY), new Point(chartRight, centerY));
			dc.DrawText(FtC("◆ " + StrikeText(_chain.OrbitCenter), 14, _labelBright),
				new Point(chartLeft - 75, centerY - 7));

			// --- Wall segments (time-bounded structural history) ---
			if (_wallSegments.Count > 0)
			{
				DateTime segNow = _renderNow;
				for (int si = 0; si < _wallSegments.Count; si++)
				{
					var seg = _wallSegments[si];

					double startFrac = _chain.GetSessionFraction(seg.StartUtc.ToLocalTime());
					double endFrac = seg.EndUtc == DateTime.MaxValue
						? _chain.GetSessionFraction(segNow)
						: _chain.GetSessionFraction(seg.EndUtc.ToLocalTime());
					double sx1 = chartLeft + startFrac * chartW;
					double sx2 = chartLeft + endFrac * chartW;
					if (sx2 < chartLeft || sx1 > chartRight) continue;
					sx1 = Math.Max(sx1, chartLeft);
					sx2 = Math.Min(sx2, chartRight);

					double segDist = seg.Strike - _chain.OrbitCenter;
					double sy = centerY - (segDist / maxDist) * (chartH / 2);
					if (sy < chartTop || sy > chartBot) continue;

					bool active = seg.EndUtc == DateTime.MaxValue;

					// Select pre-computed pen with baked opacity (no PushOpacity/Pop needed)
					Pen sPen;
					if (seg.IsPrimary)
						sPen = active
							? (seg.IsCallWall ? _callWallPen : _putWallPen)
							: (seg.IsCallWall ? _cwPenHist : _pwPenHist);
					else
						sPen = active
							? (seg.IsCallWall ? _cw2PenActive : _pw2PenActive)
							: (seg.IsCallWall ? _cw2PenHist : _pw2PenHist);

					dc.DrawLine(sPen, new Point(sx1, sy), new Point(sx2, sy));

					if (active)
					{
						Pen dashPen = seg.IsPrimary
							? (seg.IsCallWall ? _cwPenDash : _pwPenDash)
							: (seg.IsCallWall ? _cw2PenDash : _pw2PenDash);
						dc.DrawLine(dashPen, new Point(sx2, sy), new Point(Math.Min(sx2 + 15, chartRight), sy));
					}

					if (sx1 > chartLeft + 5)
					{
						Brush sLblBr = seg.IsCallWall ? _callBrush : _putBrush;
						dc.PushOpacity(seg.IsPrimary ? (active ? 0.8 : 0.4) : (active ? 0.4 : 0.2));
						dc.DrawText(FtC(StrikeText(seg.Strike),
							seg.IsPrimary ? (double)10 : (double)8, sLblBr),
							new Point(sx1 + 2, sy - 12));
						dc.Pop();
					}
				}

				}

				// --- Structural level lines ---
			Action<double, string, Pen, Brush> drawLevel = (strike, label, pen, brush) =>
			{
				double dist = strike - _chain.OrbitCenter;
				double y = centerY - (dist / maxDist) * (chartH / 2);
				if (y >= chartTop && y <= chartBot)
				{
					dc.DrawLine(pen, new Point(chartLeft, y), new Point(chartRight, y));
					dc.DrawText(FtC(string.Format("{0} {1}", label, StrikeText(strike)), 14, brush),
						new Point(chartRight + 4, y - 7));
					dc.DrawText(FtC(string.Format("{0:+0;-0}pts", dist), 14, _labelDim),
						new Point(chartLeft - 55, y - 5));
				}
			};

			if (_chain.HasCallWall)
				drawLevel(_chain.CallWallStrike, "▲ CW", _callWallPen, _callBrush);
			if (_chain.HasPutWall)
				drawLevel(_chain.PutWallStrike, "▼ PW", _putWallPen, _putBrush);
			if (_chain.HasMaxPain && _chain.MaxPainStrike > 0)
				drawLevel(_chain.MaxPainStrike, "MP", _maxPainPen, _maxPainPen.Brush);
			if (_chain.HasExpectedMove)
			{
				double emUpper = _chain.UnderlyingPrice + _chain.ExpectedMove;
				double emLower = _chain.UnderlyingPrice - _chain.ExpectedMove;
				drawLevel(emUpper, "EM+", _emRingPen, _emBrush);
				drawLevel(emLower, "EM−", _emRingPen, _emBrush);
			}

			// --- Time axis grid + labels ---
			for (int hr = 10; hr <= 16; hr++)
			{
				double frac = (hr - 9.5) / 6.5;
				double x = chartLeft + frac * chartW;
				if (x >= chartLeft && x <= chartRight)
				{
					dc.DrawLine(_gridPen, new Point(x, chartTop), new Point(x, chartBot));
					dc.DrawText(FtC(string.Format("{0}:00", hr), 14, _labelDim),
						new Point(x - 15, chartBot + 4));
				}
			}

			// --- Y axis grid lines (every 10 points) ---
			for (int pts = -((int)maxDist); pts <= (int)maxDist; pts += 10)
			{
				if (pts == 0) continue;
				double y = centerY - ((double)pts / maxDist) * (chartH / 2);
				if (y >= chartTop && y <= chartBot)
				{
					dc.DrawLine(_gridPen, new Point(chartLeft, y), new Point(chartRight, y));
				}
			}

			// --- ES trace dots ---
			if (_esBasisValid && _showEsTrace && _esTrace.Count > 0)
			{
				DateTime now = _renderNow;
				int visDots = VisibleTraceDots(now);
				int traceStep = visDots > 2000 ? 3 : (visDots > 1000 ? 2 : 1);
				for (int i = 0; i < _esTrace.Count; i++)
				{
					var tp = _esTrace[i];
					if (traceStep > 1 && (i % traceStep) != 0 && !tp.IsHedgeReversal) continue;
					double age = (now - tp.Time).TotalSeconds;
					if (!_fullSessionTrace && age > ES_TRACE_DECAY_SEC) continue;
					double fade = _fullSessionTrace ? 1.0 : (1.0 - age / ES_TRACE_DECAY_SEC);

					double frac = tp.SessionFraction;  // cached at recording time
					double x = chartLeft + frac * chartW;

					double dist = tp.SpxEquiv - _chain.OrbitCenter;
					double y = centerY - (dist / maxDist) * (chartH / 2);

					if (x < chartLeft || x > chartRight || y < chartTop || y > chartBot) continue;

					int colorIdx;
					if (tp.TerrainLabel == "FLIP ZONE") colorIdx = 3;
					else if (tp.NearWall) colorIdx = 2;
					else if (tp.InPositiveGamma) colorIdx = 0;
					else colorIdx = 1;

					int alphaIdx = Math.Max(0, Math.Min(TRACE_ALPHA_BANDS - 1,
						(int)(fade * (TRACE_ALPHA_BANDS - 1))));
					double hedgeNorm3 = _visibleHedgeMax > 0 ? Math.Pow(tp.HedgeDeltaChange / _visibleHedgeMax, 0.4) : 0;
					double sz = 2.0 + fade * (1.0 + hedgeNorm3 * 7.0);
					dc.DrawEllipse(_traceBands[colorIdx, alphaIdx], null, new Point(x, y), sz, sz);

					// Hedge reversal markers
					if (tp.IsHedgeReversal)
					{
						double cm = sz + 4;
						dc.DrawLine(_leaderPen, new Point(x - cm, y - cm), new Point(x + cm, y + cm));
						dc.DrawLine(_leaderPen, new Point(x - cm, y + cm), new Point(x + cm, y - cm));
						double flashAge = PresentationAge(_renderTicks, tp.ReversalTicks);
						if (flashAge < 5.0)
						{
							double flashAlpha = 1.0 - flashAge / 5.0;
							double flashR = sz + 4 + flashAge * 6;
							dc.DrawEllipse(null, FPA(255, 255, 255, (byte)(flashAlpha * 200), 2.0),
								new Point(x, y), flashR, flashR);
						}
					}
				}
			}

			// --- Current ES marker + leader-line callout ---
			if (_esBasisValid && _esPrice > 0)
			{
				double esFrac = _chain.GetSessionFraction(_renderNow);
				double ex = chartLeft + esFrac * chartW;
				double eDist = (_esPrice - _basis) - _chain.OrbitCenter;
				double ey = centerY - (eDist / maxDist) * (chartH / 2);

				dc.DrawEllipse(null, _esMarkerPen, new Point(ex, ey), 8, 8);
				dc.DrawEllipse(_esMarkerBrush, null, new Point(ex, ey), 3, 3);

				// Leader-line callout: ES label + structural context (anchored near ES dot)
				bool esCalloutAbove = ey > centerY + chartH * 0.15;
				double calloutW = 360;  // accommodates resistance line: "Resistance: X Δ/pt (Y ES)  ↑  SOLD ↓"
				double esLx;
				bool leaderGoesRight;
				if (ex + 55 + calloutW < w - 10)
				{ esLx = ex + 55; leaderGoesRight = true; }    // right of dot (preferred)
				else
				{ esLx = ex - calloutW - 15; leaderGoesRight = false; }  // left of dot (near right edge)
				if (esLx < 10) esLx = 10;  // floor
				double esLy = esCalloutAbove ? ey - 145 : ey + 20;
				if (esLy < chartTop + 5) esLy = chartTop + 5;
				if (esLy + 130 > chartBot) esLy = chartBot - 130;
				double leaderEndY = esLy + 14;
				double leaderStartX = leaderGoesRight ? ex + 8 : ex - 8;
				double leaderEndX = leaderGoesRight ? esLx - 2 : esLx + calloutW + 2;
				dc.DrawLine(_leaderPen, new Point(leaderStartX, ey - 4), new Point(leaderEndX, leaderEndY));
				dc.DrawText(FtC(string.Format("● ES {0:F2}", _esPrice), 14, _esMarkerBrush),
					new Point(esLx, esLy));

				// Structural distances
				double esLabelY = esLy + 18;
				if (_chain.HasCallWall)
				{
					dc.DrawText(FtC(string.Format("   ▲ CW {0}  {1:F0}pts",
						StrikeText(_chain.CallWallStrike), Math.Abs(_chain.DistToCallWall)), 14,
						Math.Abs(_chain.DistToCallWall) < PROXIMITY_ALERT_PTS ? _wallBrush : _callBrush),
						new Point(esLx, esLabelY)); esLabelY += 15;
				}
				if (_chain.HasPutWall)
				{
					dc.DrawText(FtC(string.Format("   ▼ PW {0}  {1:F0}pts",
						StrikeText(_chain.PutWallStrike), Math.Abs(_chain.DistToPutWall)), 14,
						Math.Abs(_chain.DistToPutWall) < PROXIMITY_ALERT_PTS ? _wallBrush : _putBrush),
						new Point(esLx, esLabelY)); esLabelY += 15;
				}
				if (_chain.HasGammaFlip)
				{
					double flipDist = Math.Abs(_chain.UnderlyingPrice - _chain.GammaFlipStrike);
					dc.DrawText(FtC(string.Format("   ◆ FLIP {0}  {1:F0}pts",
						StrikeText(_chain.GammaFlipStrike), flipDist), 14,
						flipDist < 15 ? _gammaFlipPen.Brush : _labelDim),
						new Point(esLx, esLabelY)); esLabelY += 15;
				}

				// Local vs Aggregate regime indicator
				double localGEX = 0;
				foreach (var s in _chain.AllStrikes)
				{
					if (Math.Abs(s.Strike - _chain.UnderlyingPrice) <= StrikeSpacing * 3)
						localGEX += s.GEX;
				}
				bool localPositive = localGEX >= 0;
				bool aggPositive = _chain.NetGEX >= 0;
				string localLabel = localPositive ? "+Γ" : "−Γ";
				string aggLabel = aggPositive ? "+Γ" : "−Γ";
				Brush localBr = localPositive ? _callBrush : _putBrush;

				if (localPositive != aggPositive)
				{
					dc.DrawText(FtC(string.Format("   Local: {0}  Agg: {1}", localLabel, aggLabel),
						14, _exhaustBrush), new Point(esLx, esLabelY));
				}
				else
				{
					dc.DrawText(FtC(string.Format("   Local: {0}  Agg: {1}", localLabel, aggLabel),
						14, localBr), new Point(esLx, esLabelY));
				}
				esLabelY += 15;

				// Escape velocity — only in +Γ with sufficient trace
				if (localPositive && _esTrace.Count >= 10)
				{
					var evRecent = _esTrace[_esTrace.Count - 1];
					var evOlder = _esTrace[Math.Max(0, _esTrace.Count - 40)];
					double evElapsed = (evRecent.Time - evOlder.Time).TotalMinutes;
					if (evElapsed > 0.1)
					{
						double currentVel = Math.Abs(evRecent.SpxEquiv - evOlder.SpxEquiv) / evElapsed;
						double localNorm = _chain.MaxAbsGEX > 0 ? localGEX / _chain.MaxAbsGEX : 0;

						double distToEdge = 999;
						double esSpxHere = _chain.UnderlyingPrice;
						if (_chain.GEXProfileStrikes != null)
						{
							for (int ei = 0; ei < _chain.GEXProfileStrikes.Length; ei++)
							{
								if (_chain.GEXProfileValues[ei] < 0)
								{
									double d = Math.Abs(_chain.GEXProfileStrikes[ei] - esSpxHere);
									if (d > 0.1 && d < distToEdge)
										distToEdge = d;
								}
							}
						}
						if (_chain.HasGammaFlip)
						{
							double flipD = Math.Abs(esSpxHere - _chain.GammaFlipStrike);
							if (flipD > 0.1 && flipD < distToEdge)
								distToEdge = flipD;
						}
						if (distToEdge > 100) distToEdge = 100;
						if (distToEdge < 1) distToEdge = 1;

						double escapeVel = Math.Sqrt(2.0 * localNorm * distToEdge);

						string evStatus; Brush evBrush;
						if (escapeVel > 0 && currentVel >= escapeVel)
						{ evStatus = "ESCAPING"; evBrush = _putBrush; }
						else if (escapeVel > 0 && currentVel >= escapeVel * 0.5)
						{ evStatus = "BUILDING"; evBrush = _exhaustBrush; }
						else
						{ evStatus = "CONTAINED"; evBrush = _callBrush; }

						dc.DrawText(FtC(string.Format("   Esc: {0:F1}/min  Now: {1:F1}  {2}",
							escapeVel, currentVel, evStatus), 14, evBrush),
							new Point(esLx, esLabelY));
						esLabelY += 15;
					}
				}

				// Resistance — structural friction density (cached text from MFP block)
				if (_cachedResistText != null && _esTrace.Count >= 3)
				{
					dc.DrawText(FtC(_cachedResistText, 14, _cachedResistBrush), new Point(esLx, esLabelY));
					double afterResistX2 = esLx + _cachedResistWidth + 4;
					if (_cachedResistArrow != "—")
					{
						dc.DrawText(FtC("  " + _cachedResistArrow, 14, _cachedResistArrowBrush), new Point(afterResistX2, esLabelY));
						afterResistX2 += 24;
					}
					if (_esTrace.Count > 0)
					{
						var lastTp2 = _esTrace[_esTrace.Count - 1];
						if (Math.Abs(lastTp2.HedgeDeltaSigned) > 1000)
						{
							bool sold2 = lastTp2.HedgeDeltaSigned > 0;
							string dirStr2 = sold2 ? "  SOLD ↓" : "  BOUGHT ↑";
							dc.DrawText(FtC(dirStr2, 14, sold2 ? _putBrush : _callBrush), new Point(afterResistX2, esLabelY));
						}
					}
					esLabelY += 15;
				}

				// MFP + Contrail summary (cached — recompute when trace grows)
				if (_esTrace.Count >= 20)
				{


					dc.DrawText(FtC(string.Format("   MFP: {0:F1}pts ({1})", _cachedMFP, _cachedMFPLabel),
						14, _cachedMFPBrush ?? _labelDim), new Point(esLx, esLabelY));
					esLabelY += 15;
					dc.DrawText(FtC("   " + _cachedContrailSummary, 14, _cachedContrailBrush ?? _labelDim),
						new Point(esLx, esLabelY));
					esLabelY += 15;
				}

				// Hedge reversal status (visible for 60 seconds after detection)
				if (_hedgeReversalLabel != null
					&& PresentationAge(_renderTicks, _hedgeReversalTicks) < 60)
				{
					dc.DrawText(FtC("   ⚡ " + _hedgeReversalLabel, 14, _hedgeReversalBrush ?? _labelBright),
						new Point(esLx, esLabelY));
				}

				// Horizontal crosshair
				dc.DrawLine(_leaderPen, new Point(chartLeft, ey), new Point(chartRight, ey));
			}

			// --- GEX nodes as markers at their strike distances ---
			if (Mode != ViewMode.Trace)
			{
				for (int i = 0; i < _chain.AllStrikes.Count; i++)
				{
					var s = _chain.AllStrikes[i];
					if (Mode == ViewMode.CallsOnly && !s.IsCall) continue;
					if (Mode == ViewMode.PutsOnly && s.IsCall) continue;
					double gexNorm = _chain.MaxAbsGEX > 0 ? Math.Abs(s.GEX) / _chain.MaxAbsGEX : 0;
					if (gexNorm < 0.2) continue;

					double dist = s.Strike - _chain.OrbitCenter;
					double y = centerY - (dist / maxDist) * (chartH / 2);
					if (y < chartTop || y > chartBot) continue;

					double sz = 3 + gexNorm * 8;
					int nci = (s.State != OptionsState.None && s.State != OptionsState.Balanced)
						? GetNodeColorIndex(s.State, true)
						: GetNodeColorIndex(OptionsState.None, s.GEX >= 0);
					int nai = Math.Max(0, Math.Min(NODE_ALPHA_BANDS - 1,
						(int)(gexNorm * (NODE_ALPHA_BANDS - 1))));

					// Draw at right edge as a vertical profile
					dc.DrawEllipse(_nodeBands[nci, nai], null,
						new Point(chartRight - 10, y), sz, sz);
					dc.DrawEllipse(null, _nodeOutlinePen,
						new Point(chartRight - 10, y), sz + 2, sz + 2);
				}
			}

			// --- Labels ---
			dc.DrawText(FtC("STRIP VIEW — Time vs Distance from ATM (U to toggle)", 14, _labelDim),
				new Point(chartLeft, 8));

			// ── STRUCTURAL READINESS on strip view ──
			if (!string.IsNullOrEmpty(_readinessLabel) && _readinessBrush != null)
			{
				var rdFt = FtC(_readinessLabel, 16, _readinessBrush);
				dc.DrawText(rdFt, new Point(chartLeft + chartW / 2 - rdFt.Width / 2, 8));
			}

			if (_showPanel) RenderStructuralPanel(dc, w, h);

			// --- Hover detection ---
			if (_mouseInCanvas && _mousePos.X >= chartLeft && _mousePos.X <= chartRight
				&& _mousePos.Y >= chartTop && _mousePos.Y <= chartBot)
			{
				// Convert mouse position to data coordinates
				double mouseFrac = (_mousePos.X - chartLeft) / chartW;
				double mouseDist = -((_mousePos.Y - centerY) / (chartH / 2)) * maxDist;
				double mouseStrike = _chain.OrbitCenter + mouseDist;

				// Check trace dot proximity
				bool traceHit = false;
				if (_esBasisValid && _showEsTrace && _esTrace.Count > 0)
				{
					DateTime trNow = _renderNow;
					double bestDist = 15;
					int bestIdx = -1;
					double bestTx = 0, bestTy = 0;
					for (int ti = _esTrace.Count - 1; ti >= 0; ti--)
					{
						var tp = _esTrace[ti];
						double age = (trNow - tp.Time).TotalSeconds;
						if (!_fullSessionTrace && age > ES_TRACE_DECAY_SEC) continue;
						double frac = tp.SessionFraction;  // cached at recording time
						double tx = chartLeft + frac * chartW;
						double tDist = tp.SpxEquiv - _chain.OrbitCenter;
						double ty = centerY - (tDist / maxDist) * (chartH / 2);
						double dx = _mousePos.X - tx, dy = _mousePos.Y - ty;
						double dSq = dx * dx + dy * dy;
						if (dSq < bestDist * bestDist) { bestDist = Math.Sqrt(dSq); bestIdx = ti; bestTx = tx; bestTy = ty; }
					}
					if (bestIdx >= 0)
					{
						traceHit = true;
						// Highlight the hovered dot
						dc.DrawEllipse(null, _highlightPen, new Point(bestTx, bestTy), 8, 8);
						var tp = _esTrace[bestIdx];
						double distFromATM = Math.Abs(tp.SpxEquiv - _chain.OrbitCenter);
						Brush terrBr = tp.TerrainLabel == "FLIP ZONE" ? _traceBands[3, TRACE_ALPHA_BANDS - 1]
							: tp.NearWall ? _traceBands[2, TRACE_ALPHA_BANDS - 1]
							: tp.InPositiveGamma ? _traceBands[0, TRACE_ALPHA_BANDS - 1] : _traceBands[1, TRACE_ALPHA_BANDS - 1];

						QueueHoverTooltip(430, 430, "trace:" + tp.Time.Ticks, tipDc =>
						{
							double ttX = 0, ttY = 0;
							double fty = ttY + 8;
							tipDc.DrawText(FtC("ES TRACE POINT", 14, _esMarkerBrush), new Point(ttX + 10, fty)); fty += 20;
							tipDc.DrawText(FtC(string.Format("Time: {0:HH:mm:ss}", TimeZoneInfo.ConvertTime(tp.Time, OptionsChainState.EasternTZ)), 14, _labelBright), new Point(ttX + 10, fty)); fty += 20;
							tipDc.DrawText(FtC(string.Format("{0} Price: {1:F2}",
								UseEsDisplay ? "ES" : "SPX",
								UseEsDisplay ? tp.Price : tp.SpxEquiv), 14, _labelBright), new Point(ttX + 10, fty)); fty += 20;
							tipDc.DrawText(FtC(string.Format("Distance: {0:F1} pts from session anchor",
								distFromATM), 15, _labelDim), new Point(ttX + 10, fty)); fty += 20;
							
							// Color explanation
							tipDc.DrawText(FtC("─── DOT COLOR ───", 14, _labelDim), new Point(ttX + 10, fty)); fty += 16;
							string cLine1, cLine2;
							if (tp.TerrainLabel == "FLIP ZONE")
							{ cLine1 = "GOLD — At regime boundary. The flip level"; cLine2 = "where physics switch from friction to vacuum."; }
							else if (tp.NearWall)
							{ cLine1 = "RED — At wall proximity. Maximum structural"; cLine2 = "friction. Wall's friction zone was active."; }
							else if (tp.InPositiveGamma)
							{ cLine1 = "GREEN — In +Γ dampening zone. Dealers"; cLine2 = "opposing moves. Pullbacks caught here."; }
							else
							{ cLine1 = "PURPLE — In −Γ amplification zone. Dealers"; cLine2 = "extending moves. Pullbacks fail here."; }
							tipDc.DrawText(FtC(cLine1, 14, terrBr), new Point(ttX + 10, fty)); fty += 14;
							tipDc.DrawText(FtC(cLine2, 14, terrBr), new Point(ttX + 10, fty)); fty += 16;
							
							// Layered context — secondary structural features
							if (tp.TerrainLabel == "FLIP ZONE" && tp.NearWall)
							{
								tipDc.DrawText(FtC("+ WALL nearby — flip rejection has structural backing.", 14, _wallBrush),
									new Point(ttX + 10, fty)); fty += 16;
							}
							else if (tp.NearWall && tp.InPositiveGamma && tp.TerrainLabel != "FLIP ZONE")
							{
								tipDc.DrawText(FtC("+ Dampening active — wall friction reinforced by +Γ.", 14, _callBrush),
									new Point(ttX + 10, fty)); fty += 16;
							}
							
							// Size explanation
							tipDc.DrawText(FtC("─── DOT SIZE ───", 14, _labelDim), new Point(ttX + 10, fty)); fty += 16;
							double ttHedgeNorm2 = _visibleHedgeMax > 0 ? Math.Pow(tp.HedgeDeltaChange / _visibleHedgeMax, 0.4) : 0;
							string deltaStr2 = tp.HedgeDeltaChange >= 1e6 ? string.Format("{0:F1}M", tp.HedgeDeltaChange / 1e6)
								: tp.HedgeDeltaChange >= 1e3 ? string.Format("{0:F0}K", tp.HedgeDeltaChange / 1e3)
								: string.Format("{0:F0}", tp.HedgeDeltaChange);
							Brush szBr2 = ttHedgeNorm2 > 0.5 ? _wallBrush : _labelDim;
							string sLine1 = ttHedgeNorm2 > 0.7
								? string.Format("LARGE — ΔDealer {0} ({1:P0} of visible peak).", deltaStr2, ttHedgeNorm2)
								: ttHedgeNorm2 > 0.3
								? string.Format("MEDIUM — ΔDealer {0} ({1:P0} of visible peak).", deltaStr2, ttHedgeNorm2)
								: string.Format("SMALL — ΔDealer {0} ({1:P0} of visible peak).", deltaStr2, ttHedgeNorm2);
							tipDc.DrawText(FtC(sLine1, 14, szBr2), new Point(ttX + 10, fty)); fty += 18;
							
							// Hedge direction
							tipDc.DrawText(FtC("─── HEDGE DIRECTION ───", 14, _labelDim), new Point(ttX + 10, fty)); fty += 16;
							if (Math.Abs(tp.HedgeDeltaSigned) < 1)
							{
								tipDc.DrawText(FtC("No hedge adjustment at this tick.", 14, _labelDim), new Point(ttX + 10, fty)); fty += 18;
							}
							else
							{
								bool dealersSold2 = tp.HedgeDeltaSigned > 0;
								string dirLabel2 = dealersSold2
									? string.Format("Hedge flow: SOLD {0} Δ (↓ pressure on ES).", deltaStr2)
									: string.Format("Hedge flow: BOUGHT {0} Δ (↑ pressure on ES).", deltaStr2);
								tipDc.DrawText(FtC(dirLabel2, 14, dealersSold2 ? _putBrush : _callBrush), new Point(ttX + 10, fty)); fty += 18;
							}
							
							// Hedge efficiency
							tipDc.DrawText(FtC("─── HEDGE EFFICIENCY ───", 14, _labelDim), new Point(ttX + 10, fty)); fty += 16;
							double absPriceChg2 = Math.Abs(tp.PriceChangePts);
							if (absPriceChg2 < 0.01 || tp.HedgeDeltaChange < 1)
							{
								tipDc.DrawText(FtC("Insufficient movement for measurement.", 14, _labelDim), new Point(ttX + 10, fty)); fty += 18;
							}
							else
							{
								double efficiency2 = tp.HedgeDeltaChange / absPriceChg2;
								string effStr2 = efficiency2 >= 1e6 ? string.Format("{0:F1}M", efficiency2 / 1e6)
									: efficiency2 >= 1e3 ? string.Format("{0:F0}K", efficiency2 / 1e3)
									: string.Format("{0:F0}", efficiency2);
								tipDc.DrawText(FtC(string.Format("ΔPrice: {0:+0.00;-0.00}pts | Resistance: {1} Δ/pt", tp.PriceChangePts, effStr2),
									14, _labelBright), new Point(ttX + 10, fty)); fty += 18;
							
								// Model accuracy: realized hedge vs implied from nearest strike GEX
								double nearGEX2 = 0; double nearSDist2 = double.MaxValue;
								for (int gi = 0; gi < _chain.AllStrikes.Count; gi++)
								{
									double gd = Math.Abs(_chain.AllStrikes[gi].Strike - tp.SpxEquiv);
									if (gd < nearSDist2) { nearSDist2 = gd; nearGEX2 = Math.Abs(_chain.AllStrikes[gi].GEX); }
								}
								double impliedH2 = nearGEX2 * absPriceChg2;
								if (impliedH2 > 100 && tp.HedgeDeltaChange > 100)
								{
									double mGap2 = tp.HedgeDeltaChange / impliedH2;
									string gapStr2 = mGap2 >= 1.0
										? string.Format("Model vs current GEX: {0:F1}× (realized > implied)", mGap2)
										: string.Format("Model vs current GEX: {0:F1}× (realized < implied)", mGap2);
									Brush gapBr2 = (mGap2 >= 0.8 && mGap2 <= 1.3) ? _labelBright
										: mGap2 > 1.3 ? _resistCyanBrush : _resistMagentaBrush;
									tipDc.DrawText(FtC(gapStr2, 14, gapBr2), new Point(ttX + 10, fty)); fty += 18;
								}
							}
							
							// Hedge force decomposition — gamma vs non-gamma
							tipDc.DrawText(FtC("─── HEDGE FORCES ───", 14, _labelDim), new Point(ttX + 10, fty)); fty += 16;
							if (tp.HedgeDeltaChange < 100)
							{
								tipDc.DrawText(FtC("Insufficient magnitude for decomposition.", 14, _labelDim), new Point(ttX + 10, fty)); fty += 18;
							}
							else
							{
								double nonGamma2 = tp.HedgeDeltaSigned - tp.GammaContrib;
								string gStr2 = FormatSignedKM(tp.GammaContrib);
								string ngStr2 = FormatSignedKM(nonGamma2);
								double absG2 = Math.Abs(tp.GammaContrib), absNG2 = Math.Abs(nonGamma2);
								double larger2 = Math.Max(absG2, absNG2), smaller2 = Math.Min(absG2, absNG2);
								string forceLine2; Brush forceBrush2;
								if (larger2 > 0 && smaller2 / larger2 >= 0.4)
								{ forceLine2 = "Combined — price AND IV driving together"; forceBrush2 = _exhaustBrush; }
								else if (absG2 >= absNG2)
								{ forceLine2 = "Price-driven event"; forceBrush2 = _esMarkerBrush; }
								else
								{ forceLine2 = "IV-driven event — structural map may have shifted"; forceBrush2 = _putBrush; }
								tipDc.DrawText(FtC(string.Format("Γ: {0}   Non-Γ: {1}", gStr2, ngStr2),
									14, _labelBright), new Point(ttX + 10, fty)); fty += 14;
								tipDc.DrawText(FtC(forceLine2, 14, forceBrush2), new Point(ttX + 10, fty)); fty += 18;
							}
							
							// Trading context
							string tradeCtx2 = tp.NearWall
								? (tp.InPositiveGamma ? "Wall bounce likely — fade the approach" : "Wall acceleration — trade toward wall")
								: (tp.InPositiveGamma ? "Dampened space — mean reversion works" : "Vacuum — trend continuation works");
							tipDc.DrawText(FtC(tradeCtx2, 14, _labelBright), new Point(ttX + 10, fty));
						});
					}
				}

				// ── GEX node hover (same contextual info as orbit view) ──
				bool nodeHit = false;
				if (!traceHit && Mode != ViewMode.Trace)
				{
					double minNodeDist = double.MaxValue; StrikeData nearest = null;
					double nearestNx = 0, nearestNy = 0;
					for (int ni = 0; ni < _chain.AllStrikes.Count; ni++)
					{
						var s = _chain.AllStrikes[ni];
						if (Mode == ViewMode.CallsOnly && !s.IsCall) continue;
						if (Mode == ViewMode.PutsOnly && s.IsCall) continue;
						double gexNorm = _chain.MaxAbsGEX > 0 ? Math.Abs(s.GEX) / _chain.MaxAbsGEX : 0;
						if (gexNorm < 0.2) continue;
						double dist = s.Strike - _chain.OrbitCenter;
						double ny = centerY - (dist / maxDist) * (chartH / 2);
						if (ny < chartTop || ny > chartBot) continue;
						double nx = chartRight - 10;
						double dx = _mousePos.X - nx, dy = _mousePos.Y - ny;
						double d = Math.Sqrt(dx * dx + dy * dy);
						if (d < minNodeDist) { minNodeDist = d; nearest = s; nearestNx = nx; nearestNy = ny; }
					}

					if (nearest != null && minNodeDist < 30)
					{
						nodeHit = true;
						QueueHoverTooltip(440, 410, "node:" + nearest.Strike.ToString("R", CultureInfo.InvariantCulture) + (nearest.IsCall ? "C" : "P"), tipDc =>
						{
							double hpx = 0, hpy = 0;
							double tx = hpx + 10, ty = hpy + 8;
							
							Brush cpBr = nearest.IsCall ? _callBrush : _putBrush;
							tipDc.DrawText(FtC(string.Format("{0} {1}", nearest.IsCall ? "CALL" : "PUT", StrikeText(nearest.Strike)), 15, cpBr), new Point(tx, ty)); ty += 20;
							tipDc.DrawText(FtC("State: " + nearest.State.ToString().ToUpper(), 15, GetStateBrush(nearest.State)), new Point(tx, ty)); ty += 20;
							tipDc.DrawText(FtC(string.Format("Δ:{0:F4}  Γ:{1:F6}  Θ:{2:F4}  V:{3:F4}", nearest.Delta, nearest.Gamma, nearest.Theta, nearest.Vega), 14, _labelBright), new Point(tx, ty)); ty += 18;
							tipDc.DrawText(FtC(StrikeIVText(nearest), 14, _labelBright), new Point(tx, ty)); ty += 18;
							tipDc.DrawText(FtC(string.Format("GEX:{0:+#,##0;-#,##0} ({1:P1})", nearest.GEX, _chain.MaxAbsGEX > 0 ? Math.Abs(nearest.GEX) / _chain.MaxAbsGEX : 0), 14, nearest.GEX >= 0 ? _gexPosBrush : _gexNegBrush), new Point(tx, ty)); ty += 18;
							tipDc.DrawText(FtC(StrikeActivityText(nearest), 14, _labelDim), new Point(tx, ty)); ty += 18;
							tipDc.DrawText(FtC(string.Format("Mark:{0:F2}  Bid:{1:F2}  Ask:{2:F2}", nearest.Mark, nearest.Bid, nearest.Ask), 14, _labelDim), new Point(tx, ty)); ty += 18;
							tipDc.DrawText(FtC(string.Format("Moneyness:{0:P2}  {1:+0;-0} from ATM", nearest.Moneyness, (nearest.Strike - _chain.ATMStrike) / StrikeSpacing), 14, _labelDim), new Point(tx, ty)); ty += 18;
							string flipDist = _chain.HasGammaFlip
								? string.Format("→Flip:{0:+0;-0}", (nearest.Strike - _chain.GammaFlipStrike) / StrikeSpacing)
								: "→Flip:—";
							tipDc.DrawText(FtC(flipDist + (_chain.HasMaxPain ? string.Format("  →MP:{0:+0;-0}", (nearest.Strike - _chain.MaxPainStrike) / StrikeSpacing) : "  →MP:—"), 14, _labelDim), new Point(tx, ty)); ty += 22;
							
							tipDc.DrawText(FtC("─── STRUCTURAL PHYSICS ───", 14, _labelDim), new Point(tx, ty)); ty += 16;
							bool isPositiveGEX = nearest.GEX >= 0;
							string forceLine1 = isPositiveGEX
								? "REPELS — Positive GEX. Dealers sell rallies,"
								: "PULLS — Negative GEX. Dealers sell dips,";
							string forceLine2 = isPositiveGEX
								? "buy dips near this strike. Dampening nearby."
								: "buy rallies near this strike. Amplifying nearby.";
							tipDc.DrawText(FtC(forceLine1, 14, isPositiveGEX ? _callBrush : _putBrush), new Point(tx, ty)); ty += 14;
							tipDc.DrawText(FtC(forceLine2, 14, isPositiveGEX ? _callBrush : _putBrush), new Point(tx, ty)); ty += 16;
							
							string strengthLine; Brush strengthBr;
							switch (nearest.State)
							{
								case OptionsState.Wall: strengthLine = "WALL — Maximum structural force. Dominant level."; strengthBr = GetStateBrush(nearest.State); break;
								case OptionsState.Decay: strengthLine = "DECAYING — Force weakening through session."; strengthBr = GetStateBrush(nearest.State); break;
								case OptionsState.Sweep: strengthLine = "SWEEP — Active repositioning. Force may shift."; strengthBr = GetStateBrush(nearest.State); break;
								case OptionsState.Accumulation: strengthLine = "ACCUMULATING — Force building. Watch for upgrade."; strengthBr = GetStateBrush(nearest.State); break;
								case OptionsState.Distribution: strengthLine = "DISTRIBUTING — Force unwinding. Weakening."; strengthBr = GetStateBrush(nearest.State); break;
								case OptionsState.Pinning: strengthLine = "PINNING — Gravitational pull increasing with decay."; strengthBr = GetStateBrush(nearest.State); break;
								case OptionsState.Exhaust: strengthLine = "EXHAUSTED — IV extreme. Force may snap or collapse."; strengthBr = GetStateBrush(nearest.State); break;
								default: strengthLine = "BALANCED — Mild structural influence."; strengthBr = _labelDim; break;
							}
							tipDc.DrawText(FtC(strengthLine, 14, strengthBr), new Point(tx, ty)); ty += 16;
							
							double distToStrike = Math.Abs(_chain.UnderlyingPrice - nearest.Strike);
							string approachLine = distToStrike < StrikeSpacing * 2
								? (isPositiveGEX ? "ES is NEAR — friction active NOW." : "ES is NEAR — acceleration active NOW.")
								: distToStrike < StrikeSpacing * 5
								? (isPositiveGEX ? "ES approaching — friction will engage." : "ES approaching — acceleration will engage.")
								: (isPositiveGEX ? "ES is far — dormant until approach." : "ES is far — dormant until approach.");
							tipDc.DrawText(FtC(approachLine, 14, _labelBright), new Point(tx, ty));
						});
						dc.DrawEllipse(null, _highlightPen, new Point(nearestNx, nearestNy), 10, 10);
					}
				}

				// Fallback: structural level proximity + crosshair
				if (!traceHit && !nodeHit)
				{
					// Vertical crosshair line at mouse X
					dc.DrawLine(_leaderPen, new Point(_mousePos.X, chartTop), new Point(_mousePos.X, chartBot));

					// Show price level at mouse Y
					QueueHoverTooltip(310, 100, "strip-context", tipDc =>
					{
						double ttX = 0, ttY = 0;
						double fty = ttY + 8;
						
						tipDc.DrawText(FtC(string.Format("{0}: {1}", UseEsDisplay ? "ES" : "SPX",
							StrikeText(mouseStrike)), 14, _labelBright), new Point(ttX + 10, fty)); fty += 20;
						tipDc.DrawText(FtC(string.Format("{0:+0.0;-0.0} pts from ATM", mouseDist), 14, _labelDim), new Point(ttX + 10, fty)); fty += 20;
						
						string regime = _chain.HasGammaFlip
							? (mouseStrike > _chain.GammaFlipStrike ? "+Γ DAMPENING" : "−Γ AMPLIFYING")
							: (_chain.NetGEX > 0 ? "+Γ DAMPENING" : "−Γ AMPLIFYING");
						Brush regBr = regime.Contains("+") ? _callBrush : _putBrush;
						tipDc.DrawText(FtC(string.Format("Regime: {0}", regime), 14, regBr), new Point(ttX + 10, fty)); fty += 20;
						
						// Nearest level
						string nearLevel = "—";
						Brush nearBr = _labelDim;
						double nearDist = double.MaxValue;
						if (_chain.HasCallWall && Math.Abs(mouseStrike - _chain.CallWallStrike) < nearDist)
						{ nearDist = Math.Abs(mouseStrike - _chain.CallWallStrike); nearLevel = "Call Wall"; nearBr = _callBrush; }
						if (_chain.HasPutWall && Math.Abs(mouseStrike - _chain.PutWallStrike) < nearDist)
						{ nearDist = Math.Abs(mouseStrike - _chain.PutWallStrike); nearLevel = "Put Wall"; nearBr = _putBrush; }
						if (_chain.HasGammaFlip && Math.Abs(mouseStrike - _chain.GammaFlipStrike) < nearDist)
						{ nearDist = Math.Abs(mouseStrike - _chain.GammaFlipStrike); nearLevel = "Gamma Flip"; nearBr = _gammaFlipPen.Brush; }
						tipDc.DrawText(FtC(nearDist < double.MaxValue
							? string.Format("Nearest: {0} ({1:F0} pts)", nearLevel, nearDist)
							: "Nearest: —", 16, nearBr), new Point(ttX + 10, fty));
					});
				}
			}

			// ── STRUCTURAL WEATHER REPORT OVERLAY (shared with orbit view) ──
			if (!string.IsNullOrEmpty(_weatherLine1) && _weatherTicks != 0)
			{
				double weatherAge = PresentationAge(_renderTicks, _weatherTicks);
				if (weatherAge < 60.0)
				{
					double fadeAlpha = weatherAge < 50 ? 1.0 : (1.0 - (weatherAge - 50) / 10.0);
					int wIdx = Math.Min(15, (int)(fadeAlpha * 15));
					Brush wBr = _weatherTextBrushes[wIdx];
					Brush wBg = _weatherBgBrushes[wIdx];
					var wt1 = FtC(_weatherLine1, 16, wBr);
					var wt2 = FtC(_weatherLine2, 16, wBr);
					double wtW = Math.Min(w - 20, Math.Max(wt1.Width, wt2.Width) + 32);
					double wtH = 56;
					double wtX = (w - wtW) / 2;
					double wtY = h * 0.12;
					dc.DrawRoundedRectangle(wBg, null, new Rect(wtX, wtY, wtW, wtH), 6, 6);
					dc.DrawText(wt1, new Point(wtX + 16, wtY + 8));
					dc.DrawText(wt2, new Point(wtX + 16, wtY + 30));
				}
			}

			// --- Right-side panels (full — same as orbit view) ---
			// Structural panel was drawn before hover overlays.

			// ── REGIME BAR — thin 5px strip at bottom of window ──
			if (_regimeBarBrush != null)
				dc.DrawRectangle(_regimeBarBrush, null, new Rect(0, h - 5, w, 5));
		}

		#endregion


		/// <summary>Shared structural panel — rendered by orbit and strip views.</summary>
		private void RenderStructuralPanel(DrawingContext dc, double w, double h)
		{
			_panelRect = new Rect(Math.Max(0, w - 410), 4, Math.Min(400, Math.Max(0, w - 12)), Math.Max(0, h - 8));
			_panelScrollOffset = Math.Max(0, Math.Min(_panelScrollOffset, Math.Max(0, _panelContentHeight - _panelRect.Height)));
			dc.PushClip(new RectangleGeometry(_panelRect));
			dc.PushTransform(new TranslateTransform(0, -_panelScrollOffset));
			try { RenderStructuralPanelContent(dc, w); }
			finally { dc.Pop(); dc.Pop(); }
		}

		private void RenderStructuralPanelContent(DrawingContext dc, double w)
		{
			_eventLogRect = default(Rect);  // reset — only set if event log actually renders
			double panelW = 400, spx = w - panelW - 6, spy = 8;
			double panelX = spx - 4;  // panel rect left edge
			double valX = spx + panelW - 12;  // right-align point (12px from right edge)

			// ── STRUCTURAL OVERVIEW ──
			dc.DrawRoundedRectangle(_hoverBg, null, new Rect(panelX, spy - 4, panelW, 840), 4, 4);
			spx += 8; // internal left padding
			dc.DrawText(_plStructOverview, new Point(spx, spy)); spy += 26;

			// ── STRUCTURE GROUP ──
			// Tilt
			{
				dc.DrawText(_plTilt, new Point(spx, spy));
				string tiltVal = _chain.StructuralTilt > 0.15 ? "BULLISH" :
					(_chain.StructuralTilt < -0.15 ? "BEARISH" : "NEUTRAL");
				Brush tiltBr = _chain.StructuralTilt > 0.15 ? _callBrush :
					(_chain.StructuralTilt < -0.15 ? _putBrush : _labelDim);
				// Divergence flash — pulse amber when tilt disagrees with price direction
				if (_divergenceActive && _divergenceFlashUtc != default(DateTime))
				{
					double flashAge = (_renderUtcNow - _divergenceFlashUtc).TotalSeconds % 2.0;  // 2s cycle
					int flashIdx = (int)(Math.Abs(Math.Sin(flashAge * Math.PI)) * 7);
					tiltBr = _divergenceFlashBrushes[Math.Min(flashIdx, 7)];
					tiltVal += " ⚡";
				}
				var tv = FtC(tiltVal, 16, tiltBr);
				dc.DrawText(tv, new Point(valX - tv.Width, spy)); spy += 20;
				dc.DrawText(FtC(string.Format("({0:+0%;-0%}) {1}", _chain.StructuralTilt, _chain.TiltReason ?? ""), 15, _labelDim), new Point(spx + 16, spy)); spy += 18;
			}

			// Call Wall
			{
				dc.DrawText(_plCallWall, new Point(spx, spy));
				string cwVal = _chain.HasCallWall
					? string.Format("+{0:F1} pts / {1} {2}", Math.Abs(_chain.DistToCallWall), StrikeText(_chain.CallWallStrike), _cwMigrationLabel)
					: "—";
				int cwSize = (_chain.HasCallWall && _chain.NearestWallIsCall) ? 18 : 16;
				DrawValFit(dc, cwVal, cwSize, _chain.HasCallWall ? _callBrush : _labelDim, _plCallWall, spx, valX, spy); spy += 20;
			}

			// Put Wall
			{
				dc.DrawText(_plPutWall, new Point(spx, spy));
				string pwVal = _chain.HasPutWall
					? string.Format("-{0:F1} pts / {1} {2}", Math.Abs(_chain.DistToPutWall), StrikeText(_chain.PutWallStrike), _pwMigrationLabel)
					: "—";
				int pwSize = (_chain.HasPutWall && !_chain.NearestWallIsCall) ? 18 : 16;
				DrawValFit(dc, pwVal, pwSize, _chain.HasPutWall ? _putBrush : _labelDim, _plPutWall, spx, valX, spy); spy += 20;
			}

			// Flip
			{
				dc.DrawText(_plFlip, new Point(spx, spy));
				string gfVal = _chain.HasGammaFlip
					? string.Format("{0} (×{1}) {2}", StrikeText(_chain.GammaFlipStrike), _flipCrossCount, _chain.PriceAboveFlip ? "ABOVE" : "BELOW")
					: "—";
				Brush gfBr = _chain.HasGammaFlip ? _gammaFlipPen.Brush : _labelDim;
				DrawValFit(dc, gfVal, 16, gfBr, _plFlip, spx, valX, spy); spy += 20;
			}

			// Max Pain
			{
				dc.DrawText(_plMaxPain, new Point(spx, spy));
				var mv = FtC(_chain.HasMaxPain ? StrikeText(_chain.MaxPainStrike) : "—", 16, _chain.HasMaxPain ? _maxPainPen.Brush : _labelDim);
				dc.DrawText(mv, new Point(valX - mv.Width, spy)); spy += 20;
			}

			spy += 12; // gap between groups

			// ── DYNAMICS GROUP ──
			// Expected Move
			{
				dc.DrawText(_plEM, new Point(spx, spy));
				string emVal = _chain.HasExpectedMove
					? string.Format("±{0:0.0#######} pts ({1:P2})", _chain.ExpectedMove,
						_chain.UnderlyingPrice > 0 ? _chain.ExpectedMove / _chain.UnderlyingPrice : 0)
					: "—";
				DrawValFit(dc, emVal, 16, _chain.HasExpectedMove ? _emBrush : _labelDim, _plEM, spx, valX, spy); spy += 20;
			}

			// Regime
			{
				dc.DrawText(_plRegime, new Point(spx, spy));
				string regVal = _chain.HasGammaFlip
					? (_chain.PriceAboveFlip ? "POSITIVE" : "NEGATIVE")
					: "—";
				Brush regBr = _chain.HasGammaFlip
					? (_chain.PriceAboveFlip ? _callBrush : _putBrush) : _labelDim;
				DrawValFit(dc, regVal, 18, regBr, _plRegime, spx, valX, spy); spy += 20;
			}

			// Dealer
			{
				dc.DrawText(_plDealer, new Point(spx, spy));
				string dpVal = _chain.DealerNetDelta > 0 ? "SELL PRESSURE" :
					(_chain.DealerNetDelta < 0 ? "BUY PRESSURE" : "NEUTRAL");
				Brush dpBr = _chain.DealerNetDelta > 0 ? _putBrush :
					(_chain.DealerNetDelta < 0 ? _callBrush : _labelDim);
				DrawValFit(dc, dpVal, 16, dpBr, _plDealer, spx, valX, spy); spy += 18;
				dc.DrawText(FtC(string.Format("Δ {0:+#,##0;-#,##0}", _chain.DealerNetDelta), 15, _labelDim), new Point(spx + 16, spy)); spy += 18;
			}

			spy += 12; // gap before wall flow

			// ── WALL FLOW — elevated focal section ──
			{
				var wfLabel = FtC("WALL FLOW", 18, _labelBright);
				dc.DrawText(wfLabel, new Point(spx, spy));
				Brush flowBr = _wallFlowBrush ?? _labelDim;
				DrawValFit(dc, string.Format("{0:F0}  {1}", _wallFlowNorm * 100, _wallFlowLabel), 18, flowBr, wfLabel, spx, valX, spy); spy += 24;
				// Full-width bar, 12px tall (within padded content area)
				double flowBarW = valX - spx, flowBarX = spx;
				dc.DrawRectangle(_meterBgBrush, null, new Rect(flowBarX, spy, flowBarW, 12));
				dc.DrawRectangle(flowBr, null, new Rect(flowBarX, spy, flowBarW * _wallFlowNorm, 12));
				spy += 18;
				dc.DrawText(FtC(_wallFlowContext, 16, _labelDim), new Point(spx + 16, spy)); spy += 20;
			}

			spy += 12; // gap after wall flow

			// ── STRUCTURAL RESPONSE — wall test analytics ──
			{
				dc.DrawText(FtC("STRUCTURAL RESPONSE", 16, _labelDim), new Point(spx, spy)); spy += 20;

				// Elasticity
				dc.DrawText(FtC("Elasticity", 15, _labelDim), new Point(spx + 8, spy));
				string elVal = _cachedWallElasticity > 0
					? string.Format("{0:F1} pts ({1})", _cachedWallElasticity, _cachedElasticityLabel)
					: "—";
				var ev = FtC(elVal, 15, _cachedElasticityBrush ?? _labelDim);
				dc.DrawText(ev, new Point(valX - ev.Width, spy)); spy += 18;

				// GEX Change
				dc.DrawText(FtC("GEX Change", 15, _labelDim), new Point(spx + 8, spy));
				string depVal = _inWallTest || _cachedWallElasticity > 0
					? string.Format("{0:+0%;-0%} since test", _cachedWallGexChange)
					: "—";
				Brush depBr = Math.Abs(_cachedWallGexChange) > 0.10 ? _resistMagentaBrush : _labelDim;
				var dv = FtC(depVal, 15, depBr);
				dc.DrawText(dv, new Point(valX - dv.Width, spy)); spy += 18;

				// Momentum
				dc.DrawText(FtC("Momentum", 15, _labelDim), new Point(spx + 8, spy));
				var mv = FtC(_cachedMomentumLabel, 15, _cachedMomentumBrush ?? _labelDim);
				dc.DrawText(mv, new Point(valX - mv.Width, spy)); spy += 18;

				// Response time
				dc.DrawText(FtC("Response", 15, _labelDim), new Point(spx + 8, spy));
				string respVal = _cachedTimeToRespond > 0
					? string.Format("{0} dots ({1})", _cachedTimeToRespond, _cachedResponseLabel)
					: (_cachedResponseLabel == "NO RESPONSE" ? _cachedResponseLabel : "—");
				var rv = FtC(respVal, 15, _cachedResponseBrush ?? _labelDim);
				dc.DrawText(rv, new Point(valX - rv.Width, spy)); spy += 18;
			}

			spy += 12; // gap before dealer drift

			// ── DEALER DRIFT — ambient Greek wind ──
			{
				dc.DrawText(_plDealerDrift, new Point(spx, spy));
				double absDrift = Math.Abs(_dealerDriftPerHour);
				string magStr = absDrift >= 1000000 ? string.Format("{0:F1}M", absDrift / 1000000)
					: absDrift >= 1000 ? string.Format("{0:F0}K", absDrift / 1000)
					: string.Format("{0:F0}", absDrift);
				string driftVal = string.Format("{0}  {1}{2}", magStr, _dealerDriftLabel, string.IsNullOrEmpty(_driftTrendArrow) ? "" : " " + _driftTrendArrow);
				Brush dBr = _dealerDriftBrush ?? _labelDim;
				DrawValFit(dc, driftVal, 16, dBr, _plDealerDrift, spx, valX, spy); spy += 20;
			}

			// ── FLOW DECOMPOSITION — three forces driving the Greek Wind ──
			{
				dc.DrawText(_plGammaFlow, new Point(spx, spy));
				{
					double absF = Math.Abs(_gammaFlowDollars);
					string ds = absF >= 1e9 ? string.Format("${0:F1}B/hr", absF / 1e9) : absF >= 1e6 ? string.Format("${0:F0}M/hr", absF / 1e6) : absF >= 1e3 ? string.Format("${0:F0}K/hr", absF / 1e3) : string.Format("${0:F0}/hr", absF);
					string dr = _gammaFlowDollars > 0 ? "BUYING ↑" : (_gammaFlowDollars < 0 ? "SELLING ↓" : "FLAT ◆");
					Brush fb = _gammaFlowDollars > 1e5 ? _callBrush : (_gammaFlowDollars < -1e5 ? _putBrush : _labelDim);
					DrawValFit(dc, string.Format("{0}  {1}", ds, dr), 15, fb, _plGammaFlow, spx, valX, spy); spy += 18;
				}

				dc.DrawText(_plVannaFlow, new Point(spx, spy));
				{
					double absF = Math.Abs(_vannaFlowDollars);
					string ds = absF >= 1e9 ? string.Format("${0:F1}B/hr", absF / 1e9) : absF >= 1e6 ? string.Format("${0:F0}M/hr", absF / 1e6) : absF >= 1e3 ? string.Format("${0:F0}K/hr", absF / 1e3) : string.Format("${0:F0}/hr", absF);
					string dr = _vannaFlowDollars > 0 ? "BUYING ↑" : (_vannaFlowDollars < 0 ? "SELLING ↓" : "FLAT ◆");
					Brush fb = _vannaFlowDollars > 1e5 ? _callBrush : (_vannaFlowDollars < -1e5 ? _putBrush : _labelDim);
					DrawValFit(dc, string.Format("{0}  {1}", ds, dr), 15, fb, _plVannaFlow, spx, valX, spy); spy += 18;
				}

				dc.DrawText(_plCharmFlow, new Point(spx, spy));
				{
					double absF = Math.Abs(_charmFlowDollars);
					string ds = absF >= 1e9 ? string.Format("${0:F1}B/hr", absF / 1e9) : absF >= 1e6 ? string.Format("${0:F0}M/hr", absF / 1e6) : absF >= 1e3 ? string.Format("${0:F0}K/hr", absF / 1e3) : string.Format("${0:F0}/hr", absF);
					string dr = _charmFlowDollars > 0 ? "BUYING ↑" : (_charmFlowDollars < 0 ? "SELLING ↓" : "FLAT ◆");
					Brush fb = _charmFlowDollars > 1e5 ? _callBrush : (_charmFlowDollars < -1e5 ? _putBrush : _labelDim);
					DrawValFit(dc, string.Format("{0}  {1}", ds, dr), 15, fb, _plCharmFlow, spx, valX, spy); spy += 18;
				}
			}

			// ── CHARM PULL — time-driven delta gravitational center ──
			{
				dc.DrawText(_plCharmPull, new Point(spx, spy));
				if (_chain.HasCharmZero && _chain.RthMinutesRemaining > 1)
				{
					double charmDist = _chain.UnderlyingPrice - _chain.CharmZeroStrike;
					string dir = charmDist > 0 ? "↓" : (charmDist < 0 ? "↑" : "◆");
					// NetCharmFlow is in Δ/trading-year; convert to Δ/hour for operational display
					double flowPerHour = Math.Abs(_chain.NetCharmFlow) / 1638.0;  // 252 days × 6.5 hrs
					string flowStr = flowPerHour >= 1000000 ? string.Format("{0:F1}M", flowPerHour / 1000000)
						: flowPerHour >= 1000 ? string.Format("{0:F0}K", flowPerHour / 1000)
						: string.Format("{0:F0}", flowPerHour);
					string charmVal = string.Format("{0} {1}  {2} Δ/hr", StrikeText(_chain.CharmZeroStrike), dir, flowStr);
					Brush cBr = charmDist > 0.5 ? _putBrush : (charmDist < -0.5 ? _callBrush : _labelDim);
					DrawValFit(dc, charmVal, 16, cBr, _plCharmPull, spx, valX, spy);
				}
				else
				{
					var cv = FtC("—", 16, _labelDim);
					dc.DrawText(cv, new Point(valX - cv.Width, spy));
				}
				spy += 20;
			}

			// ── VANNA EXPOSURE — dealer delta sensitivity to IV changes ──
			{
				dc.DrawText(_plVannaExp, new Point(spx, spy));
				if (_chain.AllStrikes.Count > 10 && _chain.MaxAbsGEX > 0)
				{
					double absVex = Math.Abs(_chain.NetVEX);
					string vexStr = absVex >= 1e9 ? string.Format("${0:F1}B", absVex / 1e9)
						: absVex >= 1e6 ? string.Format("${0:F0}M", absVex / 1e6)
						: absVex >= 1e3 ? string.Format("${0:F0}K", absVex / 1e3)
						: string.Format("${0:F0}", absVex);
					string flipStr = _chain.HasVexFlip ? string.Format("  (flip: {0})", StrikeText(_chain.VexFlipStrike)) : "";
					string regime = _chain.NetVEX >= 0 ? "DESTABILIZING" : "STABILIZING";
					string vexVal = string.Format("{0}  {1}{2}", vexStr, regime, flipStr);
					Brush vBr = _chain.NetVEX >= 0 ? _putBrush : _callBrush;
					DrawValFit(dc, vexVal, 16, vBr, _plVannaExp, spx, valX, spy);
				}
				else
				{
					var vv = FtC("—", 16, _labelDim);
					dc.DrawText(vv, new Point(valX - vv.Width, spy));
				}
				spy += 20;
			}

			spy += 12; // gap before context

			// ── CONTEXT GROUP ──
			// IV Skew
			{
				dc.DrawText(_plSkew, new Point(spx, spy));
				string skewDir = _chain.IVSkew > 0.005 ? "PUT SKEW" :
					(_chain.IVSkew < -0.005 ? "CALL SKEW" : "FLAT");
				string skewVal = _chain.HasIVSkew
					? string.Format("{0:+0.0%;-0.0%} {1}", _chain.IVSkew, skewDir) : "—";
				Brush skBr = _chain.IVSkew > 0.005 ? _putBrush :
					(_chain.IVSkew < -0.005 ? _callBrush : _labelDim);
				DrawValFit(dc, skewVal, 16, skBr, _plSkew, spx, valX, spy); spy += 18;
				string ivStats = _chain.HasIVStatistics
					? string.Format("IV:{0:P1}  σ:{1:P1}", _chain.MeanIV, _chain.StdDevIV) : "IV:—  σ:—";
				dc.DrawText(FtC(string.Format("P/C:{0}  {1}", PutCallRatioText, ivStats), 15, _labelDim), new Point(spx + 16, spy)); spy += 18;
			}

			// Decay bar
			{
				dc.DrawText(_plDecay, new Point(spx, spy));
				double decayPct = _chain.DecayIntensity;
				double barW2 = 100, barH2 = 8, barStartX = valX - 140;
				dc.DrawRectangle(_meterBgBrush, null, new Rect(barStartX, spy + 3, barW2, barH2));
				Brush decBr = decayPct > 0.7 ? _decayBrush : (decayPct > 0.3 ? _exhaustBrush : _callBrush);
				dc.DrawRectangle(decBr, null, new Rect(barStartX, spy + 3, barW2 * decayPct, barH2));
				var dv2 = FtC(string.Format("{0:F0}", decayPct * 100), 16, decBr);
				dc.DrawText(dv2, new Point(valX - dv2.Width, spy)); spy += 20;
			}

			// Path
			{
				dc.DrawText(_plPath, new Point(spx, spy));
				string pathStr = _chain.PathOfLeastResistance == "UPWARD" ? "UP ↑" :
					(_chain.PathOfLeastResistance == "DOWNWARD" ? "DOWN ↓" : "BALANCED ◆");
				Brush pathBr = _chain.PathOfLeastResistance == "UPWARD" ? _callBrush :
					(_chain.PathOfLeastResistance == "DOWNWARD" ? _putBrush : _labelDim);
				var pv2 = FtC(pathStr, 16, pathBr);
				dc.DrawText(pv2, new Point(valX - pv2.Width, spy)); spy += 18;
				dc.DrawText(FtC(_chain.PathReason ?? "", 15, _labelDim), new Point(spx + 16, spy)); spy += 18;
			}

			// Tilt meter
			spy += 6; // breathing room above
			{
				double meterW = valX - spx, meterH = 6, meterX = spx;
				double meterMid = meterX + meterW / 2;
				dc.DrawRectangle(_meterBgBrush, null, new Rect(meterX, spy, meterW, meterH));
				dc.DrawLine(_highlightPen, new Point(meterMid, spy - 1), new Point(meterMid, spy + meterH + 1));
				double tiltPx = _chain.StructuralTilt * meterW / 2;
				if (tiltPx > 0)
					dc.DrawRectangle(_callBrush, null, new Rect(meterMid, spy, Math.Min(tiltPx, meterW / 2), meterH));
				else if (tiltPx < 0)
					dc.DrawRectangle(_putBrush, null, new Rect(meterMid + tiltPx, spy, Math.Min(-tiltPx, meterW / 2), meterH));
				spy += 14;
			}

			spy += 12; // gap before status

			// ── STATUS GROUP ──
			// Data + RTH
			{
				dc.DrawText(_plData, new Point(spx, spy));
				double datAge2 = _chain.DataTimestampUtc != default(DateTime)
					? (_renderUtcNow - _chain.DataTimestampUtc).TotalSeconds : -1;
				bool chainCurrent = IsChainDataCurrent(_renderUtcNow);
				bool chainStale = chainCurrent && !IsRecent(_chain.DataTimestampUtc, _renderUtcNow);
				string dataVal = !chainCurrent ? "● UNAVAILABLE"
					: (chainStale ? "● STALE"
					: (datAge2 < 2 ? "● LIVE" : string.Format("● {0:F0}s", datAge2)));
				Brush dataBr = !chainCurrent || chainStale ? _putBrush : (datAge2 < 2 ? _callBrush : _exhaustBrush);
				var dv3 = FtC(dataVal, 16, dataBr);
				dc.DrawText(dv3, new Point(valX - dv3.Width, spy)); spy += 20;

				double minsLeft = _chain.RthMinutesRemaining;
				dc.DrawText(_plRTH, new Point(spx, spy));
				string rthVal;
				Brush rthBr;
				if (minsLeft <= 0) { rthVal = "ETH / CLOSED"; rthBr = _labelDim; }
				else if (_chain.DecayIntensity >= 0.7) { rthVal = string.Format("⚡ {0}m — DECAY ACTIVE", (int)minsLeft); rthBr = _decayBrush; }
				else if (_chain.DecayIntensity >= 0.3) { rthVal = string.Format("{0}m — DECAY APPROACHING", (int)minsLeft); rthBr = _exhaustBrush; }
				else { rthVal = string.Format("{0}h {1}m", (int)(minsLeft / 60), (int)(minsLeft % 60)); rthBr = _labelBright; }
				DrawValFit(dc, rthVal, 16, rthBr, _plRTH, spx, valX, spy);
			}

			// ── GEX EXPOSURE panel ──
			double gexY = spy + 28;
			dc.DrawRoundedRectangle(_hoverBg, null, new Rect(panelX, gexY - 4, panelW, 300), 4, 4);
			dc.DrawText(_plGexExposure, new Point(spx, gexY)); gexY += 26;

			// Call/Put GEX totals
			dc.DrawText(_plCallGex, new Point(spx, gexY));
			var cgv = FtC(string.Format("{0:+#,##0;-#,##0}", _chain.TotalCallGEX), 16, _callBrush);
			dc.DrawText(cgv, new Point(valX - cgv.Width, gexY)); gexY += 20;

			dc.DrawText(_plPutGex, new Point(spx, gexY));
			var pgv = FtC(string.Format("{0:+#,##0;-#,##0}", _chain.TotalPutGEX), 16, _putBrush);
			dc.DrawText(pgv, new Point(valX - pgv.Width, gexY)); gexY += 20;

			// Net GEX + trend
			{
				string gexTrendArrow = _gexTrend > 0 ? " ▲" : (_gexTrend < 0 ? " ▼" : "");
				Brush netBr = _chain.NetGEX >= 0 ? _gexPosBrush : _gexNegBrush;
				dc.DrawText(_plNetGex, new Point(spx, gexY));
				var ngv = FtC(string.Format("{0:+#,##0;-#,##0}{1}", _chain.NetGEX, gexTrendArrow), 16, netBr);
				dc.DrawText(ngv, new Point(valX - ngv.Width, gexY)); gexY += 28;
			}

			// GEX balance bar
			double contentW = valX - spx;
			double gBarW = contentW, gBarH = 8;
			double gTotalAbs = Math.Abs(_chain.TotalCallGEX) + Math.Abs(_chain.TotalPutGEX);
			if (gTotalAbs > 0)
			{
				double cFrac = Math.Abs(_chain.TotalCallGEX) / gTotalAbs;
				dc.DrawRectangle(_callBrush, null, new Rect(spx, gexY, gBarW * cFrac, gBarH));
				dc.DrawRectangle(_putBrush, null, new Rect(spx + gBarW * cFrac, gexY, gBarW * (1 - cFrac), gBarH));
			}
			else
				dc.DrawRectangle(_meterBgBrush, null, new Rect(spx, gexY, gBarW, gBarH));
			gexY += 24;

			// Mini GEX bar chart by strike
			if (_chain.GEXProfileStrikes != null && _chain.GEXProfileStrikes.Length > 2 && _chain.GEXProfileMax > 0)
			{
				double chartH = 80, chartW = contentW;
				double chartMidY = gexY + chartH / 2;
				dc.DrawRectangle(_meterBgBrush, null, new Rect(spx, gexY, chartW, chartH));
				dc.DrawLine(_gridPen, new Point(spx, chartMidY), new Point(spx + chartW, chartMidY));

				int nBars = _chain.GEXProfileStrikes.Length;
				double bw = Math.Max(1, chartW / nBars - 1);
				for (int bi = 0; bi < nBars; bi++)
				{
					double gex = _chain.GEXProfileValues[bi];
					double barPx = (Math.Abs(gex) / _chain.GEXProfileMax) * chartH / 2;
					double bx = spx + (double)bi / nBars * chartW;
					if (gex >= 0)
						dc.DrawRectangle(_gexBarPosBrush, null, new Rect(bx, chartMidY - barPx, bw, barPx));
					else
						dc.DrawRectangle(_gexBarNegBrush, null, new Rect(bx, chartMidY, bw, barPx));
				}

				// ATM marker on chart
				double atmIdx = 0;
				double minDist2 = double.MaxValue;
				for (int bi = 0; bi < nBars; bi++)
				{
					double d = Math.Abs(_chain.GEXProfileStrikes[bi] - _chain.ATMStrike);
					if (d < minDist2) { minDist2 = d; atmIdx = bi; }
				}
				double atmX = spx + atmIdx / nBars * chartW;
				dc.DrawLine(_highlightPen, new Point(atmX, gexY), new Point(atmX, gexY + chartH));
				dc.DrawText(FtC(StrikeText(_chain.GEXProfileStrikes[(int)atmIdx]), 16, _labelBright),
					new Point(atmX + 2, gexY + chartH - 12));
				gexY += chartH + 4;
			}

			// ES section + status
			if (_esPrice > 0)
			{
				gexY += 4;
				dc.DrawText(FtC("ES", 16, _labelDim), new Point(spx, gexY));
				var esv = FtC(_esBasisValid
					? string.Format("{0:F2}  basis {1:+0.0;-0.0}", _esPrice, _basis)
					: string.Format("{0:F2}  basis unavailable", _esPrice), 16, _esMarkerBrush);
				dc.DrawText(esv, new Point(valX - esv.Width, gexY)); gexY += 16;

				// Terrain classification
				double esSpxEq = _esPrice - _basis;
				bool eNearCW = _chain.HasCallWall && Math.Abs(esSpxEq - _chain.CallWallStrike) < PROXIMITY_ALERT_PTS;
				bool eNearPW = _chain.HasPutWall && Math.Abs(esSpxEq - _chain.PutWallStrike) < PROXIMITY_ALERT_PTS;
				string esTerrain; Brush terrainBr;
				if (!_esBasisValid) { esTerrain = "UNAVAILABLE — no basis"; terrainBr = _labelDim; }
				else if (eNearCW) { esTerrain = "AT CALL WALL"; terrainBr = _callBrush; }
				else if (eNearPW) { esTerrain = "AT PUT WALL"; terrainBr = _putBrush; }
				else if (_chain.HasGammaFlip && _chain.PriceAboveFlip) { esTerrain = "+Γ DAMPENED"; terrainBr = _callBrush; }
				else if (_chain.HasGammaFlip) { esTerrain = "−Γ AMPLIFIED"; terrainBr = _putBrush; }
				else { esTerrain = "—"; terrainBr = _labelDim; }
				var tv2 = FtC(esTerrain, 16, terrainBr);
				dc.DrawText(FtC("Terrain", 16, _labelDim), new Point(spx, gexY));
				dc.DrawText(tv2, new Point(valX - tv2.Width, gexY)); gexY += 15;

				dc.DrawText(FtC(string.Format("Trace:{0}  {1}", _esTrace.Count, UseEsDisplay ? "ES MODE" : "SPX"), 16, _labelDim), new Point(spx + 8, gexY)); gexY += 18;
			}

			// Sound + hotkeys status
			dc.DrawText(FtC(string.Format("Sound:{0}  B:ES  T:Trace  S:Snd  L:Leg  P:Pnl",
				_soundEnabled ? "ON" : "OFF"), 15, _labelDim), new Point(spx, gexY));
			gexY += 16;

			// ── MINI EVENT LOG (fixed height, scrollable) ──
			if (_eventLog.Count > 0)
			{
				double logFixedH = 200;  // fixed height — does not change panel size
				double textMaxW = panelW - 60;
				gexY += 6;
				double logStartY = gexY;

				// Background + header
				dc.DrawRoundedRectangle(_hoverBg, null, new Rect(panelX, logStartY, panelW, logFixedH), 4, 4);
				dc.DrawText(_plEventLog, new Point(spx, logStartY + 4));

				// Save rect for mouse wheel hit-testing
				_eventLogRect = Rect.Intersect(_panelRect, new Rect(panelX, logStartY - _panelScrollOffset, panelW, logFixedH));

				// Clamp scroll position
				int maxScroll = Math.Max(0, _eventLog.Count - 1);
				if (_eventLogScrollPos > maxScroll) _eventLogScrollPos = maxScroll;

				// Clip to event log area (below header)
				double contentTop = logStartY + 26;
				double contentH = logFixedH - 30;
				dc.PushClip(new RectangleGeometry(new Rect(panelX, contentTop, panelW, contentH)));

				// Fit the selected newest event first, then preceding events; draw chronologically.
				int lastIdx = _eventLog.Count - 1 - _eventLogScrollPos;
				var eventTexts = new List<FormattedText>();
				var eventIndices = new List<int>();
				double usedHeight = 0;
				for (int ei = lastIdx; ei >= 0; ei--)
				{
					var ev = _eventLog[ei];
					var ft = Ft(ev.Text, 13, ev.Color);
					ft.MaxTextWidth = textMaxW;
					double rowHeight = Math.Max(ft.Height, 16) + 3;
					if (usedHeight + rowHeight > contentH && eventTexts.Count > 0) break;
					eventTexts.Add(ft); eventIndices.Add(ei); usedHeight += rowHeight;
					if (usedHeight >= contentH) break;
				}
				double ey = contentTop;
				for (int vi = eventTexts.Count - 1; vi >= 0; vi--)
				{
					var ev = _eventLog[eventIndices[vi]];
					dc.DrawText(FtC(ev.Time.ToString("HH:mm"), 13, _labelDim), new Point(spx, ey));
					dc.DrawText(eventTexts[vi], new Point(spx + 50, ey));
					ey += Math.Max(eventTexts[vi].Height, 16) + 3;
				}

				dc.Pop();  // end clip

				// Scroll indicator — dim arrows when scrollable
				if (_eventLogScrollPos > 0)
					dc.DrawText(FtC("▼", 12, _labelDim), new Point(panelX + panelW - 18, logStartY + logFixedH - 16));
				if (_eventLogScrollPos < maxScroll && maxScroll > 0)
					dc.DrawText(FtC("▲", 12, _labelDim), new Point(panelX + panelW - 18, contentTop));

				gexY = logStartY + logFixedH + 2;
			}

			// ── SESSION STATS ──
			{
				gexY += 8;
				dc.DrawRoundedRectangle(_hoverBg, null, new Rect(panelX, gexY, panelW, 150), 4, 4);
				dc.DrawText(FtC("SESSION STATS", 18, _labelDim), new Point(spx, gexY + 4)); gexY += 26;
				double totalSamples = _sessionStats.SamplesInPosGamma + _sessionStats.SamplesInNegGamma;
				double posGammaPct = totalSamples > 0 ? _sessionStats.SamplesInPosGamma / totalSamples : 0;
				dc.DrawText(FtC(string.Format("Wall touches: {0}  |  Regime Δ: {1}",
					_sessionStats.WallTouches, _sessionStats.RegimeTransitions), 15, _labelBright), new Point(spx, gexY)); gexY += 20;
				string gammaTime = totalSamples > 0
					? string.Format("+Γ: {0:P0}  −Γ: {1:P0}", posGammaPct, 1 - posGammaPct)
					: "+Γ: —  −Γ: —";
				dc.DrawText(FtC(string.Format("{0}  |  Max radius: {1:F0}pts",
					gammaTime, _sessionStats.MaxRadiusFromATM), 15, _labelBright), new Point(spx, gexY)); gexY += 22;
				string verdict = _sessionStats.WallTouches > 3 && _sessionStats.RegimeTransitions == 0 ? "RANGE-BOUND — LOW EDGE"
					: _sessionStats.RegimeTransitions > 2 ? "VOLATILE — MONITOR"
					: _sessionStats.MaxRadiusFromATM < _chain.StrikeSpacing * 2 ? "COMPRESSED — WAIT"
					: "DEVELOPING";
				Brush verdictBr = verdict.Contains("LOW EDGE") ? _exhaustBrush
					: verdict.Contains("VOLATILE") ? _putBrush
					: verdict.Contains("COMPRESSED") ? _decayBrush : _labelDim;
				dc.DrawText(FtC(string.Format("Verdict: {0}", verdict), 16, verdictBr), new Point(spx, gexY)); gexY += 22;
				dc.DrawText(FtC(string.Format("Trace: {0}  Mode: {1}",
					_esTrace.Count, _fullSessionTrace ? "FULL SESSION" : "5m TACTICAL"), 15, _labelDim), new Point(spx, gexY)); gexY += 20;
				dc.DrawText(FtC("Perf: " + _perfLine, 14, _labelDim), new Point(spx, gexY));
			}
			_panelContentHeight = gexY + 24;
		}


		#region Cleanup

		public override void Cleanup()
		{
			if (_closed) return;
			_closed = true;
			_resumeConnectionOnLoad = false;
			try
			{
				if (!_cleanedUp && _hasLoaded) SaveSettingsToFile(GetDefaultSettingsPath());
				ReleaseTabResources();
			}
			finally { base.Cleanup(); }
		}

		// A temporary Unloaded event may be followed by Loaded on the same tab.
		private void ReleaseTabResources()
		{
			if (_cleanedUp) return; _cleanedUp = true;
			OrbitLevelCache.ClearFor(_chain);
			CancelPendingConnection();
			if (_renderTimer != null)
			{ _renderTimer.Stop(); _renderTimer.Tick -= OnRenderTick; _renderTimer = null; }
			if (_chain != null) { _chain.Cleanup(); _chain = null; }
			TOSDataManager.Unsubscribe("LAST", "/ES", this);
			if (_initialized) { TOSDataManager.Release(); _initialized = false; }
		}

		#endregion
	}

	#endregion
}