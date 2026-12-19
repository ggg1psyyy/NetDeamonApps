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
/// select.pv_control_planner (<see cref="DpSteering"/>): the DP plan as the steering plan — its slots feed the same command
/// chain as the greedy simulation's (current quarter, next grid charge) — and the fallback to the greedy plan when the
/// DP plan is missing or stale. The cycle itself (HouseEnergy.ProposedState, publishing) needs HA.
/// The DP's run on a replan request (<c>HouseEnergy.ReplanRequested</c> → <c>DpShadow.RequestRun</c>) isn't tested here:
/// HouseEnergy reads the live configuration in its constructor.
/// </summary>
public class DpSteeringTests : TestBase
{
  static readonly DateTime Day = new(2026, 10, 30);

  static SimulationInput Input()
  {
    var prices = new List<PriceTableEntry>();
    var load = new Dictionary<DateTime, int>();
    var pv = new Dictionary<DateTime, int>();
    for (var t = Day.AddDays(-1); t < Day.AddDays(3); t = t.AddMinutes(15))
    {
      prices.Add(new PriceTableEntry(t, t.AddMinutes(15), t.Hour is 23 or < 5 ? 0.39f : 0.46f));
      load[t] = 100;
      pv[t] = t.Hour >= 10 && t.Hour < 15 ? 240 : 0;
    }
    return new SimulationInput
    {
      StartTime = Day.AddHours(22), StartSocPercent = 29, BatteryCapacityWh = 11_520,
      AbsoluteMinSocPercent = 12, PreferredMinSocPercent = 20, EnforcePreferredSoc = false,
      MaxChargePowerAmps = 30, InverterEfficiency = 0.95f, ImportPrices = prices,
      ExportPrices = prices.Select(p => new PriceTableEntry(p.StartTime, p.EndTime, p.Price / 2)).ToList(),
      LoadPredictionWh = load, PVPredictionWh = pv, ExtraLoads = [],
      EnableCheapForceCharge = false, OpportunisticDischarge = false, ForceChargeMaxPrice = 0.35f,
      ForceChargeTargetSocPercent = 95, CurrentMode = new InverterState(InverterModes.normal),
    };
  }

  [Fact]
  public void ToTimeline_TheDpsModesPathsAndFlows_WithTheQuartersPvAndLoad()
  {
    var input = Input();
    var greedy = EnergySimulator.Simulate(input);
    var dp = BatteryDpPlanner.Plan(input);
    var timeline = DpSteering.ToTimeline(dp, greedy);
    Assert.Equal(dp.Slots.Count, timeline.Count);
    for (int i = 0; i < timeline.Count; i++)
    {
      var (t, d, g) = (timeline[i], dp.Slots[i], greedy.Slots[i]);
      Assert.Equal(d.Time, t.Time);
      Assert.Equal(d.SocPct, t.SoC);
      Assert.Equal(d.Mode, t.State.Mode);
      Assert.Equal(d.Bulk, t.State.Bulk);
      Assert.Equal(DpSteering.ReasonOf(dp, dp.Slots.ToList().IndexOf(d), input, greedy.Slots.ToDictionary(x => x.Time)), t.State.ModeReason);
      Assert.Equal(d.Mode == InverterModes.normal, t.State.ModeReason == ForceChargeReasons.None);
      Assert.Equal((d.GridImportWh, d.GridExportWh, d.BatteryChargeWh, d.BatteryDischargeWh), (t.GridImportWh, t.GridExportWh, t.BatteryChargeWh, t.BatteryDischargeWh));
      Assert.Equal((g.PVWh, g.LoadWh, g.State.ExportAllowed), (t.PVWh, t.LoadWh, t.State.ExportAllowed));
    }
  }

  [Fact]
  public void FlagsFor_ExportOffForEveryMode_ChargingOffOnlyInTheGreedysOwnMode()
  {
    // Review 2026-12-18: a DP hold took the greedy normal's "charging off" (room for negative prices) and curtailed the
    // PV surplus its plan stored.
    var greedyNormal = new InverterState(InverterModes.normal, ForceChargeReasons.RoomForNegativeExport, batteryChargeEnable: false, exportAllowed: false);
    Assert.Equal((true, false), DpSteering.FlagsFor(InverterModes.grid_only, greedyNormal));
    Assert.Equal((false, false), DpSteering.FlagsFor(InverterModes.normal, greedyNormal));
    Assert.Equal((true, true), DpSteering.FlagsFor(InverterModes.normal, null));
  }

  [Fact]
  public void NextCharge_FromTheDpTimeline_IsTheDpsCharge()
  {
    // The command chain's next grid charge (InverterCommand.NextCharge) on the DP timeline: the DP's first charge block.
    var input = Input();
    var greedy = EnergySimulator.Simulate(input);
    var dp = BatteryDpPlanner.Plan(input);
    var block = DpShadow.Charges(input, dp.Slots.Select(s => (s.Time, s.Mode == InverterModes.force_charge, s.GridImportWh)))[0];
    var next = InverterCommand.NextCharge(DpSteering.ToTimeline(dp, greedy), input.StartTime, input.BatteryCapacityWh);
    Assert.NotNull(next);
    Assert.Equal(block.Start, next!.Value.Start);
    Assert.Equal(block.End, next.Value.End);
    Assert.Equal(DpSteering.ToTimeline(dp, greedy).First(s => s.Time == block.Start).State.ModeReason, next.Value.Reason);
  }

  [Fact]
  public void Choose_GreedySelected_GreedySteers()
  {
    var input = Input();
    var (timeline, effective, stale) = DpSteering.Choose(Planner.greedy, BatteryDpPlanner.Plan(input), Day.AddHours(22), Day.AddHours(22), EnergySimulator.Simulate(input));
    Assert.Null(timeline);
    Assert.Equal(Planner.greedy, effective);
    Assert.False(stale);
  }

  [Fact]
  public void SoCTimeline_ThePlanThatSteers_PastQuartersFromTheHistory()
  {
    // Review 2026-12-18 (F8; the user: the DP has precedence): the predicted-SoC sensor showed the greedy plan's SoC
    // next to the DP's charge. Now from the steering timeline — the DP's quarters while it steers. Where the plans come
    // from (HouseEnergy.SteeringTimeline, the cycle) reads live HA: not unit tested.
    var now = Day.AddHours(22).AddMinutes(5);
    var steering = Timeline(Day.AddHours(22), InverterModes.grid_only, InverterModes.force_charge)
      .Select((s, i) => s with { SoC = 30 + 10 * i }).ToList();
    var actual = new Dictionary<DateTime, int> { [Day.AddHours(21).AddMinutes(45)] = 28 };
    var previous = new Dictionary<DateTime, int> { [Day.AddHours(21).AddMinutes(30)] = 27, [Day.AddHours(22)] = 99 };
    var soc = HouseEnergy.SoCTimeline(steering, actual, previous, now);
    Assert.Equal((30, 40), (soc[Day.AddHours(22)], soc[Day.AddHours(22).AddMinutes(15)]));   // the plan's, not the old 99
    Assert.Equal((28, 27), (soc[Day.AddHours(21).AddMinutes(45)], soc[Day.AddHours(21).AddMinutes(30)]));   // history, else the last prediction
    Assert.Equal(0, soc[Day.AddHours(20)]);
    // a DP plan from before midnight ends before the new tomorrow: the rest from the simulation, never 0 %
    var simulation = Timeline(Day.AddHours(22), InverterModes.normal, InverterModes.normal, InverterModes.normal);
    var covered = HouseEnergy.Covered(steering, simulation);
    Assert.Equal([30, 40, 22], covered.Select(s => s.SoC));
    Assert.Same(simulation, HouseEnergy.Covered([], simulation));
  }

  static List<SimulationSlot> Timeline(DateTime from, params InverterModes[] modes) =>
    modes.Select((m, i) => new SimulationSlot(from.AddMinutes(15 * i), 22, new InverterState(m), 0, 0, 0, 0, 0, 0, 0)).ToList();

  [Fact]
  public void KeepRunningUntilReplanned_APlanFromTheQuarterBefore_KeepsTheRunningModeInTheNewQuarter()
  {
    // Live 2026-11-22 13:30: the plan of 13:29 had 13:30 as a future quarter (feedin_priority at a near-tie, no keep-mode
    // hysteresis); the first cycle of 13:30 steered by it — 14 s of feedin_priority until the fresh plan said normal.
    var q = new DateTime(2026, 11, 22, 13, 30, 0);
    var plan = Timeline(q.AddMinutes(-15), InverterModes.normal, InverterModes.feedin_priority, InverterModes.normal);
    var running = new InverterState(InverterModes.normal);
    var kept = DpSteering.KeepRunningUntilReplanned(plan, q.AddMinutes(-15), q.AddSeconds(1), running);   // the plan's running quarter: 13:15
    Assert.Equal(InverterModes.normal, kept.Single(s => s.Time == q).State.Mode);
    Assert.Equal(InverterModes.feedin_priority, plan.Single(s => s.Time == q).State.Mode);   // the plan itself untouched
    // at most a minute into the quarter: a DP run that failed or is slow doesn't freeze the running mode
    Assert.Equal(InverterModes.normal, DpSteering.KeepRunningUntilReplanned(plan, q.AddMinutes(-15), q.AddSeconds(59), running).Single(s => s.Time == q).State.Mode);
    Assert.Same(plan, DpSteering.KeepRunningUntilReplanned(plan, q.AddMinutes(-15), q.AddSeconds(61), running));
    // a plan of this quarter steers as it is (the fresh plan's change follows once)
    Assert.Same(plan, DpSteering.KeepRunningUntilReplanned(plan, q, q.AddSeconds(15), running));
    // no running mode known (after a start): as it is
    Assert.Same(plan, DpSteering.KeepRunningUntilReplanned(plan, q.AddMinutes(-15), q.AddSeconds(1), null));
    // the running quarter already in the running mode: nothing to change
    Assert.Same(plan, DpSteering.KeepRunningUntilReplanned(plan, q.AddMinutes(-15), q.AddSeconds(1), new InverterState(InverterModes.feedin_priority)));
    // only the modes the hysteresis keeps: a planned charge starts at the boundary, a running charge ends as planned
    var charge = Timeline(q.AddMinutes(-15), InverterModes.normal, InverterModes.force_charge);
    Assert.Same(charge, DpSteering.KeepRunningUntilReplanned(charge, q.AddMinutes(-15), q.AddSeconds(1), running));
    Assert.Same(plan, DpSteering.KeepRunningUntilReplanned(plan, q.AddMinutes(-15), q.AddSeconds(1), new InverterState(InverterModes.force_charge)));
    // the DP is due at once while its plan is from an earlier quarter (not up to a minute later)
    var dp = new NetDeamon.apps.PVControl.Optimizer.DpPlan([new(q.AddMinutes(-15), 22, InverterModes.normal, false, 0, 0, 0, 0, 0)], new(0, 0, 0, 0), 22, null!, 0);
    Assert.True(NetDeamon.apps.PVControl.Optimizer.DpShadow.PlanFromAnEarlierQuarter(dp, q.AddSeconds(1)));
    Assert.False(NetDeamon.apps.PVControl.Optimizer.DpShadow.PlanFromAnEarlierQuarter(dp, q.AddSeconds(-1)));
  }

  [Fact]
  public void Choose_APlanFromTheQuarterBefore_TheRunningModeStaysInTheNewQuarter()
  {
    var input = Input();
    var plan = BatteryDpPlanner.Plan(input);
    var greedy = EnergySimulator.Simulate(input);
    var next = Day.AddHours(22).AddMinutes(15);   // the quarter after the plan's
    var planned = DpSteering.ToTimeline(plan, greedy).First(s => s.Time == next).State.Mode;
    var other = planned == InverterModes.normal ? InverterModes.grid_only : InverterModes.normal;
    var (timeline, effective, _) = DpSteering.Choose(Planner.dp, plan, next.AddSeconds(1), next.AddSeconds(2), greedy, new InverterState(other));   // computed after the boundary, planned before it
    Assert.Equal(Planner.dp, effective);
    Assert.Equal(other, timeline!.First(s => s.Time == next).State.Mode);
  }

  [Fact]
  public void Choose_DpSelectedAndFresh_DpSteers()
  {
    var input = Input();
    var (timeline, effective, stale) = DpSteering.Choose(Planner.dp, BatteryDpPlanner.Plan(input), Day.AddHours(22), Day.AddHours(22).AddMinutes(9), EnergySimulator.Simulate(input));
    Assert.NotNull(timeline);
    Assert.Equal(Planner.dp, effective);
    Assert.False(stale);
  }

  [Theory]
  [InlineData(11)]   // older than DpSteering.MaxPlanAge
  [InlineData(-1)]   // no plan yet
  public void Choose_DpSelectedButStaleOrMissing_GreedySteers(int ageMinutes)
  {
    var input = Input();
    var plan = ageMinutes < 0 ? null : BatteryDpPlanner.Plan(input);
    var (timeline, effective, stale) = DpSteering.Choose(Planner.dp, plan, plan is null ? null : Day.AddHours(22),
      Day.AddHours(22).AddMinutes(Math.Max(0, ageMinutes)), EnergySimulator.Simulate(input));
    Assert.Null(timeline);
    Assert.Equal(Planner.greedy, effective);
    Assert.True(stale);
  }

  [Fact]
  public void WaitsForFirstPlan_OnlyDpSelectedWithoutPlan_OncePerStart()
  {
    var plan = BatteryDpPlanner.Plan(Input());
    // After a restart with the DP selected: the first cycle computes the DP plan before choosing (no greedy cycle first).
    Assert.True(DpSteering.WaitsForFirstPlan(Planner.dp, null, waitedBefore: false));
    // Once only: a failed first run doesn't hold up every cycle — the greedy plan steers as for a stale plan.
    Assert.False(DpSteering.WaitsForFirstPlan(Planner.dp, null, waitedBefore: true));
    Assert.False(DpSteering.WaitsForFirstPlan(Planner.dp, plan, waitedBefore: false));
    Assert.False(DpSteering.WaitsForFirstPlan(Planner.greedy, null, waitedBefore: false));
  }

  [Fact]
  public void DpPlannerHealth_OnlyWhenSelectedAndStale()
  {
    Assert.Empty(HealthChecks.DpPlanner(dpSelected: false, stale: false));
    Assert.Empty(HealthChecks.DpPlanner(dpSelected: true, stale: false));
    Assert.Equal(HealthLevel.degraded, Assert.Single(HealthChecks.DpPlanner(dpSelected: true, stale: true)).Level);
  }

  [Fact]
  public async Task TheDpPlansFromTheModeItSteers_NotTheGreedyPlans()
  {
    // Live 2026-11-07 23:00 (23 %): the greedy plan "normal" all night — its running mode was the DP's input — while
    // the DP held. The keep-mode hysteresis kept "normal", the mode that wasn't running: the hold dropped at 23:13:30,
    // and so in every quarter. From the mode it steers the hold runs the quarter out.
    static ForecastSnapshot Snap(string name) => ForecastSnapshot.FromBytes(System.IO.File.ReadAllBytes(
      System.IO.Path.Combine(AppContext.BaseDirectory, "Data", name)));
    var o = new DpOptions(BandPenaltyPerPctQuarter: 0.0005f, ChargeStartEur: 0.01f, DeviationEurPerKwh: 0);   // the live settings then
    var late = (Snap("forecast_snapshot_2026-11-07_2300.json.gz") with
      { StartTime = new DateTime(2026, 11, 7, 23, 13, 30), CurrentMode = InverterModes.normal }).ToInput();
    var held = new InverterState(InverterModes.grid_only, ForceChargeReasons.AbsoluteMinimum);
    Assert.Equal(InverterModes.normal, BatteryDpPlanner.Plan(late, o).Slots[0].Mode);   // on the greedy plan's mode
    var steered = DpSteering.RunningInput(late, held);
    Assert.Equal(InverterModes.grid_only, BatteryDpPlanner.Plan(steered, o).Slots[0].Mode);
    Assert.Equal(held, steered.CurrentMode);
    Assert.Equal((late.StartTime, late.StartSocPercent, late.LoadPredictionWh), (steered.StartTime, steered.StartSocPercent, steered.LoadPredictionWh));
    Assert.Same(late, DpSteering.RunningInput(late, null));   // nothing steered yet (after a start): the greedy plan's

    // The shadow plans — and stores the snapshot — on it.
    var db = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dpsteer-" + Guid.NewGuid().ToString("N") + ".db");
    try
    {
      var shadow = new DpShadow(new DpShadowConfig { IntervalMinutes = 5, BandPenaltyPerPctQuarter = 0.0005f, ChargeStartEur = 0.01f, DeviationEurPerKwh = 0 }, db);
      await shadow.RunAsync(EnergySimulator.Simulate(late), late.StartTime, held);
      Assert.Equal(InverterModes.grid_only, shadow.LastPlan!.Slots[0].Mode);
    }
    finally
    {
      Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
      if (System.IO.File.Exists(db)) System.IO.File.Delete(db);
    }

    // A running charge keeps its path from the mode it runs in, not the greedy plan's (2026-11-08 10:05: greedy "normal").
    var charging = (Snap("forecast_snapshot_2026-11-08_1000.json.gz") with
      { StartTime = new DateTime(2026, 11, 8, 10, 5, 0), CurrentMode = InverterModes.normal }).ToInput();
    var bulk = new InverterState(InverterModes.force_charge, ForceChargeReasons.AbsoluteMinimum) { Bulk = true };
    var plan = BatteryDpPlanner.Plan(DpSteering.RunningInput(charging, bulk), o);
    Assert.Equal(InverterModes.force_charge, plan.Slots[0].Mode);
    Assert.True(DpSteering.ToTimeline(plan, EnergySimulator.Simulate(charging), bulk)[0].State.Bulk);
  }

  [Fact]
  public async Task Shadow_RunsEveryMinuteWhileSteering()
  {
    var db = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dpsteer-" + Guid.NewGuid().ToString("N") + ".db");
    try
    {
      var shadow = new DpShadow(new DpShadowConfig { IntervalMinutes = 5 }, db);
      await shadow.RunAsync(EnergySimulator.Simulate(Input()), Day.AddHours(22));
      Assert.True(shadow.Due(Day.AddHours(22).AddMinutes(2), steering: true));    // every minute while it steers
      Assert.False(shadow.Due(Day.AddHours(22).AddMinutes(2), steering: false));  // every 5 as a shadow
    }
    finally
    {
      Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
      if (System.IO.File.Exists(db)) System.IO.File.Delete(db);
    }
  }

  [Fact]
  public void Reasons_TonightsPlan()
  {
    // Live 2026-10-31 19:45 (the stored planning situation, the DP steering from ~20:15): each charge and hold gets
    // the reason it has in the plan — not "DpPlan".
    var bytes = System.IO.File.ReadAllBytes(System.IO.Path.Combine(AppContext.BaseDirectory, "Data", "forecast_snapshot_2026-10-31_1945.json.gz"));
    var input = ForecastSnapshot.FromBytes(bytes).ToInput();
    var greedy = EnergySimulator.Simulate(input);
    var timeline = DpSteering.ToTimeline(BatteryDpPlanner.Plan(input), greedy);
    // 21:00 at 13 %: without the charge the evening runs under the absolute minimum before 23:00
    Assert.Equal(ForceChargeReasons.AbsoluteMinimum, timeline.Single(s => s.Time == new DateTime(2026, 10, 31, 21, 0, 0)).State.ModeReason);
    // the night: the battery held while the EV runs from the grid
    Assert.Equal(ForceChargeReasons.LoadFromGrid, timeline.Single(s => s.Time == new DateTime(2026, 11, 1, 1, 0, 0)).State.ModeReason);
    // 04:45: nothing near a minimum afterwards — the night's 0.396 beats the evening's 0.44 even after the round trip
    Assert.Equal(ForceChargeReasons.CheaperThanLater, timeline.Single(s => s.Time == new DateTime(2026, 11, 1, 4, 45, 0)).State.ModeReason);
    Assert.DoesNotContain(timeline, s => s.State.ModeReason == ForceChargeReasons.DpPlan);
    Assert.All(timeline, s => Assert.Equal(s.State.Mode == InverterModes.normal, s.State.ModeReason == ForceChargeReasons.None));
  }

  [Fact]
  public void BlockPaths_OneBlockOnePath_ARunningChargeKeepsItsPath()
  {
    // The DP may alternate bulk and VPP within a charge (2026-11-02 12:15: B, VPP, B, VPP); every switch between Manual
    // Mode and VPP writes EEPROM. A block runs bulk throughout where VPP (1000 Wh per quarter here) can't deliver its
    // planned charge by more than the tolerance (115 Wh here), else VPP — also where the DP tipped a quarter to bulk for a few Wh (2026-10-31 04:45: 1213 Wh vs
    // VPP 1196); a charge running now keeps its path for its block.
    var t0 = Day.AddHours(23);
    DpSlot S(int q, InverterModes m, bool bulk, int ch) => new(t0.AddMinutes(15 * q), 30, m, bulk, 0, 0, 0, ch, 0);
    int Vpp(DpSlot s) => 1000;
    float Price(DateTime t) => (float)(t - t0).TotalMinutes;   // every quarter its own price: no room next to a block
    var slots = new List<DpSlot>
    {
      S(0, InverterModes.force_charge, true, 1800), S(1, InverterModes.force_charge, false, 900), S(2, InverterModes.force_charge, true, 1800),
      S(3, InverterModes.grid_only, false, 0),
      S(4, InverterModes.force_charge, false, 900), S(5, InverterModes.force_charge, false, 900),
      S(6, InverterModes.normal, false, 0),
      S(7, InverterModes.force_charge, true, 1017),   // bulk for 17 Wh: VPP is enough
    };
    Assert.Equal([true, true, true, false, false, false, false, false],
      DpSteering.BlockPaths(slots, new InverterState(InverterModes.normal), Vpp, 115, Price));
    // the first block is the running charge, on VPP: it stays VPP
    Assert.Equal([false, false, false, false, false, false, false, false],
      DpSteering.BlockPaths(slots, new InverterState(InverterModes.force_charge) { Bulk = false }, Vpp, 115, Price));
    // a running bulk charge stays bulk although the DP planned VPP for its block
    Assert.Equal([true, true],
      DpSteering.BlockPaths([S(0, InverterModes.force_charge, false, 500), S(1, InverterModes.force_charge, false, 500)],
        new InverterState(InverterModes.force_charge) { Bulk = true }, Vpp, 115, Price));
  }

  [Fact]
  public void BlockPaths_VppMayUseTheRestOfThePriceSlot()
  {
    // 2026-10-31 night: 03:00 bulk 1455 Wh + 03:15 VPP 1179 Wh against VPP 1296 + 1179 — short by 159 Wh, but 03:30 and
    // 03:45 cost the same 0.396 and are free: VPP is enough within the price slot (the next replan charges there).
    var t0 = Day.AddHours(3);
    DpSlot S(int q, InverterModes m, bool bulk, int ch) => new(t0.AddMinutes(15 * q), 20, m, bulk, 0, 0, 0, ch, 0);
    var slots = new List<DpSlot> { S(0, InverterModes.force_charge, true, 1455), S(1, InverterModes.force_charge, false, 1179),
      S(2, InverterModes.grid_only, false, 0), S(3, InverterModes.grid_only, false, 0), S(4, InverterModes.normal, false, 0) };
    int Vpp(DpSlot s) => 1240;
    Assert.Equal([false, false, false, false, false],
      DpSteering.BlockPaths(slots, new InverterState(InverterModes.normal), Vpp, 115, t => t.Hour == 3 ? 0.396f : 0.45f));
    // the hour after is dearer: no room there, VPP falls short — bulk
    Assert.Equal([true, true, false, false, false],
      DpSteering.BlockPaths(slots, new InverterState(InverterModes.normal), Vpp, 115, t => t < t0.AddMinutes(30) ? 0.396f : 0.45f));
  }
}

