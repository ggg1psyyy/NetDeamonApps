using NetDeamon.apps;
using NetDeamon.apps.PVControl;
using NetDeamon.apps.PVControl.Optimizer;
using NetDeamon.apps.PVControl.Simulator;
using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace NetDeamonApps.Tests;

/// <summary>
/// A deviation from normal must save at least <see cref="DpOptions.DeviationEurPerKwh"/> per kWh it moves (the user,
/// 2026-11-09). Live that evening: 21:00 at 0.506, 22:00 at 0.480, 23:00 at 0.415 (one hour, charged at full power),
/// 00:00–06:00 at 0.461 and an expensive day after (0.60–0.70): the battery is filled anyway, its last kWh bought at
/// 0.461 — worth 0.461 / 0.95² = 0.511 delivered. A hold at 21:00 saved 0.5 ct/kWh, at 22:00 3 ct/kWh.
/// </summary>
public class DpDeviationTests
{
  static readonly DateTime Day = new(2026, 11, 9);

  static float Price(DateTime t) => (t - Day).TotalHours switch
  {
    < 21 => 0.57f, < 22 => 0.506f, < 23 => 0.480f, < 24 => 0.415f, < 30 => 0.461f, < 45 => 0.65f, _ => 0.45f,
  };

  internal static SimulationInput Input()
  {
    var prices = new List<PriceTableEntry>();
    var export = new List<PriceTableEntry>();
    var load = new Dictionary<DateTime, int>();
    var pv = new Dictionary<DateTime, int>();
    for (var t = Day.AddDays(-1); t < Day.AddDays(3); t = t.AddMinutes(15))
    {
      prices.Add(new PriceTableEntry(t, t.AddMinutes(15), Price(t)));
      export.Add(new PriceTableEntry(t, t.AddMinutes(15), Price(t) / 2));
      load[t] = 150;   // 600 W
      pv[t] = 0;       // a dull November day
    }
    return new SimulationInput
    {
      StartTime = Day.AddHours(21), StartSocPercent = 31, BatteryCapacityWh = 11_520,
      AbsoluteMinSocPercent = 12, PreferredMinSocPercent = 20, EnforcePreferredSoc = false,
      MaxChargePowerAmps = 30, InverterEfficiency = 0.95f, ImportPrices = prices, ExportPrices = export,
      LoadPredictionWh = load, PVPredictionWh = pv, ExtraLoads = [],
      EnableCheapForceCharge = false, OpportunisticDischarge = false, ForceChargeMaxPrice = 0.35f,
      ForceChargeTargetSocPercent = 95, CurrentMode = new InverterState(InverterModes.normal),
    };
  }

  static string Show(DpPlan p) => string.Join(", ", p.Slots.Take(16).Select(s => $"{s.Time:HH:mm} {s.Mode} {s.SocPct}% {s.BatteryValue}"));

  static InverterModes[] Hour(DpPlan p, int hour) => p.Slots.Where(s => s.Time.Date == Day && s.Time.Hour == hour).Select(s => s.Mode).ToArray();

  [Fact]
  public void HoldSavingUnderOneCentPerKwh_StaysNormal_ClearSavingStillHolds()
  {
    var plan = BatteryDpPlanner.Plan(Input(), new DpOptions());
    Assert.True(Hour(plan, 21).All(m => m == InverterModes.normal), Show(plan));
    Assert.True(Hour(plan, 22).All(m => m == InverterModes.grid_only), Show(plan));
  }

  [Fact]
  public void WithoutTheRule_TheHalfCentHoldIsTaken()
  {
    var plan = BatteryDpPlanner.Plan(Input(), new DpOptions(DeviationEurPerKwh: 0));
    // 21:00 itself stays normal by the running mode's hysteresis (KeepModeEur); the rest of the hour holds
    Assert.True(Hour(plan, 21).Skip(1).All(m => m == InverterModes.grid_only), Show(plan));
  }

  [Theory]
  // the action's charge, discharge; normal's charge, discharge (Wh) → € at 1 ct/kWh
  [InlineData(0, 0, 0, 600, 0.006f)]       // a hold: the 600 Wh normal took from the battery bought from the grid
  [InlineData(1800, 0, 0, 150, 0.0015f)]   // a grid charge: only the house's draw it holds, not what it stores
  [InlineData(0, 0, 500, 0, 0.005f)]       // feed-in first: the surplus exported instead of stored
  [InlineData(0, 600, 0, 600, 0f)]         // normal itself (or grid_only where a load holds the battery anyway)
  public void Deviation_IsWhatTheBatteryDoesntDeliverOrStore(int ch, int dis, int normalCh, int normalDis, float eur)
  {
    Assert.Equal(eur, BatteryDpPlanner.DeviationEur(new DpOptions(), ch, dis, (normalCh, normalDis, 0, 0)), 5);
  }
}

/// <summary>
/// <see cref="DpOptions.PruneEqualCharges"/>: a charge target only caps the quarter's charge, so above the first target the
/// quarter's limit caps, every target has the same flows (and loses the tie to the lower one) — skipping them gives the
/// same plan. Checked on live snapshots (all 13 of Data/ were identical quarter by quarter, 3–4× faster, 2026-11-09).
/// </summary>
public class DpPruneEqualChargesTests
{
  [Theory]
  [InlineData("forecast_snapshot_2026-11-02_0600.json.gz")]   // night charge, morning, a sunny day
  [InlineData("forecast_snapshot_2026-11-07_1100.json.gz")]   // midday charges near-tied (the charge start cost)
  [InlineData("forecast_snapshot_2026-11-07_2300.json.gz")]   // night at a low SoC
  public void Pruned_GivesTheSamePlan(string snapshot)
  {
    var input = ForecastSnapshot.FromBytes(System.IO.File.ReadAllBytes(
      System.IO.Path.Combine(AppContext.BaseDirectory, "Data", snapshot))).ToInput();
    var full = BatteryDpPlanner.Plan(input, new DpOptions(PruneEqualCharges: false));
    var pruned = BatteryDpPlanner.Plan(input, new DpOptions());
    Assert.Equal(full.Cost, pruned.Cost);
    Assert.Equal(full.EndSocPct, pruned.EndSocPct);
    Assert.Equal(full.Slots, pruned.Slots);
  }
}

/// <summary>
/// <see cref="DpOptions.KeepModeEur"/>: live 2026-11-10 21:13–21:25 the DP switched grid_only ↔ normal four times. Hold vs
/// normal was worth under 0.8 ct for the whole night, and its sign changed with the minute and 1 % of SoC as an extra
/// 22:45 charge quarter came and went (the 23:00 hour at the import cap, the armed top-up's goal binding). Replayed from
/// the stored snapshots: at 1 ct the running mode stays in every minute; at 0.1 ct it didn't.
/// </summary>
public class DpKeepModeTests
{
  static ForecastSnapshot Snap(string name) => ForecastSnapshot.FromBytes(System.IO.File.ReadAllBytes(
    System.IO.Path.Combine(AppContext.BaseDirectory, "Data", name)));

  [Theory]
  [InlineData("forecast_snapshot_2026-11-10_2100.json.gz", 46)]
  [InlineData("forecast_snapshot_2026-11-10_2100.json.gz", 47)]
  [InlineData("forecast_snapshot_2026-11-10_2130.json.gz", 42)]
  [InlineData("forecast_snapshot_2026-11-10_2130.json.gz", 43)]
  public void NearTiedHold_TheRunningModeStaysEveryMinute(string snapshot, int soc)
  {
    var snap = Snap(snapshot);
    foreach (int minute in new[] { 0, 3, 5, 8, 9, 10, 12, 14 })
      foreach (var running in new[] { InverterModes.normal, InverterModes.grid_only })
      {
        var input = (snap with { StartTime = snap.StartTime.AddMinutes(minute), StartSocPercent = soc, CurrentMode = running }).ToInput();
        Assert.True(BatteryDpPlanner.Plan(input, new DpOptions()).Slots[0].Mode == running, $"+{minute} min, {soc} %, running {running}");
      }
  }

  [Fact]
  public void AtATenthOfACent_ItSwitched()
  {
    // 21:05 at 46 %: the hold 0.2 ct cheaper for the night — normal running, grid_only chosen without the hysteresis
    // (live at 0.1 ct; since the floor is judged exactly — 2026-11-15 — the current quarter's gap is under 0.1 ct).
    var snap = Snap("forecast_snapshot_2026-11-10_2100.json.gz");
    var input = (snap with { StartTime = snap.StartTime.AddMinutes(5), StartSocPercent = 46, CurrentMode = InverterModes.normal }).ToInput();
    Assert.Equal(InverterModes.grid_only, BatteryDpPlanner.Plan(input, new DpOptions(KeepModeEur: 0)).Slots[0].Mode);
    Assert.Equal(InverterModes.normal, BatteryDpPlanner.Plan(input, new DpOptions()).Slots[0].Mode);
  }

  // ── Feed-in first at PV ≈ load (live 2027-01-01 10:45: export 17.8 ct, import 26.5 ct fixed, 30 Wh surplus) ──────

  /// <summary>The snapshot at a time of its day, with a mode running.</summary>
  static SimulationInput NewYear(int hour, int minute, InverterModes running)
  {
    var snap = Snap("forecast_snapshot_2027-01-01_1045.json.gz");
    return (snap with { StartTime = snap.StartTime.Date.AddHours(hour).AddMinutes(minute), CurrentMode = running }).ToInput();
  }

  /// <summary>Storing was worth 24 ct/kWh, feeding in 17.8: the running feed-in stayed because one quarter's surplus is worth under 1 ct.
  /// (From 10:57 on the 6 Wh left are 0.03 ct, within the Wh's tie.)</summary>
  [Fact]
  public void FeedInRunning_GivesWayOnceStoringIsCheaper()
  {
    foreach (var running in new[] { InverterModes.feedin_priority, InverterModes.normal, InverterModes.grid_only })
      foreach (int minute in new[] { 45, 48, 51, 54 })
        Assert.True(BatteryDpPlanner.Plan(NewYear(10, minute, running), new DpOptions()).Slots[0].Mode == InverterModes.normal, $"10:{minute}, running {running}");
  }

  /// <summary>10:30–10:45 had 2 Wh of surplus: 1 Wh charged stores 0 (rounded down), so feed-in "won" by that Wh's export.</summary>
  [Fact]
  public void FeedIn_NotChosenForTheRoundingOfAWh()
  {
    for (int minute = 30; minute < 45; minute++)
      Assert.True(BatteryDpPlanner.Plan(NewYear(10, minute, InverterModes.grid_only), new DpOptions()).Slots[0].Mode != InverterModes.feedin_priority, $"10:{minute}");
  }

  /// <summary>Where it pays (export dearer now than a kWh is worth later) feed-in is still chosen, and stays.</summary>
  [Theory]
  [InlineData(InverterModes.normal)]
  [InlineData(InverterModes.feedin_priority)]
  public void FeedIn_StillChosenWhereItPays(InverterModes running)
  {
    Assert.Equal(InverterModes.feedin_priority, BatteryDpPlanner.Plan(ExportUntil1130(NewYear(11, 0, running), 0.45f), new DpOptions()).Slots[0].Mode);
  }

  /// <summary>The export at a price until 11:30, then as it was.</summary>
  static SimulationInput ExportUntil1130(SimulationInput live, float price) => live.WithPrices(live.ImportPrices,
    new PriceList(live.ExportPrices.Select(p => new PriceTableEntry(p.StartTime, p.EndTime, p.StartTime < live.StartTime.Date.AddHours(11.5) ? price : p.Price)).ToList()),
    live.PublishedPricesUntil);

  /// <summary>A feed-in that pays little (2-3 ct/kWh, 0.3 ct a quarter) stays to the quarter's end: its last Wh are worth less than the rounding's tie.</summary>
  [Fact]
  public void FeedInRunning_ThatPaysALittle_StaysThroughTheQuarter()
  {
    foreach (int minute in new[] { 0, 3, 6, 9, 12, 13, 14, 15 })
      Assert.True(BatteryDpPlanner.Plan(ExportUntil1130(NewYear(11, minute, InverterModes.feedin_priority), 0.275f), new DpOptions()).Slots[0].Mode
        == InverterModes.feedin_priority, $"11:{minute}");
  }
}
