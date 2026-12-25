# PVControl
Optimizes battery usage and grid import costs using dynamic EPEX Spot pricing, PV forecasts (OpenMeteo), and historical load data.

Every 15 seconds the app runs a forward simulation in 15-minute slots (now → end of tomorrow) to predict battery SoC and decide the inverter mode. All decisions are derived from this simulation — no separate heuristics.

**How it works:**
- Forecasts house load from historical SQLite data (weighted average)
- Plans with the PV forecast of the first usable source (`PvForecast: Mode: Steer` — GeoSphere, else Open-Meteo, both with their learned correction; [PV forecast](#pv-forecast)), corrected by today's actual PV (day ratio) and, for the next hour, by the live PV relative to what the forecast expected in the last 15 min (`tools/PVNearTermBacktest`)
- Runs a slot-by-slot simulation (`EnergySimulator`) to find when the battery will drop below the minimum SoC
- If grid charging is needed, charges just enough to clear the coming trough, in the cheapest quarter-hour plus the cheapest quarters under the max force-charge price — so a larger need moves earlier into a cheap band instead of spilling into expensive slots after it
- Optionally discharges to the grid opportunistically during high-price periods
- Schedules extra loads such as an EV charger (see [Schedulable loads](#schedulable-loads))

PVControl itself only sets entity states — you use HA automations to act on them.

Design details live in [`src/PVControl/ARCHITECTURE.md`](ARCHITECTURE.md).

Deployed, PVControl lies in `apps/plugins/PVControl/` with `PVControl.yaml` and its cost log `energy_costs.db` (`EnergyCostDBLocation`); the load forecast reads the DataLogger's DB from there as `../DataLogger/energy_history.db` (`DBLocation`, the default).

## Main entity for automations

**`sensor.pv_control_mode`** — current inverter operating mode

| Value | Meaning |
|---|---|
| `automatic` | Default/transitional state |
| `normal` | Normal self-consumption operation |
| `force_charge` | Charge battery from grid — scheduled cheap window |
| `force_charge_grid_only` | Negative import price: PV disconnected, grid charges the battery and powers the house |
| `grid_only` | The battery never discharges: the grid covers a deficit, a PV surplus charges the battery (the rest is exported) — holds the battery at its minimum until the scheduled charge window, or while a PriorityPlus session that needs grid runs without enough PV (`charge_Reason` `LoadFromGrid`; only while that load really draws power — otherwise `normal`) |
| `force_discharge` | Opportunistic export to grid during high-price periods |
| `feedin_priority` | Feed all available energy to grid |

Whether the battery may charge from PV and whether PV surplus may be exported are separate decisions —
`binary_sensor.pv_control_battery_charging_enabled` / `binary_sensor.pv_control_export_allowed` below, and the
attributes `charge_enabled` / `export_allowed` of `sensor.pv_control_mode` (part of the command's version). In
`normal`, `feedin_priority` and `grid_only` HA applies them as the integration's mode-8 loops (table below; `grid_only`
with export not allowed as mode 8 with the battery at 0 W); in the grid-charge and discharge modes they have no effect on
the inverter.

Before negative export prices later the same day, PV surplus is fed in while the price is still
positive (battery charging off, reason `RoomForNegativeExport`) as long as 70 % of the PV surplus
forecast in the negative hours would fill the battery anyway — the battery then charges in the
negative hours instead of the PV being curtailed. Independent of opportunistic export.

## Control entities

| Entity | Description |
|---|---|
| `select.pv_control_mode_override` | Manually override the current mode |
| `switch.pv_control_enforce_preferred_soc` | The preferred minimum becomes the hard floor: never drained below, not even by an unforeseen load (reserve for power outages) |
| `switch.pv_control_force_charge_at_cheapest_period` | Battery top-up (one-shot): reach `number.pv_control_forcecharge_target_soc` by `time.pv_control_topup_ready_by` — the first time it comes round after the switch went on; never set, the next start of PV — buying only what PV won't deliver by then, charged only in quarters at or under `number.pv_control_max_price_for_forcecharge`, which also caps how high the target can go (a shortfall is accepted; holding the battery on the way may cost a little more, see the DP section). Turns itself off once the deadline has passed; attribute `armed_at` (when it was armed, read back after a restart) |
| `time.pv_control_topup_ready_by` | Ready-by time of the battery top-up (once set, HA keeps a time; unset means the next start of PV) |
| `switch.pv_control_enable_opportunistic_export` | Enable opportunistic discharge to grid during high-price periods (never under the hard floor — the enforced preferred minimum) |
| `number.pv_control_preferredbatterycharge` | Preferred minimum SoC (%): what planning keeps (see below) |
| `number.pv_control_max_price_for_forcecharge` | Price ceiling (ct/kWh) for grid import during force-charge; also the "cheap grid" threshold for PriorityPlus loads |
| `number.pv_control_forcecharge_target_soc` | Target SoC (%) of the battery top-up |
| `select.pv_control_import_tariff` | Import tariff: `Market` or `Fixed` (see [Tariffs](#tariffs)); attributes `active`, `effective_from`, `previous`, `since` |
| `button.pv_control_tariff_apply_now` | The tariff selects' pending choices take effect now (from the running quarter), not at `TariffSwitchTime`; a confirmation is the dashboard card's (`tap_action` … `confirmation`) |
| `select.pv_control_export_tariff` | Export tariff: `SameAsImport`, `Fixed` or `Market` (see [Tariffs](#tariffs)); attributes `active`, `effective_from`, `previous`, `since` |

## Status entities

| Entity | Description |
|---|---|
| `binary_sensor.pv_control_need_to_charge_from_grid_today` | Grid charging needed before next PV period |
| `binary_sensor.pv_control_battery_charging_enabled` | Whether battery charging is currently enabled |
| `binary_sensor.pv_control_export_allowed` | Whether PV surplus may currently be exported to the grid (off during negative export price) |
| `sensor.pv_control_battery_status` | Battery status: `idle`, `charging`, `discharging`, `unknown` |
| `sensor.pv_control_active_network_price_period` | Current network price override period name (SNAP Apr–Sep 10–16; WiNAP Oct–Mar 23–05 from October 2027), or "Standard". A period in `ImportPriceNetworkPeriods` applies between `StartMonth` of `StartYear` and `EndMonth` of `EndYear` (0 = no limit) |
| `sensor.pv_control_version` | Deployed build (see [Build & Deploy](../../README.md#build--deploy)), also the "Firmware" of the PV Control device |
| `sensor.pv_control_health` | `ok` / `notice` / `degraded` / `error` — see [Health](#health) |
| `sensor.pv_control_load_forecast` | Coming night's load (22:00–08:00, kWh) by the weather-aware model — see [Load forecast](#load-forecast) |
| `sensor.pv_control_pv_forecast` | Tomorrow's PV (kWh) of the main forecast source, corrected by what it learned — see [PV forecast](#pv-forecast) |

**Minimum SoC.** Two floors:
- **Absolute minimum** (the inverter's minimum + 2 %): the hard floor, never drained below — held with `grid_only` (the grid covers the load) once the battery reaches it, released only 2 % above it.
- **Preferred minimum** (`number.pv_control_preferredbatterycharge`): what planning keeps — when PV doesn't, a grid charge lifts the coming low (before PV takes over) to it, and planned loads (EV, warm water) never use the band below it. An unforeseen load (e.g. a heat pump run) may drain the battery from there down to the absolute minimum: that band is the reserve. The plan never plans below it: a coming dip is prevented in the cheapest quarters before it — independent of `number.pv_control_max_price_for_forcecharge`, but never in a quarter above the coming 24 h's average price —, buying only what keeps the minimum until PV refills the battery or an as cheap quarter comes after the dip (e.g. midday 0.40 for the evening, the night after at 0.39 for the rest). Once below it (an unforeseen load), it is refilled in the cheapest quarters of the coming 24 h, not while PV charges the battery anyway (if the absolute minimum would be reached before, the hard floor's rules apply).
- With `switch.pv_control_enforce_preferred_soc` the preferred minimum is the hard floor itself, with a forecast margin on top (+1 % per 2 h until the low, at most 4 %). The DP gives it a 1-% drift band (`DpOptions.EnforcedDriftPct`): a hold or a charge may sit up to 1 % under it (the battery drifts a little in a hold, the SoC is read in whole %), so a top-up starts only under minimum − 1 % and then runs on to minimum + 1 %; a quarter in normal/feed-in first never ends under the minimum. A battery hold for a load from the grid (`LoadFromGrid`) that isn't drawing falls back to normal. At or under an enforced minimum, while the house takes more than PV gives, a mode the battery delivers in (normal, feed-in) is always held instead — whatever chose it (the plan, a live fallback, no prices); not a user override.

Grid charge (`need_to_charge_from_grid_today`): the target for the low is the hard floor + the band above it (the preferred minimum, or the forecast margin when enforced) + 1 %. A charge starts when the low would fall 2 % below that target (never below the hard floor itself) and charges just up to it, in the cheapest quarters before the low — or the hard floor is held with `grid_only` when charging isn't cheaper than buying the load. A running charge continues as long as starting one would begin it. Before a PV peak on the way to the low, the charge only fills the room PV leaves (100 % − that peak) and doesn't start for 2 % or less; the rest follows after the peak. Above the price limit a grid charge only protects the hard floor itself (up to it + 1 %), never an enforced floor's forecast margin alone. `sensor.pv_control_mode` has the reason in `charge_Reason`, the running or next charge quarter in `next_charge_window_start/end`.

## Load forecast

The house load forecast is the hour-of-day average of the last days (recent days weighted more; impossible logged hours — negative, parts above their total — dropped, as in the weather model). With `LoadForecast:` in `PVControl.yaml` a weather-aware model is added: base load (that average without the heat pump, plus half of its deviation over the last 48 h) plus the heat pump's space heating from the outside temperature forecast (Pirate Weather hourly) — learned from DataLogger's history as an energy signature (Wh per heating degree below 13 °C, per hour of the day). The heat pump mode decides whether it heats at all. In the backtest over the last year it missed the night load 15 % less than the average, in winter 20 % less (`tools/LoadBacktest/README.md`).

`Mode: Model` (configured) makes PVControl use it, with the average as fallback when the weather forecast or history is missing; `Mode: Shadow` (code default) computes it next to the average without using it. `sensor.pv_control_load_forecast` shows tonight's forecast and its parts (`average_kwh`, `night_base_kwh`, `night_heat_pump_kwh`, `night_temp24`, `heating_on`, `heat_pump_scale`, `source`, `used_by_pvcontrol`), the next 24 h of both forecasts (`next_24h`), and the nights scored so far (`nights`, `model_mae_kwh` vs `average_mae_kwh`) — the comparison keeps running in both modes.

## PV forecast

`PvForecast:` in `PVControl.yaml` compares PV forecast sources and learns a correction for each of them. `Mode: Shadow`
computes, logs and publishes it, the planners keep the raw Open-Meteo forecast; `Mode: Steer` (live: GeoSphere first)
also gives the planners the PV they plan with — see **Steering** below.

- **Sources** (`Sources:`, by `Type`; each one a class behind `IPvForecastSource`, so a source can be added or removed
  in the YAML alone):
  - `OpenMeteoEntities` — the forecast entities PVControl plans with (`ForecastPVEnergy…Entities`), raw.
  - `GeoSphere` — GeoSphere Austria's data hub at HA's home zone: the 1-km C-LAEF control run's global radiation as
    the expected value and the ensemble's 10th/90th percentile as a band, times `KwhPerKwhM2` (PV per kWh/m²), fetched
    every `RefreshMinutes`. It also logs each ended day's measured radiation (INCA at the home zone, the configured
    stations) and sunshine (`ValleyStation`, `HillStations`: the hills' sunshine minus the valley's is the inversion
    signal of a foggy day). The band is optional: if the ensemble fails, the control run counts alone (logged once).
    Data: GeoSphere Austria, CC BY 4.0.
- **Log** (`DBLocation`, SQLite in the plugin's folder): at `SnapshotHour` every source's forecast for tomorrow is
  noted once (`dayahead`: total, band, hourly, the day's forecast temperature 09–14 h); after the day ends its
  measured PV and temperature come from DataLogger's hours (`actual`); the weather service's measured days go to
  `observation`.
- **Correction:** the median of actual ÷ forecast over the last `WindowDays` scored days (at least `MinScoredDays`,
  otherwise none), shifted by `TemperatureSlopePerK` per K the day is forecast warmer than those days were. The
  cautious value is the source's band low end corrected, or the `CautiousPercentile` of the ratios for a source
  without a band.
- **Snow on the panels** (`PvSnowCover`): a day the weather service measured at least 0.2 kWh/m² at the site
  (`inca_kwh_m2`) but the panels gave under a quarter of their normal yield per irradiance (the 75th percentile of
  the lit days in the last 60) was snow-covered — no forecast error, so it's left out of the correction (the window
  reaches further back). While the last day that could tell (lit, within 5 days) was snow-covered, the forecast is
  scaled by that day's share of the normal yield; the first normal day ends it.
- **Steering** (`Mode: Steer`): the planners' PV (`Prediction_PV`, today and tomorrow per quarter) is the first
  usable source's forecast × its learned factor for the slot's day; hourly values are split evenly into their quarters.
  A source is usable while its last fetch is at most `SteerMaxAgeHours` (6) old, it has learned a correction
  (`MinScoredDays`) and it covers tomorrow's afternoon; otherwise the next source in the list steers (corrected too),
  with none usable the raw Open-Meteo forecast. A source's runs are merged — a GeoSphere run starts at its own time,
  the hours before it stay from the earlier runs; quarters the steering source doesn't have come from the next usable
  source. The running-average correction (today's measured PV) applies on top as before. The first cycle after a start
  waits for the first run (at most 75 s). Health: notice while another source than the first steers, degraded when none can;
  a change of the steering source is logged (`PV forecast steering: …`). The shadow's Open-Meteo source always reads
  the raw entities (`Prediction_PVRaw`).
- **`sensor.pv_control_pv_forecast`**: state = tomorrow's PV the planners use (Steer: the steering forecast's total;
  Shadow: the main source's corrected forecast), unknown when there is none;
  `used_by_pvcontrol`, `steering_source`, `steering_run`, `steering_fallback` (why the first source doesn't steer); `sources`
  (per source: today — the merged runs, the whole day — and tomorrow raw and corrected, tomorrow cautious and high, factor, scored days, temperature
  anomaly, `snow_share` (1 = no snow), `snow_days_skipped`, the mean absolute error raw vs corrected over the backtest window), `recent` (the main source's scored
  days: forecast, corrected, actual), `measured_day`/`measured` (the newest measured day), `attribution`.

## Off-grid

`GridStatusEntity` (`sensor.solax_grid_status`, states `OffGridStates`): when the inverter goes off-grid the house runs
from the battery through its EPS output. After `OffGridLoadPauseMinutes` (5) off-grid the EV is paused (`charge_now`
off, the plan kept) and planned warm-water runs don't start (a running heating finishes, the boost stays allowed); they
resume once the inverter has been on-grid that long again (a flickering grid doesn't restart them). A short dip (the
inverter trips on a grid voltage dip, seconds) changes nothing. Log lines on each change, health `degraded` meanwhile,
`off_grid_since` / `off_grid_pause` on `sensor.pv_control_mode`; after a restart an off-grid phase counts from the
status's last change.

## Health

`sensor.pv_control_health` sums up the checks below every 15-s cycle. A problem counts after 30 s (a single 15-s sensor blip doesn't) and until it has been gone for 1 min; the state is the worst counting problem.

- `ok`: nothing found.
- `notice`: everything runs as well as normal, a configured fallback took over. Shown by the sensor only, no notification.
- `degraded`: it runs, but worse than normal — old or estimated data, something paused, a limit passed.
- `error`: a part of its job can't be done.

| Check | `notice` | `degraded` | `error` |
|---|---|---|---|
| Battery SoC | — | unknown, last value used (≤ 2 min) | unavailable > 2 min → inverter in normal mode |
| Inverter data (run mode, battery/grid/PV power, house load) | — | unknown | unknown > 2 min |
| Import prices | a configured source has no data, another one has | no source has data, the last known prices in use / tomorrow's prices missing after 16:00 | no price for now, not even a held one (mode `normal`, reason `NoPrices`) |
| PV forecast, load prediction | — | a PV forecast source (Open-Meteo entity) unavailable | prediction invalid |
| PV forecast steering (`Mode: Steer`) | another source than the first steers | no source can steer, the raw Open-Meteo forecast in use | — |
| DP planner (selected) | — | its plan stale or missing, the greedy plan steers | — |
| 15-s cycle | — | one failed | 3+ failed in a row |
| Warm water | — | heat pump entities unavailable (control paused) | — |
| Off-grid | — | the inverter off-grid (`GridStatusEntity`), or back on-grid while the loads stay paused | — |
| DataLogger | — | newest hourly row older than 2 h | — |
| Weather forecast (load model) | — | none yet or older than 3 h | — |
| Load forecast (`Mode: Model`) | — | fell back to the average | — |
| Import cap | first import counter failed, a fallback counts | a quarter over `ImportCapWarnW` (9.95 kW) in the last hour | no import counter works, or none configured |
| Inverter sync | — | inverter not in the commanded mode for 2 min | HA reconciler stopped retrying |
| Instances | — | — | more than one live PVControl instance |

Attributes: `summary` (the problems in one line), `issues` (`key`, `level`, `message`, `since`), `last_cycle` (when a cycle last published its inverter command — a cycle that throws before it doesn't move it), `version`. If NetDaemon itself stops, or every cycle fails, `last_cycle` gets old (2 min): HA's inverter sync applies no new command and no refresh (a Manual Mode charge is set back to Self Use after 5 min), the import limit falls back to the cap, the stopped alarm fires. The automation [`HA/Health.yaml`](HA/Health.yaml) notifies on every level change except between `ok` and `notice` (PVControl publishes the attributes before the level, so the message carries the matching summary; after a restart the issues that counted are restored, so a lasting problem doesn't read "ok" first), when PVControl stopped running (`last_cycle` older than 2 min) and when it runs again (ntfy to `notify.ha_warnings`; replace it with your notify action).

**States after a start:** NetDaemon reloads the apps on every connect to HA (a deploy, an HA restart). PVControl then reads all states from HA once more — before it restores anything, and again 2 min later — and reads an entity from that copy wherever NetDaemon's cache holds it older, until the cache has a newer value (`SettledHaContext`; the log names each corrected entity).

## Import cap

The network power price (from 2027) counts the month's highest 15-min mean grid import; above 10 kW it costs extra. PVControl keeps every 15-min block (clock quarters, as the meter bills them) under `MaxGridImportW` (9.9 kW):

1. **Battery grid charging is throttled first:** the charge current of a grid charge in `sensor.pv_control_mode` (`battery_current_a`, `battery_power_w` = current × battery voltage) is what the battery may charge so the quarter's mean stays under the cap, in whole amps. It is lowered at once as far as needed and raised only with twice the headroom (from L to R only while the room covers R + (R − L)) — except once per quarter, when a raise goes straight to the whole amps of the room less 0.5 A (a room right at a whole amp doesn't raise and cut again). A charge the plan runs starts at the lowest room over its remaining quarters, planned EV sessions and warm water included, so it doesn't have to be lowered when the EV comes on. A bulk charge stays bulk: it follows the limit with its charge current.
A missing live reading (grid, house load, PV) is bridged with its last value for 2 min; longer, the guard is blind: the extra loads paused, the battery's charge limit as last decided, no shave — never read as 0 W.
2. **Then the extra loads are paused** (`charge_now` off, reason "Import cap: paused"; an off-grid pause says "Off-grid: paused", see Off-grid), until there has been room for them for 3 minutes without a break: for their usual power (`charge_power`), or what they drew in this session if that was more, plus 0.5 kW. The house load without them is the middle one of the last three cycles, since their own meter follows the house load a few seconds late. Their plan stays. An HA automation outside this repo ("Car Charger") switches the EV on `charge_now`; it waits 1 min before acting, which `ImportCapReactionSeconds` covers.
3. **Then warm-water heatings wait** until there is room for the heat pump.

**The battery covers what can't be paused** (`ImportCapBatteryShave`, on by default): a load PVControl didn't switch on (the carport socket by hand), house spikes, and an extra load that still draws while its pause goes through (the automation's minute, the car's ramp down). It discharges only what the quarter's mean needs: the import budget left (the cap × 15 min less what the quarter has imported) spread over the time left — above the cap while the quarter so far stayed under it, so a short spike early in a quarter costs no battery energy. Down to the absolute minimum (`shave_floor_pct`: the inverter's minimum + 2 %, 12 %), below a preferred minimum — the cap matters more; it starts only 2 % above it. The loop "Enabled No Discharge" gets that floor as its minimum SoC (it discharges only for the shaving); "Enabled Feedin Priority" and "Negative Injection Price" keep `min_soc_pct`, which also bounds their own deficit discharge, so they shave only down to it. Attributes of `sensor.pv_control_mode`: `import_limit_w` (that spread budget in 100-W steps while house load − PV is within 2 kW of it, else parked at 30 kW — so the inverter's number is only written when it matters), `shave_need_w` (the battery's setpoint), `shave_w` (the part in a direct command's `battery_power_w`).

- In the mode-8 loops (grid_only with export, the flag-off normal/feedin modes) the inverter shaves itself: the solax-modbus integration discharges whatever house load − PV exceeds `number.solax_remotecontrol_import_limit`, which the automation "PV Control - Import Limit" keeps at `import_limit_w` (the cap when PVControl's last cycle is older than 2 min).
- A direct command (a grid charge that isn't bulk, grid_only without export) turns into a discharge of `shave_w` instead of its charge (one still running while an EV pause goes through included); it runs 180 s and is refreshed after 60 s, so it ends within 3 min if PVControl stops. The setpoint rises at once and falls only by 300 W or to 0 (each change rewrites the mode-8 block).
- `normal` (Self Use) covers the house from the battery anyway; a bulk charge (Manual Mode) and `force_discharge` don't shave — a bulk charge doesn't start while a shave is needed (it runs as a VPP charge, which can), one already running stays.
- Below a preferred minimum after a shave, the plan charges back up to it from the grid as for any other drop below it.

The extra loads count what they draw. One that was just switched on — a new session, or a resume after a pause — reserves what it doesn't draw yet of its usual power (`charge_power`) for up to 3 minutes until it draws (the car ramps up, the automation waits); after that an asked load that draws nothing (a full car, nothing plugged in, `Emergency` left on) reserves nothing. If it starts drawing later, the guard sees it in the next cycle like any other new load.

Nothing reacts instantly (automation delays such as the EV's 1 min, inverter and car ramps), so the guard assumes the current power keeps flowing for `ImportCapReactionSeconds` (90 s) after any change. A change late in a quarter only takes effect in the next one. The plan respects the cap too: grid charging only gets what the load leaves under it, so NeedToCharge takes more cheap quarters at lower power, and PriorityPlus never plans a load over the cap.

A finished quarter over `ImportCapWarnW` (9.95 kW) is logged as a warning and degrades health for an hour; one slightly over the 9.9 kW cap isn't.

The import is counted from `TotalImportEnergyEntities` in list order. The first counter (the utility meter via wM-Bus) is used while it works. The next one (the inverter) takes over only while the first is unavailable, or frozen while the next keeps counting. A counter that doesn't change is no failure: no import. The quarters are tracked as UTC instants, so the clock changes in March and October lose none. An extra load (EV) counts against the budget whether PVControl switched it on or not — a charger started by hand draws import all the same.

| Entity | Content |
|---|---|
| `sensor.pv_control_mode` (command attributes) | The mode is also the inverter command; `plan_mode`/`plan_reason`: the plan's own mode before the live rules (a restart continues from it); attributes `battery_power_w` (+ charge, − discharge: `battery_current_a` × the measured battery voltage — the hardware maximum, lower only while the import cap limits below what the path charges; the voltage is taken when the command changes, a 5-V step alone is no new command), `bulk` (grid charge at full power, see below), `charge_energy_wh`, `charge_target_soc`, `charge_start`, `charge_until` (the running grid charge in the plan, else the next one: energy into the battery, the SoC it reaches — shown anew only on a change of 2 % or more or for another charge —, its slots; `next_charge_window_start/end` and `price` are the same charge), `vpp_charge_limit_w` (what a VPP charge reaches at the current SoC), `seq` (version, grows with every change — not with a restart: the published command is restored and only a different one gets a new version), `issued` (when `seq` last changed), `import_cap_reason`, `cap_kw`, `allowed_kw` (mean allowed for the rest of the quarter), `extra_loads_paused` (the import cap's), `off_grid_since`, `off_grid_pause` (see Off-grid), `headroom_w` (room for a new load), `voltage_v` (the battery voltage used), `max_current_a` (the hardware maximum); `grid_eur`: the plan's grid cost over the horizon (import − export, €, whole cents — compare with the DP shadow's `dp_grid_eur`). After a restart the planners continue from the published state (mode, `charge_Reason`, `bulk`, the flags — not a user override or the bug-fix kick): a running charge keeps its path; also restored: the minimum run of a charge (`issued`), the cap's paused loads (`extra_loads_paused`), and the running quarter's import (the meters' readings at its start from HA history — the guard knows the quarter instead of estimating it) |
| `sensor.pv_control_vpp_charge_limit` | Battery charge power a remote-controlled (VPP) grid charge reaches at the current SoC (W), learned per 5-% SoC bucket: a charge clearly under its command is the limit, one that reaches its command raises a bucket below it (never lowers one); attributes `at_0_pct_w`, `slope_w_per_pct`, `learned`, `at_50_pct_w`, `buckets` (the learned readings, restored after a restart) |
| `sensor.pv_control_import_quarter` | The running quarter's mean import if the current power continues (kW); attributes `quarter_start`, `imported_kwh`, `complete` (tracked from its start), `counter` (the counter in use) |
| `sensor.pv_control_import_month_peak` | The month's highest 15-min import so far (kW, each quarter scaled to exactly 15 min — what the meter bills); attribute `quarter_start`. After a restart restored from this sensor and the DataLogger's `maxquarterimport` (the higher one) |

| Setting | Meaning |
|---|---|
| `MaxGridImportW` | Highest mean grid import of any 15-min block, W; 0 = off |
| `ImportCapReactionSeconds` | How long a requested change takes to show at the meter, s |
| `TotalImportEnergyEntities` | Grid import counters (kWh) in priority order (also the cost log's import) |
| `BatteryVoltageEntity` | Battery voltage: W per A of the charge current, in the plan, the import cap and the command (230 V without it) |
| `MaxBatteryChargeCurrrentValue` | Hardware charge current limit, A |
| `InverterSyncEntity` | HA's feedback whether the inverter runs the command (`binary_sensor.pv_control_inverter_in_sync`) |
| `VppChargePowerAt0PctW`, `VppChargePowerSlopeWPerPct` | Default line of the VPP charge power by SoC (W = At0 + Slope × SoC) until the curve is learned |

## Inverter control (HA side)

PVControl only publishes `sensor.pv_control_mode` (state = mode, attributes = how to run it); all inverter writes are HA automations, so another inverter only needs another script. For the SolaX X3-Hybrid G4 the modes run in RAM as VPP mode 8 ("Individual Setting – Duration Mode") through the solax-modbus integration's `*_direct` entities — no EEPROM writes for mode changes or charge power. The inverter limits VPP charging, falling with the SoC (~5.1 kW at 20 %, ~3.3 kW at 63 %; Manual Force Charge ~7.45 kW); PVControl learns that curve from VPP charges that run below the command (`sensor.pv_control_vpp_charge_limit`). The plan chooses the path when a grid charge starts: VPP if it puts the energy to the target into the battery within the quarters that cost the same — with hourly prices up to the rest of the hour, with quarter-hourly prices usually one quarter — else `bulk` if that delivers more energy over those quarters (both paths as the import cap leaves them per quarter, VPP falling with the SoC), else VPP still. Bulk is Manual Mode + Force Charge (30 A, or the import cap's current), two EEPROM writes per charge session. A planned charge may start anywhere in its price block, but not so late that it needs full power where starting earlier in the same block (same price) would have stayed on VPP. The plan models the battery at the path's power (VPP by the curve, PV included). A `force_charge` set with `select.pv_control_mode_override` is always bulk; the import cap doesn't change the path — a bulk charge runs at `battery_current_a` (written to the battery charge current before Manual Mode starts, back to the maximum after it), and `force_charge_grid_only` is never bulk. A started grid charge runs at least 1 minute unless the user changes the mode.

| File | Content |
|---|---|
| [`HA/InverterHelpers.yaml`](HA/InverterHelpers.yaml) | Package: applied `seq`, applied time, re-apply counter, blocked flag, `binary_sensor.pv_control_inverter_in_sync` |
| [`HA/ApplyMode.yaml`](HA/ApplyMode.yaml) | `script.pv_control_apply_mode`, the only writer of the inverter state: base work mode (only when it changes), Manual Force Charge for `bulk`, else the mode 8 block (PV limit, battery push power, run time 1200 s, NextMotion back to the base mode) or VPP off; records the applied `seq` |
| [`HA/InverterSync.yaml`](HA/InverterSync.yaml) | Reconciler: applies a new `seq`, re-applies when the inverter left the commanded state (at most 5 times per version, 30 s apart, then blocked + notification; 10 min in sync clear the count and the block), refreshes the mode-8 run time after 600 s; only while PV Control runs (mode 8 then returns to Self Use by itself; Manual Mode is switched back to Self Use after 5 min without PV Control) |
| [`HA/ImportLimit.yaml`](HA/ImportLimit.yaml) | Keeps the loops' import limit (`number.solax_remotecontrol_import_limit`) at `import_limit_w` while a loop runs; the cap when PVControl is stale |
| [`HA/Mode.yaml`](HA/Mode.yaml) | Mode change notifications |

| PVControl mode | Inverter |
|---|---|
| `normal` | Self Use, VPP off (charge current at the maximum) |
| `normal`, charging off | Self Use + loop "Enabled Feedin Priority" (as `feedin_priority`) |
| `normal`/`feedin_priority`, export off | Self Use + loop "Negative Injection Price": PV to house and battery (target 100 %, charge limit 100 % — 0 % with charging off or in `feedin_priority`), PV limited so nothing is exported, a deficit from the battery |
| `feedin_priority` | Self Use + the solax-modbus mode-8 loop "Enabled Feedin Priority" (`select.solax_remotecontrol_power_control_mode`, autorepeat, RAM): battery 0 W while PV covers the house, else the deficit down to `min_soc_pct`; the surplus is exported |
| `force_charge`, `bulk` | Manual Mode + Force Charge (30 A), VPP off |
| `force_charge` | Self Use + mode 8: PV unlimited, battery charges at `battery_power_w` (the inverter limits it by the SoC) |
| `force_charge_grid_only` | Self Use + mode 8: PV 0 W, battery charges at `battery_power_w` (the inverter limits it by the SoC) |
| `grid_only` | Self Use + the mode-8 loop "Enabled No Discharge": the battery never discharges, a PV surplus charges it (charge limit 100 %, 0 % with charging off), the rest is exported; with export not allowed mode 8 with battery 0 W (PV curtailed to the house) |
| `force_discharge` | Self Use + mode 8: battery discharges at `battery_power_w` |

**The mode-8 loops need** the inverter's `select.solax_parallel_setting` = `Free` (a single inverter; as `Master` the integration computes them from the parallel system's totals — all 0 here) and the integration's disabled-by-default entity "House Load Alt" enabled (with `Free` a required input; without it the integration stops the loop).

## Price entities

| Entity | Description |
|---|---|
| `sensor.pv_control_current_import_price_brutto` | Current gross import price (€/kWh) incl. taxes, network, markup; `data` attribute holds the full price list |
| `sensor.pv_control_current_export_price_brutto` | Current gross export/feed-in price (€/kWh); `data` attribute holds the full price list |
| `sensor.pv_control_current_market_price` | Current market (exchange) price, netto (€/kWh), from the price source in use — whatever the tariff; `unknown` while no price covers now (never 0). The DataLogger logs it |
| `sensor.pv_control_best_import_price_today` | Cheapest import price slot today (€/kWh) |
| `sensor.pv_control_best_export_price_today` | Highest export price slot today (€/kWh) |
| `sensor.pv_control_price_publication` | When tomorrow's prices arrived today (`HH:mm`, `pending`, or `published` after a restart) — the market's prices, whatever the tariff; attributes `prices_until` and `days` (the last 14 days' publication times, each with `sources`: when every price entity first had tomorrow) |

Price sources (`CurrentImportPriceEntities`, ha_epex_spot sensors) are all equal: PVControl uses the one whose price data reaches furthest, so whichever publishes tomorrow first wins (on a tie the earlier one in the list). `ImportPriceResolution` applies to every source — with `Hourly`, a 15-min source gives the same hourly prices as an hourly one. A configured source without any data shows up as `price_source` in the health sensor.

Prices are **held**: a quarter no source gives any more keeps the last price PVControl had (day-ahead prices are final once published), from today's midnight on (checked every cycle: a dead source sends no updates). The plan estimates the quarters after the held list's end as usual (the same quarter a day earlier, +`EstimatedPricePremium`); the price shown and booked for now is always a real one. The held lists are kept in `held_prices.json` in the plugin's folder (kept by the deploy), so a restart while every source is down plans with them too. A fixed tariff needs no market price at all (its quarters come from the market list when there is one, else today and tomorrow). Only with no price for now at all — no source for more than a day (the held list used up at midnight), no fixed tariff — the mode is plain `normal` (reason `NoPrices`), never a plan priced at 0 €; the price sensors are then `unknown`, not 0.

The sources are the integration's **market price** sensors (raw EPEX price; its surcharge and tax stay 0 — PVControl adds markup, network fee and tax itself). The integration polls its sources on its own schedule; [`HA/PriceFetch.yaml`](HA/PriceFetch.yaml) calls `epex_spot.fetch_data` every 5 min from 12:45 until one source reaches the end of tomorrow, so the prices arrive minutes after the auction results instead of in the afternoon.

### Tariffs

The two tariff selects choose how prices are formed; the prices themselves come from `PVControl.yaml` (values or HA entities):

| Import tariff | Energy price |
|---|---|
| `Market` | the market price × `ImportPriceMultiplier` + `ImportPriceAddition` |
| `Fixed` | `ImportPriceFixedEntity` (else `ImportPriceFixedValue`), netto — without tax and network fee |

| Export tariff | Feed-in price |
|---|---|
| `SameAsImport` | the import market price, scaled with `ExportPriceMultiplier`/`ExportPriceAddition`/`ExportPriceNetwork`/`ExportPriceTax` |
| `Fixed` | `ExportPriceFixedEntity` (else `ExportPriceFixedValue`) + `ExportPriceFixedAddition` (negative: a deduction, e.g. a reference market value less the supplier's share), as paid |
| `Market` | its own market price sources, `CurrentExportPriceEntities`, scaled as above |

On import the network fee (incl. `ImportPriceNetworkPeriods`) and `ImportPriceTax` apply to both tariffs. A fixed price needs no market price (its quarters cover today and tomorrow), and it gets no risk premium past the published data. `ImportTariffDefault` / `ExportTariffDefault` in `PVControl.yaml` only seed the selects; after that the selects keep the choice (a start with a select different from the default logs it).

**While the fixed tariff is in force** the DP (and the greedy fallback, for the reserve) plans by three rules (`SimulationInput.FixedImportPeriods`): no holds (`grid_only`) where the fixed tariff runs to the plan's end — the grid costs the same later (before a switch to the market a hold may pay for a dearer morning) —, no preferred reserve (the battery runs down to the absolute minimum) unless `switch.pv_control_enforce_preferred_soc` is on (then the preferred minimum is the floor and holds keep it — only there: a hold only in a quarter where normal would take the battery under the floor, so normal runs down to it and then holds; in normal the inverter runs Self Use down to its own minimum), and so no grid charge either: mostly `normal`. A charge before a switch to the market still happens where tomorrow's market is dearer than today's fixed price. The EV planning uses the market prices also then (`HouseEnergy.LoadPlanningInput`): at a fixed price its timing costs nothing, so it sits where the market is cheap — where a switch wants it, and what the tariff advisor compares; the price limit is checked against the fixed price paid. Amounts in its `price_scan` and charge reason are then the market's, marked "(market prices; the fixed price is paid)". The warm water plans on the price paid (its standby loss is real). The greedy simulation is unchanged; the opportunistic export (greedy only) stays for a market feed-in.

Each quarter's DP snapshot (`dp_shadow.db`) also stores every import tariff's planning list (a tariff whose price isn't set, or is 0, is left out) — what the tariff advisor plugin compares.

**A choice takes effect at `TariffSwitchTime`** (default `00:00`, the supplier switches the contract then): until then the select's attribute `active` is the tariff in force and `effective_from` the switch. The plan prices every quarter with the tariff in force then — a tariff chosen in the evening for tomorrow already prices tomorrow's quarters, and the estimates for tomorrow come from that tariff's own prices. The cost log prices each booked quarter the same way. A tariff whose price setting is missing (e.g. `Fixed` without a fixed price) is refused with a warning in the log; the select shows the previous choice. **`button.pv_control_tariff_apply_now`** puts the pending choices in force from the running quarter instead — for a contract the supplier already switched; the quarters before keep the old tariff (`previous`/`since`).

The simulation plans until the end of tomorrow, but tomorrow's EPEX prices only arrive in the afternoon. Until then the missing hours are estimated with the price of the same hour a day earlier (the daily pattern repeats well enough; estimates are never negative). Estimates carry a risk premium (`EstimatedPricePremium`, default 5 %: import × 1.05, export × 0.95), so an estimated slot only wins over a published one when it's clearly better. Price-driven commitments — EV session starts — still only use published prices.

## Cost tracking entities

| Entity | Description |
|---|---|
| `sensor.pv_control_sum_import_cost_brutto` | Cumulative gross import cost (€) |
| `sensor.pv_control_sum_import_cost_energy_only` | Cumulative import cost — energy component only |
| `sensor.pv_control_sum_import_cost_network_only` | Cumulative import cost — network/grid fee only |
| `sensor.pv_control_sum_export_earnings_brutto` | Cumulative gross export earnings (€) |
| `sensor.pv_control_sum_import_export_net_cost` | Net cost = import − export (€) |
| `sensor.pv_control_battery_avg_cost_per_kwh` | Average cost per kWh stored in the battery: each charged kWh split by source (PV free, grid at the import price), blended into the stored energy — the same calculation as the loads' `total_cost` |
| `sensor.pv_control_<slug>_total_cost` (`CostMeters`) | Cumulative cost of a consumer's energy counter (€): each increase priced by the house's source mix of the moment — every consumer in the house gets the same PV/grid/battery shares; PV free, grid at the import price, battery at its average cost ÷ the round trip. Configured: `heatpump` (total = heating + warm water + standby), `heatpump_heat`, `heatpump_ww`; the energy totals are the heat pump's own counters in HA |

**The totals** (the sums above, the cost meters, a load's total energy and cost, and the battery's average cost) are PVControl's own: kept in memory and
written on every change to `totals.json` in the plugin's folder (flushed to disk, replaced in one step; kept by the
deploy). The sensors only show them. At a start each total begins from the file; a total the file doesn't have from HA's
state if that is a number, otherwise what is booked waits on top until a start value is known (a total new to the file —
or still without a number 2 minutes into the start — begins at 0). An unreadable HA state never resets a total.
**Correcting a total by hand:** a value set in HA is overwritten by the next booking. Stop the NetDaemon add-on, change
the value in `totals.json` (or remove its line and set the sensor's state in HA, which then seeds it), start it again.

**A start without price data** (HA itself still starting, e.g. after a power cut): PVControl waits up to 2 minutes for a
price sensor to have data, then starts with the held prices (health shows it) and takes the live prices each cycle once
the sensors have them.

## Battery / forecast entities

| Entity | Description |
|---|---|
| `sensor.pv_control_battery_remainingenergy` | Estimated remaining usable battery energy (Wh) |
| `sensor.pv_control_battery_remainingtime` | Estimated minutes until the battery is full, or down to the hard floor (the preferred minimum while enforced, else the absolute one), at the current rate |
| `sensor.pv_control_info_predicted_soc` | Full 48-h SoC timeline of the plan that steers (JSON attribute, used for Plotly chart) |
| `sensor.pv_control_info_soc_snapshot` | Point-in-time SoC snapshot used for dashboard display |
| `sensor.pv_control_info_max_soc_today` | Predicted peak SoC today (%) |
| `sensor.pv_control_info_min_soc_today` | Predicted minimum SoC today (%) |
| `sensor.pv_control_info_max_soc_tomorrow` | Predicted peak SoC tomorrow (%) |
| `sensor.pv_control_info_min_soc_tomorrow` | Predicted minimum SoC tomorrow (%) |
| `sensor.pv_control_info_predicted_charge` | Predicted total charge energy today (Wh) |
| `sensor.pv_control_info_predicted_discharge` | Predicted total discharge energy today (Wh) |
| `sensor.pv_control_estimated_remaining_charge_today` | Remaining charge expected today (Wh) |
| `sensor.pv_control_estimated_charge_tomorrow` | Total charge expected tomorrow (Wh) |
| `sensor.pv_control_estimated_remaining_discharge_today` | Remaining discharge expected today (Wh) |
| `sensor.pv_control_estimated_discharge_tomorrow` | Total discharge expected tomorrow (Wh) |

## Per schedulable load entities

For each load defined in YAML (e.g. `"EV Charger"` → slug `ev_charger`):

| Entity | Description |
|---|---|
| `select.pv_control_<slug>_mode` | Scheduling mode: `Off` / `Emergency` / `Optimal` / `Priority` / `PriorityPlus` (only if `Mode` isn't set in YAML) |
| `number.pv_control_<slug>_target_level` | Target level (%, °C, …) to charge/heat to (only if `TargetLevel` isn't set in YAML) |
| `time.pv_control_<slug>_ready_by` | "Ready by" time of day (needs HA ≥ 2026.5 for MQTT time entities) |
| `switch.pv_control_<slug>_enforce_ready_by` | Enables the ready-by deadline (off by default) |
| `number.pv_control_<slug>_energy_per_level` | Energy per level unit (kWh/% …) at the meter, charger losses included — learned, editable |
| `number.pv_control_<slug>_charge_power` | Typical power while running (W) — learned, editable. **Set it by hand after lowering the wall box's current:** a load learned above the import cap is paused right after it is asked to run and never finds room to resume, so nothing would relearn it |
| `binary_sensor.pv_control_<slug>_charge_now` | Whether to run this load right now — the entity your automation acts on |
| `sensor.pv_control_<slug>_total_energy` | Cumulative energy consumed by this load (kWh; needs `ActualEnergyEntity`) |
| `sensor.pv_control_<slug>_total_cost` | Cumulative cost for this load (€; needs `ActualEnergyEntity`): PV free, grid at the import price, battery at its average cost ÷ the round trip (per kWh delivered) |

While the load's level sensor is unavailable its last reading counts for 15 min (an HA restart takes minutes); after that the level is unknown: the load isn't started (`Level unknown`), only `Emergency` charges on. `current_level` is empty then.

Attributes of `charge_now`: `charge_status_reason`, `mode`, `target_level`, `current_level`, `power_avg_w`, `net_pv_w`, `charge_start_predicted`, `charge_end_predicted`, `charge_end_predicted_soc`, `planned_sessions` (current/next session plus planned follow-ups), `zz_charge_timeline` (prefixed so it sorts last in the HA GUI), `ready_by`, `energy_per_level_kwh`, `learned_power_w`, `last_plan`, `last_plan_reason`, `restore_state` (the session read back after a restart: running or not, start/stop and their modes for the min-on/min-off latches, the planned sessions), `price_scan` (PriorityPlus: the pricer — `dp: ` while the DP plan steers — then the earliest / cheapest / last plan start with their extra cost, the greedy simulation's cost next to each in brackets while the DP prices, and whether any start was under the price limit). A session window's length comes from the energy still needed (counted from now in the running slot); follow-up sessions cover the rest.

## Schedulable loads

Extra loads (the EV charger) are scheduled by simulating them as an extra load in the house simulation and checking the result. Warm water has its own planner (see below).

**What a load costs** — a start, battery vs grid supply, a split, warm water's price per slot — comes from the plan that
steers (`../Planning/Simulator/LoadPricing.cs`). While the DP steers (`select.pv_control_planner` = dp, plan fresh): a DP plan of the
house without the load (planned when the load replans), the load's quarters replayed with that plan's modes held (a load
from the grid holds the battery with the house, as live; one the battery covers draws it; the import cap trims a charge),
and the battery's energy difference after them at the DP's own cost of the rest (`../Planning/Optimizer/DpLoadPricer.cs`). While the
greedy plan steers, or the DP plan is stale: the greedy simulation with the load against without. The yes/no rules (no new
grid, the overnight minimum, the price limit, the import cap) and the follow-up preview stay on the greedy simulation.

**Modes** form a ladder — each mode runs its own ruleset plus all lower ones, bottom up, and the first one that allows charging wins:

| Mode | Behaviour |
|---|---|
| `Off` | Never runs |
| `Emergency` | Always runs now, no simulation |
| `Optimal` (10) | Only on PV surplus: the house battery must still reach ~100 % today, hold its overnight minimum, and no grid is needed (Priority's check plus the 100 %) |
| `Priority` (20) | May draw the house battery down to its minimum, but never causes grid use. Evening/night sessions start as late as possible before sunrise; a running session stops at dusk |
| `PriorityPlus` (30) | Like Priority, plus grid use when it's cheap (day or night) |

Each mode builds on the one below it, never with its own check of the same thing: one live SoC gate for every mode (never under the preferred minimum; a load starts or restarts 5 % above it, or 3 % above it while PV covers the load), one session check (Optimal = Priority's check plus the 100 %), one forecast for the whole decision: a running session is judged on the PV forecast without the short-term live correction where that is lower (a cloud doesn't count, sun above the forecast does; today's actual/forecast ratio stays) — the checks, the PV-window and dusk gates and PriorityPlus's price scan read the same forecast. A cloud is bridged by the battery; a duller day still shortens the session, and a cloud that stays ends it at the SoC gate. A start uses the full correction.

Planned loads keep the house battery at the preferred minimum in every mode (the band below it is the reserve for unforeseen loads). Grid use is compared by energy: any 15-min slot where the load adds grid import counts, at that slot's price — including the grid covering the house while the battery is held at its minimum.

**PriorityPlus price rule:** every 15-min start is simulated; a start passes when the load adds no grid import, or only at or below `number.pv_control_max_price_for_forcecharge`. Of the passing starts, the earliest wins unless a later one is at least 1 % cheaper overall (extra import cost minus lost export earnings — battery energy the load uses tonight is refilled by tomorrow's PV that would otherwise be exported — plus the round-trip loss of extra battery use). Each start is supplied like Priority — PV and the house battery — if that needs no extra grid (e.g. a ready-by target in the morning from the battery), or if that costs less than directly from the grid (the battery's energy bought back later in a cheaper charge, round-trip loss included — e.g. a short top-up in the dear morning). Otherwise the session takes its energy directly from the grid, not via the house battery (a tie goes to the grid): while it runs and PV doesn't cover house + load, the battery is held (`grid_only`, PV surplus feeds the load first) — or, if the house charges from the grid in that quarter anyway, the load runs along the `force_charge`. If the cheap window is shorter than the session, so no full-length start passes, the load charges just that window (the earliest shortened session that passes, at least `MinWindowMinutes`); the rest follows later. If the best unbroken session runs through dearer quarters between two cheap stretches, the session is split into two blocks with a pause (at least `MinWindowMinutes` each, at least `MinOffMinutes` between them) when that saves at least 5 % and 10 ct: the charger switches once more only where it pays. A planned pause is kept while the session runs; it only resumes in its second block. A planned later start sticks while it stays cheaper than starting now, so forecast noise can't flip it; a running session is never stopped to wait for a cheaper start. Follow-up sessions up to the target are planned as a preview (`planned_sessions`).

**Ready-by deadline** (PriorityPlus only, when enforced): only starts that finish by the next occurrence of the ready-by time count, and the deadline beats the price threshold — if no start passes, the same choice is made among all starts that still finish in time (the earliest unless a later one saves at least the minimum, a running session keeps running, last cycle's plan stays unless clearly beaten); if even now is too late, it starts now. A running session keeps its supply (grid or battery) until it ends.

**Latches** against on/off cycling: once started, a session runs at least `MinWindowMinutes`; once stopped, it restarts no earlier than `MinOffMinutes` later (stops themselves are never delayed). Both are bypassed by a mode change or a change of the settings the decision depends on (minimum SoC, enforce switch, price threshold, target, ready-by); the off-latch also by an availability change.

**Replanning:** the house simulation and inverter mode update every 15 s, but a load's schedule search (the expensive part) only runs every `ReplanIntervalMinutes` or on a trigger — any setting change, availability change, prices that really changed (not every state change of the price entities), a new quarter-hour, house battery SoC or the load's level changing, the load starting/stopping, the house load staying > 500 W and > 30 % off its forecast for 5 min, or a latch ending.

**Learning:** while the load draws power, `energy_per_level` is learned from the energy meter between whole level steps (at least 3 levels within one session, weighted against the stored value as if it had been measured over 20 levels), and `charge_power` follows the measured power (10-min average, only after 2 min of continuous draw, and only below `PowerLearnBelowLevel` — the taper near full isn't the charge power). Both survive restarts and can be set by hand, e.g. after installing a new wallbox.

**YAML configuration** (`PVControl.yaml` → `SchedulableLoads`):

| Key | Meaning |
|---|---|
| `Name`, `Priority` | Display name (→ entity slug) and priority (higher is planned first) |
| `Mode`, `TargetLevel` | Fixed mode / target; omit to get the HA select / number entity |
| `CurrentLevelEntity` | Sensor with the current level (EV SoC %, water temperature, …) |
| `ActualPowerEntity`, `ActualEnergyEntity` | Measured power (W) and energy counter (kWh) of the load — used for learning and cost tracking |
| `MinActivePowerW` | Power above which the load counts as running |
| `PowerLearnBelowLevel` | The charge power is learned only while the level is below this (a car slows down near full; unreadable level: not learned); omitted = always |
| `AvailabilityEntity` | Optional: only plan while this is on (e.g. car at home) |
| `HistoryDbColumn` | DataLogger column with this load's history, subtracted from the house load forecast |
| `EnergyPerLevelUnitKwhDefault`, `AvgPowerWDefault` | Starting values for the learned energy per level and charge power (the numbers win once created); `AvgPowerWDefault` also bounds the metered energy check |
| `MinWindowMinutes`, `MinOffMinutes` | Minimum on-time (also the shortest window worth starting) and minimum off-time |
| `ReplanIntervalMinutes` | Max minutes between schedule searches (default 5) |
| `Icon`, `ChargeNowDeviceClass`, `LevelUnit`, `TargetLevelMin/Max/Step/Default` | Display settings of the auto-created entities |

## Warm water

The heat pump heats the warm-water tank with one-time heatings at the cheapest times that keep the comfort periods warm (e.g. ≥ 42 °C from 06:30 for 1 h and from 19:00 for 2 h); outside them the tank may cool down. In `Auto`, PVControl switches the one-time heating on, and off again once the heat pump has reached the setpoint (its switch stays on otherwise). A heating that runs is never stopped — compressor starts wear the heat pump — the plan may only raise its setpoint; a new planned run needs ≥ 3 K of rise and 60 min since the last heating ended. The heat pump starts a one-time heating only when the tank is at least `OneTimeHysteresisK` (5.5 K) below the setpoint: the plan only makes runs that rise that much and never plans two runs less than the 60-min off time apart (after the last real stop, a start at the earliest in the quarter the off time ends in — the control starts at the exact minute), a setpoint already set but not heating yet (armed by hand, or a boost at the maximum) is planned to start once the tank has cooled to it, PVControl's own start that the heat pump doesn't heat within 10 min while the tank is above setpoint − hysteresis is switched off again (no off-time; one armed by hand or at the heat pump is left alone), a switch the heat pump doesn't take at all (never active) after 10 min whoever switched it on, a boost sets at least tank + `OneTimeHysteresisK` as the setpoint before its heating runs (so the heat pump starts at once; at most `MaxTemp`, above that it stays armed with the reason "waiting for the heat pump (starts at ≤ x °C)"), and raising the boost over an armed start raises its setpoint. Set the heat pump's own warm-water setpoint low (e.g. 20 °C) as a safety net before switching to `Auto`.

How it decides: a tank model learned daily from 10 days of HA history (in the background, retried hourly while the history is unavailable; after a start the controller neither plans nor switches until the first fit has finished — reason "Learning the tank model") (heating ~17 K/h, slower in the degrees where the runs measured it slower — median of the runs per 1-K band —, standby loss growing with the temperature, ~1.7 kW) and what a kWh of heating costs in every 15-min slot (the load pricing above — the DP's while it steers: PV surplus = lost export, battery energy = what it is worth to the rest of the plan, otherwise the import price). A dynamic program picks the cheapest heating slots. Heating early to a higher temperature (up to 57 °C) only wins when the price difference beats the extra heat loss — measured, a tank at 57 °C loses about twice as much per hour as one at 42 °C. The heat pump's efficiency follows the outside temperature (air/water, 2.2 % per K measured for warm water, `EfficiencyChangePerK`, from the weather forecast of `LoadForecast`), so a warm afternoon counts cheaper than a cold evening. Hours without a published price yet (tomorrow, before ~13:00) are priced with estimates (see "Price entities"); the plan sensor shows `prices_known_until`, `outside_efficiency`, `priced_by` (`dp` / `greedy`) and `restore_state` (the control's last command, start and stop and the boost — read back after a restart).

| Entity | Description |
|---|---|
| `select.pv_control_warm_water_mode` | `Off` (heat pump automatic, PVControl only forecasts it), `PlanOnly` (default: plans and publishes, never touches the heat pump), `Auto` (PVControl runs the one-time heatings) |
| `number.pv_control_warm_water_comfort_temp` | Comfort temperature, default 42 °C — the plan aims 1 K above it (`ComfortMarginK`) for model error |
| `time.pv_control_warm_water_morning` | Start of the morning comfort period (default 06:30, lasts 60 min) |
| `switch.pv_control_warm_water_morning_enabled` | Morning comfort period on/off (default on) |
| `time.pv_control_warm_water_evening` | Start of the evening comfort period (default 19:00, lasts 120 min) |
| `switch.pv_control_warm_water_evening_enabled` | Evening comfort period on/off (default on) |
| `button.pv_control_warm_water_boost` | "Warm water now": heats to the boost temperature right away in any mode (a running heating keeps going, at least to the boost temperature). Before its heating runs the setpoint is at least tank + `OneTimeHysteresisK` (the heat pump wouldn't start a smaller one), so the tank may end up to 5.5 K above the boost temperature; at most `MaxTemp`. The boost ends when reached, when the heat pump stopped, or after 3 h; the plan sensor shows it (`boost to … °C`, with the setpoint when it is higher, attributes `boost`, `boost_since`). ~3 K take ~11 min, from 30 °C to 45 °C ~50 min |
| `number.pv_control_warm_water_boost_temp` | Boost temperature, default 45 °C |
| `sensor.pv_control_warm_water_plan` | State: the next heating (`06:15 → 44.5 °C`), `heating to … °C` or `no heating planned`. Attributes below |

Attributes of `sensor.pv_control_warm_water_plan`:

| Attribute | Meaning |
|---|---|
| `mode`, `boost`, `boost_since` | Current mode, whether a boost is going and since when |
| `control` | What the control did or waits for this cycle (e.g. `Plan: start heating to 44.5 °C`, `Waiting for the heat pump to start (2 min)`, `Plan only (not controlling)`) |
| `temperature`, `comfort_temp` | Tank temperature now, comfort temperature |
| `runs` | Planned heatings: `start`, `end`, `from_temp`, `to_temp`, `power_w` |
| `automatic_runs` | What the heat pump's own automatic would do (from its setpoint, 5 K hysteresis) |
| `plan_cost_eur`, `automatic_cost_eur` | Heating cost of both until the end of tomorrow — the difference is the expected saving |
| `comfort_deficit_k`, `automatic_comfort_deficit_k` | Largest shortfall below the comfort minimum (0 = all comfort periods met) |
| `temp_forecast` | Planned tank temperature every 30 min, `[time, °C]` |
| `model` | Learned tank model: `heating_k_per_h`, `heating_k_per_h_by_degree` (measured rate per 1-K band; only bands slower than `heating_k_per_h` count, above the highest band its rate), `loss_k_per_h_at_42` / `_at_55`, `power_w_at_45`, `usage_k_per_h` (per hour of day), `fitted` |
| `last_plan`, `last_plan_reason` | When and why the plan was last made |

**Getting started:** deploy (mode starts as `PlanOnly`), compare `runs` with `automatic_runs` and `plan_cost_eur` with `automatic_cost_eur` for a day or two and check `model` looks plausible; then set the heat pump's own warm-water setpoint low (e.g. 20 °C) and switch to `Auto`, watching `control`.

YAML (`PVControl.yaml` → `WarmWater`): the heat pump entities (temperature, heating/one-time active, one-time setpoint and switch, automatic setpoint, power), `HistoryDbColumn`, `MaxTemp`, `ComfortTempDefault`, `ComfortMarginK`, `BoostTempDefault`, `OneTimeHysteresisK`, `ComfortPeriods` (name, default time, duration), `RunStartCostEur`, `ReplanIntervalMinutes`, `HistoryDays`.

## DP plan

Next to the greedy plan a dynamic program plans the battery over the whole horizon at once
(`Optimizer/BatteryDpPlanner`: states = SoC in 0.25-% steps, per quarter normal, grid_only or a grid charge to a
target on the VPP or bulk path, the flows by the simulation's own function). Both plans are judged by one cost model
(`PlanEvaluation`): grid cost, a penalty per % and quarter below the preferred minimum (and, practically forbidding,
below the hard floor), minus the value of the energy left at the end — at what refilling it would cost (the cheapest
import price of the horizon's last 24 h, after the round trip), so no plan buys energy for after the horizon. Every `IntervalMinutes` (default 5) it runs in
the background on the greedy run's input; `select.pv_control_planner` decides whether it steers (below).

| Entity / file | Content |
|---|---|
| `sensor.pv_control_dp_shadow` | State: the last DP plan's mode in the running quarter (read again every 15-s cycle, so it changes at the quarter boundary together with `sensor.pv_control_mode`); attributes: `greedy_mode_now`, `agree_now`, `saving_eur` (greedy − DP total), both totals, grid costs, band penalties and end shortfalls (`*_end_shortfall_eur`: the plan ends under the preferred minimum — the DP plans to end at least there), both plans' lows, both plans' grid charges (`start`, `end`, `kwh`, `avg_price` — weighted by energy), `runtime_ms` |
| `sensor.pv_control_dp_shadow_predicted_soc` | The DP's predicted SoC in the format of `sensor.pv_control_info_predicted_soc` (`data_actual`: `datetime`, `soc`, `mode`, `extra_load`, `export_allowed`; past quarters the same actual SoC) — a second graph only swaps the entity; state: the DP's SoC now; plus `battery_value`: what a kWh the battery delivers is worth at the end of the quarter, €/kWh — the plan holds where the import price is below it, uses the battery where it is above, charges where the price is below it × 0.9025 |
| `dp_shadow.db` (plugin folder) | Table `shadow`, one row per quarter: SoC, both modes, both totals and grid costs, both lows, both next charges, run time. Table `forecast`, one row per quarter: the whole planning situation (`ForecastSnapshot`: forecasts, prices, planned extra loads, settings, the current mode, the VPP curve; gzip JSON, a few kB) — rebuilt exactly with `ForecastSnapshot.ToInput()` for a replay of the DP on its own path |

**Which plan steers: `select.pv_control_planner`** (`greedy` / `dp`, default `greedy`). With `dp` the inverter command
comes from the DP plan — the current quarter and the next grid charge; override, minimum run, import cap guard and the
HA reconciler act on it exactly as on the greedy plan — and the DP runs every minute — and right after every replan request: a user change, new prices, a tariff switch, the house load off its forecast, the top-up's end (its plan then goes out with one more cycle). After a start the
first cycle waits for the first DP plan (2–4 s, at most 30 s) before it publishes a command. The DP plans from the mode
the steering plan runs in the current quarter (its own while it steers). A DP plan older than 10 min (or
none yet) never steers: the greedy plan takes over and `sensor.pv_control_health` reports "DP plan stale" (degraded).
`sensor.pv_control_mode` shows `planner` (in effect) and `planner_selected`; a DP charge or hold carries its reason
from the DP's own plan (`DpSteering.ReasonOf`): `LoadFromGrid` (held while the EV runs from the grid),
`AbsoluteMinimum` / `PreferredMinimum` (without the rest of this charge or hold the battery would go under that
minimum before it is filled again), `CheaperThanLater` (a charge cheaper than the grid it replaces later),
`SavedForLater` (held for a dearer time), `FeedInFirst` (feedin_priority: PV surplus fed in instead of stored, the
battery still covers the house).
The greedy simulation keeps running for everything else (EV and warm-water planning, the other sensors).
`sensor.pv_control_info_predicted_soc` (and the day's SoC extremes, the midnight snapshot) shows the plan that steers —
the DP's while it does, the quarters after its plan from the simulation; `sensor.pv_control_dp_shadow_predicted_soc`
always the DP.
Both plans run with the battery's conversion losses (`InverterEfficiency` per direction: a charge stores × 0.95, a
discharge draws ÷ 0.95): the greedy simulation's flows, its look-ahead and its charge sizing, and the DP — where a grid
charge only pays if the later price beats the round trip, at a fixed price never beyond the minimums.
The DP plans normal, feedin_priority, grid_only and grid charges (in a quarter with any PV it only holds the battery with grid_only
where the house's deficit under PV would take at least 1 % SoC in the quarter — otherwise feedin_priority; the running quarter
is judged whole, not its rest; in the current quarter the
running mode stays while switching is worth under 1 ct — also in a new quarter's first cycle, until the DP has planned it (normal, feedin_priority, grid_only only; a change at a quarter boundary can come 15–30 s late); a charge the plan has later in the current price block, within 4 h,
starts or keeps running now): while it steers there is no grid charge at a negative import
price, no feed-in before a negative export price, no opportunistic discharge. The battery top-up is a goal of the DP: missing its target at the deadline costs like the hard floor (practically a rule), on a target capped at what charging in every quarter at or under the price limit could reach (reason `TopUp`). No kWh is charged above the limit for it; to get there the DP may hold the battery in a quarter slightly above the limit when that is cheaper than letting it run down and recharging under the limit (the round trip's loss).

YAML (`DpShadow:`): `Enabled`, `IntervalMinutes`, `BandPenaltyPerPctQuarter` (€ per % below the preferred minimum per
quarter in which the battery delivers — not while it is held or charged; 0.0005 ≈ 1.7 ct per kWh of reserve and hour — the reserve bridges an expensive time to a clearly cheaper
charge, not to save fractions of a cent), `ChargeStartEur` (€ per grid charge started, 0.01: one long charge — bulk where it needs it — instead of a charge plus top-ups a fraction of a cent dearer, and no charge that saves less; 0 = off), `DeviationEurPerKwh` (€ per kWh the battery doesn't deliver — a hold, also a grid charge's hold of the house — or doesn't store — feed-in first — against normal, 0.01: a hold or feed-in first only where it saves at least 1 ct/kWh; what a charge stores is free of it; 0 = off), `DBLocation`. Both planners plan with the house load forecast
raised by the 80th percentile of the night forecast's error over the scored nights of `sensor.pv_control_load_forecast`
(0–30 %; YAML `LoadMarginPct` until 7 nights are scored) — a reserve for a load above the forecast. Ties in the DP (within 0.01 ct) go to VPP before bulk; every
contiguous charge block runs on one path (bulk only where VPP falls short of its planned charge in the price slot by more than 5 %
SoC; a running charge keeps its path).

## Build, test, run

A NetDaemon app plugin (`src/AppPlugin.props`), loaded by the host from `apps/plugins/PVControl/`. Built, published and
deployed with the others ([root README](../../README.md#build--deploy)); its Home Assistant automations, script and package
are in [`HA/`](HA) (`python deploy/deploy.py ha`). Design and the reasons behind it: [`ARCHITECTURE.md`](ARCHITECTURE.md).

Reads the DataLogger's DB (`../DataLogger/energy_history.db` from its plugin folder: the `hourly` table for the load
forecast, `maxquarterimport` for the month peak) — the DataLogger plugin must run too.

## Tests

`tests/PVControl.Tests` (xUnit, no HA needed); it also references DataLogger, whose DB it reads:

```bash
dotnet test tests/PVControl.Tests
```

| Test class | What it covers |
|---|---|
| `PredictionContainerTests` | 192-slot 15-min window validation (`DataOK`) |
| `MidnightRolloverTests` | The load prediction's day rollover after midnight, the PV forecast's window cut, its hour repeated in October |
| `SimulatorTests` | End-to-end `EnergySimulator.Simulate()` with injectable `SimulationInput` |
| `FindWindowConditionTests` | Simulation conditions behind the load scheduling rules (PV surplus, overnight minimum, new/cheap grid, grid charge sized into the cheap band) |
| `CheapWindowShorterThanSessionTests` | PriorityPlus with a cheap window shorter than the session (live 2026-10-25): charges the window, longest passing end, min window, follow-up |
| `SessionPlannerTests` | PriorityPlus price scan: cheapest vs earliest start, minimum saving, sticky plan, ready-by deadline (same choice rules over the price limit), follow-up sessions, net grid cost |
| `LoadSchedulingDecisionTests` | Priority/PriorityPlus live SoC gate with restart hysteresis; the battery held for a grid session only while the load draws |
| `ReplanPolicyTests` | When a load's schedule search runs again, house-load deviation trigger, min-off latch (a moved session keeps its energy and supply), settings other than the last plan's |
| `LevelEnergyLearnerTests` | Learning energy per level and charge power |
| `BatteryDpPlannerTests`, `DpShadowTests` | DP shadow: never dearer than the greedy plan under the one cost model, tonight's two lows in one charge, no charge at the horizon's end (refill price), the horizon ends at least at the preferred minimum, hard floor, enforced floor, flows add up, the greedy plan's cost equals the simulation's own, run time; charge blocks, the comparison, one log row per quarter, the predicted SoC in the greedy sensor's format |
| `PreferredMinimumTests` | The preferred minimum: the night charge lifts the morning low to it in the cheap hours; the live 2026-10-30 day (all prices above the limit) charges at midday to keep the evening at it; a late dip with only peak quarters before it isn't bought there; below it but above the hard floor nothing is bought at the peak; the hard floor is held (and released only 2 % above it); flat prices keep it; enforced it is the hard floor; planned loads keep it overnight |
| `MorningTopUpTests` | Grid charge on a real night (prices, load forecast): night charge with forecast margin, no top-up at peak price before PV (grid_only holds the floor) |
| `FoggyDayTopUpTests` | Grid charge before a foggy day: the trough is searched up to the PV peak after the critical point, not a small bump before it |
| `TankModelTests` | Warm-water tank model fit on 10 days of real history, history helpers; the heating rate per degree (slow top learned, start-ups and a sensor step after the run left out, a defrost pause inside the run, above the data the top band's rate) |
| `WarmWaterPlannerTests` | Warm-water plan: heat late vs preheat in cheap slots, max temperature, run in progress, slow top degrees (longer, dearer run), heating prices from the house simulation, outside-temperature efficiency |
| `WarmWaterControlTests` | Starting, never stopping mid-run, raising the setpoint, a start by hand given time, off-time and minimum run of the one-time heating, boost lifecycle, comfort windows |
| `NetEnergyPredictionTests` | PV running-average correction: near-term ramp |
| `PricePublicationTrackerTests` | When tomorrow's prices first appear (once per day, not after a restart) |
| `PriceListTests` | Hourly/quarter-hourly price normalization, list comparison (a replan only on a real price change), hourly billing averages, estimates for unpublished hours with risk premium (a published cheap slot vs a slightly cheaper estimated one) |
| `DailyTargetChargeTests` | Battery top-up in the greedy simulation: the target by the deadline, only what PV won't deliver, in the cheapest quarters under the limit; the deadline (ready-by after arming, else the next start of PV), the one-shot |
| `TopUpDpTests` | Battery top-up in the DP: the target in the cheap quarters, the limit hard, the target capped at what they deliver, an already met target changes nothing, the reason, the evaluation's shortfall |
| `NetworkPricePeriodTests` | Month/hour windows of network price overrides (SNAP, WiNAP) and their first/last year |
| `EnergyCostTests` | Gross import price composition (markup, network fee, tax; a fixed-price contract's energy price) |
| `PVControlExtensionsTests` | PVControl's helpers: prediction windows, quarter hours, daily running sums, running averages |
| `PvForecastTests` | PV forecast shadow: the learned correction (median, window, temperature, limits, backtest, snow cover on the logged days), GeoSphere's recorded responses (forecast, ensemble, station, INCA), the measured day from DataLogger's hours (reset hour, DST), the log, an evening snapshot and scoring with fake sources |
| `LoadModelTests`, `WeatherForecastTests` | Weather-aware load forecast: data cleaning, heat demand (energy signature, 48-h scaling, heating off / just switched on), base level, night scoring, model vs fallback on a temporary DB; parsing a real Pirate Weather forecast |
| `ChargeAbovePriceLimitTests` | Above the force-charge price limit a grid charge only protects the floor, never the forecast margin alone |
| `EvDirectFromGridTests` | PriorityPlus: battery if no grid is needed or it costs less, otherwise directly from the grid; a running session keeps its supply (battery held, or alongside a force_charge), round-trip loss in the cost |
| `NeedChargeHysteresisTests` | A running grid charge never stops where starting one would begin it (no force_charge/normal flip-flop); no grid charge right before a PV peak that fills the battery anyway |
| `InverterCommandTests` | Versioned inverter command: version only on change, the published command restored after a restart, battery power per mode, sync health |
| `ImportCapTests` | Import cap: counters in priority order with fallback, the running quarter, the month's peak, the guard (battery first, then extra loads, reaction time; pause and resume of a car replayed cycle by cycle), health |
| `ImportCapSimulationTests` | Import cap in the plan: grid charging yields to the load, NeedToCharge under the cap, PriorityPlus never over it, warm-water starts wait, DataLogger v8 |
| `UnavailableSensorTests` | An unavailable sensor is unknown, never a number: a load's level held 15 min, then unknown; today's PV energy keeps its last reading with its time; a power leaves its average with the window; the base load never negative |
| `HeldReadingTests` | Battery SoC held through sensor dropouts, stale after 2 min → normal mode (the import cap's and off-grid's pause still switches loads off; the tariff roll and the cost log run on) |
| `RunningSlotTests` | No jumps at quarter boundaries: the running slot counts only its rest, the PV energy counter made continuous |
| `DpDeviationTests`, `DpPruneEqualChargesTests` | A hold or feed-in first saves at least 1 ct per kWh it moves; charge targets the quarter's limit caps skipped — the same plan |
| `DpLoadPricerTests` | EV and warm water priced by the DP while it steers: tonight's 23:00 start beats 23:15 by its own energy, a battery load costs the DP's value (more per kWh the more it takes), a load from the grid holds the battery for the house too |
| `SettledHaContextTests` | After a start, an entity NetDaemon's cache holds older than HA is read from HA's newer state until the cache catches up; "unknown" from HA is no information; the configuration's entities read through it |
| `RestartStateTests` | After a restart the planners continue from the published state: a running bulk charge stays bulk; a user override or the bug-fix kick isn't taken |
| `CostMeterTests` | The cost meters' € totals: the first reading is the base, each increase at the price of its moment, a counter blip to 0 and back isn't booked, a daily reset is (`CounterReader`, one reading of look-ahead — also the cost tracker's import/export/battery counters); every consumer gets the house's source mix |
| `SourceSharesTests` | What a kWh costs by source (battery average cost, loads' cost totals), the cost log's booking (a row not stored is booked by the retry), the shared price lookup |
| `HealthTests` | Health sensor: debounce (single blip stays ok, clear after 1 min, escalation), the levels' rank (notice under degraded), checks (SoC, prices incl. the disabled primary source, tomorrow's prices, cycle failures, DataLogger, forecasts, warm water) |
