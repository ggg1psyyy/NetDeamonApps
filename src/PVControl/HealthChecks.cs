using System;
using System.Collections.Generic;
using System.Linq;

namespace NetDeamon.apps.PVControl;

/// <summary>The checks behind sensor.pv_control_health, from values PVControl reads each cycle; <see cref="HealthMonitor"/> debounces them.</summary>
public static class HealthChecks
{
  /// <summary>How long missing inverter data is degraded before it's an error.</summary>
  public static readonly TimeSpan InverterDataErrorAfter = TimeSpan.FromMinutes(2);

  /// <summary>Tomorrow's prices are expected by then (EPEX day-ahead results ~13:00, in HA ~14:00).</summary>
  public static readonly TimeSpan TomorrowPricesBy = TimeSpan.FromHours(16);

  /// <summary>Battery SoC: held through a dropout = degraded; unavailable longer than the hold = error.</summary>
  /// <param name="readingNow">The sensor has a value now.</param>
  /// <param name="unavailable">No reading for longer than the hold (<see cref="BatteryState.IsSoCUnavailable"/>).</param>
  /// <param name="lastGood">Time of the last good reading.</param>
  /// <returns>The issues.</returns>
  public static IEnumerable<HealthIssue> BatterySoC(bool readingNow, bool unavailable, DateTime? lastGood)
  {
    if (unavailable)
      yield return new HealthIssue("soc", HealthLevel.error,
        $"Battery SoC unavailable since {lastGood?.ToString("HH:mm:ss") ?? "start"} → inverter in normal mode");
    else if (!readingNow)
      yield return new HealthIssue("soc", HealthLevel.degraded, $"Battery SoC unknown, using last value from {lastGood:HH:mm:ss}");
  }

  /// <summary>Inverter sensors (run mode, battery/grid/PV power, house load) unknown or unavailable; error after <see cref="InverterDataErrorAfter"/>.</summary>
  /// <param name="unavailableEntities">Entity ids without a value.</param>
  /// <returns>The issues.</returns>
  public static IEnumerable<HealthIssue> InverterData(IReadOnlyCollection<string> unavailableEntities)
  {
    if (unavailableEntities.Count > 0)
      yield return new HealthIssue("inverter_data", HealthLevel.degraded,
        $"Inverter data unavailable: {string.Join(", ", unavailableEntities)}", InverterDataErrorAfter);
  }

  /// <summary>Import prices: none for now = error (the mode falls back to normal); only held ones (every source without
  /// data, <see cref="PriceList.MergeHeld"/>) or tomorrow missing after <see cref="TomorrowPricesBy"/> = degraded; a source without data
  /// while another has some = notice.</summary>
  /// <param name="now">Current time.</param>
  /// <param name="withoutData">Configured price entities without any data.</param>
  /// <param name="used">The one in use (data reaching furthest); null if none has data.</param>
  /// <param name="pricesEnd">End of the last price slot in use (fresh or held).</param>
  /// <returns>The issues.</returns>
  public static IEnumerable<HealthIssue> ImportPrices(DateTime now, IReadOnlyList<string> withoutData, string? used, DateTime? pricesEnd)
  {
    if (pricesEnd is not { } end || end <= now)
    {
      yield return new HealthIssue("prices", HealthLevel.error, "No import price for now (mode normal)");
      yield break;
    }
    if (used is null)
    {
      yield return new HealthIssue("prices", HealthLevel.degraded, $"No price source has data; using the last known prices (until {end:dd.MM. HH:mm}, estimated after)");
      yield break;
    }
    // All sources are equal (the furthest wins), so which one is used isn't an issue — one
    // without any data is (failed integration, disabled entry), there's one fallback less.
    if (withoutData.Count > 0)
      yield return new HealthIssue("price_source", HealthLevel.notice, $"Price source {string.Join(", ", withoutData)} has no data, using {used}");
    if (now.TimeOfDay >= TomorrowPricesBy && end < now.Date.AddDays(2))
      yield return new HealthIssue("prices_tomorrow", HealthLevel.degraded, $"Tomorrow's prices not published yet (prices until {end:dd.MM. HH:mm})");
  }

  /// <summary>Load and PV forecasts: invalid = error; a PV source unavailable = degraded.</summary>
  /// <param name="loadOk">Load prediction valid.</param>
  /// <param name="pvOk">PV forecast valid.</param>
  /// <param name="unavailableSources">Configured PV forecast entities without a value.</param>
  /// <returns>The issues.</returns>
  public static IEnumerable<HealthIssue> Forecasts(bool loadOk, bool pvOk, IReadOnlyCollection<string> unavailableSources)
  {
    if (!loadOk)
      yield return new HealthIssue("load_prediction", HealthLevel.error, "Load prediction invalid (energy history DB)");
    if (!pvOk)
      yield return new HealthIssue("pv_forecast", HealthLevel.error, "PV forecast invalid");
    else if (unavailableSources.Count > 0)
      yield return new HealthIssue("pv_forecast_source", HealthLevel.degraded, $"PV forecast source unavailable: {string.Join(", ", unavailableSources)}");
  }

  /// <summary>The PV forecast's steering (<see cref="PvForecast.PvForecastMode.Steer"/>): notice while another source than
  /// the first steers, degraded when none can (the raw Open-Meteo forecast then); nothing before the shadow's first run.</summary>
  /// <param name="steer">Steer mode.</param>
  /// <param name="ran">The shadow finished a run.</param>
  /// <param name="steering">The steering forecast; null: none.</param>
  public static IEnumerable<HealthIssue> PvSteering(bool steer, bool ran, PvForecast.SteeringForecast? steering)
  {
    if (!steer || !ran) yield break;
    if (steering is null)
      yield return new HealthIssue("pv_forecast_steering", HealthLevel.degraded, "PV forecast: no source can steer, raw Open-Meteo used");
    else if (steering.Fallback)
      yield return new HealthIssue("pv_forecast_steering", HealthLevel.notice, $"PV forecast steered by {steering.Source} — {steering.Reason}");
  }

  /// <summary>The inverter off-grid (<see cref="OffGrid.OffGridTracker"/>): degraded while it lasts (the monitor's 30-s
  /// debounce skips a dip like 2026-11-23's 8 s), with the loads' pause when it applies.</summary>
  /// <param name="offGridSince">Start of the off-grid phase; null: on-grid.</param>
  /// <param name="pause">The loads' pause reason; null: not paused.</param>
  public static IEnumerable<HealthIssue> OffGrid(DateTime? offGridSince, string? pause)
  {
    if (offGridSince is { } since)
      yield return new HealthIssue("off_grid", HealthLevel.degraded,
        $"Inverter off-grid since {since:HH:mm} — the house runs from the battery" + (pause is null ? "" : "; EV and planned warm water paused"));
    else if (pause is not null)
      yield return new HealthIssue("off_grid", HealthLevel.degraded, $"Back on-grid; EV and planned warm water stay paused until it is stable ({pause})");
  }

  /// <summary>Failed 15-s cycles in a row: one = degraded, three or more = error.</summary>
  /// <param name="consecutiveFailures">Failures in a row.</param>
  /// <param name="lastError">Message of the last failure.</param>
  /// <returns>The issues.</returns>
  public static IEnumerable<HealthIssue> Cycle(int consecutiveFailures, string? lastError)
  {
    if (consecutiveFailures > 0)
      yield return new HealthIssue("cycle", consecutiveFailures >= 3 ? HealthLevel.error : HealthLevel.degraded,
        $"{consecutiveFailures} cycle(s) failed: {lastError}");
  }

  /// <summary>How long the inverter may differ from the command before it counts (applying takes a few seconds).</summary>
  public static readonly TimeSpan InverterOutOfSyncAfter = TimeSpan.FromMinutes(2);

  /// <summary>Inverter command applied by HA: out of sync longer than <see cref="InverterOutOfSyncAfter"/> = degraded, the reconciler gave up = error.</summary>
  /// <param name="configured">A sync feedback entity is configured.</param>
  /// <param name="outOfSyncSince">Since when HA reports out of sync; null = in sync (or unknown).</param>
  /// <param name="blocked">The reconciler stopped retrying.</param>
  /// <param name="now">Current time.</param>
  /// <returns>The issues.</returns>
  public static IEnumerable<HealthIssue> InverterSync(bool configured, DateTime? outOfSyncSince, bool blocked, DateTime now)
  {
    if (!configured) yield break;
    if (blocked)
      yield return new HealthIssue("inverter_sync", HealthLevel.error, "Inverter doesn't follow the command — HA reconciler stopped retrying");
    else if (outOfSyncSince is { } since && now - since >= InverterOutOfSyncAfter)
      yield return new HealthIssue("inverter_sync", HealthLevel.degraded, $"Inverter not in the commanded mode since {since:HH:mm}");
  }

  /// <summary>How long a quarter over the import cap stays reported.</summary>
  public static readonly TimeSpan OverCapReportedFor = TimeSpan.FromHours(1);

  /// <summary>Import cap: no import counter configured or working = error (the guard is blind), only a fallback counter = notice, a recent quarter over the warning line = degraded.</summary>
  /// <param name="capW">The cap, W; 0 = off (no issues).</param>
  /// <param name="warnW">The warning line, W (above the cap: the cap is the guard's aim).</param>
  /// <param name="activeSource">Index of the counter in use; -1 = none works.</param>
  /// <param name="sources">Counter entity ids in priority order.</param>
  /// <param name="lastOverCap">Last finished quarter over the warning line; null = none.</param>
  /// <param name="now">Current time.</param>
  /// <returns>The issues.</returns>
  public static IEnumerable<HealthIssue> ImportCap(int capW, int warnW, int activeSource, IReadOnlyList<string> sources, ImportCap.QuarterResult? lastOverCap, DateTime now)
  {
    if (capW <= 0) yield break;
    if (sources.Count == 0)
      yield return new HealthIssue("import_cap", HealthLevel.error, "Import cap configured without an import counter (TotalImportEnergyEntities) — it can't be kept");
    else if (activeSource < 0)
      yield return new HealthIssue("import_cap", HealthLevel.error, "No grid import counter works — import cap can't be kept");
    else if (activeSource > 0)
      yield return new HealthIssue("import_counter", HealthLevel.notice, $"Import counter {sources[0]} failed — using {sources[activeSource]}");
    if (lastOverCap is { } q && q.AvgKw * 1000 > warnW && now - q.Start < OverCapReportedFor + TimeSpan.FromMinutes(TimeRange.SlotMinutes))
      yield return new HealthIssue("import_over_cap", HealthLevel.degraded, $"Quarter {q.Start:HH:mm} imported {q.AvgKw:F2} kW, over {warnW / 1000.0:F1} kW (cap {capW / 1000.0:F1} kW)");
  }

  /// <summary>Warm-water control configured but the heat pump unavailable = degraded.</summary>
  /// <param name="configured">Warm-water control configured.</param>
  /// <param name="heatPumpAvailable">Heat pump entities available.</param>
  /// <returns>The issues.</returns>
  public static IEnumerable<HealthIssue> WarmWater(bool configured, bool heatPumpAvailable)
  {
    if (configured && !heatPumpAvailable)
      yield return new HealthIssue("warm_water", HealthLevel.degraded, "Heat pump entities unavailable — warm-water control paused");
  }

  /// <summary>Weather forecast for the load model: none yet or older than its maximum age = degraded.</summary>
  /// <param name="configured">Weather forecast configured.</param>
  /// <param name="lastUpdate">Last successful update; null = none.</param>
  /// <param name="now">Current time.</param>
  /// <param name="maxAge">Maximum age.</param>
  /// <returns>The issues.</returns>
  public static IEnumerable<HealthIssue> WeatherForecast(bool configured, DateTime? lastUpdate, DateTime now, TimeSpan maxAge)
  {
    if (!configured) yield break;
    if (lastUpdate is not { } t)
      yield return new HealthIssue("weather", HealthLevel.degraded, "No weather forecast yet");
    else if (now - t > maxAge)
      yield return new HealthIssue("weather", HealthLevel.degraded, $"Weather forecast from {t:dd.MM. HH:mm} is too old");
  }

  /// <summary>Weather load forecast in use (Mode: Model) but falling back to the average = degraded.</summary>
  /// <param name="inUse">Mode is Model.</param>
  /// <param name="source">Source of the current forecast.</param>
  /// <returns>The issues.</returns>
  public static IEnumerable<HealthIssue> LoadForecast(bool inUse, string? source)
  {
    if (inUse && source is not null && source != "model")
      yield return new HealthIssue("load_forecast", HealthLevel.degraded, $"Load forecast model not used: {source}");
  }

  /// <summary>DataLogger's last hourly row (stamped hh:59:59) older than 2 h = degraded.</summary>
  /// <param name="now">Current time.</param>
  /// <param name="lastHourlyRow">Timestamp of the last hourly row; null = DB not readable (also degraded).</param>
  /// <returns>The issues.</returns>
  public static IEnumerable<HealthIssue> DataLogger(DateTime now, DateTime? lastHourlyRow)
  {
    if (lastHourlyRow is not { } last)
      yield return new HealthIssue("datalogger", HealthLevel.degraded, "Energy history DB not readable");
    else if (now - last > TimeSpan.FromHours(2))
      yield return new HealthIssue("datalogger", HealthLevel.degraded, $"DataLogger: last hourly row {last:dd.MM. HH:mm}");
  }

  /// <summary>More than one live PVControl instance = error: an old one (not disposed after a reload) still handles
  /// commands with its stale state (live 2026-10-30, after Home Assistant's restart at 21:51 the evening before).</summary>
  /// <param name="liveInstances">PVControl instances created and not disposed.</param>
  /// <returns>The issues.</returns>
  public static IEnumerable<HealthIssue> Instances(int liveInstances)
  {
    if (liveInstances > 1)
      yield return new HealthIssue("instances", HealthLevel.error,
        $"{liveInstances} PVControl instances active — an old one still acts on commands; restart NetDaemon");
  }

  /// <summary>The DP plan selected but not steering (none yet, or older than DpSteering.MaxPlanAge): degraded — the
  /// greedy plan steers meanwhile.</summary>
  /// <param name="dpSelected">select.pv_control_planner = dp.</param>
  /// <param name="stale">It couldn't steer this cycle.</param>
  /// <returns>The issues.</returns>
  public static IEnumerable<HealthIssue> DpPlanner(bool dpSelected, bool stale)
  {
    if (dpSelected && stale)
      yield return new HealthIssue("dp_planner", HealthLevel.degraded, "DP plan stale or missing — the greedy plan steers");
  }
}

