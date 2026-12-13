# Structural Orbit Options

**Retired NinjaTrader 8 project · C# source for developers · MIT license**

Structural Orbit Options visualizes how an option chain changes during a trading session. The add-on displays activity by strike in a circular view or an unwrapped strip. The companion indicator, OrbitLevels, brings the resulting SPX levels and profiles onto ES and MES charts.

> **A replacement market data integration is required.** The original `TOSDataManager` and its shared types are intentionally excluded. These two files alone will not compile. This repository contains source code for developers, with no installer, data feed, credentials or compiled binaries.

Development of the original project has ended. If you want to continue it, fork the repository and connect a data source you have permission to use. The original data manager is outside the scope of this release.

## What is included

| File | Role |
| --- | --- |
| [StructuralOrbitOptions.cs](AddOns/StructuralOrbitOptions.cs) | NinjaTrader add-on. Builds a call and put chain, calculates options metrics, renders the standalone views and publishes an in-memory snapshot. |
| [OrbitLevels.cs](Indicators/OrbitLevels.cs) | Chart indicator. Reads that snapshot, applies the ES or MES contract basis, and draws selected levels and a strike profile. |

The chart can show primary and secondary call and put walls, gamma and vanna flips, max pain, implied high and low, and three charm levels. Profile views include gamma exposure (GEX), charm, vanna, combined exposure, volume and open interest.

## How the components connect

The add-on owns the chain and calculations. It publishes a snapshot through `OrbitLevelCache.Current`. The indicator reads that snapshot in the same NinjaScript assembly. A port can preserve this boundary and change how the add-on receives data. The indicator does not fetch a second option chain.

For example, the indicator translates an SPX strike to an ES chart using the difference between the current contract price and the SPX price. This requires a fresh snapshot and a quote for the exact chart contract. Test that stale or missing inputs suppress misleading levels.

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
