using System;
using System.Collections.Generic;
using System.Linq;
using static NetDeamon.apps.PVControl.PVControlCommon;

namespace NetDeamon.apps.PVControl.Predictions
{
  /// <summary>The live corrections of the PV and load forecasts (the simulation's input: PV − load per slot).</summary>
  public static class NetEnergyPrediction
  {
    /// <summary>Forecast energy of the last 15 min below which the near-term PV correction uses the absolute live average instead of the ratio live/forecast, Wh (backtest: ARCHITECTURE).</summary>
    public const double NearTermRatioMinWh = 150;

    /// <summary>
    /// Corrects the PV forecast with live data: today's remaining slots × the day ratio (actual /
    /// forecast PV so far, faded in over the first 6 solar slots), and the next 4 slots ramped from
    /// the live ratio (or the absolute live average at dawn) to that. Tomorrow is unchanged.
    /// </summary>
    /// <param name="raw">PV forecast by slot start, Wh.</param>
    /// <param name="shortAvgW">Live PV average of the last 15 min, W.</param>
    /// <param name="actualPVEnergyWh">PV energy today so far, Wh.</param>
    /// <param name="now">Current time; the correction starts with the running slot.</param>
    /// <param name="readAt">The time up to which <paramref name="actualPVEnergyWh"/> counts, when its counter is unavailable
    /// (<see cref="CounterInterpolator.Today"/>): the day ratio compares it with the forecast until then; null = now.</param>
    /// <param name="nearTerm">False: the day ratio only, without the next 4 slots from the live average — a short cloud
    /// doesn't count (Optimal's check of a running session: the battery bridges it, the user 2026-12-19).</param>
    /// <returns>A corrected copy, Wh.</returns>
    public static Dictionary<DateTime, int> WithRunningAvgCorrection(
      Dictionary<DateTime, int> raw, int shortAvgW, int actualPVEnergyWh, DateTime now, bool nearTerm = true, DateTime? readAt = null)
    {
      DateTime until = readAt ?? now;
      var result     = new Dictionary<DateTime, int>(raw);
      var today      = now.Date;
      var endOfToday = today.AddDays(1);
      // The simulation starts with the running quarter (EnergySimulator, FloorToQuarterHour
      // floors) — from that slot on everything is "ahead", also when now is already into it.
      // Before, the running slot got the raw forecast and the live average went to the slot after.
      var start      = now.FloorToQuarterHour();

      // Forecast from midnight to now — same window as the actual energy, the running slot pro
      // rata. Counting it in full as soon as it began (actual ≈ 0 for it yet) dropped the ratio at
      // every quarter boundary: 2026-10-22 14:15:15 0.90 → 0.85, −163 Wh PV in the simulation
      // (part of the jump that restarted a stopped grid charge, see SimulationInput.SlotFraction).
      int forecastSumWh = (int)raw
        .Where(kvp => kvp.Key >= today && kvp.Key < until)
        .Sum(kvp => kvp.Value * TimeRange.SlotFraction(kvp.Key, today, until));

      // Compute raw day-scale ratio; skip before meaningful generation has been forecast
      double ratio = 1.0;
      if (forecastSumWh >= 50)
        ratio = Math.Clamp((double)actualPVEnergyWh / forecastSumWh, 0.0, 2.0);

      // Confidence: count how many slots before now had meaningful forecast (>= 100 Wh = ~400 W).
      // (A just-started slot counts — confidence is full after ~1.5 h of sun, so that's irrelevant.)
      // 100 Wh/slot filters out the low-irradiance dawn/dusk fringe where the ratio is unreliable.
      // Self-seasonal: threshold is met earlier in summer, later in winter/spring.
      // Full confidence is reached after 6 such slots (≈ 1.5 h of meaningful solar activity).
      int solarSlotCount = raw.Count(kvp => kvp.Key >= today && kvp.Key < until && kvp.Value >= 100);
      double confidence  = Math.Clamp(solarSlotCount / 6.0, 0.0, 1.0);

      // Blend: near sunrise use raw forecast (ratio→1.0); full correction only after 6 solar slots.
      // Skip blend arithmetic when confidence is already 1.0 to avoid floating-point truncation drift.
      double effectiveRatio = confidence >= 1.0 ? ratio : 1.0 + (ratio - 1.0) * confidence;

      // Apply effective day-scale to all remaining today slots
      foreach (var key in result.Keys.OrderBy(k => k).ToList())
      {
        if (key < start) continue;
        if (key >= endOfToday) break;
        result[key] = (int)(result[key] * effectiveRatio);
      }
      if (!nearTerm) return result;

      // Near term (the first 4 slots, ramping to the day-scaled values): the live 15-min average
      // as a ratio to what the forecast expected in those same 15 min, applied to each slot's
      // forecast — the forecast keeps its slope. Ramping to the absolute live power instead lags
      // the steep October mornings/evenings (from full PV to 0 in ~2 h): over 10 days
      // (2026-10-12…22, minute by minute) the ratio halved the evening error of the next hour's
      // PV (154 → 77 Wh) and cut it overall by 15 % (198 → 168 Wh). Under NearTermRatioMinWh of
      // forecast in the window (dawn) the ratio is noise — then the absolute average as before.
      double windowForecastWh = raw
        .Where(kvp => kvp.Key < now && kvp.Key.AddMinutes(15) > now.AddMinutes(-15))
        .Sum(kvp => kvp.Value * TimeRange.SlotFraction(kvp.Key, now - TimeRange.Slot, now));
      double shortWh = Energy.Wh(shortAvgW, TimeRange.Slot); // the 15-min average = energy of the last 15 min
      bool useRatio = shortAvgW >= 0 && windowForecastWh >= NearTermRatioMinWh;
      double shortRatio = useRatio ? Math.Clamp(shortWh / windowForecastWh, 0.0, 3.0) : 0;

      // Absolute fallback: skip slots the forecast says have zero PV potential at all (e.g. after
      // sunset) — the live running average lingering above zero there (sensor noise, residual
      // self-consumption reporting, slow decay) is not real PV and must never be blended in;
      // doing so fabricates a false "net PV" slot that corrupts FirstRelevantPVEnergyToday/
      // Tomorrow (and CurrentPVPeriod) for everything downstream that relies on them. A skipped
      // slot still counts toward the 4 — it's already correct, there's nothing to ramp. (The ratio
      // keeps a zero forecast at zero by itself.)
      int shortAvgPerSlot = Energy.SlotWh(shortAvgW);
      int slotsToCorrect  = 4;
      int remaining       = slotsToCorrect;
      foreach (var key in result.Keys.OrderBy(k => k).ToList())
      {
        if (remaining <= 0) break;
        if (key < start) continue;
        int scaled = result[key];
        if (useRatio)
          result[key] = (int)(raw[key] * (effectiveRatio + (shortRatio - effectiveRatio) * remaining / slotsToCorrect));
        else if (scaled > 0)
          result[key] = scaled + (shortAvgPerSlot - scaled) * remaining / slotsToCorrect;
        remaining--;
      }

      return result;
    }

    /// <summary>
    /// The PV forecast a running load session is judged on: per quarter the higher of the full correction and the day
    /// ratio alone (<see cref="WithRunningAvgCorrection(Dictionary{DateTime, int}, int, int, DateTime, bool, DateTime?)"/>) — a cloud
    /// doesn't count (the battery bridges it, the user 2026-12-19), sun above the forecast does: running is never judged
    /// stricter than a start (a constructed sunny spell at 1.5× the forecast: the calm forecast alone ended a session up to
    /// 1¾ h earlier than a start would plan it; OptimalCloudTests).
    /// </summary>
    /// <param name="raw">PV forecast by slot start, Wh.</param>
    /// <param name="shortAvgW">Live PV average of the last 15 min, W.</param>
    /// <param name="actualPVEnergyWh">PV energy today so far, Wh.</param>
    /// <param name="now">Current time.</param>
    /// <param name="readAt">The time up to which that energy counts; null = now.</param>
    /// <returns>A corrected copy, Wh.</returns>
    public static Dictionary<DateTime, int> ForARunningSession(Dictionary<DateTime, int> raw, int shortAvgW, int actualPVEnergyWh, DateTime now,
      DateTime? readAt = null)
    {
      var full = WithRunningAvgCorrection(raw, shortAvgW, actualPVEnergyWh, now, readAt: readAt);
      var calm = WithRunningAvgCorrection(raw, shortAvgW, actualPVEnergyWh, now, nearTerm: false, readAt: readAt);
      return full.ToDictionary(kv => kv.Key, kv => Math.Max(kv.Value, calm[kv.Key]));
    }

    /// <summary>
    /// Corrects the load forecast with live data: the next slots ramped from the live average to the forecast (no day scale).
    /// </summary>
    /// <param name="raw">Load forecast by slot start, Wh.</param>
    /// <param name="avgW">Live house load average, W.</param>
    /// <param name="now">Current time; the correction starts with the running slot.</param>
    /// <param name="slotsToCorrect">Slots of the ramp.</param>
    /// <returns>A corrected copy, Wh.</returns>
    public static Dictionary<DateTime, int> WithRunningAvgCorrection(
      Dictionary<DateTime, int> raw, int avgW, DateTime now, int slotsToCorrect = 4)
    {
      var result      = new Dictionary<DateTime, int>(raw);
      int avgPerSlot  = Energy.SlotWh(avgW);
      int remaining   = slotsToCorrect;
      var start       = now.FloorToQuarterHour(); // same first slot as the PV overload
      foreach (var key in result.Keys.OrderBy(k => k).ToList())
      {
        if (remaining <= 0) break;
        if (key < start) continue;
        int predicted = result[key];
        result[key] = predicted + (avgPerSlot - predicted) * remaining / slotsToCorrect;
        remaining--;
      }
      return result;
    }
  }
}
