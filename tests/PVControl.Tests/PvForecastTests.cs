using System.Text.Json;
using NetDeamon.apps;
using NetDeamon.apps.PVControl;
using NetDeamon.apps.PVControl.LoadModel;
using NetDeamon.apps.PVControl.PvForecast;
using Xunit;

namespace NetDeamonApps.Tests;

/// <summary>
/// The PV forecast shadow: the learned correction, GeoSphere's responses (recorded 2026-11-10, the grid point
/// replaced), the measured day from DataLogger's hours, the log and a run with fake sources. The HTTP calls
/// themselves need the live data hub and aren't unit tested.
/// </summary>
public class PvForecastTests : TestBase
{
  static JsonElement Fixture(string name) =>
    JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Data", name))).RootElement;

  static readonly PvForecastConfig Config = new();

  static List<ScoredDay> Days(DateTime last, params double[] ratios) =>
    ratios.Select((r, i) => new ScoredDay(last.AddDays(-ratios.Length + 1 + i), 10000, 10000 * r, null)).ToList();

  // ── Correction ──────────────────────────────────────────────────────────────────────────

  // GeoSphere, 2026-11-11 … 12-15 as logged (day, day-ahead Wh, actual Wh, temp 09–14 h, INCA kWh/m²): snow on the panels
  // 11-26 … 12-10 (the site lit, the panels dark), normal again from 12-11.
  static readonly (string Day, double Forecast, double Actual, double? Temp, double? Inca)[] Live1215 =
  [
    ("2026-11-11", 5808, 6300, 7.4, 1.042),
    ("2026-11-12", 4836, 4700, 10.6, 0.888),
    ("2026-11-13", 7477, 5800, 5.7, 0.909),
    ("2026-11-14", 10307, 8800, 6.5, 2.388),
    ("2026-11-15", 8924, 7200, 3.8, 1.686),
    ("2026-11-16", 7189, 6200, 5.2, 1.182),
    ("2026-11-17", 3248, 4000, 9.4, 0.584),
    ("2026-11-18", 8868, 6900, 14.1, 1.91),
    ("2026-11-19", 4120, 2300, 8.3, 0.328),
    ("2026-11-20", 4836, 3800, 11.0, 0.853),
    ("2026-11-21", 8153, 6800, 7.6, 1.448),
    ("2026-11-22", 6160, 6400, 3.4, 1.083),
    ("2026-11-23", 8353, 6100, 3.5, 1.416),
    ("2026-11-24", 8680, 7500, 2.2, 2.132),
    ("2026-11-25", 6147, 5900, -0.2, 1.684),
    ("2026-11-26", 2151, 300, 0.4, 0.301),
    ("2026-11-27", 5588, 200, 1.3, 0.721),
    ("2026-11-28", 7831, 200, 1.7, 0.938),
    ("2026-11-29", 7583, 200, -0.1, 1.476),
    ("2026-11-30", 4483, 200, 0.0, 0.725),
    ("2026-12-01", 7938, 200, -1.1, 1.966),
    ("2026-12-02", 7682, 100, -4.1, 0.966),
    ("2026-12-03", 7492, 200, -4.6, 1.089),
    ("2026-12-04", 3138, 200, -1.5, 0.768),
    ("2026-12-05", 7427, 300, -1.1, 0.833),
    ("2026-12-06", 7209, 200, -2.7, 0.643),
    ("2026-12-07", 7085, 100, -3.0, 0.644),
    ("2026-12-08", 2980, 200, -1.4, 0.812),
    ("2026-12-09", 2856, 200, 2.1, 0.478),
    ("2026-12-10", 1201, 300, 5.0, 0.508),
    ("2026-12-11", 6005, 4600, 4.7, 0.87),
    ("2026-12-12", 5722, 4700, 3.8, 0.761),
    ("2026-12-13", 2087, 2700, 2.9, 0.456),
    ("2026-12-14", 1938, 1900, 5.5, 0.263),
    ("2026-12-15", 1955, 3300, 8.3, 0.547)
  ];

  static List<ScoredDay> LiveDays() =>
    Live1215.Select(r => new ScoredDay(DateTime.Parse(r.Day), r.Forecast, r.Actual, r.Temp, r.Inca)).ToList();

  [Fact]
  public void Snow_TheSnowSpellIsLeftOut_TheCorrectionIsNormalAgain_Dec16()
  {
    // Live 2026-12-16: the 14 days were almost all snow — factor 0.063, a 2.25-kWh forecast cut to 0.15 kWh (1.0 kWh by 11:20).
    var c = PvForecastCorrection.For(LiveDays(), new DateTime(2026, 12, 16), null, Config);
    Assert.InRange(c.Factor, 0.75, 0.9);   // 0.83 (no temperature term here): 2.25 kWh → 1.9
    Assert.Equal(1, c.SnowShare);
    Assert.True(c.SnowDaysSkipped >= 10, $"{c.SnowDaysSkipped}");
  }

  [Fact]
  public void Snow_WhileTheLastLitDayWasSnowCovered_TheForecastIsScaledDown()
  {
    var days = LiveDays();
    var c = PvForecastCorrection.For(days, new DateTime(2026, 12, 2), null, Config);   // 12-01: 7 h of sun, 0.2 kWh
    Assert.True(c.SnowShare < 0.1, $"{c.SnowShare}");
    Assert.True(7700 * c.Factor < 1000, $"{7700 * c.Factor:F0} Wh");                   // forecast 7.7 kWh, actual 0.1
    var d = days.Single(x => x.Day == new DateTime(2026, 12, 1));
    Assert.True(PvSnowCover.IsSnow(d, PvSnowCover.Reference(days, d.Day)));
    var thaw = days.Single(x => x.Day == new DateTime(2026, 12, 11));
    Assert.False(PvSnowCover.IsSnow(thaw, PvSnowCover.Reference(days, thaw.Day)));
    Assert.Equal(1, PvSnowCover.ShareFor(days, new DateTime(2026, 12, 12)));          // after the thaw: normal at once
  }

  [Fact]
  public void Snow_ADarkDayCantTell_NoObservationNoSnow()
  {
    var dark = new ScoredDay(new DateTime(2026, 12, 14), 1900, 300, 5.5, 0.15);       // 0.15 kWh/m²: too dark to tell
    Assert.Null(dark.YieldPerInca);
    Assert.False(PvSnowCover.IsSnow(dark, 5));
    Assert.Equal(1, PvSnowCover.ShareFor(Days(new DateTime(2026, 11, 9), 0.5, 0.5, 0.5), new DateTime(2026, 11, 10)));
  }


  [Fact]
  public void Correction_TheMedianOfTheLast14Days_Nov9()
  {
    // 2026-11-09: Open-Meteo 10.3 kWh the evening before; the 14 days before ran at a median of 0.68 → 7.0 kWh (actual 3.0).
    var history = Days(new DateTime(2026, 11, 8), 0.98, 0.9, 0.85, 0.7, 0.66, 0.92, 0.87, 0.47, 0.35, 0.49, 0.8, 0.53, 0.51, 0.36);
    var c = PvForecastCorrection.For(history, new DateTime(2026, 11, 9), null, Config);
    Assert.Equal(14, c.ScoredDays);
    Assert.Equal(0.68, c.Factor, 3);
    Assert.Equal(7.0, 10.3 * c.Factor, 1);
    Assert.True(c.CautiousFactor < c.Factor);
    Assert.Equal(Mean.Percentile(history.Select(d => d.Ratio), 0.25), c.CautiousFactor, 6);
  }

  [Fact]
  public void Correction_FewerThan7Days_None()
  {
    var c = PvForecastCorrection.For(Days(new DateTime(2026, 11, 8), 0.5, 0.5, 0.5, 0.5, 0.5, 0.5), new DateTime(2026, 11, 9), null, Config);
    Assert.Same(Correction.None, c);
    Assert.False(c.Learned);
  }

  [Fact]
  public void Correction_OnlyDaysBefore_OnlyTheWindow_NoDarkDays()
  {
    var history = Days(new DateTime(2026, 11, 8), Enumerable.Repeat(0.5, 14).ToArray()).ToList();
    history.AddRange(Days(new DateTime(2026, 10, 25), Enumerable.Repeat(1.0, 20).ToArray()));   // older than the window
    history.Add(new ScoredDay(new DateTime(2026, 11, 9), 10000, 1000, null));                      // the day itself: not known
    history.Add(new ScoredDay(new DateTime(2026, 11, 7), 400, 4000, null));                        // a forecast of almost nothing
    var c = PvForecastCorrection.For(history, new DateTime(2026, 11, 9), null, Config);
    Assert.Equal(0.5, c.Factor, 6);
  }

  [Fact]
  public void Correction_AColderDay_LessPv()
  {
    // A day forecast 4 K colder than the scored days were: 0.035 per K lower (inversion, fog).
    var history = Days(new DateTime(2026, 11, 8), Enumerable.Repeat(0.6, 14).ToArray())
      .Select(d => d with { TempDay = 8 }).ToList();
    var c = PvForecastCorrection.For(history, new DateTime(2026, 11, 9), 4, Config);
    Assert.Equal(-4, c.TempAnomaly!.Value, 6);
    Assert.Equal(0.6 - 4 * 0.035, c.Factor, 6);
    Assert.Equal(0.6, PvForecastCorrection.For(history, new DateTime(2026, 11, 9), null, Config).Factor, 6);
  }

  [Fact]
  public void Correction_StaysWithinItsLimits()
  {
    var high = PvForecastCorrection.For(Days(new DateTime(2026, 7, 8), Enumerable.Repeat(3.0, 14).ToArray()), new DateTime(2026, 7, 9), null, Config);
    Assert.Equal(PvForecastCorrection.MaxRatio, high.MedianRatio, 6);   // ratios capped at 2
    Assert.Equal(PvForecastCorrection.MaxFactor, high.Factor, 6);
    var snow = PvForecastCorrection.For(Days(new DateTime(2026, 1, 8), Enumerable.Repeat(0.0, 14).ToArray()), new DateTime(2026, 1, 9), null, Config);
    Assert.Equal(PvForecastCorrection.MinFactor, snow.Factor, 6);
  }

  [Fact]
  public void Backtest_EachDayOnlyWithItsPast()
  {
    var history = Days(new DateTime(2026, 11, 8), Enumerable.Repeat(0.5, 10).ToArray());
    var b = PvForecastCorrection.Backtest(history, Config);
    Assert.Equal(10, b.Count);
    Assert.Equal(b[0].Forecast, b[0].Corrected);        // the first 7 have too few days before them
    Assert.Equal(b[6].Forecast, b[6].Corrected);
    Assert.Equal(b[7].Forecast * 0.5, b[7].Corrected, 6);
  }

  // ── GeoSphere ───────────────────────────────────────────────────────────────────────────

  [Fact]
  public void GeoSphere_Forecast_WattsPerM2ToPvWh_LocalHourStart()
  {
    var nwp = GeoSphereSource.Hourly(Fixture("geosphere_nwp2_2026-11-10.json"), "ssrd", 4.9);
    // The first value is stamped 10:00 UTC: the hour 09–10 UTC = 10–11 local, 12.5 W/m² × 4.9.
    Assert.Equal(12.5 * 4.9, nwp[new DateTime(2026, 11, 10, 10, 0, 0)], 6);
    // 2026-11-11: 1462.4 Wh/m² over the day → 7.17 kWh PV (actual to compare on the evening of 11-11).
    Assert.Equal(1462.4 * 4.9, SourceForecast.DayTotal(nwp, new DateTime(2026, 11, 11))!.Value, 0);
    var ens = Fixture("geosphere_ens2_2026-11-10.json");
    Assert.Equal(797.6 * 4.9, SourceForecast.DayTotal(GeoSphereSource.Hourly(ens, "ssrd_p10", 4.9), new DateTime(2026, 11, 11))!.Value, 0);
    Assert.Equal(1836.2 * 4.9, SourceForecast.DayTotal(GeoSphereSource.Hourly(ens, "ssrd_p90", 4.9), new DateTime(2026, 11, 11))!.Value, 0);
    Assert.Empty(GeoSphereSource.Hourly(ens, "ssrd", 4.9));   // not in the ensemble's response
  }

  [Fact]
  public async Task GeoSphere_TheEnsembleDown_TheForecastWithoutItsBand()
  {
    // Live 2026-11-20 09:36–: the ensemble dataset answered 503 while the control run was served.
    var nwp = Fixture("geosphere_nwp2_2026-11-10.json");
    var ens = Fixture("geosphere_ens2_2026-11-10.json");
    var now = new DateTime(2026, 11, 10, 9, 0, 0);
    var (f, err) = await GeoSphereSource.FetchAsync(p => p.Contains("ensemble")
      ? throw new HttpRequestException("Response status code does not indicate success: 503 (Service Temporarily Unavailable).")
      : Task.FromResult(nwp), "48.2,16.37", 4.9, now);
    Assert.Contains("503", err);
    Assert.Null(f.LowWh);
    Assert.Equal(1462.4 * 4.9, SourceForecast.DayTotal(f.Wh, new DateTime(2026, 11, 11))!.Value, 0);
    var (both, none) = await GeoSphereSource.FetchAsync(p => Task.FromResult(p.Contains("ensemble") ? ens : nwp), "48.2,16.37", 4.9, now);
    Assert.Null(none);
    Assert.NotNull(both.LowWh);
    await Assert.ThrowsAsync<HttpRequestException>(() => GeoSphereSource.FetchAsync(
      _ => throw new HttpRequestException("503"), "48.2,16.37", 4.9, now));   // without the control run: no forecast
  }

  [Fact]
  public void GeoSphere_MeasuredDays_StationAndInca()
  {
    var (id, kwh, sun) = Assert.Single(GeoSphereSource.Stations(Fixture("geosphere_station23_2026-11-01_09.json")));
    Assert.Equal(23, id);
    Assert.Equal(8.7247, kwh!.Value, 3);   // the valley station, 2026-11-01…09
    Assert.Equal(13.242, sun!.Value, 2);
    Assert.Equal(9.467, GeoSphereSource.DaySum(Fixture("geosphere_inca2_2026-11-01_09.json"), "ssrd", 1.0)!.Value, 3);
  }

  [Fact]
  public void GeoSphere_InversionSignal_HillsMinusValley()
  {
    // 2026-11-07: the valley 0.6 h, the hills 4.2 h and 6.4 h.
    var v = new Dictionary<string, double> { ["station_23_sun_h"] = 0.6, ["station_3425_sun_h"] = 4.2, ["station_161_sun_h"] = 6.4 };
    Assert.Equal(4.7, GeoSphereSource.InversionSunGap(v, 23, [3425, 161])!.Value, 6);
    Assert.Null(GeoSphereSource.InversionSunGap(v, null, [3425]));
    Assert.Null(GeoSphereSource.InversionSunGap(v, 23, [99]));
  }

  [Fact]
  public void GeoSphere_DayAsUtcRange()
  {
    Assert.Equal(("2026-11-09T23:10", "2026-11-10T23:00"), GeoSphereSource.UtcRange(new DateTime(2026, 11, 10)));   // 00:10 … 24:00 local
    Assert.Equal(("2026-06-30T22:10", "2026-07-01T22:00"), GeoSphereSource.UtcRange(new DateTime(2026, 7, 1)));
  }

  [Fact]
  public void Sources_ByType()
  {
    Func<IReadOnlyDictionary<DateTime, int>> om = () => new Dictionary<DateTime, int>();
    Assert.IsType<OpenMeteoEntitiesSource>(PvForecastSources.Create(new PvForecastSourceConfig { Type = "OpenMeteoEntities" }, om, null));
    Assert.IsType<GeoSphereSource>(PvForecastSources.Create(new PvForecastSourceConfig { Type = "GeoSphere", Name = "GS" }, om, (48, 14)));
    Assert.Null(PvForecastSources.Create(new PvForecastSourceConfig { Type = "GeoSphere" }, om, null));   // no location
    Assert.Null(PvForecastSources.Create(new PvForecastSourceConfig { Type = "Solcast" }, om, null));
    Assert.Equal("GS", PvForecastSources.Create(new PvForecastSourceConfig { Type = "GeoSphere", Name = "GS" }, om, (48, 14))!.Name);
  }

  [Fact]
  public async Task OpenMeteoEntities_NothingButZeros_IsNoForecast()
  {
    // The prediction fills its two days with zeros, also when no entity has data (HA still starting).
    var day = new DateTime(2026, 12, 22);
    var slots = Enumerable.Range(0, 192).ToDictionary(i => day.AddMinutes(15 * i), _ => 0);
    var source = new OpenMeteoEntitiesSource("OM", () => slots);
    Assert.Null(await source.GetAsync(day.AddHours(9), CancellationToken.None));
    slots[day.AddHours(12)] = 40;   // a dark day still has some
    Assert.Equal(40, (await source.GetAsync(day.AddHours(9), CancellationToken.None))!.Wh[day.AddHours(12)]);
  }

  // ── The measured day ────────────────────────────────────────────────────────────────────

  static IEnumerable<PvHour> Hours(DateTime day, int count, Func<int, int?> pv, double temp = 5) =>
    Enumerable.Range(0, count).Select(h => new PvHour(day.AddHours(h), pv(h), temp + h % 3));

  [Fact]
  public void Actual_TheDaysHours_TheResetHourAs0()
  {
    var day = new DateTime(2025, 7, 10);
    // Older rows: the last hour held the counter's midnight reset (−21700 Wh).
    var a = PvActual.OfDay(Hours(day, 24, h => h == 23 ? -21700 : h is >= 6 and <= 18 ? 1000 : 0), day, TimeZoneInfo.Local)!.Value;
    Assert.Equal(13000, a.PvWh);
    Assert.Equal(Math.Round(Enumerable.Range(9, 6).Average(h => 5.0 + h % 3), 1), a.TempDay);
  }

  [Fact]
  public void Actual_AMissingHour_NotYet()
  {
    var day = new DateTime(2026, 11, 9);
    Assert.Null(PvActual.OfDay(Hours(day, 23, _ => 100), day, TimeZoneInfo.Local));
    Assert.Null(PvActual.OfDay(Hours(day, 24, h => h == 12 ? null : 100), day, TimeZoneInfo.Local));
  }

  [Fact]
  public void Actual_ADstDay_23HoursAreComplete()
  {
    var zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Vienna");
    var day = new DateTime(2026, 3, 29);   // 02:00 → 03:00
    var hours = Enumerable.Range(0, 24).Where(h => h != 2).Select(h => new PvHour(day.AddHours(h), 100, 5));
    Assert.Equal(2300, PvActual.OfDay(hours, day, zone)!.Value.PvWh);
  }

  [Fact]
  public void WeatherForecast_MeanTemperature_OnlyFullyCovered()
  {
    var day = new DateTime(2026, 11, 11);
    var hours = Enumerable.Range(0, 24).Select(h => new HourlyWeather(day.AddHours(h), h, null, null)).ToList();
    Assert.Equal(11.5, WeatherForecast.MeanTemperature(hours, day.AddHours(9), day.AddHours(15)));
    Assert.Null(WeatherForecast.MeanTemperature(hours.Take(12).ToList(), day.AddHours(9), day.AddHours(15)));
  }

  // ── Log and run ─────────────────────────────────────────────────────────────────────────

  static string TempDb() => Path.Combine(Path.GetTempPath(), $"pv_forecast_{Guid.NewGuid():N}.db");

  [Fact]
  public async Task Log_RoundTrip()
  {
    var path = TempDb();
    try
    {
      var log = new PvForecastLog(path);
      var day = new DateTime(2026, 11, 9);
      await log.NoteAsync(new DayAhead(day, "OpenMeteo", day.AddHours(-3), null, 10300, null, null, 4.5, new Dictionary<int, double> { [12] = 1650 }));
      Assert.True(await log.HasDayAheadAsync(day, "OpenMeteo"));
      Assert.False(await log.HasDayAheadAsync(day, "GeoSphere"));
      Assert.Equal([day], await log.UnscoredDaysAsync(day.AddDays(-5), day.AddDays(1)));
      Assert.Empty(await log.UnscoredDaysAsync(day.AddDays(-5), day));   // not ended
      await log.SetActualAsync(day, 3000, 6.2);
      Assert.Empty(await log.UnscoredDaysAsync(day.AddDays(-5), day.AddDays(1)));
      var s = Assert.Single(await log.ScoredAsync("OpenMeteo", day.AddDays(-5)));
      Assert.Equal((10300.0, 3000.0, 6.2), (s.ForecastWh, s.ActualWh, s.TempDay!.Value));
      Assert.Equal([day], await log.UnobservedDaysAsync(day.AddDays(-5), "inca_kwh_m2"));
      Assert.Null(Assert.Single(await log.ScoredAsync("OpenMeteo", day.AddDays(-5))).IncaKwhM2);   // not observed yet
      await log.SetObservationsAsync(day, new Dictionary<string, double> { ["inca_kwh_m2"] = 0.68, ["station_23_sun_h"] = 2.1 });
      Assert.Empty(await log.UnobservedDaysAsync(day.AddDays(-5), "inca_kwh_m2"));
      Assert.Equal(0.68, Assert.Single(await log.ScoredAsync("OpenMeteo", day.AddDays(-5))).IncaKwhM2);   // the snow check's irradiance
    }
    finally { File.Delete(path); }
  }

  sealed class FakeSource(string name, Func<DateTime, SourceForecast?> forecast) : IPvForecastSource, IPvObservationSource
  {
    public string Name => name;
    public int Observed;
    public Task<SourceForecast?> GetAsync(DateTime now, CancellationToken ct) => Task.FromResult(forecast(now));
    public Task<IReadOnlyDictionary<string, double>> ObserveDayAsync(DateTime day, CancellationToken ct)
    {
      Observed++;
      return Task.FromResult<IReadOnlyDictionary<string, double>>(new Dictionary<string, double> { ["inca_kwh_m2"] = 1.0 });
    }
  }

  static SourceForecast Flat(DateTime now, double whPerHour, double? low = null) =>
    new(now, "run", Enumerable.Range(0, 48).ToDictionary(h => now.Date.AddHours(h), h => h % 24 is >= 8 and < 16 ? whPerHour : 0.0),
      low is { } l ? Enumerable.Range(0, 48).ToDictionary(h => now.Date.AddHours(h), h => h % 24 is >= 8 and < 16 ? l : 0.0) : null);

  [Fact]
  public async Task Run_NotesTomorrowOnceInTheEvening_ScoresIt_Corrects()
  {
    var path = TempDb();
    try
    {
      var log = new PvForecastLog(path);
      var om = new FakeSource("OpenMeteo", now => Flat(now, 1000));
      var gs = new FakeSource("GeoSphere", now => Flat(now, 800, low: 400));
      var shadow = new PvForecastShadow(Config, [om, gs], log, _ => (4000, 5), _ => 5);
      var start = new DateTime(2026, 10, 20, 21, 5, 0);
      for (int d = 0; d < 10; d++)
      {
        await shadow.RunAsync(start.AddDays(d).AddHours(-3), CancellationToken.None);   // 18:05: no snapshot
        await shadow.RunAsync(start.AddDays(d), CancellationToken.None);                // 21:05: tomorrow noted
        await shadow.RunAsync(start.AddDays(d).AddMinutes(30), CancellationToken.None); // a second time: kept
      }
      var scored = await log.ScoredAsync("OpenMeteo", start.AddDays(-1));
      Assert.Equal(8, scored.Count);                      // 10-21…10-28: on 10-29 that day itself has not ended
      Assert.All(scored, s => Assert.Equal(8000, s.ForecastWh));
      var report = shadow.Last[0];
      Assert.Equal("OpenMeteo", report.Source);
      Assert.Equal(8.0, report.TomorrowRaw);
      Assert.Equal(4.0, report.TomorrowCorrected);        // learned 0.5 from 8 days
      Assert.Equal(4.0, shadow.Last[1].TomorrowCorrected); // GeoSphere 6.4 × 0.625
      Assert.Equal(2.0, shadow.Last[1].TomorrowCautious);  // its band's low end, corrected
      Assert.True(om.Observed > 0);
      Assert.NotNull(shadow.LastObservation);
      Assert.Equal(8, shadow.Recent.Count);
    }
    finally { File.Delete(path); }
  }

  // ── Steering (Mode: Steer) ──────────────────────────────────────────

  static readonly PvForecastConfig SteerConfig = new() { Mode = PvForecastMode.Steer };

  /// <summary>An hourly forecast from <paramref name="from"/> to the end of the day after: 1000 Wh 08–16 h.</summary>
  static SourceForecast Hourly(DateTime fetched, DateTime from, double wh = 1000, string run = "run") =>
    new(fetched, run, Enumerable.Range(0, (int)(from.Date.AddDays(2) - from).TotalHours)
      .Select(h => from.AddHours(h)).ToDictionary(t => t, t => t.Hour is >= 8 and < 16 ? wh : 0.0));

  static PvSteering.Candidate Cand(string name, SourceForecast? f, double? factor = 0.5) => new(name, f, _ => factor);

  [Fact]
  public void Steering_Merge_ANewRunKeepsTheHoursBefore_NewWins_YesterdayDropped()
  {
    var day = new DateTime(2026, 11, 18);
    var held = Hourly(day.AddDays(-1).AddHours(23), day.AddDays(-1).AddHours(20), 900, "18Z");
    var fresh = Hourly(day.AddHours(13), day.AddHours(13), 1000, "06Z");   // GeoSphere: a run starts at its time
    var m = PvSteering.Merge(held, fresh, day);
    Assert.Equal(900, m.Wh[day.AddHours(10)]);     // the morning from the older run
    Assert.Equal(1000, m.Wh[day.AddHours(14)]);    // the new run wins
    Assert.DoesNotContain(m.Wh.Keys, t => t < day);
    Assert.Equal("06Z", m.Run);
    Assert.Same(fresh, PvSteering.Merge(null, fresh, day));
  }

  [Fact]
  public void Steering_Quarters_HourlySplitEvenly_QuartersKept()
  {
    var t = new DateTime(2026, 11, 18, 10, 0, 0);
    var q = PvSteering.Quarters(new Dictionary<DateTime, double> { [t] = 1000, [t.AddHours(1)] = 400 });
    Assert.Equal(8, q.Count);
    Assert.Equal(250, q[t.AddMinutes(45)]);
    Assert.Equal(100, q[t.AddHours(1).AddMinutes(15)]);
    var quarters = PvSteering.Quarters(new Dictionary<DateTime, double> { [t] = 100, [t.AddMinutes(15)] = 200 });
    Assert.Equal((2, 100.0, 200.0), (quarters.Count, quarters[t], quarters[t.AddMinutes(15)]));
  }

  [Fact]
  public void Steering_TheFirstUsableSourceCorrected_FallbackWhenStale_BackWhenFresh()
  {
    var now = new DateTime(2026, 11, 20, 10, 0, 0);
    var gs = Hourly(now.AddHours(-1), now.Date);
    var om = Hourly(now, now.Date, 2000);
    var s = PvSteering.Build([Cand("GeoSphere", gs, 0.85), Cand("OpenMeteo", om, 0.66)], now, SteerConfig)!;
    Assert.Equal(("GeoSphere", false, (string?)null), (s.Source, s.Fallback, s.Reason));
    Assert.Equal(212, s.Wh[now.Date.AddDays(1).AddHours(9)]);   // 1000 / 4 × 0.85 = 212.5, to even
    Assert.Equal(192, s.Wh.Count(kv => kv.Key < now.Date.AddDays(2)));   // today 00:00 → the end of tomorrow, all steered

    var stale = PvSteering.Build([Cand("GeoSphere", gs with { FetchedAt = now.AddHours(-7) }), Cand("OpenMeteo", om, 0.66)], now, SteerConfig)!;
    Assert.Equal(("OpenMeteo", true), (stale.Source, stale.Fallback));
    Assert.Contains("GeoSphere: last fetch", stale.Reason);
    Assert.Equal(330, stale.Wh[now.Date.AddDays(1).AddHours(9)]);   // 2000 / 4 × 0.66 — corrected, never raw

    Assert.Equal("GeoSphere", PvSteering.Build([Cand("GeoSphere", gs with { FetchedAt = now }), Cand("OpenMeteo", om)], now, SteerConfig)!.Source);
  }

  [Fact]
  public void Steering_UnlearnedOrShort_TheNext_NoneUsable_Null()
  {
    var now = new DateTime(2026, 11, 20, 10, 0, 0);
    var om = Hourly(now, now.Date, 2000);
    var unlearned = PvSteering.Build([Cand("GeoSphere", Hourly(now, now.Date), null), Cand("OpenMeteo", om)], now, SteerConfig)!;
    Assert.Equal("OpenMeteo", unlearned.Source);
    Assert.Contains("no learned correction", unlearned.Reason);
    var shortRun = Hourly(now, now.Date) with { Wh = Hourly(now, now.Date).Wh.Where(kv => kv.Key < now.Date.AddDays(1).AddHours(12)).ToDictionary() };
    Assert.Contains("tomorrow not covered", PvSteering.Build([Cand("GeoSphere", shortRun), Cand("OpenMeteo", om)], now, SteerConfig)!.Reason);
    Assert.Null(PvSteering.Build([Cand("GeoSphere", null), Cand("OpenMeteo", om, null)], now, SteerConfig));
  }

  [Fact]
  public void Steering_ARunFromMidday_TheMorningFromTheNextSourceCorrected()
  {
    // After a restart GeoSphere's first run starts at its time: today's elapsed hours from the next source, corrected
    // (the day ratio divides today's PV by the forecast since midnight — a hole there would skew the rest of the day).
    var now = new DateTime(2026, 11, 20, 13, 30, 0);
    var gs = Hourly(now, now.Date.AddHours(13));
    var om = Hourly(now, now.Date, 2000);
    var s = PvSteering.Build([Cand("GeoSphere", gs, 0.85), Cand("OpenMeteo", om, 0.66)], now, SteerConfig)!;
    Assert.Equal("GeoSphere", s.Source);
    Assert.Equal(330, s.Wh[now.Date.AddHours(10)]);   // OpenMeteo × 0.66
    Assert.Equal(212, s.Wh[now.Date.AddHours(14)]);   // GeoSphere × 0.85
  }

  [Fact]
  public void Steering_EachDayItsOwnFactor_AlsoAfterMidnight()
  {
    var now = new DateTime(2026, 11, 21, 0, 2, 0);
    var gs = Hourly(now.AddHours(-1), now.Date);   // fetched before midnight, today and tomorrow covered
    var factors = new Dictionary<DateTime, double> { [now.Date] = 0.8, [now.Date.AddDays(1)] = 0.6 };
    var s = PvSteering.Build([new PvSteering.Candidate("GeoSphere", gs, d => factors.TryGetValue(d.Date, out var f) ? f : null)], now, SteerConfig)!;
    Assert.Equal(200, s.Wh[now.Date.AddHours(9)]);
    Assert.Equal(150, s.Wh[now.Date.AddDays(1).AddHours(9)]);
  }

  [Fact]
  public void Steering_DayKwh_TheSensorsState_WhatThePlannersUse()
  {
    var now = new DateTime(2026, 11, 20, 10, 0, 0);
    var s = PvSteering.Build([Cand("GeoSphere", null), Cand("OpenMeteo", Hourly(now, now.Date, 2000), 0.66)], now, SteerConfig)!;
    Assert.Equal(10.56, PvSteering.DayKwh(s, now.Date.AddDays(1)));   // 8 h × 2000 × 0.66, from the fallback
    Assert.Null(PvSteering.DayKwh(s, now.Date.AddDays(5)));
  }

  [Fact]
  public void Steering_BuiltBeforeMidnight_TheNextDaysWindowSteered()
  {
    // Built at 23:57, read by the cycle at 00:00 (the next run up to 5 min later): the new window — tomorrow and the
    // day after — is steered in every quarter the source covers, none falls back to raw.
    var now = new DateTime(2026, 11, 20, 23, 57, 0);
    var gs = new SourceForecast(now, "15Z", Enumerable.Range(0, 72).Select(h => now.Date.AddHours(h))
      .ToDictionary(t => t, t => t.Hour is >= 8 and < 16 ? 1000.0 : 0.0));
    var s = PvSteering.Build([Cand("GeoSphere", gs, 0.8)], now, SteerConfig)!;
    var next = now.Date.AddDays(1);
    var raw = Enumerable.Range(0, 192).ToDictionary(i => next.AddMinutes(15 * i), _ => 999);
    var o = NetDeamon.apps.PVControl.Predictions.SteeredPvPrediction.Overlay(raw, s.Wh);
    Assert.DoesNotContain(o.Values, v => v == 999);
    Assert.Equal(200, o[next.AddDays(1).AddHours(10)]);   // the day after: 1000 / 4 × 0.8
  }

  [Fact]
  public void SteeredPrediction_Overlay_TheRawWindowKept_SteeredQuartersReplaced()
  {
    var day = new DateTime(2026, 11, 20);
    var raw = Enumerable.Range(0, 192).ToDictionary(i => day.AddMinutes(15 * i), _ => 500);
    var steer = new Dictionary<DateTime, int> { [day.AddHours(10)] = 120, [day.AddDays(3)] = 999 };
    var o = NetDeamon.apps.PVControl.Predictions.SteeredPvPrediction.Overlay(raw, steer);
    Assert.Equal(192, o.Count);
    Assert.Equal((120, 500), (o[day.AddHours(10)], o[day.AddHours(11)]));
    Assert.Equal(raw, NetDeamon.apps.PVControl.Predictions.SteeredPvPrediction.Overlay(raw, null));
  }

  sealed class FixedPrediction(int wh) : NetDeamon.apps.PVControl.Predictions.Prediction
  {
    protected override Dictionary<DateTime, int> PopulateData(DateTime now) =>
      Enumerable.Range(0, 192).ToDictionary(i => now.Date.AddMinutes(15 * i), _ => wh);
  }

  [Fact]
  public void SteeredPrediction_TheRawOneKeepsTheRawValues()
  {
    // The shadow's Open-Meteo source reads the raw prediction: steered values there would be scored as Open-Meteo's.
    var raw = new FixedPrediction(500);
    var now = new DateTime(2026, 11, 20, 10, 0, 0);
    var steer = new SteeringForecast("GeoSphere", null, now, new Dictionary<DateTime, int> { [now] = 120 }, false, null);
    var steered = new NetDeamon.apps.PVControl.Predictions.SteeredPvPrediction(raw, () => steer);
    steered.UpdateData(now);
    Assert.True(steered.DataOK);
    Assert.Equal(120, steered.TodayAndTomorrow[now]);
    Assert.Equal(500, raw.TodayAndTomorrow[now]);
  }

  [Fact]
  public void Health_PvSteering_NoticeOnFallback_DegradedOnNone_NothingBeforeTheFirstRun()
  {
    var s = new SteeringForecast("OpenMeteo", null, DateTime.Now, new Dictionary<DateTime, int>(), true, "GeoSphere: last fetch 20.11 01:00");
    Assert.Empty(HealthChecks.PvSteering(true, false, null));
    Assert.Empty(HealthChecks.PvSteering(false, true, null));
    Assert.Equal(HealthLevel.degraded, Assert.Single(HealthChecks.PvSteering(true, true, null)).Level);
    var fallback = Assert.Single(HealthChecks.PvSteering(true, true, s));
    Assert.Equal(HealthLevel.notice, fallback.Level);
    Assert.Contains("GeoSphere: last fetch", fallback.Message);
    Assert.Empty(HealthChecks.PvSteering(true, true, s with { Fallback = false, Reason = null }));
  }

  [Fact]
  public async Task Run_Steer_TheFirstSourceSteersOnceLearned_ShadowNever()
  {
    foreach (var mode in new[] { PvForecastMode.Shadow, PvForecastMode.Steer })
    {
      var path = TempDb();
      try
      {
        var config = new PvForecastConfig { Mode = mode };
        var gs = new FakeSource("GeoSphere", now => Flat(now, 800));
        var om = new FakeSource("OpenMeteo", now => Flat(now, 1000));
        var shadow = new PvForecastShadow(config, [gs, om], new PvForecastLog(path), _ => (4000, 5), _ => 5);
        var start = new DateTime(2026, 10, 20, 21, 5, 0);
        await shadow.RunAsync(start, CancellationToken.None);
        Assert.Null(shadow.Steering);                     // nothing learned yet: no source can steer
        for (int d = 1; d < 10; d++) await shadow.RunAsync(start.AddDays(d), CancellationToken.None);
        if (mode == PvForecastMode.Shadow) { Assert.Null(shadow.Steering); continue; }
        var s = shadow.Steering!;
        Assert.Equal(("GeoSphere", false), (s.Source, s.Fallback));
        Assert.Equal(125, s.Wh[start.Date.AddDays(10).AddHours(10)]);   // 800 / 4 × 0.625 (learned: 4000 / 6400)
      }
      finally { File.Delete(path); }
    }
  }
}
