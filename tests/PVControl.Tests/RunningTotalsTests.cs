using NetDaemon.HassModel;
using NetDaemon.HassModel.Entities;
using NetDeamon.apps.PVControl;
using NetDeamon.apps.PVControl.Managers;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reactive.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Xunit;

namespace NetDeamonApps.Tests;

/// <summary>
/// The totals PVControl keeps (<see cref="RunningTotal"/>, <see cref="TotalStore"/>) and the start without price data
/// (<see cref="NetDeamon.apps.PVControl.PVControl.ConfigurationErrors"/>). Live 2026-12-07, a power cut: at 12:07:07 the import sums went on from
/// 0 (HA had restored 1103.51 €, PVControl's cache still read "unavailable" — the sum was HA's state plus the step, an
/// unreadable state counted as 0); at 18:33 the broker's retained totals were 17 minutes old; at 18:34 the price sensors
/// had no data yet, the constructor threw and PVControl stayed down. Publishing and the HA reads in PVControl aren't unit
/// tested.
/// </summary>
public class RunningTotalsTests : IDisposable
{
  const string Import = "sensor.pv_control_sum_import_cost_brutto";
  const string Meter = "sensor.pv_control_heatpump_total_cost";
  readonly string _dir = Path.Combine(Path.GetTempPath(), "totals-" + Guid.NewGuid().ToString("N"));
  string FilePath => Path.Combine(_dir, TotalStore.FileName);

  public RunningTotalsTests() => Directory.CreateDirectory(_dir);
  public void Dispose() => Directory.Delete(_dir, recursive: true);

  TotalStore SavedWith(params (string Id, double Value)[] values)
  {
    var store = new TotalStore(FilePath);
    foreach (var (id, v) in values)
      store.Track(new RunningTotal(id)).Seed(v);
    Assert.Null(store.Save());
    return new TotalStore(FilePath);
  }

  [Fact]
  public void TheDec7Start_AnUnavailableStateNeverStartsTheSumAtZero()
  {
    // No file (the first start with it), HA's state still "unavailable" when the first import step books.
    var store = new TotalStore(FilePath);
    var sum = store.Track(new RunningTotal(Import));
    Assert.False(store.SeedFromHa(sum, "unavailable"));
    sum.Add(0.0265);                                  // 12:07:07: 0.1 kWh at 0.2654
    Assert.False(store.SeedFromHa(sum, "unavailable"));
    Assert.Null(sum.Value);                           // not published, not saved
    Assert.True(store.SeedFromHa(sum, "1103.5145"));  // HA's restored state arrives
    Assert.Equal(1103.541, sum.Value!.Value, 3);      // the step on top, nothing lost
  }

  [Fact]
  public void TheFileWins_OverHAsOlderState()
  {
    // 18:33: the broker held the 18:07 totals; the file has the last one written.
    var store = SavedWith((Meter, 74.878));
    var meter = store.Track(new RunningTotal(Meter, 0, 1_000_000));
    store.SeedFromHa(meter, "74.804016");
    Assert.Equal(74.878, meter.Value!.Value, 6);
  }

  [Theory]
  [InlineData("unknown")]
  [InlineData("unavailable")]
  [InlineData("None")]
  [InlineData(null)]
  [InlineData("")]
  public void NotANumber_NeverASeed(string? state) => Assert.Null(NetDeamon.apps.HaState.Number(state));

  [Fact]
  public void NoFile_HAsNumberSeeds()
  {
    var store = new TotalStore(FilePath);
    Assert.False(store.FileExisted);
    var sum = store.Track(new RunningTotal(Import));
    Assert.True(store.SeedFromHa(sum, "1106.27"));
    Assert.Equal(1106.27, sum.Value!.Value, 6);
  }

  [Fact]
  public void ANewTotal_StartsAtZero_WhenTheFileExistsOrHAHasSettled()
  {
    var store = SavedWith((Import, 1106.27));
    var added = store.Track(new RunningTotal("sensor.pv_control_new_total_cost"));
    Assert.True(store.SeedFromHa(added, "unknown"));      // the file existed and doesn't have it: a new total
    Assert.Equal(0, added.Value!.Value);

    var fresh = new TotalStore(Path.Combine(_dir, "none.json"));
    var t = fresh.Track(new RunningTotal(Import));
    Assert.False(fresh.SeedFromHa(t, "unavailable"));     // HA may still be starting: wait
    t.Add(0.5);
    fresh.Settled = true;
    Assert.True(fresh.SeedFromHa(t, "unavailable"));      // settled and still none: a new one
    Assert.Equal(0.5, t.Value!.Value, 6);
  }

  [Fact]
  public void TheBatterysAverageCost_KeptInTheFile_ReplacedNotSummed_OnlyPlausible()
  {
    // From HA's state alone: unavailable at the start priced the stored energy at 0 (review 2026-12-22).
    const string Avg = "sensor.pv_control_battery_avg_cost_per_kwh";
    RunningTotal Average() => new(Avg, CostTracker.BatteryAvgCostMinEurPerKwh, CostTracker.BatteryAvgCostMaxEurPerKwh);
    var first = SavedWith((Import, 1106.27));                 // a file from before: HA's value
    var avg = first.Track(Average());
    Assert.False(first.SeedFromHa(avg, "unavailable"));       // not 0 € as for a new sum: it waits
    Assert.True(first.SeedFromHa(avg, "0.1534"));
    avg.Set(0.1712);
    avg.Set(7);                                               // out of range: ignored
    Assert.Equal(0.1712, avg.Value!.Value, 6);
    Assert.Null(first.Save());

    var next = new TotalStore(FilePath);
    var back = next.Track(Average());
    next.SeedFromHa(back, "unavailable");
    Assert.Equal(0.1712, back.Value!.Value, 6);
  }

  [Fact]
  public void EmptyOrCorruptFile_CountsAsMissing()
  {
    File.WriteAllText(FilePath, "");
    Assert.False(new TotalStore(FilePath).FileExisted);
    File.WriteAllText(FilePath, "{\"sensor.x\": ");
    var store = new TotalStore(FilePath);
    Assert.False(store.FileExisted);
    var sum = store.Track(new RunningTotal(Import));
    Assert.False(store.SeedFromHa(sum, "unavailable"));   // not a new total: it waits
  }

  [Fact]
  public void Save_RoundTrip_UnknownTotalsNotWritten_OthersKept()
  {
    var store = SavedWith((Import, 1106.27), ("sensor.pv_control_retired_total_cost", 3.5));
    var sum = store.Track(new RunningTotal(Import));
    sum.Add(0.25);
    var waiting = store.Track(new RunningTotal("sensor.pv_control_waiting"));
    Assert.False(waiting.Known);
    Assert.Null(store.Save());
    var back = TotalStore.Load(FilePath)!;
    Assert.Equal(1106.52, back[Import], 6);
    Assert.Equal(3.5, back["sensor.pv_control_retired_total_cost"], 6);   // a total not tracked now stays in the file
    Assert.False(back.ContainsKey("sensor.pv_control_waiting"));
    Assert.False(File.Exists(FilePath + ".tmp"));
  }

  [Fact]
  public void ParallelHandlers_EverySaveWorks_TheFileStaysReadable()
  {
    // The three heat pump meters, import and export are separate subscriptions: their bookings run in parallel.
    var store = new TotalStore(FilePath);
    var totals = Enumerable.Range(0, 5).Select(i => store.Track(new RunningTotal($"sensor.t{i}"))).ToList();
    totals.ForEach(t => t.Seed(1));
    var errors = new System.Collections.Concurrent.ConcurrentBag<string>();
    Parallel.For(0, 200, i =>
    {
      store.Track(new RunningTotal($"sensor.late{i % 7}"));   // a registration during the bookings
      if (store.Save() is { } e) errors.Add(e);
    });
    Assert.Empty(errors);
    Assert.Equal(5, TotalStore.Load(FilePath)!.Count);
  }

  [Fact]
  public void AnImplausibleValue_IsNoStartValue()
  {
    var store = SavedWith((Meter, -5));
    var meter = store.Track(new RunningTotal(Meter, 0, 1_000_000));
    Assert.False(meter.Known);                           // the file's -5 isn't taken
    Assert.True(store.SeedFromHa(meter, "74.8"));
    Assert.Equal(74.8, meter.Value!.Value, 6);
  }

  [Fact]
  public void NetCost_OnlyWhenBothSumsAreKnown()
  {
    var imp = new RunningTotal(Import);
    var exp = new RunningTotal("sensor.pv_control_sum_export_earnings_brutto");
    imp.Seed(1106.27);
    Assert.Null(CostTracker.NetCost(imp, exp));          // 12:12: the net went to -280 € from a 0 import
    exp.Seed(280.04);
    Assert.Equal(826.23, CostTracker.NetCost(imp, exp)!.Value, 6);
  }

  [Fact]
  public void CostMeter_TheStoresSeed_KeepsWhatWasBookedBefore()
  {
    var m = new CostMeter(new CostMeterConfig { Name = "Heat pump", Slug = "heatpump", MaxPowerW = 4000 });
    Assert.Equal(Meter, m.Total.EntityId);
    var store = SavedWith((Meter, 74.878));
    m.Book(10_000, 0.30f);
    m.Book(11_000, 0.30f);                               // 0.30 € before the seed
    store.Track(m.Total);
    Assert.Equal(75.178f, m.TotalCostEur, 3);
  }

  [Fact]
  public void TheDec7Restart_NoStatesYet_TheConfigurationIsStillFine()
  {
    var ha = new FakeHa();   // still starting: every entity without a state
    var config = new PVConfig
    {
      CurrentImportPriceEntities = [new Entity(ha, "sensor.epex_a"), new Entity(ha, "sensor.epex_b")],
      CurrentPVPowerEntity = new Entity(ha, "sensor.pv_power"),
      TodayPVEnergyEntity = new Entity(ha, "sensor.pv_today"),
    };
    Assert.Null(config.CurrentImportPriceEntity);        // no price data yet: none reaches anywhere
    Assert.Empty(NetDeamon.apps.PVControl.PVControl.ConfigurationErrors(config));
    config.CurrentImportPriceEntities = [];
    Assert.Single(NetDeamon.apps.PVControl.PVControl.ConfigurationErrors(config));   // the real configuration error stays one
  }
}
