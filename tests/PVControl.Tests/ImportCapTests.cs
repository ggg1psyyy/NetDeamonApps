using NetDeamon.apps;
using NetDeamon.apps.PVControl;
using NetDeamon.apps.PVControl.ImportCap;
using Xunit;

namespace NetDeamonApps.Tests;

/// <summary>
/// Import cap (SNE-G-V from 2027: the network power price counts the month's highest 15-min import):
/// the import counters in priority order, the running quarter, the month's peak and the live guard.
/// Reading HA and publishing the limit in PVControl aren't unit tested.
/// </summary>
public class ImportCapTests
{
  [Fact]
  public void Guard_AReadingMissing_Bridged_ThenBlind_LoadsPaused()
  {
    // Review 2026-12-18: a missing house load or grid reading read as 0 W gave the battery the most room and never paused
    // the EV — exactly when the guard couldn't see. Now: bridged for ReadingHold, then the loads paused, the battery as last.
    Assert.Null(ImportCapGuard.MissingReadings(("grid", -2000), ("house load", 900), ("PV", 0)));
    Assert.Equal("house load, PV", ImportCapGuard.MissingReadings(("grid", -2000), ("house load", null), ("PV", null)));
    var r = new HeldReading<int>(ImportCapGuard.ReadingHold);
    var t = new DateTime(2026, 12, 18, 12, 0, 0);
    r.Update(t, 900);
    r.Update(t.AddSeconds(72), null);                       // the longest dropout in 14 days: still bridged
    Assert.False(r.IsStale(t.AddSeconds(72)));
    Assert.True(r.IsStale(t.AddMinutes(3)));
    var last = new GuardDecision(8, false, 100, 9000, 9.7, "no limit needed", ShaveLimitW: 4000, ShaveNeedW: 1500, NetDemandW: 9500);
    var blind = ImportCapGuard.Blind(last, "house load", 30);
    Assert.Equal((8d, true, 9000), (blind.ChargeLimitA, blind.PauseExtraLoads, blind.AllowedW));
    Assert.Equal((0, int.MaxValue, 0), (blind.ShaveNeedW, blind.ShaveLimitW, blind.NetDemandW));   // no shave from an old picture
    Assert.Contains("house load unavailable", blind.Reason);
    var first = ImportCapGuard.Blind(default, "grid", 30);   // no decision yet: no battery limit, loads paused
    Assert.Equal((30d, true), (first.ChargeLimitA, first.PauseExtraLoads));
    // A pause restored after a restart is a decision without a limit (Unlimited(…, pause: true)): blind on top of it the
    // battery keeps its current. `default with { pause }` (review rerun 2026-12-18) had a reason, so Blind kept its 0 A.
    var restored = ImportCapGuard.Blind(ImportCapGuard.Unlimited(30, "paused before the restart", pause: true), "grid", 30);
    Assert.Equal((30d, true), (restored.ChargeLimitA, restored.PauseExtraLoads));
    Assert.Equal(0d, ImportCapGuard.Blind(default(GuardDecision) with { PauseExtraLoads = true, Reason = "x" }, "grid", 30).ChargeLimitA);
  }

  static readonly DateTime T0 = new(2026, 10, 25, 9, 30, 0);

  // ── PriorityCounter ──────────────────────────────────────────────────────────────────

  [Fact]
  public void Counter_FirstSourceUsedWhileItWorks()
  {
    var c = new PriorityCounter(2);
    c.Update([8847.0, 7884.0]);
    c.Update([8847.5, 7884.4]);
    Assert.Equal(0, c.ActiveIndex);
    Assert.Equal(8847.5, c.ActiveValue);
  }

  [Fact]
  public void Counter_FirstUnavailable_FallbackUntilItIsBack()
  {
    var c = new PriorityCounter(2);
    c.Update([8847.0, 7884.0]);
    c.Update([null, 7884.4]);
    Assert.Equal(1, c.ActiveIndex);
    c.Update([8847.6, 7884.6]);
    Assert.Equal(0, c.ActiveIndex);
  }

  [Fact]
  public void Counter_NotChangingWithoutImport_IsNoFailure()
  {
    var c = new PriorityCounter(2);
    c.Update([8847.0, 7884.0]);
    c.Update([8847.0, 7884.0]);
    c.Update([8847.0, 7884.1]); // the inverter's 0.1-kWh step alone
    Assert.Equal(0, c.ActiveIndex);
  }

  [Fact]
  public void Counter_FrozenWhileTheNextCounts_Fails()
  {
    var c = new PriorityCounter(2);
    c.Update([8847.0, 7884.0]);
    c.Update([8847.0, 7884.3]); // wM-Bus telegrams stopped, the inverter counts on
    Assert.True(c.Failed(0));
    Assert.Equal(1, c.ActiveIndex);
  }

  [Fact]
  public void Counter_IncreaseFromEachSourcesOwnStart()
  {
    var c = new PriorityCounter(2);
    c.Update([8847.0, 7884.0]);
    var start = c.Snapshot();
    c.Update([null, 7884.6]);
    Assert.Equal(0.6, c.IncreaseSince(start)!.Value, 3); // not 8847 − 7884
  }

  [Fact]
  public void Counter_SnapshotFromStoredTotal_BelongsToTheCounterItFits()
  {
    var c = new PriorityCounter(2);
    c.Update([8850.0, 7886.0]);
    var start = c.SnapshotFrom(8847.0); // stored before a restart, from the wM-Bus meter
    Assert.Equal(3.0, c.IncreaseSince(start)!.Value, 3);
    Assert.Equal(7886.0, start[1]);
  }

  // ── QuarterImport ────────────────────────────────────────────────────────────────────

  [Fact]
  public void Quarter_FirstAfterStartIsIncomplete_NextOneFinishesWithItsMean()
  {
    var q = new QuarterImport(1);
    Assert.Null(q.Update(T0.AddMinutes(5), [100.0]));
    Assert.False(q.Complete);
    q.Update(T0.AddMinutes(14).AddSeconds(50), [100.4]);
    Assert.Null(q.Update(T0.AddMinutes(15).AddSeconds(5), [100.5])); // the first quarter wasn't tracked from its start
    Assert.True(q.Complete);
    q.Update(T0.AddMinutes(20), [101.0]);
    Assert.Equal(600, q.ImportedWh!.Value, 0); // from 100.4, the last reading before the quarter
    var done = q.Update(T0.AddMinutes(30).AddSeconds(5), [102.9]);
    Assert.Equal(T0.AddMinutes(15), done!.Value.Start);
    // From the reading before the quarter began (14:50) to the first after it (30:05): 915 s, scaled to the 900 s the meter bills.
    Assert.Equal((102.9 - 100.4) * 4 * 900 / 915, done.Value.AvgKw, 3);
  }

  [Fact]
  public void Quarter_LiveIncludesTheExtraSeconds_FinishedIsScaledTo15Minutes()
  {
    // The live guard counts from 01:59:50 (the last cycle before the quarter): a safe overestimate. The finished
    // quarter is 9.72 kW counted over 915 s → 9.56 kW over the 900 s the meter bills (the month peak, the warning).
    var q = new QuarterImport(1);
    q.Update(T0.AddSeconds(-10), [1000.000]);
    q.Update(T0.AddSeconds(5), [1000.040]);
    Assert.Equal(40, q.ImportedWh!.Value, 0);
    var done = q.Update(T0.AddMinutes(15).AddSeconds(5), [1002.430]);
    Assert.Equal(2.43 * 4 * 900 / 915, done!.Value.AvgKw, 3);
  }

  [Fact]
  public void Quarter_NoCounterReadingAtItsStart_IsIncomplete()
  {
    var q = new QuarterImport(1);
    q.Update(T0.AddSeconds(-10), [null]);  // the counter unavailable right before the quarter
    q.Update(T0.AddSeconds(5), [1000.0]);
    Assert.False(q.Complete);
    Assert.Null(q.ImportedWh);
  }

  [Fact]
  public void Quarter_GapBeforeItsStart_IsIncomplete()
  {
    var q = new QuarterImport(1);
    q.Update(T0.AddMinutes(1), [100.0]);
    q.Update(T0.AddMinutes(20), [101.0]); // NetDaemon was down over the quarter boundary
    Assert.False(q.Complete);
    Assert.Null(q.ImportedWh);
  }

  [Fact]
  public void Quarter_FallbackMidQuarter_CountsFromItsOwnStart()
  {
    var q = new QuarterImport(2);
    q.Update(T0.AddSeconds(-10), [8847.0, 7884.0]);
    q.Update(T0.AddSeconds(5), [8847.0, 7884.0]);
    q.Update(T0.AddMinutes(5), [null, 7884.8]);
    Assert.Equal(800, q.ImportedWh!.Value, 0);
  }

  // Clock changes (the machine's time zone must be Vienna-like, as for DataLoggerPeriodTests): the local
  // quarters 02:45 → 02:00 (October) and 01:45 → 03:00 (March) aren't consecutive, as UTC instants they are.
  [Theory]
  [InlineData(2026, 10, 25, 0, 40, 2, 45)] // 02:40 CEST; the quarter 02:45 CEST ends at 02:00 CET (01:00 UTC)
  [InlineData(2026, 3, 29, 0, 40, 1, 45)]  // 01:40 CET; the quarter 01:45 CET ends at 03:00 CEST (01:00 UTC)
  public void Quarter_AcrossTheClockChange_StillFinishes(int y, int m, int d, int h, int min, int localHour, int localMinute)
  {
    var q = new QuarterImport(1);
    var utc = new DateTime(y, m, d, h, min, 0, DateTimeKind.Utc);
    q.Update(utc, [100.0]);
    q.Update(utc.AddMinutes(4).AddSeconds(50), [100.2]);
    Assert.Null(q.Update(utc.AddMinutes(5).AddSeconds(5), [100.3]));
    Assert.True(q.Complete);
    var done = q.Update(utc.AddMinutes(20).AddSeconds(5), [101.0]);
    Assert.NotNull(done);
    Assert.Equal(new DateTime(y, m, d, localHour, localMinute, 0), done.Value.Start);
    Assert.Equal((101.0 - 100.2) * 4 * 900 / 915, done.Value.AvgKw, 3);
    Assert.Equal(5, q.ElapsedSeconds(utc.AddMinutes(20).AddSeconds(5)), 0);
  }

  // A closed period (DataLogger hour): the wM-Bus receiver lost its antenna 2026-10-28 — online, but a
  // receiver without telegrams keeps its last value; it must not log 0 kW while the inverter counts.
  [Theory]
  [InlineData(1.20, 1.2, 0)]     // both count: the first (billing meter) is used
  [InlineData(0.00, 0.0, 0)]     // no import at all: the first is fine
  [InlineData(0.00, 1.1, 1)]     // frozen while the inverter counts: the fallback
  [InlineData(0.85, 1.1, 1)]     // froze mid-hour: 0.25 kWh missing — the fallback
  [InlineData(1.00, 1.1, 0)]     // the inverter's 0.1-kWh steps: within the tolerance
  public void FirstWorking_FrozenSourceLosesToTheNextThatCounted(double meter, double inverter, int expected) =>
    Assert.Equal(expected, PriorityCounter.FirstWorking([meter, inverter]));

  [Fact]
  public void FirstWorking_NoReadings_NextSourceOrNone()
  {
    Assert.Equal(1, PriorityCounter.FirstWorking([null, 0.5]));
    Assert.Equal(-1, PriorityCounter.FirstWorking([null, null]));
  }

  // ── MonthPeakTracker ─────────────────────────────────────────────────────────────────

  [Fact]
  public void MonthPeak_KeepsTheHighest_StartsOverInANewMonth()
  {
    var m = new MonthPeakTracker();
    Assert.True(m.Observe(new QuarterResult(T0, 9.5)));
    Assert.False(m.Observe(new QuarterResult(T0.AddHours(1), 7.0)));
    Assert.Equal(9.5, m.PeakIn(T0)!.Value.AvgKw);
    Assert.Null(m.PeakIn(new DateTime(2026, 11, 1, 0, 5, 0)));
    Assert.True(m.Observe(new QuarterResult(new DateTime(2026, 11, 1, 0, 0, 0), 2.0)));
    Assert.False(m.Observe(new QuarterResult(T0, 9.9)));   // an older month's quarter doesn't replace November's peak
    Assert.Equal(2.0, m.PeakIn(new DateTime(2026, 11, 1, 0, 5, 0))!.Value.AvgKw);
  }

  // Live 2026-10-27/28: the sensor restore read kW as W (2.82 → 2820) and was rejected, so every
  // restart started the month over; the real peak was 9.60 kW. Two sources now, the higher one wins.
  [Fact]
  public void MonthPeak_RestoreFromTwoSources_HigherOfTheMonthWins()
  {
    var m = new MonthPeakTracker();
    m.Restore(new QuarterResult(new DateTime(2026, 10, 28, 9, 15, 0), 0.0));                               // the sensor after the bug
    m.Restore(MonthPeakTracker.FromHourlyRow(new DateTime(2026, 10, 26, 0, 59, 59), 9.602));               // the DataLogger
    Assert.Equal((new DateTime(2026, 10, 26, 0, 0, 0), 9.602), (m.Peak!.Value.Start, m.Peak.Value.AvgKw));
    m.Restore(new QuarterResult(new DateTime(2026, 10, 27, 0, 0, 0), 4.95));                               // lower: ignored
    Assert.Equal(9.602, m.Peak!.Value.AvgKw);
    m.Restore(new QuarterResult(new DateTime(2026, 9, 30, 20, 0, 0), 12.0));                               // an older month: ignored
    Assert.Equal(9.602, m.Peak!.Value.AvgKw);
  }

  [Fact]
  public void MonthPeak_ImpossibleQuarter_Ignored()
  {
    var m = new MonthPeakTracker();
    m.Restore(new QuarterResult(T0, 31_550)); // a Wh-as-kWh reading stored before the fix
    Assert.Null(m.Peak);
    Assert.False(m.Observe(new QuarterResult(T0, 120)));
    Assert.True(m.Observe(new QuarterResult(T0, 2.4)));
  }

  // ── ImportCapGuard ───────────────────────────────────────────────────────────────────

  static GuardInput Live(double elapsed, double? importedWh, int gridW, int houseW, int evW = 1922, bool evOn = true, bool evPaused = false, int pvW = 260,
    int nominalW = 1930, int startingW = 0, GuardMemory memory = default) =>
    new(CapW: 9800, ElapsedSeconds: elapsed, ImportedWh: importedWh, GridImportW: gridW, HouseLoadW: houseW, PvW: pvW,
      ExtraLoadsW: evW, ExtraLoadsOn: evOn, ExtraLoadsNominalW: nominalW, ExtraLoadsPaused: evPaused,
      MaxChargeA: 30, VoltageV: 245, ReactionSeconds: 90, ExtraLoadsStartingW: startingW, Now: T0, Memory: memory);

  /// <summary>Room for a resume that has lasted long enough.</summary>
  static readonly GuardMemory RoomLongEnough = new(RoomSince: T0 - ImportCapGuard.ResumeAfter);

  [Fact]
  public void Guard_LiveCase_2026_10_25_0930_NoLimitNeeded()
  {
    // 9.5 kW measured: force charge 7.45 kW + EV 1.92 kW + house — under the cap.
    var d = ImportCapGuard.Decide(Live(300, 9513 * 300 / 3600.0, 9513, 2324));
    Assert.Equal(30, d.ChargeLimitA);
    Assert.False(d.PauseExtraLoads);
  }

  [Fact]
  public void Guard_HeatPumpStartsDuringForceCharge_BatteryYieldsToTheCap()
  {
    // Same as 09:30 plus the heat pump (3 kW): the battery gets what's left of 9.8 kW.
    var d = ImportCapGuard.Decide(Live(300, 9513 * 300 / 3600.0, 12513, 5324));
    // Budget 2450 − 793 − 313 (reaction) Wh over the 510 s left = 9490 W; less the house 3142 W and the EV 1930 W → 4418 W / 245 V.
    Assert.Equal(9490, d.AllowedW);
    Assert.Equal(18.0, d.ChargeLimitA, 1);
    Assert.False(d.PauseExtraLoads);
  }

  [Fact]
  public void Guard_EvChargingOutsidePvControl_StillCountsAgainstTheBattery()
  {
    // The charger switched on by hand (charge_now off) draws 1.92 kW: import like any other, not battery headroom.
    var asked = ImportCapGuard.Decide(Live(300, 9513 * 300 / 3600.0, 12513, 5324, evOn: true));
    var byHand = ImportCapGuard.Decide(Live(300, 9513 * 300 / 3600.0, 12513, 5324, evOn: false));
    Assert.InRange(byHand.ChargeLimitA, asked.ChargeLimitA - 0.1, asked.ChargeLimitA + 0.1); // 1922 W measured vs 1930 W nominal
    Assert.InRange(byHand.HeadroomW, asked.HeadroomW - 10, asked.HeadroomW + 10);
    Assert.False(byHand.PauseExtraLoads); // nothing of PVControl's to pause
  }

  [Fact]
  public void Guard_OverBudgetMidQuarter_BelowTheCapForTheRest()
  {
    // 10.4 kW for 7.5 min: the rest of the quarter must stay under the cap to average 9.8.
    var d = ImportCapGuard.Decide(Live(450, 1300, 10400, 3000));
    Assert.True(d.AllowedW < 9800);
    double rest = Energy.Wh(10400, TimeSpan.FromSeconds(90)) + Energy.Wh(d.AllowedW, TimeSpan.FromSeconds(360));
    Assert.True(1300 + rest <= 2450 + 1, $"quarter ends at {(1300 + rest) * 4 / 1000:F2} kW");
  }

  [Fact]
  public void Guard_LateInTheQuarter_ChangeOnlyMattersForTheNextOne()
  {
    // 60 s left, less than the reaction time: the limit is for the next quarter (full cap).
    var d = ImportCapGuard.Decide(Live(840, 2400, 9600, 2300));
    Assert.Equal(9800, d.AllowedW);
    Assert.True(d.ProjectedKw > 9.8);
  }

  [Fact]
  public void Guard_BatteryAtZeroStillOver_PausesTheEv_ResumesWithMargin()
  {
    var pause = ImportCapGuard.Decide(Live(60, 160, 9900, 8500 + 1922));
    Assert.True(pause.PauseExtraLoads);
    Assert.Equal(6.3, pause.ChargeLimitA, 1); // the rest after the house's 8.24 kW net

    var stillTight = ImportCapGuard.Decide(Live(60, 160, 7500, 7500 + 260, evW: 0, evPaused: true, memory: RoomLongEnough));
    Assert.True(stillTight.PauseExtraLoads); // 2.3 kW room < 1.93 kW + margin
    Assert.Null(stillTight.Memory.RoomSince); // no room: the time starts again
    var room = ImportCapGuard.Decide(Live(60, 160, 7000, 7000 + 260, evW: 0, evPaused: true, memory: RoomLongEnough));
    Assert.False(room.PauseExtraLoads);
    var justNow = ImportCapGuard.Decide(Live(60, 160, 7000, 7000 + 260, evW: 0, evPaused: true));
    Assert.True(justNow.PauseExtraLoads);
    Assert.Equal(T0, justNow.Memory.RoomSince);
  }

  [Fact]
  public void Guard_ImplausibleCounter_EstimatedFromThePower()
  {
    // Live 2026-10-25 11:30: counters read in Wh as kWh — 7 Wh looked like 7 kWh after 45 s, and the
    // battery was held at 0 A. Impossible amounts are replaced by the estimate from the grid power.
    var d = ImportCapGuard.Decide(Live(45, 7000, 600, 2324, evW: 0, evOn: false));
    Assert.Equal(30, d.ChargeLimitA);
    Assert.Contains("implausible", d.Reason);
  }

  [Fact]
  public void Guard_HeadroomForANewLoad_WithTheBatteryYielding()
  {
    var d = ImportCapGuard.Decide(Live(60, 160, 9300, 2324));
    Assert.Equal(9800 - (2324 - 1922 - 260) - 1922, d.HeadroomW);   // the EV draws: what it measures
  }

  [Fact]
  public void Guard_AnAskedLoadNotDrawing_ReservesNothing()
  {
    // Live 2026-12-09 09:01: EV on charge_now (Emergency) at 99 %, drawing 0, counted at its 6.9 kW: a forced charge got
    // 1.6 kW of the 9.9-kW cap. Not starting up any more: nothing is reserved.
    var full = ImportCapGuard.Decide(Live(60, 20, 1200, 1200, evW: 0, nominalW: 6900, pvW: 0));
    Assert.Equal(9800 - 1200, full.HeadroomW);
    Assert.Equal(30, full.ChargeLimitA);
    Assert.False(full.PauseExtraLoads);
  }

  [Fact]
  public void Guard_AnAskedLoadStartingUp_ReservesItsUsualPower()
  {
    var starting = ImportCapGuard.Decide(Live(60, 20, 1200, 1200, evW: 0, nominalW: 6900, pvW: 0, startingW: 6900));
    Assert.Equal(9800 - 1200 - 6900, starting.HeadroomW);
    Assert.True(starting.ChargeLimitA < 30);
    var paused = ImportCapGuard.Decide(Live(60, 20, 1200, 1200, evW: 0, evPaused: true, nominalW: 6900, pvW: 0, startingW: 6900, memory: RoomLongEnough));
    Assert.Equal(9800 - 1200, paused.HeadroomW);   // a paused load reserves nothing; its resume needs room for 6.9 kW + margin
    Assert.False(paused.PauseExtraLoads);          // 8.6 kW room ≥ 6.9 + 0.5
  }

  [Fact]
  public void Guard_ACarRampingUp_IsNotCountedTwice()
  {
    // The house load shows the car's 2.3 kW at once, its 2-min average only 300 W: the reserve is what it doesn't draw
    // yet (6.9 − 2.3 kW), so house 1.2 + car 6.9 kW fit under the cap and nothing is paused.
    var d = ImportCapGuard.Decide(Live(60, 20, 3500, 3500, evW: 300, nominalW: 6900, pvW: 0,
      startingW: ImportCapGuard.StartingReserveW(6900, 2300)));
    Assert.False(d.PauseExtraLoads);
    Assert.Equal(9800 - 1200 - 6900, d.HeadroomW);
    Assert.Equal(0, ImportCapGuard.StartingReserveW(6900, 7100));
    Assert.Equal(6900, ImportCapGuard.StartingReserveW(6900, -5));
  }

  /// <summary>One 15-s cycle at a 9.9-kW cap, the guard's own state carried on; the import so far estimated from the power.</summary>
  static GuardDecision Cycle(GuardDecision last, DateTime now, int houseW, int evW, int learnedW, int batteryW = 0, int startingW = 0) =>
    ImportCapGuard.Decide(new GuardInput(CapW: 9900, ElapsedSeconds: (now - TimeRange.Floor(now, TimeRange.SlotMinutes)).TotalSeconds, ImportedWh: null,
      GridImportW: Math.Min(houseW + batteryW, 9900), HouseLoadW: houseW, PvW: 0, ExtraLoadsW: evW, ExtraLoadsOn: true, ExtraLoadsNominalW: learnedW,
      ExtraLoadsPaused: last.PauseExtraLoads, MaxChargeA: 30, VoltageV: 230, ReactionSeconds: 90, ExtraLoadsStartingW: startingW, Now: now, Memory: last.Memory));

  /// <summary>
  /// The guard and the car together, from a drawing car on: Home Assistant stops the car 75 s after the pause and starts it
  /// 75 s after the resume; the house load shows a switch at once, the car's own meter one cycle later (2–10 s live).
  /// Returns when the pause changed.
  /// </summary>
  static List<(int Second, bool Paused)> Replay(int carW, int learnedW, Func<int, int> houseWithoutCarW, int seconds)
  {
    var changes = new List<(int, bool)>();
    var last = Cycle(default, T0.AddSeconds(-30), houseWithoutCarW(0), 0, learnedW);
    last = Cycle(last, T0.AddSeconds(-15), houseWithoutCarW(0), 0, learnedW);
    bool draws = true, drewLastCycle = false;
    int changedAt = -1000;
    for (int s = 0; s <= seconds; s += 15)
    {
      if (s - changedAt == 75) draws = !last.PauseExtraLoads;
      var next = Cycle(last, T0.AddSeconds(s), houseWithoutCarW(s) + (draws ? carW : 0), drewLastCycle ? carW : 0, learnedW);
      drewLastCycle = draws;
      if (next.PauseExtraLoads != last.PauseExtraLoads) { changes.Add((s, next.PauseExtraLoads)); changedAt = s; }
      last = next;
    }
    return changes;
  }

  [Fact]
  public void Guard_Live20261225_TheCarDrawsMoreThanLearned_OnePause_NoResume()
  {
    // The wall box set from 10 to 16 A: 10.5 kW drawn, 6 kW learned. It paused and resumed every 15 s, then every 75 s for
    // 1.5 h (the car's meter behind the house load at every stop), the battery shaved from 23 to 12 %.
    Assert.Equal([(0, true)], Replay(carW: 10500, learnedW: 5990, _ => 400, seconds: 3600));
  }

  [Fact]
  public void Guard_AnOvenBesideTheCar_ResumesOnceItHasBeenOffForAWhile()
  {
    // 10 A (6.1 kW) beside 3.9 kW: over the cap. The stop seen by the house load first is no room; the oven off from minute 10 is.
    var changes = Replay(carW: 6100, learnedW: 5990, s => s < 600 ? 3900 : 400, seconds: 1800);
    Assert.Equal([(0, true), (615 + (int)ImportCapGuard.ResumeAfter.TotalSeconds, false)], changes);   // one cycle until the drop is settled
    // Its thermostat (2 min on, 2 min off) doesn't switch the car.
    Assert.Equal([(0, true)], Replay(carW: 6100, learnedW: 5990, s => s / 120 % 2 == 0 ? 3900 : 400, seconds: 3600));
  }

  [Fact]
  public void Guard_Live20261216_TheCarsStartSeenByTheHouseFirst_NoPause()
  {
    // 01:26:30: the house load already at 5.0 kW, the car's meter still at 0: its usual 6 kW was reserved on top of its own
    // start, a 15-s pause at every start (12-16, 12-17, 12-18). The charge limit stays at what the car leaves.
    var d = Cycle(default, T0.AddSeconds(0), 400, 0, 5990, batteryW: 3500, startingW: 5990);
    d = Cycle(d, T0.AddSeconds(15), 400, 0, 5990, batteryW: 3500, startingW: 5990);
    Assert.Equal(15.2, d.ChargeLimitA, 1);
    d = Cycle(d, T0.AddSeconds(30), 5041, 0, 5990, batteryW: 3500, startingW: 5990);
    Assert.False(d.PauseExtraLoads);
    Assert.Equal(15.2, d.ChargeLimitA, 1);
    d = Cycle(d, T0.AddSeconds(45), 6400, 6000, 5990, batteryW: 3500);
    Assert.False(d.PauseExtraLoads);
    Assert.Equal(15.2, d.ChargeLimitA, 1);
    // At 16 A the start itself is over the cap: paused at once, no cycle waited.
    Assert.True(Cycle(d, T0.AddSeconds(60), 10900, 0, 5990, startingW: 5990).PauseExtraLoads);
  }

  [Theory]
  [InlineData(400, null, null, 400)]
  [InlineData(400, 3900, null, 3900)]       // two values: the higher (less room)
  [InlineData(-10172, 400, 400, 400)]       // the car stopped, its meter behind
  [InlineData(5041, 400, 400, 400)]         // the car started, its meter behind
  [InlineData(3900, 3900, 400, 3900)]       // the oven on, seen twice
  [InlineData(400, 3900, 400, 400)]
  public void SettledBaseW_TheMiddleOfThreeCycles(int now, int? last, int? before, int expected) =>
    Assert.Equal(expected, ImportCapGuard.SettledBaseW(now, last, before));

  [Fact]
  public void Guard_Blind_NoRoomSeen()
  {
    var waiting = ImportCapGuard.Decide(Live(60, 160, 7000, 7000 + 260, evW: 0, evPaused: true));
    Assert.NotNull(waiting.Memory.RoomSince);
    Assert.Null(ImportCapGuard.Blind(waiting, "house load", 30).Memory.RoomSince);
  }

  [Fact]
  public void Load_SwitchedOnAt_ASessionAndEveryResume()
  {
    var load = new NetDeamon.apps.PVControl.Managers.SchedulableLoadRuntime(new NetDeamon.apps.PVControl.Managers.SchedulableLoadConfig { Name = "EV Charger" });
    var t = new DateTime(2026, 12, 9, 9, 0, 0);
    load.ObserveSwitch(true, t);
    load.ObserveSwitch(true, t.AddMinutes(10));
    Assert.Equal(t, load.SwitchedOnAt);                          // stays at the switch-on
    load.ObserveSwitch(false, t.AddMinutes(11));                // the import cap pauses it
    Assert.Null(load.SwitchedOnAt);
    load.ObserveSwitch(true, t.AddMinutes(14));                 // resumed: starts up again
    Assert.Equal(t.AddMinutes(14), load.SwitchedOnAt);
    Assert.True(ImportCapGuard.IsStartingUp(t.AddMinutes(15), load.SwitchedOnAt, drawing: false));
  }

  [Theory]
  [InlineData(120, false, true)]    // 2 min after the start, not drawing yet: starting up
  [InlineData(179, false, true)]
  [InlineData(180, false, false)]   // 3 min: it would draw by now (full car, nothing plugged in)
  [InlineData(30, true, false)]     // drawing: counts what it measures
  public void IsStartingUp_TheFirstThreeMinutesWithoutDraw(int secondsSinceStart, bool drawing, bool expected)
  {
    var now = new DateTime(2026, 12, 9, 9, 0, 0);
    Assert.Equal(expected, ImportCapGuard.IsStartingUp(now, now.AddSeconds(-secondsSinceStart), drawing));
    Assert.False(ImportCapGuard.IsStartingUp(now, null, false));   // not running
  }

  // ── Battery shaving ───────────────────────────────────────────────────────────────────

  [Fact]
  public void Shave_QuietQuarterSoFar_ASpikeAboveTheCapCostsNoBatteryEnergy()
  {
    // 10 min at 2 kW, then 12 kW: the unused budget spread over the 4.5 min left allows ~26 kW — nothing to shave.
    var d = ImportCapGuard.Decide(Live(600, 2000 * 600 / 3600.0, 12000, 12000, evW: 0, evOn: false, pvW: 0));
    Assert.True(d.ShaveLimitW > 20000, $"{d.ShaveLimitW}");
    Assert.Equal(0, d.ShaveNeedW);
    Assert.True(d.AllowedW <= 9800);   // the charge limit and the pause still see the cap
  }

  [Fact]
  public void Shave_QuarterOverBudget_TheBatteryTakesWhatTheMeanNeeds()
  {
    // 2 kWh after 10 min (12 kW): 2450 − 2000 − 100 (30 s at 12 kW) Wh over 270 s → 4667 W; 12 kW house → 7333 W.
    var d = ImportCapGuard.Decide(Live(600, 2000, 12000, 12000, evW: 0, evOn: false, pvW: 0));
    Assert.Equal(4666, d.ShaveLimitW);
    Assert.Equal(12000 - 4666, d.ShaveNeedW);
  }

  [Fact]
  public void Shave_APausedEvStillDrawing_IsBridgedByTheBattery()
  {
    // At the cap after 5 min, the EV paused but still drawing 9 kW until its stop goes through (the automation's minute):
    // the battery covers what's above the spread budget meanwhile.
    var d = ImportCapGuard.Decide(Live(300, 9800 * 300 / 3600.0, 11000, 11000, evW: 9000, evPaused: true, pvW: 0, nominalW: 9000));
    Assert.True(d.PauseExtraLoads);
    Assert.InRange(d.ShaveNeedW, 1200, 1300);   // 11 kW − (2450 − 817 − 92 Wh over 570 s = 9.74 kW)
  }

  [Fact]
  public void Shave_TheLastSeconds_TheNextQuarterStartsWithTheCap()
  {
    var d = ImportCapGuard.Decide(Live(885, 2400, 11000, 11000, evW: 0, evOn: false, pvW: 0));
    Assert.Equal(9800, d.ShaveLimitW);
    Assert.Equal(1200, d.ShaveNeedW);
  }

  [Theory]
  [InlineData(0, 1234, true, 1300)]     // up at once, rounded up to 100 W
  [InlineData(1300, 1500, true, 1500)]
  [InlineData(1500, 1300, true, 1500)]  // 200 W less: kept (each change is a block write)
  [InlineData(1500, 1150, true, 1200)]  // 300 W less: lowered
  [InlineData(1500, 0, true, 0)]        // not needed any more
  [InlineData(1500, 2000, false, 0)]    // not allowed (at the floor, off)
  public void NextShaveW_RaisedAtOnce_LoweredInSteps(int previous, int need, bool allowed, int expected) =>
    Assert.Equal(expected, ImportCapGuard.NextShaveW(previous, need, allowed));

  [Theory]
  [InlineData(13, 12, false, false)]   // 1 % above the absolute minimum doesn't start
  [InlineData(14, 12, false, true)]
  [InlineData(13, 12, true, true)]     // a running shave goes on down to the floor
  [InlineData(12, 12, true, false)]
  public void ShaveAboveFloor_StartsTwoPercentAbove(int soc, int floor, bool shaving, bool expected) =>
    Assert.Equal(expected, ImportCapGuard.ShaveAboveFloor(soc, floor, shaving));

  [Theory]
  [InlineData(null, 26137, 1500, true, 30000)]   // the house far below the budget: parked, nothing to write
  [InlineData(30000, 11700, 1500, true, 30000)]  // a quiet quarter's budget moving: still parked (it moved every 10–20 s)
  [InlineData(30000, 11700, 9800, true, 11700)]  // within 2 kW of the budget: follows it, rounded down to 100 W
  [InlineData(11700, 11850, 9800, true, 11700)]  // < 200 W change: kept
  [InlineData(11700, 11300, 9800, true, 11300)]
  [InlineData(11300, 11300, 8500, true, 11300)]  // 2.8 kW below: still followed (parked only 1 kW further away)
  [InlineData(11300, 11300, 8200, true, 30000)]  // 3.1 kW below: parked again
  [InlineData(9900, 10050, 9500, true, 9900)]    // steady shaving at the cap: followed, < 200 W change kept
  [InlineData(9900, 9900, 6000, true, 30000)]    // the load gone: parked
  [InlineData(null, 45000, 44000, true, 30000)]  // the number's range
  [InlineData(11300, 11300, 9800, false, 9900)]  // shaving not allowed: the cap, as the loops always had
  public void NextImportLimitW_OnlyWrittenWhenTheLoadIsNear(int? previous, int shaveLimit, int netDemand, bool shaving, int expected) =>
    Assert.Equal(expected, ImportCapGuard.NextImportLimitW(previous, shaveLimit, netDemand, 9900, shaving));

  // Every change is an EEPROM write on the inverter (live 2026-10-26 05:37–06:06 ~40 changes in 0.1-A
  // steps). Lowered at once, by whole amps, as far as the room needs; raised only with twice the headroom.
  [Theory]
  [InlineData(null, 12.3, true, 12.0)]   // first value, whole amps
  [InlineData(null, 41.0, true, 30.0)]   // never above the maximum
  [InlineData(20.0, 12.3, true, 12.0)]   // lower at once
  [InlineData(29.0, 29.4, true, 29.0)]   // same whole amp: kept, no write
  [InlineData(29.0, 28.6, true, 28.0)]   // any need below the published amp lowers it (the cap wins)
  [InlineData(29.0, 27.9, true, 27.0)]   // a whole amp lower
  [InlineData(12.0, 14.2, true, 12.0)]   // 2 A of room: a 1-A raise isn't twice covered
  [InlineData(12.0, 16.4, true, 14.0)]   // 4.4 A of room: up 2 A
  [InlineData(29.0, 30.9, true, 29.0)]   // back to the maximum needs room for 31 A (30 + the 1 A raise)
  [InlineData(29.0, 31.0, true, 30.0)]
  [InlineData(27.0, 30.0, true, 27.0)]   // just the maximum's room after a 3-A cut: stays
  [InlineData(27.0, 33.0, true, 30.0)]   // twice the 3 A: back to the maximum
  [InlineData(27.0, 22.0, false, 30.0)]  // not grid charging: maximum, whatever the guard decided
  [InlineData(30.0, 27.4, false, 30.0)]  // and nothing to write
  public void Guard_NextLimit(double? previous, double room, bool gridCharging, double expected) =>
    Assert.Equal(expected, ImportCapGuard.NextLimit(previous, room, 30, gridCharging));

  [Fact]
  public void Guard_BulkChargeWithTheEvAtTheCap_OneCutThenSteady()
  {
    // Live 2026-10-29 02:15: bulk 7.52 kW + EV 1.92 kW + house → 9.72 kW import, 80 W under the cap. The guard
    // wanted 29.9 A; the room then moved 29.4–30.4 A with the import. One cut to 29 A, kept while the EV runs.
    double? limit = 30;
    var limits = new List<double>();
    foreach (double room in new[] { 29.9, 30.4, 29.4, 30.2, 29.8, 30.4, 30.6, 29.5 })
    {
      limit = ImportCapGuard.NextLimit(limit, room, 30, gridCharging: true);
      limits.Add(limit.Value);
    }
    Assert.Equal([29, 29, 29, 29, 29, 29, 29, 29], limits);
    // The EV stops: 1.9 kW / 245 V ≈ 7.8 A more room → back to the maximum.
    Assert.Equal(30, ImportCapGuard.NextLimit(limit, 38.2, 30, gridCharging: true));
  }

  [Fact]
  public void Guard_OneFreeRaisePerQuarter_ALongChargeFollowsItsRoom()
  {
    // Live 2026-11-09 23:01: cut to 25 A (the quarter's budget), then the plan's room 27.9 A while the EV runs until
    // 01:42 — 27 A needs 29 A of room, so 25 A all night. Once per quarter the raise needs no headroom.
    Assert.Equal(25, ImportCapGuard.NextLimit(25, 27.9, 30, gridCharging: true));                    // as before
    Assert.Equal(27, ImportCapGuard.NextLimit(25, 27.9, 30, gridCharging: true, freeRaise: true));   // 23:15: up to the room
    Assert.Equal(26, ImportCapGuard.NextLimit(27, 26.4, 30, gridCharging: true, freeRaise: false));  // a cut: any time
    Assert.Equal(26, ImportCapGuard.NextLimit(27, 26.4, 30, gridCharging: true, freeRaise: true));
    Assert.Equal(27, ImportCapGuard.NextLimit(27, 29.0, 30, gridCharging: true, freeRaise: false));  // the quarter's raise used: headroom again
    Assert.Equal(30, ImportCapGuard.NextLimit(27, 38.2, 30, gridCharging: true, freeRaise: false));  // the EV stops: straight to the maximum
    Assert.Equal(30, ImportCapGuard.NextLimit(25, 41.0, 30, gridCharging: true, freeRaise: true));   // never above the maximum
    Assert.Equal(30, ImportCapGuard.NextLimit(25, 20.0, 30, gridCharging: false, freeRaise: true));  // no grid charge: the maximum
    // A room at a whole amp (23:43–23:45: 28.0 A, 27 ↔ 28 A): the free raise keeps 0.5 A below it, so no cut follows.
    Assert.Equal(27, ImportCapGuard.NextLimit(27, 28.0, 30, gridCharging: true, freeRaise: true));
    Assert.Equal(27, ImportCapGuard.NextLimit(27, 28.4, 30, gridCharging: true, freeRaise: true));
    Assert.Equal(28, ImportCapGuard.NextLimit(27, 28.5, 30, gridCharging: true, freeRaise: true));
    Assert.Equal(27, ImportCapGuard.NextLimit(27, 27.2, 30, gridCharging: true, freeRaise: true));   // never a cut by the margin
  }

  [Fact]
  public void Guard_PlanRoom_ChargeStartsBelowTheEdge_AndStays()
  {
    // The same night from the plan: 9800 − house 450 − EV 1930 = 7420 W. At 245 V that's 30.3 A — the charge
    // would start at 30 A and be cut a moment later. Less the margin: 28 A from the start, and it holds while
    // the live room hovers around 29–30 A.
    double planA = ImportCapGuard.PlanRoomA(7420, 245);
    Assert.Equal(28, ImportCapGuard.NextLimit(null, Math.Min(30.3, planA), 30, gridCharging: true));
    Assert.Equal(28, ImportCapGuard.NextLimit(28, Math.Min(30.4, planA), 30, gridCharging: true));
    Assert.Equal(0, ImportCapGuard.PlanRoomA(300, 245));
  }

  [Fact]
  public void Guard_RoomA_NotClampedToTheMaximum()
  {
    // 09:30 without the heat pump: the cap leaves more than 30 A — the raise rule needs to see how much.
    var d = ImportCapGuard.Decide(Live(300, 9513 * 300 / 3600.0, 9513, 2324));
    Assert.Equal(30, d.ChargeLimitA);
    Assert.True(d.RoomA > 30, $"room {d.RoomA} A");
  }

  // ── Health ───────────────────────────────────────────────────────────────────────────

  [Fact]
  public void Health_FallbackCounterNotice_NoneError_RecentOverCapDegraded()
  {
    string[] ids = ["sensor.wmbus", "sensor.solax"];
    Assert.Empty(HealthChecks.ImportCap(9800, 9900, 0, ids, null, T0));
    Assert.Equal(HealthLevel.notice, Assert.Single(HealthChecks.ImportCap(9800, 9900, 1, ids, null, T0)).Level);
    Assert.Equal(HealthLevel.error, Assert.Single(HealthChecks.ImportCap(9800, 9900, -1, ids, null, T0)).Level);
    Assert.Single(HealthChecks.ImportCap(9800, 9900, 0, ids, new QuarterResult(T0, 10.1), T0.AddMinutes(30)));
    Assert.Empty(HealthChecks.ImportCap(9800, 9900, 0, ids, new QuarterResult(T0, 10.1), T0.AddHours(2)));
    Assert.Empty(HealthChecks.ImportCap(0, 9900, -1, ids, null, T0));
    // The cap configured without a counter: the guard is blind — an error, not silence.
    Assert.Equal(HealthLevel.error, Assert.Single(HealthChecks.ImportCap(9800, 9900, -1, [], null, T0)).Level);
  }

  /// <summary>Live 2026-11-10 23:30: 9.81 kW, one meter step over the 9.8-kW cap — the cap is the guard's aim with
  /// a margin to the network's 10 kW, so only a quarter over the 9.9-kW line degrades health.</summary>
  [Fact]
  public void Health_OverTheCapButUnderTheWarningLine_NoIssue()
  {
    string[] ids = ["sensor.wmbus", "sensor.solax"];
    Assert.Empty(HealthChecks.ImportCap(9800, 9900, 0, ids, new QuarterResult(T0, 9.81), T0.AddMinutes(30)));
    Assert.Empty(HealthChecks.ImportCap(9800, 9900, 0, ids, new QuarterResult(T0, 9.9), T0.AddMinutes(30)));
    var issue = Assert.Single(HealthChecks.ImportCap(9800, 9900, 0, ids, new QuarterResult(T0, 9.91), T0.AddMinutes(30)));
    Assert.Equal(HealthLevel.degraded, issue.Level);
    Assert.Contains("over 9.9 kW", issue.Message);
  }
  /// <summary>The shipped config: the cap under the warning line, both under the network's 10 kW (the cap is
  /// the guard's target, the warning the line that matters — 9.9 / 9.95 kW since 2026-11-11).</summary>
  [Fact]
  public void Config_CapUnderWarningUnderTenKw()
  {
    foreach (var file in ConfigKeys.Files("PVControl"))   // the sample, and the local (live) config when present
    {
      string yaml = System.IO.File.ReadAllText(file);
      int Value(string key) => int.Parse(System.Text.RegularExpressions.Regex.Match(yaml, $@"^\s*{key}:\s*(\d+)", System.Text.RegularExpressions.RegexOptions.Multiline).Groups[1].Value);
      int cap = Value("MaxGridImportW"), warn = Value("ImportCapWarnW");
      Assert.InRange(cap, 1, warn - 1);
      Assert.InRange(warn, cap + 1, 9999);
    }
  }

}

/// <summary>Entities PVControl removes at start: none of them may still be used by its HA files or its config
/// (removing one that something still reads would break that silently). The removal itself:
/// <see cref="EntityRegistrationTests"/>.</summary>
public class RetiredEntitiesTests
{
  [Fact]
  public void NoRetiredEntity_IsUsedInTheHaFilesOrTheConfig()
  {
    var files = HaFilesTests.HaFiles().Concat(ConfigKeys.Files("PVControl"));
    foreach (var file in files)
    {
      string text = System.IO.File.ReadAllText(file);
      foreach (var id in NetDeamon.apps.PVControl.PVControl.RetiredEntities)
        Assert.False(text.Contains(id), $"{id} is retired but used in {System.IO.Path.GetFileName(file)}");
    }
  }

  [Fact]
  public void TheOldChargeCurrentLimitSensor_IsRetired() =>
    Assert.Contains("sensor.pv_control_battery_charge_current_limit", NetDeamon.apps.PVControl.PVControl.RetiredEntities);

  [Fact]
  public void TheApplyTariffNowSwitch_IsRetired_ItsAButton() =>
    Assert.Contains("switch.pv_control_tariff_apply_now", NetDeamon.apps.PVControl.PVControl.RetiredEntities);
}

/// <summary>HA's automation and script editors rewrite automations.yaml / scripts.yaml on every save and drop all
/// YAML comments, so the automations and the script (the HA files with a top-level alias) keep their notes in
/// <c>description:</c>. The package and the dashboard card aren't edited there and may keep comments.</summary>
public class HaFilesTests
{
  /// <summary>PVControl's HA files (paths).</summary>
  public static string[] HaFiles() => System.IO.Directory.GetFiles(System.IO.Path.Combine(ConfigKeys.Root(), "src", "PVControl", "HA"), "*.yaml");

  /// <summary>One of PVControl's HA files (its text).</summary>
  private static string HaFile(string name) => System.IO.File.ReadAllText(System.IO.Path.Combine(ConfigKeys.Root(), "src", "PVControl", "HA", name));

  /// <summary>The automation that fetches tomorrow's prices stops once the sensor PVControl reads has them (the condition
  /// itself was rendered against the live HA).</summary>
  [Fact]
  public void PriceFetch_WaitsForThePriceSensorPVControlReads()
  {
    foreach (var config in ConfigKeys.Files("PVControl"))
    {
      var sensor = System.Text.RegularExpressions.Regex.Match(System.IO.File.ReadAllText(config), @"^  CurrentImportPriceEntity: (\S+)", System.Text.RegularExpressions.RegexOptions.Multiline);
      Assert.True(sensor.Success, config);
      Assert.Contains($"state_attr('{sensor.Groups[1].Value}', 'data')", HaFile("PriceFetch.yaml"));
    }
  }

  [Fact]
  public void Health_NoMessageBetweenOkAndNotice()
  {
    // The levels without a message are the ones below degraded (the template itself was rendered against the live HA).
    var quiet = string.Join(", ", Enum.GetValues<HealthLevel>().Where(l => l < HealthLevel.degraded).Select(l => $"'{l}'"));
    var health = HaFile("Health.yaml");
    Assert.Contains($"trigger.id | default('') != 'LEVEL' or not (trigger.from_state.state | default('') in [{quiet}] and trigger.to_state.state in [{quiet}])", health);
    Assert.Contains("id: LEVEL", health);
  }

  [Fact]
  public void InverterSync_OneReapplyAtATime_AndInSyncClearsTheBlock()
  {
    // Live 2026-12-22: two HA restarts, several entities back at the same second -> 3 re-applies at once, 5 in all; the
    // flag stayed on for 93 min although the inverter was in sync 3 s later (review 2026-12-22). The templates themselves
    // were rendered against the live HA; here only that the pieces stay in place.
    var sync = HaFile("InverterSync.yaml");
    // judged when a queued run starts: the variables are an action, not the automation's own (rendered at the trigger)
    Assert.DoesNotContain("\nvariables:", sync.ReplaceLineEndings("\n"));
    Assert.StartsWith("actions:\n  - variables:\n", sync.ReplaceLineEndings("\n")[sync.ReplaceLineEndings("\n").IndexOf("actions:\n", StringComparison.Ordinal)..]);
    // a re-apply gets 30 s to show in the in-sync sensor before the next one
    Assert.Contains("fell_back: \"{{ command_ok and seq == applied_seq and applied_age_s > 30 and ", sync);
    Assert.True(sync.IndexOf("applied_age_s: >-", StringComparison.Ordinal) < sync.IndexOf("fell_back:", StringComparison.Ordinal));
    // 10 min in sync clear the count and the flag, also the flag alone
    var settled = sync[sync.IndexOf("settled: >-", StringComparison.Ordinal)..sync.IndexOf("- choose:", StringComparison.Ordinal)];
    Assert.Contains("int(0) > 0 or is_state('input_boolean.pv_control_inverter_sync_blocked', 'on')", settled);
    Assert.Contains("input_number.set_value", settled);
    Assert.Contains("input_boolean.turn_off", settled);
    // PVControl gone during a bulk charge under the import cap: Self Use, and the charge current back to the maximum
    var stale = sync[sync.IndexOf("value_template: \"{{ stale_manual }}\"", StringComparison.Ordinal)..sync.IndexOf("value_template: \"{{ new_version }}\"", StringComparison.Ordinal)];
    Assert.Contains("option: Self Use Mode", stale);
    Assert.True(stale.IndexOf("- delay:", StringComparison.Ordinal) < stale.IndexOf("number.set_value", StringComparison.Ordinal));   // after Manual Mode is left, as ApplyMode
    Assert.Contains("entity_id: number.solax_battery_charge_max_current", stale);
    Assert.Contains("value: \"{{ max_a }}\"", stale);
    Assert.Contains("max_a: \"{{ state_attr('sensor.pv_control_mode', 'max_current_a') | int(30) }}\"", sync);
  }

  [Fact]
  public void AutomationsAndScripts_HaveNoYamlComments()
  {
    var edited = HaFiles()
      .Select(f => (File: System.IO.Path.GetFileName(f), Lines: System.IO.File.ReadAllLines(f)))
      .Where(f => f.Lines.Any(l => l.StartsWith("alias:")))
      .ToList();
    Assert.Contains(edited, f => f.File == "InverterSync.yaml");
    Assert.Contains(edited, f => f.File == "ApplyMode.yaml");
    foreach (var (file, lines) in edited)
    {
      int i = Array.FindIndex(lines, l => l.TrimStart().StartsWith('#'));
      Assert.True(i < 0, $"{file}:{i + 1} has a YAML comment; HA drops it on the next GUI save, use description:");
    }
  }

  [Fact]
  public void TheModeMapping_IsTheSameInTheScriptTheSyncAndTheInSyncSensor()
  {
    // Which mode runs as VPP and which as a mode-8 loop is written three times (the script applies it, the sync
    // refreshes it, the in-sync sensor checks it); a mode changed in one only flips the sync (live 2026-11-20: grid_only
    // moved from VPP push 0 — PV curtailed to the house load — to the loop "Enabled No Discharge").
    var (apply, helpers, sync) = (HaFile("ApplyMode.yaml"), HaFile("InverterHelpers.yaml"), HaFile("InverterSync.yaml"));
    const string vppModes = "(mode in ['force_charge', 'force_charge_grid_only', 'force_discharge'] or (mode == 'grid_only' and not export_allowed))";
    Assert.All(new[] { apply, helpers, sync }, f => Assert.Contains(vppModes, f));
    const string loop = "'Enabled No Discharge' if mode == 'grid_only' and export_allowed else ('Negative Injection Price' if not export_allowed else 'Enabled Feedin Priority' if mode == 'feedin_priority' or not charge_enabled else 'Disabled') if mode in ['normal', 'feedin_priority'] else 'Disabled'";
    Assert.Contains(loop, apply);
    Assert.Contains(loop, helpers);
    Assert.Contains("(mode == 'grid_only' and export_allowed) or (mode in ['normal', 'feedin_priority']", sync);
    // export_allowed is defined before the line that uses it (HA evaluates the variables in order)
    Assert.True(apply.IndexOf("      export_allowed:", StringComparison.Ordinal) < apply.IndexOf(vppModes, StringComparison.Ordinal));
    Assert.True(helpers.IndexOf("{% set export_allowed", StringComparison.Ordinal) < helpers.IndexOf(vppModes, StringComparison.Ordinal));
    Assert.True(sync.IndexOf("  export_allowed:", StringComparison.Ordinal) < sync.IndexOf(vppModes, StringComparison.Ordinal));
  }

  [Fact]
  public void ShavesDirect_IsTheScriptsVppDirectSet_WithoutBulkAndDischarge()
  {
    // The fourth copy of the mapping (review 2026-12-18): C# shaves by the direct command exactly where the script runs
    // VPP mode 8 direct, except bulk (Manual Mode) and force_discharge (discharging anyway). VppDirect restates the
    // vppModes line the mapping test above finds in all three HA files — change both together.
    static bool VppDirect(InverterModes m, bool export) =>
      m is InverterModes.force_charge or InverterModes.force_charge_grid_only or InverterModes.force_discharge
      || (m == InverterModes.grid_only && !export);
    foreach (var mode in Enum.GetValues<InverterModes>())
      foreach (bool bulk in new[] { false, true })
        foreach (bool export in new[] { false, true })
          Assert.Equal(VppDirect(mode, export) && !(bulk && mode == InverterModes.force_charge) && mode != InverterModes.force_discharge,
            InverterCommand.ShavesDirect(mode, bulk, export));
  }

  [Fact]
  public void TheImportLimitsFallback_IsTheParkedLimit()
  {
    // The parked import limit (MaxShaveLimitW) is written as a number in the HA files too: where the attribute is missing
    // they must park at the same value (review 2026-12-18: fallback numbers repeated).
    Assert.Contains($"'import_limit_w') | int({ImportCapGuard.MaxShaveLimitW})", HaFile("ApplyMode.yaml"));
    Assert.Contains($"c if c > 0 else {ImportCapGuard.MaxShaveLimitW}", HaFile("ImportLimit.yaml"));
  }

  [Fact]
  public void Mode8_PushPowerZero_RunTimeAndVppOff_InBothPaths()
  {
    // solax-modbus 2026.12.01: "Enabled No Discharge" (grid_only) adds number.solax_remotecontrol_push_mode_power_8_9
    // to its result as a charge bias; a leftover −8000 W (live 2026-12-09) would have charged the battery from the grid.
    var apply = HaFile("ApplyMode.yaml");
    int loopStart = apply.IndexOf("value_template: \"{{ loop != 'Disabled' }}\"", StringComparison.Ordinal);
    int trigger = apply.IndexOf("entity_id: button.solax_powercontrolmode8_trigger", StringComparison.Ordinal);
    int bias = apply.IndexOf("entity_id: number.solax_remotecontrol_push_mode_power_8_9\n", StringComparison.Ordinal);
    Assert.True(loopStart >= 0 && trigger > loopStart, "loop path not found");
    Assert.InRange(bias, loopStart, trigger);
    Assert.StartsWith("            data:\n              value: 0\n", apply[(apply.IndexOf('\n', bias) + 1)..]);

    // solax-modbus 2026.12.01 fills mode 8's 0xA6/0xA7 from the timeout and the next-motion select (default: Mode 6,
    // self-consume): both paths set the run time and "VPP Off" before mode 8 starts; the renamed old entities are gone.
    int timeout = apply.IndexOf("entity_id: number.solax_remotecontrol_timeout\n", StringComparison.Ordinal);
    int motion = apply.IndexOf("entity_id: select.solax_inverter_remotecontrol_timeout_next_motion_mode_1_9", StringComparison.Ordinal);
    Assert.InRange(timeout, loopStart, trigger);
    Assert.InRange(motion, loopStart, trigger);
    int directStart = apply.IndexOf("entity_id: select.solax_remote_control_power_control_mode_direct\n            data:\n              option: Individual Setting - Duration Mode", StringComparison.Ordinal);
    Assert.InRange(apply.IndexOf("entity_id: number.solax_remote_control_direct_timeout_mode_8", StringComparison.Ordinal), trigger, directStart);
    int directMotion = apply.IndexOf("entity_id: select.solax_remote_control_direct_next_motion_mode_8", StringComparison.Ordinal);
    Assert.InRange(directMotion, trigger, directStart);
    foreach (var at in new[] { motion, directMotion })
      Assert.StartsWith("            data:\n              option: VPP Off\n", apply[(apply.IndexOf('\n', at) + 1)..]);
    Assert.DoesNotContain("remotecontrol_duration_8_direct", apply);
    Assert.DoesNotContain("remotecontrol_timeout_8_9_direct", apply);
  }

  [Fact]
  public void NoHaFile_ReadsAPriceSensorAsZeroWhenUnknown()
  {
    // A PVControl price sensor is unknown when there is no valid price (PVControlCommon.UnknownState); `| float(0)`
    // would turn that into a price of 0 (the mode notification: "Price: 0.0 €/kWh"). Check with is_number instead.
    var price = new System.Text.RegularExpressions.Regex(@"pv_control_current_\w*price\w*[""']?\s*\)?\s*\|\s*float\(0\)");
    foreach (var f in HaFiles())
    {
      var lines = System.IO.File.ReadAllLines(f);
      int i = Array.FindIndex(lines, l => price.IsMatch(l));
      Assert.True(i < 0, $"{System.IO.Path.GetFileName(f)}:{i + 1} reads a price sensor with float(0)");
    }
    Assert.Matches(price, @"{{ states(""sensor.pv_control_current_import_price_brutto"") | float(0) | round(3) }}");   // the old line
    Assert.Matches(price, "{{ states('sensor.pv_control_current_market_price') | float(0) }}");
  }

  [Fact]
  public void BatteryShaving_TheLimitAutomation_TheShortRunTime_AndTheLoopLimit()
  {
    var (limit, apply, sync, deploy) = (HaFile("ImportLimit.yaml"), HaFile("ApplyMode.yaml"),
      HaFile("InverterSync.yaml"), System.IO.File.ReadAllText(System.IO.Path.Combine(ConfigKeys.Root(), "deploy", "deploy.py")));
    // the automation is deployed, writes the loops' limit from import_limit_w, only while a loop runs, the cap when PV Control is stale
    Assert.Contains("'1793042000003': 'ImportLimit.yaml'", deploy);
    Assert.Contains("attribute: import_limit_w", limit);
    Assert.Contains("entity_id: number.solax_remotecontrol_import_limit", limit);
    Assert.Contains("not is_state('select.solax_remotecontrol_power_control_mode', 'Disabled')", limit);
    Assert.Contains("if cycle_age_s < 120 else cap_w", limit);
    // ApplyMode starts a loop with the same limit
    Assert.Contains("state_attr('sensor.pv_control_mode', 'import_limit_w')", apply);
    // the No-Discharge loop (it discharges only for the shaving) shaves down to the absolute minimum, not the preferred one
    Assert.Contains("'shave_floor_pct' if loop == 'Enabled No Discharge' else 'min_soc_pct'", apply);
    // a direct discharge for the cap runs 180 s, refreshed after 60 s: it ends within 3 min if PV Control stops
    Assert.Contains("duration_s: \"{{ 180 if shaving else 1200 }}\"", sync);
    Assert.Contains("{{ c if c > 0 else 30000 }}", limit);   // never 0 (that would shave every import)
    Assert.Contains("applied_age_s > (60 if shaving else 600)", sync);
    Assert.Equal(3, System.Text.RegularExpressions.Regex.Matches(sync, "action: script.pv_control_apply_mode").Count);
    Assert.Equal(3, System.Text.RegularExpressions.Regex.Matches(sync, "duration_s: \"\\{\\{ duration_s }}\"").Count);
  }
}
