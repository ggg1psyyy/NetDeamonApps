using NetDeamon.apps;
using NetDeamon.apps.PVControl;
using NetDeamon.apps.PVControl.Managers;
using NetDeamon.apps.PVControl.Optimizer;
using NetDeamon.apps.PVControl.Predictions;
using NetDeamon.apps.PVControl.Simulator;
using Xunit;

namespace NetDeamonApps.Tests;

/// <summary>
/// An unavailable sensor is unknown, never a number (review 2026-12-22): a car's level read as 0 % (charged for its whole
/// capacity), today's PV energy as 0 Wh (no PV left for the day), a charger's last power held for as long as it was gone.
/// Live: an HA restart left the car's level unavailable for 251 s (2026-12-22 09:08). Where HouseEnergy reads them
/// (ReadPowers, PvPredictionWh, FindLoadWindow's "Level unknown") it needs live HA: not unit tested.
/// </summary>
public class UnavailableSensorTests
{
  static readonly DateTime T0 = new(2026, 12, 22, 9, 8, 0);

  [Fact]
  public void AveragePower_ASilentSensorHolds_AnUnavailableOneLeavesWithTheWindow()
  {
    var t = T0;
    var avg = new RunningIntAverage(TimeSpan.FromMinutes(2), () => t);
    avg.AddValue(11_000);
    t = t.AddMinutes(30);
    Assert.Equal((11_000, 11_000), (avg.Average, avg.Latest));     // unchanged for half an hour: still drawing

    avg.AddValue(null);                                          // unavailable; every cycle again
    t = t.AddMinutes(1);
    avg.AddValue(null);
    Assert.Equal((11_000, 11_000), (avg.Average, avg.Latest));     // a short dropout is bridged
    t = t.AddMinutes(1).AddSeconds(1);
    Assert.Equal((null, null), (avg.Average, avg.Latest));         // longer than the window: unknown
    Assert.Equal(0, avg.GetAverage());

    avg.AddValue(400);
    t = t.AddSeconds(30);
    Assert.Equal((400, 400), (avg.Average, avg.Latest));
  }

  [Fact]
  public void PvEnergyToday_Unavailable_KeepsTheLastReadingAndItsTime()
  {
    var t = new DateTime(2026, 12, 22, 12, 0, 0);
    var counter = new CounterInterpolator(100);
    Assert.Equal((0, t.Date), counter.Today(t, null));             // nothing read today: nothing known since midnight
    Assert.Equal((3600, t), counter.Today(t, 3600));
    Assert.Equal((3600, t), counter.Today(t.AddMinutes(40), null));
    Assert.Equal((3900, t.AddMinutes(41)), counter.Today(t.AddMinutes(41), 3900));
    Assert.Equal((0, t.Date.AddDays(1)), counter.Today(t.Date.AddDays(1).AddHours(8), null));   // yesterday's doesn't count
  }

  [Fact]
  public void PvDayRatio_CounterUnavailable_StaysAsLastMeasured()
  {
    // 400 Wh a quarter forecast from 08:00, half of it delivered until noon.
    var day = T0.Date;
    var raw = Enumerable.Range(0, 96).ToDictionary(i => day.AddMinutes(15 * i), i => i is >= 32 and < 64 ? 400 : 0);
    var (noon, later, evening) = (day.AddHours(12), day.AddHours(13), day.AddHours(15));
    int At(int wh, DateTime now, DateTime? readAt) =>
      NetEnergyPrediction.WithRunningAvgCorrection(raw, 0, wh, now, nearTerm: false, readAt: readAt)[evening];

    Assert.Equal(200, At(3200, noon, null));
    Assert.Equal(200, At(3200, later, noon));                    // gone since noon: the ratio of noon
    Assert.True(At(3200, later, null) < 170);                    // without the reading's time it fell with every minute
    Assert.Equal(0, At(0, later, null));                         // as it was: unavailable = 0 Wh so far, no PV left today
    Assert.Equal(400, At(0, later, day));                        // nothing read today: the forecast as it is
    Assert.Equal(200, NetEnergyPrediction.ForARunningSession(raw, 0, 3200, later, noon)[evening]);
  }

  [Theory]
  [InlineData("609", 609)]
  [InlineData("609.4", 609)]      // the import cap read whole numbers only: blind on a decimal
  [InlineData("unavailable", null)]
  [InlineData(null, null)]
  public void Reading_OneForAllSensors(string? state, int? expected) =>
    Assert.Equal(expected, new FakeHa().Entity("sensor.house_load", state).Reading());

  [Theory]
  [InlineData(1500, 0, 1500)]
  [InlineData(12_000, 11_000, 1000)]
  [InlineData(600, 11_000, 0)]        // the car just stopped, its own sensor says so a moment later
  [InlineData(null, 11_000, null)]
  public void BaseLoad_NeverNegative_UnknownWithoutAReading(int? houseW, int loadsW, int? expected) =>
    Assert.Equal(expected, HouseEnergy.BaseLoadW(houseW, loadsW));

  [Fact]
  public void LoadLevel_HeldThroughADropout_ThenUnknown_NeverZero()
  {
    var ha = new FakeHa();
    var load = Load(ha.Entity("sensor.car_soc", "62"));
    Assert.Equal(62, load.LevelAt(T0));
    ha.States["sensor.car_soc"] = "unavailable";
    Assert.Equal(62, load.LevelAt(T0.AddSeconds(251)));          // the HA restart
    Assert.Equal(62, load.LevelAt(T0 + SchedulableLoadRuntime.LevelHold));
    Assert.Null(load.LevelAt(T0 + SchedulableLoadRuntime.LevelHold + TimeSpan.FromSeconds(1)));
    ha.States["sensor.car_soc"] = "63";
    Assert.Equal(63, load.LevelAt(T0.AddHours(1)));

    Assert.Null(Load(ha.Entity("sensor.other")).LevelAt(T0));    // never read
  }

  [Fact]
  public void LoadLevel_HeldOverARestartToo()
  {
    // HA restarting restarts PVControl with it, minutes before the car's sensor is back: a session running on would have
    // stopped as "Level unknown".
    var ha = new FakeHa();
    var before = Load(ha.Entity("sensor.car_soc", "62"));
    before.LevelAt(T0);
    var state = RestoreState.FromJson<LoadSessionState>(RestoreState.ToJson(LoadSessionState.Of(before)))!;

    var after = Load(ha.Entity("sensor.car_soc", "unavailable"));
    state.ApplyTo(after, T0.AddMinutes(3));
    Assert.Equal(62, after.LevelAt(T0.AddMinutes(3)));
    Assert.Null(after.LevelAt(T0.AddMinutes(16)));               // since the reading, not since the start

    var read = Load(ha.Entity("sensor.car_soc", "64"));
    read.LevelAt(T0.AddMinutes(3));
    state.ApplyTo(read, T0.AddMinutes(3));
    Assert.Equal(64, read.LastLevel);                            // what was read since counts
    // A state published before the level was in it: none.
    Assert.Null(RestoreState.FromJson<LoadSessionState>("{\"ChargeNow\":false,\"Sessions\":[]}")!.Level);
  }

  [Fact]
  public void CurrentLevel_TheLastKnownOne_ForAnEmergency()
  {
    var ha = new FakeHa();
    var load = Load(ha.Entity("sensor.car_soc", "62"));
    load.LevelAt(DateTime.Now.AddHours(-2));
    ha.States["sensor.car_soc"] = "unavailable";
    Assert.Null(load.LevelAt(DateTime.Now));
    Assert.Equal(62, load.CurrentLevel);
  }

  [Fact]
  public void MayBeDrawing_WithoutAMeasurementThePlansWordCounts()
  {
    // The battery is held for a grid session while the load draws (LiveLoadHold): an unknown power doesn't end the hold.
    var t = T0;
    var load = Load(null);
    Assert.Equal((false, true), (load.IsDrawingPower, load.MayBeDrawing));     // no power sensor at all
    load.PowerAverage = new RunningIntAverage(TimeSpan.FromMinutes(2), () => t);
    Assert.Equal((false, true), (load.IsDrawingPower, load.MayBeDrawing));     // unavailable since the start
    load.PowerAverage.AddValue(0);
    Assert.Equal((false, false), (load.IsDrawingPower, load.MayBeDrawing));    // measured: not drawing
    load.PowerAverage.AddValue(null);
    t = t.AddMinutes(3);
    Assert.Equal((false, true), (load.IsDrawingPower, load.MayBeDrawing));
    load.PowerAverage.AddValue(7000);
    Assert.Equal((true, true), (load.IsDrawingPower, load.MayBeDrawing));
  }

  [Fact]
  public void LoadPower_NotMeasured_ItsUsualPowerWhileSwitchedOn()
  {
    // Taken out of the house load and put back with the same number; counted by the import cap (a starting load's
    // reserve is then 0: not twice).
    var t = T0;
    var load = Load(null);
    load.LearnedPower = 11_000;
    load.ObserveSwitch(true, T0);
    Assert.Equal(0, load.PowerW(latest: true));                    // no power sensor: its draw stays in the house load
    load.PowerAverage = new RunningIntAverage(TimeSpan.FromMinutes(2), () => t);
    load.PowerAverage.AddValue(9_000);
    Assert.Equal((9_000, 9_000), (load.PowerW(true), load.PowerW(false)));
    load.PowerAverage.AddValue(null);
    t = t.AddMinutes(3);
    Assert.Equal((11_000, 11_000), (load.PowerW(true), load.PowerW(false)));
    Assert.Equal(1_000, HouseEnergy.BaseLoadW(12_000, load.PowerW(true)));
    Assert.Equal(0, NetDeamon.apps.PVControl.ImportCap.ImportCapGuard.StartingReserveW(load.LearnedPowerW, load.PowerW(true)));
    load.ObserveSwitch(false, t);                                  // switched off (also by the cap's pause): none
    Assert.Equal(0, load.PowerW(true));
  }

  [Fact]
  public void NetPv_AnUnknownHouseLoad_LeavesNoneFree()
  {
    Assert.Equal(3_500, HouseEnergy.NetPvW(4_000, 500));
    Assert.Equal(0, HouseEnergy.NetPvW(4_000, null));
  }

  [Fact]
  public void WarmWater_NoTankTemperature_ThePlanAndTheRequestWait()
  {
    // The heat pump's sensors drop out together: the plan was replaced by an empty one and the replan request used up —
    // the house simulation went on without the heating until the next reason (review 2026-12-22).
    var ha = new FakeHa();
    var config = new NetDeamon.apps.PVControl.WarmWater.WarmWaterConfig
    {
      TemperatureEntity = ha.Entity("sensor.tank", "unavailable"), HeatingActiveEntity = ha.Entity("binary_sensor.heating", "off"),
      OneTimeActiveEntity = ha.Entity("binary_sensor.one_time", "off"), OneTimeSetpointEntity = ha.Entity("number.one_time", "50"),
      OneTimeSwitchEntity = ha.Entity("switch.one_time", "off"),
    };
    var ww = new NetDeamon.apps.PVControl.WarmWater.WarmWaterController(config);
    var input = ForecastSnapshot.FromBytes(System.IO.File.ReadAllBytes(System.IO.Path.Combine(
      AppContext.BaseDirectory, "Data", "forecast_snapshot_2026-12-16_1245.json.gz"))).ToInput();
    var baseline = EnergySimulator.Simulate(input);
    ww.Replan(input, baseline, input.StartTime, "first plan");
    Assert.Null(ww.LastPlan);                                           // still due
    ha.States["sensor.tank"] = "45.0";
    ww.Replan(input, baseline, input.StartTime, "first plan");
    Assert.Equal(input.StartTime, ww.LastPlan);
    var plan = ww.Plan;
    ha.States["sensor.tank"] = "unavailable";
    ww.Replan(input, baseline, input.StartTime.AddMinutes(5), "prices updated");
    Assert.Same(plan, ww.Plan);
    Assert.Equal((input.StartTime, "first plan"), (ww.LastPlan!.Value, ww.LastPlanReason));
  }

  static SchedulableLoadRuntime Load(NetDaemon.HassModel.Entities.Entity? level) =>
    new(new SchedulableLoadConfig { Name = "EV", CurrentLevelEntity = level! });
}
