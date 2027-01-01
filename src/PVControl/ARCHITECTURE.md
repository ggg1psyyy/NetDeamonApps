# PVControl Architecture

## Big picture

Every **15 seconds** (cron `*/15 * * * * *`), `PVControl.cs` runs `ScheduledOperations()`,
which calls `RunSimulation()` in `HouseEnergy.cs`, then reads `ProposedStateAt(now)` and sends the
resulting inverter command to the Solax inverter via MQTT.
The 15-second cadence keeps inverter commands responsive, but the simulation is expensive
(multiple `PVSimulator.Simulate()` calls). Caching to avoid redundant recalculations within
the same 15-minute slot is a known future improvement.

```
[HA sensors] ──► HouseEnergy
                    │
                    ├─ 4 × Prediction  ──► SimulationInput
                    │                              │
                    └─ RunSimulation()  ──►  EnergySimulator.Simulate()
                                                   │
                                            SimulationResult
                                         (slots + pre-computed derived values)
                                                   │
                                        ProposedStateAt ─► Inverter command
                                        ChargeNow      ──► Schedulable load outputs
```

---

## The simulation oracle

`EnergySimulator.Simulate(SimulationInput)` is a **pure function** — no HA, no side effects.
It returns a `SimulationResult` which wraps a two-day timeline (`IReadOnlyList<SimulationSlot>`) plus pre-computed derived values so callers never have to re-derive them from the raw slot list.

Each slot contains:
- `Time` — the 15-min bucket it covers
- `SoC` — battery state of charge at the end of that slot
- `State` — the `InverterState` chosen for that slot (mode + reason)

`SimulationResult` pre-computes:
- PV window boundaries (`FirstRelevantPVEnergyToday/Tomorrow`, `LastRelevantPVEnergyToday/Tomorrow`) — first/last slot where net PV > 50 Wh
- `CurrentPVPeriod` — `BeforePV` / `InPVPeriod` / `AfterPV`
- `WillReachMaxSocToday/Tomorrow` — whether any slot hits ≥ 99 %
- `OvernightMinSocReached` — lowest SoC in the sunset → sunrise window
- `HasNewGridVs(baseline)` / `IsGridCheapVs(baseline)` — used by load scheduling: slots where
  this simulation imports more grid energy than the baseline, and whether all of them are priced
  at/under `ForceChargeMaxPrice`

The simulator decides slot by slot: should the inverter force-charge from grid, export,
or run normally? All price/forecast data is baked into `SimulationInput` upfront.

**NeedToCharge grid charge:** the charge target lifts the no-charging trajectory's trough
(before PV recovers) to floor + forecast margin + `ChargeTargetBufferPct` (1 %); a running charge
stops there. A charge starts when the trough reaches floor + margin − `StartBelowPct` (1 %),
never below the floor itself — a 2 % band between start and stop. The charge goes into the
cheapest quarter plus the cheapest quarters under `ForceChargeMaxPrice` needed for the deficit.

Why the band sits around the target: with a 1 % band every SoC tick restarted the charge (28
bursts of 30–60 s on 2026-10-19). A 5 % band fixed that, but it was added on top of the start
level and was also the charge target (so the simulated charge and the live stop agreed): every
charge bought ~0.6 kWh extra, and on 2026-10-22 the morning low was planned at 29 % with a 20 %
floor (20 + 5 + 4 margin). Now the band costs no energy: a stopped charge only restarts after a
real 2 % drop of the trough. A time lock against restarts was considered and dropped — 15-min
prices can differ wildly from one quarter to the next, and a lock could push a needed top-up out
of the cheap running quarter into a more expensive one.

**Trough up to the PV peak after the critical point** (2026-10-24, heating just switched on, 44 %):
the charge target lifts the no-charging trajectory's trough before the next PV peak, and that peak
was the first maximum of the whole look-ahead. A small PV bump in the afternoon before a foggy day
was that maximum, so the trough search ended the same afternoon and the deficit was 0: the plan
showed force_charge 13:00–15:00 that took only the PV surplus, then held the floor with grid_only
from 04:00 until 13:00 the next day at ~0.42 €/kWh instead of charging at 0.353 today. The peak is
now searched from `LatestChargeTime` on (`FoggyDayTopUpTests`); without a real recovery the
window stays 24 h.

Two additions since 2026-10-22 (the 02:00 charge fell ~3 % short — the night used ~340 W instead
of ~260 W — and was topped up at 07:45 for 0.426 €/kWh):
- **Forecast margin** (`ForecastMarginPct`): floor and target are raised by +1 % per 2 h until
  the low (max 4 %), in the start/stop condition and the charge target alike — a night charge
  ~7 h before the low aims ~4 % higher; a low an hour away gets none.
- **Charge vs hold** (`ChargingBeatsHolding`): the cheapest quarter is only charged in if it's
  cheaper than the hours to bridge (latest charge time → PV takeover after it, `PvTakeoverAfter`:
  PV above house load + extra loads) per kWh delivered (`SimulationInput.DeliveredPrice`) — or under
  `ForceChargeMaxPrice`. Otherwise the floor is held with `grid_only`, which buys only the load.
  The span used to end at the first PV takeover after *now*: at midday that's the PV running now,
  so a low tonight fell back to one hour after it. Live 2026-10-26 13:30 (44 %, low ~01:30): 0.3649
  today lost against that one cheap night hour (~0.377), while the same plan at 00:30 compared
  with the hours to tomorrow's PV incl. the morning peak (~0.415) and charged at 0.3727 — the
  battery carried the night and the morning either way, so the cheaper midday quarter is right.
  The same fix holds the floor instead of charging at the same price when only later hours are
  cheap (an afternoon EV drain: grid_only at 0.30 until a 0.05 hour, not a 0.30 charge + loss).

**Battery top-up** (`switch.pv_control_force_charge_at_cheapest_period`, one-shot,
`DailyTargetChargeSoc`/`DailyTargetChargeMode`): reach `ForceChargeTargetSoC` by the deadline
(`SimulationInput.TopUpDeadline`: the first time `time.pv_control_topup_ready_by` comes round after
the switch went on, else the next start of PV). Why one-shot with a time (the user, 2026-11-10): the
switch began as "always reach 100 % for unforeseen loads", but the DP keeps that reserve itself
(preferred minimum, end value); what's left is a deliberate top-up before known extra loads or a
day the PV forecast overrates — set for one occasion, it must not keep buying afterwards, and the
deadline counts from the arming time so it passes once. The arming time is the switch's `armed_at`
attribute, not its last change: an HA restart moves that (2026-11-10 09:12: off → unknown → off), and
a top-up down across its deadline would have counted from the restart and run a day longer. It
buys only what the no-charging look-ahead doesn't reach at the deadline, at most the room a PV
peak before it leaves (`PvRoomBeforeLow`), and only when that's more than `MinPvRoomPct`; the
quarters are the N cheapest under the price limit before the deadline, on the same machinery as
the NeedToCharge charge (`RankNow`, `ChargesInCheapestQuarters`: quarters needed at the rate the
load leaves under the import cap, VPP-vs-bulk start, SoC 96/98 %). Until the review 2026-10-28 the
switch was the hourly-price-era code: the cheapest *hour* of the calendar day (1 h before to 2 h
after it, ±1 h price ranks, "start `chargeTime − 50` min early"), the duration sized to 100 %
regardless of the PV still to come, stopping at min(96 %, target) — it charged the full
target even when the afternoon PV would have delivered most of it.

**The top-up in the DP** (`PlanEvaluation.TopUpGoalOf`/`TopUpShortfall`): a cost on the states below
the target at the deadline's quarter. Not a price per kWh missing (the limit plus a margin): the DP
adds what a stored kWh is worth later, so it would buy above the limit — a kWh worth 0.30 in the
evening against a 1-ct margin over a 0.40 limit is bought at up to ~0.58. Instead the shortfall
costs like the hard floor (1 €/%, practically a rule) and the target is capped at what charging
in every quarter at or under the limit (the faster path, the same flows: PV, loads, import cap)
and running normally in the others reaches, one DP state below it; aimed half a state higher in
the table like the end rule. So the plan reaches the target where the cheap quarters allow and
accepts the shortfall otherwise — without charging a kWh above the limit for it. What the limit caps
is the target; the way there is the DP's cheapest, and that may hold the battery in quarters above the
limit (the user, 2026-11-10, kept it so). First live top-up, 2026-11-10 for 08:00 at 95 %: at 40 ct only
23:00–00:00 (38.9 ct) qualified — the DP's own night charge already used it, ~80 % at 08:00, the
top-up cost nothing. At 45 ct the cap rose and the DP held the battery 00:00–05:30 instead of letting
it run 02:00–03:30 and 05:00–05:30: 87 % at 08:00, ~0.9 kWh of house load bought at 45.7–46.8 ct
(~0.43 €) — above the 45 ct, because running down and recharging at 04:00 for 44 ct costs ~44/0.9 ≈ 49 ct
per kWh delivered. Over the plan +~3 ct: the kept energy replaces grid at 54–63 ct from 08:00. Its charges
show `TopUp` (`DpSteering.ReasonOf`, before the floor reasons when the battery stays above the
preferred minimum until the deadline without them: after the deadline a later charge would have
refilled it, which the top-up made unnecessary). The greedy fallback keeps its rule and its
reason `ForcedChargeAtMinimumPrice`, on the same deadline. The planners use the same forecast as
always (the user: no special PV handling; the corrected forecast replaces it once it holds).

**Mode order** (`ComputeMode`): negative import price → opportunistic discharge → daily target
charge → NeedToCharge → normal. A negative export price is not a step but a modifier
(`InverterState.ExportAllowed = false`): it used to return house_only early, which blocked the
cheap force charge and the NeedToCharge safety net during every negative-export window — and
negative export and cheap import come from the same cause (midday solar surplus), so it starved
the cheap charge on exactly the sunny days it mattered. Exporting and grid charging are
independent, so only export is suppressed.

**Room for negative export** (`NegativeExportFillsBattery`): with import positive but export
negative (EPEX between about −9 ct and 0 with this tariff), a battery filled from PV in the
morning has no room left when export turns negative — the PV surplus is curtailed. The valley
logic of opportunistic discharge (feed in first, charge in the cheapest export window) covers
this, but only with `enable_opportunistic_export` on, which is off here. So before a negative
block later today PV surplus is fed in while 70 % (`NegativeExportSurplusShare`, forecast margin)
of the block's surplus, capped at the charge rate, covers the room to 100 %. It only reorders PV
use, never discharges to the grid. History: 2026-04-25/26 exported 16 kWh at −9 to −48 ct with a
full battery (before export suppression); since 2026-09-27 export is suppressed in those hours.

**This same function is called many times per cycle** — once as a baseline, then once per
schedulable load candidate window, then once more for the final combined result.

---

## Predictions (4 parallel forecasts)

All predictions produce a `Dictionary<DateTime, int>` indexed in 15-min steps over today + tomorrow.
Values are in **Wh per 15-min slot**.

| Name | Source | What it forecasts |
|---|---|---|
| `Prediction_Load` | SQLite history (avg per local hour of day, recent days weighted more) | House base load |
| `Prediction_PV` | OpenMeteo via HA sensors (today + tomorrow kWh) | Solar production |
| `Prediction_BatterySoC` | Simulation output | Battery SoC % per slot |

`HourlyWeightedAverageLoadPrediction` strips historical EV/car-charging from the base load
(`excludeScheduledLoads: true`) so scheduled loads can be added back as `ExtraLoad` without
double-counting.

### Weather-aware load forecast (`LoadModel/`, `PVControl.yaml` → `LoadForecast`)

Chosen by backtest (`tools/LoadBacktest`, 376 nights 2025-09 → 2026-10): −15 % night error
(22:00–08:00, which sizes the grid charge) against the hour-of-day average, −20 % in winter.
- `WeatherForecast` — hourly forecast via `weather.get_forecasts` (Pirate Weather, 168 h), fetched
  every `WeatherRefreshMinutes`, kept when a fetch fails; health `degraded` after 3 h.
- `HeatDemandModel` — the house's heat demand (reusable, e.g. for a heating planner): heat pump
  energy without warm water per local hour = a_h + s·b_h·HDH, HDH = max(0, 13 °C − 24-h mean
  outside temperature), weighted least squares (half-life ~130 days). s scales the heating part to
  the last 48 h (curve changes, heating winding down) — not within 48 h after heating was switched
  on. Heat pump mode not in `HeatingModes` → only the recent standby level.
- `WeatherLoadModel` — base load (hour-of-day average of the load without the heat pump, exp(−days/10))
  + half its mean deviation over the last 48 h (±25 %) + `HeatDemandModel`. Identical to the
  backtested M2 (the tool compiles `LoadModels.cs` itself).
- `LoadHour.FromRow` — DataLogger rows → load hours; structurally impossible rows (negative energies,
  warm water above the heat pump, …) are skipped.
- `WeatherLoadPrediction` — the `Prediction`: fits on 400 days of DataLogger history, measured
  temperatures for past hours and the forecast after, recomputed hourly and after a new weather
  forecast. Without weather forecast or history it delivers the average it wraps (`Source`).
- `LoadForecast.Mode`: `Average` (off), `Shadow` (default: computed, published in
  `sensor.pv_control_load_forecast`, not used), `Model` (becomes `Prediction_Load`, so simulation,
  net energy and charge sizing use it; a fallback to the average is a health issue).
  Switched to `Model` on 2026-10-24, right after the heating was switched on: the average knows
  nothing about the heating and only follows it over days (20-day age weighting), so the first
  nights' grid charges would have been sized ~1 kWh short (night forecast 2.99 vs 4.05 kWh). The
  model had 2 scored nights then, mean error 0.11 kWh vs 0.28 kWh for the average.
- `HeatPumpModeTracker` — heating on/off and since when: an unavailable mode (KNX dropouts) keeps
  the last known one, and only a real change to a heating mode is "switched on" — HA's
  LastChanged also moves on "unavailable → heating", which would have switched the 48-h scaling
  off for two days after every dropout (audit 2026-10-22). Seeded at start from DataLogger's
  `heatingmode` column (last 72 h), so a restart keeps the switch time. A mode change triggers an
  immediate recalculation.
- Weather fetch failures are retried after 5 min, not every 15-s cycle.
- `NightForecastTracker` — shadow comparison: at 21:00 both night forecasts are noted, after 08:00
  scored against DataLogger's rows; the last 30 nights in the sensor's `nights` attribute (restored
  after a restart). The actual night total (`WeatherLoadPrediction.NightTotal`) counts real hours:
  the repeated hour at the end of DST twice, the skipped one in March not as missing.

**DataLogger means are time-weighted since 2026-10-29** (`DataLogger.PeriodValue`): temperatures, SoC,
prices etc. were the plain mean of a period's state changes, so a sensor that reports irregularly leaned
to its busy phases — a SoC at 20 % for 54 minutes and charging in the last 6 (a reading every minute)
averaged 43 % instead of ~22 %. Rows before that date are plain means; models that fit on long history
(`WeatherLoadPrediction`, 400 days) mix both. Energies are counter increases either way (unchanged),
now rounded to Wh instead of truncated. One state parser for every column (`DataLogger.Number`, since 2026-12-18 `HaState.Number` in Common for
every app: NaN/∞ rejected like the old regex did).

**DataLogger prices from PVControl since 2026-11-17 (schema v10).** `priceenergyimport` was read from the EPEX
entities directly — the raw market price, netto — while `priceenergyexport` came from PVControl (the feed-in price
as paid): two kinds of price side by side. The morning the EPEX sources were renamed in HA, every name had to be
changed in three places (PVControl, DataLogger, the fetch automation). Now every price and cost column comes from
PVControl, the one place that knows the sources, the tariff, VAT and network fee: `priceenergyimport` stays the
market price, netto (`sensor.pv_control_current_market_price`, same meaning as before — a column must not change
what it means mid-series; under a fixed tariff it shows what the market would have cost), `priceimportpaid` the price
paid by tariff, `importcost`/`exportearnings` the € of the period as increases of PVControl's cost counters (no price ×
energy rounding, a missed hour is caught up by the next). The market sensor is `unknown` without a price, not 0: the
morning's outage put 0 into the export price's hourly mean (09:00: 0.171 instead of 0.215).

### PV running-average correction (`NetEnergyPrediction.WithRunningAvgCorrection`)

Applied to the PV forecast when building `SimulationInput.PVPredictionWh` (`HouseEnergy.PvPredictionWh`). Two-stage:

1. **Day-scale ratio** (all today slots from the running one on):
   `ratio = actual_PV_energy_today_Wh / Σ(forecast midnight → its reading, running slot pro rata)`
   Corrects for persistent over/under-prediction (e.g. cloudy day).
   Skipped when forecast sum < 50 Wh (night/dawn/dusk). Clamped to [0.0, 2.0]. Tomorrow untouched.

2. **Near-term 4-slot ramp** (slot 0 = the running slot, applied after day-scale): the live
   15-minute PV average as a ratio to the forecast energy of those same 15 minutes, ramping to the
   day ratio: `slot[i] = forecast[i] × (dayRatio + (shortRatio − dayRatio) × (4 − i) / 4)`.
   With less than `NearTermRatioMinWh` (150 Wh) forecast in the window (dawn) the absolute
   average instead: `slot[i] = scaled[i] + (shortAvgPerSlot − scaled[i]) × (4 − i) / 4`.

"Actual PV energy today" is the inverter counter (0.1 kWh steps) made continuous with the PV
power since its last step (`CounterInterpolator`).

Load uses only the near-term ramp (no day-scale — load follows historical patterns, not weather).

**Why — quarter-boundary jumps and noise (2026-10-22).** A NeedToCharge grid charge stopped at
14:12 started again at 14:15:15: the trough moved ~5 % across a quarter boundary, more than the
5 % hysteresis band of the time. Two causes:
- The simulation starts with the running quarter (`FloorToQuarterHour` floors) and
  simulated it in full from the current SoC — 12 min into a quarter with ~2 kW PV surplus that's
  ~+4 % SoC that had already flowed, gone at the next boundary. Now the running slot only counts
  its rest (`SimulationInput.SlotFraction`, in the slot loop and the baseline trajectory alike).
- The day-scale ratio counted the just-started quarter in full against ~0 actual energy, and that
  quarter itself got the raw forecast (the live average went to the slot after): ratio
  0.90 → 0.85, −163 Wh PV. Now pro rata, and slot 0 is the running slot.

The counter interpolation halved the 15-s noise of the PV ahead that afternoon (p95 102 → 55 Wh).

**Why the near-term ramp is a ratio.** In October PV goes from full to 0 in ~2 h; a trailing
average of the absolute power lags that slope — too much PV ahead in the evening, too little in
the morning. Backtest over 10 full days (2026-10-12…22, every minute of daylight, the forecast
as it was at that minute, real PV), mean error of the next hour's PV (Wh):

| Near-term variant | Morning (first 2 h) | Midday | Evening (last 2 h) | All | PV rest of day |
|---|---|---|---|---|---|
| Absolute 15-min average (before) | 111 | 239 | 154 | 198 | 859 |
| Absolute 30-min average | 124 | 256 | 190 | 218 | 873 |
| No ramp | 156 | 236 | 112 | 198 | 860 |
| Ratio live/forecast, absolute under 50 Wh in the window | 130 | 214 | 76 | 173 | 836 |
| **Ratio, absolute under 150 Wh forecast in the window** | **106** | **214** | **77** | **168** | **827** |

Reproducible with `tools/PVNearTermBacktest` (Node, reads HA history).

The 30-min average had first been chosen from a single afternoon (11:00–15:05, no steep edges)
— over full days it was worse everywhere. Remaining swings are real: a cloud cutting PV from 1.9
to 0.4 kW for 15 min still moves the PV ahead by ~1 kWh — information, not noise.

`RunningIntAverage` also expires values when nothing new arrives (keeping the latest one, the
current state). Sensors that only report on change kept old values otherwise: the EV CT went to
0 W at 14:13:46 the same day and stayed silent, the EV's ~1.7 kW stayed in its average and was
subtracted from the house load (`avg_house_load_now` down to −1.2 kW) until the next restart.

---

### grid_only on the inverter: the loop "Enabled No Discharge" (2026-11-20)

grid_only ran as VPP mode 8 with a fixed battery power of 0 W: the inverter then curtailed PV to the house load (live
2026-11-20 08:15–10:30: PV = load to the watt, grid 0, battery 0) — the model counted the surplus as exported, and a hold
(the Fixed rules hold at the floor in every quarter) threw away free PV. It runs as the solax-modbus mode-8 loop "Enabled
No Discharge" now (`HA/ApplyMode.yaml`; with export not allowed still VPP push 0, curtailing is wanted then): the battery
never discharges, a surplus charges it, the rest is exported; the simulation's grid_only does the same (`Normal` with
`allowDischarge: false`, the state's charge and export flags) — no plan changed (120 snapshot plans compared: grid_only is
planned in deficit quarters only). Measured 2026-11-21 08:37–09:00: PV 375–488 W, load 245–326 W, grid 0, battery
+103…+186 W.

Two inverter-side prerequisites, found on the way: the inverter's parallel setting was `Master` (a single inverter) — the
integration then computes every mode-8 loop from the parallel totals, all 0 here (`[Mode8 No-Discharge] inputs pv=0W
hl=0W … charge=0W`), so "No Discharge" charged nothing and "Enabled Feedin Priority" never saw a deficit; and with
`Free` the loop requires the entity "House Load Alt", disabled by default in the integration — without it the
integration stops the loop ("a required control input is invalid: ['house_load_alt']") and the inverter runs plain Self
Use (the battery discharged under the floor until the sync gave up after 5 tries).

### Off-grid: pause the loads that would drain the battery (2026-11-23)

03:34:56 the inverter reported OffGrid for 8 s: a grid voltage dip (L1 233 → 217.6 V in the 2-s sample, then ~4 V
higher than before on all phases — a switching operation in the grid), the inverter tripped as its protection must,
fed the EPS output (almost the whole house) from the battery (up to 598 W) and reconnected after its 5-minute check.
The utility meter kept counting and nothing in the house restarted: the grid was weak for a moment, not gone. A real
outage of minutes would run the EV (1.8 kW) and a planned warm-water run (up to 3 kW, the compressor is on EPS) from the
battery. So after 5 minutes off-grid both pause (`OffGrid/OffGridTracker`, the same `charge_now` path as the import
cap's pause; the warm-water control waits like for the import cap) and resume only after 5 minutes on-grid again, so a
flickering grid doesn't restart them; a running heating finishes and the boost stays allowed (the user's choice). Health
degraded meanwhile — its 30-s debounce skips a dip like this one.

### PV forecast correction (`PvForecast/`, shadow; steering)

**Why — the forecast was 2× too high every day of 2026-11-01…09** (Open-Meteo, noted the evening before: 6.0–14.0
kWh, actual 2.1–11.2; the forecast at 06:00 was no better). Scribe's TimescaleDB holds the forecast entities since
2024-09 (daily totals; the hourly `watts` since 2026-09-02) and the inverter's PV since 2023-11: actual ÷ day-ahead by
month repeats every year — Sep/Jul ~0.95–1.0, Oct ~0.8–0.9, Nov ~0.55, Dec/Jan 0.4–0.7 (single snow days near 0).
In Sep/Oct the hours around noon are right and the first and last hours ~0.8 (low sun on 10° east-west panels); in
November every hour is ~0.5 — a whole day under fog or low stratus, which the global models behind the forecast
don't see. The running-average correction (`WithRunningAvgCorrection`) only acts once PV is producing; the decisions
that cost — the night's grid charge — are made the evening before on tomorrow's raw forecast.

**What explains the ratio** (winter half-years 2024–26, 342 days, correlation with actual ÷ forecast): Pirate
Weather's cloud cover +0.08 and humidity −0.05 (model data as well — no fog in them), wind +0.03, the day's temperature
against the days before +0.49 (cold under an inversion: fog, snow), yesterday's ratio +0.42 (fog persists). The
lux sensors follow the PV (hourly r 0.80) but measure what the inverter measures — not used.

**Backtest** (day-ahead, only what was known the evening before; 2025-09…2026-11, winter Nov–Feb, 129 days):

| Method | MAE kWh/day | Bias kWh/day | Days > 2 kWh too high |
|---|---|---|---|
| Raw | 3.58 | +3.49 | 90 |
| × median of the last 14 days | 1.72 | +0.12 | 24 |
| … + 0.035 per K temperature anomaly | 1.56 | −0.03 | 17 |
| × the same months of the other year | 1.93 | +1.48 | 41 |

The median of recent days beats a seasonal climatology (the weather of a winter differs from the last one); the
slope was fitted on 2024-09…2025-08 with measured temperatures — with the forecast temperature it will gain a little
less. A fog day right after sunny days stays hard (11-09: 10.3 → 7.0, actual 3.0).

**GeoSphere Austria** (2026-11-10): the measured data follows our PV closely — INCA's radiation at the home zone
r 0.978 (≈ 4.9 kWh PV per kWh/m²), the nearest valley station r 0.986, the Open-Meteo forecast r 0.74. On 11-06,
11-07 and 11-09 the hill stations had 4–8 h of sunshine and the valley 0–3 h: the inversion seen directly. Its
forecast (the 1-km C-LAEF control run and ensemble, the only forecast here with a band) can't be backtested: the
data hub keeps only the last ~6 runs. So the shadow logs every source's day-ahead forecast from now on, and the
decision which source (or mix) the planners use — and the cautious value for the DP — waits for weeks of logged days.
No HA integration exposes the ensemble's percentiles; the source calls the data hub itself (240 requests/h allowed,
it needs ~16 a day). A value is taken as the mean of the hour ending at its timestamp (consistent with its sunshine
parameter; unconfirmed) — the daily totals don't depend on it.

**Steering by GeoSphere (2026-11-20).** The first 9 days both sources were noted the evening before (11-11…19, fog and
inversion days): daily MAE GeoSphere 1.23 kWh (bias +0.95), Open-Meteo raw 2.25 (what the planners used), Open-Meteo
corrected 1.85; hourly 07–17 h 168 vs 276 Wh; GeoSphere closer on 7 of 9 days. Its ensemble band held the actual on
4 of 9 days only (11-14: 10.18–10.34 kWh, actual 8.8) — too narrow for the DP's cautious value yet, unused. The hour
alignment (a value = the hour ending at its timestamp) is confirmed: shifted by ±1 h the hourly MAE rises from 141 to
231/264 Wh. So `Mode: Steer`, GeoSphere first, corrected (its factor removes the overestimate and follows the season).
Two things the shadow didn't need: a GeoSphere run starts at its own time — the 06Z run read at 13:12 had today at
2.98 kWh, the hours before gone — so a source's runs are merged (a new run wins, the older hours stay; after a restart
the next source fills them, corrected — the day ratio divides today's PV by the forecast since midnight, a hole there
would skew the rest of the day); and its fetches fail now and then (timeouts, 503: ~5 in two days), so a stale source
(6 h, two missed runs) hands over to the next one. The shadow's Open-Meteo source must keep reading the raw entities,
or it would score GeoSphere's numbers as its own and the fallback would learn from them.

**The first morning on Steer (2026-11-20 09:36).** GeoSphere's ensemble dataset answered 503 ("failure to get a peer
from the ring-balancer") while the control run was served; both were fetched in one try, so the working forecast was
dropped too and Open-Meteo steered (the fallback did its job). The band is optional now. The same morning showed that a
numeric MQTT sensor must never get the text "unknown": HA rejects it with a value error, keeps the last number and
drops the attributes sent with it — the PV forecast sensor stuck at 09:33, and the price sensors would have kept an
outdated price for the DataLogger to log. The payload `None` is HA's unknown (`PVControlCommon.UnknownState`). Only
valid values are shown: no price = unknown (a stale price must not look valid), no PV forecast from any source = unknown
(both failing for a day is a fault to fix, not to paper over).

**Exchangeable sources:** `IPvForecastSource` (forecast in Wh per slot, optionally a band) and
`IPvObservationSource` (measured days); every source gets the same dimensionless correction (actual ÷ its Wh), so
GeoSphere's `KwhPerKwhM2` is only a first scale the learned factor corrects.

**DataLogger's PV before 2026-04:** the last hour of each day held the inverter counter's midnight reset (down to
−43.8 kWh), so `daily.pvyield` summed to ~0 for months; the hourly values are right. `PvActual.OfDay` counts a negative
hour as 0 (it lies at night), so the shadow scores those days correctly either way.
A day is scored from DataLogger's whole hourly table (~19k rows, read like the load model's history) once per
15 min while it is unscored — cheap enough now; filter in SQL if the table grows much larger.

## RunSimulation() step by step

```
1. Refresh predictions (Load if date changed, PV always)
   Load's day rollover (NeedsDayRollover) is logged as information; only a failed
   recalculation is an error (once), retried every cycle — or every 5 min while invalid.
   All predictions get the same `now` (UpdateData(now) → PopulateData(now), validated against
   it): with separate clock reads a cycle at midnight built windows for different days

2. Build baseInput  ← all predictions + prices + battery state + user settings

3. baseline = Simulate(baseInput)
   (each load's test simulations are compared against its grid import — only the import a
   load ADDS counts as that load's grid use)

4. Warm water (if configured): replan when due (WarmWaterController.ReplanReason), then
   baseInput += its heating runs and baseline = Simulate(baseInput) again — the tank needs
   heating whatever the other loads do, so they plan against a baseline that contains it

5. For each schedulable load (highest Priority first):
       if due (ReplanPolicy): FindLoadWindow(load, baseInput, baseline)
       → writes load.ChargeNow / ChargeReason / PredictedEnd / ExtraLoads
       baseInput += its ExtraLoads (decided now or kept) and baseline = Simulate(baseInput):
       the next load plans against a base that contains it (two loads never plan the same
       cheap quarters — review 2026-10-28; with one EV it changes nothing)

6. _simulationResult = the last baseline (the base with every load)
   → this is what ProposedStateAt reads from
   → its running slot's state is the plan's own previous mode for the next cycle
   → also used to update Prediction_BatterySoC
```

**The plan's state is its own.** The simulation gets the previous slot's mode (`CurrentMode`) for
hysteresis — a running charge continues to its target, its path stays, the margin rules differ
while charging. That mode is what the plan decided last cycle (`_planMode`), never what was
published: the user override and the bug-fix kick only change `ProposedStateAt`'s result. Before
the review 2026-10-28 one field served both, so under an override `force_charge` the next
simulation started as if it had chosen that charge (slot 0 with the continue rules and `Bulk`
copied from the override) and the dashboard's plan drifted from the autonomous one.

**`reset` mode removed** (review 2026-10-28): it was published for two cycles when the inverter's
run mode came back to "Normal Mode" and HA then wrote `export_control_user_limit` (a holding
register) and pressed `system_on`. In the 11 days the recorder held, it fired twice (10-19) — both
the run-mode sensor dropout fixed that day (`1d4a14d`) — and the inverter never actually left
Normal Mode. After a real inverter restart the reconciler re-applies the current command anyway.
The bug-fix kick (a 15-s `force_discharge` when normal mode imports 50–300 W for ~75 s) stays; it
didn't fire in those 11 days either, but it's cheap and harmless on the VPP path.

After RunSimulation, `PVControl.ScheduledOperationsCore` publishes the cycle in one method per
sensor group (`PublishModeAsync` — the command is updated once, `UpdateInverterCommand`, and its
attributes built without side effects —, loads, warm water, battery, need-to-charge, predictions,
prices, the cost log) and lets the warm-water controller act on
its plan (`ActAsync`: start a one-time heating, end a boost) and publish it.

**Battery SoC dropouts.** `BatteryState.BatterySoc` keeps the last good reading while the SoC
sensor is unknown (`HeldReading`), like battery capacity and minimum SoC. Before, an unknown SoC
read as 0 % — an empty battery to the simulation: live 2026-10-21 13:28:02–13:28:17 the SolaX
sensors dropped out, the 13:28:15 cycle went `force_charge` and the inverter drew 6.4 kW from the
grid. After `SoCMaxHold` (2 min) without a reading the cycle decides nothing from the battery:
it publishes mode `normal` (the inverter's own automatic, `charge_Reason: SoCUnavailable`,
battery charging and export enabled) and skips the rest — schedulable loads and warm water keep
their last state — until the SoC is back.

**Health.** After every cycle (also a failed one or the SoC fallback) `PVControl.PublishHealthAsync`
collects the problems of this cycle (`HealthChecks`: SoC, inverter data, prices, forecasts, cycle
failures, warm-water heat pump, DataLogger's newest hourly row — read every 5 min) and
`HealthMonitor` debounces them: counted after 30 s present, cleared after 1 min gone, an issue
with `EscalateAfter` becomes an error after that long. Published as `sensor.pv_control_health`
(worst level, issues, `last_cycle`); the HA notification automation is `HA/Health.yaml`.
Level and attributes are two MQTT messages: published level-first, the automation (triggered by the
level) read the previous summary — 2026-10-28 "degraded: All checks ok", then "ok: DataLogger: last
hourly row …". The attributes go first now, and the automation waits 2 s before reading. Not `for:`
on the trigger: a hiccup shorter than it would send only the "ok" back. The level also flipped
because a restart started the monitor empty (12:19:46, NetDaemon re-initialised the app on HA's
reconnect: ok, 45 s later degraded again) — the issues that counted are restored from the sensor now
(`HealthMonitor.Restore`): a lasting problem stays, a gone one clears after its minute.

`notice` (2026-12-23): Energy-Charts' API was down, the other price source had every price, and health sent a
notification and stayed `degraded` although nothing ran worse. A fallback somebody configured is there to be used: while one does the
job as well as the first — the PV forecast's next source, the import counter — the level is `notice`,
shown without a message. It isn't `ok`, since there is one fallback less, and the next failure is one that counts. What
makes the plan or the control worse stays `degraded`: held prices, the raw PV forecast, the load average, the greedy plan.

---

## Schedulable loads

A "schedulable load" is anything that:
- has a current **level** (EV SoC %, water temp °C, …)
- has a **target level** to reach
- draws a roughly-known **power** (W) while running
- should run during **cheap/solar** time

### Config (YAML → `SchedulableLoadConfig`)

```yaml
SchedulableLoads:
  - Name: "EV Charger"
    Priority: 10                  # higher wins when slots compete
    EnergyPerLevelUnitKwhDefault: 0.6    # 60 kWh battery / 100% = 0.6 kWh per %
    AvgPowerWDefault: 1800               # fallback power before real measurement
    MinActivePowerW: 500          # below this = standby / noise, ignored
    CurrentLevelEntity: sensor.ev_battery_level
    ActualPowerEntity: sensor.esp_ct8_carport   # optional: for running average
    # Mode / TargetLevel omitted → auto-created as HA select / number entities
```

### Runtime (`SchedulableLoadRuntime`)

Wraps the config with live state:
- `Mode` — from YAML or HA select entity
- `TargetLevel` / `CurrentLevel` — from YAML or HA sensor
- `EffectivePowerW` — running average of actual power (or `AvgPowerWDefault` as fallback)
- `EnergyNeededWh` / `DurationMinutes` — derived from level gap × kWh/unit
- `ChargeNow` / `ChargeReason` / `PredictedEnd` — written by `FindLoadWindow`

### Modes (`LoadSchedulingMode`)

| Mode | Behaviour |
|---|---|
| `Off` | Never schedule |
| `Optimal` (= 10) | PV surplus: the battery still reaches 100 % today — never grid |
| `Priority` (= 20) | Optimal + may draw the battery down to its configured minimum |
| `PriorityPlus` (= 30) | Priority + one additional bonus ruleset for cheap grid import — see below |
| `Emergency` | Run immediately, ignore battery/PV conditions |

Optimal/Priority/PriorityPlus are deliberately numbered with gaps (10/20/30), not sequential —
room for a future mode to slot in between without renumbering anything else. `Off`/`Emergency`
are unrelated, independent gates and don't need to fit this scheme.

### FindLoadWindow logic

`FindLoadWindow` runs one `LoadWindowSearch` per load and cycle (a nested class of `HouseEnergy`):
what the rulesets share — the load, the base simulation, the energy still needed, the window
bounds, last cycle's result, whether anything has been decided — are its fields, each ruleset is a
method, `SetResult` the one way to decide. Until the review 2026-10-28 this was one 580-line
method with the rulesets as local functions over captured locals.

Off/target-reached/Emergency are unconditional short-circuits (skip / skip / ChargeNow=true, no
simulation check).

Optimal, Priority, and PriorityPlus are each a **complete, self-contained ruleset** — not
separate functions with bonus clauses blended in. They climb a numbered ladder, from the bottom:

```
if (mode >= Optimal)      run Optimal's complete ruleset; if ChargeNow, done.
if (mode >= Priority)     run Priority's complete ruleset; if ChargeNow, done.
if (mode >= PriorityPlus) run PriorityPlus's one bonus ruleset; if ChargeNow, done.
if (nothing above ever called SetResult) fall back to the generic "No valid window".
```

Each ruleset runs in full and produces a result (`ChargeNow` true or false, with or without a
deferred prediction) exactly as if it were the only rung that mattered. `ChargeNow == true` stops
the climb immediately. Otherwise every tier the mode is entitled to try still runs to completion
— a tier's own "no" (even just a deferred prediction, e.g. "Scheduled tomorrow") is never
silently discarded in favour of the next tier's attempt, and the generic fallback at the very
end only fires if literally nothing above it ever called `SetResult` — tracked by a single
`decided` flag set inside `SetResult` itself, checked once at the end, rather than by comparing
`mode` against each tier's own number a second time.

Optimal's ruleset doesn't decide anything *about*
Optimal mode — it just answers "would PV alone cover this," which is equally meaningful
regardless of which outer mode invoked it, so Priority and PriorityPlus genuinely run it first,
unmodified (only its old `if (mode == Optimal)` wrapper is gone, replaced by the climb itself).
Priority's ruleset is shared verbatim by PriorityPlus too — same floor, same late-start/dusk-stop
timing discipline, same binary-search session length — PriorityPlus never sees a looser version
of it.

**Priority's ruleset** (used identically by both Priority and PriorityPlus): outside PV hours
(`CurrentPVPeriod` is `AfterPV` or `BeforePV`), a NEW session searches for the latest start
before the next sunrise that stays safe (minimizing how long the battery sits drawn down
overnight, since nothing recharges it before sunrise), and an already-active session is stopped
at dusk once past its own anti-oscillation latch. During PV hours, session length is found via
binary search, requiring `IsOvernightMinSocOk() && !HasNewGridVs(baseline)` — no new grid
import, ever, under Priority's own rule. The SoC floor (live gate and overnight check) follows
`EnforcePreferredSoC` like every mode: preferred minimum when on, absolute minimum when off.

**PriorityPlus's bonus ruleset** (`RunPriorityPlusBonusRuleset`/`SessionPlanner.FindBestPriceAwareStart`):
tried only once Priority's ruleset above has already concluded it can't charge this cycle. Day
or night doesn't matter here — only price. It simulates the EV at every 15-minute start from
"now". A start passes when it needs no new grid (vs. baseline) or new grid only at/under the
price threshold. Of the passing starts the earliest wins, unless a later one is cheaper overall
by at least 1 % (`DefaultMinSavingFraction` — keeps it from waiting on forecast noise). "Cheaper overall" is `NetGridCostVs`: extra import
cost minus export earnings over the whole simulation, plus battery energy missing at the end
valued at the refill price (see below) — so PV energy the EV uses counts at the export price it would
otherwise have earned. A running session is never stopped to wait for a cheaper start.
Without a deadline, starts are bounded by the published price horizon and sessions must end
`ConsequenceMarginHours` (12 h) before the simulation end (their grid effects must be visible).

**Cheap window shorter than the session** (`StartChoice.Partial`): if no full-length start passes,
the earliest start whose session, shortened by `FindMaxSessionEnd` (the same binary search
Priority uses) to at least `MinWindowMinutes`, passes is taken; the follow-up preview plans the
rest. Live 2026-10-25 08:00: EV 18 → 25 % (2 h 37 min), house in force_charge in the only hours
under the 35 ct limit (08–10 h, 32 ct). Every full session ran past 10:00 on the house battery,
which the house bought back overnight at 36–38 ct, so nothing passed and the EV stood still
during the day's cheapest grid window. Charging just 08:00–10:00 adds import only at 32 ct.

**Split session** (`SessionPlanner.FindSplit`, `CheapestTwoBlocks`): `Partial` covers a gap over the
price limit; under it the scan only compared unbroken sessions, so "cheap 23–00, dearer 00–02, cheap
02–04" ran through the middle. Next to them, the two blocks with the lowest price sum (at least
`MinWindowMinutes` each, `MinOffMinutes` between them — the same latches the charger obeys) are
simulated like any candidate and taken when they save at least 5 % and 10 ct: every block is one more
on/off of the charger and the car's contactor, so a few cents never cause one (review 2026-10-29). At
most one pause — the cheap/dear/cheap night is the case; more blocks would cost more switching than
they save. A running session isn't stopped for a later start (noise), but a pause that was planned
is kept: once the first block of a two-block plan has ended, the session counts as paused, not
running. The min-on latch only moves a block that has started to "now".
A running session's remaining first block may be shorter than `MinWindowMinutes` (forced to it, its end
was pushed a quarter on every cycle through the dearer stretch); the pause is longer than
`MinOffMinutes` (the stop is seen a few seconds after the block ends, so a pause of exactly the min-off
time held the second block back a slot); without a deadline a split ends `ConsequenceMarginHours`
before the simulation does, like the unbroken scan.

**Ready-by deadline** (`time.pv_control_<load>_ready_by` + `switch.pv_control_<load>_enforce_ready_by`;
MQTT time entities need HA ≥ 2026.5; PriorityPlus only; off unless the switch is on):
only starts that finish by the next occurrence of that time are considered, and the deadline
beats the price threshold — if none passes, the same choice (`SessionPlanner.Choose`) is made among
all starts that still finish in time (`DeadlineCheapest` for a later one, else `DeadlineEarliest`),
and if even now is too late, it starts now (`DeadlineNow`). A change bypasses the min-on latch like
the other settings in `SessionStartSettings`. The ready-by branch used to take the cheapest start
alone, ignoring both the running session (never stopped for a later start) and the sticky plan:
2026-10-27/28, ready by 06:30, all night prices 0.355–0.40 over the 0.35 limit — the cheapest start
flipped with forecast noise between 23:00 and 01:45, and whenever "now" won the EV started, only to
be stopped by the next cycle after its 15-min min-on: ten starts between 21:30 and 03:34 (the target
was still reached at 05:00). The supply choice flipped too (03:53–05:00 grid_only/normal every
~10 min, the EV partly from the battery a 03:15 night charge had filled): a session running directly
from the grid now stays so (`ChooseSupply(keepFromGrid)`).
**Sessions are windows coupled to their energy.** A window (start, end) is the decision — it's the only
way to find a start and an end against limits that are times (cheap window, ready-by, PV, sunrise).
Its length comes from one function, `SessionPlanner.EndForEnergy(start, energy, power, now)`: the end
of a session that delivers the energy still needed, counted from now in the running slot. Before, each
place computed "start + duration" on its own, and every cut delivered less energy unnoticed:
- the running slot: the simulation counts only its rest, so "start 21:15, end 22:45" at 21:28 charged
  ~77 of 90 min — 0.4 kWh less than every later start — and won the PriorityPlus scan as the cheapest at
  the evening's highest price (live 2026-10-28: 0.455 €/kWh against 0.376–0.384 at night);
- `FindMaxSessionEnd` rounded the end down to a whole quarter from its start (up to 14 min lost, also
  in Priority/Optimal) — it now returns an energy's exact end;
- follow-up sessions took the remainder from the windows' full lengths — now from the energy they still
  deliver (`ExtraLoad.EnergyFromWh(now)`), so splitting across windows doesn't lose energy in between.
Where the end is a limit (cheap window, deadline, PV), the window ends there and the rest goes to
follow-ups. `price_scan` on the load's `charge_now` shows the scan's candidates with their extra cost.

**Planned follow-up sessions** (`SessionPlanner.PlanFollowUpSessions`, PriorityPlus only): after the
climb, if the current/next session doesn't reach the target level, the same price scan plans the
following session(s) — each judged against a baseline that already contains the earlier ones — up
to 3, within the price horizon. Stored in `SchedulableLoadRuntime.PlannedSessions` and published as
the `planned_sessions` attribute (also reflected in `zz_charge_timeline`, `charge_end_predicted` and
`charge_end_predicted_soc`). Preview only: never part of the control simulation; every cycle
re-decides `ChargeNow` from scratch.

`HasNewGridVs`/`IsGridCheapVs` compare grid import energy slot by slot over the full simulated
timeline, not inverter modes: a load can add import to a slot the baseline already supplies from
the grid (force_charge, or grid_only holding the battery at its floor while waiting for the
charge window), and that added import is the load's own grid use at that slot's price.

**Min-off latch** (`MinOffMinutes`, counterpart of the min-on latch `MinWindowMinutes`): in
`FindLoadWindow`, a restart within MinOffMinutes of the last stop is held back — ChargeNow stays
false and the planned session moves to the end of the off-time ("Off-latched …"). Stops are
never delayed. Bypassed by a mode change, a change of `SessionStartSettings`, or an availability
change. The end of either latch triggers a replan. The moved session is rebuilt from its energy
(`SessionPlanner.EndForEnergy`) and keeps `FromGrid`: moving it by its window length carried the
running-slot surplus (up to 14 min) along, and the copy without `FromGrid` was simulated as a
battery session — the very flip the sticky grid supply of 2026-10-28 was meant to end (review
2026-10-28).

**Replanning** (`ReplanPolicy`, per-load `ReplanIntervalMinutes`, default 5): every 15-s cycle
still runs the house simulation, the final simulation and the inverter command, but a load's
`FindLoadWindow` (the expensive part) only runs when due — interval elapsed, a requested replan
(any user change, availability change, prices that really changed — `PriceManager.UpdatePriceList`
compares the fetched lists, since the two quarter-hourly price entities changed state ~93× a day
each and every change rescanned every load —, the load's settings other than the last plan's
(`LoadSettings`: mode, target, ready-by), house load off its forecast for 5 min via
`LoadDeviationTracker`), a new quarter-hour, house battery SoC or the load's level changed, or
the load started/stopped drawing power. In between, its last decision (ChargeNow, sessions)
stays and is simulated as is. The load's live safety checks live inside `FindLoadWindow`, so
each of their inputs is a trigger. `last_plan` / `last_plan_reason` attributes show when and why.

**Learned load characteristics** (`number.pv_control_<load>_energy_per_level`,
`number.pv_control_<load>_charge_power`): both start from the YAML values (`EnergyPerLevelUnitKwhDefault`,
`AvgPowerWDefault`), are learned while the load draws power (`ActualPowerEntity` above
`MinActivePowerW`), persisted in those entities, and can be set by hand (e.g. new wallbox).
Energy per level is meter-side (charger losses included): `LevelEnergyLearner` measures kWh
between observed whole level steps (≥ 3 levels) and blends it with the stored value weighted as
20 levels. Charge power is a 10-minute time-constant average of the measured power and replaces
`AvgPowerWDefault` as the planning power when the load isn't running.

The min-on latch and the PriorityPlus scan read last cycle's session (`previousLoads`/
`previousEnd`, captured at the start of `DecideLoadWindow`), never `load.ExtraLoads` mid-climb:
a lower ruleset may already have overwritten it this cycle (Optimal's "scheduled tomorrow").
The scan prefers last cycle's planned start while it stays cheaper than the earliest start, so
forecast noise can't flip a deferred plan to "start now" for a single cycle.

Session bookkeeping (`SessionStartTime`/`Mode`/`Settings`, which the min-on latch reads) is
updated once per cycle from the FINAL decision (`FindLoadWindow` wraps `DecideLoadWindow`), so a
lower ruleset's "no" that a higher one overrides in the same cycle doesn't end the session.

---

## Warm water (`WarmWater/`)

The tank model is learned once a day from ~10 days of HA history (20–40 history requests). It
runs in the background (`WarmWaterController.ActAsync` starts it, `RefitDue`), not inside the 15-s
cycle; a failed fetch is retried after an hour — before the review 2026-10-28 the fit was awaited in
the cycle and its time set before the fetch, so a failure kept the old model for a whole day.

The warm-water tank isn't a schedulable load: its level doesn't stay where it's left — it loses
heat all the time, faster the warmer it is. So the question isn't "reach a target by a time" but
"be warm enough in every comfort window at the lowest cost". The heat pump's own automatic is
meant to be set low (e.g. 20 °C) as a safety net; PVControl heats with one-time heatings
(`number.wp_solltemperatur_warmwasser_einmalig` + `switch.wp_einmalige_warmwasser_erzeugung`;
the heat pump stops heating at the setpoint, but the switch stays on until switched off).

**`TankModel`** — learned daily from 10 days of HA history (`WarmWaterController.RefitAsync`):
- heating rate (K/h): total rise / total time of the heating runs ≥ 8 min (measured ~17 K/h up to 48 °C)
- heating rate per degree (`TankModel.RatesByDegree`, `RateAt`): 2026-11-09 a run to 49.5 °C (outside ~4 °C) took
  8 min for its last 0.12 K — the flow at the heat pump's ~55 °C cap leaves little ΔT to the tank, and a 2-min
  defrost (flow 55 → 18 °C at full power) fell into it. Over 22 runs the band 49 °C measured 8 K/h, every lower one
  16–20 K/h; in October (warmer outside) a run reached 57 °C at ~17 K/h. Per run the 49-°C band read 19.1, 14.6,
  16.8 and 7.0 K/h: the 8 K/h was total rise / total time, where the defrost run's long stay outweighed the other
  three — so a band's rate is the **median of its runs' rates** (each run ≥ 1 min in the band; with it, 2026-11-09,
  the top learned band is 48 °C at 16.7 K/h — the slow top stays a single run until more show it). Outside
  temperature is not in the fit: at ~1.7 kW the 38–47-°C rate is 14–18 K/h at 0–10 °C outside without a clear
  trend, the heat pump's power level dominates (~3 kW runs: 25–31 K/h), and the cold's cost is already in the price
  (`EfficiencyChangePerK`) — a slower rate at the same power would count it twice; the COP vs outside temperature
  (follow-up, root CLAUDE.md) is the one model for both. So the rate is learned per 1-K band from the
  same history: runs closer than 5 min merged (a defrost is the degree's time, it is time-triggered, so the band is
  a proxy — accepted), the first 3 min of a run left out (the compressor's ramp-up isn't the degree's), only reading
  to reading (October's 0.8-K sensor stepped past the setpoint after the run: counted to the run's end, band 44 read
  3 K/h), ≥ 6 min from ≥ 3 runs per band. A band counts only where slower than the constant (which keeps the
  start-ups); above the highest band its rate — no data must not make a 55 °C target look cheap. The planner's step
  heats band by band (`Heat` / `HoursToHeat`), so a hot run costs its real time
- standby loss `k·(T − ambient)`, at least 0.2 K/h: linear fit of the drop over one-hour windows
  away from heating runs (+40 min sensor settling). Measured 0.75 K/h at 41 °C, 1.57 K/h at 55 °C
- usage per hour of day: the mean extra drop of that hour beyond the standby loss (≈ 0 so far —
  the sensor barely shows tapping)
- power, linear over the run temperature (measured 1.65 kW at 42 °C, ~1.9 kW at 50 °C) — from
  the heat pump power during heating runs, time-weighted
- any part with too little data keeps the measured defaults (`TankModel.Default`)

**`WarmWaterPlanner`** (pure):
- `HeatingPricesPerKwh` — what a kWh of heating costs in each slot, from the house simulation:
  the heat pump drawing in just that slot vs the baseline, by `NetGridCostVs` (lost export for PV
  surplus, refill cost for battery energy, import price otherwise). Probed per 30 min (96
  simulations, ~0.6 s).
- Unpublished hours (tomorrow before ~13:00) are priced from the simulation's estimated prices
  (see Price pipeline); the plan sensor's `prices_known_until` shows where published prices end.
- `WithOutsideEfficiency` — × (1 + `EfficiencyChangePerK` · (mean − outside temperature)), from
  PVControl's weather forecast (2.2 %/K, measured for warm water — below): a warm
  afternoon beats a cold evening; relative to the horizon's mean, so the cost level stays.
  The first value, 3 %/K, came from space heating (COP 3.9 → 6.3 over 15 K). Fitted 2026-12-08 on the 61 warm-water
  runs DataLogger logged per mode since 2026-10-24 (heat and electricity per hour, runs = consecutive hours,
  −4.5…+12 °C outside): electricity per kWh of heat −2.25 %/K (90 % bootstrap 1.9–2.6 %), fitted together with the
  run's end tank temperature (+1.7 % electricity per K hotter, not in the model yet — it matters for boosts);
  COP 2.6 at −5 °C, 2.9 at 0 °C, 3.5 at +10 °C (from the fit on outside temperature alone, 2.0 %/K); it explains about half the run-to-run spread (the rest ~8 %: runs
  across hour boundaries, start temperatures). 3 %/K lay outside the range and overrated warm afternoons.
- `Plan` — dynamic program over the 15-min slots × tank temperature (0.1 K buckets) × "heated
  the whole last slot". Per slot: off, or heat for 1/10 … 10/10 of it (so a run can stop between
  slot boundaries). Cost = heating energy × slot price + `RunStartCostEur` per run start + 10 €/K
  per slot below a comfort window's minimum (so a window is only missed when it can't be met).
- **The start hysteresis (2026-11-20).** A boost to 47 °C at 44.3 °C — the tank just heated to 45 °C — went "active"
  at once but heated only from 10:50 at 41.9 °C, two hours later. The heat pump starts a one-time heating only when the
  tank is ~5 K below the setpoint: over 15 starts since 11-06 refused at 2.7 and 4.8 K, taken at 5.1–5.2 K and above
  (the 1–5 minutes to the compressor); the time since the last run doesn't matter (starts 83 min apart were taken). No
  such parameter is known on the heat pump. `OneTimeHysteresisK` 5.5 (exactly 5 lies on the wrong side). The DP has a
  third phase, "heating that may not stop yet", with the run's start temperature on the path: a run may only end once it
  rose that much (the old plans had runs of 3–5 K — 41.1 → 44.1 °C — that the heat pump wouldn't have started); a set
  target that isn't heating yet waits for the tank to cool; the control switches off its own start that went active
  but never heated while the tank is above setpoint − hysteresis (it would start whenever the tank cools — outside the
  plan and the import-cap check) without the off-time; a start that is merely slow, one armed by hand and a boost stay
  armed. One start doesn't fit: 11-14 21:42 a setpoint 4.8 K up was refused and heating
  began at 23:00:01 at 4.3 K, the setpoint unchanged — probably the heat pump's own time program; open.
  The boost then sets at least tank + 5.5 K (`WarmWaterControl.BoostTarget`, at most `MaxTemp`) before its heating
  runs: the same morning a setpoint of 54 °C at 47.5 °C (6.5 K) heated within 7 minutes — it is the gap to the tank
  that counts, not to the last run. The tank then gets a few K more than the boost asked for; waiting hours for the
  boost was the worse choice.
- **The off time in the plan (2026-11-23).** Evening comfort from 17:30: between 16:00 and 16:45 the plan alternated each
  replan between one run (16:45 → 45.4 °C) and two back to back (16:45 → 37.7 °C, 17:15 → 45.3 °C); the 16:45 start
  caught the split one, the heat pump stopped at its 38 °C setpoint at 17:19, the control refused the second run for its
  60-min off time (`MinOffTime`, unknown to the planner) and the comfort was missed until ~18:40. The DP now counts the
  complete off quarters since a stop in its state (no start before `MinOffQuarters` = 4; a stop within a quarter leaves it
  incomplete) and takes the last real stop (`NoStartBefore`: no quarter that ends before the off time does — the control starts at the exact minute); without it a test scenario split 10:00–10:26 / 10:45. Open: a heating already running with too low a setpoint (the comfort changed mid-run, a restart, armed by hand) is planned to its setpoint and then waits the off time — the plan shows the deficit; extending it would mean taking a running heating's setpoint as a minimum, not as the target.
  Each state keeps its path's exact temperature, so bucket rounding never accumulates. A run that
  can't be stopped is first heated to its target (`ForcedTarget`, see below). Heating early only wins
  when the price difference beats the extra standby loss at the higher temperature.
- `PredictAutomatic` — the heat pump's own automatic (setpoint − 5 K → setpoint), the forecast
  while PVControl doesn't control the tank, and the baseline the plan's cost is compared with.

**`WarmWaterControl.Decide`** (pure) — the one-time switch is the command, the "active" sensor
the feedback. Every compressor start wears the heat pump, so **a heating that runs is never
stopped**: it continues to its setpoint, which may only be raised. In `Auto`:
- inside a planned run, switch off, the run raises the tank ≥ 3 K (`MinRunK`) and the last
  heating stopped ≥ 60 min ago (`MinOffTime`) → **Start** (setpoint = target rounded up to 0.5 K,
  then switch on)
- heating, the plan's run wants a higher target → **SetSetpoint** (never lower)
- heating, whatever the plan says now → nothing (no stop mid-run)
- switch on but nothing heats → the heating finished (the switch stays on after the setpoint is
  reached) or our start isn't taken yet: **Stop** — but only 10 min after PVControl's own start
  (measured: "active" follows the switch in 5–7 s, the compressor ~2.5 min later)

Boost (any mode): start towards the boost temperature now (not held back by the off-time), or
raise a running heating's setpoint; ends when reached, when the heat pump stopped after running,
or after 3 h — a heating going higher than the boost keeps running. `Off`/`PlanOnly` don't touch
the switch otherwise. At most one command per 3 min; nothing while the heat pump entities are
unavailable.

In the plan, any heating that runs is forced to its target first (`ForcedTarget`: the boost, the
one-time setpoint, or the automatic setpoint), so the plan matches what will happen.

The control acts with the clock read *after* the replan (`ActAsync(DateTime.Now)`): the plan's
current run starts at the planning time, and with the cycle's earlier `now` (live 2026-10-20
16:26: 16:26:14.0 vs a run starting 16:26:14.9) it found no current run and switched off a
heating 3 min after starting it. The plan's run times also don't include the start-up delay, so a
run still heating past its planned end triggers a replan ("run outlasted its plan").

**Modes:** `Off` (heat pump automatic, PVControl only forecasts it), `PlanOnly` (default — plans
and publishes next to the automatic forecast, doesn't touch the heat pump), `Auto`.

**House simulation:** the automatic forecast (Off/PlanOnly) or the plan (Auto, boost) goes into
the simulation as ExtraLoads; the DataLogger `warmwaterenergy` column is subtracted from the
house load forecast, and the measured heat pump power while warm water heats from the house load
running average — same as a schedulable load.

**Replanning:** first plan, setting change, price update, new quarter-hour, heating start/stop,
tank model update, at the latest every `ReplanIntervalMinutes` (15).

---

## Key files

| File | Role |
|---|---|
| `PVControl.cs` | NetDaemon app entry point; registers HA entities; 15-second cron |
| `PVControlCommon.cs` | Static singleton holding shared dependencies (IHaContext, EntityManager, Config, Logger) |
| `HouseEnergy.cs` | Core model: predictions, simulation, scheduling decisions, prices |
| `../Planning/Simulator/EnergySimulator.cs` | Pure simulation engine |
| `../Planning/Simulator/SimulationInput.cs` | All inputs to the simulation (snapshot in time) + PV-window helpers |
| `../Planning/Simulator/SimulationResult.cs` | All outputs: slot timeline + pre-computed PV windows, SoC peaks, force-charge slots |
| `../Planning/Simulator/ExtraLoad.cs` | A load injected into a simulation (name, power, time window) |
| `Managers/SchedulableLoadConfig.cs` | YAML config + `PVConfig` partial |
| `Managers/SchedulableLoadRuntime.cs` | Live runtime state per load |
| `Predictions/NetEnergyPrediction.cs` | The live corrections of the forecasts: `WithRunningAvgCorrection` (day-scale + near-term ramp), `ForARunningSession` |
| `Predictions/` | 4 prediction classes + abstract base `Prediction` + `PredictionContainer` |
| `WarmWater/TankModel.cs` | Learned tank model (heating rate, standby loss, usage, power) and its fit |
| `WarmWater/WarmWaterPlanner.cs` | Heating prices per slot, the dynamic-program plan, the automatic forecast |
| `WarmWater/WarmWaterControl.cs` | Pure control decision (start a run, boost) and the daily comfort windows |
| `WarmWater/WarmWaterController.cs` | HA side: history fit, entities, replanning, service calls |
| `WarmWater/WarmWaterConfig.cs` | YAML config + `PVConfig.WarmWater` |
| `../Planning/Simulator/LoadSchedulingDecision.cs` | Schmitt-trigger logic. `Decide()` is used only via unit tests (main flow uses the simulation oracle); `SoCGateOk()` is wired into `HouseEnergy.FindLoadWindow`'s live Priority/PriorityPlus SoC gate |

---

## Configuration: samples in git, the real YAML local (2026-11-17)

The tariff changed to Fair/Sonne through the selects while `PVControl.yaml` in git still said `ImportTariff: Market`
— the file read like the running state but was only the start value. The real configs left git: the repo keeps
`<App>.sample.yaml`, the real `<App>.yaml` is local (like `appsettings.json`) and deployed as before. Writing the YAML
from the app was the other option, rejected: the deploy copies the file over it, NetDaemon reloads the app when its
config changes, and two writers of one value is the confusion it was meant to end. A value that only seeds an HA
entity is named `…Default` (`ImportTariffDefault`, `ExportTariffDefault`, `EnergyPerLevelUnitKwhDefault`,
`AvgPowerWDefault`; `TargetLevelDefault` etc. already were); a tariff select differing from its default is logged at
start (a health warning was declined: the difference is normal). What git no longer gives, the deploy does: it refuses
without a local YAML (the stale-file cleanup would delete the live one), prints which configs changed and keeps the
live one as `<App>.yaml.bak-<time>`. NetDaemon ignores a key no property takes, so a rename forgotten in the local
file would run on the code's default silently — `ConfigKeys.Unmatched` (tests) walks sample and local file against
the config class. A sample never reaches the output: NetDaemon reads every `*.yaml` under `./apps`.

## Price pipeline

**Prices are held, never emptied (2026-11-17).** Two EPEX sources were removed and the other two renamed in HA at
09:14; every configured name was gone. `UpdatePriceList` replaced the list with the empty one the sources gave,
`WithEstimatedPrices` has nothing to estimate from, `TryGetPrice` gives 0 — and the DP, seeing a free grid, force
charged at 7.2 kW until the deploy at 09:26 (`AbsoluteMinimum`, price 0). Even under the fixed tariff: the fixed price
was laid into the market list's slots, and there were none. Since then `PriceList.MergeHeld`: fresh prices win, the
quarters no source gives any more keep their last price (day-ahead prices are final once published: a held quarter is
the real price, not a guess; from today's midnight, what a source gives too), saved to `held_prices.json` for
restarts (written at the start too, not first at the next change). The list is refreshed every cycle, not only on a
price entity's event — a renamed entity sends none, and the held list must still drop yesterday at midnight. A fixed
price covers today and tomorrow whatever the market list holds (`PriceManager.FixedSlots`: with only yesterday's
market slots left past midnight, the fixed price would have had no quarter for now). The plan estimates beyond the held
list as before; "now" (the mode, the price shown and booked) only takes a real price — held prices cover the day they
were published for, so under the market this means no source for more than a day. And if nothing covers now,
the mode is plain normal (`HouseEnergy.WithoutPrices`, reason `NoPrices`) — keeping the inverter's current mode was the
alternative, but it would keep a running grid charge going. Health: only held prices = degraded, none = error.

**Network price periods have years** (`NetworkPricePeriod.StartYear`/`EndYear`): the WiNAP was configured
from October 2026, 22–04, after a press article on the draft; the ordinance (SNE-G-V, BGBl. II 299/2026)
sets 23–05 (§ 7 Abs. 4) and first applies it from 1 Oct 2027 (§ 32 Abs. 4). From 2026-10-01 to 10-29 the
plan saw 22–04 imports ~1.3 ct/kWh too cheap (and booked them so). A tariff that goes is ended by hand
with `EndYear`.

```
EPEX Spot (HA sensor, ct/kWh net)
  │
  ├─ × ImportPriceMultiplier + ImportPriceAddition + ImportPriceNetwork
  │  × (1 + ImportPriceTax)
  └─► PriceListImport  (ct/kWh gross, used by simulator + forced-charge decisions)

EPEX Spot (same or different entity)
  │
  └─► PriceListExport  (gross, used for opportunistic discharge decisions)
```

`ForceChargeMaxPrice` (set via HA number entity) is the threshold used in `PriorityPlus`
and in force-charge decisions — grid import is allowed if the price is at or below this.

**Unpublished hours.** The simulation runs to the end of tomorrow, but tomorrow's EPEX prices
arrive ~13:00. Until then the simulator's price scans (NeedToCharge window, cheapest quarter, …)
saw no tomorrow at all, and the cost comparisons (`NetGridCostVs`: warm-water heating prices, EV)
priced it with the flat mean of the known prices. The simulation input therefore gets `PriceListImport/Export.WithEstimatedPrices(end of tomorrow)`:
missing quarters take the price 24 h earlier (chained; the daily pattern repeats well enough),
never below 0 (negative-price handling only follows published prices), with a risk premium
(`EstimatedPricePremium`, default 5 %: import ×1.05, export ×0.95; not compounded along the chain)
— live 2026-10-22 13:15 a charge moved from today 14:00 (0.3327, published) to an estimated
02:00 (0.3202, 3.9 % cheaper); with the premium the published slot wins.
`SimulationInput.PublishedPricesUntil` keeps the real end: the EV session planner
(`PriceHorizonEnd`) doesn't commit to estimated prices, and the health check reads the published
lists directly. It's the market list's end whatever the tariff (`PriceManager.PublishedEnd`): the fixed tariff's own list
covers today and tomorrow always (since 2026-11-17), so with its end everything counted as published — the tariff
advisor said `decided` on today's prices × 1.05 from 13:00 instead of `pending` until the real ones came (13:15–14:00),
`sensor.pv_control_price_publication` `published` all day (review 2026-12-22; the advice was the same every day).

`sensor.pv_control_price_publication` records when tomorrow's prices first show up
(`PricePublicationTracker`, last 14 days): HA's recorder drops the price sensors' attributes
(the price list is too large), so the publication times weren't recorded anywhere (2026-10-22: at
13:24 none of the three sources had tomorrow yet, against an assumed ~13:00–13:30). A time is only
noted after "not published" was seen the same day — not the time of a restart. PVControl reloads
the price list on any change of the price entities (`StateAllChanges`), attributes included.

When ha_epex_spot's data shows up (v4.1.0, `__init__.py`): each entry fetches once an hour at
hh:50 + a random 0–9 min, but the entities only take the fetched data at the next refresh —
hh:00 for an hourly source, also :15/:30/:45 for a 15-min one. The action `epex_spot.fetch_data`
fetches and refreshes at once (2026-10-22 13:59 was such a manual call). So an hourly source
always shows tomorrow on a full hour.

`HA/PriceFetch.yaml` therefore calls `epex_spot.fetch_data` every 5 min from 12:45 until the price
sensor reaches the end of tomorrow — once per source, in parallel: a call without `device_id` asks them
one after another and stops at the first that fails. 2026-10-26: Energy-Charts showed tomorrow at 13:15 by itself, Awattar
only after a manual `fetch_data` at 13:24 (smartENERGY and ENTSO-E not yet then), while
`sensor.pv_control_price_publication` had read ~14:00 on the four days before. Until then the
13:00–14:00 quarters were decided on estimates — 2026-10-26 a charge flipped between 13:00 (0.3649,
published) and an estimated night (0.3665) for an hour; with the real prices the night was
0.373–0.386.

**One price sensor (2026-12-29).** PVControl used to choose between several epex_spot sensors itself: first a priority
list, from 2026-10-22 the one whose data reached furthest (that day at 14:11 Awattar and Energy-Charts had tomorrow,
smartENERGY didn't — a source that has tomorrow should win, wherever it's listed). Every rename or removal of a source in
HA then needed a change here too (2026-11-17; 2026-12-29 the Energy-Charts sensor was gone, one of the two configured).
Now a template sensor in HA, `sensor.spot_market_price`, does the same choice for everything that needs prices, and
PVControl reads only that one: no source list, no per-source publication times, no `price_source` notice. On the first day
its 192 quarters were identical to those of all three sources (ENTSO-E, SMARD, Hofer). It keeps its last prices when every
source is down, so health then says nothing until tomorrow's prices are missing at 16:00 — nothing is worse before that.
The held prices stay: they cover the one sensor itself missing (renamed, a template error, HA starting).

**One calculation, one function** (2026-10-23). A sweep for formulas written more than once
moved them into `apps/Calculations.cs` (time ranges, W/Wh, SoC/Wh, charge time, weighted mean,
step functions) or onto the type they belong to (`PriceList.TryGetPrice`, `ExtraLoad.Between`/
`EnergyWh`, `SimulationInput.SlotEnergyWh`/`RelevantPVEdge`/`MaxChargeWhPerSlot`/`SimulateWith`).
The simulator's inverter modes are now parameter sets of two flows: `grid_only` = `Normal` with
no charge rate, `feedin_priority` = `Normal` without battery charging, `force_charge_grid_only`
= `ForceCharge` without PV. The separate `FeedinPriority` copy lacked `Normal`'s
`Max(0, energy − floor)`, so below the floor it "discharged" a negative amount.
`IsInPVPeriod` (decides `feedin_priority`) and `CurrentPVPeriod` are one calculation,
`SimulationInput.PVPeriodAt`: between the day's first and last relevant PV slot. `IsInPVPeriod`
took the first edge from the slot itself on, which made it "this slot has net PV" — a cloudy
slot at midday counted as outside the PV period.
The second pass (all apps) merged: gross import/export price (`PriceManager.GrossPrice`), the age
weighting and hour-of-day profile of both load forecasts and the backtest (`Mean.AgeWeight`/
`HourOfDayProfile`; the average forecast took the age from the time difference, so yesterday
afternoon counted as today), least squares of the heat demand and tank models (`Regression`),
the excluded load columns, the night window, the price-publication and night-score day lists
(`DayLog`), ISO timestamps (five parsers, three formats), the SQLite schema version/columns of
DataLogger and HeatingTest (`SqliteSchema`), the next time of day (`TimeRange.NextOccurrence`, ready-by
and heating test) and rounding up to a quarter.
`tools/LoadBacktest` links `Calculations.cs`, so its "App" variant computes exactly what the app does.

**A running NeedToCharge charge never stops where starting one would begin it** (`EnergySimulator.Simulate`).
Each plan starts from the mode of the previous plan's first slot. While charging, NeedToCharge
uses the full forecast margin (else 1 % less) — a hysteresis meant to make continuing easier.
But the margin also moves the latest charge time and with it the price window, and in that other
window the running quarter could lose. Live 2026-10-25 11:30 (and 2026-10-22 09:00) force_charge
and normal then alternated every 15-s cycle, switching the inverter between manual and self-use
mode each time. A charge that would stop is now checked as if idle too; if that would start it, it continues.
That fix alone would have held force_charge at 95 % there, right before PV filled the battery: the
low was tomorrow 07:00 (floor + margin), and with tomorrow's prices still estimated (+5 ct) the
running quarter looked cheapest. So a NeedToCharge charge before a PV peak on the way to the low
is now capped to the room PV leaves (100 % − the look-ahead's peak; more would be clipped and push
PV out to the grid), and doesn't start at all if that leaves 2 % or less (`MinPvRoomPct`) — the rest
is bought after the peak.
Still at 12:15 the plan charged at 35.4 ct (limit 35) for a low of 13 % tomorrow 07:00 — above the
12 % floor, only inside the 4 % forecast margin; then an EV session (PriorityPlus) drew the battery
and kept it going. NeedToCharge always takes the single cheapest quarter, even over the limit; with
tomorrow's prices estimated (+5 ct) that is often "now". Above `ForceChargeMaxPrice` a charge now
only protects the floor itself (need and target without the margin); the margin is only bought at
or under the limit. Any load drawing the battery is covered by the same rule.

Live the same day, the first import cap build read the counters as Wh treated as kWh: 7 Wh in a
quarter counted as 7 kWh, the guard set the charge limit to 0 A, the battery stood at 95 % and the
PV went to the grid. Since then an impossible counter reading (over 45 kW mean) is replaced by
the estimate from the grid power, and the month's peak ignores it.

**PriorityPlus grid sessions run directly from the grid** (`ExtraLoad.FromGrid`, `SimulationInput.BatteryHeldForLoad`).
Live 2026-10-25 14:00 the EV (PriorityPlus, 2.2 kWh) was planned 06:00–07:08 from the house battery
(Priority's late start before sunrise, kept as the preferred start), and the house planned a night
charge 00:00–00:30 at 34.9 ct only to feed it: ~0.87 € with the ~10 % round-trip loss against ~0.77 €
directly from the grid — plus battery wear for charging one battery from another. The simulation
moved energy through the battery without loss, so both paths cost the same and whole-percent rounding
decided (3 ct for 06:00). Now each start of PriorityPlus's price scan and follow-up preview is supplied
by `SessionPlanner.ChooseSupply`: PV + battery if that needs no extra grid (like Priority — e.g. a
ready-by target in the morning from the battery), otherwise FromGrid: while it runs and PV doesn't cover
house + load, the battery is held (`grid_only`; the inverter can't feed the house and not the EV), or
the load runs along a force_charge the house needs in that quarter anyway; the look-ahead doesn't count
it against the battery. In `NetGridCostVs` battery energy costs its round trip: the discharge loss is in the simulation's
flows (a kWh the load takes draws 1/0.95 kWh stored), the charge loss in the refill (`SimulationInput.StoredPrice`); until
2026-11-07 (the simulation lossless) it added the round-trip loss of extra discharge as its own term. The round trip has one
price function, `SimulationInput.DeliveredPrice` = price per kWh charged ÷ `RoundTripEfficiency` — what a kWh the
battery delivers costs; `NetGridCostVs`, `ChargingBeatsHolding` and the loads' cost totals all use it (until
2026-11-07 they had three formulas: `NetGridCostVs` the approximation × (1 − rt), 9.75 % instead of 10.8 % at 0.95;
`ChargingBeatsHolding` hold − |hold| × (1 − rt), the same for positive prices; the totals none). The missing energy is
valued at the refill price (`SimulationInput.RefillPrice` = `PlanEvaluation.RefillPrice`: the cheapest import of the
horizon's last 24 h, the DP's end value). Until 2026-11-07 that was the mean import price: peaks included, it made a
kWh taken from the battery ~10 % dearer than its next charge (0.40 vs 0.36 that day) and pushed EV sessions onto
the grid — the DP had dropped the mean for its end value on 2026-10-30 for the same reason.
The plan holds the battery for the planned session; live the hold applies only while a load whose session runs
from the grid draws power (`LoadSchedulingDecision.LiveLoadHold`, either planner). Live 2026-11-02 06:06 the EV's
ready-by session (29 → 30 % by 06:30) started at 0.474, the car drew nothing, and the house ran from the grid for
minutes with the battery at 90 %.

**The charge limit changes as rarely as possible.** The Solax charge current register
(`battery_charge_max_current`) is stored in EEPROM (~100,000 write cycles, per the solax-modbus
integration's docs). On the first night (2026-10-26 05:37–06:06) the limit moved ~40 times in 0.1-A
steps — in normal mode, where the battery only charges from PV surplus and the limit has no effect.
It now only applies while the battery charges from the grid and moves in whole amps (raise ≥ 2 A).
The clean solution is the inverter's own peak shaving: remote control (`remotecontrol_*`, RAM, no
wear, needs autorepeat) with `remotecontrol_import_limit` caps the import itself.

**The inverter runs PVControl's modes in RAM** (`InverterCommand`, `HA/ApplyMode.yaml`, `HA/InverterSync.yaml`).
Every mode change used to rewrite the SolaX base work mode and manual mode (Manual Mode + Force
Charge / Stop / Discharge), and the import cap rewrote the charge current — all EEPROM registers
(~100,000 writes). The first night (2026-10-26) had ~20 mode changes, some only 15 s long, plus
~40 charge-current changes. SolaX's VPP protocol (official "SolaX_VPP function Definition of ESS",
registers 0xA0–0xA7 from ARM V1.45 on the X3-Hybrid G4; here ARM 1.47) is RAM-only. All modes now
use one VPP mode — 8, "Individual Setting – Duration Mode": PV limit + battery power for a run
time — not mode 9 (target SoC) as `force_charge_grid_only` did before: with the inverter ending a
charge itself at a SoC, "it left the mode" would be ambiguous (target reached, or a fallback; and
a target PVControl raised meanwhile). So PVControl alone decides when a mode ends; the run time
(1200 s, refreshed after 600 s while PVControl runs, NextMotion back to the base mode) only makes
the inverter fall back to Self Use by itself if HA or PVControl stop. The command carries a version
(`seq`); the script stores the version it applied, so the reconciler can tell a new command from a
fallback (re-applied at most 5 times per version, then blocked, notified, health error; the count starts again
after 10 min in sync — 2026-11-24 09:26 it blocked after two tries, retries from 06:49 and 07:31 of the same
version still counted, and three trigger entities back from the Solax restart at the same second (09:26:13) queued three
runs at once — the first re-apply already took; at once instead of after 10 min would let an inverter that keeps
falling back retry forever). 2026-12-22 two HA restarts within 5 min used up the five again (three at 09:08:41, two at
09:13): the inverter was in sync 3 s after the last one, but only a new version cleared the flag — 93 min of false
alarm in which a real fallback wouldn't have been corrected. Each return of the Solax entities did this (3–4 at once on
2026-12-12, -13, -14 and -19 too): an automation's own `variables:` are rendered at the trigger, so the queued runs all judged
the state before the first re-apply. Now they are the first action (rendered when the run starts), a re-apply gets 30 s
to show in the in-sync sensor before the next, and 10 min in sync clear the flag with the count. The
writes go through the integration's `*_direct` entities, not its autorepeat loops (solax-modbus
2026.10.1 broke those, issue #2394). PVControl stays manufacturer-independent: it publishes the
command and reads the in-sync feedback; the register writes live in HA. The command is the
attributes of `sensor.pv_control_mode`, not a sensor of its own: the mode is the command, a second
sensor only duplicated it (the first draft had one, 2026-10-26).

**Bulk grid charges still use Manual Force Charge** (`InverterCommand.BulkFor`, `BulkChargeMinPercent`).
Measured 2026-10-26: VPP charges the battery exactly as commanded up to 4 kW, but caps at
5.07–5.11 kW (20.8–21 A) above it — mode 8 and mode 4 alike (mode 4: ~4.95 kW) — while Manual
Force Charge right after gave 30 A (7.4–7.6 kW). Every negative-price charge since spring (mode 9)
also stopped at ~5.1 kW, the Manual charges of the same period reached 7.46–7.48 kW. So it's the
firmware's VPP limit, not the integration. A night charge of half the battery at 5 kW takes 50 %
longer and reaches into dearer quarters, so a charge planned at ≥ 50 % of the battery (the
contiguous `force_charge` slots from its start) takes the Manual path: two EEPROM writes per session
(work mode + manual mode), not one per mode or current change. The choice is made at the start
and kept for the session, so a shrinking remainder doesn't switch paths mid-charge — nor does the
import cap: a throttled bulk charge runs at a lower battery charge current (EEPROM, set before
Manual Mode starts). Until 2026-10-29 a throttled charge dropped to VPP: at 02:15 the night charge
(bulk 7.52 kW + EV 1.92 kW + house = 9.72 kW, 80 W under the cap) got a 29.9-A limit, VPP then
charged only ~4.9 kW, the import fell to ~7 kW, the guard lifted the limit, bulk returned — 32 path
changes until 02:42 (each a work-mode EEPROM write, and a 3.5-kW battery discharge blip at every
switch to VPP). Now the limit moves in whole amps, is lowered at once (the cap is the cap) but
raised only with twice the headroom (`ImportCapGuard.NextLimit`: the load near the cap is mostly the
EV, which keeps running), and a charge the plan runs starts at the lowest room over its remaining
quarters (`SimulationResult.GridChargeRoomW`, planned EV sessions included, less 500 W:
`ImportCapGuard.PlanRoomA` — the "30 A" setting drew 7.52 kW, not the nominal 7.35, and the live house
load runs above its forecast; without it that night's plan room was 30.3 A and the charge would have
started at 30 A and been cut anyway) — around two current writes per charge (set, restore) instead of
a charge rate far too low. Since 2026-11-09 one raise per quarter needs no headroom beyond the room: that night the
guard cut to 25 A at 23:01 (the quarter's budget while the EV and the battery ramped up), the plan's room was 27.9 A
with the EV running until 01:42 — 27 A needed 29 A of room, so the charge would have run at 25 A all through the cheap
hour (~0.7 kWh moved to 0.4614, ~3 ct). Bounded to one raise (and at most one cut) per quarter, a long charge follows
its room quarter by quarter. The free raise keeps 0.5 A below the room (`FreeRaiseMarginA`): the same night the
room hovered right at 28.0 A and the limit went 27 → 28 → 27 → 28 → 27 A between 23:43 and 23:45 — a raise to the
room's whole amp and a cut a few seconds later, each a current write on a bulk charge. Lowering stays as it was: the guard already works on the quarter's energy budget (what
the quarter has imported, the rest's allowed mean, the reaction allowance), not on the instantaneous power, and the
plan's room cuts ahead of a load from the forecast — waiting for an average over the cap would spend the time the
quarter needs to correct.
`charge_target_soc` is steadied for display (`InverterCommand.SteadyTarget`): the plan recomputes it
every 15 s from live values and it jittered 56–59 % between cycles (2026-10-28 night), while the
charge itself has a 2 % band; shown anew on a change of 2 % or more, or for the next charge.
The plan's path choice knows the cap too (`EnergySimulator.ChargesBulk` → `BlockChargeWh`): when
VPP doesn't get the energy in, bulk only if it delivers more over the price block, both paths as the
cap leaves them per quarter and VPP falling with the SoC. With EV + heat pump the cap can leave bulk
~4.4 kW at 25 % SoC, less than VPP's ~4.9 — bulk would only cost the EEPROM writes. Compared by
energy over the block, not power at the start: in a one-hour charge VPP can fall below what the cap
leaves bulk, and then bulk is still right.
`force_charge_grid_only` stays VPP: it only happens at negative prices with lots of PV, where
~5 kW from the grid with PV off beats 7.5 kW with PV running. Manual Mode has no run time, so the
reconciler switches it back to Self Use itself after 5 min without PVControl.

**The VPP limit falls with the SoC** (`Managers/VppChargeCurve`, `EnergySimulator.ChargesBulk`). The
"~5.1 kW cap" of 2026-10-26 was measured at 21 % SoC. 2026-10-27: 4.64 kW at 33 %, 3.95 kW at 48 %,
3.33 kW at 63 % (night and noon alike — with PV the grid only delivered ~2.2 kW), while 15 Manual
Force Charge sessions of the ten days before held ~7.45 kW from 10 % to 89 % and the BMS reported
35 A — so the inverter's remote-control path limits it, undocumented and without a register to
raise it. The plan assumed 7.35 kW per quarter, so a 1.7-kWh charge needed two quarters instead of
one and the live control restarted it in short bursts (six between 00:43 and 03:45). The path is now
chosen when a charge starts, by the power it needs: VPP if it gets the energy in within the quarters
of the same price, else bulk. The provider bills hourly (`ImportPriceResolution: Hourly`), so four
quarters at ~4 kW cost the same as one at 7.4 kW — VPP covers most charges without EEPROM writes;
with quarter-hourly prices the one cheap quarter usually needs the full power. The battery limit
counts PV in (VPP limits the battery power, not the grid's share). The command's power is current ×
the measured battery voltage, but the voltage only goes into a command that changes anyway
(`InverterCommand.Next` compares mode, bulk and current): following every 5-V step made 2–3 new
versions per charge (7050/7200/7350 W), and a nominal 240 V — the fix until the review 2026-10-28 —
was a second voltage next to the measured one the import cap guard budgets with (~4 % apart).
A started charge runs at least a minute — RAM writes don't wear, but a stop 15 s after the start
(live 01:31:15–01:31:30) is noise.

**The curve also learns upward (2026-12-16).** It learned only readings clearly under the command (the
inverter limiting). Since solax-modbus 2026.12.01 a VPP charge reached the full 6.9 kW commanded
(2026-12-09 at 22–26 %), so no reading came and the curve stayed at ~5 kW (5.04 kW at 26 % on 12-16,
4400 readings since October) — the plan counted ~5 kW where 6.9 kW came. A charge that
reaches its command only says the limit is *at least* that (the command is the full current unless the
import cap throttles it): `VppChargeCurve.ObserveAtLeast` moves a bucket below the reading toward it like
any reading and leaves one at or above it alone, so a throttled 3-kW command reached never lowers the
curve; a reading above the command counts as the command (`VppChargeCurve.Learn`: the average lags after the
throttle lowers it, and a stuck high bucket would only come down with a reading under an unthrottled command).
The curve only rises where charges run — the 65–95 % buckets keep their October values until one passes. The line is fitted through all buckets, so one bucket barely moves it; a night charge 20 → 60 %
at 6.9 kW lifts 24 % from ~5.1 to over 6 kW, the high-SoC buckets learned under the command (2–3 kW at
70–95 %) stay. Whether bulk is still needed once the curve sits near 7 kW is open.
An earlier VPP start beats a later bulk one (`VppNowBeatsBulkLater`): the N-cheapest-quarters rule
counts the energy needed from the SoC of each quarter, so with every quarter of discharge N can cross
the next whole number mid-hour — a sweep of 2,400 night plans found starts at :15/:30/:45 — and that
late in the block VPP may have too few quarters left. A start later in the block is fine while VPP
still manages it; when waiting one more quarter would need full power but starting now VPP gets the
energy in, the charge starts now (applied quarter by quarter: the latest start that stays on VPP).
Always starting with the block was the first version — it moved charges earlier that VPP managed
later as well. A charge that needs full power anyway keeps its natural start (live-like case: 38 %
at 00:00, target 100 % until PV — bulk from 00:00 or 00:15 alike).

"Battery charging off" (0 A charge current) and "no export" (export limit 10 W) were EEPROM writes, and so was
`feedin_priority` (work mode Feedin Priority): "cover the load from the battery, never charge it" is something a fixed VPP power
can't follow and no SolaX VPP mode offers (6 charges and discharges, 7 only charges). Since
2026-11-02 it runs as the solax-modbus integration's mode-8 loop "Enabled Feedin Priority": every fast
poll (2 s) the integration sets the push power to 0 while PV covers the house, else to the deficit
(down to the loop's minimum SoC = PV Control's hard floor, `min_soc_pct`) — RAM only, and when its
autorepeat ends it switches mode 8 off itself. The DP had started to pick it (instead of grid_only
with PV covering the house), and from spring it matters daily; community-maintained beats our own
loop. The apply script stops that loop before writing mode 8 itself, so the two never fight. The
integration's docs note the inverter sometimes drops to "Self Consume - C/D" by itself when the battery
is full; the loop writes mode 8 again at the next poll, so in-sync accepts that state while the loop runs
(else the reconciler would re-apply and block after 5 tries). The same day the two flags followed: "charging
off" is feed-in priority's meaning (the loop), "no export" the loop "Negative Injection Price" (PV into the
battery, then the PV limit lowered to the house load) — so the flags are part of the command's version
(`charge_enabled`/`export_allowed`) and the two automations that wrote the registers are gone. In the grid-charge,
grid_only and discharge modes the flags no longer reach the inverter (the export limit stays at 8 kW): a negative
export price with a grid charge runs force_charge_grid_only (PV 0 W) anyway. HA keeps state history for
~10 days only, and no log held the mode, so how often they run over a year was unknown; in
2026-10-17…26 neither ran once, while the work mode was written 249 times (117 force charges, up
to 71 writes on a seesaw day). DataLogger v9 logs the mode, its minutes and the EEPROM writes per
hour/day, so that question has an answer next year.

**Import cap** (`ImportCap/`, `SimulationInput.MaxGridImportW`). The SNE-G-V (BGBl. II 299/2026, from
1.1.2027; Linz Netz starts between then and 30.6.2028) bills a monthly power price on the month's
highest 15-min mean import (§3, §6): one ct/kW in Jan–Nov 2027, then separate rates for the
part up to 10 kW and above it (§6(2)). A single quarter-hour therefore sets the month's power charge. The connection capacity of an existing connection is max(10 kW, contract, mean of the two
highest monthly 15-min peaks of 2026) (§34); exceeding it can cost a one-time fee per kW (§18(3)).
Measured 2026-10-25 09:30: 9.50 kW on the utility meter (the inverter's counter: 9.20 — its 0.1-kWh steps, hence the wM-Bus meter first)
from force charge 7.45 kW + EV 1.92 kW + house; last winter's *hourly* means reached 10.3–13.6 kW.
The battery's grid charge is the one big load that can be turned down smoothly, so it yields first,
then the EV (on/off only), then warm-water starts. The limit goes out as a sensor and the user's
automation applies it, like every other PVControl output; `MaxBatteryChargeCurrrentValue` stays the
hardware maximum (the Solax number now carries the limit; the old `MaxBatteryChargeCurrentEntity`
YAML key never bound because of the property's spelling). The guard works on the meter's energy
so far, not on power: only the quarter's mean counts, so a short spike can be balanced within it.
Nothing reacts at once (EV automation 1 min, inverter write, ramps): one reaction time instead
of per-device rules. A counter that doesn't change is valid (no import), so a source only fails
when unavailable or frozen while a later one counts (NetDaemon has no `last_reported`).
The month's peak is restored at start from its sensor and from the DataLogger (`maxquarterimport`
of the month, the higher one): the sensor alone was read in the base unit (2.82 kW → 2820), failed the
plausibility check and every restart started the month over — 2026-10-28 it showed 0.00 kW while the
real peak was 9.60 kW (26 Oct 00:00–01:00, close to the cap).
A finished quarter is scaled to exactly 15 min (`QuarterImport`): it is counted from the last 15-s
cycle before its start to the first after its end, 0–30 s more, so up to 3 % high (9.72 instead of
9.56 kW) — and after a restart that overestimate won against the DataLogger's exact value. The live
guard keeps the unscaled count: a safe margin. (Review 2026-10-28/29.)
The warning and the health issue have their own line, `ImportCapWarnW`, above the cap: the cap is
already the guard's soft aim, kept clear of the 10 kW that the law counts. 2026-11-10 23:30 came out at 9.81 kW,
a quarter of one 10-Wh meter step over the then 9.8-kW cap during a full-power top-up charge. That degraded health for
an hour although nothing near 10 kW had happened. A warning should mean the margin to 10 kW is nearly gone,
not that the guard spent its budget to the last Wh.
The cap went from 9.8 to 9.9 kW (warning 9.95) on 2026-11-11, after 17 days of data (DataLogger
`maxquarterimport` from 10-25, every meter quarter from 11-01): one quarter over 9.8 kW, by 9 W, and the
capped quarters otherwise 50–250 W under. On steady nights the guard holds the cap to a few W. Its blind spot
is a load step in the last minute or two of a quarter, which it can't make up: a 3-kW step 60 s before the
end adds 0.2 kW to the quarter. The higher cap gains only ~0.1 kWh of cheap charge per capped hour (under
1 ct), but the rule applies from 2027 at the earliest, so the narrower margin is tested until then;
the SNE-T-V amounts (mid-December 2026, incl. the §18(3) fee) decide whether it stays.
A wM-Bus receiver that loses reception stays online and keeps its last value (2026-10-28: antenna
broken, telegrams down from every 5 s to every 10–20 s, gaps up to 200 s — still counting). Live, the
inverter's counter takes over once it counted 0.2 kWh more (`PriorityCounter.Failed`, health
"degraded"); the DataLogger's `maxquarterimport` took the first source with any reading and would have
logged 0 kW for a frozen meter — it now uses the same rule per period (`PriorityCounter.FirstWorking`).

**DataLogger periods are UTC instants** (`DataLogger.DuePeriods`). At the end of summer time
(2026-10-25) the logger stepped in local clock time: 01:59:59+02:00 + 1 h is the naive 02:59:59,
which .NET reads as winter time, so the summer-time 02:00 hour was never logged and the
winter-time row came out empty (0 Wh with real 0.8 kWh heat pump load). The night score and the
load model's training lost that hour. Hours are now UTC hours, days run from local midnight to
local midnight (23/25 h), history queries and `LastChanged` comparisons are in UTC, and
`ToISO8601` formats the instant with the offset valid then (the two repeated hours get +02:00 and
+01:00 stamps).

**What a kWh cost** (`SourceShares`, `PriceList.GetPriceOrMean`). The battery's average stored
cost and the extra loads' cost totals used two separate source splits: the battery counted a
whole charge delta at the import price as soon as the grid meter showed import (else free), the
EV split PV → grid → battery with the 15-min PV average against a 1-min grid average. Now both go
through `SourceShares` (PV first, then grid, the rest battery), and the PV surplus comes from the
meters' balance PV − load = battery charge − grid import, so only the 1-min battery and grid
averages are needed — the PV average lags the steep evening ramp, a grid charge at dusk would
have counted partly as PV. The import price is looked up with the same `GetPriceOrMean` as the
simulation's `NetGridCostVs` (mean outside the prices), and the € come from one function,
`SourceShares.Cost`, for all three: the only difference is its `pvPrice` parameter. Money paid
(battery average cost, loads' cost totals) passes 0 — PV is free. The average cost is per kWh *charged* (the
battery input counter); a load fed by the battery uses delivered energy, so the loads' totals price the battery
share at `SimulationInput.DeliveredPrice` = average ÷ round trip (0.355 → 0.39 at 0.95 per direction; measured
0.86–0.89, 2026-11-02 — until 2026-11-07 it was booked at the average, ~10 % too cheap). `NetGridCostVs` (behind the
slot prices of the warm water and the EV) passes the export price: per slot it costs the import
and earns the export (export = PV not used, a negative PV amount), which values PV by the export
it displaces — what using a kWh costs, rather than what was paid for it.
The heat pump's cost totals (`CostMeter`, 2026-11-09: the user's "as real as possible, taking PV/battery/grid
into account") price each increase of its counters with the **whole house's** mix: `ForLoad` with the whole house
load as the load makes its PV surplus the PV itself, so heat pump and the rest of the house share PV, grid and battery
in proportion — nobody first. The EV takes PV first (`ForLoad` with its own power): an EV session in the sun and the
heat pump are not split exactly against each other (the EV's PV is still in the house's mix); accepted, the EV runs
on PV rarely in the heating season. The house load is a 1-min average of the raw meter (with EV and heat pump; the
forecast's `_loadRunningAverage` subtracts both). A counter that blips to 0 and back reads as a reset, then its whole
lifetime total as one step: a step above 2 h at the consumer's highest power (`CostMeter.MaxStepKwh`, the same limit
as the EV's) is skipped as a glitch. Heating + warm water + standby = total, so the total costs more than the two parts.
The battery input counter is read in Wh (base unit) like the import/export counters, and all
three go through `CostTracker.CounterDeltaKwh`. The battery used its own copy that took the Wh
value as kWh: each 0.1-kWh step counted as 100 kWh, so the average swung between the grid price
(2026-10-21 00:00, 0.0001 → 0.317 €/kWh in one step) and 0 (07:33 → 0.0056) instead of blending.
The cost log's quarter rows (`costs` table) book the lifetime counters through
`CostTracker.CounterBooking`: an unreadable counter keeps the last total and books 0. The export
side used to ignore a failed read, so a dropout at a quarter boundary stored total 0, a large
negative export, and the next row booked the whole counter as export (review 2026-10-28; the
import side already fell back via `PriorityCounter`).

### Tariffs switch per quarter, from a switch time (2026-11)

From 2026-11-17 the supplier lets the contract change between a fixed price and the quarter-hourly
spot price (and the feed-in is paid at a monthly market value, published the month after). The
tariff therefore became an HA select instead of a YAML flag, but only the *choice* — the prices stay
in `PVControl.yaml` (values or HA entities), one place per price.

- **Each quarter by the tariff in force then, not one tariff for the whole list.** The plan always
  reaches past midnight (after ~13:00 to the end of tomorrow). A single "current tariff" would price
  tomorrow with today's contract until midnight, or — switched in the evening — today's remaining
  quarters with tomorrow's. `TariffSchedule` keeps the active and the chosen tariff and the switch;
  every price list is spliced at it (`TariffSchedule.Prices`).
- **The switch time is a setting (`TariffSwitchTime`, 00:00).** When the supplier's change takes
  effect wasn't known when this was built; one value covers another rule.
- **Estimate first, then splice.** Tomorrow's unpublished quarters are estimated from the day before
  (`PriceList.WithEstimatedPrices`). Spliced first, a market tomorrow would be "estimated" from
  today's fixed price (flat), a fixed tomorrow from today's market (with a premium a known price
  doesn't need). So each tariff's full list is estimated on its own, then spliced
  (`PriceManager.ImportForPlanning`). With nothing pending the result is the old list,
  quarter for quarter.
- **The cost log prices the booked quarter, not "now".** It books a quarter just after it ends —
  at 00:00:xx the 23:45 quarter, after the roll already. So the schedule keeps the tariff before the
  last switch and its time (`Previous`, `Since`, attributes `previous`/`since`): a quarter before the
  switch keeps its tariff, also in the catch-up row after a restart across midnight.
- **A choice without its price setting is refused.** The select is one click in HA; `Fixed`
  without a fixed price (or export `Market` without its sources) would plan with 0 €/kWh.

### The cost log's base price changed its unit (2026-03-21)

`costs.baseprice` (and the other price columns) were stored in ct/kWh until 2026-03-21 21:15 and in €/kWh from then
on (found 2026-11-12 in a Fair vs Spot backtest: a 100× jump between consecutive rows). The old rows stay as they are;
whatever reads prices from before that time converts them (÷ 100).

### Under the fixed tariff: normal, the loads by the market (2026-11-15)

The user's rules for Fair (fixed import, Sonne feed-in also flat): never a grid charge, the battery only for the house,
mostly normal; the preferred reserve only when enforced (the outage reserve). Planning "as if market" and forcing the
output to normal was rejected: the plan would assume charges that never happen (SoC forecast, the loads' battery
supply, the advisor's snapshot) and the floor's protection would be gone. Instead the DP plans with the real flat price
and two rules where the fixed tariff is in force — no hold, the preferred minimum = the absolute one unless enforced —
and with those the price alone leaves nothing to buy. Probing first showed why rules were needed at all: at a flat
import with the old market feed-in (up to 0.33 € > 0.2654) the DP bought to sell (correct, but gone with Sonne), and the
preferred reserve and the floor (below) drove holds and charges. The EV plans on the market's prices: its timing is free at a
fixed price, so the snapshot holds the placement a switch wants — the advisor's market run is fair without re-running
PVControl's load search. The price limit is checked against the price paid (`SimulationInput.PaidImportPrices`: on the
market's 45-ct evening the EV was held back by the 40-ct limit while Fair costs 26.5). The warm water stays on the prices
paid: its planner trades the tank's standby loss against price differences, and heating early for a "cheap" market
quarter would cost real kWh at the fixed price (its placement under the market run is therefore Fair's). Scenario runs (5 live snapshots × PV 0/1/3×, Fair vs Spot, a spot day 15 and 25 ct
cheaper): Fair always normal only; Fair won every recorded November day; at −25 ct (40–44 of 96 quarters under Fair) the
advisor chose the market, the DP charging in the cheapest quarters (Ø 0.17–0.18 €).

Two cloud reviews (2026-11-15) sharpened it: the hold ban is only where the fixed tariff runs to the plan's end
(`FixedImportUntilEnd`) — before a switch to the market a hold at the fixed price can pay for a dearer morning (the
advisor's market run from Fixed overstated the market's cost without it); the end rule is off wherever nothing is kept
above the floor (also the market with the preferred minimum at the floor); the charge reasons judge the preferred
minimum in force at the low (`DpSteering.ReasonOf`); and the tariff schedule's state is one immutable value swapped by
the select (`TariffSchedule`): it was changed in place on another thread, so a plan could read prices and fixed
quarters — or a single list — from a half-made choice; a plan takes one `Copy()`.

**Enforced: holds only at the floor (2026-11-17).** The first morning on Fair with the preferred minimum enforced (20 %,
battery 63 %) the plan held at 61 %, 58 %, 34 % and 30 % with normal in between — 57 holds in eight blocks. At one price
everywhere a hold above the floor only moves *when* the grid is used, not how much: a tie the DP broke by its state grid.
Making normal stop at the enforced floor in the model was not an option: plain normal runs as Self Use, down to the
inverter's own minimum (only the feed-in loop takes `min_soc_pct`), so the hold is what keeps the enforced floor. So
`HoldOnlyAtFloor`: under the fixed tariff to the plan's end with enforce on, a hold only in a quarter where normal would
end under the floor — also with weak PV (the 1-% rule kept the hold out of tomorrow's dull morning, the DP kept the floor
with a 216-Wh grid charge, and the price-block rule, the whole flat day being one block, started it at once). Result on
the snapshot: normal down to 21 %, one hold block to the PV, the same cost (1.6912 €); one normal quarter is left inside
the block (00:00), the last part of a percent the 18:30 quarter's draw would have taken under the floor.

The floor check judges the whole quarter, in the running one too (2026-11-19). 19:24 a top-up left ~1 % above the floor;
then grid_only at every quarter's start and normal 6–7 minutes in, 19:28–20:24 nine switches: the check took normal's
draw over the running quarter's rest, which no longer reached the floor, and the keep-mode rule may only keep a hold
the check allows. Like the hold and charge rules on 2026-11-08, it now reads the quarter's whole forecast
(`QuarterEnergyWh`) from the energy now: a hold chosen at the quarter's start stays to its end. What's left above the
floor (under one quarter's draw) stays in the battery.

A running load counts over the whole quarter (2026-11-21). 09:14–11:30, the EV at 1.8 kW from the battery at the floor:
20 switches — the hold at each quarter's start, normal 9–11 minutes in, the EV drained the battery under the floor, four
grid top-ups. The load search starts a running session "now", so the whole-quarter check (`QuarterEnergyWh`) saw only
the EV's last minutes. A load running now counts from the quarter's start there; and in the rest of the running quarter
(`SlotEnergyWh`) a load counts from now once — it had been the slot's overlap × the rest's fraction, so a session
starting now was shortened twice (6 minutes of the EV counted as 2.4). One helper (`SimulationInput.ExtraWh`) for
both. The load search takes the plan's time (`baseInput.StartTime`), not the clock again: a session it starts "now" must not start a few ms after the plan does, or it doesn't count as running in exactly the cycles the search runs. The live PV correction can still move the running quarter's PV across the line within the quarter (a cloud): a
single switch, not a flip-flop.

**A new quarter keeps the running mode until the DP has planned it (2026-11-22).** 13:30:01–13:30:15 feedin_priority
between two normal quarters, nothing else changing: the DP runs in the background after the cycle, about once a minute,
so the first cycle of a quarter steers by a plan computed in the quarter before — where the new quarter was a future one,
planned freely (feedin_priority a fraction of a cent ahead of normal at PV ≈ load), without the keep-mode hysteresis
only the running quarter gets — and the command's slot was looked up with a second clock read (`ProposedState`, now
`ProposedStateAt(now)` with the cycle's time): the cycle of 13:29:59 took 13:30's slot. The fresh plan, 14 s later, kept
normal. Now the running quarter keeps the running mode while the plan's running quarter (its first slot — not when it
was computed) is an earlier one (`DpSteering.KeepRunningUntilReplanned`), only between normal, feedin_priority and
grid_only (a charge starts and ends as planned), and the DP is due at once then (`DpShadow.PlanFromAnEarlierQuarter`):
the keep lasts until the next cycle's plan, not up to a minute. With one time per cycle a cycle stamped just before a boundary (13:29:59) stays in the quarter before, so any planned change at a boundary — a charge too — can come one cycle (~15 s) later; the keep adds at most another cycle for normal/feedin_priority/grid_only — and at most a minute into the quarter (`KeepAtBoundary`: a failed DP run doesn't freeze the mode). One time per cycle: the simulation takes the cycle's time too (`RunSimulation(now)`) — started after a boundary under a cycle stamped before it, it lacked the cycle's slot and `SteeredState` fell back to its first slot, the next quarter's.

**The phantom floor penalty (2026-11-21).** On the 17th a plan's floor penalty (0.156 €, 3 ct a quarter) looked like
harmless rounding; at 10:30 on the 21st one carried 0.625 €, and the 17th's 18:00 snapshot replayed before this fix
2.16 €. The forward pass takes each later quarter's action from the nearest DP state:
2353 Wh lies at state 2362 Wh, from where normal ends at 2305 — above the floor, so the table says normal; at the exact
2353 Wh it ends at 2296, 8 Wh under. The plan then held there for hours, and the exact evaluation charged the floor
penalty every quarter (the DP itself, on its states, saw none). The plan totals feed the charge-now comparison and the
tariff advisor. Now the forward pass holds where the action would end under the effective floor at the exact energy and
a hold is allowed (not a charge, not a forced first action); the flows and the cost table are unchanged. Of 240 snapshot
plans (all enforced ones under the fixed tariff — market + enforced wasn't among them) only those two changed: the penalty to 0, the grid cost identical (the 49 Wh above the floor used later). Loosening
the evaluation's tolerance instead would have hidden the check that found it, and left the plan under the floor.

### The floor cost a phantom euro (2026-11-15)

Found while banning holds under the fixed tariff — the DP then charged at 66–75 % in the evening at a flat price. 12 %
of 11520 Wh is 1382.4 Wh: the floor rounded up to 1383, the DP's energy step there down to 1382, and the floor penalty
judged whole % — 1382 Wh was 11 %, a full 1 €/quarter for a battery exactly at the floor; its rest table jumped ~1 €
between 1383 and 1412 Wh. Under the market the DP had dodged it by holding at 12–13 % (the "grid_only at the floor" in
the plans, taken for ties). Three fixes, one cause each: the floor and band penalties from the exact SoC (with 0.01 %
for the Wh rounding), the DP's steps rounded up like the floor (a step's value never blends the one under it — that
one carries every later quarter's penalty: 0.35 ct per quarter at 1382.4 → 1382), and a discharge to the floor ends at
it, not 1 Wh under from the loss's rounding (`NextEnergyWh`, shared by the greedy simulation and the replays — they end
at the floor too; a real deficit in a replay still goes under, except one of exactly 1 Wh). After it the
fixed-price plan costs exactly what it costs without any floor penalty. Under the market the effect is small (16 live
snapshots before/after: the same first-quarter mode in all, mode counts ±0–2 in most, grid cost ±1 ct in 14; the
holds there are price-driven, not the phantom): the evening runs to the floor and holds there until the cheap night
charge instead of a top-up to the preferred minimum first (DpDeviationTests' evening: no 21:00 charge to 20 % any more
— a hold doesn't cost the band, the user's 2026-10-31 rule: a stretch to a cheaper charge may use the reserve). Rounding `WhToSoc` half up was considered and rejected: every SoC shown and
simulated would shift by up to 0.5 %, and the cliff only moves to x.5 %.

### The planner became its own library (2026-11)

A tariff advisor (Fair vs Spot for tomorrow) has to plan "what if" with the same DP — as its own plugin, without a
second copy of the planner. The simulator and the DP never used PVControl's statics (only their `SimulationInput`),
so they moved to `src/Planning` unchanged (namespaces too) with the few types they plan with; `DpShadow` stays (config,
DB). The host ships the library like Common, so all plugins share one loaded copy; the other plugin gets PVControl's
current situation from the `ForecastSnapshot` it already saves each quarter — no call into PVControl at run time.

For that the snapshot also carries every import tariff's own planning list (`TariffPrices`), not just the plan's
spliced one: with a choice pending, the plan's list already prices tomorrow with the chosen tariff, so neither
candidate could be rebuilt from it. A tariff without a usable price is left out instead of priced at 0 (it would
"save" everything). The DP options go in too — the advisor must plan with PVControl's, not the defaults. The table's
SQL moved with it (`ForecastSnapshotStore`): one reader, the latest row only (the DB is ~10 MB).

The advisor compares **money, not the planner's objective**: `PlanCost.Total` values the energy left at the end at
each list's own refill price (a half-full battery is worth less under a cheap fixed price than under a winter spot
price), and its band/floor penalties aren't paid. So each plan counts its grid cost over the whole horizon — tonight's
charging already depends on tomorrow's tariff — plus the end energy at today's refill price for both. The advice is
relative to today's tariff, not one already chosen for tomorrow: the supplier allows one change a day (as far as known,
2026-11). It judges 13:00–20:00 only and then keeps its result: the user decides in the evening and wants one
answer for tomorrow, not one that drifts with the night's forecast; a failure late in the window must not replace it. Backtest on the cost log (2025-06 to 2026-11, energy only): Spot 535 €, Fair 618 €, the better one each day
472 € (43 switches); with a 0.30-€ threshold 474.5 € in 7 switches — hence `MinSavingEur` 0.30.
The extra loads are where PVControl planned them — the EV by the market's prices under either tariff, the warm water by
the price paid (see "Under the fixed tariff" above), so neither run needs PVControl's load search again.

---

## HA entity auto-creation

`PVControl.RegisterControlSensors()` creates all dynamic sensors/selects/numbers via MQTT.
For each schedulable load:
- If `Mode` not in YAML → creates `select.pv_control_<slug>_mode`
- If `TargetLevel` not in YAML → creates `number.pv_control_<slug>_target_level`
- Always creates `binary_sensor.pv_control_<slug>_charge_now`

`<slug>` = `Name.ToLower().Replace(' ', '_')`, e.g. `"EV Charger"` → `ev_charger`.

For the warm-water tank (`WarmWaterController.RegisterEntitiesAsync`, slug from `WarmWater.Name`,
`"Warm Water"` → `warm_water`):
- `select.pv_control_warm_water_mode` (Off / PlanOnly / Auto, default PlanOnly)
- `number.pv_control_warm_water_comfort_temp`, `number.pv_control_warm_water_boost_temp`
- `button.pv_control_warm_water_boost` (until 2026-10-20 a switch, removed on startup; boost state in `sensor.pv_control_warm_water_plan`)
- per comfort period: `time.pv_control_warm_water_<period>` and `switch.pv_control_warm_water_<period>_enabled`
- `sensor.pv_control_warm_water_plan` — next heating as state; plan, automatic forecast, costs,
  temperature forecast, model and control reason as attributes (see README)

All command entities are handled by `WarmWaterController.HandleCommandAsync` (called from
`PVControl.UserStateChanged`), which echoes the value and requests a replan.

## SQLite driver for LinqToDB (`Db/SqliteOptions.cs`)

Every LinqToDB connection goes through `SqliteOptions` (`UseSQLite(…, SQLiteProvider.Microsoft)`; linq2db 5 called it `UseSQLiteMicrosoft`), never the plain `UseSQLite`. The
plain one picks the driver by looking for its assembly next to linq2db.dll and otherwise takes System.Data.SQLite.
On 2026-10-29 the plugins stopped carrying copies of what the host provides; Microsoft.Data.Sqlite then lay only in
the host's folder, linq2db (PVControl's own) in the plugin's, and PVControl failed to start ("Cannot load assembly
System.Data.SQLite", 17:39–17:46, rolled back). A reproduction with the plugin layout showed the plain call failing
and the explicit one working; `SqliteOptionsTests` pins the explicit choice (in the test output both assemblies lie
together, so the detection itself can't fail there).
With linq2db 6 (2026-11-07) a `DateTime` went into the cost log as "2026-11-07 15:00:00.000" where every earlier row
had "… 14:45:00"; `EnergyCostDb` converts its timestamps to text in the old format (`TimestampFormat`), so the column
keeps one format for queries that match the text (PVControl itself only sorts it, which worked either way).

## Preferred minimum SoC: a band the plan keeps, not a second hard floor

Until 2026-10-30 every floor decision used the floor in force: the preferred minimum only with
`switch.pv_control_enforce_preferred_soc`, otherwise the absolute one (the inverter's 10 % + 2). Without enforcing,
the preferred minimum didn't count in planning at all. That night the charge at 03:00 (0.39) only aimed for the
absolute 12 % at the morning low (+ ~2 % forecast margin); a heat pump heating run at 07:05 (these runs come at
different hours every morning, 0.4–1.4 kWh — no hour-of-day forecast places them) drained the rest, and from 07:28
the house imported at the morning peak (0.50). Now (`EnergySimulator.SoftBandPct`): the band between the absolute
and the preferred minimum takes the place of the forecast margin — planned for and charged like it (only in cheap
quarters, under the price limit, and here also only where cheaper than holding through the low incl. losses), but
the hold (`grid_only`) stays at the hard floor, so an unforeseen load may use the band. Planned loads keep the
preferred minimum (`IsOvernightMinSocOk`, the Priority SoC gate): they are foreseen. Enforced, the preferred minimum
is the hard floor with the forecast margin on top, as before. The older scenario tests pin an enforced 12 % floor —
the semantics they were written for.

The hold at the hard floor is released only `HoldReleasePct` (2 %) above it: at the bare floor the live SoC's 1-%
steps switched normal/grid_only every 15 s (2026-10-30 07:44).

## App instances after a reconnect to Home Assistant (`AppSubscriptions`)

On 2026-10-29 21:51 Home Assistant closed the connection; on reconnecting NetDaemon reloaded every app: new
instances, the old ones disposed. It ends an app's HA state subscriptions and its scheduler with it — not the
subscriptions on singletons. PVControl's MQTT command subscriptions (the entity manager is a singleton) stayed alive,
so every command after that also reached the old instance: it ran with its state of 21:51 and booked a cost row
stamped "22:00" with all the import since 21:45 (counted twice), published its old inverter command (`seq 150`,
applied 07:46:36) and stale health ("weather 20:53"). PVControl and HeatingTest now register their command
subscriptions with `AppSubscriptions` and end them in `DisposeAsync`; handlers return once disposed.

It had happened before: the cost log has rows booked afterwards with older timestamps after the Home Assistant
restarts of 2026-10-25 07:15 (a row "08:00" with 6.2 kWh booked at 09:15) and 2026-10-27 08:50 ("06:15", "09:00",
"12:15" twice). The old instance only acts on a command, and the frequent deploys of those weeks ended it soon;
2026-10-29 was the first night with no deploy after a restart. A second live instance is now a health error
(`HealthChecks.Instances`: PVControl counts its instances, created minus disposed).

The same day the plan let the battery dip to 17 % from 21:15 and refilled at 23:15: every price was above the
0.35 force-charge limit, and refilling after the dip (0.394) was a little cheaper than charging at midday (0.401).
The preferred minimum is now a planning constraint independent of the limit (`PreferredBandChargesNow`): kept in the
cheapest quarters before the dip, but never in a quarter above the coming 24 h's average price — a dip the forecast
only sees late, with peak quarters before it, isn't bought there. The band's own target (`PreferredBandTargetSoc`)
covers only until PV lifts the battery back to the minimum or a quarter as cheap as now comes after the dip — buying
the whole night at midday would only move energy to a dearer quarter; the floor's deficit target
(`DeficitChargeTargetSoc`) also ended its window at the dip when the look-ahead only fell after it (tomorrow's PV
lower than tonight's start). A band-only charge carries the reason GoingUnderPreferredMinima, which selects that
target. Once below the minimum there is no dip ahead to keep: refilled in the cheapest quarters of the coming 24 h,
not while PV charges the battery (live 2026-10-21: a SoC dropout read as 0 % would otherwise have bought from the grid
while PV was filling the battery).

## DP shadow: a global plan next to the greedy one (`Optimizer/`)

The greedy simulation decides quarter by quarter and solves the next low at a time: on 2026-10-30 it charged at 23:00
for the morning and again at 03:00 for the next evening's dip, which only came into view after 23:00 had passed in its
run. A dynamic program plans the whole horizon at once instead. It runs as a shadow (computed, published, logged, never
steering) to compare before anything changes: the greedy rules are robust against forecast errors, an optimizer uses
the forecast to the last %, so its value has to show over weeks of real days. Choices:
- **DP, not LP:** the flows are non-linear (SoC-dependent VPP limit, efficiency, discrete modes, import cap); a DP
  takes them from the simulation's own `ComputeEnergyFlows` per transition, needs no solver and no native library, and
  `WarmWaterPlanner` already is one. 0.25-% SoC steps keep the rounding of small quarters below a few cents per plan.
- **One cost model (`PlanEvaluation`):** the DP's objective is exactly what the greedy plan is judged by — grid cost
  (`SimulationInput.GridCostOf`, also behind the simulation's `NetGridCostVs`), penalties below the preferred minimum
  and the hard floor, the energy left at the end at the mean price after the round trip (without it a plan empties the
  battery at the horizon's end for free).
- **The band as a penalty**, not a rule: 0.0005 € per % and quarter ≈ 1.7 ct per kWh of reserve and hour. The reserve
  may bridge an expensive time to a clearly cheaper charge — an evening peak at 0.51 before a night at 0.39 saves
  ~12 ct per kWh over 2 h against ~3.5 ct for the reserve — but isn't used for fractions of a cent (tonight's 23:00 at
  0.394 vs 04:00 at 0.390). It started at 0.005 (≈ 17 ct per kWh and hour): then the DP kept the minimum by buying
  in the evening peak at 0.48 two hours before the cheap night (the user, 2026-10-31: stretching an expensive time to
  a cheaper charge may use up the preferred minimum). The penalty is the knob the shadow's log can calibrate.
- **Same input:** the DP plans on the greedy run's `SimulationInput` (forecasts, prices, planned extra loads), so
  both plans differ only in the battery decisions. Extra loads stay planned by the greedy logic for now.
- **The end value at the refill price:** at first the energy left at the end was valued at the mean import price
  (peaks included) — the first live run (2026-10-30 12:17) bought 5.5 kWh at 0.41 at the horizon's very end, for
  after it, and "saved" 0.52 € on paper while paying 3.4 € more to the grid. Now it is worth what refilling it costs:
  the cheapest import price of the horizon's last 24 h after the round trip.
- **The horizon ends at least at the preferred minimum (`PlanEvaluation.EndShortfall`):** the refill-price end value
  alone let the plan slide under the preferred minimum at the horizon's end (live 2026-10-31 evening: tomorrow
  midnight under 20 %, the next cheap night lies beyond the horizon). The plan is redone every few minutes and the
  horizon moves on at midnight, but a plan that counts on an empty battery at its end isn't one to show or follow
  (the user, 2026-10-31). Each % missing at the end costs the hard floor's rate — practically a rule, still solvable
  where it can't be reached; it applies with an enforced floor too and judges the greedy plan the same way.
  Measured from the exact SoC (`Soc.FromWhExact`), not whole %: rounded down, a plan ending at 19.9 % paid the full
  1 €, while the DP, whose states lie between whole %, expected only part of it — replans a few minutes apart differed
  by exactly 1 € (live 2026-11-02 06:00, the situation is test data).
- **VPP over bulk when it charges as cheaply — a tie rule, not a cost (`DpOptions.TieEur`, 0.01 ct):** the 2026-10-31
  19:45 plan charged 04:30 VPP and 04:45 bulk; VPP from 04:15 in the same hourly price block cost exactly the same and
  the DP took bulk by the float's noise. First a cost of 1 ct per bulk quarter broke that tie — too much: on 2026-11-02
  the 23:00 hour (0.394) was full on VPP, running the house on the battery until 22:00 (0.444) and refilling with bulk
  saved ~2 ct, and two bulk quarters' 2 ct held the battery from 21:00 instead (the user: bulk is fine where VPP can't
  get it into the price slot). Now equally cheap actions (within 0.01 ct) go to the earlier one — VPP before bulk.
- **One path per charge block (`DpSteering.BlockPaths`):** the DP chooses the path per quarter and may alternate
  (bulk, VPP, bulk, VPP); every switch between Manual Mode and VPP writes EEPROM. A contiguous charge block runs bulk
  only where VPP falls short of its planned charge by more than 1 % SoC — the DP also tips single quarters to bulk for
  a few Wh (2026-10-31 04:45: 1213 Wh, VPP 1196), the next replan takes up such a rest (the user: no bulk if VPP is
  enough); otherwise VPP. A running charge keeps its path for its block (as in the greedy simulation); the import cap throttles bulk's current, it never switches the path. With
  quarter-hourly prices (the user's next spot tariff) bulk gets more frequent — 2–3 EEPROM writes per charge, the only
  ones left (2026-11-02: the rest runs in RAM).
- **Interpolated, not rounded:** the cost of the rest at an exact energy is interpolated between the two grid states
  around it; rounding to the nearest state turned every quarter's small drain (100 Wh = 3.47 steps) into 3 steps, the
  DP believed the battery lasted longer and its plan came out dearer than the greedy one under the same model — the
  test that the DP is never dearer caught it. Penalties use the whole % the simulation and the evaluation use.
- **Its own predicted-SoC sensor** (`sensor.pv_control_dp_shadow_predicted_soc`, the greedy sensor's format): together
  with the comparison it would pass the recorder's 16 kB attribute limit.
- **The planning situation per quarter (`ForecastSnapshot`):** the shadow compares both plans from the greedy run's real
  state only — the DP never lives with its own decisions (a large night charge it plans is not there the next morning),
  its savings of overlapping horizons don't add up, and both are judged against the forecast. A replay needs the
  forecasts as they were: every quarter the whole simulation input is stored (gzip JSON in `dp_shadow.db`, its own DB
  and not the recorder — beyond the 16 kB attribute limit, purged after 10 days, and HA's DB is large already). A test
  pins that the stored input rebuilds exactly the same simulation and DP plan.

## Choosing the planner (`select.pv_control_planner`)

From 2026-10-31 the DP plan can steer (the user preferred its plans to the greedy ones after a day of the shadow,
before the planned evaluation). The command chain derives everything from one list of slots — the current quarter
(`HouseEnergy.ProposedStateAt`) and the next grid charge (`InverterCommand.NextCharge`) — so the DP plan is handed over as
such slots (`DpSteering.ToTimeline`) and override, minimum run, import cap guard, bulk/VPP path and
the HA reconciler stay exactly as they are. The greedy simulation keeps running every cycle: the EV and warm-water
planning, the predicted-SoC sensor and the comparison need it, and it is the fallback — a DP plan older than 10 min
(a failed or hanging run) never steers, the greedy plan takes over and health says so. After a restart the first cycle
had no DP plan yet, so it published the greedy plan's command for one cycle — and a greedy force charge in it was held
for the minimum run (1 min) whatever the DP said. The first cycle therefore waits for the first DP run (2–4 s; once per
start, at most 30 s — a failed run then falls back as above) before it chooses (`DpSteering.WaitsForFirstPlan`), which
was simpler and safer than restoring the last published command from HA. While the DP steers it runs
every minute (~1 s in the background) so a changed SoC or forecast reaches the command quickly. Known gap: the DP's
actions are normal, feedin_priority, grid_only and grid charges only — negative-price handling and opportunistic discharge exist in
the greedy rules only (the battery top-up is a goal of the DP since 2026-11-10).

### The DP's reasons

The first evening the DP steered (2026-10-31) every charge and hold showed `DpPlan` — the user wants to see why. The
DP has no rules to name, so the reason is read from its plan afterwards (`DpSteering.ReasonOf`): take the rest of the
charge or hold off the battery and look at the plan's low until the battery is filled again — under a minimum, the
quarter protects it; otherwise it is a price decision. A whole block counts, not one quarter: the last quarter of a
night charge alone never matters, the charge does. The DP's reasons are their own enum values, not the greedy ones:
the greedy simulation reads the running mode's reason (`IsNeedCharge`'s hysteresis, the floor hold's release margin)
and would otherwise take a running DP charge for its own NeedToCharge. Appended to the enum — snapshots and the
published command store it as a number.

### feedin_priority instead of grid_only in surplus quarters

On 2026-11-02 (battery 86 % at 07:00, full by the afternoon anyway) the DP held the battery with grid_only at 08:45 and
14:00 at 0.50–0.51: PV covered the house, so the hold only exported 36 Wh each at the morning's export price instead of
storing them and exporting the same energy at midday's lower one — 0.1 ct. On quarter averages that's free; within the
quarter every dip of PV under the house load is bought from the grid. feedin_priority has the same quarter flows (the
surplus exported, nothing into the battery) but lets the battery cover the dips, so it is a DP action listed before
grid_only — equally cheap actions go to the first. The inverter then has to run it without EEPROM writes: the solax-modbus
mode-8 sub-mode "Enabled Feedin Priority" (RAM), not the work mode "Feedin Priority".

### Conversion losses in the plans

The flows (`EnergySimulator.ComputeEnergyFlows`) were lossless: 1 kWh charged from the grid stored 1 kWh, 1 kWh of load
took 1 kWh out of the battery. The greedy rules correct for the round trip where they compare (`ChargingBeatsHolding`,
`NetGridCostVs`), the DP only valued the energy left at the horizon's end after the round trip — within the horizon
"charge now, use later" was free. With a flat price (the fixed-price contract from late 2026-11) every grid charge was a
tie and the DP charged in 8–19 tiny quarters; with market prices it bought spreads under the loss (2026-10-31 night:
0.396 to avoid 0.412). Measured 2026-11-02 from the DataLogger: the inverter's battery counters plus the SoC change give
0.86–0.89 round trip per month (Aug–Oct; incl. the battery's standby draw), night charges store 92–96 % of the counted
charge; the inverter's AC↔DC conversion isn't measurable (house load is the inverter's balance figure). So 0.95 per
direction stays. The losses live in `SimulationInput` (`StoredWh`, `DrawnWh` and their inverses, `NextEnergyWh`). The
end value is what the energy delivers after the discharge loss at the refill price.

The DP planned with them from 2026-11-02, the greedy simulation stayed lossless until 2026-11-07: losses in its flows
alone sized charges too small (its look-ahead and charge sizing still counted 1:1 — repeated charges, spills; 11 greedy
tests). Lossless, it planned the night 1:1 and ran under the hard floor once the losses were counted: replayed against
the real battery, 119 of 149 live snapshots (2026-11-04…07) went under 12 %, down to 0 %, and 140 ended under the
preferred minimum (median 12 % short) — in reality the inverter stops at the floor and the next replan buys it later.
`BatteryLosses` is now the default and the look-ahead (`ComputeBaseFutureSoC`: a surplus stored × 0.95, a deficit
drawn ÷ 0.95), the charge sizing (the energy a target needs in AC: `ChargesBulk`/`BlockChargeWh`,
`ChargesInCheapestQuarters`, `VppNowBeatsBulkLater`) and the negative-export room use the same helpers as the flows.
Same 149 snapshots: none under the floor (lowest 12.0 %), 33
end under the preferred minimum by a median 0.26 %; 0.6 kWh more charged per plan, 3.5 charges instead of 3.0; cost
without the penalties 4.79 € per plan against the DP's 4.61 € (the lossless 4.59 € only looked cheaper: it was the energy
under the floor). The DP's lead that is left is its battery value — when holding is worth more than using; the greedy
rules have none. Runtime unchanged (3.4–3.6 ms per simulation; the EV and warm-water planning run dozens per cycle,
which is why they stay on the greedy simulation and not the ~2 s DP). `NetGridCostVs` now counts the discharge loss in
the flows and the charge loss in the refill (`StoredPrice`), on the exact end energy (`SimulationResult.EnergyPathWh`,
the replay of the flows): with whole % a 135-Wh difference vanished and one EV start looked 4 ct cheaper than another.
A real effect it now shows: a grid session's hold moves the house's load off the battery in that window, saving its
round trip — a start where the battery would otherwise carry the house is worth that much more. Tests that pinned a
rule's threshold on lossless numbers (a trough at floor + margin, the 99 % boundary of a spring day) were re-derived
with the losses; the session threshold tests run without house load, so their starts differ in price only.

A battery held at the floor showed 11 %: `Soc.ToWh` cut 12 % of 11 520 Wh (1 382.4) to 1 382 Wh, which `Soc.FromWh` read
back as 11.99 → 11 %. The greedy plan's holds were drawn at 11 % and `PlanEvaluation` judged every such quarter 1 % under
the floor (live 2026-11-07 20:45: 38 € of floor penalty in `greedy_total_eur` for a plan that never left 12.000 %; 50 of
the 149 snapshots). `Soc.ToWh` rounds up since, so every whole % reads back as itself.

### A hold within the PV period needs a 1 % deficit

With the losses the DP still held the battery at 08:30 and 14:15 on 2026-11-02 (0.53) where PV was 2 Wh short of the
house load — on quarter averages a saving of 2 Wh, within the quarter every dip of PV is bought from the grid while
feedin_priority would cover it from the battery. Within the PV period (`SimulationInput.IsInPVPeriod`) grid_only is
therefore only an action where the house's deficit under PV would draw at least 1 % SoC in the quarter
(`BatteryDpPlanner.HoldAllowed`; the user's threshold, 2026-11-02); outside it every hold stays possible — at night
everything comes from the grid or the battery anyway, and holding there is what saves the battery for the dearer day.

### A reserve for a load above the forecast (`LoadMargin`)

The DP plans with the forecast as if it were certain, so its optimum is "exactly enough": on 2026-11-02 it planned to
arrive at the cheap 23:00 hour at 19–20 %, with no midday dip the next day. A load above the forecast then reaches the
floor early and the rest is bought at 0.44–0.53 — about 14 ct per missing kWh against ~1 ct of round-trip loss for a kWh
of reserve bought cheap. The weather model's night error over its 11 scored nights (2026-10-22…11-01): median +6 %,
80th percentile +15 %, worst +28 % (low in 7 of 11 nights). The planning input's house load is raised by that 80th
percentile (`NightForecastTracker.LoadMargin`, recomputed from the last 30 nights, 0–30 %, the YAML's `LoadMarginPct`
until 7 are scored) where it is built (`HouseEnergy`), so the greedy simulation and the DP plan alike and their curves
compare (first only the DP had it); extra loads (EV, warm water) stay as planned. With the load as forecast the battery runs above the plan and
the minute's replan uses it; that night the charge bought 1.4 kWh more and the battery went into the expensive day at
77 % instead of 66 % (~6 ct round-trip loss if not needed). Both plans' grid costs (`grid_eur`, `dp_grid_eur`) contain the
margin's assumed load, so they read higher than the money really spent.

### Holds on a dull day, and the running mode on a tie

2026-11-03: prices flat at 0.50 until 21:00, the battery (60 %) too small to reach the 23:00 charge — the DP buys
~3 kWh in the 0.50 hours either way and placed the holds in their "cheapest" quarters (0.497 vs 0.510). Worth tenths of
a cent, so every minute's replan moved them: 9 normal/grid_only switches in 1.5 h. And they fell into daylight: the
1 % hold rule only applied in the PV period (`IsInPVPeriod`: PV forecast above the load), and with a forecast of 330 W
against a 700-W load (with the margin; 600 W without) there was none — while really PV (570 W) covered the house
(515 W) and every dip was bought at 0.50. Two changes: the 1 % rule applies in every quarter with PV forecast
(`HoldAllowed`), and in the current quarter the running mode (normal, feedin_priority, grid_only) stays while the best
action is cheaper by no more than a set amount (`DpOptions.KeepModeEur`, then 0.1 ct, `FirstAction`) — a hysteresis on that quarter
only, the rest of the plan stays free. Two consequences: a force_charge that stores under 1 % is a hold under
another name (the battery doesn't discharge) — with holds ruled out the DP had used 1–34-Wh "charges" in their place,
so the same rule applies to them; and a charge block's VPP check counts the free quarters at the block's price next to
it (the user's rule is "bulk only if VPP can't get it into the price slot"; the next replan charges there).

The hysteresis is 1 ct since 2026-11-10: 21:13–21:25 the DP switched grid_only ↔ normal four times at 0.1 ct. Holding
at 0.457 or running normal was worth under 0.8 ct for the whole night, and the sign changed with the start minute and
1 % of SoC: the 23:00 hour charged at the import cap, so whether the plan also bought the 22:45 quarter (0.416, plus
the charge start) flipped between replans — a whole quarter on or off is a step in the cost, not a slope, and an armed
top-up whose goal binds (78–82 % by 07:00 under the 0.45 limit) made the steps larger (±0.6 ct; ±0.2 ct without).
Replayed from the stored snapshots the running mode stayed in every minute at 1 ct. It costs at most 1 ct per quarter
where the other mode really is a little better — the same scale as the charge start and the deviation cost.

Both 1 % rules are per quarter, and the running quarter is judged whole. The DP replans every minute on the running
quarter's rest (`SlotFraction`), and the rules were first applied to that rest: 2026-11-08 07:15–08:45 and
14:15–14:45 (PV 27–58 Wh against ~200 Wh) the hold was allowed at the quarter's start and ruled out 3–7 minutes in —
grid_only at :00, normal minutes later, every quarter; and a charge to 99 % stopped in the last minute of its quarters
(10:13, 10:44, 12:29, 13:14) because that minute stored under 1 % of a quarter. The keep-mode hysteresis couldn't help:
it only keeps a mode that is allowed. Now the hold rule reads the whole quarter's forecast
(`HoldAllowed(input, slot)`, `SimulationInput.QuarterEnergyWh` — not the rest scaled up: its PV rounds to 0 in the last
minute, which reads as "no PV") and the charge rule scales the 1 % with the rest (`StoresUnderOnePercent`: the charge's
rate decides, not the minutes left).

The running mode those rules and the keep-mode hysteresis read was the greedy plan's, not the DP's: the DP planned on the
greedy run's input, whose `CurrentMode` is the greedy plan's own decision for the running quarter (`HouseEnergy._planMode`,
its hysteresis). While the DP steers the two differ — 2026-11-07/08 the greedy plan said "normal" all night while the
DP held. So `KeepModeEur` kept "normal", the mode that wasn't running: near a quarter's end the hold's value fell under
0.1 ct and it dropped (23:13:30, 23:28:30, … — then held again at the next quarter); and a running DP charge read as
none running (a start cost, no path to keep): grid_only at a quarter's start, the charge again minutes later (11:15–12:45).
Replayed from the stored snapshots, the DP held through the quarter and charged on once it was given the mode it steered.
Now the DP plans from the steering plan's decision for the running quarter (`HouseEnergy.SteeredState`, the cycle passes
it to the shadow run, `DpSteering.RunningInput`; `BlockPaths` keeps a running charge's path from it) — the DP's own while
it steers, the greedy plan's while that steers. Before the user override, the grid-load hold and the bug-fix kick, as
for the greedy plan's own: neither plan continues what it didn't decide. The greedy simulation keeps its own mode; the
stored snapshot is the DP's input.

### A charge in the current price block starts now; bulk only beyond 5 %

2026-11-04 12:00–12:08, the cheap hour 12:00–13:00 (0.421): the minute's replans moved the charge's start within the
hour — 12:00 VPP, 12:01 normal, 12:01:30 bulk, 12:08 normal (start 12:15). Within one price block the start is a tie;
the running-mode hysteresis (`KeepModeEur`) only held normal/feedin/grid_only. Now a charge the plan has later in the
current price block starts — or keeps running — now, while that costs no more than 1 ct (`DpOptions.ChargeNowEur`).
And the bulk at 12:01:30: the plan wanted ~3.2 kWh in the hour, VPP (3.08 kW at 62–68 %, falling) ~3.1 kWh — short by
just over the 1-% tolerance, so 2–3 EEPROM writes for ~115 Wh. The tolerance is 5 % SoC (`BlockPaths`): less energy in
the cheap block is cheaper than a bulk charge for a sliver of it. (Bulk doesn't overshoot to 100 %: PVControl ends the
charge with the plan's energy.)

The rule looks 4 h ahead at most (`DpOptions.ChargeNowWithinQuarters`, 16). 2026-11-17 18:00–19:25, Fixed tariff (one
price for the whole horizon, so one "block" to tomorrow's midnight): the plan's tie charge at tomorrow 23:30 (the end
rule's half-step margin above the enforced 20 %, the battery held at the floor before it) was started at once — the
first quarter's smallest target, +1 % in a minute, then normal, replanned, again: 40 starts, 45 → 59 % bought at 0.2654,
each under the 1 ct. The late charge itself stays (dropping the end margin would change the cost model the comparison
and the tariff advisor use); 30 h away it is never run — the horizon moves on.

The 4 h weren't enough: 2026-11-24 14:27–16:07 (Fair, enforced 20 %, 22–36 %) force_charge and normal alternated ~20
times, often every 1–2 minutes. The first quarter's decision followed the whole percent of the SoC sensor — 22 %: charge
to 24, 23–24 %: normal, 25 %: charge to 26 — so charging 1 % turned the plan off and the drain turned it on again. At
one price, charging later and charging now are ties of the whole day; pulled to now the charge cost its round trip
(0.77 ct at 25 %), under the rule's 1 ct. A block now has to end within the look-ahead: one price throughout it is no
block, the rule doesn't apply. Of 1487 logged snapshots (2026-11-10 … 11-25) only the two affected plans changed (12:30,
14:30; the same or lower cost, no penalty), none with varying prices — the snapshots are quarter starts, the switching
inside the quarters shows only in a replay: from normal or grid_only no charge above the floor at 21–31 % in any quarter
of 14:30–16:00. Open: a charge already running continues on a tie without its start cost (`ChargeStartEur`), at times
in steps (29 → 32 → 34 % in the 15:15 replay) — the live 15:03–16:07 targets of 27–31 %. Since a charge above the floor
no longer starts, it only happens after one started at the floor (19–20 % → 22 %, which mostly stops there). Also
still: a flat stretch that ends within the 4 h (a tariff switch at midnight, the network rate periods from 2027-10) is
a block, the rule applies there with its 1 ct.

### The battery value in the graph (`DpSlot.BatteryValue`)

2026-11-05: the plan held at 40 % through the night (0.45–0.47) and ran the battery in the morning (0.50–0.56) —
right (the morning is dearer, and a night top-up after the round trip costs 0.495), but against the price line in the
graph it looked wrong. The DP's table already holds the reason: how much cheaper the rest of the plan gets with one more
kWh in the battery (a shadow price). Per quarter, from the slope over ±1 % SoC at the end of the quarter, per kWh the
battery delivers (÷ the discharge efficiency), 0…1 €/kWh: `battery_value` in sensor.pv_control_dp_shadow_predicted_soc.
The plan holds where the price is below it, runs the battery where it is above, charges where the price is below it ×
the round trip — the line that makes a global plan readable against local prices. Near the horizon's end the end rule
(the preferred minimum at midnight) sets it.

### The band costs only while the battery delivers

The preferred minimum's band cost (`BandPenaltyPerPctQuarter`) counted every quarter below the preferred minimum, holds
and charges included. On 2026-11-04 (preferred 15 %) the plan therefore held at 16 % from 22:45 (0.487) instead of
running the battery to the cheaper 23:00 (0.437): below 15 % until the 03:00 charge meant 20 quarters of band cost,
more than the ~1 ct the battery saved before 23:00 — the user lowered the preferred minimum by hand to get through to
23:00. The band is a reserve for a load above the forecast; during a hold or a charge the grid covers such a load. It
costs now only where the battery delivers (`PlanEvaluation.BandApplies`: normal, feedin_priority, force_discharge) —
in the DP's decisions and the plan's cost alike.

### A grid session's supply by cost, not by "any new grid"

`SessionPlanner.ChooseSupply` ran a PriorityPlus session via the house battery only if that added no grid import
anywhere in the horizon. In winter the battery is refilled from the grid every night, so any battery use adds grid
somewhere and every session ran directly from the grid. Live 2026-11-06 06:12, after a short drive (EV 23 %,
ready-by target 25 %), the house battery at 40 % (preferred 20 %) was held (`grid_only`) at the dear morning price
until the user overrode it; via the battery the same energy is bought back later at ~0.40 plus the round trip. The
choice now compares both supplies' `NetGridCostVs` (extra grid cost and the round-trip loss of extra battery use):
the battery if it needs no extra grid or costs less, a tie goes to the grid — the 2026-10-25 night charge at 34.9 ct
only to feed the EV still loses to the grid. A running session keeps its supply both ways (before, only a grid
session was kept). This also lets a cheap charge before a dearer stretch feed a night session through the battery
when that pays after the losses.

### The DP planner evaluated: kept, band cost 0.0005 confirmed

Closed-loop replay on 2026-11-07 over the stored planning situations (`dp_shadow.db` table `forecast`, 758 quarters
2026-10-30 13:30 – 2026-11-07 10:45): each quarter both planners planned on that quarter's forecast from their own
replayed SoC and their own previous mode, and the first decision ran against the real PV and house load (DataLogger
hourly ÷ 4) at the real price, with the battery's losses — same reality for both, only the decisions differ.

| | grid cost | end SoC | lowest SoC | mode switches | charge quarters (bulk) |
|---|---|---|---|---|---|
| greedy | 61.81 € | 11 % | 11 % (under the 12-% floor: planned lossless) | 48 | 60 (28) |
| DP | 62.43 € | 35 % | 13 % | 68 | 95 (12) |

The DP bought 2.66 kWh more into the battery for 0.62 € (~0.24 €/kWh, below any refill price); with the end SoC
valued at the mean price it was ~0.45 € (0.7 %) ahead. `BandPenaltyPerPctQuarter` 0 / 0.00025 / 0.0005 / 0.001 /
0.002 came within 6 ct of each other — nothing to calibrate. The replay of the live planner was 2–5 % cheaper than
reality (overrides, 100-Wh counters, hourly load, real losses ~88 % vs ~90 % modelled, live lags), more than the
difference between the planners: the DP is at least as good, keeps more reserve and stays off the floor, with fewer
bulk charges and more mode switches. The `shadow` table's € columns aren't comparable (each row a different code
version, the greedy plan's lossy replay dominated by the floor penalty); both plans agreed on the current mode in 80 %
of the quarters, mostly differing as greedy normal vs DP hold.

### One long charge: a cost per charge start (`ChargeStartEur`)

With midday hours 0.1–0.4 ct apart (2026-11-07: 0.3815 / 0.3829 / 0.3825) the DP filled the cheapest hour first —
bulk, to fit 5.2 kWh into it — and topped up in five more short charges in quarters 0.1 ct/kWh dearer; steering it
every minute, near-ties flipped the mode on and off (10:01–10:21: four switches). VPP charges cost nothing extra (no
wear), but the user wanted one long charge, bulk where it needs it, rather than a bulk block plus VPP top-ups. A cost
per bulk quarter would have pushed charges onto VPP — the opposite; the event to price is the *start*. So the DP pays
`DpOptions.ChargeStartEur` whenever a grid charge begins after a quarter without one (a charge running now continues
without it); `PlanEvaluation` doesn't count it — it steers the shape, the € stay the real ones. The DP's state gets a
"charged in the quarter before" flag (two layers; one with 0), each quarter's flows computed once for both: runtime
unchanged (1.2–2.4 s). Replayed on 7 live snapshots (2026-11-05…07): 3–7 charges became one in every case (09:45 today:
11:00–12:15, 6.6 kWh; tomorrow 13:00–14:00 on VPP instead of 08:00, 10:00 and 13:15 bulk), for −0.4 … +0.7 ct per plan —
at 0 the DP's 0.25-% grid already gave plans that much dearer. 1, 2 and 5 ct gave the same blocks; 1 ct, because a start
cost also drops a whole charge that saves less than it: a synthetic night charge worth 2.2 ct survives 1 ct, not 2.

### A deviation from normal must save 1 ct/kWh (`DeviationEurPerKwh`)

2026-11-09 21:00: the DP held at 0.506 against a battery worth 0.511 (filled to 99 % that night anyway, its last kWh
bought at 0.461 ÷ 0.95²) — right by 0.5 ct/kWh, 0.3 ct for the hour, and the user asked for the sum every time. So a
hold or feed-in first pays `DpOptions.DeviationEurPerKwh` (1 ct) per kWh the battery doesn't deliver or store against
normal; like the charge start it steers the choice, `PlanEvaluation` keeps the real €. Two forms failed first: priced
on every kWh of grid exchange moved, the night charge paid it too — each kWh used at 21:00 had to be recharged, 1.1 ct
of cost later against the hold's 1 ct, and the plan held *more*; priced on holds only, a "charge" storing nothing held
the battery at 22:00 for free. So it is per kWh not delivered (a charge's hold of the house too) or not stored, never
on what a charge stores. Same case: 21:00 normal, 22:00 at 0.480 (3 ct) still held. On the 2026-11-07 23:00 snapshot it
dropped a hold all night for a battery worth 0.412 against 0.37–0.41 — the battery covered the house instead
(+1.2 ct grid over the horizon, within the rule's intent).

### Feed-in first at PV ≈ load (2027-01-01)

10:50, battery at its enforced 25 %: feedin_priority exported 120–160 W at 17.8 ct while a stored kWh was worth 24 ct
(26.5 ct fixed import × the losses). Two causes, replayed on the 10:45 snapshot. The quarter before had 2 Wh of surplus
forecast, and a charge of 1 Wh stores 0 (rounded down): feed-in "won" by that Wh's export. Then `KeepModeEur` kept it:
30 Wh stored instead of exported are 0.2 ct, and one quarter's small surplus never reaches the 1 ct — on a dull day it could
go on for hours. So feed-in first must beat normal by more than 1 Wh at the dearer of the two prices, and a running one gives way once
normal is cheaper by more than that (not whenever the plan says normal: the last Wh of a quarter are worth less than the
tie, and a feed-in that pays a little would have stopped there every quarter). The other direction keeps the 1 ct, so the two don't alternate.

### Charge targets above the quarter's limit are skipped (`PruneEqualCharges`)

Every quarter and SoC state tried normal, feedin_priority, grid_only and a charge to every 2-% target on both paths —
~100 actions, ~8 million flows a plan, 1.6–3.7 s (2026-11-09). A target only caps the charge (`ForceCharge`:
min(the quarter's limit, energy to the target)); a quarter adds at most ~15 %, so from 30 % on each path ~8 targets
differ and ~27 are the same charge at full power. The DP now stops a path at the first target whose flows equal the one
before: the same flows cost the same and the lower target, earlier in the list, wins the tie anyway — so it is the
same plan, not an approximation. All 13 live snapshots in `Data/` gave identical plans quarter by quarter, 0.45–0.99 s
instead of 1.6–3.7 s. The prune compares flows rather than computing the cap, so a new limit in `ForceCharge` can't
break it.

### Loads priced by the DP while it steers (`DpLoadPricer`)

Every EV and warm-water decision priced a load as the greedy simulation with it minus without (`NetGridCostVs`). The
greedy plan's charge rules are discontinuous — a 1-% shift in the battery's path flips which night quarters it charges —
and that jump landed in the load's price. Live 2026-11-09 22:15: EV 39 → 45 % (4.97 kWh from the grid), 23:15 priced at
1.98 €, 23:00 at 2.20 €; with the EV from 23:00 the greedy run stopped its charge at 23:15, reached 03:00 at 43 % and
bought at 05:00–06:15 (0.47–0.53), from 23:15 it reached 03:00 at 44 % and charged three quarters at 0.458. The EV's own
energy made 23:00 2.1 ct cheaper (0.46 kWh at 0.4154 instead of 0.4611), and the DP, which steers, would have charged in
one block from 23:00 either way.

So while the DP steers, a load is priced against a DP plan of the house without it, in two parts: its quarters replayed
with the plan's modes held (the simulation's own flows — `BatteryHeldForLoad` turns normal into grid_only for a load from
the grid, so the house goes to the grid with it, as live), then the battery's energy difference after them at the DP's
table of the cheapest rest (`DpRestCost`, kept with every plan). The table, not the marginal `BatteryValue`: on the
synthetic dear day 115 Wh cost 0.49 €/kWh stored, 2 kWh 0.60 — a little is replaced by a slightly larger later charge, a
lot pushes the battery under the preferred minimum and into the dear hours. Nothing in it re-plans the night. The base
plan is a DP run per load when that load replans (EV ~every 5 min, warm water ~15, ~0.5–1 s each, lazily — only when a
candidate is priced): a plan with the load in it would count its last session twice, and its holds for that session
would sit in the modes. The table holds the DP's decision costs too (charge start, `DeviationEurPerKwh`): up to ~1 ct/kWh
of bias, against greedy's 22-ct jumps. Kept on the greedy simulation for now: the yes/no rules (no new grid, overnight
minimum, price limit, import cap), the follow-up preview, and the pricing while the greedy plan steers. The pricer
interface (`ILoadPricer`) takes the loads, never a simulation, and the replay returns its quarters' flows — the rules can
be computed from it once the greedy simulation goes. Tonight's snapshot (`Data/…2026-11-09_2215`) now picks 23:00.

### After a restart the planners continue from what ran

The first cycle after a start already waited for the DP's first plan (`WaitForFirstDpPlanAsync`), but that plan started
from nothing: `_steeredState` was empty and the greedy simulation's own mode began as "normal", so the DP saw no charge
running. Live 2026-11-09 23:27 (a deploy during the night charge): a bulk charge at 25 A next to the EV went on as VPP
at 3.9 kW — a fresh charge's path choice, and from then on the running path (~1.2 kWh moved from 0.4154 to 0.4614). The
published command (sensor.pv_control_mode) was restored, but only into the command's version and charge limit. Now its
state, `charge_Reason`, `bulk` and flags seed both the DP's running mode and the greedy simulation's
(`InverterCommand.RunningStateFromPublished`), except where the published mode wasn't the plan's own: the user override
(UserMode) and the bug-fix kick (BugFixMode).

The same night's audit of what a restart loses found more of the kind, now restored too: a load's session
(`LoadSessionState` in `binary_sensor.<load>_charge_now`'s `restore_state` — a running EV counted as stopped: the "never
stop a running session for a cheaper start" rule, its supply and the min-on/min-off latches were gone; the latches'
settings are today's, taken at the first plan), the warm-water control's timers and boost (`WarmWaterControlState` —
within 10 min of a start the start-acknowledge wait was lost and the heating was stopped and restarted), the running
quarter's import (`QuarterImport.Seed` from the meters' history at the quarter start — the guard estimated it from the
power now, too low after a high start, and the quarter was missing from the month's peak), the cap's paused loads and a
charge's minimum run. Left as they are, minor: counters re-seeded (the downtime's few Wh unbooked), the tank model
refitted (seconds), the DP plan recomputed (the first cycle waits for it), running averages and learning warm-ups.

### States re-read after every start

NetDaemon disposes the apps on a disconnect and on the next connect fills its state cache anew: it subscribes to
HA's events, reads all states once and writes each one into the cache — over whatever an event had written in the
meantime. A change between HA's snapshot and that write is lost: the entity keeps its older value until its next
change. Live 2026-11-09: HA restarted at 07:33 (all entities `unknown` for a second), the in-sync template went off at
07:33:47 and on at 07:34:00; PVControl read "off" from 07:34 until the next in-sync change at 09:13 — health
"Inverter not in the commanded mode" for 1.5 h, and the VPP curve learned nothing during that morning's charge (it
waits for "in sync"); control itself doesn't read it. 2026-11-10 the same HA restart passed: NetDaemon reconnected 16 s
after HA was running and the template had settled. Rarely changing entities are the ones at risk — the in-sync flag,
selects, switches, the published command PVControl restores from —; meters and power sensors heal within seconds.

So PVControl reads all states once more itself (GET /api/states) — first in its start, before anything is restored,
then 2 min later when HA's own start has settled — and takes a state from it wherever it is newer than the cache's
(`last_updated`) and differs (state or attributes). The correction is held in `SettledHaContext`, the context every
PVControl entity reads through (the YAML's entities, bound by NetDaemon to its own context, are pointed at it:
`EntityRebinder`), and ends by itself once the cache has the entity newer. "unknown"/"unavailable" from HA is taken as
no information — an entity during HA's start. Only PVControl gets it; the real fix is in NetDaemon (the snapshot
shouldn't overwrite a newer event).

### The end rule aimed half a state higher

The DP plans on a 0.25-% grid and follows the plan with exact energies from the nearest state's policy, which drifts by
up to half a step. Aimed at exactly the preferred minimum, a plan ended at 19.9x % and paid the end rule's 1 €/% — 5 of
119 live quarters (2026-11-06 12:00 … 11-07 17:30), 1.7–9.5 ct each, in the reported total and in the comparison that
starts a charge now (`ChargeNowEur`). The DP's own end value now applies the rule half a state higher; `PlanEvaluation`
still judges at exactly the minimum. Replayed: 5 → 0 shortfalls, ~0.1 ct per plan (max 1.7) for the few Wh more at the
end. Tried and dropped: choosing each quarter's action at the exact energy (0.6 ct dearer over 30 snapshots), a tolerance
in the rule itself (2 shortfalls left, plans aimed at 19.75 %). Since 2026-12-18 the forward pass does decide at the exact
energy — with the backward pass's own choice (one function for both): 0.4 ct cheaper over the 26 snapshots in `Data/`
(5 cheaper, 1 dearer by 0.01 ct, no floor penalty or shortfall). The half-state aim stays: the rest is still read
between two states.

### The tank model is learned after the start, not in it

The warm-water tank model's first fit ran inside `InitializeAsync`: ~10 days of HA history in 20–40 requests, ~17 s
on 2026-11-06 09:16 — NetDaemon warned "InitializeAsync is taking too long" on every start, and the apps loaded after
PVControl waited for it. The first cycle now starts the fit in the background like the daily refit
(`WarmWaterController.ActAsync`). Until that first fit has finished the controller neither plans nor switches
(`AwaitsFirstFit`): a plan from `TankModel.Default` could start a one-time heating the learned model wouldn't plan,
then stop it after the replan. A failed first fit ends the wait as well — the default model is used and the fit
retried hourly, as before.

### The totals' own copy and a start while HA starts (2026-12-07)

A power cut, HA and NetDaemon restarting twice. 12:07:07: every import sum went on from ~0 € (the Energy dashboard and
the MeasureIt sensors showed about −1100 €). HA had restored them at 12:07:06; PVControl's cache still read
"unavailable", and the sum was always HA's state plus the step — an unreadable state counted as 0 (the export sum
survived only because nothing was exported before its state was back). 18:33: the broker's retained states — the totals'
only copy — were 17 minutes old (Mosquitto saves retained messages every 30 min by default; the heat pump's total came
back 0.07 € lower). 18:34: NetDaemon connected while both EPEX sensors had no data yet; the configuration check took
"no data" for "not configured", the constructor threw and NetDaemon doesn't retry — no battery, EV or warm-water control
until a manual restart.

Now the totals are PVControl's (`RunningTotal`, `TotalStore`): kept in memory, written to `totals.json` on every change,
the sensors only show them; the start value from the file, else HA's state if it is a number, else what is booked waits
on top (a total new to the file, or still without a number after the 2-minute settle, begins at 0). Rebuilding them from
`energy_costs.db` instead was no option: its rows since 2025-05 mix units (2025's prices apparently in ct: 712 kWh →
15 872 "€" in 2025-12) and hold counter jumps of 7.8 million Wh (2026-09/10). The configuration check only checks the
configuration; the start waits up to 2 minutes for price data (`PriceWaitAtStart`), then goes on with the held prices.
The energy imported while PVControl is down isn't booked (the first counter reading after a start is the base).

### Retired entities came back at every HA start (2026-12-27)

After an HA restart (10:37:03) HA logged an invalid option `1` for `sensor.pv_control_inverter_command`, an entity retired
long ago. NetDaemon creates an entity with a retained discovery config, but its `RemoveAsync` sends the empty config
without the retain flag: HA drops the entity, the broker keeps the config — and HA creates the entity again at its next
start, with its last retained state, until PVControl removes it about 30 s later. Four entities came back that way at
every start in the log (since 2026-12-22). `PVControlCommon.RemoveEntity` publishes empty *retained* messages for the
config, the state and the attributes through HA's `mqtt.publish`, which deletes them on the broker. It does so for every
retired entity at every start: whether HA knows the entity says nothing about the broker, and for a topic without a
retained message it's a no-op.

### The charge power isn't learned near full (2026-12-08)

The EV moved from a portable charger (~1.9 kW, hardly any taper) to a wall box at 10 A × 3 phases (6.9 kW, the CT
reads all three). Its first charge, 98 → 100 % (09:37–10:16), was all near full: the power swung between 1.8 and 6.9 kW, and the
learner (10-min time constant on every reading above `MinActivePowerW`) went from 1.9 to 4.4 kW (09:58) and back to
3.5 kW at the end. At 6.9 kW every charge ends that
way, so the learned power would sink after each one and the plan think a charge takes longer than it does.
`PowerLearnBelowLevel: 90` learns only while the car is below 90 % (an unreadable level doesn't count — the conservative
side; the value can be set by hand); the time above isn't blended in at once when the level drops again.

### solax-modbus 2026.12.01: the loops' push power is a bias now (2026-12-09)

The release turns "Enabled No Discharge" (our `grid_only`) into a feedback loop on the measured grid power and adds
`number.solax_remotecontrol_push_mode_power_8_9` to its result as a charge bias; before, that loop ignored it. The number
stood at −8000 W, a leftover from earlier tests: after the update every `grid_only` would have asked for 8 kW more
charge — a grid charge at the inverter's VPP limit in the one mode that never charges from the grid. It was set to 0 by
hand and `ApplyMode.yaml` writes 0 before every loop start, so no leftover acts as a bias again (Feedin Priority and
Negative Injection Price compute their own value, the 0 changes nothing there).

The same release renames two of the direct mode-8 entities (`remotecontrol_duration_8_direct` → `_timeout_8_direct`,
0xA6; 0xA7 becomes the select `remotecontrol_next_motion_8_direct`, "VPP Off" = 0xA0 = our 160) and fills the loops'
mode-8 block differently (0xA6 from `remotecontrol_timeout`, 0xA7 from the next-motion select, `remotecontrol_duration`
dropped). Both paths now set the run time and next motion "VPP Off" (0xA0) before mode 8 starts: the new entities start
at 0 s and "Mode 6" / "default choice" (0xA1), which after the run time goes on in self-consume (SolaX's definition —
not measured here: it would discharge the battery in grid_only). The loops get 30 s, the value their 0xA6 held before
(their push power is recomputed every poll — a stale one must not run 20 min if HA stops); the direct path keeps the
command's run time. Seen after the update (2026-12-09 08:48): the loop ran with timeout 0 and "default choice", mode 8
active and in sync, the battery at 0 W.

### The import cap reserves an EV only while it starts (2026-12-09)

The guard counted an EV on `charge_now` at least at its usual power, so the cap held while the car still ramped up. With
the wall box that power is 6.9 kW, and the EV mode is kept on `Emergency` (fixed tariff: charging as soon as the car is
plugged in is fine): a full car (99 %) drawing nothing took 6.9 kW of the 9.9-kW cap, and a forced grid charge got
1.6 kW (live 09:01; warm water's headroom was 1.8 kW, just above the heat pump's 1.7). Now only a load switched on less
than 3 minutes ago (`ImportCapGuard.StartUp`; the HA automation waits 90 s for the car) that doesn't draw yet reserves
its usual power; otherwise the loads count what they measure. The cost: a car that starts drawing much later (plugged in
with `Emergency` on) isn't prepared for — the guard sees it within a cycle and reacts within the reaction time, like
any other sudden load (an oven); late in a quarter that can leave the quarter a little over the cap. A paused load's
resume still needs room for its usual power plus the margin (more since 2026-12-25, below), and the resume counts as a new start
(`SwitchedOnAt`: when the published charge_now last went on — the plan's session start stays at the original start
through a pause). A starting load reserves its usual power less its live reading (`StartingReserveW`): the house load
shows the ramp at once, the load's 2-min average only later, and the whole usual power on top would count it twice.

### The battery as the import cap's safety net (2026-12-16)

The cap held by throttling a grid charge, pausing the EV and holding warm-water starts — nothing covered a load PVControl
can't switch (the carport socket switched on by hand: the wall box at 16 A draws ~11 kW, more than the cap alone), house
spikes, or the minute an EV pause takes to go through. The solax-modbus loops already ended every loop mode with "import
shaving" above `remotecontrol_import_limit` (read on every poll; ApplyMode set it to the cap), so the battery helped in
grid_only — but against the cap at every instant, discharging for every spike although only the quarter's mean is billed,
and not at all in the direct commands (a non-bulk grid charge, grid_only without export).

Now the guard computes, beside its cap-clamped `AllowedW` (the charge limit and the pause stay on it), the unused budget
spread over the time left after the battery's short reaction (`ShaveLimitW`, 30 s: a cycle plus HA's apply, against
90 s for the EV) — above the cap while the quarter stayed under it — and what the grid's net demand without the battery
(house load − PV) exceeds it (`ShaveNeedW`). The house load, not the loads' own 2-min averages, so a paused EV that
still draws is bridged until it stops. The loops get the spread budget as their import limit — only while the net demand
is within 2 kW of it, else parked at 30 kW (first deployed it followed the budget always: in a quiet quarter the number
was rewritten every 10–20 s, logbook noise for a value that only matters near the load; a jump from far below is seen
in the next 15-s cycle, within the battery's reaction the budget allows for) — (a separate automation:
through the command's `seq` every 15-s change would re-apply the whole mode-8 block and flip the in-sync sensor); a
direct command carries the discharge in its power (`InverterCommand.ShaveW`, part of its identity, 100-W steps, lowered
only by 300 W). The EV is still paused first — feeding the car from the battery would lose twice (battery → car) and
could empty the battery within an hour at 11 kW; the user chose "battery only for what can't be paused".

Wear: only what the mean needs is discharged (1 kW over the budget for a whole quarter is 0.25 kWh — small next to a
daily cycle); the cost is conversion loss and evening energy the plan had counted on, which the next plan run sees.
The floor is the absolute minimum (the inverter's + 2 %, 12 %), not the preferred one: staying under the cap matters more
than keeping a preferred reserve (user 2026-12-16; the inverter stops discharging at its own minimum in any case). It
starts only 2 % above it, so a battery at the floor doesn't start and stop with each percent. The loop "Enabled No
Discharge" gets it as its minimum SoC — it discharges only for the shaving there; the feed-in and negative-price loops
keep the mode's floor, which also bounds their own deficit discharge, so they shave only down to that. Below the
preferred minimum the plan refills as for any other drop; that refill doesn't start as a bulk charge while the shave is
still needed (`BulkFor`: Manual Mode can't discharge — the VPP path takes over, and nothing has entered Manual Mode yet). A direct discharge replaces the charge (the guard's room
leaves a charge running while an EV pause goes through: netting the two would still charge) and runs 180 s (not the
1200 s run time) so it ends within 3 min if PVControl stops; the loops' limit falls back to the cap when PVControl's
last cycle is older than 2 min. Not covered: a bulk charge (leaving Manual Mode is an EEPROM write; its charge is
throttled to 0 A first, then the EV paused) and `force_discharge`. With the cap off, the loops' limit is the number's
30 kW (it was `cap_kw` × 1000 = 0, which would have shaved every import).

### A paused car resumed at once, for 1.5 hours (2026-12-25)

The wall box had been set from 10 to 16 A: the car drew 10.5 kW, more than the 9.9-kW cap alone. From 00:42 to 02:17 the
guard paused and resumed it over and over; the battery shaved the excess down to its 12 % floor (from 23 %) and couldn't be
refilled until the car was full at 04:19, the quarters went up to 11.7 kW. Two errors in the resume:

- **The pause went by the measured power, the resume by the learned one.** 6 kW learned fit under the cap, 10.5 kW didn't:
  resumed after 15 s, paused again — and as the HA automation acts on a `charge_now` that lasts a minute, the car never
  noticed. The resume now needs room for the higher of the learned power and the most the loads drew since they were asked to
  run (`GuardMemory.PeakDrawW`; gone with the session, a restart, or a charge power set by hand).
- **House load less the car's meter are two devices.** The meter follows 2–10 s behind (56 switches that night): the cycle
  right after a stop saw a house of 0.6 kW and a car of 10.7 — a base load of −10 kW, room for anything, resumed. The same
  cycle at a start took the car for the house and reserved its usual power on top: a 15-s pause at every start at 10 A too
  (12-16, 12-17, 12-18), without effect only because it was short. The base load is now the middle value of three cycles
  (`SettledBaseW`): a lag shorter than a cycle spoils one of them at most. What the house and the car draw together needs no
  such care — the house load has both — so a real excess still pauses at once.

A resume also waits until the room has lasted 3 minutes (`ResumeAfter`): each one starts the car over its cloud, and an
oven's thermostat would otherwise switch it every few minutes. Without the settled base load that wait would have turned the
false pause at the start into a real stop.

Two things this doesn't solve. A load learned above the cap is paused within a cycle of being asked to run (its reserve
alone is over the cap) and never finds room to resume, so it never draws and the learned power stays: after lowering the
wall box's current `charge_power` has to be set by hand.
And a pause that comes within minutes of the car's start may not reach it: the HA stop script (outside this repo) takes the
car's cloud status "not charging" as stopped, which was still the old one 3 min 45 s after that night's start.

### Snow on the panels isn't a forecast error (2026-12-16)

From 2026-11-26 to 12-10 the panels gave 0.1–0.3 kWh a day while GeoSphere's INCA measured 0.5–2 kWh/m² at the site
(up to 7 h of sun at the stations), at −4.6…+1 °C: snow on the panels. Their yield per irradiance fell from 3.5–7 to
0.1–0.6 kWh per kWh/m² and was back at 5–6 from 12-11. The forecasts were right; the correction (the median of
actual ÷ forecast over 14 days) learned the snow as a factor of 0.063 and, on 12-16, cut a 2.25-kWh forecast to
0.15 kWh with 1.0 kWh already produced by 11:20 — it would have taken another week to forget it. A snow day is a
state of the panels, not of the weather model: `PvSnowCover` tells it from the yield per irradiance (under a quarter
of the 75th percentile of the last 60 days' lit days — above the median so a snow spell of a few weeks doesn't move
the reference; days under 0.2 kWh/m² can't tell — the logged days at 0.26–0.33 still told clearly), leaves those days out of the correction and, while the last day
that could tell was snow-covered, scales the forecast by its share. Replayed on the logged days (GeoSphere): during
the spell 0.2–0.4 kWh instead of 3.5–6.4 (the first two days can't be caught — no snow day yet), from the day after
the thaw normal at once (12-12: 4.69 vs 4.7 kWh actual, the old 0.29), 12-16: factor 0.83 instead of 0.069 (without the temperature term; the test pins it). Not caught
when they happen: the thaw day itself (12-11: 0.64 kWh forecast, 4.6 actual); a whole-day PV outage looks like snow
for one day; a spell longer than about six weeks moves the reference. No
temperature rule for the melt: the first lit day with a normal yield ends the state, whatever melted it.

### A drift band under an enforced minimum (2026-12-16)

Under the fixed tariff with the preferred minimum enforced (25 %) the battery went 24–28 % in a sawtooth: six
1–2.5-minute top-up charges at 7 kW in a day (09:15, 10:40, 12:30, 13:10, 16:30, 19:15), four of them followed by
normal spending the top-up again. The cause was the end rule: the plan must end at the preferred minimum and the DP
aims a quarter % above it (no euro at 19.9x %), so read at exactly 25 % (whole %) every plan held a 1-% top-up somewhere
— a tie at the flat price, placed wherever the state grid put it (replayed 19:15: at 22:00), and sooner or later in the
current quarter. A started charge runs at least a minute (~1 % at 7 kW), the top-up was then above the minimum, and
at the flat price spending it in normal tied with keeping it (the deviation cost favours normal). The battery also
drifts in a hold (~10–30 W measured, 1 % in 4–10 h), which made the reading cross from 26 to 25 again.

So a hold or a charge may sit up to `DpOptions.EnforcedDriftPct` (1 %) under an enforced preferred minimum without its
penalty, and the end rule ends there too — without its half-state aim above it (the band is the margin; the aim
above the band's edge put the same top-up into every plan read at 24 %); a quarter in a mode the battery delivers in pays the full penalty under the
minimum at its start and at its end (`PlanEvaluation.DeliveryUnderFloor`) — otherwise the DP would run normal into the
band and hold there, the band would be a lower minimum. Replayed (from hold and from normal): at 25 % and 24 % held,
no top-up anywhere in the plan (before: one in every plan at 25 %); at 23 % a charge at once to 26 %; 27 % after a top-up: normal to the minimum,
then held, as before — a fresh top-up is still spent down to the minimum. Only for an enforced minimum above the absolute one: the absolute minimum is the inverter's own
and stays exact. The greedy fallback keeps its own rule (`HoldReleasePct`).

**First night with the band (2026-12-17/18):** the sawtooth moved down a step — at 23 % a top-up, stopped at 24 %
after a minute (the reading had entered the band, the plan needed no charge any more), back to 23 % in 1.5–3 h: seven
top-ups. A running top-up at or under the minimum now plans without the band (and with the end rule's aim), so it runs
on to minimum + 1 % (replayed: running at 23/24/25 % continues, at 26 % held). The top-up is kept at night (from 26 %
the plan holds: the house load, ~2 % a quarter, would take normal under the minimum within the quarter; from 27 % it
spends 1 % where a quarter's load is lower); on a quiet day normal spends about half of it first. With the hold's drift (~20–30 W, 1 % in 4–5 h) that is a top-up every ~8–12 h. And
three times normal at 24 %: the plan held the battery for the EV's grid session (`LoadFromGrid`, 01:30–03:39), the
live rule that drops such a hold while the load doesn't draw (`LoadSchedulingDecision.LiveLoadHold`, 2026-11-02: a car
not charging) fell back to normal — 01:30 the car not drawing yet, 03:26 done — and normal ran under the enforced
minimum. At or under an enforced minimum it falls back to a hold.

The run-on was first built by switching the band off inside the DP while a charge ran at or under the minimum. That
switched it off for the whole horizon (replayed at 24 %: a phantom charge the next day at 25.05 % and 1 € of floor
penalty at the start), and the shadow report judged the greedy plan with the configured options, the DP's without the
band — euros apart in `saving_eur` during every top-up. Now it is a rule of the one cost model:
`PlanEvaluation.ChargeStopUnderBand` — a charge that stops at or under the minimum + the band pays the floor's rate,
only in the quarter it stops in (the DP knows the quarter before charged from its charge layer). The top-up's target
keeps its half-state margin under the band (restored as before the band; no failure was reproduced without it).

## Review 2026-12-18: live substitutes, blind readings, counters

A code review after the drift-band fixes found the same pattern in several live paths: a rule the planners keep that
a substitute for their mode forgot.
- **The enforced minimum is the last word** (`LoadSchedulingDecision.FloorHold`, at the end of
  `HouseEnergy.ProposedStateAt`): at or under it, with the house taking more than PV gives, normal or feed-in is held.
  The planners keep it; the substitutes didn't — the grid-load release (live 2026-12-18), no prices (normal), the
  keep-running minute at a quarter change. One check after all of them instead of one per substitute. With PV surplus
  the mode stays (nothing is discharged); a user override and the bug-fix kick are outside it. While the SoC itself is
  unavailable the inverter runs its own normal as before — the floor can't be known then. "The house takes more" is
  the house load's average plus the loads it leaves out, by the same sum that takes them out (`HouseEnergy.ActiveLoadW`):
  the deficit first put back only the schedulable loads — a warm-water heating at the minimum (house 300 W + 2 kW
  against 1 kW PV) read as no deficit, and normal ran through the floor; a load's average with no reading yet counted
  int.MinValue (review rerun 2026-12-18). Loads under their minimum active power are no longer put back (they were
  never taken out).
- **`last_cycle` is when a cycle last published its inverter command.** The health sensor was published after every
  cycle, also one that threw, with a fresh `last_cycle`: HA's stale guards (the sync's `command_ok`/`stale_manual`, the import limit's
  fallback, the stopped alarm) saw a running PVControl and kept re-applying the last command while every cycle failed.
- **SoC unavailable stops only the battery's decisions.** The cycle returned early: the import cap's and off-grid's
  pause never reached the EV's switch, the cost log booked several quarters at one price afterwards. Now the pause
  switches loads off (nothing is switched on from a stale plan), the tariff roll and the cost log run on.
- **A missing reading is bridged, then the import cap is blind.** Read as 0 W, a missing house load gave the battery the
  most room and never paused the EV. The three readings are held for 2 min (their dropouts: 16 each in 14 days, mostly
  1–20 s, at most 72 s); longer, the extra loads are paused, the battery keeps its last charge limit, no shave — the loads are what the cap can
  switch; what to do with the battery while blind is a choice, not a measurement.
- **Counters read one at a time follow the batch rule** (`CounterReader`, `Energy.CounterIncrease`'s rule with one
  reading of look-ahead): read pairwise, a blip to 0 and back was a reset and then the whole day again — the cost
  tracker's import, export and battery counters had no guard (the cost meters had a step cap).
- **One hard floor.** "The preferred minimum while enforced, else the absolute one" was written out in five places, one
  without the "at least the absolute" rule; now `SimulationInput.GetEffectiveMinSoC` for the planners and
  `BatteryState.HardFloorPct` for the live side. The greedy plan takes the preferred minimum in force at a time
  (`PreferredMinSocAt`: under a fixed tariff the absolute one, as the DP — it bought the preferred band at the fixed
  price), an opportunistic discharge never sells under the hard floor (`EnergySimulator.OpportunisticFloorPct`).
- **The steering's flags and a restart's mode.** The DP's quarter took the greedy quarter's charge and export flags; a
  greedy normal's "charging off" (room for negative prices) made a DP hold curtail the surplus the DP stored — now
  export off (a price fact) for every mode, charging off only in the greedy's own mode (`DpSteering.FlagsFor`). After a
  restart the planners continued from the published mode — also a live substitute (the floor hold, no prices);
  `plan_mode`/`plan_reason` now carry the plan's own mode.
- **One parser, one budget, one step cost.** An HA state was parsed as a number about eight times, some copies took
  "NaN" (a sensor's dropout value) as one — now `HaState` in Common (`TryGetStateValue<float>` rejects it too); the EV's
  energy counter reads through `CounterReader` like the other counters. The import cap's quarter budget was written
  twice, `MonthPeakTracker.Restore` repeated `Observe`; without an import counter a shave restored after a restart never
  ended. The DP priced a quarter in three copies (backward pass, charge-now pick, keep-mode) — `StepCost`; its hold rule too —
  `HoldHere`. The price
  limit is checked against the price paid in both planners (`SimulationInput.PaidPriceOrMean`,
  `EnergySimulator.UnderPriceLimit`): on the load-planning input (the market's prices place the loads under the fixed
  tariff) both bought the top-up in the market's cheap quarters at a fixed price over the limit.
- **Names and leftovers.** `MaxBatteryChargePower` held amps (`MaxBatteryChargeA`; the YAML key keeps its misspelling
  `MaxBatteryChargeCurrrentValue` — a renamed key falls back silently), `RoundToNearestQuarterHour` floored
  (`FloorToQuarterHour`), the default inverter efficiency was 0.9 against the measured 0.95, a load's energy to its target
  was truncated (299 Wh for 0.3 kWh). Four DP options no one changed are constants. The DP ran on a replan request only
  for a user change; every request now runs it (`HouseEnergy.ReplanRequested`), the top-up's end requests one. Removed:
  the unused `daily` mapping and three light helpers.
- **One cleaned load history.** The average forecast (the fallback, and the weather model's base) took every logged
  hour, the weather model dropped impossible ones (`LoadHour.FromRow`: negative, the parts above their total). Now both
  read through it; on the live DB 45 of 19 771 rows are dropped, all too old to move today's profile (Δ 0 Wh per hour).
- **The forward pass decides at the exact energy.** It took the nearest state's policy; an action right for the state
  could end the quarter under the floor from the exact energy (live 2026-11-21 10:30), and a fix-up turned such a normal
  into a hold. Now the backward pass's choice (`Choose`) runs at the exact energy in every quarter: the fix-up never fires
  (the same plans with and without it on the 26 snapshots — removed; on the old forward pass without it
  `NoPhantomFloorPenalty` fails for 2026-11-17 18:00 and 2026-11-21 10:30, with `Choose` it passes), 0.4 ct cheaper over the 26 snapshots (5 cheaper, 1 dearer by 0.01 ct), the running
  quarter's mode, reason and path unchanged on all; five plans charge in the same quarters with the energy spread
  differently (2026-11-02 12:15 also moves tomorrow 22:00's hold within the same price: two more mode changes 27 h ahead,
  same cost), one charges tomorrow two quarters longer on VPP (2026-11-07 09:45); the steered paths per block (VPP/bulk)
  otherwise identical. Starting from the reading + 0.5 % was tried and dropped (the
  user, 2026-12-19): the running quarter stayed the same on all 26 snapshots, but 9 of the enforced-minimum cases in
  `FixedTariffRulesTests` moved (top-ups at 25 %, a running top-up's run-on) and 2026-12-18 10:45 got worse (a running
  charge at 26 % went on to 30 % at one flat price); the mode's whole-% steps stayed — likely from the rules' whole-%
  thresholds (drift band, stop rule, the 1-% rules), not isolated.
- **Review rerun (2026-12-18).** The four reviews again on the result; what they found in today's work:
  - *An average with no reading yet* was int.MinValue (`RunningIntAverage`); the callers' `?? 0` didn't catch it — a
    load's power sensor unavailable at the start made the import cap's extra loads −2.1 GW. Now `Average` is null
    then, `GetAverage()` 0; the cost booking falls back to the load's learned power, the PV/load corrections skip, and
    the floor hold counts an unknown house load as a deficit (`HouseEnergy.Deficit`: the hold is the safe side).
  - *The loads' pause* ran only in the SoC-unavailable branch and in `PublishLoadsAsync` after the planning — a cycle
    that threw in between left the EV charging past the cap. Now every cycle right after the cap and off-grid step.
  - *A restart with the loads paused* restored `default with { pause }` — with a reason, so a blind cycle on top kept its
    0 A; now a decision without a limit (`ImportCapGuard.Unlimited(…, pause: true)`).
  - *An SoC outage* left the planners on the mode from before it (a stopped charge went on as running); now normal, as
    after a restart during one.
  - *The cost log's export counter*: a "0" at a quarter boundary is a number — the row's total, then the next row booked
    the lifetime counter. `CostTracker.CounterBooking` reads it through a `CounterReader` seeded with the last row's
    total: a drop waits for a different reading still down (the import and battery counters' rule — two different low
    readings in a row still read as a reset, its known limit).
  - *`net_pv_w`* took the load's power out of a house load that leaves it out already (`HouseEnergy.NetPvForLoadsW`,
    also the Priority gate's); *the energy-only import price* used 0 outside the list, the gross sum the mean.
  - *The shadow report* judged the greedy plan from its own mode, the DP's from the steered one
    (`PlanEvaluation.Evaluate(result, o, running)`).
- **No recovery preview (2026-12-19).** Optimal and Priority, waiting for the battery, planned an "expected start" from
  the slot the base plan recovered in (on a day without relevant PV its end ran from a field a local had hidden). The
  EV is PriorityPlus: in 41 000 status rows over 10 days no "expected start" was shown. Removed (the user); the tiers say what they wait for.
- **The SoC sensors follow the plan that steers (2026-12-19).** `sensor.pv_control_info_predicted_soc`, the day's SoC
  extremes and the midnight snapshot came from the greedy simulation while the DP steered: the chart's SoC and modes
  were the greedy plan's next to the DP's charge (the review's F8). The DP has precedence (the user): they come from
  `HouseEnergy.PlanTimeline` (`UpdateSoCPrediction`, again once the cycle has chosen the plan; the quarters after the
  DP's last one — a plan from before midnight — from the simulation, else 0 %); the greedy plan only where it steers.
- **The running averages are time-weighted (2026-12-19).** `RunningIntAverage` averaged its samples, and its inputs mix
  state events with a value added every cycle (a sensor that doesn't report while steady): the event rate weighted the
  mean — 20 quick reports of 3 kW in the last 10 s of a minute at 100 W read 2.9 kW instead of 0.6 kW. That feeds the
  floor hold's deficit, the import cap's extra loads, the VPP curve's learning and the load-deviation replan. Now each
  value holds until the next, the one in force at the window's start counts from there (`StepFunction.TimeWeightedAverage`,
  the DataLogger's mean).
  The base house load takes the loads' latest readings out of the house reading of the same moment (their averages
  ramp: an EV starting reached its 2-minute average only after 2 minutes, the base load read up to its power too high);
  the floor hold's deficit puts back their averages next to the averages. The same pairing elsewhere: the import cap's
  extra loads (`ExtraLoadsW`, taken out of the live house reading) and a load's `EffectivePowerW` use the latest reading;
  the VPP curve learns only after the battery average's window plus 30 s for the inverter to apply the command (the
  power before it held over the first seconds: ≈ 13 % under a 7-kW command, a low limit at every start).
- **One cycle at a time, also for the user's commands (2026-12-19).** A command (`UserStateChanged`) changed the house's
  settings — the enforced minimum, the tariff schedule, a load's learned values — on its own thread while a cycle ran:
  a plan made with one `EnforcePreferredSoC` and the floor hold applied with another. Commands now wait for the cycle's
  lock (`_schedLock`) and trigger their cycle after the release. The DP's plan and its report are published as one
  reference (`DpShadow.Latest`; the cycle paired a new plan with the old run's time between the two assignments); the
  running averages lock their queue (state events add while the cycle reads).
- **A cloud never ends a running Optimal session (2026-12-19).** The battery is there to bridge short clouds (the
  user). Optimal's check (100 % today, overnight minimum, no new grid) ran on the PV forecast with the live correction,
  whose short-term part scales the next hour by the last 15 minutes' PV: on a constructed summer noon (5-kW peak, EV
  3.7 kW, `OptimalCloudTests`) a 15-minute cloud at 30 % SoC ended the session at the next quarter (16:45 without
  it); at 50–90 % clouds of 5–15 minutes cut it by 0 min–2 h 15. Run separately, the short-term part caused the drop
  (12:15), the day ratio alone (actual/forecast so far) cost 15–30 minutes. A running session is now judged without
  the short-term part (`WithRunningAvgCorrection(…, nearTerm: false)`): the cloud case runs to 16:15. A start keeps
  the full correction — nothing starts under a cloud. The same for Priority (the user: no mode checks the same
  thing differently, each builds on the one below — one forecast in `FindMax`, `OptimalHolds` = `PriorityHolds` +
  100 % today): its 15-minute cloud at 30 % ended the session at 12:15 too, now 17:45. In winter Optimal changes
  nothing (100 % today isn't reached); Priority's running sessions ride out a cloud too. The price: a cloud that stays
  is bridged longer — stepped quarter by quarter (EV 3.7 kW draining ~33 %/h), the session ended at 20–25 % SoC with
  the short-term part and at 13–20 % without (12:35…14:20, by the slow day ratio or Optimal's former stop floor of 15 %); the day ratio moves slowly.
  Priority the same: 20–25 % with the short-term part, at its gate (the preferred minimum, 20 %) without (the test's
  quarter steps of ~8 % overshoot to 13 %; the live gate stops within a cycle).
- **The modes build on each other — one gate, one check, one forecast (2026-12-20).** The user: no mode may check the
  same thing differently from another, only add to the mode below it; things must never drift apart, least of all in
  the wrong direction. Two places had: (1) Optimal had its own live SoC gate — start at the preferred minimum, stop
  10 % under it (at least absolute + 5) — while Priority stopped at the preferred minimum and restarted with
  hysteresis: the lower mode drained further than the higher one, into the band the README keeps for unforeseen loads.
  Every mode now passes Priority's gate (`SoCGateStops` → `LoadSchedulingDecision.SoCGateOk`; floor the preferred
  minimum, a start or restart at +5 %, or +3 % while PV covers the load). Optimal stops at 20 % instead of 15 % (with
  the current settings) and starts at 25 % (23 % with PV covering the load) instead of 20 %. (2) PriorityPlus's price scan, the PV-window and dusk gates still judged
  a running session on the full live correction while its checks used the calm forecast: `DecideLoadWindow` now swaps
  the forecast for the whole decision (input, plan without the load, the DP pricer): the gates read the same forecast
  as the checks. The running session's forecast is per quarter the higher of the full correction and the day ratio
  alone (`NetEnergyPrediction.ForARunningSession`): with the calm one alone, sun at 1.5× the forecast ended a running
  session up to 1¾ h before a start's end (Optimal at 65 %: 18:00 vs 19:45) — running was stricter than starting, a
  start/stop cycle on a marginal day. Live in winter: the EV's PriorityPlus session, while running, is
  judged and priced on the calm forecast (a session from the grid keeps its supply, `keepFromGrid`).

## Review 2026-12-22: the edges — queued runs, failed requests, unavailable sensors

A review of the whole code after the DP had steered for seven weeks. What follows is why each of its fixes is the way it is
(the reconciler's queued runs: "The inverter runs PVControl's modes in RAM"; the end of the published prices: "Price pipeline").

- **A DataLogger run that fails writes nothing and is repeated.** `ScheduleCron` takes only an `Action`, so the run is
  `async void`: any exception (the DB locked, a full disk) ended the whole host, PVControl with it. And a failed history
  request counted as "no data": the hour's row was written with those columns empty and never filled, since the next run
  starts after the last row. Now `ReadEntityHistoryAsync` throws on a failed request, `ScheduleRun` logs it, and the hour
  stays due. Accepted: a request that failed every time would hold up the hours after it too — one missing hour in the
  middle can't be told from a finished one later, and `sensor.pv_control_health` is degraded once the last row is older
  than 2 h.
- **The DataLogger's `daily` table is gone** (the user doesn't use it, nothing read it): it was a second set of
  period rules to keep right, and its counters lost energy after a day under 0.5 kWh. Existing DBs keep the old rows.
- **Unavailable is unknown, not a number.** Three sensors still read as one: the car's level as 0 % (a session for its
  whole capacity), today's PV energy as 0 Wh (day ratio 0: no PV left today for as long as it lasted, the DP buys), and a
  charger's power as its last reading for as long as it was gone (11 kW taken out of a house load that no longer had
  them: a negative base load). Now:
  - the level is held for 15 min, then unknown — no session is started on it. Not the battery SoC's 2 min: the one long
    dropout in 10 days was an HA restart, 251 s (2026-12-22 09:08), and a car's level moves 3–4 % in 15 min at 11 kW.
    `Emergency` charges on the last known level; the car stops itself. The last reading goes over a restart with the
    session state (`restore_state`): an HA restart restarts PVControl too, minutes before the car's sensor is back.
  - today's PV energy keeps its last reading *with its time* (`CounterInterpolator.Today`), and the day ratio compares it
    with the forecast up to that time: it stays as last measured, however long the counter is gone — no hold time to
    choose. Nothing read today is 0 Wh as of midnight: the forecast as it is.
  - the power averages take the unavailability in (`RunningIntAverage.AddValue(null)`): a silent sensor's value holds, an
    unavailable one's leaves with the average's window. Every cycle reads every power (`HouseEnergy.ReadPowers`), so an
    event lost is caught up too.
  - a load whose power isn't measured counts with its usual power while its switch is on, else 0
    (`SchedulableLoadRuntime.PowerW`): one number, taken out of the house load, put back for the floor's deficit and
    counted by the import cap — 0 W made the car's 11 kW the house's. It keeps the battery's hold for its grid session
    (`MayBeDrawing`) — the plan's word, instead of the battery feeding a car nobody measures. An unknown house load
    leaves no PV free for the loads (`NetPvW`) and isn't a deviation from the forecast.
  - one reader for the power and energy sensors (`Extensions.Reading`): the import cap parsed whole numbers only, "609.4"
    would have been no reading.
- **At an enforced minimum a hold is always offered, and only a mode that delivers crosses it.** Two rules met wrongly
  under the enforced 25 %. (1) `NormalCrossesFloor` looked at the energy at the quarter's end only: with PV above the
  load normal ends higher and never crossed, so at 24 % no hold was offered, normal paid the full floor penalty for
  its start, and the cheapest way out was a charge from the grid — in the sun. Now the lower of start and end counts.
  (2) The hold was offered only where `HoldAllowed` said so; at an enforced floor it is now an action in every quarter
  (used only where normal would cross). Replayed on 114 cases: all 26 live snapshots plan the same; 13 enforced-25 %
  cases changed, each cheaper (0.3–4.7 ct) and without a floor penalty. It reaches further than the PV case: under
  the market tariff an enforced plan now also holds in the drift band until the cheap hours (2026-11-03 at 24 %: held
  12:30–23:00 instead of charging at once) — what the band is for.
- **A load's price at the floor is its energy, not the floor's penalty.** `DpLoadPricer` keeps the plan's modes and adds
  the load. Where the plan ran normal just above an enforced minimum, the load took the battery under it, and the
  penalty became the load's price (2026-12-16 13:00: 3.93 €/kWh instead of 0.27): no session was ever cheap enough. Such
  a quarter is held, as the plan itself would with the load in it.
- **The top-up's goal counts the battery at the minimum, not under it.** `TopUpGoalOf` walked the forecast load down from
  the start energy without a floor, so from an enforced minimum it saw a battery far below and capped the goal at what the
  cheap quarters add to *that*. The walk now stops at the hard floor.
- **The cost log books a quarter only once its row is stored.** The counters' bases moved on before `InsertAsync`: a locked
  DB lost the quarter's € for good. The booking works on a copy (`CounterReader.Copy`) and is taken over after the insert;
  the next run then books both quarters in one row. The DP starts before the price publishing and the cost log for the
  same reason: an exception there left it without a run.
- **A warm-water start by hand gets the same patience as our own.** With `Auto` on, a one-time heating switched on by
  hand was switched off in the next cycle, before the heat pump took it, since the control waited (`StartAckTimeout`,
  10 min) only from its own command. `RunTrack.WaitingSince` counts from the switch, whoever switched it on. And without a tank temperature nothing is planned — the
  request stays open instead of being used up by a plan that couldn't be made.
- **What the user sets is planned with, whichever way it arrives.** A command writes the entity over MQTT and HA answers a
  moment later; the replan it asked for could run before that and plan with the old value, and nothing asked again.
  `ReplanPolicy` now compares the settings the last plan used (`LoadSettings`) with the current ones. Commands and
  availability changes also wait for a cycle in progress (`BetweenCyclesAsync`): they changed state it was reading.
- **"Settled" comes after the re-read, not before it.** Two minutes into a start HA's states are read once more, and then a
  total HA still has no number for counts as new (from 0). The flag was set while that read was still under way, so a
  total whose number it was about to bring could begin at 0. It is now set when the read is done, also when it failed (a
  `finally`: otherwise such a total would wait for ever). And a request's timeout is a `TaskCanceledException`, which the
  read let through as if the host were shutting down: at the start that ended PVControl's initialisation.
- **The battery's average cost lives in `totals.json`** like the sums: read from its HA sensor it started from 0 whenever HA
  had none yet, and blending from 0 makes the stored energy look cheap for days. Until the average is known nothing is
  blended. The sensors are subscribed only once totals, tariffs and settings are restored (`HouseEnergy.FollowSensors`):
  an event before that booked with the YAML's defaults.
- **A bulk charge's current goes back to the maximum when PV Control stays away.** The reconciler put the inverter from Manual
  Mode back to Self Use after 5 min but left the charge current: after a throttled bulk charge the battery would have
  charged from PV at a few ampere. It waits 5 s first, as the script does: the full current never runs as a force charge.
- **The deploy never leaves the add-on down.** A failed stop raised at once, and a stop that failed only in its answer left
  NetDaemon off; it now makes one start attempt and then reports the stop's error. A version that can't be confirmed ends
  with an error code.
- **A forecast of zeros is no forecast** (`OpenMeteoEntitiesSource`: all quarters 0 means the integration has no data yet),
  and an hour repeated in October replaces its first reading instead of throwing; the DP is due again when the clock goes
  back.
