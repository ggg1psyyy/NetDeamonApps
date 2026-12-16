using System;
using System.Collections.Generic;
using System.Linq;

namespace NetDeamon.apps.PVControl.PvForecast
{
  /// <summary>A scored day of one source: its day-ahead forecast (noted the evening before) and what PV delivered.</summary>
  /// <param name="Day">The day.</param>
  /// <param name="ForecastWh">The day-ahead forecast, Wh.</param>
  /// <param name="ActualWh">The measured PV, Wh.</param>
  /// <param name="TempDay">Measured temperature 09–14 h, °C; null if not logged.</param>
  /// <param name="IncaKwhM2">Measured global irradiance at the site (GeoSphere INCA), kWh/m²; null if not observed.</param>
  public sealed record ScoredDay(DateTime Day, double ForecastWh, double ActualWh, double? TempDay, double? IncaKwhM2 = null)
  {
    /// <summary>Actual ÷ forecast, at most <see cref="PvForecastCorrection.MaxRatio"/>.</summary>
    public double Ratio => Math.Min(PvForecastCorrection.MaxRatio, ActualWh / ForecastWh);

    /// <summary>PV yield per irradiance, kWh per kWh/m² (the panels' share of the light that reached the site); null on a
    /// day too dark to tell (<see cref="PvSnowCover.MinIncaKwhM2"/>) or without an observation.</summary>
    public double? YieldPerInca => IncaKwhM2 is { } i && i >= PvSnowCover.MinIncaKwhM2 ? ActualWh / 1000 / i : null;
  }

  /// <summary>
  /// Snow on the panels: the site got its light (the weather service measured it) but the panels didn't. Live 2026-11-26 …
  /// 12-10: 0.1–0.3 kWh a day at 0.5–2 kWh/m² and up to 7 h of sun, −4.6…+1 °C — 0.1–0.6 kWh per kWh/m² against 3.5–7
  /// on the clear days before and after. The forecasts were right; the 14-day correction learned the snow as a factor of
  /// 0.063 and then cut a normal day (2.25 kWh forecast) to 0.15 kWh. A snow day is no forecast error: it's left out of
  /// the correction, and while the last day that could tell was snow-covered, the forecast is scaled by that day's share.
  /// </summary>
  public static class PvSnowCover
  {
    /// <summary>Darker days can't tell snow from a dull sky (the yield is noise), kWh/m². The logged days down to 0.26
    /// still told clearly (7.0 and 7.2 kWh per kWh/m² against 1.0 under snow).</summary>
    public const double MinIncaKwhM2 = 0.2;
    /// <summary>A day under this share of the normal yield per irradiance is snow-covered.</summary>
    public const double SnowShare = 0.25;
    /// <summary>Days the normal yield per irradiance is taken from.</summary>
    public const int ReferenceDays = 60;
    /// <summary>Lit days the reference needs.</summary>
    public const int MinReferenceDays = 5;
    /// <summary>Percentile of the lit days' yield per irradiance that is "normal" — above the median, so a snow spell of
    /// a few weeks within <see cref="ReferenceDays"/> doesn't pull it down.</summary>
    public const double ReferencePercentile = 0.75;
    /// <summary>How far back the last day that could tell is looked for (dark days in between can't tell), days.</summary>
    public const int LookbackDays = 5;

    /// <summary>The normal yield per irradiance before a day; null with too few lit days.</summary>
    /// <param name="history">Scored days.</param>
    /// <param name="day">The day.</param>
    public static double? Reference(IEnumerable<ScoredDay> history, DateTime day)
    {
      var lit = history.Where(d => d.Day.Date < day.Date && d.Day.Date >= day.Date.AddDays(-ReferenceDays))
        .Select(d => d.YieldPerInca).OfType<double>().ToList();
      return lit.Count >= MinReferenceDays ? Mean.Percentile(lit, ReferencePercentile) : null;
    }

    /// <summary>Whether a scored day was snow-covered (its yield per irradiance under <see cref="SnowShare"/> of the reference).</summary>
    /// <param name="d">The day.</param>
    /// <param name="reference">The normal yield per irradiance; null = can't tell.</param>
    public static bool IsSnow(ScoredDay d, double? reference) =>
      reference is { } r && r > 0 && d.YieldPerInca is { } y && y < SnowShare * r;

    /// <summary>
    /// The share of the normal yield the panels give on a day: that of the last day before it that could tell (lit,
    /// within <see cref="LookbackDays"/>) if it was snow-covered, else 1.
    /// </summary>
    /// <param name="history">Scored days.</param>
    /// <param name="day">The day forecast.</param>
    public static double ShareFor(IReadOnlyList<ScoredDay> history, DateTime day)
    {
      var last = history.Where(d => d.Day.Date < day.Date && d.Day.Date >= day.Date.AddDays(-LookbackDays) && d.YieldPerInca is not null)
        .OrderByDescending(d => d.Day).FirstOrDefault();
      if (last is null || Reference(history, last.Day) is not { } r || !IsSnow(last, r)) return 1;
      return Math.Max(PvForecastCorrection.MinFactor, last.YieldPerInca!.Value / r);
    }
  }

  /// <summary>The correction of a source for a day.</summary>
  /// <param name="Factor">The forecast times this is the expected PV.</param>
  /// <param name="CautiousFactor">The forecast times this is the cautious PV (sources without a band).</param>
  /// <param name="ScoredDays">Days it learned from.</param>
  /// <param name="MedianRatio">Their median actual ÷ forecast.</param>
  /// <param name="TempAnomaly">How much warmer the day is forecast than the scored days, K; null without temperatures.</param>
  /// <param name="SnowShare">Share of the normal yield while the panels are snow-covered (<see cref="PvSnowCover.ShareFor"/>),
  /// already in the factors; 1 = no snow.</param>
  /// <param name="SnowDaysSkipped">Snow-covered days left out of the window.</param>
  public sealed record Correction(double Factor, double CautiousFactor, int ScoredDays, double MedianRatio, double? TempAnomaly,
    double SnowShare = 1, int SnowDaysSkipped = 0)
  {
    /// <summary>No correction (too few scored days).</summary>
    public static readonly Correction None = new(1, 1, 0, 1, null);
    /// <summary>Whether it learned from enough days.</summary>
    public bool Learned => ScoredDays > 0;
  }

  /// <summary>
  /// The learned correction of a PV forecast (model output statistics): the median of actual ÷ forecast over the last
  /// scored days, shifted by how much warmer the day is forecast than those days were. Backtest 2025-09…2026-11
  /// (Open-Meteo, day-ahead), winter: MAE 3.58 → 1.72 kWh/day with the median, 1.56 with the temperature; bias
  /// +3.5 → 0 kWh/day.
  /// </summary>
  public static class PvForecastCorrection
  {
    /// <summary>Ratios above this (a forecast of almost nothing) count as this.</summary>
    public const double MaxRatio = 2.0;
    /// <summary>Days with a smaller forecast tell nothing about the ratio (a dark winter day: noise).</summary>
    public const double MinForecastWh = 500;
    /// <summary>The factor stays within this.</summary>
    public const double MinFactor = 0.05, MaxFactor = 1.5;

    /// <summary>The correction for a day.</summary>
    /// <param name="history">Scored days of the source (any order; only those before <paramref name="day"/> count).</param>
    /// <param name="day">The day corrected.</param>
    /// <param name="tempForecast">The day's forecast temperature 09–14 h, °C; null: no temperature term.</param>
    /// <param name="config">Window, minimum, slope, percentile.</param>
    /// <returns>The correction; <see cref="Correction.None"/> with fewer than <see cref="PvForecastConfig.MinScoredDays"/> days.</returns>
    public static Correction For(IEnumerable<ScoredDay> history, DateTime day, double? tempForecast, PvForecastConfig config)
    {
      var all = history as IReadOnlyList<ScoredDay> ?? history.ToList();
      // Snow-covered days aren't forecast errors (PvSnowCover): left out; the window reaches further back instead.
      var candidates = all.Where(d => d.Day.Date < day.Date && d.ForecastWh >= MinForecastWh).OrderByDescending(d => d.Day).ToList();
      var snow = candidates.Where(d => PvSnowCover.IsSnow(d, PvSnowCover.Reference(all, d.Day))).Select(d => d.Day).ToHashSet();
      var days = candidates.Where(d => !snow.Contains(d.Day)).Take(Math.Max(1, config.WindowDays)).ToList();
      int skipped = candidates.TakeWhile(d => days.Count == 0 || d.Day >= days[^1].Day).Count(d => snow.Contains(d.Day));
      double snowShare = PvSnowCover.ShareFor(all, day);
      if (days.Count < Math.Max(1, config.MinScoredDays)) return Correction.None;
      var ratios = days.Select(d => d.Ratio).ToList();
      double median = Mean.Percentile(ratios, 0.5);
      double cautious = Mean.Percentile(ratios, config.CautiousPercentile);
      var temps = days.Select(d => d.TempDay).OfType<double>().ToList();
      double? anomaly = tempForecast is { } t && temps.Count >= Math.Max(1, config.MinScoredDays) ? t - temps.Average() : null;
      double shift = (anomaly ?? 0) * config.TemperatureSlopePerK;
      return new Correction(Clamp((median + shift) * snowShare), Clamp((cautious + shift) * snowShare), days.Count, median, anomaly, snowShare, skipped);
    }

    private static double Clamp(double factor) => Math.Clamp(factor, MinFactor, MaxFactor);

    /// <summary>
    /// The corrected forecast of each scored day with only what was known the evening before (its earlier days and
    /// its measured temperature for the forecast one) — the shadow's own backtest.
    /// </summary>
    /// <param name="history">Scored days.</param>
    /// <param name="config">Configuration.</param>
    /// <returns>Per day: forecast, corrected, actual, Wh.</returns>
    public static List<(DateTime Day, double Forecast, double Corrected, double Actual)> Backtest(IReadOnlyList<ScoredDay> history, PvForecastConfig config) =>
      history.OrderBy(d => d.Day)
        .Select(d => (d.Day, d.ForecastWh, d.ForecastWh * For(history, d.Day, d.TempDay, config).Factor, d.ActualWh))
        .ToList();
  }
}
