using NetDeamon.apps;
using NetDeamon.apps.PVControl;
using Xunit;

namespace NetDeamonApps.Tests;

/// <summary>
/// Tests for PriceList.NormalizeToQuarterHourly / WithResolution — the logic that lets the price
/// pipeline accept both hourly-native and quarter-hourly-native EPEX sensors while always
/// exposing quarter-hourly PriceTableEntry data to consumers, optionally averaged per hour to
/// match hourly-billing providers.
/// </summary>
public class PriceListTests
{
  // ── NormalizeToQuarterHourly ─────────────────────────────────────────────

  [Fact]
  public void NormalizeToQuarterHourly_SplitsHourlyEntryIntoFourIdenticalPriceSlots()
  {
    var start = new DateTime(2026, 8, 10, 12, 0, 0);
    var source = new PriceList([new PriceTableEntry(start, start.AddHours(1), 10f)]);

    var result = source.NormalizeToQuarterHourly().ToList();

    Assert.Equal(4, result.Count);
    for (int i = 0; i < 4; i++)
    {
      Assert.Equal(start.AddMinutes(i * 15), result[i].StartTime);
      Assert.Equal(start.AddMinutes((i + 1) * 15), result[i].EndTime);
      Assert.Equal(10f, result[i].Price);
    }
  }

  [Fact]
  public void NormalizeToQuarterHourly_LeavesQuarterHourEntriesUnchanged()
  {
    var start = new DateTime(2026, 8, 10, 12, 0, 0);
    var source = new PriceList([
      new PriceTableEntry(start, start.AddMinutes(15), 10f),
      new PriceTableEntry(start.AddMinutes(15), start.AddMinutes(30), 20f),
      new PriceTableEntry(start.AddMinutes(30), start.AddMinutes(45), 30f),
      new PriceTableEntry(start.AddMinutes(45), start.AddMinutes(60), 40f),
    ]);

    var result = source.NormalizeToQuarterHourly().ToList();

    Assert.Equal(4, result.Count);
    Assert.Equal([10f, 20f, 30f, 40f], result.Select(r => r.Price));
  }

  // ── WithResolution ───────────────────────────────────────────────────────

  [Fact]
  public void WithResolution_Hourly_AveragesFourQuarterSlots()
  {
    var start = new DateTime(2026, 8, 10, 12, 0, 0);
    var source = new PriceList([
      new PriceTableEntry(start, start.AddMinutes(15), 10f),
      new PriceTableEntry(start.AddMinutes(15), start.AddMinutes(30), 20f),
      new PriceTableEntry(start.AddMinutes(30), start.AddMinutes(45), 30f),
      new PriceTableEntry(start.AddMinutes(45), start.AddMinutes(60), 40f),
    ]);

    var result = source.WithResolution(PriceResolution.Hourly).ToList();

    Assert.Equal(4, result.Count);
    Assert.All(result, r => Assert.Equal(25f, r.Price));
    Assert.Equal([start, start.AddMinutes(15), start.AddMinutes(30), start.AddMinutes(45)], result.Select(r => r.StartTime));
  }

  [Fact]
  public void WithResolution_QuarterHourly_LeavesEntriesUnchanged()
  {
    var start = new DateTime(2026, 8, 10, 12, 0, 0);
    var source = new PriceList([
      new PriceTableEntry(start, start.AddMinutes(15), 10f),
      new PriceTableEntry(start.AddMinutes(15), start.AddMinutes(30), 20f),
    ]);

    var result = source.WithResolution(PriceResolution.QuarterHourly).ToList();

    Assert.Equal([10f, 20f], result.Select(r => r.Price));
  }

  [Fact]
  public void WithResolution_Hourly_DoesNotConflateSameHourAcrossDays()
  {
    var day1 = new DateTime(2026, 8, 10, 12, 0, 0);
    var day2 = new DateTime(2026, 8, 11, 12, 0, 0);
    var source = new PriceList([
      new PriceTableEntry(day1, day1.AddMinutes(15), 10f),
      new PriceTableEntry(day1.AddMinutes(15), day1.AddMinutes(30), 20f),
      new PriceTableEntry(day2, day2.AddMinutes(15), 100f),
      new PriceTableEntry(day2.AddMinutes(15), day2.AddMinutes(30), 200f),
    ]);

    var result = source.WithResolution(PriceResolution.Hourly).ToList();

    Assert.Equal(15f, result.Single(r => r.StartTime == day1).Price);
    Assert.Equal(150f, result.Single(r => r.StartTime == day2).Price);
  }

  [Fact]
  public void WithResolution_Hourly_OnNormalizedHourlySource_IsANoOp()
  {
    var start = new DateTime(2026, 8, 10, 12, 0, 0);
    var source = new PriceList([new PriceTableEntry(start, start.AddHours(1), 42f)]);

    var result = source.NormalizeToQuarterHourly().WithResolution(PriceResolution.Hourly).ToList();

    Assert.Equal(4, result.Count);
    Assert.All(result, r => Assert.Equal(42f, r.Price));
  }

  [Fact]
  public void SameAs_SameTimesAndPrices_ElseNot()
  {
    // A price entity changes state every quarter and with every fetch; only prices that really differ replan the loads.
    var t = new DateTime(2026, 10, 29, 0, 0, 0);
    PriceList a = new([new PriceTableEntry(t, t.AddMinutes(15), 0.30f), new PriceTableEntry(t.AddMinutes(15), t.AddMinutes(30), 0.31f)]);
    Assert.True(a.SameAs(new PriceList(a)));
    Assert.False(a.SameAs(new PriceList([new PriceTableEntry(t, t.AddMinutes(15), 0.30f)])));                                      // fewer entries
    Assert.False(a.SameAs(new PriceList([a.First(), new PriceTableEntry(t.AddMinutes(15), t.AddMinutes(30), 0.32f)])));           // a price differs
    Assert.False(a.SameAs(new PriceList([a.First(), new PriceTableEntry(t.AddMinutes(30), t.AddMinutes(45), 0.31f)])));           // a time differs
    Assert.True(new PriceList().SameAs(new PriceList()));
  }

  // ── WithEstimatedPrices (unpublished hours, live 2026-10-22) ──────────────────────────────

  static PriceList Today(DateTime day, Func<int, float> priceOfHour) =>
    new(Enumerable.Range(0, 24).Select(h => new PriceTableEntry(day.AddHours(h), day.AddHours(h + 1), priceOfHour(h))));

  [Fact]
  public void WithEstimatedPrices_TomorrowNotPublished_SameHourOfToday()
  {
    // 12:48: today published, tomorrow not (arrives ~13:00) — GetPrice read 0 there.
    var day = new DateTime(2026, 10, 22);
    var prices = Today(day, h => h == 14 ? 0.32f : 0.42f);
    Assert.Equal(0f, prices.GetPrice(day.AddDays(1).AddHours(14.75)));

    var est = prices.WithEstimatedPrices(day.AddDays(2));
    Assert.Equal(0.32f, est.GetPrice(day.AddDays(1).AddHours(14.75)));
    Assert.Equal(0.42f, est.GetPrice(day.AddDays(1).AddHours(3)));
    Assert.Equal(day.AddDays(2), est.End);
    Assert.Equal(day.AddDays(1), prices.End); // the published list stays as it is
  }

  [Fact]
  public void WithEstimatedPrices_GapLongerThanADay_Chained()
  {
    // Only today's first 12 hours: today 12–23 h from the hour means (none) → overall mean, and
    // tomorrow repeats today.
    var day = new DateTime(2026, 10, 22);
    var prices = new PriceList(Today(day, h => h).Where(p => p.StartTime.Hour < 12));
    var est = prices.WithEstimatedPrices(day.AddDays(2));
    Assert.Equal(6f, est.GetPrice(day.AddDays(1).AddHours(6)));      // = today 06:00
    Assert.Equal(5.5f, est.GetPrice(day.AddHours(18)));              // mean of 0…11
    Assert.Equal(5.5f, est.GetPrice(day.AddDays(1).AddHours(18)));   // = today's estimate
  }

  [Fact]
  public void WithEstimatedPrices_NegativePrices_NotEstimatedNegative()
  {
    var day = new DateTime(2026, 10, 22);
    var est = Today(day, h => h == 13 ? -0.05f : 0.20f).WithEstimatedPrices(day.AddDays(2));
    Assert.Equal(0f, est.GetPrice(day.AddDays(1).AddHours(13)));
    Assert.Equal(-0.05f, est.GetPrice(day.AddHours(13))); // published: kept
  }

  [Fact]
  public void WithEstimatedPrices_AlreadyComplete_Unchanged()
  {
    var day = new DateTime(2026, 10, 22);
    var prices = Today(day, _ => 0.3f);
    Assert.Same(prices, prices.WithEstimatedPrices(day.AddDays(1)));
  }

  // ── Risk premium on estimates ────────────────────────────────────────────────────────────

  [Fact]
  public void WithEstimatedPrices_Premium_OnlyOnEstimates_NotCompounded()
  {
    var day = new DateTime(2026, 10, 22);
    var est = Today(day, _ => 0.30f).WithEstimatedPrices(day.AddDays(3), 0.05f);
    Assert.Equal(0.30f, est.GetPrice(day.AddHours(14)));                       // published: as is
    Assert.Equal(0.315f, est.GetPrice(day.AddDays(1).AddHours(14)), 4);        // estimated: +5 %
    Assert.Equal(0.315f, est.GetPrice(day.AddDays(2).AddHours(14)), 4);        // chained: still +5 %, not +10 %
    Assert.Equal(0.285f, Today(day, _ => 0.30f).WithEstimatedPrices(day.AddDays(2), -0.05f).GetPrice(day.AddDays(1).AddHours(3)), 4); // export
  }

  /// <summary>
  /// Live 2026-10-22 13:15, tomorrow not yet published: the NeedToCharge grid charge moved from
  /// today 14:00 (0.3327 €/kWh, published) to tomorrow 02:00 (estimated 0.3202 from today 02:00,
  /// 3.9 % cheaper). With the 5 % premium the published slot wins.
  /// </summary>
  [Theory]
  [InlineData(0f, "23 02:00")]
  [InlineData(0.05f, "22 14:00")]
  public void EstimatedPricePremium_Live20261022_PublishedCheapSlotWins(float premium, string firstCharge)
  {
    float[] gross = [0.3299f, 0.3219f, 0.3202f, 0.3250f, 0.3325f, 0.3460f, 0.3997f, 0.4264f, 0.4368f, 0.4326f, 0.3900f, 0.3588f,
      0.3480f, 0.3432f, 0.3327f, 0.3528f, 0.3660f, 0.4223f, 0.4411f, 0.4366f, 0.4059f, 0.3801f, 0.3764f, 0.3505f];
    float[] export = [0.1552f, 0.1500f, 0.1488f, 0.1520f, 0.1481f, 0.1571f, 0.1929f, 0.2107f, 0.2176f, 0.2148f, 0.1865f, 0.1656f,
      0.1584f, 0.1552f, 0.1483f, 0.1617f, 0.1705f, 0.2080f, 0.2206f, 0.2176f, 0.1970f, 0.1799f, 0.1863f, 0.1690f];
    var start = new DateTime(2026, 10, 22, 13, 15, 0);
    var day = start.Date;
    PriceList Day(float[] p) => new(Enumerable.Range(0, 24).Select(h => new PriceTableEntry(day.AddHours(h), day.AddHours(h + 1), p[h])));
    var load = new Dictionary<DateTime, int>();
    var pv = new Dictionary<DateTime, int>();
    for (var t = day; t < day.AddDays(3); t = t.AddMinutes(15)) { load[t] = 80; pv[t] = t.Hour is >= 9 and < 16 && t.Date > day ? 150 : 0; }
    var input = new NetDeamon.apps.PVControl.Simulator.SimulationInput
    {
      StartTime = start, StartSocPercent = 30, BatteryCapacityWh = 11_520, AbsoluteMinSocPercent = 12, PreferredMinSocPercent = 20,
      EnforcePreferredSoc = true, MaxChargePowerAmps = 30, InverterEfficiency = 0.95f,
      ImportPrices = Day(gross).WithEstimatedPrices(day.AddDays(2), premium),
      ExportPrices = Day(export).WithEstimatedPrices(day.AddDays(2), -premium),
      PublishedPricesUntil = day.AddDays(1),
      LoadPredictionWh = load, PVPredictionWh = pv, EnableCheapForceCharge = false, OpportunisticDischarge = false,
      ForceChargeMaxPrice = 0.25f, ForceChargeTargetSocPercent = 100, CurrentMode = new InverterState(InverterModes.normal),
    };
    var first = NetDeamon.apps.PVControl.Simulator.EnergySimulator.Simulate(input).First(s => s.State.Mode == InverterModes.force_charge);
    Assert.Equal(firstCharge, first.Time.ToString("dd HH:mm"));
  }

  // ── The price sensor (which source it takes the prices from is decided in HA) ──────────────

  /// <summary>sensor.spot_market_price as HA gave it on 2026-12-29 18:06 (the first and the last of its 192 quarters).</summary>
  [Fact]
  public void FetchNettoPriceList_ReadsTheTemplateSensorOverTheSources()
  {
    var ha = new FakeHa();
    var sensor = ha.Entity("sensor.spot_market_price", "0.10616");
    ha.Attributes[sensor.EntityId] = """
      {"source":"ENTSO-E","unit_of_measurement":"€/kWh","data":[
        {"start_time":"2026-12-29T00:00:00+01:00","end_time":"2026-12-29T00:15:00+01:00","price_per_kwh":0.06189},
        {"start_time":"2026-12-30T23:45:00+01:00","end_time":"2026-12-31T00:00:00+01:00","price_per_kwh":0.09194}]}
      """;
    var prices = PriceManager.FetchNettoPriceList(sensor);
    Assert.Equal(DateTimeOffset.Parse("2026-12-31T00:00:00+01:00").LocalDateTime, prices.End);
    Assert.Equal(0.06189f, prices.GetPrice(DateTimeOffset.Parse("2026-12-29T00:05:00+01:00").LocalDateTime), 5);
    Assert.Equal(0.09194f, prices.GetPrice(DateTimeOffset.Parse("2026-12-30T23:50:00+01:00").LocalDateTime), 5);
  }

  [Fact]
  public void FetchNettoPriceList_SensorWithoutPrices_Empty()
  {
    var ha = new FakeHa();
    Assert.Equal(0, PriceManager.FetchNettoPriceList(null).Count);
    Assert.Equal(0, PriceManager.FetchNettoPriceList(ha.Entity("sensor.spot_market_price")).Count);                  // HA still starting
    Assert.Equal(0, PriceManager.FetchNettoPriceList(ha.Entity("sensor.spot_market_price", "unavailable")).Count);   // no price for now: no attributes either
    var empty = ha.Entity("sensor.spot_market_price", "0.1");
    ha.Attributes[empty.EntityId] = """{"data":[]}""";
    Assert.Equal(0, PriceManager.FetchNettoPriceList(empty).Count);
  }

  [Fact]
  public void WithResolution_Hourly_QuarterSourceEqualsHourlySource()
  {
    // Same EPEX hour from two sources: hourly (Awattar) and four quarters (Energy-Charts) —
    // with Hourly billing both give the same price in every slot, so switching sources changes nothing.
    var h = new DateTime(2026, 10, 23, 4, 0, 0);
    var hourly = new PriceList([new PriceTableEntry(h, h.AddHours(1), 0.26598f)]);
    var quarters = new PriceList([
      new PriceTableEntry(h, h.AddMinutes(15), 0.25000f), new PriceTableEntry(h.AddMinutes(15), h.AddMinutes(30), 0.26000f),
      new PriceTableEntry(h.AddMinutes(30), h.AddMinutes(45), 0.27000f), new PriceTableEntry(h.AddMinutes(45), h.AddHours(1), 0.28392f)]);
    var a = hourly.NormalizeToQuarterHourly().WithResolution(PriceResolution.Hourly).Select(p => p.Price).ToList();
    var b = quarters.NormalizeToQuarterHourly().WithResolution(PriceResolution.Hourly).Select(p => p.Price).ToList();
    Assert.Equal(4, b.Count);
    for (int i = 0; i < 4; i++) Assert.Equal(a[i], b[i], 5);
  }

  // ── Held prices (2026-11-17: every EPEX source renamed in HA, the list went empty, the plan priced the grid at 0 €) ──

  static readonly DateTime Day = new(2026, 11, 17);

  [Fact]
  public void MergeHeld_NothingFresh_KeepsTheHeldList()
  {
    var held = PriceList.Quarters(Day, Day.AddDays(1), 0.25f);
    var merged = PriceList.MergeHeld(new PriceList(), held, Day);
    Assert.Equal(96, merged.Count);
    Assert.Equal(0.25f, merged.GetPrice(Day.AddHours(9.25)));
  }

  [Fact]
  public void MergeHeld_FreshWins_HeldFillsTheTail_OldDaysDropped()
  {
    // Held: yesterday and today and tomorrow at 0.30; a source comes back with today only (0.20).
    var held = PriceList.Quarters(Day.AddDays(-1), Day.AddDays(2), 0.30f);
    var fresh = PriceList.Quarters(Day, Day.AddDays(1), 0.20f);
    var merged = PriceList.MergeHeld(fresh, held, Day);
    Assert.Equal(Day, merged.First().StartTime);                    // yesterday gone
    Assert.Equal(0.20f, merged.GetPrice(Day.AddHours(12)));          // fresh wins
    Assert.Equal(0.30f, merged.GetPrice(Day.AddDays(1).AddHours(8))); // tomorrow still held
    Assert.Equal(Day.AddDays(2), merged.End);
    Assert.Equal(192, merged.Count);
  }

  [Fact]
  public void MergeHeld_HourlyFresh_SplitIntoQuarters_NoDoubles()
  {
    var fresh = new PriceList([new PriceTableEntry(Day, Day.AddHours(1), 0.1f)]);
    var held = PriceList.Quarters(Day, Day.AddHours(2), 0.3f);
    var merged = PriceList.MergeHeld(fresh, held, Day);
    Assert.Equal(8, merged.Count);
    Assert.Equal([0.1f, 0.1f, 0.1f, 0.1f, 0.3f, 0.3f, 0.3f, 0.3f], merged.Select(p => p.Price).ToArray());
  }

  [Fact]
  public void Quarters_FromTo_OnePrice()
  {
    var q = PriceList.Quarters(Day, Day.AddHours(1), 0.14f);
    Assert.Equal(4, q.Count);
    Assert.All(q, p => Assert.Equal(15, (p.EndTime - p.StartTime).TotalMinutes));
    Assert.Equal(Day.AddHours(1), q.End);
  }

  [Fact]
  public void HeldPriceFile_RoundTrip_MissingOrCorruptIsEmpty()
  {
    string dir = Path.Combine(Path.GetTempPath(), "heldprices-" + Guid.NewGuid());
    Directory.CreateDirectory(dir);
    try
    {
      string path = Path.Combine(dir, HeldPriceFile.FileName);
      Assert.Equal(0, HeldPriceFile.Load(path).Import.Count);           // missing
      var import = PriceList.Quarters(Day, Day.AddDays(1), 0.2654f);
      HeldPriceFile.Save(path, import, new PriceList());
      var (i, e) = HeldPriceFile.Load(path);
      Assert.True(i.SameAs(import));
      Assert.Equal(0, e.Count);
      Assert.False(File.Exists(path + ".tmp"));
      File.WriteAllText(path, "{ not json");
      Assert.Equal(0, HeldPriceFile.Load(path).Import.Count);           // corrupt
    }
    finally { Directory.Delete(dir, true); }
  }

  [Fact]
  public void FixedSlots_NoMarket_OrOnlyYesterdays_StillCoverNow()
  {
    var now = Day.AddHours(0.5);   // 00:30, every source dead since yesterday
    var none = PriceManager.FixedSlots(new PriceList(), Day, 0.14125f);
    Assert.True(none.TryGetPrice(now, out float p));
    Assert.Equal(0.14125f, p);
    Assert.Equal(Day.AddDays(2), none.End);
    var yesterdays = PriceManager.FixedSlots(PriceList.Quarters(Day.AddDays(-1), Day, 0.3f), Day, 0.14125f);
    Assert.True(yesterdays.TryGetPrice(now, out p));
    Assert.Equal(0.14125f, yesterdays.GetPrice(Day.AddHours(-1)));   // the market's slots get the fixed price too
  }

  [Fact]
  public void PublishedEnd_TheMarketsEnd_AlsoUnderTheFixedTariff()
  {
    // Live 2026-12-17…22: "published" and the advisor's "decided" from midnight on — the fixed list always reaches the end of
    // tomorrow. That it's what the plan gets (SimulationInput.PublishedPricesUntil) isn't unit tested: HouseEnergy reads live HA.
    var market = PriceList.Quarters(Day, Day.AddDays(1), 0.2f);   // 10:00: tomorrow not published yet
    var paid = PriceManager.FixedSlots(market, Day, 0.14125f);
    Assert.Equal(Day.AddDays(2), paid.End);
    Assert.Equal(Day.AddDays(1), PriceManager.PublishedEnd(market, paid));
    Assert.Equal(Day.AddDays(2), PriceManager.PublishedEnd(PriceList.Quarters(Day, Day.AddDays(2), 0.2f), paid));
    Assert.Equal(Day.AddDays(2), PriceManager.PublishedEnd(new PriceList(), paid));   // no market price at all: the fixed one
    Assert.Null(PriceManager.PublishedEnd(new PriceList(), new PriceList()));
  }

  [Fact]
  public void FixedSlots_MarketTodayAndTomorrow_TheSameQuarters()
  {
    var market = PriceList.Quarters(Day, Day.AddDays(2), 0.2f);
    var fixedList = PriceManager.FixedSlots(market, Day, 0.14125f);
    Assert.Equal(192, fixedList.Count);
    Assert.All(fixedList, q => Assert.Equal(0.14125f, q.Price));
  }

  [Fact]
  public void WithoutPrices_NormalWithReason_ElseThePlan()
  {
    var charge = new InverterState(InverterModes.force_charge, ForceChargeReasons.AbsoluteMinimum);
    Assert.Equal(charge, HouseEnergy.WithoutPrices(charge, priceNow: true));
    var fallback = HouseEnergy.WithoutPrices(charge, priceNow: false);
    Assert.Equal(InverterModes.normal, fallback.Mode);
    Assert.Equal(ForceChargeReasons.NoPrices, fallback.ModeReason);
  }

  [Fact]
  public void ActiveLoadW_TheWarmWaterCounts_AnUnfedAverageNot_TheFloorHoldsDeficit()
  {
    // The house load's average leaves out the drawing loads and the warm-water heating; FloorHold's deficit put back
    // only the loads (review 2026-12-18): house 300 W + heating 2000 W against PV 1000 W read as no deficit
    // (300 + 0 > 1000 false) and normal ran through the enforced minimum. Now the same sum both ways. This pins the sum;
    // the call site (HouseEnergy.ProposedStateAt) reads live state and isn't unit tested.
    int active = HouseEnergy.ActiveLoadW([], warmWaterW: 2000);
    Assert.True(300 + active > 1000);
    Assert.Equal(InverterModes.grid_only,
      HouseEnergy.LiveRules(new InverterState(InverterModes.normal), true, false, true, 25, 25, deficit: 300 + active > 1000).Mode);
    // a load drawing above its minimum counts, one under it (standby) not, an average with no value yet
    // (RunningIntAverage gave int.MinValue — the sum went to −2.1 GW; now 0) not either
    Assert.Equal(1930 + 2000, HouseEnergy.ActiveLoadW([(1930, 100), (50, 100), (int.MinValue, 100)], 2000));
  }

  [Theory]
  [InlineData(24)]
  [InlineData(25)]
  public void LiveRules_EverySubstituteForThePlan_HeldAtTheEnforcedMinimum(int soc)
  {
    // Review 2026-12-18: each live substitute for the plan's mode forgot the enforced minimum in turn (the grid load's
    // release, live 2026-12-18 01:30/03:26 at 24 %). The chain ends with FloorHold: whatever substitutes, a deficit holds.
    var planNormal = new InverterState(InverterModes.normal);
    var gridLoadHold = new InverterState(InverterModes.grid_only, ForceChargeReasons.LoadFromGrid);
    var charge = new InverterState(InverterModes.force_charge, ForceChargeReasons.PreferredMinimum);
    foreach (var (planned, priceNow, drawing) in new[] { (charge, false, true), (gridLoadHold, true, false), (planNormal, true, true) })
    {
      var s = HouseEnergy.LiveRules(planned, priceNow, drawing, enforced: true, soc, floorPct: 25, deficit: true);
      Assert.Equal((InverterModes.grid_only, ForceChargeReasons.PreferredMinimum), (s.Mode, s.ModeReason));
      // with PV surplus, or not enforced, the substitutes as they were
      Assert.Equal(InverterModes.normal, HouseEnergy.LiveRules(planned, priceNow, drawing, true, soc, 25, deficit: false).Mode);
      Assert.Equal(InverterModes.normal, HouseEnergy.LiveRules(planned, priceNow, drawing, false, soc, 25, deficit: true).Mode);
    }
    // above the minimum the substitutes stay; a charge with prices stays a charge
    Assert.Equal(InverterModes.normal, HouseEnergy.LiveRules(planNormal, true, true, true, 26, 25, true).Mode);
    Assert.Equal(charge, HouseEnergy.LiveRules(charge, true, true, true, soc, 25, true));
  }
}
