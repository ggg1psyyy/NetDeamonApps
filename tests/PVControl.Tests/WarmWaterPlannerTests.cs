using NetDeamon.apps;
using NetDeamon.apps.PVControl;
using NetDeamon.apps.PVControl.Simulator;
using NetDeamon.apps.PVControl.WarmWater;
using Xunit;

namespace NetDeamonApps.Tests;

/// <summary>
/// WarmWaterPlanner: the dynamic program that picks the heating slots, and the per-slot heating
/// prices from the house simulation. Tank model = the measured default (17.3 K/h heating,
/// 0.79 K/h loss at 42 °C, 1.56 K/h at 55 °C, ~1.7 kW).
/// </summary>
public class WarmWaterPlannerTests : TestBase
{
  static readonly DateTime Start = new(2026, 10, 20, 10, 0, 0);
  static readonly DateTime Evening = new(2026, 10, 20, 18, 0, 0);
  static readonly List<ComfortWindow> EveningWindow = [new(Evening, Evening.AddHours(1), 43)];

  static PlanRequest Request(double temp, Func<DateTime, float> price, IReadOnlyList<ComfortWindow> comfort,
    DateTime? now = null, double? forced = null, int slotCount = 56)
  {
    var slots = Enumerable.Range(0, slotCount).Select(i => Start.AddMinutes(15 * i)).ToList();
    return new PlanRequest(now ?? Start, temp, slots, slots.Select(price).ToList(), TankModel.Default, comfort, 57, forced);
  }

  static double TempAt(WarmWaterPlan plan, DateTime t) => plan.Temps.First(x => x.Time == t).Temp;

  static void AssertWindowMet(WarmWaterPlan plan, ComfortWindow w)
  {
    Assert.Equal(0, plan.ComfortDeficitK);
    Assert.All(plan.Temps.Where(x => x.Time >= w.Start && x.Time <= w.End), x => Assert.True(x.Temp >= w.MinTemp, $"{x.Time:HH:mm}: {x.Temp:F2} °C"));
  }

  [Fact]
  public void NoComfortWindow_NeverHeats()
  {
    var plan = WarmWaterPlanner.Plan(Request(40, _ => 0.30f, []));
    Assert.Empty(plan.Runs);
    Assert.Equal(0, plan.CostEur);
  }

  [Fact]
  public void FlatPrice_HeatsJustBeforeTheWindow()
  {
    // Heating early only adds standby loss, so the cheapest run ends right at 18:00.
    var plan = WarmWaterPlanner.Plan(Request(40, _ => 0.30f, EveningWindow));

    var run = Assert.Single(plan.Runs);
    Assert.True(run.Start >= Evening.AddHours(-1.5), $"run starts {run.Start:HH:mm}");
    Assert.True(run.End <= Evening);
    AssertWindowMet(plan, EveningWindow[0]);
    // ...and only as warm as needed: the window's minimum plus the loss until it ends.
    Assert.InRange(TempAt(plan, Evening), 43, 44.5);
  }

  [Fact]
  public void CheapMidday_PreheatsHigherInTheCheapSlots()
  {
    static float Price(DateTime t) => t.Hour is 12 or 13 ? 0.10f : 0.40f;
    var plan = WarmWaterPlanner.Plan(Request(40, Price, EveningWindow));

    var run = Assert.Single(plan.Runs);
    Assert.True(run.Start.Hour is 12 or 13 && run.End <= Start.Date.AddHours(14), $"run {run.Start:HH:mm}–{run.End:HH:mm}");
    // It has to cover four hours of loss at a higher temperature on top.
    Assert.True(run.TargetTemp > 47, $"target {run.TargetTemp:F1}");
    AssertWindowMet(plan, EveningWindow[0]);
  }

  [Fact]
  public void SlightlyCheaperMidday_NotWorthTheExtraLoss()
  {
    // 7 % cheaper doesn't pay for heating ~2 K more and keeping it warm for 4 hours.
    static float Price(DateTime t) => t.Hour is 12 or 13 ? 0.28f : 0.30f;
    var plan = WarmWaterPlanner.Plan(Request(40, Price, EveningWindow));

    var run = Assert.Single(plan.Runs);
    Assert.True(run.Start >= Evening.AddHours(-1.5), $"run starts {run.Start:HH:mm}");
  }

  [Fact]
  public void VeryCheapNow_StopsAtMaxTemp()
  {
    // Free now, very expensive later, and the evening needs 50 °C (more than 57 °C at 11:00 still
    // has by then): heat as far as possible now — but never above 57 °C.
    static float Price(DateTime t) => t < Start.AddHours(1) ? 0f : 2f;
    var plan = WarmWaterPlanner.Plan(Request(40, Price, [EveningWindow[0] with { MinTemp = 50 }]));

    // Up to the heating-level step (~0.4 K) below the maximum — the last tenth of a K loses more
    // than it saves.
    Assert.InRange(plan.Runs[0].TargetTemp, 56.5, 57);
    Assert.True(plan.Runs[0].End <= Start.AddHours(1));
    Assert.All(plan.Temps, t => Assert.True(t.Temp <= 57));
    Assert.All(plan.Runs, r => Assert.True(r.TargetTemp <= 57));
  }

  // ── The heat pump's start hysteresis (OneTimeHysteresisK) ──────────────────────────────────

  const double H = 5.5;

  [Theory]
  [InlineData(30)]
  [InlineData(38)]
  [InlineData(41)]
  [InlineData(44)]
  [InlineData(48)]
  public void Hysteresis_EveryRunRisesAtLeastIt(double temp)
  {
    // The heat pump doesn't start a one-time heating less than ~5 K below its setpoint (live 2026-11-06…20).
    var prices = new Func<DateTime, float>[] { _ => 0.30f, t => t.Hour is 12 or 13 ? 0.10f : 0.40f, t => t < Start.AddHours(1) ? 0f : 2f };
    var comforts = new[] { EveningWindow, new List<ComfortWindow>([new(Evening, Evening.AddHours(1), 43), new(Evening.AddHours(3), Evening.AddHours(4), 46)]) };
    foreach (var price in prices)
      foreach (var comfort in comforts)
      {
        var plan = WarmWaterPlanner.Plan(Request(temp, price, comfort) with { StartHysteresisK = H });
        var horizonEnd = Start.AddMinutes(15 * 56);
        Assert.All(plan.Runs.Where(r => r.End < horizonEnd), r => Assert.True(r.TargetTemp >= r.StartTemp + H - 0.05 || r.TargetTemp >= 57 - 0.1,
          $"{r.Start:HH:mm} {r.StartTemp:F1} → {r.TargetTemp:F1} °C"));
        Assert.All(plan.Runs, r => Assert.True(r.StartTemp <= 57 - H + 0.05, $"{r.Start:HH:mm} starts at {r.StartTemp:F1} °C"));
      }
  }

  [Fact]
  public void Hysteresis_Zero_ThePlanAsBefore_ARunRisingMoreUnchanged()
  {
    static float Price(DateTime t) => t.Hour is 12 or 13 ? 0.10f : 0.40f;
    var r = Request(38, Price, EveningWindow);
    var before = WarmWaterPlanner.Plan(r);
    Assert.Equal(before.Runs, WarmWaterPlanner.Plan(r with { StartHysteresisK = 0 }).Runs);
    Assert.All(before.Runs, run => Assert.True(run.TargetTemp - run.StartTemp >= H));   // rises more than the hysteresis anyway
    Assert.Equal(before.Runs, WarmWaterPlanner.Plan(r with { StartHysteresisK = H }).Runs);
  }

  [Fact]
  public void Hysteresis_ASetTargetNotHeatingYet_StartsOnceTheTankHasCooled()
  {
    // Live 2026-11-20: a boost to 47 °C at 44.3 °C, the heat pump active but waiting; it heated from 41.9 °C.
    var waiting = WarmWaterPlanner.Plan(Request(44.3, _ => 0.30f, [], forced: 47) with { StartHysteresisK = H });
    var run = waiting.Runs.First();
    Assert.True(run.Start > Start, $"starts {run.Start:HH:mm}");
    Assert.True(run.StartTemp <= 47 - H + 0.05, $"at {run.StartTemp:F1} °C");
    Assert.True(run.TargetTemp >= 47 - WarmWaterPlanner.Resolution);
    // the boost's setpoint (tank + hysteresis, WarmWaterControl.BoostTarget) is exactly what the plan doesn't wait for
    var boost = WarmWaterControl.BoostTarget(47, 44.3, H, 57, false);
    Assert.Equal(Start, WarmWaterPlanner.Plan(Request(44.3, _ => 0.30f, [], forced: boost) with { StartHysteresisK = H }).Runs.First().Start);
    // a heating that already runs doesn't wait
    var running = WarmWaterPlanner.Plan(Request(44.3, _ => 0.30f, [], forced: 47) with { StartHysteresisK = H, HeatingNow = true });
    Assert.Equal(Start, running.Runs.First().Start);
  }

  // ── The control's minimum off time (MinOffQuarters, NoStartBefore) ─────────────────────────

  [Theory]
  [InlineData(31.2)]
  [InlineData(38)]
  [InlineData(44)]
  public void OffTime_RunsAreNeverCloserThanAnHour(double temp)
  {
    // Live 2026-11-23 16:45: the plan split one heating into 16:45 → 37.7 °C and 17:15 → 45.3 °C; the heat pump stopped
    // at 38 °C, the control refused the second start for an hour (MinOffTime) and the 17:30 comfort was missed.
    var prices = new Func<DateTime, float>[] { _ => 0.30f, t => t.Hour is 12 or 13 ? 0.10f : 0.40f,
      t => t >= Start.AddMinutes(30) && t < Start.AddMinutes(45) ? 0.90f : 0.20f };   // one dear quarter mid-heating
    var comforts = new[] { EveningWindow, new List<ComfortWindow>([new(Start.AddHours(1), Start.AddHours(3), 43), new(Evening, Evening.AddHours(1), 46)]) };
    foreach (var price in prices)
      foreach (var comfort in comforts)
      {
        var plan = WarmWaterPlanner.Plan(Request(temp, price, comfort) with { StartHysteresisK = H, MinOffQuarters = 4 });
        for (int i = 1; i < plan.Runs.Count; i++)
          Assert.True(plan.Runs[i].Start - plan.Runs[i - 1].End >= TimeSpan.FromMinutes(60) - TimeSpan.FromSeconds(1),
            $"{plan.Runs[i - 1].Start:HH:mm}–{plan.Runs[i - 1].End:HH:mm} then {plan.Runs[i].Start:HH:mm}");
      }
  }

  [Fact]
  public void OffTime_ADearQuarterMidHeating_NoSplitAroundIt()
  {
    // One quarter much dearer while the window from 11:00 needs heating: without the off time the plan heats around it
    // (10:00–10:26, then 10:45 again — the shape of 2026-11-23); with it the runs are at least an hour apart.
    static float Price(DateTime t) => t >= Start.AddMinutes(30) && t < Start.AddMinutes(45) ? 0.90f : 0.20f;
    var window = new List<ComfortWindow>([new(Start.AddHours(1), Start.AddHours(3), 43), new(Evening, Evening.AddHours(1), 46)]);
    var free = WarmWaterPlanner.Plan(Request(31.2, Price, window) with { StartHysteresisK = H });
    var kept = WarmWaterPlanner.Plan(Request(31.2, Price, window) with { StartHysteresisK = H, MinOffQuarters = 4 });
    Assert.Contains(free.Runs.Zip(free.Runs.Skip(1)), p => p.Second.Start - p.First.End < TimeSpan.FromMinutes(60));   // it splits
    Assert.All(kept.Runs.Zip(kept.Runs.Skip(1)), p => Assert.True(p.Second.Start - p.First.End >= TimeSpan.FromMinutes(60)));
    Assert.Equal(0, kept.ComfortDeficitK);
    Assert.True(kept.Runs[0].TargetTemp >= 43, $"{kept.Runs[0].TargetTemp:F1}");   // the first run's setpoint covers the window
  }

  [Fact]
  public void OffTime_ARunningHeatingThatEnds_CountsAsAStop()
  {
    // A heating already running with too low a setpoint (live 2026-11-23 16:52: 38 °C, the window at 17:30 wanted 43):
    // it's planned to its setpoint, then the off time — no new run within the hour; the deficit is shown.
    var window = new List<ComfortWindow>([new(Start.AddMinutes(30), Start.AddHours(2.5), 43)]);
    var plan = WarmWaterPlanner.Plan(Request(33, _ => 0.30f, window, forced: 38) with
      { StartHysteresisK = H, MinOffQuarters = 4, HeatingNow = true });
    var first = plan.Runs[0];
    Assert.Equal(Start, first.Start);
    Assert.True(first.TargetTemp <= 38 + WarmWaterPlanner.Resolution);
    Assert.All(plan.Runs.Skip(1), r => Assert.True(r.Start - first.End >= TimeSpan.FromMinutes(60), $"{r.Start:HH:mm}"));
    Assert.True(plan.ComfortDeficitK > 0);
  }

  [Fact]
  public void OffTime_TheLastRealStop_NoStartBeforeItsEnd()
  {
    // Live 2026-11-23 17:19: the heating stopped at 38 °C — no start before 18:19, the plan knows it.
    var stop = Start.AddMinutes(-5);
    var plan = WarmWaterPlanner.Plan(Request(38, _ => 0.30f, [new(Start.AddMinutes(15), Start.AddHours(2), 43)])
      with { StartHysteresisK = H, MinOffQuarters = 4, NoStartBefore = stop.AddMinutes(60) });
    // the quarter the off time ends in may start (the control holds the exact minute); none before
    Assert.All(plan.Runs, r => Assert.True(r.Start + TimeSpan.FromMinutes(15) > stop.AddMinutes(60), $"{r.Start:HH:mm}"));
    Assert.True(plan.ComfortDeficitK > 0);   // the window can't be met in time — shown, not hidden
  }

  [Fact]
  public void RunInProgress_ContinuesToItsTarget()
  {
    var plan = WarmWaterPlanner.Plan(Request(41, _ => 0.30f, [], forced: 50));

    var run = Assert.Single(plan.Runs);
    Assert.Equal(Start, run.Start);
    Assert.True(run.TargetTemp >= 50 - WarmWaterPlanner.Resolution);
  }

  [Fact]
  public void SlowTopDegrees_TheSameRunTakesLongerAndCostsMore()
  {
    // Live 2026-11-09 14:19: a run to 49.5 °C took 8 min for its last 0.12 K (flow at its ~55 °C cap, a defrost);
    // learned per degree, the plan books that time and its electricity.
    var fast = WarmWaterPlanner.Plan(Request(45, _ => 0.30f, [], forced: 50));
    var slowReq = Request(45, _ => 0.30f, [], forced: 50);
    var slow = WarmWaterPlanner.Plan(slowReq with { Model = TankModel.Default with { RateByDegree = new Dictionary<int, double> { [49] = 8.0 } } });

    var f = Assert.Single(fast.Runs);
    var s = Assert.Single(slow.Runs);
    Assert.Equal(f.TargetTemp, s.TargetTemp, 1);
    // 49 → 50 °C: 1/8 h instead of 1/17.3 h ≈ +4 min
    Assert.InRange((s.End - s.Start - (f.End - f.Start)).TotalMinutes, 3, 5);
    Assert.True(slow.CostEur > fast.CostEur);
  }

  [Fact]
  public void RunningHeating_ExpensiveNow_StillFinishedFirst()
  {
    // Live 2026-10-20 16:26: a running heating was stopped after 3 min because a replan found
    // later hours cheaper. A running heating is forced to its setpoint, whatever the prices.
    static float Price(DateTime t) => t.Hour is 16 or 17 ? 0.10f : 0.40f;
    var plan = WarmWaterPlanner.Plan(Request(41, Price, EveningWindow, forced: 47.5));

    Assert.Equal(Start, plan.Runs[0].Start);
    Assert.InRange(plan.Runs[0].TargetTemp, 47.4, 47.5);
  }

  [Fact]
  public void WindowAlreadyOpenAndTankCold_HeatsNowAndReportsTheDeficit()
  {
    var now = Start.AddMinutes(7);
    var openWindow = new ComfortWindow(Start.AddMinutes(-30), Start.AddMinutes(30), 43);
    var plan = WarmWaterPlanner.Plan(Request(35, _ => 0.30f, [openWindow], now: now));

    Assert.Equal(now, plan.Runs[0].Start);
    Assert.Equal(now, plan.Temps[0].Time);
    Assert.True(plan.ComfortDeficitK >= 8 - 0.01);
  }

  [Fact]
  public void Automatic_HeatsFromSetpointMinusHysteresisToSetpoint()
  {
    var plan = WarmWaterPlanner.PredictAutomatic(Request(42, _ => 0.30f, []), 45, 5, heatingNow: false);

    Assert.NotEmpty(plan.Runs);
    Assert.All(plan.Runs, r =>
    {
      Assert.InRange(r.StartTemp, 39.5, 40.01);
      Assert.Equal(45, r.TargetTemp, 1);
    });
    Assert.True(plan.CostEur > 0);
  }

  // ── Heating prices from the house simulation ───────────────────────────────────────────────

  static SimulationInput House(DateTime start, int soc, Func<DateTime, int> pvWh)
  {
    var date = start.Date;
    var import = new List<PriceTableEntry>();
    var export = new List<PriceTableEntry>();
    var load = new Dictionary<DateTime, int>();
    var pv = new Dictionary<DateTime, int>();
    for (var t = date; t < date.AddDays(3); t = t.AddMinutes(15))
    {
      if (t < date.AddDays(2))
      {
        import.Add(new PriceTableEntry(t, t.AddMinutes(15), 0.30f));
        export.Add(new PriceTableEntry(t, t.AddMinutes(15), 0.08f));
      }
      load[t] = 100;
      pv[t] = pvWh(t);
    }
    return new SimulationInput
    {
      StartTime = start, StartSocPercent = soc, BatteryCapacityWh = 11_520,
      AbsoluteMinSocPercent = 12, PreferredMinSocPercent = 15, EnforcePreferredSoc = false,
      MaxChargePowerAmps = 30, InverterEfficiency = 0.95f, ImportPrices = import, ExportPrices = export,
      LoadPredictionWh = load, PVPredictionWh = pv, ExtraLoads = [],
      EnableCheapForceCharge = false, OpportunisticDischarge = false, ForceChargeMaxPrice = 0.34f,
      ForceChargeTargetSocPercent = 95, CurrentMode = new InverterState(InverterModes.normal),
    };
  }

  static float PriceAt(SimulationInput input, DateTime slot)
  {
    var baseline = EnergySimulator.Simulate(input);
    var slots = baseline.Slots.Select(s => s.Time).ToList();
    var prices = WarmWaterPlanner.HeatingPricesPerKwh(input, baseline, slots, input.StartTime, 1720);
    return prices[slots.IndexOf(slot)];
  }

  [Fact]
  public void HeatingPrice_TomorrowNotPublishedYet_DailyPatternInsteadOfMean()
  {
    // Before ~13:00 tomorrow's prices are missing; the cost comparison (NetGridCostVs) priced them
    // with the mean of the known prices. With the estimates (as HouseEnergy builds the input)
    // tomorrow follows today's pattern: a cheap afternoon stays cheap.
    var start = new DateTime(2026, 10, 20, 12, 45, 0);
    var day = start.Date;
    var full = House(start, 12, _ => 0);
    PriceList Pattern(int days) => new(Enumerable.Range(0, 24 * days).Select(h =>
      new PriceTableEntry(day.AddHours(h), day.AddHours(h + 1), h % 24 is >= 13 and < 16 ? 0.20f : 0.40f)));
    var export = new PriceList(full.ExportPrices.Where(p => p.StartTime < day.AddDays(1)));
    var published = full.WithPrices(Pattern(2), full.ExportPrices);
    var raw = full.WithPrices(Pattern(1), export);
    var estimated = full.WithPrices(Pattern(1).WithEstimatedPrices(day.AddDays(2)), export.WithEstimatedPrices(day.AddDays(2)));
    var tomorrow = day.AddDays(1).AddHours(14.5);

    float real = PriceAt(published, tomorrow), mean = PriceAt(raw, tomorrow), est = PriceAt(estimated, tomorrow);
    // The mean (0.375 flat tomorrow) is clearly off; under it the reserve band's charges at a flat price only lose the
    // round trip, which the heating partly saves — so not the full 0.375 − 0.20.
    Assert.True(mean > real + 0.05f, $"mean {mean:F3} vs real {real:F3}");
    Assert.Equal(real, est, 2);
  }

  [Fact]
  public void HeatingPrice_PvSurplusWithFullBattery_CostsTheLostExport()
  {
    // Full battery and 3 kW PV at noon: the heating only takes energy that would be exported.
    var input = House(new DateTime(2026, 10, 20, 10, 0, 0), 100, t => t.Hour is >= 9 and < 16 ? 750 : 0);
    float price = PriceAt(input, new DateTime(2026, 10, 20, 12, 0, 0));
    Assert.InRange(price, 0.05f, 0.12f);
  }

  [Fact]
  public void HeatingPrice_EmptyBatteryAtNight_CostsTheImport()
  {
    // Battery at its floor in the evening, no PV until tomorrow: every kWh is bought.
    var input = House(new DateTime(2026, 10, 20, 20, 0, 0), 13, t => t.Hour is >= 9 and < 16 ? 750 : 0);
    float price = PriceAt(input, new DateTime(2026, 10, 20, 21, 0, 0));
    Assert.InRange(price, 0.25f, 0.40f);
  }

  // ── Outside temperature (2026-10-22) ───────────────────────────────────────────────────────

  [Fact]
  public void OutsideEfficiency_WarmerSlotsCheaper_LevelKept()
  {
    double?[] temps = [15, 5, null, 10];
    float[] prices = [0.30f, 0.30f, 0.30f, 0.30f];
    var p = WarmWaterPlanner.WithOutsideEfficiency(prices, temps, 0.03);
    Assert.Equal(0.30f * 0.85f, p[0], 4); // 5 K above the mean (10 °C): −15 %
    Assert.Equal(0.30f * 1.15f, p[1], 4);
    Assert.Equal(0.30f, p[2]);            // no forecast: unchanged
    Assert.Equal(0.30f, p[3], 4);
    Assert.Equal(prices, WarmWaterPlanner.WithOutsideEfficiency(prices, temps, 0)); // off
  }

  [Fact]
  public void OutsideEfficiency_WarmAfternoon_HeatsEarlierThanWithout()
  {
    // Flat price, 15 °C until 15:00, then 0 °C: without the efficiency the run ends right before
    // 18:00; with it the warm afternoon is cheaper than the extra standby loss.
    var request = Request(38, _ => 0.30f, EveningWindow);
    var temps = request.Slots.Select(s => (double?)(s.Hour < 15 ? 15 : 0)).ToList();
    var withEff = request with { PricePerKwh = WarmWaterPlanner.WithOutsideEfficiency([.. request.PricePerKwh], temps, new WarmWaterConfig().EfficiencyChangePerK) };

    var start = WarmWaterPlanner.Plan(request).Runs[0].Start;
    var startEff = WarmWaterPlanner.Plan(withEff).Runs[0].Start;
    Assert.True(startEff < start, $"with efficiency {startEff:HH:mm}, without {start:HH:mm}");
    Assert.True(startEff.Hour < 15, $"{startEff:HH:mm}");
    AssertWindowMet(WarmWaterPlanner.Plan(withEff), EveningWindow[0]);
  }

  [Fact]
  public void OutsideEfficiency_TheDefault_MatchesTheMeasuredWarmWaterCop()
  {
    // 61 warm-water runs (DataLogger, 2026-10-24…12-07): COP 2.6 at −5 °C, 3.5 at +10 °C — a kWh of heat at −5 °C costs
    // 3.5 / 2.6 = 1.35× the electricity of one at +10 °C. The weighting must give that within 5 % (0.03 gave 1.58).
    double k = new WarmWaterConfig().EfficiencyChangePerK;
    var p = WarmWaterPlanner.WithOutsideEfficiency([1f, 1f], [-5, 10], k);
    Assert.InRange(p[0] / p[1], 1.35 * 0.95, 1.35 * 1.05);
  }
}
