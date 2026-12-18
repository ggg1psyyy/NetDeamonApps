using System;
using System.Collections.Generic;
using NetDaemon.HassModel.Entities;

namespace NetDeamon.apps.PVControl
{
  public partial class PVConfig
  {
    /// <summary>Consumers whose energy is priced by source (PV/battery/grid) into a running € total (CostMeters in PVControl.yaml).</summary>
    public List<Managers.CostMeterConfig> CostMeters { get; set; } = [];
  }
}

namespace NetDeamon.apps.PVControl.Managers
{
  /// <summary>YAML configuration of one cost meter.</summary>
  public class CostMeterConfig
  {
    /// <summary>Display name of the HA sensor (e.g. "Heat pump").</summary>
    public string Name { get; set; } = "";

    /// <summary>Entity id part: the total goes to sensor.pv_control_&lt;Slug&gt;_total_cost.</summary>
    public string Slug { get; set; } = "";

    /// <summary>The consumer's energy counter (kWh; a running total or a daily counter).</summary>
    public Entity? EnergyEntity { get; set; }

    /// <summary>The consumer's highest power in W: a counter step above 2 h of it is a glitch, not energy.</summary>
    public int MaxPowerW { get; set; } = 4000;
  }

  /// <summary>
  /// A consumer's energy cost total: every increase of its counter costs the €/kWh of the moment
  /// (its sources' mix priced as the EV charger's, <see cref="SourceShares.Cost"/>).
  /// </summary>
  public sealed class CostMeter(CostMeterConfig config)
  {
    /// <summary>The YAML configuration.</summary>
    public CostMeterConfig Config { get; } = config;

    /// <summary>The HA sensor holding the total (sensor.pv_control_&lt;Slug&gt;_total_cost).</summary>
    public Entity? TotalCostEurEntity { get; set; }

    /// <summary>The running total in € (<see cref="RunningTotal"/>: the start value from the saved totals or HA, what
    /// was booked before it on top; never read back from HA).</summary>
    public RunningTotal Total { get; } = new($"sensor.pv_control_{config.Slug}_total_cost", 0, 1_000_000);

    /// <summary>The total in € (what was booked so far while its start value isn't known).</summary>
    public float TotalCostEur => (float)Total.Current;

    /// <summary>
    /// Seeds the total after a start, once: what was booked before (the counter subscribes in the constructor, a
    /// step during the start books before the restore) stays on top of it instead of being overwritten.
    /// </summary>
    /// <param name="savedEur">The saved total.</param>
    public void Restore(float savedEur) => Total.Seed(savedEur);

    private readonly CounterReader _counter = new();   // the first reading after a start books nothing

    /// <summary>The largest plausible counter step of a consumer: 2 h at its highest power, kWh.</summary>
    /// <param name="maxPowerW">The consumer's highest power in W.</param>
    public static float MaxStepKwh(float maxPowerW) => (float)Energy.Wh(maxPowerW, TimeSpan.FromHours(2)) / 1000f;

    /// <summary>Books a counter reading: the increase since the last one at the price of now.</summary>
    /// <param name="counterWh">The counter in Wh (the base unit of <see cref="Extensions.TryGetStateValue{T}"/>).</param>
    /// <param name="pricePerKwh">The consumer's €/kWh now.</param>
    /// <returns>kWh booked, and the step that was skipped as implausible (0 if none).</returns>
    public (float BookedKwh, float SkippedKwh) Book(float counterWh, float pricePerKwh)
    {
      float diff = CostTracker.CounterDeltaKwh(_counter, counterWh);
      // A step no consumer can make (a counter unavailable for hours and replaced, a jump): skipped.
      if (diff > MaxStepKwh(Config.MaxPowerW)) return (0, diff);
      Total.Add(diff * pricePerKwh);
      return (diff, 0);
    }
  }
}
