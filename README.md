# Structural Orbit Options

**Retired NinjaTrader 8 project · C# source for developers · MIT license**

Structural Orbit Options puts an SPX option chain and the ES price path on one circular display. You can see where gamma exposure concentrates, follow changes in the call and put walls, and inspect individual contracts. Press `U` to unfold the circle into a time chart, or use **Orbit Levels** to draw the same structure on an ES or MES chart.

> **A replacement market data integration is required.** The original `TOSDataManager` and its shared types are intentionally excluded. These two files alone will not compile. This repository contains source code for developers, with no installer, data feed, credentials or compiled binaries.

Development has ended. To continue the project, fork the repository and connect a data source you have permission to use.

[Read the orbit](#reading-the-orbit) · [Views](#six-orbital-views) · [Legend](#legend) · [Structural panel](#structural-panel-and-event-log) · [Controls](#controls) · [Chart indicator](#orbit-levels-on-es-and-mes) · [Connect a feed](#connecting-another-data-source)

## What is included

| File | Role |
| --- | --- |
| [StructuralOrbitOptions.cs](AddOns/StructuralOrbitOptions.cs) | NinjaTrader add-on. Builds a call and put chain, calculates options metrics, renders the standalone views and publishes an in-memory snapshot. |
| [OrbitLevels.cs](Indicators/OrbitLevels.cs) | Chart indicator. Reads that snapshot, applies the ES or MES contract basis, and draws selected levels and a strike profile. |

## Reading the orbit

Once your port compiles with a replacement data source, open **Control Center → New → Structural Orbit Options**. Choose a symbol (`SYM`) and expiration (`EXP`), then select **CONNECT**. The default SPX grid uses `#STK = 25` strikes on each side of the center and `SPC = 5` points between strikes. That gives 51 strikes with a call and put at each. Changing the expiration rebuilds the active chain.

Click the circular display to give it keyboard focus. Start in **COMBINED**, then read the display from the center outward.

1. **Find the center.** The initial at-the-money (ATM) strike anchors the orbit until the chain is rebuilt. Its label shows this fixed strike alongside the moving underlying price.
2. **Follow the clock.** With `ANG → SESSION`, the session starts at six o’clock at 9:30 a.m. Eastern, passes twelve o’clock at 12:45 p.m. and returns to the bottom at 4 p.m. The outer arc advances clockwise. Small offsets separate the contracts by strike and side, so use the ES trail for timestamps.
3. **Compare the circles.** Larger, brighter circles represent greater absolute gamma exposure (GEX) relative to the largest contract in the chain. Smaller dots scale with contract volume. A white pulse highlights new volume relative to open interest (OI).
4. **Inspect a point.** Hover over a contract for its strike, Greeks, implied volatility (IV), GEX, volume, OI and quotes. Hover over a ring for level details, a trail dot for its timestamp and price, or empty space for structural context.

### Choosing a scale

| Toolbar setting | How to read it |
| --- | --- |
| `RAD → DELTA` (default) | Contracts with an absolute delta of 0.50 sit at the center. An absolute delta of 0.25 or 0.75 gives the same radius. Structural rings use preset radii, so the two wall rings can overlap even when their prices differ. |
| `RAD → MONEYNESS` | Radius measures absolute percentage distance from the fixed ATM anchor. Use the labels or Strip view to see which side of the anchor a strike occupies. |
| `ANG → SESSION` (default) | One revolution covers the regular session. |
| `ANG → DTE` | The selected expiration determines the angle on a 0–45 days-to-expiration scale. Values above 45 use the end of the scale. The add-on loads one expiration at a time. |

**To compare the ES trail with option strikes, choose MONEYNESS and SESSION.** In the orbit, the ES marker and trail always use session time and percentage distance after adjusting ES to its SPX equivalent. With a 6,000 anchor, strikes at 5,970 and 6,030 both sit 0.5% from the center. Strip view separates them vertically at −30 and +30 points.

### Structural rings

| Label | What the add-on calculates |
| --- | --- |
| `CW` · Call Wall | The strongest positive net GEX at or above the current underlying price. |
| `PW` · Put Wall | The strongest negative net GEX at or below the current underlying price. |
| `FLIP` · Gamma Flip | The first sign change in cumulative GEX calculated from open interest as the model scans strikes in ascending order. |
| `MP` · Max Pain | The strike with the lowest total intrinsic payout across the loaded open interest at expiration. |
| `EM` · Expected Move | The sum of call and put marks at the nearest available matching strike to ATM for the selected expiration. |

The wall labels show the strike and distance in points. A glow highlights a nearby wall. The left-side profile shows net GEX by strike, with green bars for positive values and red for negative.

## Six orbital views

Press `Space` to cycle through the modes in this order. The toolbar shows the active mode.

| Mode | What changes |
| --- | --- |
| **COMBINED** | Overlays GEX circles and volume-sized strike markers. Look for strikes where both stand out. |
| **HEATMAP** | Hides the small strike markers so the largest GEX concentrations are easier to compare. |
| **TRACE** | Hides the GEX circles and keeps the strike markers. The separate `T` key controls the ES price trail. |
| **CALLS ONLY** | Shows only call contracts in the strike layers. The structural calculations still use the whole chain. |
| **PUTS ONLY** | Applies the same filter to show put contracts. |
| **SPLIT** | Places strikes above the current underlying price in the upper orbit and those at or below it in the lower orbit. Both orbits can contain calls and puts. |

### Strip view

Press `U` to switch between the orbit and **Strip**. Time runs left to right. The vertical axis shows signed distance in points from the fixed ATM anchor. Follow the ES dots and the horizontal segments to see when primary and secondary walls moved. Fainter segments show earlier wall positions.

The background uses the **current** GEX profile across the whole strip, with green for positive and red for negative exposure. If a wall stepped up at noon, follow the earlier wall segment to find its morning position. Press `F` to see the retained session trail and `P` to make room on a smaller screen.

## Legend

Press `L` in an orbital view to show the lower-left legend. It includes the classifier, ES trace colors and keyboard shortcuts. Scroll over it if the window is short. Strip view hides the legend.

### Contract colors

The first matching rule wins, in the order below. High GEX means at least 60% of the chain's largest absolute contract GEX. These labels describe model rules. For example, SWEEP uses volume and exposure as proxies and cannot identify an individual order.

| Legend | Color | What the model detected |
| --- | --- | --- |
| WALL | Crimson | Absolute GEX reaches at least 85% of the chain peak. |
| EXHAUST | Yellow | IV is at least two standard deviations from the chain mean in either direction. |
| SWEEP | Pink | High GEX and volume above OI. On expiration day, positive volume with confirmed zero OI also qualifies at high GEX. |
| DECAY | Violet | Theta is large relative to delta near ATM. |
| PINNING | Gold | High GEX and comparatively strong theta near Max Pain, with the underlying also nearby. |
| ACCUM | Blue | Elevated OI with below-average IV. |
| DISTRIB | Orange-red | Positive volume with elevated IV. |
| BALANCED | Blue-gray | Volume or OI is present and no earlier rule matched. |

**WALL** classifies a single contract. **CW** and **PW** rank net exposure after combining calls and puts at each strike. A WALL marker can therefore appear away from either wall ring.

When no special state takes priority, the small markers use green for **CALL** and red for **PUT**. The heat circles use turquoise for nonnegative GEX and orange for negative GEX.

### ES trace dots

The cyan marker shows the current ES position. Trail dots retain the conditions at each sample. Larger dots indicate a larger change in modeled dealer delta, with older dots fading in tactical mode. An **X** marks a modeled hedge reversal.

| Dot | Meaning |
| --- | --- |
| Yellow | Flip zone, less than two strike intervals from the gamma flip. |
| Red | Wall zone, less than 15 points from a primary wall. |
| Green | Positive gamma regime outside those zones. |
| Purple | Negative gamma regime outside those zones. |

The flip color takes priority when zones overlap. Each new sample requires a valid ES/SPX basis and a price change greater than 0.25 ES points from the previous sample. The trail holds up to 4,000 samples. The add-on clears the premarket trail and event log at the regular session open.

## Structural panel and event log

Press `P` to toggle the right-hand panel. Scroll down to see how the model arrived at its summary.

- **Structural Overview** shows tilt, distance to each wall, wall migration, the flip crossing count, Max Pain, expected move and gamma regime.
- **Wall Flow** summarizes five minutes of delta-weighted volume within two strike intervals of the nearest wall. The 0–100 gauge measures how one-sided the estimated flow is. Labels range from **REINFORCING** through **QUIET** to **BREAKING**. The window restarts when the nearest wall changes.
- **Structural Response** tracks elasticity, changes in GEX, momentum and response time during a wall test.
- **Greek Wind** breaks estimated hedging flow into gamma, vanna and charm components. The panel also shows IV skew, the put/call ratio and call, put and net GEX.
- **Event Log** records changes such as entering or leaving a wall zone, pattern changes and hedge reversals. **Session Stats** summarizes wall touches, regime changes and the active trace window.

The readiness display can move from **STRUCTURE SHIFTING** to **STABILIZING** and then **ALIGNED**. A reading of `ALIGNED - LONG (2/3 signals)` means two of three model inputs point upward. The inputs are structural tilt, estimated dealer hedging direction and the modeled path of least resistance. The count measures agreement. It does not estimate the probability of a successful trade.

## Controls

Click the add-on canvas before using these shortcuts. The mouse wheel scrolls the legend, panel, event log or a long tooltip when the pointer is over it.

| Key | Action |
| --- | --- |
| `Space` | Cycle the six orbital modes. |
| `U` | Switch between Orbit and Strip. |
| `+` / `−` or wheel over the orbit | Zoom the orbit. Strip scales automatically. |
| `Home` | Switch between auto-fit and full radial range. |
| `L` / `P` | Toggle the legend or the structural panel. |
| `B` | Switch between underlying and ES-adjusted price labels when a current ES/SPX basis is available. |
| `T` | Hide or show the ES trail. |
| `F` | Switch between the five-minute fading trail and the retained session trail. The pattern calculation also uses this window. |
| `S` | Toggle sounds for wall proximity and structural state changes. |
| `R` | From 9:30 a.m. until 4 p.m. Eastern, reset readiness and session statistics while keeping the trail. Outside that window, perform a full reset. |
| `Shift+R` | Force a full reset at any time. This clears the trail and event log shared across open Structural Orbit Options windows. |

Use **SAVE** and **Templates** to reuse the strike grid and display settings. Select the expiration separately. Templates do not store the price trail.

## Orbit Levels on ES and MES

Add **Orbit Levels** to a real-time ES or MES chart while the add-on publishes SPX data. The indicator translates each level using the difference between the exact chart contract and SPX. For example, if SPX is 6,000 and the ES contract is 6,012, an SPX wall at 6,050 appears at 6,062 on that chart.

The indicator exposes **12 transparent Data Box plots**. Hiding a line leaves its valid plot value available. When space allows, labels show both the SPX strike and the adjusted chart price. Primary wall labels can also show dollar gamma.

| Levels | Plot names | Default line color |
| --- | --- | --- |
| Primary and secondary call walls | `CallWall`, `SecondCallWall` | Red |
| Primary and secondary put walls | `PutWall`, `SecondPutWall` | Green |
| Gamma and vanna flips | `GammaFlip`, `VexFlip` | Gold and blue |
| Max Pain | `MaxPain` | Purple |
| Expected move boundaries | `ImpliedHigh`, `ImpliedLow` | Cyan |
| Charm levels | `CharmZero`, `CharmUpper`, `CharmLower` | Orange |

### Chart profiles

Press **Shift+V on the chart** or choose **5. Profile → View mode**. A badge identifies the active profile. The chart has its own six modes, independent of the add-on's `Space` shortcut.

| Profile | What each bar represents at that strike |
| --- | --- |
| **GEX** | Net gamma exposure. |
| **CHARM** | Modeled change in delta as time passes. |
| **VANNA** | Modeled sensitivity of delta to changes in IV. |
| **COMBINED** | The model's sum of dollar-scaled gamma, charm and vanna. |
| **VOLUME** | Cumulative call and put volume in contracts. |
| **OI** | Call and put open interest in contracts. |

The right-edge histogram scales width and opacity to the largest absolute value in each profile. Use the values to compare different views because the scale changes. A triangle marks adjusted spot. Optional labels identify up to five of the largest exposures or contract counts.

### If levels are missing

- **Waiting for fresh SPX structure** means the indicator needs a current snapshot from the add-on. Check the selected expiration, connection and data age. The add-on can retain a quiet chain marked **STALE** even after the chart has cleared its levels.
- **Waiting for current contract price** means the indicator needs a valid quote for that exact ES or MES contract. It also rejects a price difference of 1% or more of SPX in either direction.
- The indicator requires both inputs to be no more than 30 seconds old. It leaves historical bars empty.

## How the components connect

The add-on owns the chain and calculations. It publishes a snapshot through `OrbitLevelCache.Current`. The indicator reads that snapshot in the same NinjaScript assembly. A port can preserve this boundary and change how the add-on receives data. The indicator does not fetch a second option chain.

## Connecting another data source

Start in [the add-on](AddOns/StructuralOrbitOptions.cs). The original provider names remain in the source to identify the integration points.

1. **Replace the missing types.** Supply equivalents for `TOSDataManager`, `StrikeData` and `OptionsState`, or refactor the call sites to your own types. The strike model also needs the behavior used by `ComputeGEX()` and `ComputeMoneyness(UnderlyingPrice)`. Replacing only the symbol string will leave unresolved dependencies.
2. **Map symbols and expirations.** Review `OptionsChainState.BuildOptionSymbol` and `Initialize`. The original SPX formatter uses the SPXW root. Map expiry, call or put, strike and underlying to your provider's identifiers. Review the separate `/ES` last-price subscription as well.
3. **Populate the chain.** Adapt `RefreshRawRTD` and `ResubscribeMissing`. The current lookup convention is `FIELD|SYMBOL`. Preserve field validity, UTC update times and the distinction between an unavailable value and a reported zero.
4. **Handle connection lifetime.** Follow `StructuralOrbitOptionsTab.InitializeChain`, `OnRenderTick` and both cleanup paths. Account for subscription ownership, reconnects and teardown. Closing one window should leave other active subscribers intact.

| Input | Expected values |
| --- | --- |
| Underlying | Last price and update time |
| Each call and put | Delta, gamma, theta, vega and implied volatility as a fraction, e.g. 0.20 for 20% |
| Activity | Open interest and cumulative volume in contracts |
| Quotes | Last, bid, ask and mark with validity and freshness information |

## Testing a port

Work in an isolated NinjaTrader 8 development environment. Keep the two scripts together in the same NinjaScript assembly under the corresponding `AddOns` and `Indicators` folders. Compile after providing the replacement dependencies.

- Start with a small known chain and verify strike identity, call and put signs, volatility units and open interest against the source feed.
- Check the add-on's published snapshot before adding OrbitLevels to an ES or MES chart. Confirm the chart basis against the same contract.
- Exercise missing quotes, true zero open interest, stale timestamps, disconnects, reconnects and a change of expiration. Check that closing the publisher clears obsolete chart output.

The files provide visualization and analysis. They do not submit orders. The results depend on the supplied data and modeling assumptions.

## License

The included source is available under the [MIT License](LICENSE). The original data manager, market data and third-party platform components are excluded from this release.
