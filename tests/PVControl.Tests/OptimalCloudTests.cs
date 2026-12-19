using System;
using System.Collections.Generic;
using System.Linq;
using NetDeamon.apps;
using NetDeamon.apps.PVControl;
using NetDeamon.apps.PVControl.Predictions;
using NetDeamon.apps.PVControl.Simulator;
using Xunit;

namespace NetDeamonApps.Tests;

/// <summary>
/// A cloud over a running Optimal session is bridged by the battery (the user, 2026-12-19: short clouds always are).
/// Constructed summer day: PV a sine 05:00–21:00 with a 5-kW peak, the house 400 W, an EV of 3.7 kW running since 11:00
/// on Optimal; at 12:05 a cloud of c minutes (PV at 10 %) lowers the live 15-min PV average and today's energy so far.
/// The forecast goes through the live correction as in <see cref="HouseEnergy.PvPredictionWh"/>, the session is judged
/// by <see cref="HouseEnergy.OptimalHolds"/> (the longest end that holds, as Optimal's FindMax). A running session is
/// judged without the short-term correction (<c>nearTerm: false</c>, HouseEnergy.RunOptimalRuleset; the ruleset itself
/// reads live HA — not unit tested).
/// </summary>
public class OptimalCloudTests : TestBase
{
  static readonly DateTime Day = new(2026, 6, 21);
  static readonly DateTime Now = Day.AddHours(12).AddMinutes(5);
  const int CapacityWh = 11_520, PeakW = 5_000, HouseW = 400, EvW = 3_700;

  static double PvW(DateTime t)
  {
    double h = t.TimeOfDay.TotalHours;
    return h is < 5 or > 21 ? 0 : PeakW * Math.Sin(Math.PI * (h - 5) / 16);
  }

  /// <summary>The forecast, Wh per quarter (the quarter's mid power), three days.</summary>
  static Dictionary<DateTime, int> Forecast()
  {
    var d = new Dictionary<DateTime, int>();
    for (var t = Day; t < Day.AddDays(3); t = t.AddMinutes(15))
      d[t] = (int)(PvW(t.AddMinutes(7.5)) / 4);
    return d;
  }

  static SimulationInput Input(int soc) => Input(soc, Now);

  static SimulationInput Input(int soc, DateTime now)
  {
    var prices = Enumerable.Range(0, 72).Select(h => new PriceTableEntry(Day.AddHours(h), Day.AddHours(h + 1), 0.25f)).ToList();
    return new SimulationInput
    {
      StartTime = now, StartSocPercent = soc, BatteryCapacityWh = CapacityWh,
      AbsoluteMinSocPercent = 10, PreferredMinSocPercent = 20, EnforcePreferredSoc = false,
      MaxChargePowerAmps = 30, InverterEfficiency = 0.9f,
      ImportPrices = prices, ExportPrices = prices.Select(p => p with { Price = 0.08f }).ToList(),
      LoadPredictionWh = Forecast().Keys.ToDictionary(t => t, _ => HouseW / 4), PVPredictionWh = Forecast(),
      ExtraLoads = [], EnableCheapForceCharge = false, OpportunisticDischarge = false, ForceChargeMaxPrice = 0.15f,
      ForceChargeTargetSocPercent = 95, CurrentMode = new InverterState(InverterModes.normal),
    };
  }

  /// <summary>The forecast as the plan sees it at 12:05 after a cloud of <paramref name="cloudMin"/> minutes.</summary>
  static Dictionary<DateTime, int> Corrected(double cloudMin, bool nearTerm) => Corrected(Now, cloudMin, nearTerm);

  /// <summary>The forecast as the plan sees it at <paramref name="now"/> under a cloud for the last
  /// <paramref name="cloudMin"/> minutes.</summary>
  static Dictionary<DateTime, int> Corrected(DateTime now, double cloudMin, bool nearTerm)
  {
    var raw = Forecast();
    int avgW = (int)(PvW(now) * (1 - 0.9 * Math.Min(cloudMin, 15) / 15));
    int soFarWh = (int)(raw.Where(k => k.Key < now).Sum(k => k.Value * TimeRange.SlotFraction(k.Key, Day, now))
                        - 0.9 * PvW(now.AddMinutes(-cloudMin / 2)) * cloudMin / 60);
    return NetEnergyPrediction.WithRunningAvgCorrection(raw, avgW, soFarWh, now, nearTerm);
  }

  /// <summary>The longest session end of the running EV that still holds; null = it stops.</summary>
  static DateTime? LongestEnd(int soc, double cloudMin, bool nearTerm, bool priority = false) =>
    LongestEnd(soc, Now, cloudMin, nearTerm, priority);

  static DateTime? LongestEnd(int soc, DateTime now, double cloudMin, bool nearTerm, bool priority = false)
  {
    var input = Input(soc, now).WithPvPrediction(Corrected(now, cloudMin, nearTerm));
    var without = EnergySimulator.Simulate(input);
    DateTime? best = null;
    for (var end = now.FloorToQuarterHour().AddMinutes(15); end <= Day.AddHours(20); end = end.AddMinutes(15))
    {
      var ev = new ExtraLoad { Name = "EV", Priority = 10, StartTime = Day.AddHours(11), EndTime = end, PowerW = EvW };
      var sim = input.SimulateWith(ev);
      if (priority ? HouseEnergy.PriorityHolds(sim, without) : HouseEnergy.OptimalHolds(sim, without)) best = end;
    }
    return best;
  }

  [Fact]
  public void FifteenMinuteCloud_AtLowSoc_TheRunningSessionGoesOn()
  {
    // with the short-term correction: the session ends at the next quarter (12:15)
    Assert.True(LongestEnd(30, 15, nearTerm: true) <= Day.AddHours(12).AddMinutes(30));
    // as a running session is judged: on until the afternoon
    Assert.True(LongestEnd(30, 15, nearTerm: false) >= Day.AddHours(16));
  }

  [Fact]
  public void ADullerDay_StillShortensTheRunningSession()
  {
    // the day ratio stays: the cloud's missing energy counts for the rest of today
    var clear = LongestEnd(30, 0, nearTerm: false);
    var cloudy = LongestEnd(30, 15, nearTerm: false);
    Assert.NotNull(clear);
    Assert.True(cloudy < clear, $"{cloudy:HH:mm} vs {clear:HH:mm}");
  }

  [Fact]
  public void WithoutTheNearTerm_TheLiveAverageDoesntCount()
  {
    var raw = Forecast();
    var sunny = NetEnergyPrediction.WithRunningAvgCorrection(raw, 5_000, 20_000, Now, nearTerm: false);
    var cloudy = NetEnergyPrediction.WithRunningAvgCorrection(raw, 300, 20_000, Now, nearTerm: false);
    Assert.Equal(sunny, cloudy);
    // with it the next hour follows the cloud
    Assert.True(NetEnergyPrediction.WithRunningAvgCorrection(raw, 300, 20_000, Now)[Now.FloorToQuarterHour()] < sunny[Now.FloorToQuarterHour()]);
  }

  /// <summary>A cloud that stays from 12:00 (PV at 10 %): the clock stepped in quarters, the battery drained by the EV
  /// and the house; when the running session stops (no end holds) and at what SoC — or the stop floor (15 %).</summary>
  static (DateTime At, int Soc) StopUnderAPersistentCloud(int startSoc, bool nearTerm, bool priority = false)
  {
    int floor = priority ? 20 : 15;   // Priority's live gate: the preferred minimum; Optimal's stop floor: preferred − 10 %, ≥ absolute + 5
    var cloudStart = Day.AddHours(12);
    double energyWh = startSoc / 100.0 * CapacityWh;
    for (var now = cloudStart.AddMinutes(5); now < Day.AddHours(20); now = now.AddMinutes(15))
    {
      int soc = (int)(energyWh * 100 / CapacityWh);
      if (soc < floor || LongestEnd(soc, now, (now - cloudStart).TotalMinutes, nearTerm, priority) is null) return (now, soc);
      energyWh -= (EvW + HouseW - 0.1 * PvW(now.AddMinutes(7.5))) / 4 / 0.95;
    }
    return (Day.AddHours(20), (int)(energyWh * 100 / CapacityWh));
  }

  [Theory]
  [InlineData(30)]
  [InlineData(50)]
  [InlineData(70)]
  [InlineData(90)]
  public void PersistentCloud_TheSessionStillStops_AroundTheStopFloor(int startSoc)
  {
    // 2026-12-19 measured: with the short-term part it stopped at 20–25 % (12:20…14:05), without it at 13–20 %
    // (12:35…14:20) — the slow day ratio or Optimal's stop floor (15 %) ends it, within ~2.5 h of a cloud that stays
    var (at, soc) = StopUnderAPersistentCloud(startSoc, nearTerm: false);
    Assert.True(at < Day.AddHours(15), $"{at:HH:mm}");
    Assert.True(soc >= 13, $"{soc} %");
  }

  [Theory]
  [InlineData(30)]
  [InlineData(60)]
  [InlineData(90)]
  public void Priority_TheSameForecast_AndOptimalBuildsOnIt(int soc)
  {
    // the user, 2026-12-19: no mode checks the same thing differently — Priority judges a running session on the same
    // forecast (FindMax), Optimal is Priority's check plus 100 % today: never longer than Priority's
    foreach (double cloud in new[] { 0.0, 15 })
    {
      var priority = LongestEnd(soc, cloud, nearTerm: false, priority: true);
      var optimal = LongestEnd(soc, cloud, nearTerm: false);
      Assert.NotNull(priority);
      Assert.True(optimal is null || optimal <= priority, $"{optimal:HH:mm} vs {priority:HH:mm}");
    }
  }

  [Fact]
  public void Priority_FifteenMinuteCloud_AtLowSoc_TheRunningSessionGoesOn()
  {
    // 2026-12-19 measured: 12:15 with the short-term part, 17:45 without
    Assert.True(LongestEnd(30, 15, nearTerm: true, priority: true) <= Day.AddHours(12).AddMinutes(30));
    Assert.True(LongestEnd(30, 15, nearTerm: false, priority: true) >= Day.AddHours(17));
  }

  [Theory]
  [InlineData(30)]
  [InlineData(50)]
  [InlineData(70)]
  [InlineData(90)]
  public void PersistentCloud_Priority_RunsToItsSocFloor(int startSoc)
  {
    // 2026-12-19 measured: with the short-term part it stopped at 20–25 %, without it at the gate (20 %; the quarter
    // steps of ~8 % overshoot to 13–20 % — the live gate stops within a cycle), within ~2.5 h
    var (at, soc) = StopUnderAPersistentCloud(startSoc, nearTerm: false, priority: true);
    Assert.True(at < Day.AddHours(15), $"{at:HH:mm}");
    Assert.True(soc <= 20, $"{soc} %");
  }
}
