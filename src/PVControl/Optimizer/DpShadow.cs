using Microsoft.Data.Sqlite;
using NetDeamon.apps.PVControl.Simulator;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace NetDeamon.apps.PVControl.Optimizer
{
  /// <summary>YAML (<c>DpShadow:</c>): the DP planner next to the greedy simulation: it steers while select.pv_control_planner is dp
  /// (<see cref="DpSteering"/>), else it is computed and published only.</summary>
  public sealed class DpShadowConfig
  {
    /// <summary>Off: nothing is computed.</summary>
    public bool Enabled { get; set; } = true;
    /// <summary>Minutes between two DP runs (the greedy simulation runs every 15 s).</summary>
    public int IntervalMinutes { get; set; } = 5;
    /// <summary>Penalty per % below the preferred minimum per quarter, € (<see cref="DpOptions.BandPenaltyPerPctQuarter"/>).</summary>
    public float BandPenaltyPerPctQuarter { get; set; } = 0.0005f;
    /// <summary>Cost of starting a grid charge, € (<see cref="DpOptions.ChargeStartEur"/>); 0 = off.</summary>
    public float ChargeStartEur { get; set; } = 0.01f;
    /// <summary>Cost per kWh a quarter deviates from normal, €/kWh (<see cref="DpOptions.DeviationEurPerKwh"/>); 0 = off.</summary>
    public float DeviationEurPerKwh { get; set; } = 0.01f;
    /// <summary>The shadow log (one row per quarter); relative = in the plugin's folder.</summary>
    public string DBLocation { get; set; } = "dp_shadow.db";

    /// <summary>The planner's options from this config.</summary>
    public DpOptions Options => new(BandPenaltyPerPctQuarter: BandPenaltyPerPctQuarter, ChargeStartEur: ChargeStartEur,
      DeviationEurPerKwh: DeviationEurPerKwh);
  }

  /// <summary>An entry of the DP's predicted SoC (the format of sensor.pv_control_info_predicted_soc's <c>data_actual</c>).</summary>
  /// <param name="Time">Slot start.</param>
  /// <param name="Soc">SoC at the slot start, %.</param>
  /// <param name="Mode">The DP's mode; "past" before now.</param>
  /// <param name="ExtraLoad">A planned extra load runs (the same loads as the greedy plan).</param>
  /// <param name="BatteryValue">What a delivered kWh from the battery is worth at the end of the quarter, €/kWh (<see cref="DpSlot.BatteryValue"/>); null for past quarters.</param>
  public sealed record PredictedSocEntry(DateTime Time, int Soc, string Mode, bool ExtraLoad, float? BatteryValue = null);

  /// <summary>A grid charge of a plan: a block of consecutive force_charge quarters.</summary>
  /// <param name="Start">First quarter.</param>
  /// <param name="End">End of the last quarter.</param>
  /// <param name="Kwh">Grid energy into the battery and the house, kWh.</param>
  /// <param name="AvgPrice">Mean import price of its quarters, €/kWh.</param>
  public sealed record ChargeBlock(DateTime Start, DateTime End, float Kwh, float AvgPrice);

  /// <summary>One comparison of the two plans at a point in time (published as attributes, logged per quarter).</summary>
  public sealed record DpShadowReport(
    DateTime ComputedAt, int RuntimeMs, InverterModes GreedyModeNow, InverterModes DpModeNow,
    PlanCost Greedy, PlanCost Dp, IReadOnlyList<ChargeBlock> GreedyCharges, IReadOnlyList<ChargeBlock> DpCharges,
    int GreedyMinSoc, DateTime GreedyMinAt, int DpMinSoc, DateTime DpMinAt, int SocNow)
  {
    /// <summary>What the DP plan saves against the greedy one under the one model, € (negative: the DP plan is dearer).</summary>
    public float Saving => Greedy.Total - Dp.Total;
    /// <summary>Both plans do the same now.</summary>
    public bool AgreeNow => GreedyModeNow == DpModeNow;
  }

  /// <summary>
  /// The DP shadow: every <see cref="DpShadowConfig.IntervalMinutes"/> the DP plans on the greedy run's input in the
  /// background, both plans are judged by the one model (<see cref="PlanEvaluation"/>), and the comparison is published
  /// and logged once per quarter. Whether the plan reaches the
  /// inverter is <see cref="DpSteering.Choose"/>'s decision (select.pv_control_planner).
  /// </summary>
  public sealed class DpShadow(DpShadowConfig config, string dbPath)
  {
    private readonly string _connectionString = $"Data Source={dbPath};Pooling=False";
    private DateTime _lastRun = DateTime.MinValue;
    private DateTime _lastLoggedQuarter = DateTime.MinValue;
    private int _running;
    private int _requested;

    /// <summary>A run's plan and its comparison, published together.</summary>
    /// <param name="Plan">The DP plan.</param>
    /// <param name="Report">The comparison (its <see cref="DpShadowReport.ComputedAt"/> is the plan's time).</param>
    public sealed record Result(DpPlan Plan, DpShadowReport Report);

    private volatile Result? _latest;

    /// <summary>The last run's plan and comparison as one reference: the cycle reads the plan and its time from one run
    /// (they were two properties set one after the other, the report seconds after the plan — a new plan with the old
    /// run's time between them; review 2026-12-18). Null before the first run.</summary>
    public Result? Latest => _latest;

    /// <summary>The last comparison; null before the first run.</summary>
    public DpShadowReport? Last => _latest?.Report;

    /// <summary>The last DP plan; null before the first run.</summary>
    public DpPlan? LastPlan => _latest?.Plan;

    /// <summary>Minutes between two runs while the DP plan steers.</summary>
    public const int SteeringIntervalMinutes = 1;

    /// <summary>Asks for a run at the end of the next cycle, regardless of the interval (a user change: the greedy cycle it
    /// triggers has the new settings — the DP follows right after instead of up to a minute later).</summary>
    public void RequestRun() => Volatile.Write(ref _requested, 1);

    /// <summary>A run was asked for (<see cref="RequestRun"/>) and hasn't started yet.</summary>
    public bool RunRequested => Volatile.Read(ref _requested) == 1;

    /// <summary>Whether a run is due: asked for (<see cref="RequestRun"/>), the interval passed (every minute while the DP
    /// steers), or — while it steers — its plan is from an earlier quarter (<see cref="PlanFromAnEarlierQuarter"/>) and the
    /// last run started in an earlier quarter too (once per quarter: a failed run isn't retried every cycle), or the clock
    /// went back behind the last run (October: no run for the repeated hour, the greedy plan steered); and none is
    /// running.</summary>
    /// <param name="now">Current time.</param>
    /// <param name="steering">The DP plan is selected to steer.</param>
    public bool Due(DateTime now, bool steering = false) => config.Enabled && Volatile.Read(ref _running) == 0
      && (RunRequested || now < _lastRun || now - _lastRun >= TimeSpan.FromMinutes(steering ? SteeringIntervalMinutes : config.IntervalMinutes)
          || steering && PlanFromAnEarlierQuarter(LastPlan, now) && _lastRun.FloorToQuarterHour() < now.FloorToQuarterHour());

    /// <summary>Whether the plan's running quarter lies before now's — the steering keeps the running mode until the DP has
    /// planned the new quarter (<see cref="DpSteering.KeepRunningUntilReplanned"/>), so it runs at once, not up to a
    /// minute later.</summary>
    /// <param name="plan">The last plan; null: none.</param>
    /// <param name="now">Current time.</param>
    public static bool PlanFromAnEarlierQuarter(DpPlan? plan, DateTime now) =>
      plan is { Slots.Count: > 0 } p && p.Slots[0].Time < now.FloorToQuarterHour();

    /// <summary>Runs the DP in the background on the greedy run's input and compares; logs the quarter's row.</summary>
    /// <param name="greedy">The greedy simulation of this cycle.</param>
    /// <param name="now">Current time.</param>
    /// <param name="running">The mode the plan that steers runs now (<see cref="DpSteering.RunningInput"/>); null: the
    /// greedy plan's own.</param>
    /// <param name="tariffs">The import tariffs' lists (read on the cycle's thread), stored with the snapshot for the
    /// tariff advisor.</param>
    /// <returns>The plan and its comparison; null if a run was already going.</returns>
    public async Task<Result?> RunAsync(SimulationResult greedy, DateTime now, InverterState? running = null, TariffPrices? tariffs = null)
    {
      if (Interlocked.Exchange(ref _running, 1) == 1) return null;
      try
      {
        Volatile.Write(ref _requested, 0);
        _lastRun = now;
        var sw = Stopwatch.StartNew();
        var options = config.Options;
        var input = DpSteering.RunningInput(greedy.Input, running);
        var dp = await Task.Run(() => BatteryDpPlanner.Plan(input, options));
        var report = Report(greedy, dp, now, (int)sw.ElapsedMilliseconds, options, running);
        var result = new Result(dp, report);
        _latest = result;
        var quarter = TimeRange.Floor(now, TimeRange.SlotMinutes);
        if (quarter > _lastLoggedQuarter)
        {
          await LogAsync(quarter, report, ForecastSnapshot.From(input) with { ImportTariffs = tariffs, Options = options });
          _lastLoggedQuarter = quarter;
        }
        return result;
      }
      finally { Volatile.Write(ref _running, 0); }
    }

    /// <summary>The comparison of the two plans (pure).</summary>
    /// <param name="greedy">The greedy simulation.</param>
    /// <param name="dp">The DP plan on its input.</param>
    /// <param name="now">Current time.</param>
    /// <param name="runtimeMs">The DP's run time.</param>
    /// <param name="o">The cost model's options.</param>
    /// <param name="running">The mode running now (the DP planned from it); null = the greedy plan's own.</param>
    public static DpShadowReport Report(SimulationResult greedy, DpPlan dp, DateTime now, int runtimeMs, DpOptions o, InverterState? running = null)
    {
      var input = greedy.Input;
      var gMin = greedy.Slots.MinBy(s => s.SoC)!;
      var dMin = dp.Slots.MinBy(s => s.SocPct)!;
      return new DpShadowReport(now, runtimeMs, greedy.Slots[0].State.Mode, dp.Slots[0].Mode,
        PlanEvaluation.Evaluate(greedy, o, running), dp.Cost,
        Charges(input, greedy.Slots.Select(s => (s.Time, s.State.Mode == InverterModes.force_charge, s.GridImportWh))),
        Charges(input, dp.Slots.Select(s => (s.Time, s.Mode == InverterModes.force_charge, s.GridImportWh))),
        gMin.SoC, gMin.Time, dMin.SocPct, dMin.Time, greedy.Slots[0].SoC);
    }

    /// <summary>The grid charges of a plan: blocks of consecutive charging quarters with their energy and mean price (weighted by energy).</summary>
    /// <param name="input">Simulation input (prices).</param>
    /// <param name="slots">(slot start, charging, grid import Wh) per quarter.</param>
    public static List<ChargeBlock> Charges(SimulationInput input, IEnumerable<(DateTime Time, bool Charging, int ImportWh)> slots)
    {
      var blocks = new List<ChargeBlock>();
      // The price weighted by the quarters' grid import (a full bulk quarter outweighs a 0.1-kWh tail); a block without
      // import (all PV) the plain mean.
      DateTime? start = null; DateTime last = default; int wh = 0; double weighted = 0; float priceSum = 0; int n = 0;
      void Close()
      {
        if (start is { } s)
          blocks.Add(new ChargeBlock(s, last.AddMinutes(TimeRange.SlotMinutes), wh / 1000f, wh > 0 ? (float)weighted : n > 0 ? priceSum / n : 0));
        start = null; wh = 0; weighted = 0; priceSum = 0; n = 0;
      }
      foreach (var (time, charging, importWh) in slots)
      {
        if (!charging) { Close(); continue; }
        start ??= time;
        last = time;
        float price = input.ImportPrices.GetPriceOrMean(time);
        if (importWh > 0) weighted = Mean.Weighted(weighted, wh, price, importWh);
        wh += Math.Max(0, importWh);
        priceSum += price;
        n++;
      }
      Close();
      return blocks;
    }

    /// <summary>
    /// The DP's predicted SoC over today and tomorrow, as sensor.pv_control_info_predicted_soc has it (so a second graph
    /// only swaps the entity): the plan's quarters with its SoC and mode, the past quarters with the same actual SoC as
    /// the greedy sensor (mode "past") — both graphs start alike and part from now.
    /// </summary>
    /// <param name="dp">The DP plan.</param>
    /// <param name="todayAndTomorrow">The greedy prediction's SoC over today and tomorrow (its past quarters: the actual SoC).</param>
    /// <param name="greedy">The greedy simulation (the extra loads of a quarter).</param>
    public static List<PredictedSocEntry> PredictedSoc(DpPlan dp, IReadOnlyDictionary<DateTime, int> todayAndTomorrow, SimulationResult greedy)
    {
      var planned = dp.Slots.ToDictionary(s => s.Time);
      var loads = greedy.Slots.ToDictionary(s => s.Time, s => s.ExtraLoadWh > 0);
      return todayAndTomorrow.OrderBy(x => x.Key).Select(x => planned.TryGetValue(x.Key, out var slot)
          ? new PredictedSocEntry(x.Key, slot.SocPct, slot.Mode.ToString(), loads.GetValueOrDefault(x.Key), slot.BatteryValue)
          : new PredictedSocEntry(x.Key, x.Value, "past", false))
        .ToList();
    }

    /// <summary>The DP plan's mode in the running quarter (the sensor's state): read again every cycle, so it changes at
    /// the quarter boundary together with the mode the plan steers, not only with the next run (its first quarter).</summary>
    /// <param name="dp">The DP plan.</param>
    /// <param name="now">Current time.</param>
    /// <returns>The mode; null if the plan doesn't cover the running quarter.</returns>
    public static InverterModes? ModeAt(DpPlan dp, DateTime now)
    {
      var quarter = now.FloorToQuarterHour();
      return dp.Slots.FirstOrDefault(s => s.Time == quarter)?.Mode;
    }

    /// <summary>The attributes of sensor.pv_control_dp_shadow_predicted_soc (sensor.pv_control_info_predicted_soc's format).</summary>
    /// <param name="entries">The predicted SoC (<see cref="PredictedSoc"/>).</param>
    /// <param name="now">Current time.</param>
    /// <param name="computedAt">When the plan was computed.</param>
    public static object PredictedSocAttributes(IReadOnlyList<PredictedSocEntry> entries, DateTime now, DateTime computedAt) => new
    {
      current_entry_time = entries.LastOrDefault(e => e.Time <= now)?.Time.ToISO8601(),
      computed_at = computedAt.ToISO8601(),
      data_actual = entries.Select(e => new
      {
        datetime = e.Time.ToISO8601(), soc = e.Soc, mode = e.Mode, extra_load = e.ExtraLoad, export_allowed = true,
        battery_value = e.BatteryValue,
      }),
    };

    /// <summary>The attributes of sensor.pv_control_dp_shadow.</summary>
    /// <param name="r">The comparison.</param>
    public static object Attributes(DpShadowReport r) => new
    {
      computed_at = r.ComputedAt.ToISO8601(),
      runtime_ms = r.RuntimeMs,
      greedy_mode_now = r.GreedyModeNow.ToString(),
      agree_now = r.AgreeNow,
      saving_eur = Math.Round(r.Saving, 3),
      greedy_total_eur = Math.Round(r.Greedy.Total, 3),
      dp_total_eur = Math.Round(r.Dp.Total, 3),
      greedy_grid_eur = Math.Round(r.Greedy.GridCost, 3),
      dp_grid_eur = Math.Round(r.Dp.GridCost, 3),
      greedy_band_penalty_eur = Math.Round(r.Greedy.BandPenalty, 3),
      dp_band_penalty_eur = Math.Round(r.Dp.BandPenalty, 3),
      greedy_end_shortfall_eur = Math.Round(r.Greedy.EndShortfall, 3),
      dp_end_shortfall_eur = Math.Round(r.Dp.EndShortfall, 3),
      greedy_min_soc = r.GreedyMinSoc,
      greedy_min_at = r.GreedyMinAt.ToISO8601(),
      dp_min_soc = r.DpMinSoc,
      dp_min_at = r.DpMinAt.ToISO8601(),
      greedy_charges = r.GreedyCharges.Select(Block),
      dp_charges = r.DpCharges.Select(Block),
    };

    private static object Block(ChargeBlock b) => new
    {
      start = b.Start.ToISO8601(), end = b.End.ToISO8601(), kwh = Math.Round(b.Kwh, 2), avg_price = Math.Round(b.AvgPrice, 4),
    };

    /// <summary>One row per quarter: what both plans would do now and what they cost, and the planning situation itself
    /// (<see cref="ForecastSnapshot"/>, for a replay of the DP on its own path).</summary>
    private async Task LogAsync(DateTime quarter, DpShadowReport r, ForecastSnapshot snapshot)
    {
      await using var con = new SqliteConnection(_connectionString);
      await con.OpenAsync();
      await NetDeamon.apps.SqliteSchema.ExecuteAsync(con, """
        CREATE TABLE IF NOT EXISTS shadow (
          quarter TEXT PRIMARY KEY, soc INTEGER, greedy_mode TEXT, dp_mode TEXT,
          greedy_total REAL, dp_total REAL, greedy_grid REAL, dp_grid REAL,
          greedy_min_soc INTEGER, dp_min_soc INTEGER, greedy_next_charge TEXT, dp_next_charge TEXT, runtime_ms INTEGER)
        """);
      await using var cmd = con.CreateCommand();
      cmd.CommandText = """
        INSERT OR REPLACE INTO shadow VALUES ($q, $soc, $gm, $dm, $gt, $dt, $gg, $dg, $gmin, $dmin, $gnc, $dnc, $ms)
        """;
      cmd.Parameters.AddWithValue("$q", quarter.ToISO8601());
      cmd.Parameters.AddWithValue("$soc", r.SocNow);
      cmd.Parameters.AddWithValue("$gm", r.GreedyModeNow.ToString());
      cmd.Parameters.AddWithValue("$dm", r.DpModeNow.ToString());
      cmd.Parameters.AddWithValue("$gt", r.Greedy.Total);
      cmd.Parameters.AddWithValue("$dt", r.Dp.Total);
      cmd.Parameters.AddWithValue("$gg", r.Greedy.GridCost);
      cmd.Parameters.AddWithValue("$dg", r.Dp.GridCost);
      cmd.Parameters.AddWithValue("$gmin", r.GreedyMinSoc);
      cmd.Parameters.AddWithValue("$dmin", r.DpMinSoc);
      cmd.Parameters.AddWithValue("$gnc", (object?)r.GreedyCharges.FirstOrDefault()?.Start.ToISO8601() ?? DBNull.Value);
      cmd.Parameters.AddWithValue("$dnc", (object?)r.DpCharges.FirstOrDefault()?.Start.ToISO8601() ?? DBNull.Value);
      cmd.Parameters.AddWithValue("$ms", r.RuntimeMs);
      await cmd.ExecuteNonQueryAsync();

      await ForecastSnapshotStore.WriteAsync(con, quarter, snapshot);
    }
  }
}

namespace NetDeamon.apps.PVControl
{
  public partial class PVConfig
  {
    /// <summary>The DP shadow planner (<see cref="Optimizer.DpShadow"/>); null = off.</summary>
    public Optimizer.DpShadowConfig? DpShadow { get; set; }
  }
}
