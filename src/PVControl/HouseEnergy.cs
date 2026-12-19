using System;
using System.Globalization;
using NetDaemon.HassModel.Entities;
using NetDeamon.apps.PVControl.Managers;
using NetDeamon.apps.PVControl.Predictions;
using NetDeamon.apps.PVControl.Simulator;
using NetDeamon.apps.PVControl.WarmWater;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using NetDaemon.Client;
using NetDaemon.HassModel;
using static NetDeamon.apps.PVControl.PVControlCommon;
using NetDeamon.apps;
using DateTime = System.DateTime;
using Math = System.Math;
using TimeSpan = System.TimeSpan;

namespace NetDeamon.apps.PVControl
{
  /// <summary>The house's energy model: live averages, the four predictions, costs, the simulation each cycle and the schedulable loads' decisions.</summary>
  public class HouseEnergy
  {
    private readonly RunningIntAverage _loadRunningAverage;
    private readonly RunningIntAverage _pvRunningAverage;
    private readonly RunningIntAverage _gridRunningAverage;
    // The whole house's load (EV and heat pump included) over the same minute as the grid and battery averages: the cost meters' share.
    private readonly RunningIntAverage _houseLoadAverage = new(TimeSpan.FromMinutes(1));
    public Prediction Prediction_Load
    { get; private set; }
    /// <summary>The PV forecast the planners use (<see cref="SteeredPvPrediction"/>: the steering forecast where there is
    /// one, else <see cref="Prediction_PVRaw"/>).</summary>
    public Prediction Prediction_PV
    { get; private set; }
    /// <summary>The raw Open-Meteo forecast (the entities): what the steered one falls back to, and the PV forecast
    /// shadow's Open-Meteo source — it must never see the steered values (it would score another source as its own).</summary>
    public Prediction Prediction_PVRaw
    { get; private set; }
    /// <summary>The PV forecast's steering forecast (<see cref="PvForecast.PvForecastShadow.Steering"/>); null: none.</summary>
    public Func<PvForecast.SteeringForecast?> PvSteering { get; set; } = () => null;
    public Prediction Prediction_NetEnergy
    { get; private set; }
    public Prediction Prediction_BatterySoC
    { get; private set; }

    /// <summary>Creates the battery, costs, predictions and loads and subscribes to the sensors.</summary>
    public HouseEnergy()
    {
      Battery = new BatteryState();
      Costs = new CostTracker();

      _loadRunningAverage = new RunningIntAverage(TimeSpan.FromMinutes(5));
      if (PVCC_Config.CurrentHouseLoadEntity is null)
        throw new NullReferenceException("HouseLoadEntity not available");
      if (PVCC_Config.CurrentHouseLoadEntity.TryGetStateValue(out int load))
      {
        _loadRunningAverage.AddValue(load);
        _houseLoadAverage.AddValue(load);
      }

      _pvRunningAverage = new RunningIntAverage(TimeSpan.FromMinutes(15));
      if (PVCC_Config.CurrentPVPowerEntity is null)
        throw new NullReferenceException("CurrentPVPowerEntity not available");
      if (PVCC_Config.CurrentPVPowerEntity.TryGetStateValue(out int pv))
        AddPVPower(pv);

      _gridRunningAverage = new RunningIntAverage(TimeSpan.FromMinutes(1));
      if (PVCC_Config.CurrentGridPowerEntity.TryGetStateValue(out int grid))
        _gridRunningAverage.AddValue(grid);

      if (string.IsNullOrEmpty(PVCC_Config.DBLocation))
        throw new NullReferenceException("No DBLocation available");
      // Collect the DB columns each schedulable load wants stripped from the base prediction,
      // so no load's historical energy is double-counted when it is added back as an ExtraLoad.
      var excludeColumns = PVCC_Config.SchedulableLoads
        .Select(l => l.HistoryDbColumn)
        .Where(c => !string.IsNullOrEmpty(c))
        .Select(c => c!)
        .ToList();
      if (!string.IsNullOrEmpty(PVCC_Config.WarmWater?.HistoryDbColumn))
        excludeColumns.Add(PVCC_Config.WarmWater.HistoryDbColumn);
      Prediction_Load = AverageLoad = new HourlyWeightedAverageLoadPrediction(PVCC_Config.DBFullLocation, 10, excludeColumns: excludeColumns);
      // Weather-aware load forecast: in Shadow mode computed alongside (published, not used), in
      // Model mode it replaces the average (which it wraps as its fallback).
      if (PVCC_Config.LoadForecast is { WeatherEntity: not null } loadForecast)
      {
        Weather = new LoadModel.WeatherForecast(loadForecast);
        if (loadForecast.Mode != LoadModel.LoadForecastMode.Average)
        {
          WeatherLoad = new LoadModel.WeatherLoadPrediction(AverageLoad, Weather, loadForecast, PVCC_Config.DBFullLocation, excludeColumns);
          if (loadForecast.Mode == LoadModel.LoadForecastMode.Model)
            Prediction_Load = WeatherLoad;
        }
      }

      if (PVCC_Config.ForecastPVEnergyTodayEntities is null || PVCC_Config.ForecastPVEnergyTomorrowEntities is null)
        throw new NullReferenceException("PV Forecast entities are not available");
      Prediction_PVRaw = new OpenMeteoSolarForecastPrediction(PVCC_Config.ForecastPVEnergyTodayEntities, PVCC_Config.ForecastPVEnergyTomorrowEntities);
      Prediction_PV = new SteeredPvPrediction(Prediction_PVRaw, () => PvSteering());

      Prediction_NetEnergy = new NetEnergyPrediction(Prediction_PV, Prediction_Load, _loadRunningAverage, _pvRunningAverage, true, ActualPVEnergyTodayWh);

      if (PVCC_Config.BatterySoCEntity is null)
        throw new NullReferenceException("BatterySoCEntity not available");
      Prediction_BatterySoC = new BatterySoCPrediction();
      Battery.SoCPrediction = Prediction_BatterySoC;

      Snapshots = new DailySnapshots(Prediction_PV, Prediction_Load, Prediction_BatterySoC, () => PlanTimeline);

      // Subscribe to every candidate price entity (not just the one currently resolved as
      // "active") so failover to/from a fallback provider is picked up live instead of only
      // after a restart re-evaluates CurrentImportPriceEntity/CurrentExportPriceEntity fresh.
      foreach (var priceEntity in PVCC_Config.CurrentImportPriceEntities)
        priceEntity.StateAllChanges().SubscribeAsync(async _ => await UserStateChanged(priceEntity));
      if (PVCC_Config.CurrentExportPriceEntities is not null)
        foreach (var priceEntity in PVCC_Config.CurrentExportPriceEntities)
          priceEntity.StateAllChanges().SubscribeAsync(async _ => await UserStateChanged(priceEntity));
      PVCC_Config.CurrentBatteryPowerEntity?.StateChanges().SubscribeAsync(async _ => await UserStateChanged(PVCC_Config.CurrentBatteryPowerEntity));
      PVCC_Config.CurrentPVPowerEntity?.StateChanges().SubscribeAsync(async _ => await UserStateChanged(PVCC_Config.CurrentPVPowerEntity));
      PVCC_Config.CurrentHouseLoadEntity?.StateChanges().SubscribeAsync(async _ => await UserStateChanged(PVCC_Config.CurrentHouseLoadEntity));
      PVCC_Config.DailyExportEnergyEntity.StateChanges().SubscribeAsync(async _ => await UserStateChanged(PVCC_Config.DailyExportEnergyEntity));
      PVCC_Config.DailyImportEnergyEntity.StateChanges().SubscribeAsync(async _ => await UserStateChanged(PVCC_Config.DailyImportEnergyEntity));
      PVCC_Config.BatteryInputEnergyEntity?.StateChanges().SubscribeAsync(async _ => await UserStateChanged(PVCC_Config.BatteryInputEnergyEntity));
      PVCC_Config.CurrentGridPowerEntity.StateChanges().SubscribeAsync(async _ => await UserStateChanged(PVCC_Config.CurrentGridPowerEntity));

      if (PVCC_Config.WarmWater is { } wwConfig)
        WarmWater = new WarmWaterController(wwConfig) { Weather = Weather };

      // Initialize runtime objects for each schedulable load and wire up their power averages.
      SchedulableLoads = PVCC_Config.SchedulableLoads
        .Select(cfg => new SchedulableLoadRuntime(cfg))
        .ToList();
      foreach (var schedLoad in SchedulableLoads)
      {
        if (schedLoad.Config.ActualPowerEntity is not null)
        {
          schedLoad.PowerAverage = new RunningIntAverage(TimeSpan.FromMinutes(2));
          if (schedLoad.Config.ActualPowerEntity.TryGetStateValue(out float initPow))
            schedLoad.PowerAverage.AddValue((int)Math.Round(initPow));
          schedLoad.Config.ActualPowerEntity.StateChanges().SubscribeAsync(async _ => await UserStateChanged(schedLoad.Config.ActualPowerEntity));
        }
        if (schedLoad.Config.ActualEnergyEntity is not null)
        {
          if (schedLoad.Config.ActualEnergyEntity.TryGetStateValue(out float initEnergy, numericalGetBaseValue: false))
            schedLoad.EnergyCounter.Next(initEnergy);   // the base
          schedLoad.Config.ActualEnergyEntity.StateChanges().SubscribeAsync(async _ => await UserStateChanged(schedLoad.Config.ActualEnergyEntity));
        }
      }

      CostMeters = PVCC_Config.CostMeters.Where(c => c.EnergyEntity is not null).Select(c => new CostMeter(c)).ToList();
      foreach (var meter in CostMeters)
      {
        if (meter.Config.EnergyEntity!.TryGetStateValue(out float initWh))
          meter.Book(initWh, 0);   // the base: the first reading books nothing
        meter.Config.EnergyEntity.StateChanges().SubscribeAsync(async _ => await UserStateChanged(meter.Config.EnergyEntity));
      }

    }
    // ── Sub-objects ───────────────────────────────────────────────────────────────────────
    /// <summary>Battery state (SoC, power average, floors).</summary>
    public BatteryState Battery { get; }
    /// <summary>Energy cost sums and the battery's average cost.</summary>
    public CostTracker Costs { get; }

    /// <summary>The totals' own copy (set by PVControl at the start; null = none, as in tests).</summary>
    public TotalStore? Totals { get; set; }

    /// <summary>Publishes a total once its start value is known (seeding it from HA's state if the file didn't have it)
    /// and saves the totals.</summary>
    /// <param name="total">The total.</param>
    /// <param name="entity">Its sensor; null = not shown.</param>
    private async Task PublishTotalAsync(RunningTotal total, NetDaemon.HassModel.Entities.Entity? entity)
    {
      if (entity is null) return;
      Totals?.SeedFromHa(total, entity.State);
      if (total.Value is not { } v) return;
      await PVCC_EntityManager.SetStateAsync(entity.EntityId, TotalStore.Format(v));
      if (Totals?.Save() is { } error)
        PVCC_Logger.LogWarning("Totals not saved: {Error}", error);
    }
    /// <summary>Midnight snapshot of the predictions, to compare with what happened.</summary>
    public DailySnapshots Snapshots { get; }

    /// <summary>User setting: the battery top-up is armed (one-shot).</summary>
    public bool EnableCheapForceCharge { get; set; }
    /// <summary>When the top-up was armed (the switch's last change); null = not armed.</summary>
    public DateTime? TopUpArmedAt { get; set; }
    /// <summary>The top-up's ready-by time; null = the next start of PV.</summary>
    public TimeOnly? TopUpReadyBy { get; set; }
    /// <summary>
    /// UserSetting: Discharge if the export price is high and we can stay over preferred minimal SoC and still reach 100% SoC
    /// </summary>
    public bool OpportunisticDischarge { get; set; }
    /// <summary>User override of the inverter mode; automatic = the simulation decides.</summary>
    public InverterModes OverrideMode { get; set; }
    /// <summary>Battery charge power of a remote-controlled (VPP) grid charge by SoC, learned live (PVControl).</summary>
    public Managers.VppChargeCurve VppCurve { get; } = new(PVCC_Config.VppChargePowerAt0PctW, PVCC_Config.VppChargePowerSlopeWPerPct);
    /// <summary>Target SoC of the user force charge, %.</summary>
    public int ForceChargeTargetSoC { get; set; }

    /// <summary>Import and export price lists.</summary>
    public PriceManager Prices { get; } = new();

    // ── Schedulable loads ─────────────────────────────────────────────────────────────────
    /// <summary>
    /// Runtime state for each schedulable extra load defined in the YAML config.
    /// The simulation oracle (FindLoadWindow) updates ChargeNow/ChargeReason/PredictedEnd
    /// on each entry during every RunSimulation call.
    /// </summary>
    public List<SchedulableLoadRuntime> SchedulableLoads { get; private set; } = [];
    /// <summary>
    /// Restart hysteresis band (in SoC %) applied above the Priority/PriorityPlus SoC floor in
    /// FindLoadWindow — see LoadSchedulingDecision.PrioritySoCGateOk.
    /// </summary>
    private const int PrioritySoCHysteresisPct = 5;
    /// <summary>
    /// Minimum SoC % above the hard floor required before the PV-bypass exception in
    /// PrioritySoCGateOk is even considered. Without this, the bypass could fire the instant SoC
    /// ticked up to exactly the floor (since a typical PV reading often already exceeds a single
    /// load's charge rate), restarting and draining straight back under the floor within
    /// minutes — see PrioritySoCGateOk's doc comment.
    /// </summary>
    private const int PvBypassMinSocBufferPct = 3;
    /// <summary>Sum of average power (W) from all schedulable loads that are actively drawing above their minimum threshold.</summary>
    /// <summary>Consumers priced by source into a € total (heat pump: total, heating, warm water).</summary>
    public List<CostMeter> CostMeters { get; private set; } = [];

    /// <summary>
    /// €/kWh of energy from a source mix now: grid at the import price, battery at its average cost per kWh delivered,
    /// PV at 0 (money paid) — the EV charger's and the cost meters' price.
    /// </summary>
    /// <param name="shares">The consumer's sources.</param>
    private float PricePerKwh(SourceShares shares) => shares.Cost(Prices.PriceListImport.GetPriceOrMean(DateTime.Now),
      SimulationInput.DeliveredPrice(Costs.BatteryAvgCostPerKwh, SimulationInput.RoundTrip(Battery.InverterEfficiency)));

    /// <param name="latest">The loads' latest readings (taken out of a house reading of the same moment) instead of their
    /// averages (put back next to the averages). Since the averages are time-weighted an EV that starts ramps into its
    /// 2-minute average — taken out of the instant house reading, the base load read up to its power too high.</param>
    private int ActiveSchedulableLoadPowerW(bool latest = false) => ActiveLoadW(
      SchedulableLoads.Where(l => l.PowerAverage != null)
        .Select(l => (latest ? l.PowerAverage!.Latest ?? 0 : l.PowerAverage!.GetAverage(), l.Config.MinActivePowerW)),
      WarmWater?.ActivePower(latest) ?? 0);

    /// <summary>
    /// The power of the loads the house load's average leaves out (it's the house without them): the schedulable loads
    /// drawing above their minimum, plus the warm-water heating. The one sum both for taking them out and for putting
    /// them back (<see cref="LoadSchedulingDecision.FloorHold"/>'s deficit) — the deficit added the loads back without the warm water, so a
    /// heating at the enforced minimum read as no deficit and normal ran through the floor (review 2026-12-18). An
    /// average with no value yet (<see cref="RunningIntAverage.GetAverage"/>: 0) isn't above any minimum.
    /// </summary>
    /// <param name="loads">Each schedulable load's average power and its minimum active power, W.</param>
    /// <param name="warmWaterW">The warm-water heating's power, W (0 while it doesn't heat).</param>
    public static int ActiveLoadW(IEnumerable<(int AverageW, int MinActiveW)> loads, int warmWaterW) =>
      loads.Where(l => l.AverageW > l.MinActiveW).Sum(l => l.AverageW) + warmWaterW;

    /// <summary>
    /// <see cref="LoadSchedulingDecision.FloorHold"/>'s deficit: the house (its average plus the loads it leaves out,
    /// <see cref="ActiveLoadW"/>) takes more than PV gives. A house load with no reading yet counts as a deficit — at the
    /// enforced minimum a hold is the safe side (it read int.MinValue, no deficit: normal through the floor).
    /// </summary>
    /// <param name="houseAvgW">The house load's average without the loads, W; null = no reading yet.</param>
    /// <param name="activeLoadW">The loads it leaves out, W.</param>
    /// <param name="pvW">PV's average, W.</param>
    public static bool Deficit(int? houseAvgW, int activeLoadW, int pvW) => houseAvgW is not { } h || h + activeLoadW > pvW;

    /// <summary>Warm-water tank planner; null when not configured.</summary>
    public WarmWaterController? WarmWater { get; }
    /// <summary>Hourly weather forecast for the load model (LoadForecast.WeatherEntity), null if not configured.</summary>
    public LoadModel.WeatherForecast? Weather { get; }
    /// <summary>The hour-of-day average load forecast (always computed).</summary>
    public Prediction AverageLoad { get; }
    /// <summary>The weather-aware load forecast (LoadForecast.Mode Shadow or Model), else null.</summary>
    public LoadModel.WeatherLoadPrediction? WeatherLoad { get; }
    private DateTime _weatherLoadUpdated;

    /// <summary>Updates a load's learned power from a reading (<see cref="ChargePowerLearner"/>); persisted on a 10 W change. Ends the energy-per-level measurement when the load stopped.</summary>
    /// <param name="load">The load.</param>
    /// <param name="measuredW">Power reading, W.</param>
    private static async Task LearnPowerAsync(SchedulableLoadRuntime load, float measuredW)
    {
      if (!load.IsDrawingPower)
        load.EnergyLearner.Reset();

      double? level = load.Config.PowerLearnBelowLevel is null ? null
        : load.Config.CurrentLevelEntity.TryGetStateValue(out float l) ? l : null;
      if (load.PowerLearner.Observe(DateTime.Now, measuredW, load.Config.MinActivePowerW, load.LearnedPower, level, load.Config.PowerLearnBelowLevel) is not { } learned)
        return;
      int before = load.LearnedPowerW;
      load.LearnedPower = learned;
      if (load.LearnedPowerW / 10 != before / 10 && load.ChargePowerEntity is not null)
        await PVCC_EntityManager.SetStateAsync(load.ChargePowerEntity.EntityId, load.LearnedPowerW.ToString(CultureInfo.InvariantCulture));
    }

    /// <summary>Updates a load's learned energy per level unit from its energy counter and level sensor (<see cref="LevelEnergyLearner"/>).</summary>
    /// <param name="load">The load.</param>
    private static async Task LearnEnergyPerLevelAsync(SchedulableLoadRuntime load)
    {
      if (!load.IsDrawingPower || load.Config.CurrentLevelEntity is null
          || !load.Config.CurrentLevelEntity.TryGetStateValue(out float level))
        return;
      if (load.EnergyLearner.Observe(level, load.TotalEnergyKwh, load.EnergyPerLevelKwh) is not { } estimate)
        return;
      bool persist = MathF.Round(estimate, 3) != MathF.Round(load.EnergyPerLevelKwh, 3);
      load.EnergyPerLevelKwh = estimate;
      if (persist && load.EnergyPerLevelEntity is not null)
        await PVCC_EntityManager.SetStateAsync(load.EnergyPerLevelEntity.EntityId, estimate.ToString("F3", CultureInfo.InvariantCulture));
    }

    /// <summary>Handles a sensor change: prices, power averages, energy counters (costs) and the loads' power and energy.</summary>
    /// <param name="entity">The changed entity.</param>
    private async Task UserStateChanged(Entity entity)
    {
      if (PVCC_Config.CurrentImportPriceEntities.Any(e => e.EntityId == entity.EntityId)
        || (PVCC_Config.CurrentExportPriceEntities?.Any(e => e.EntityId == entity.EntityId) ?? false))
      {
        // The price entities change state every quarter and with every fetch; only prices that really
        // differ (a new day published, a provider failover) are worth every load's full rescan.
        if (Prices.UpdatePriceList(DateTime.Now))
          RequestReplan("prices updated");
      }
      if (entity.EntityId == PVCC_Config.CurrentBatteryPowerEntity?.EntityId && PVCC_Config.CurrentBatteryPowerEntity.TryGetStateValue(out int bat))
      {
        Battery.AddBatteryPowerValue(bat);

      }
      if (entity.EntityId == PVCC_Config.CurrentHouseLoadEntity?.EntityId && PVCC_Config.CurrentHouseLoadEntity.TryGetStateValue(out int load))
      {
        // Subtract actually-measured schedulable load power so the average tracks only base
        // house load — matching the historical prediction which excludes these via excludeColumns.
        // Without this, NetEnergyPrediction double-counts the load: once via the elevated
        // running average and once via the ExtraLoad injected into the simulation.
        // Only subtract loads with a confirmed active ActualPowerEntity reading (above
        // MinActivePowerW) — this correctly handles cases where ChargeNow=true but the
        // load isn't actually drawing (e.g. EV not connected).
        _loadRunningAverage.AddValue(load - ActiveSchedulableLoadPowerW(latest: true));
        _houseLoadAverage.AddValue(load);
      }
      if (entity.EntityId == PVCC_Config.CurrentPVPowerEntity?.EntityId && PVCC_Config.CurrentPVPowerEntity.TryGetStateValue(out int pv))
      {
        AddPVPower(pv);
      }
      if (entity.EntityId == PVCC_Config.DailyExportEnergyEntity?.EntityId && PVCC_Config.DailyExportEnergyEntity.TryGetStateValue(out float export))
      {
        await Costs.OnExportEnergyChangedAsync(export, Prices.PriceListExport);
      }
      if (entity.EntityId == PVCC_Config.DailyImportEnergyEntity?.EntityId && PVCC_Config.DailyImportEnergyEntity.TryGetStateValue(out float import))
      {
        await Costs.OnImportEnergyChangedAsync(import, Prices.PriceListImport, Prices.CurrentEnergyImportPriceEnergyOnly, Prices.CurrentEnergyImportPriceNetworkOnly);
      }
      if (entity.EntityId == PVCC_Config.BatteryInputEnergyEntity?.EntityId && PVCC_Config.BatteryInputEnergyEntity.TryGetStateValue(out float batInput))
      {
        await Costs.OnBatteryInputEnergyChangedAsync(batInput,
          SourceShares.ForBatteryCharge(Battery.CurrentAverageBatteryChargeDischargePower, CurrentAverageGridPower), Prices.PriceListImport);
      }
      foreach (var schedLoad in SchedulableLoads.Where(l => l.Config.ActualPowerEntity is not null
        && entity.EntityId == l.Config.ActualPowerEntity!.EntityId))
      {
        if (schedLoad.Config.ActualPowerEntity!.TryGetStateValue(out float p))
        {
          schedLoad.PowerAverage!.AddValue((int)Math.Round(p));
          await LearnPowerAsync(schedLoad, p);
        }
      }
      foreach (var schedLoad in SchedulableLoads.Where(l => l.Config.ActualEnergyEntity is not null
        && entity.EntityId == l.Config.ActualEnergyEntity!.EntityId))
      {
        if (!schedLoad.Config.ActualEnergyEntity!.TryGetStateValue(out float energy, numericalGetBaseValue: false))
          continue;
        float diff = schedLoad.EnergyCounter.Next(energy);   // a blip to 0 and back isn't booked twice (CounterReader)
        // Clamp: a single delta larger than 2 h at the load's typical power is a sensor glitch.
        float maxDiff = CostMeter.MaxStepKwh(Math.Max(schedLoad.Config.AvgPowerWDefault, schedLoad.LearnedPowerW));
        if (diff > maxDiff)
        {
          PVCC_Logger.LogWarning("Ignoring implausibly large energy delta {Diff:F3} kWh (>{Max:F3}) for {Name} — likely sensor glitch",
            diff, maxDiff, schedLoad.Config.Name);
        }
        else if (diff > 0)
        {
          // Energy source: PV (free) → grid → battery (avg cost per kWh delivered) — same calculation as the battery's cost.
          int schedPowerW = schedLoad.PowerAverage?.Average ?? schedLoad.LearnedPowerW;
          float effectivePrice = PricePerKwh(
            SourceShares.ForLoad(schedPowerW, Battery.CurrentAverageBatteryChargeDischargePower, CurrentAverageGridPower));

          // Maintain totals in memory — never read back from the entity to avoid the
          // MQTT read-modify-write race that causes exponential accumulation.
          schedLoad.EnergyTotal.Add(diff);
          schedLoad.CostTotal.Add(diff * effectivePrice);
          await PublishTotalAsync(schedLoad.EnergyTotal, schedLoad.TotalEnergyKwhEntity);
          await PublishTotalAsync(schedLoad.CostTotal, schedLoad.TotalCostEurEntity);
          await LearnEnergyPerLevelAsync(schedLoad);
        }
      }
      foreach (var meter in CostMeters.Where(m => entity.EntityId == m.Config.EnergyEntity!.EntityId))
      {
        if (!meter.Config.EnergyEntity!.TryGetStateValue(out float counterWh))
          continue;   // unavailable: the next reading books the whole step
        // The house's mix: the whole load into ForLoad makes its PV surplus the PV itself (proportional, nobody first).
        var (booked, skipped) = meter.Book(counterWh,
          PricePerKwh(SourceShares.ForLoad(_houseLoadAverage.GetAverage(), Battery.CurrentAverageBatteryChargeDischargePower, CurrentAverageGridPower)));
        if (skipped > 0)
          PVCC_Logger.LogWarning("Ignoring implausibly large energy step {Diff:F3} kWh for {Name} — likely counter glitch", skipped, meter.Config.Name);
        if (booked > 0)
          await PublishTotalAsync(meter.Total, meter.TotalCostEurEntity);
      }
      if (entity.EntityId == PVCC_Config.CurrentGridPowerEntity?.EntityId && PVCC_Config.CurrentGridPowerEntity.TryGetStateValue(out int grid))
      {
        _gridRunningAverage.AddValue(grid);
      }
    }

    private int _bugFixCounter = 0;
    private readonly Dictionary<DateTime, int> _actualSoCHistory = new();
    /// <summary>The plan's decision for the running slot last cycle, fed back into the simulation as the previous
    /// slot's mode (hysteresis: a running charge continues, its path stays). Only the plan writes it — the user
    /// override and the bug-fix kick change what's published (<see cref="ProposedStateAt"/>), not the plan.</summary>
    private InverterState _planMode = new InverterState(InverterModes.normal, ForceChargeReasons.None, true);
    private SimulationResult? _simulationResult;

    /// <summary>Fills today's past SoC slots from the HA history at startup (the last reading at or before each slot start).</summary>
    /// <param name="ct">Cancels the history request.</param>
    public async Task SeedSoCHistoryAsync(CancellationToken ct)
    {
      var midnight = DateTime.Now.Date;
      var (ok, history) = await PVCC_ApiManager.GetEntityHistoryAsync(
        PVCC_Config.BatterySoCEntity, midnight, ct, getMinimal: true, endDateTime: DateTime.Now);
      if (!ok) return;

      // Parse and sort all valid readings into a local-time ordered list.
      // Using "last reading at or before each slot boundary" rather than rounding each entry
      // to the nearest slot — this avoids brief sensor glitches (inverter briefly reporting
      // wrong values) corrupting a slot when the bad reading happens to be the last change
      // in a rounding window.
      var readings = history
        .Where(e => int.TryParse(e.State, out _))
        .Select(e => (Time: e.LastChanged.ToLocalTime(), Soc: int.Parse(e.State)))
        .OrderBy(e => e.Time)
        .ToList();
      if (readings.Count == 0) return;

      int idx = 0;
      for (var slot = midnight; slot < DateTime.Now; slot = slot.AddMinutes(15))
      {
        // Advance to the last reading whose time is at or before this slot boundary.
        while (idx + 1 < readings.Count && readings[idx + 1].Time <= slot)
          idx++;
        if (readings[idx].Time <= slot)
          _actualSoCHistory[slot] = readings[idx].Soc;
      }
    }

    /// <summary>One cycle: updates the predictions, simulates, replans warm water and the loads when due, then simulates with all extra loads.</summary>
    /// <param name="now">The cycle's time — one time per cycle (the inverter command looks its slot up with it,
    /// <see cref="ProposedStateAt"/>: a simulation started after a quarter boundary under a cycle stamped before it
    /// lacked that slot and the command fell back to the next one).</param>
    /// <param name="extraLoads">Additional fixed loads; null = none.</param>
    public void RunSimulation(DateTime now, List<ExtraLoad>? extraLoads = null)
    {
      // Update upstream predictions first — all with this one time: around midnight a second
      // read can be the next day, and the load and PV windows then covered different days
      // (live 2026-10-20 00:00:00: "Could not find SolarForeCast" for every 19.10. slot).
      // Check the START of the 48h window, not Today.First().
      // After midnight, Today still returns the second half of yesterday's window (e.g. 03/18 entries
      // from a 03/17–03/18 dataset), so Today.First().Key.Date == now.Date is true and load never
      // refreshes — leaving stale 03/17 entries that solar forecast no longer covers.
      // An invalid result is replaced by an empty window starting today (PredictionContainer), so
      // it's retried here every 5 min instead of waiting for the next midnight.
      if (NeedsDayRollover(Prediction_Load.TodayAndTomorrow, now)
          || (!Prediction_Load.DataOK && now - _lastLoadRetry >= TimeSpan.FromMinutes(5)))
      {
        _lastLoadRetry = now;
        RollOverLoadPrediction(now);
        if (ReferenceEquals(Prediction_Load, WeatherLoad))
          _weatherLoadUpdated = now; // Model mode: the rollover just recomputed it
      }
      // The weather load forecast follows the weather forecast and the last hours: hourly, right
      // after a new weather forecast arrived, and at midnight (in Shadow mode the rollover above
      // only rolls the average over).
      WeatherLoad?.ObserveMode(now);
      if (WeatherLoad is not null
          && (now - _weatherLoadUpdated >= TimeSpan.FromHours(1) || Weather?.LastUpdate > _weatherLoadUpdated
              || NeedsDayRollover(WeatherLoad.TodayAndTomorrow, now) || WeatherLoad.ModeChanged))
      {
        _weatherLoadUpdated = now;
        WeatherLoad.UpdateData(now);
      }
      Prediction_PV.UpdateData(now);
      Prediction_NetEnergy.UpdateData(now);

      // Build the base SimulationInput without extra loads. FindEVChargingWindow will run
      // multiple test simulations to find the valid EV charging window, then we run the
      // final simulation with those EV ExtraLoads included.
      var importPlan = Prices.ImportForPlanning(now, now.Date.AddDays(2), PVCC_Config.EstimatedPricePremium);   // one tariff schedule
      var baseInput = new SimulationInput
      {
        StartTime = now,
        StartSocPercent = Battery.BatterySoc,
        BatteryCapacityWh = Battery.BatteryCapacity,
        AbsoluteMinSocPercent = Battery.AbsoluteMinimalSoC,
        PreferredMinSocPercent = Battery.PreferredMinimalSoC,
        EnforcePreferredSoc = Battery.EnforcePreferredSoC,
        MaxChargePowerAmps = PVCC_Config.MaxBatteryChargeA,
        InverterEfficiency = Battery.InverterEfficiency,
        // Unpublished hours (tomorrow before ~13:00): estimated from the day before, so plans see
        // tomorrow's daily pattern instead of nothing (scans) or the flat mean (cost comparisons).
        // A fixed price is known, not estimated: no risk premium on the slots past the published data. Each quarter
        // by the tariff in force then (a tariff chosen for tomorrow already prices tomorrow).
        ImportPrices = importPlan.Prices,
        ExportPrices = Prices.ExportPricesForPlanning(now.Date.AddDays(2), -PVCC_Config.EstimatedPricePremium),
        // Under the fixed tariff a charge or a hold can't pay and no preferred reserve is kept (unless enforced).
        FixedImportPeriods = importPlan.Fixed,
        PublishedPricesUntil = Prices.PriceListImport.End,
        LoadPredictionWh = Prediction_Load.TodayAndTomorrow,
        PVPredictionWh = PvPredictionWh(now),
        ExtraLoads = extraLoads ?? [],
        EnableCheapForceCharge = EnableCheapForceCharge,
        OpportunisticDischarge = OpportunisticDischarge,
        ForceChargeMaxPrice = Prices.ForceChargeMaxPrice,
        ForceChargeTargetSocPercent = ForceChargeTargetSoC,
        TopUpArmedAt = EnableCheapForceCharge ? TopUpArmedAt : null,
        TopUpReadyBy = TopUpReadyBy,
        CurrentMode = _planMode,
        ChargeVoltageV = PVCC_Config.BatteryVoltageV,
        MaxGridImportW = PVCC_Config.MaxGridImportW,
        VppChargePowerW = VppCurve.MaxW,
      }.WithLoadMargin(LoadMargin);   // both planners plan for a load above the forecast (the DP takes this input)

      // Run the baseline simulation once — its grid import and PV window boundaries
      // are used by every FindLoadWindow call to compare against test simulations.
      var baseResult = EnergySimulator.Simulate(baseInput);

      // The schedulable loads (EV) are placed by the market prices also under the fixed tariff: there every grid quarter
      // costs the same, so their timing costs nothing, and in the market's cheap quarters they are where a switch to the
      // market wants them (the tariff advisor compares that); the price limit stays at the price paid. The battery and
      // the warm water plan with the tariff in force (baseInput). Without the fixed tariff both are the same — no
      // second simulation.
      var marketImport = baseInput.FixedImportPeriods.Count > 0
        ? Prices.ImportPricesForPlanning(ImportTariff.Market, now.Date.AddDays(2), PVCC_Config.EstimatedPricePremium) : null;
      SimulationInput ForLoads(SimulationInput i) => LoadPlanningInput(i, marketImport);
      var loadInput = ForLoads(baseInput);
      SimulationResult? loadResult = marketImport is null ? baseResult : null;   // simulated when a load search needs it
      SimulationResult LoadResult() => loadResult ??= EnergySimulator.Simulate(loadInput);
      void AddLoads(IReadOnlyList<ExtraLoad> loads)
      {
        baseInput = baseInput.WithExtraLoads([.. baseInput.ExtraLoads, .. loads]);
        baseResult = EnergySimulator.Simulate(baseInput);
        loadInput = ForLoads(baseInput);
        loadResult = marketImport is null ? baseResult : null;
      }

      // House load staying off its forecast means the plans assumed a load that isn't happening.
      if (_loadDeviation.Observe(now, CurrentAverageHouseLoad, Energy.SlotW(Prediction_Load.CurrentValue)))
        RequestReplan("house load off forecast");

      // Warm water first: the tank needs heating whatever the other loads do, so the loads below
      // plan against a baseline that already contains it.
      if (WarmWater is not null)
      {
        if (WarmWater.ReplanReason(now) is { } wwReason)
          WarmWater.Replan(baseInput, baseResult, now, wwReason, PricerFor(baseInput, baseResult).Value);
        var wwLoads = WarmWater.ExtraLoads(now);
        if (wwLoads.Count > 0)
          AddLoads(wwLoads);
      }

      // Find valid window for each schedulable load (highest priority first) — only when it's
      // due (ReplanPolicy); otherwise its last decision stays. Each load plans against a base that
      // already contains the loads before it (decided this cycle or kept), so two loads never plan
      // the same cheap quarters; after the loop the base is the simulation with every load.
      foreach (var load in SchedulableLoads.OrderByDescending(l => l.Config.Priority))
      {
        float level = load.Config.CurrentLevelEntity is not null && load.Config.CurrentLevelEntity.TryGetStateValue(out float lv) ? lv : -1;
        var snapshot = new ReplanSnapshot(now, Battery.BatterySoc, level, load.IsDrawingPower, IsLatched(load, now));
        var reason = ReplanPolicy.Reason(load.LastPlan, snapshot, load.Config.ReplanIntervalMinutes, load.TakeReplanRequest());
        if (reason is not null)
        {
          FindLoadWindow(load, loadInput, LoadResult());
          load.LastPlan = snapshot with { Latched = IsLatched(load, now) };
          load.LastPlanReason = reason;
        }
        if (load.ExtraLoads.Count > 0)
          AddLoads(load.ExtraLoads);
      }

      // The final simulation: the base with every load. Its running slot is the plan's decision now,
      // the previous slot's mode of the next cycle's simulation.
      _simulationResult = baseResult;
      _planMode = _simulationResult.Slots[0].State;
      UpdateSoCPrediction(now);
    }

    /// <summary>The PV forecast corrected with the live data (<see cref="NetEnergyPrediction.WithRunningAvgCorrection(Dictionary{DateTime, int}, int, int, DateTime, bool)"/>);
    /// the raw forecast without a live average yet.</summary>
    /// <param name="now">The plan's time.</param>
    /// <param name="nearTerm">False: the day ratio only (a short cloud doesn't count).</param>
    public Dictionary<DateTime, int> PvPredictionWh(DateTime now, bool nearTerm = true) =>
      _pvRunningAverage.Average is { } pvAvgW
        ? NetEnergyPrediction.WithRunningAvgCorrection(Prediction_PV.TodayAndTomorrow, pvAvgW, ActualPVEnergyTodayWh(), now, nearTerm)
        : Prediction_PV.TodayAndTomorrow;

    /// <summary>Priority's condition for a session: the dark window keeps the preferred minimum, and the load needs no
    /// grid the plan without it doesn't.</summary>
    /// <param name="sim">The plan with the session.</param>
    /// <param name="without">The same plan without it.</param>
    public static bool PriorityHolds(SimulationResult sim, SimulationResult without) =>
      sim.IsOvernightMinSocOk() && !sim.HasNewGridVs(without);

    /// <summary>Optimal's condition: Priority's (<see cref="PriorityHolds"/>), and the battery still reaches 100 % today —
    /// each mode builds on the one below it, never its own check of the same thing (the user, 2026-12-19).</summary>
    /// <param name="sim">The plan with the session.</param>
    /// <param name="without">The same plan without it.</param>
    public static bool OptimalHolds(SimulationResult sim, SimulationResult without) =>
      sim.WillReachMaxSocToday && PriorityHolds(sim, without);

    /// <summary>
    /// The SoC prediction (sensor.pv_control_info_predicted_soc, the day's extremes, the midnight snapshot) from the plan
    /// that steers (<see cref="PlanTimeline"/>): the DP's while it does — the sensors showed the greedy plan's SoC
    /// next to the DP's charge (review 2026-12-18; the user: the DP has precedence). Called after each simulation and
    /// again once the cycle has chosen the steering plan.
    /// </summary>
    /// <param name="now">Current time.</param>
    public void UpdateSoCPrediction(DateTime now) =>
      Prediction_BatterySoC.UpdateData(SoCTimeline(PlanTimeline, _actualSoCHistory, Prediction_BatterySoC.TodayAndTomorrow, now), now);

    /// <summary>The plan that steers to the end of tomorrow: <see cref="SteeringTimeline"/>, the quarters after its last one
    /// from the simulation (a DP plan made before midnight has no slots for the new tomorrow — 0 % there in the sensors
    /// and the 00:01 snapshot otherwise).</summary>
    public IReadOnlyList<SimulationSlot> PlanTimeline => Covered(SteeringTimeline, SimulationTimeline);

    /// <summary>A plan's slots, then the fallback's slots after the plan's last one.</summary>
    /// <param name="plan">The plan's slots.</param>
    /// <param name="fallback">The slots to fill the rest from.</param>
    public static IReadOnlyList<SimulationSlot> Covered(IReadOnlyList<SimulationSlot> plan, IReadOnlyList<SimulationSlot> fallback) =>
      plan.Count == 0 ? fallback : [.. plan, .. fallback.Where(s => s.Time > plan[^1].Time)];

    /// <summary>
    /// Today's and tomorrow's SoC per quarter: the plan's slots from now on; the quarters before now from the actual
    /// history (seeded at the start), else what was predicted for them.
    /// </summary>
    /// <param name="plan">The plan's slots (now → end of tomorrow).</param>
    /// <param name="actual">The actual SoC history, by quarter.</param>
    /// <param name="previous">The last prediction, by quarter.</param>
    /// <param name="now">Current time.</param>
    public static Dictionary<DateTime, int> SoCTimeline(IReadOnlyList<SimulationSlot> plan, IReadOnlyDictionary<DateTime, int> actual,
      IReadOnlyDictionary<DateTime, int> previous, DateTime now)
    {
      var fullSoC = new Dictionary<DateTime, int>();
      fullSoC.ClearAndCreateEmptyPredictionData(now); // fills today 00:00 → tomorrow 23:45 with 0s
      var startSlot = now.FloorToQuarterHour();
      foreach (var slot in plan)
        if (fullSoC.ContainsKey(slot.Time))
          fullSoC[slot.Time] = slot.SoC;
      foreach (var t in fullSoC.Keys.Where(k => k < startSlot).ToList())
        fullSoC[t] = actual.GetValueOrDefault(t, previous.GetValueOrDefault(t, 0));
      return fullSoC;
    }

    /// <summary>The input the schedulable loads (EV) are planned on: the plan's own, or under the fixed tariff the same
    /// with the market's import prices and no fixed-tariff rules (<see cref="SimulationInput.ForLoadPlanning"/>) — placed
    /// where the market is cheap (their timing costs nothing at a fixed price), the price limit at the fixed price paid,
    /// the battery in those simulations as under the market. Not the warm water: its planner trades the tank's standby
    /// loss against price differences — heating early for a "cheap" market quarter would cost real kWh at the fixed price.</summary>
    /// <param name="input">The plan's input.</param>
    /// <param name="marketImport">The market's planning prices while the fixed tariff is in force; null: the market already.</param>
    public static SimulationInput LoadPlanningInput(SimulationInput input, PriceList? marketImport) =>
      marketImport is null ? input : input.ForLoadPlanning(marketImport);

    /// <summary>A load's reason or price scan as shown: under the fixed tariff the loads are placed on the market's prices
    /// (<see cref="LoadPlanningInput"/>), so its amounts are the market's — marked as such, not mistaken for what's paid.</summary>
    /// <param name="input">The input the load was planned on.</param>
    /// <param name="text">The reason or scan.</param>
    public static string AtPricesShown(SimulationInput input, string text) =>
      input.PaidImportPrices is null || !text.Contains('€') ? text : text + " (market prices; the fixed price is paid)";

    // ── Schedulable load window finding ──────────────────────────────────────────────────────
    // The simulation is the oracle: we run it with candidate ExtraLoad windows and check
    // whether the result satisfies the mode-specific conditions. The first valid start slot
    // determines ChargeNow and the ExtraLoads injected into the final simulation.

    /// <summary>Decides a load (<see cref="DecideLoadWindow"/>), applies the min-off latch to restarts and keeps the session start/stop bookkeeping.</summary>
    /// <param name="load">The load.</param>
    /// <param name="baseInput">Simulation input without this load.</param>
    /// <param name="baseResult">Simulation of <paramref name="baseInput"/>.</param>
    private void FindLoadWindow(SchedulableLoadRuntime load, SimulationInput baseInput, SimulationResult baseResult)
    {
      bool wasActive = load.ChargeNow;
      var settings = SessionStartSettings.Of(baseInput, load.TargetLevel, load.ReadyByTime);
      // After a restart the session (and its latches) came back without the settings it started under: today's, as
      // nothing changed over the restart (LoadSessionState.ApplyTo).
      if (load.TakeSettingsRestore())
      {
        if (load.SessionStartTime is not null) load.SessionStartSettings = settings;
        if (load.SessionStopTime is not null) load.SessionStopSettings = settings;
      }
      DecideLoadWindow(load, baseInput, baseResult);

      // The plan's time, never the clock again: a session started "now" must not start after the plan does — a load
      // running at the plan's start counts over the whole quarter (SimulationInput.ExtraWh), one starting a few ms
      // later only from then.
      var now = baseInput.StartTime;

      // Min-off latch: a restart within MinOffMinutes of the last stop is held back — the planned
      // session moves to the end of the off-time. Only restarts: stops are never delayed.
      if (load.ChargeNow && !wasActive
          && SchedulableLoadRuntime.OffLatchUntil(load.SessionStopTime, load.Config.MinOffMinutes, now,
               load.SessionStopMode == load.Mode && load.SessionStopSettings == settings) is { } until)
      {
        var notBefore = until.Ceiling(TimeRange.SlotMinutes);
        var delayed = SchedulableLoadRuntime.DelayUntil(load.ExtraLoads, notBefore, now);
        load.ExtraLoads = delayed;
        load.PredictedEnd = delayed.Count > 0 ? delayed.Max(e => e.EndTime) : load.PredictedEnd;
        load.ChargeNow = false;
        load.ChargeReason = $"Off-latched ({load.Config.Name}: {(now - load.SessionStopTime!.Value).TotalMinutes:F0}/{load.Config.MinOffMinutes} min min-off) — {load.ChargeReason}";
      }

      // Session bookkeeping from the cycle's FINAL decision only: a lower ruleset's "no" that a
      // higher one overrides within the same cycle (e.g. Priority's dusk stop, then PriorityPlus's
      // price rule) must not end the session, or the min-on latch would lose its start time.
      if (load.ChargeNow && !wasActive)
      {
        load.SessionStartTime = now;
        load.SessionStartMode = load.Mode;
        load.SessionStartSettings = settings;
        load.SessionStopTime = null;
      }
      else if (!load.ChargeNow)
      {
        if (wasActive)
        {
          load.SessionStopTime = now;
          load.SessionStopMode = load.Mode;
          load.SessionStopSettings = settings;
        }
        load.SessionStartTime = null;
        load.SessionStartMode = null;
        load.SessionStartSettings = null;
      }
    }

    /// <summary>The load decision (<see cref="LoadWindowSearch"/>): gates (off, target, emergency, latch), then the mode ladder Optimal → Priority → PriorityPlus; sets ChargeNow, reason, sessions and end.</summary>
    /// <param name="load">The load.</param>
    /// <param name="baseInput">Simulation input without this load.</param>
    /// <param name="baseResult">Simulation of <paramref name="baseInput"/>.</param>
    private void DecideLoadWindow(SchedulableLoadRuntime load, SimulationInput baseInput, SimulationResult baseResult) =>
      new LoadWindowSearch(this, load, baseInput, baseResult, PricerFor(baseInput, baseResult)).Run();

    /// <summary>
    /// The pricer of a load planned against a base (<see cref="Optimizer.DpLoadPricer.For"/>): the DP's while its plan
    /// steers, else the greedy simulation's. Lazy — the DP plans the base (~1 s) only once the load prices a candidate.
    /// </summary>
    /// <param name="baseInput">The house without the load.</param>
    /// <param name="baseResult">Its greedy simulation.</param>
    private Lazy<ILoadPricer?> PricerFor(SimulationInput baseInput, SimulationResult baseResult) =>
      new(() => Optimizer.DpLoadPricer.For(DpPricing, baseInput, RunningState));

    /// <summary>
    /// One load's window search of one cycle: the gates, then the rulesets Optimal → Priority → PriorityPlus
    /// (<see cref="Climb"/>). What the rulesets share — the load, the base simulation, the energy still needed, the
    /// window bounds, last cycle's result and whether anything has been decided — are its fields; the simulation
    /// is the oracle (<see cref="RunSimFrom"/>), and <see cref="SetResult"/> the one way to decide.
    /// </summary>
    private sealed class LoadWindowSearch
    {
      readonly HouseEnergy _house;
      readonly SchedulableLoadRuntime load;
      readonly SimulationInput baseInput;
      readonly SimulationResult baseResult;
      readonly Lazy<ILoadPricer?> pricer;   // what a candidate costs (null: the greedy simulation's)
      DateTime now, currentSlot, tomorrowMax, priceHorizonEnd;
      DateTime? previousEnd, readyBy;
      bool wasActive, decided;
      (SimulationInput Input, SimulationResult Without)? judged;   // FindMax's forecast, once per search
      List<ExtraLoad> previousLoads = [];
      int chargeRateW, energyNeededWh, durationMinutes;
      ExtraLoad session = null!;

      public LoadWindowSearch(HouseEnergy house, SchedulableLoadRuntime load, SimulationInput baseInput, SimulationResult baseResult,
        Lazy<ILoadPricer?> pricer)
      {
        _house = house;
        this.load = load;
        this.baseInput = baseInput;
        this.baseResult = baseResult;
        this.pricer = pricer;
      }

      /// <summary>Decides the load: the gates, the ladder, the follow-up preview.</summary>
      public void Run()
      {
        now = baseInput.StartTime;   // the plan's time (see FindLoadWindow)
        currentSlot = now.FloorToQuarterHour();
        wasActive = load.ChargeNow;
        // Last cycle's final result. Rulesets lower in the climb may SetResult before the latch or
        // the PriorityPlus scan run (e.g. Optimal's "scheduled tomorrow" outside PV hours), so
        // those must read these copies, not load.ExtraLoads/PredictedEnd as they are by then.
        previousLoads = load.ExtraLoads;
        previousEnd = load.PredictedEnd;
        load.PlannedSessions = [];
        load.PriceScan = "n/a";

        // Tracks whether ANY call to SetResult has happened yet this cycle. Checked by the
        // ladder's generic "No valid window" catch-all at the very end: once set, a ruleset's own
        // (possibly deferred, possibly more specific) result stands as final, and the generic
        // catch-all is skipped rather than overwriting it.
        decided = false;


        if (load.Mode == LoadSchedulingMode.Off)
        { SetResult([], false, "Off", null); return; }

        if (load.Config.AvailabilityEntity is not null &&
            (!load.Config.AvailabilityEntity.TryGetStateValue(out bool available) || !available))
        { SetResult([], false, $"{load.Config.Name} not available (not present/plugged in)", null); return; }

        if (load.Config.CurrentLevelEntity is null || load.EnergyPerLevelKwh <= 0)
        { SetResult([], false, "CurrentLevelEntity or energy per level not configured", null); return; }

        if (load.CurrentLevel >= load.TargetLevel)
        { SetResult([], false, $"Target reached ({load.CurrentLevel:F0}{load.Config.LevelUnit} ≥ {load.TargetLevel:F0}{load.Config.LevelUnit})", null); return; }

        chargeRateW = load.EffectivePowerW;
        if (chargeRateW <= 0)
        { SetResult([], false, "EffectivePowerW is 0 — check the Charge Power number / AvgPowerWDefault config", null); return; }

        energyNeededWh = load.EnergyNeededWh;
        durationMinutes = load.DurationMinutes; // chargeRateW = load.EffectivePowerW
        // The load as a session template: SetResult/simulations take session.Between(start, end).
        session = new ExtraLoad { Name = load.Config.Name, Priority = load.Config.Priority, PowerW = chargeRateW };

        // Emergency: always charge immediately, no simulation check.
        if (load.Mode == LoadSchedulingMode.Emergency)
        {
          var endTime = EndFor(now);
          SetResult(
            [new ExtraLoad { Name = load.Config.Name, Priority = int.MaxValue, StartTime = now, EndTime = endTime, PowerW = chargeRateW }],
            true,
            $"Emergency ({load.CurrentLevel:F0} → {load.TargetLevel:F0}{load.Config.LevelUnit})",
            endTime);
          return;
        }

        // Binary-search for the MAXIMUM session that satisfies each step's conditions.
        // All condition predicates are monotone: a shorter session is never harder to satisfy,
        // so the search returns the longest session that still passes — e.g. for Optimal this is
        // "charge the EV as long as possible while the house battery still reaches ~100% via PV".
        //
        // Every step's session end is capped by tomorrowMax (not todayMax — computed below only
        // for the early "no window at all" bail-out): each mode's own predicate (WillReachMaxSocToday,
        // IsOvernightMinSocOk, …) is what actually constrains how far a session may run, letting a
        // session that already satisfies its mode's requirement extend into the evening/overnight
        // — e.g. Optimal draining the battery after reaching 100% via PV, or Priority/PriorityPlus
        // continuing to drain past sunset down to minSoC.




        // Today's and tomorrow's window ends (capped to full session duration if shorter).
        // Fall back to far-future when no PV is forecast (null) so the session is only
        // bounded by durationMinutes — same behaviour as the old PVWindows fallback.
        // FindLoadWindow is private and reads live HA: not unit tested (its conditions: FindWindowConditionTests).
        var farFuture   = currentSlot.AddDays(2);
        var todayMax    = Min(EndFor(currentSlot), baseResult.LastRelevantPVEnergyToday    ?? farFuture);
        tomorrowMax = Min(EndFor(currentSlot), baseResult.FirstRelevantPVEnergyTomorrow ?? farFuture);

        if (todayMax <= currentSlot && tomorrowMax <= currentSlot)
        { SetResult([], false, $"No charging window before next PV ({load.Config.Name})", null); return; }

        // The published import-price horizon (today + tomorrow once published) — bounds
        // PriorityPlus's bonus ruleset's forward scan below: once prices run out there's nothing
        // left to evaluate for a price-based decision. Published only: the simulation's prices
        // beyond it are estimates, and a session shouldn't be committed to an estimated price.
        priceHorizonEnd = baseInput.PriceHorizonEnd(currentSlot);

        // Optional "ready by" deadline — only PriorityPlus's price scan uses it (it may then exceed
        // the price threshold to finish in time); Optimal/Priority keep their own rules.
        readyBy = load.ReadyByTime is { } rb ? TimeRange.NextOccurrence(rb, now) : null;

        // ── Numbered-mode ladder, climbed from the bottom ───────────────────────────────────────
        // Optimal/Priority/PriorityPlus (LoadSchedulingMode = 10/20/30) are each a complete,
        // self-contained ruleset. Starting from the selected mode's own ruleset, the function
        // runs Optimal's ruleset first (every mode is >= Optimal); if it returns ChargeNow=true,
        // done — nothing else matters. If it returns false, and the selected mode is higher than
        // Optimal, Priority's complete ruleset gets its turn, same logic. If that also returns
        // false and the mode is PriorityPlus, PriorityPlus's one additional (bonus) ruleset gets
        // the final say. The gaps in the mode numbering are deliberate room for a future ruleset
        // to slot in without touching this structure.
        //
        // Optimal's ruleset doesn't decide anything "about Optimal mode" — it just answers "would
        // PV alone cover this," which is equally meaningful regardless of which outer mode
        // selected it, so it needs no change to run for Priority/PriorityPlus too: only its outer
        // mode-equality check (now provided by the climb below) is gone, its internal SoC-
        // threshold logic is untouched.
        //
        // Each ruleset function returns true once it has produced a result via SetResult
        // (whether that result is ChargeNow=true or a definite/deferred "no"), and false if it
        // genuinely decided nothing at all. The latter can only happen for whichever ruleset ends
        // up being the mode's own ceiling (nothing above it to climb to), and matches today's
        // existing fallthrough behaviour exactly: it reaches the same generic "No valid window"
        // fallback at the very bottom that every mode already shares.





        // `load.ChargeNow` otherwise still holds its STALE value from the previous cycle here —
        // e.g. left over as true from Emergency mode, or from before a manual mode switch — until
        // some ruleset below explicitly calls SetResult. Reset it so a ruleset that falls through
        // without deciding anything (common — e.g. Optimal's conditions just don't match) is never
        // misread by the "if (load.ChargeNow) return;" checks below as having just decided to
        // charge, which would stop the climb on a leftover value instead of an actual decision.
        load.ChargeNow = false;

        Climb();

        // Preview of the sessions after this one (e.g. a PV session ending at dusk, then a cheap
        // window after midnight). Only PriorityPlus can price-plan ahead: Optimal/Priority decide
        // on PV and battery state as it is at the time. Never fed into the control simulation.
        if (load.Mode == LoadSchedulingMode.PriorityPlus)
          load.PlannedSessions = SessionPlanner.PlanFollowUpSessions(baseInput, load.ExtraLoads, energyNeededWh, priceHorizonEnd, readyBy);
      }

      void SetResult(List<ExtraLoad> extraLoads, bool chargeNow, string reason, DateTime? end)
      {
        decided = true;
        load.ExtraLoads = extraLoads;
        load.ChargeNow = chargeNow;
        load.ChargeReason = AtPricesShown(baseInput, reason);
        load.PredictedEnd = end;
      }

      // End of a session from `start` that delivers the energy still needed — the one conversion from
      // energy to window (SessionPlanner.EndForEnergy): counted from now in the running slot.
      DateTime EndFor(DateTime start) => SessionPlanner.EndForEnergy(start, energyNeededWh, chargeRateW, now);

      // Helpers — all capture the local scope (currentSlot, chargeRateW, load, baseInput, …)
      // RunSim returns a full SimulationResult so predicates can use its derived properties
      // (WillReachMaxSocToday, IsOvernightMinSocOk, HasNewGridVs, IsGridCheapVs) directly.
      SimulationResult RunSimFrom(DateTime start, DateTime end) => baseInput.SimulateWith(session.Between(start, end));

      // True when a session from `start` to `end` is long enough to avoid the min-window
      // oscillation guard — either the load's natural duration is already shorter than
      // MinWindowMinutes (it ends cleanly via "target reached" next cycle, so a marginal window
      // flipping on/off isn't a concern), no minimum is configured, or the window itself is
      // already at least that long. Shared by every "found a session" call site below —
      // FindMax and the scheduled sessions — so the guard's definition
      // can't drift between them.
      bool MeetsMinWindow(DateTime start, DateTime end) =>
        durationMinutes < load.Config.MinWindowMinutes ||
        load.Config.MinWindowMinutes <= 0 ||
        (end - Max(start, now)).TotalMinutes >= load.Config.MinWindowMinutes;

      // Binary search: max session end in (currentSlot, maxEnd] satisfying predicate.
      // Predicate must be monotone: shorter session → easier to satisfy.
      // Returns null if no 15-min session satisfies it, or if the found window is shorter
      // than MinWindowMinutes (prevents oscillation from marginal windows).
      //
      // One forecast for every mode: a running session is judged on the PV forecast without the short-term live
      // correction (the day ratio stays) — a cloud is bridged by the battery and never ends it (the user, 2026-12-19;
      // constructed summer noon at 30 %: a 15-min cloud ended the session at the next quarter instead of 16:15,
      // OptimalCloudTests). A start keeps the full correction. The predicate gets the plan without the session on the
      // same forecast.
      DateTime? FindMax(DateTime maxEnd, Func<SimulationResult, SimulationResult, bool> holds)
      {
        if (judged is null)
        {
          var calm = wasActive ? baseInput.WithPvPrediction(_house.PvPredictionWh(now, nearTerm: false)) : baseInput;
          judged = (calm, wasActive ? EnergySimulator.Simulate(calm) : baseResult);
        }
        var (input, without) = judged.Value;
        var end = SessionPlanner.FindMaxSessionEnd(currentSlot, maxEnd, e => input.SimulateWith(session.Between(currentSlot, e)), sim => holds(sim, without));
        return end is not null && MeetsMinWindow(currentSlot, end.Value) ? end : null;
      }

      // Shared by both rulesets below — fires regardless of which one's own blocks led here,
      // exactly where it always has. The simulation re-runs every 15 s and at borderline SoC
      // levels a predicate can flip on/off every cycle; once a session starts, keep it active
      // for MinWindowMinutes before letting the simulation stop it. Hard-stop safety checks
      // inside each ruleset (SoC gates, Optimal's stop floor) always run BEFORE this and take
      // immediate effect regardless of the latch — the latch is for simulation transients, not
      // hardware state.
      //
      // Bypassed when load.Mode no longer matches SessionStartMode, OR when any of the live
      // settings that fed the original decision (SessionStartSettings — min SoC floors,
      // EnforcePreferredSoc, the force-charge price threshold, the target level) have since
      // changed: the latch exists to smooth over marginal predicate flips WITHIN one decision
      // made under one set of conditions, not to keep echoing a PREVIOUS decision after the
      // user deliberately changes mode OR any of the settings that decision was based on — any
      // such manual change should take effect on the next cycle, not silently wait out up to
      // MinWindowMinutes of a decision that no longer reflects the current configuration.
      bool TryMinWindowLatch()
      {
        var currentSettings = SessionStartSettings.Of(baseInput, load.TargetLevel, load.ReadyByTime);

        if (wasActive && load.SessionStartTime.HasValue && load.Config.MinWindowMinutes > 0
            && load.SessionStartMode == load.Mode
            && load.SessionStartSettings == currentSettings)
        {
          var elapsedMin = (now - load.SessionStartTime.Value).TotalMinutes;
          if (elapsedMin < load.Config.MinWindowMinutes)
          {
            // Only a block that has started runs from now; a split's later block keeps its time.
            var latchedLoads = previousLoads
              .Select(e => e.StartTime <= currentSlot ? e.Between(currentSlot, e.EndTime) : e)
              .ToList();
            SetResult(latchedLoads, true,
              $"Latched ({load.Config.Name}: {elapsedMin:F0}/{load.Config.MinWindowMinutes} min min-on)",
              previousEnd);
            return true;
          }
        }
        return false;
      }

      // ── Optimal's ruleset ────────────────────────────────────────────────────────────────────
      // House reaches ~100% even WITH EV running; overnight OK; no new grid. Solar-surplus mode:
      // only active during the PV window (InPVPeriod) — outside PV hours the simulation sits at
      // the edge of overnight-SoC thresholds and oscillates every 15 s as tiny SoC changes flip
      // the binary-search result, so outside today's PV window this instead searches for a
      // window in tomorrow's PV period so the scheduled run is still visible on the dashboard
      // (chargeNow=false, ExtraLoad carries the future window).
      //
      // Start gate: never activates when current SoC < PreferredMinimalSoC, regardless of
      //   EnforcePreferredSoC. Prevents morning charging that would draw from an already-low
      //   battery before PV has had a chance to recharge it.
      // Stop gate (hysteresis): once active, continue only while
      //   SoC ≥ max(preferred − 10 %, absolute + 5 %) — the −10 % band prevents on/off cycling
      //   near the start threshold; the absolute+5 floor keeps the stop threshold safely above
      //   the hardware minimum even when preferred is configured close to absolute.
      void RunOptimalRuleset()
      {
        if (baseResult.CurrentPVPeriod != PVPeriods.InPVPeriod)
        {
          var tomorrowPVStart = baseResult.FirstRelevantPVEnergyTomorrow;
          var tomorrowPVEnd   = baseResult.LastRelevantPVEnergyTomorrow;
          if (tomorrowPVStart.HasValue && tomorrowPVEnd.HasValue)
          {
            var tomorrowOptMax = Min(EndFor(tomorrowPVStart.Value), tomorrowPVEnd.Value);
            if (tomorrowOptMax > tomorrowPVStart.Value)
            {
              var end = SessionPlanner.FindMaxSessionEnd(tomorrowPVStart.Value, tomorrowOptMax,
                e => RunSimFrom(tomorrowPVStart.Value, e),
                sim => sim.WillReachMaxSocTomorrow && PriorityHolds(sim, baseResult));
              if (end is not null && MeetsMinWindow(tomorrowPVStart.Value, end.Value))
              {
                SetResult(
                  [session.Between(tomorrowPVStart.Value, end.Value)],
                  false,
                  $"Scheduled tomorrow (Optimal {load.Config.Name}: {load.CurrentLevel:F0} → {load.TargetLevel:F0}{load.Config.LevelUnit})",
                  end);
                return;
              }
            }
          }
          SetResult([], false, $"Optimal: outside PV window ({baseResult.CurrentPVPeriod})", null);
          return;
        }

        int preferred  = _house.Battery.PreferredMinimalSoC;
        int stopFloor  = Math.Max(preferred - 10, _house.Battery.AbsoluteMinimalSoC + 5);
        int currentSoC = _house.Battery.BatterySoc;

        if (!wasActive && currentSoC < preferred)
        {
          SetResult([], false,
            $"Optimal: SoC {currentSoC}% < preferred min {preferred}% — waiting for battery to charge", null);
          return;
        }
        if (wasActive && currentSoC < stopFloor)
        {
          SetResult([], false,
            $"Optimal: SoC {currentSoC}% dropped below stop floor {stopFloor}% (preferred {preferred}% − 10%)", null);
          return;
        }

        if (TryMinWindowLatch()) return;

        var mainEnd = FindMax(tomorrowMax, OptimalHolds);
        if (mainEnd is not null)
        {
          SetResult([session.Between(currentSlot, mainEnd.Value)],
            true, $"Charging (Optimal {load.Config.Name}: {load.CurrentLevel:F0} → {load.TargetLevel:F0}{load.Config.LevelUnit}, bat={_house.Battery.BatterySoc}%)", mainEnd);
        }
      }

      // ── Priority's ruleset (shared verbatim by PriorityPlus, via the climb below) ──────────
      // May draw the battery down to the preferred minimum — Optimal's ruleset above already
      // established PV alone doesn't cover this. A planned load is foreseen: it never uses the band
      // between the preferred and the absolute minimum, which is left for unforeseen loads.
      void RunPriorityRuleset()
      {
        // Schedule new sessions as late as possible before sunrise. Nothing recharges the
        // battery between sunset and sunrise, so the battery's lowest point of the whole night
        // is the same regardless of WHEN within that window the EV runs (same total Wh consumed
        // by sunrise either way) — the real difference is how LONG the battery sits at that
        // reduced level with little headroom left. A session that starts at dusk leaves it
        // exposed for the rest of the night; one timed to finish right as the sun comes up
        // leaves it exposed for only its own duration — minimizing the TIME an unpredicted load
        // spike the simulation's forecast never saw coming has to find a depleted battery.
        //
        // An already-active session is NOT affected here — see the dusk-stop check below, which
        // only cuts off a session once it's past its own anti-oscillation latch, not one still
        // settling in.
        if (!wasActive && baseResult.CurrentPVPeriod is PVPeriods.AfterPV or PVPeriods.BeforePV)
        {
          // The relevant upcoming sunrise: today's own (if we're already in the pre-dawn hours
          // before it) or tomorrow's (if it's still evening and today's sunrise already passed).
          var nextSunrise = baseResult.CurrentPVPeriod == PVPeriods.BeforePV
            ? baseResult.FirstRelevantPVEnergyToday
            : baseResult.FirstRelevantPVEnergyTomorrow;

          if (nextSunrise.HasValue && nextSunrise.Value > currentSlot)
          {
            // The ideal target: as late as possible while still leaving enough time to fully
            // complete the session — never earlier than now.
            var idealStart = Max(currentSlot, nextSunrise.Value.AddMinutes(-durationMinutes));

            // Does the ideal placement actually stay safe? Simulating the EV continuously from
            // idealStart through sunrise is the WORST case for that start point (longest
            // possible draw) — a shorter session from the same start can only be safer, so if
            // this passes, the full natural duration from idealStart is guaranteed safe too.
            //
            // If it does NOT pass — e.g. the house's own unassisted overnight trajectory already
            // bottoms out just above the floor right before sunrise, so even a single 15-minute
            // EV slice added anywhere pushes the whole rest of the night's (permanently lowered,
            // nothing recharges it before sunrise) trajectory under the floor — searching for a
            // SHORTER session from this same idealStart cannot help, since the problem isn't
            // duration, it's that idealStart itself is already too early for the thin remaining
            // margin. The only lever that helps is starting LATER, even at the cost of a
            // shorter, partial charge — exactly "use up as much as possible" once the ideal case
            // isn't available.
            var start = FindLatestSessionStart(idealStart, nextSunrise.Value, load.Config.MinWindowMinutes,
              s => RunSimFrom(s, nextSunrise.Value),
              sim => PriorityHolds(sim, baseResult));

            if (start is not null)
            {
              // Safe for the full remaining window from `start` through sunrise, so a shorter
              // session (stopping once the EV's own energy need is met) is safe too.
              var end = Min(EndFor(start.Value), nextSunrise.Value);

              if (MeetsMinWindow(start.Value, end))
              {
                if (start.Value <= currentSlot)
                {
                  // Last call — waiting any longer risks not finishing before sunrise. Start now.
                  SetResult(
                    [session.Between(currentSlot, end)],
                    true,
                    $"Charging ({load.Mode} {load.Config.Name}: last call before sunrise, {load.CurrentLevel:F0} → {load.TargetLevel:F0}{load.Config.LevelUnit}, bat={_house.Battery.BatterySoc}%)",
                    end);
                }
                else
                {
                  // Still time to spare — defer the start to minimize how long the battery sits
                  // drawn down overnight.
                  SetResult(
                    [session.Between(start.Value, end)],
                    false,
                    $"Scheduled ~{start.Value:HH:mm} ({load.Mode} {load.Config.Name}: deferring to minimize overnight battery drawdown time)",
                    end);
                }
                return;
              }
            }
          }

          SetResult([], false,
            $"{load.Mode}: outside PV hours ({baseResult.CurrentPVPeriod}) — deferring to minimize overnight battery drawdown time", null);
          return;
        }

        // Real-time battery SoC gate at the preferred minimum (a planned load never uses the band
        // below it, see above).
        //
        // Without this gate, the simulation's IsOvernightMinSocOk looks at the NEXT overnight
        // window (sunset today → sunrise tomorrow). In the pre-dawn hours that window is 18h
        // away — the battery will have fully recharged by then, so the check always passes even
        // while the current overnight drain pushes SoC below the required floor. This gate
        // provides a direct live-SoC check the simulation cannot substitute for.
        //
        // Restarting uses a Schmitt trigger (LoadSchedulingDecision.PrioritySoCGateOk) rather
        // than the bare floor: without hysteresis, a session that just stopped at the floor
        // restarts on the next tiny SoC uptick and immediately drains back under the floor
        // again. PV surplus that already covers the charge rate bypasses the wait since it
        // won't draw the battery down further.
        {
          int socFloor = _house.Battery.PreferredMinimalSoC;
          int currentSoC = _house.Battery.BatterySoc;
          int netPvW = _house.NetPvForLoadsW;

          if (!LoadSchedulingDecision.PrioritySoCGateOk(wasActive, currentSoC, socFloor, netPvW, chargeRateW, PrioritySoCHysteresisPct, PvBypassMinSocBufferPct))
          {
            // Three distinct reasons the gate can block a restart — report the one that's
            // actually true, rather than always blaming "PV insufficient" regardless of cause.
            // Always state the REAL restart thresholds (PV-covered buffer floor, full hysteresis
            // floor), even while SoC is still below socFloor itself — crossing socFloor alone is
            // never enough to restart, and a message that only mentions socFloor reads as if it were.
            int restartFloor   = socFloor + PrioritySoCHysteresisPct;
            int pvRestartFloor = socFloor + PvBypassMinSocBufferPct;
            string reason;
            if (currentSoC < socFloor)
              reason = wasActive
                ? $"{load.Mode}: SoC {currentSoC}% < floor {socFloor}% — stopping, battery depleted"
                : $"{load.Mode}: SoC {currentSoC}% < floor {socFloor}% — waiting to recover above {socFloor}%, then {pvRestartFloor}%+ with PV or {restartFloor}%+ to restart";
            else if (currentSoC < pvRestartFloor)
              reason = $"{load.Mode}: SoC {currentSoC}% < restart floor {restartFloor}% (need {pvRestartFloor}%+ before a PV-covered restart is even considered) — waiting for battery to recover";
            else
              reason = $"{load.Mode}: SoC {currentSoC}% < restart floor {restartFloor}% (net PV {netPvW}W < {chargeRateW}W needed) — waiting for battery to recover or PV to cover the load";

            SetResult([], false, reason, null);
            return;
          }
        }

        if (TryMinWindowLatch()) return;

        // Stop a long-running active session at dusk. Companion to the late-start scheduling
        // above, for a session that was already running when the sun set. Only fires in the
        // evening (AfterPV) — NOT pre-dawn (BeforePV), exactly where draining right up to
        // sunrise is the point. Only reached once the min-window latch above has let a freshly
        // started session finish its own anti-oscillation window — a session still settling in
        // is never cut off mid-latch, but a "normal" long-running daytime charge that's still
        // going at dusk is stopped here rather than continuing through the riskiest part of the
        // night.
        if (wasActive && baseResult.CurrentPVPeriod == PVPeriods.AfterPV)
        {
          SetResult([], false,
            $"{load.Mode}: stopping at dusk to preserve overnight battery margin — resumes pre-dawn",
            null);
          return;
        }

        // Overnight OK, no new grid; house does NOT need to reach 100%. Uses tomorrowMax so a
        // continuous session can extend past sunset, draining the battery down to minSoC — but
        // the two blocks above mean this is now mainly reached during the day (continuing a
        // session that started in daylight) or in the pre-dawn hours (the late-start block
        // above already started it there, as late as possible before sunrise, and this just
        // continues finding its end).
        var stepEnd = FindMax(tomorrowMax, PriorityHolds);
        if (stepEnd is not null)
        {
          SetResult([session.Between(currentSlot, stepEnd.Value)],
            true, $"Charging ({load.Mode} {load.Config.Name}: {load.CurrentLevel:F0} → {load.TargetLevel:F0}{load.Config.LevelUnit}, bat={_house.Battery.BatterySoc}%)", stepEnd);
        }
      }

      // ── PriorityPlus's bonus ruleset ─────────────────────────────────────────────────────────
      // Tried only once Priority's complete ruleset above has already concluded it can't charge
      // this cycle. Day or night doesn't matter here, only price — see FindBestPriceAwareStart.
      void RunPriorityPlusBonusRuleset()
      {
        // A running session is never stopped just to wait for a cheaper start later. A planned
        // later start from last cycle stays preferred (see FindBestPriceAwareStart).
        // A session uses the house battery if that needs no extra grid (like Priority) or costs less than
        // directly from the grid (round-trip loss included); otherwise it runs directly from the grid.
        // A running session keeps its supply (no flip-flop between battery and grid).
        bool? keepFromGrid = wasActive ? previousLoads.FirstOrDefault()?.FromGrid : null;
        // A split session (two blocks) whose first block has ended pauses as planned: it isn't "running" for the
        // rule that keeps a running session going — that rule is for noise, not for the planned pause.
        bool running = wasActive && !(previousLoads.Count > 1 && previousLoads[0].EndTime <= now);
        var price = pricer.Value;
        ExtraLoad Supplied(DateTime start, DateTime end) =>
          SessionPlanner.ChooseSupply(l => baseInput.SimulateWith(l), session.Between(start, end), baseResult, keepFromGrid, price).Load;
        SimulationResult RunSuppliedSimFrom(DateTime start, DateTime end) =>
          SessionPlanner.ChooseSupply(l => baseInput.SimulateWith(l), session.Between(start, end), baseResult, keepFromGrid, price).Sim;
        var planned = SessionPlanner.FindBestPriceAwareStart(currentSlot, priceHorizonEnd, energyNeededWh, chargeRateW, RunSuppliedSimFrom, baseResult,
          readyBy, running ? float.PositiveInfinity : SessionPlanner.DefaultMinSavingFraction,
          preferredStart: running ? null : previousLoads.FirstOrDefault(e => e.EndTime > now)?.StartTime, minWindowMinutes: load.Config.MinWindowMinutes, now: now,
          pricer: price);
        if (planned is not { } p) return;
        load.PriceScan = AtPricesShown(baseInput, p.Scan ?? "n/a");

        // Two blocks with a pause, where the unbroken session runs through dearer quarters (SessionPlanner.FindSplit).
        if (p.Choice is StartChoice.Earliest or StartChoice.Cheaper or StartChoice.DeadlineEarliest or StartChoice.DeadlineCheapest
            && SessionPlanner.FindSplit(baseInput.QuarterHourlyImportPrices, currentSlot, readyBy ?? SplitHorizon(), energyNeededWh, session,
                 load.Config.MinWindowMinutes, load.Config.MinOffMinutes, startNow: running,
                 l => SessionPlanner.ChooseSupply(sessions => baseInput.SimulateWith(sessions), l, baseResult, keepFromGrid, price).Sim, baseResult, p, now,
                 price) is { } split)
        {
          var blocks = SessionPlanner.ChooseSupply(sessions => baseInput.SimulateWith(sessions), split.Sessions, baseResult, keepFromGrid, price).Loads;
          var first = blocks[0];
          bool firstNow = first.StartTime <= currentSlot;
          load.PriceScan = AtPricesShown(baseInput, $"{p.Scan} · split {first.StartTime:HH:mm}–{first.EndTime:HH:mm} + {blocks[1].StartTime:HH:mm}–{blocks[1].EndTime:HH:mm} saves {split.SavingEur.ToString("F2", CultureInfo.InvariantCulture)} €");
          string splitWhy = $"split: {first.StartTime:HH:mm}–{first.EndTime:HH:mm}, pause, {blocks[1].StartTime:HH:mm}–{blocks[1].EndTime:HH:mm} ({split.SavingEur.ToString("F2", CultureInfo.InvariantCulture)} € cheaper than unbroken)";
          SetResult([.. blocks], firstNow,
            firstNow
              ? $"Charging (PriorityPlus {load.Config.Name}: {splitWhy}, {load.CurrentLevel:F0} → {load.TargetLevel:F0}{load.Config.LevelUnit}, bat={_house.Battery.BatterySoc}%)"
              : wasActive
                ? $"Paused as planned until ~{first.StartTime:HH:mm} (PriorityPlus {load.Config.Name}: {splitWhy})"
                : $"Scheduled ~{first.StartTime:HH:mm} (PriorityPlus {load.Config.Name}: {splitWhy})",
            blocks[1].EndTime);
          return;
        }

        // Without a deadline a split may not reach where the unbroken scan doesn't look: sessions must end
        // ConsequenceMarginHours before the simulation does (their grid consequences stay inside the horizon).
        DateTime SplitHorizon()
        {
          var simEnd = baseResult.Slots[^1].Time.AddMinutes(TimeRange.SlotMinutes).AddHours(-SessionPlanner.ConsequenceMarginHours);
          return simEnd < priceHorizonEnd ? simEnd : priceHorizonEnd;
        }

        var end = p.End ?? EndFor(p.Start);
        if (!MeetsMinWindow(p.Start, end)) return;

        string why = p.Choice switch
        {
          StartChoice.Cheaper          => $"cheapest window, {p.SavingPercent:F0}% cheaper than the earliest",
          StartChoice.DeadlineCheapest => $"ready by {readyBy:HH:mm} — cheapest start that finishes in time, above price threshold",
          StartChoice.DeadlineEarliest => $"ready by {readyBy:HH:mm} — above price threshold, no later start clearly cheaper",
          StartChoice.DeadlineNow      => $"ready by {readyBy:HH:mm} — can't finish in time, charging now",
          StartChoice.Partial          => $"cheap window only until {end:HH:mm}, rest later",
          _                            => "earliest cheap grid-assisted window",
        };
        bool startNow = p.Start <= currentSlot;
        SetResult(
          [Supplied(p.Start, end)],
          startNow,
          startNow
            ? $"Charging (PriorityPlus {load.Config.Name}: {why}, {load.CurrentLevel:F0} → {load.TargetLevel:F0}{load.Config.LevelUnit}, bat={_house.Battery.BatterySoc}%)"
            : $"Scheduled ~{p.Start:HH:mm} (PriorityPlus {load.Config.Name}: {why})",
          end);
      }

      // The climb. For the currently selected mode, each tier at or below its number gets a
      // turn in ascending order. ChargeNow == true stops immediately — nothing higher matters
      // once something allows charging. Otherwise each tier runs to completion regardless of
      // whether it "won"; the final `if (!decided)` below only fires the generic fallback if
      // NO tier (including the mode's own ceiling) ever called SetResult at all — a tier's own
      // "no" (even just a deferred prediction) always stands once reached.
      void Climb()
      {
        if ((int)load.Mode >= (int)LoadSchedulingMode.Optimal)
        {
          RunOptimalRuleset();
          if (load.ChargeNow) return;
        }

        if ((int)load.Mode >= (int)LoadSchedulingMode.Priority)
        {
          RunPriorityRuleset();
          if (load.ChargeNow) return;
        }

        if ((int)load.Mode >= (int)LoadSchedulingMode.PriorityPlus)
        {
          RunPriorityPlusBonusRuleset();
          if (load.ChargeNow) return;
        }

        if (!decided)
          SetResult([], false, $"No valid window ({load.Mode} {load.Config.Name}: {load.CurrentLevel:F0}{load.Config.LevelUnit}, bat={_house.Battery.BatterySoc}%)", null);
      }
    }

    /// <summary>Latest start before a fixed end whose simulation passes a predicate; a linear scan backward (the predicate isn't monotone: grid charging jumps between price windows).</summary>
    /// <param name="minStart">Earliest start.</param>
    /// <param name="fixedEnd">Session end.</param>
    /// <param name="minSessionMinutes">Shortest session.</param>
    /// <param name="runSimFrom">Simulates a session starting at the given time.</param>
    /// <param name="predicate">Condition on the simulation.</param>
    /// <returns>The start; null if none passes.</returns>
    private static DateTime? FindLatestSessionStart(
      DateTime minStart, DateTime fixedEnd, int minSessionMinutes,
      Func<DateTime, SimulationResult> runSimFrom,
      Func<SimulationResult, bool> predicate)
    {
      int maxSteps = (int)(fixedEnd - minStart).TotalMinutes / 15;
      int minSteps = Math.Max(1, (minSessionMinutes + 14) / 15);
      if (maxSteps < minSteps) return null;

      for (int step = minSteps; step <= maxSteps; step++)
      {
        var candidateStart = fixedEnd.AddMinutes(-step * 15);
        if (predicate(runSimFrom(candidateStart)))
          return candidateStart;
      }
      return null;
    }

    /// <summary>Earlier of two times.</summary>
    /// <param name="a">First time.</param>
    /// <param name="b">Second time.</param>
    private static DateTime Min(DateTime a, DateTime b) => a < b ? a : b;
    /// <summary>Later of two times.</summary>
    /// <param name="a">First time.</param>
    /// <param name="b">Second time.</param>
    private static DateTime Max(DateTime a, DateTime b) => a > b ? a : b;

    /// <summary>The steering plan's decision for the running quarter (the DP's while it steers, else the greedy
    /// simulation's) — before the user override, the battery hold for a grid load and the bug-fix kick: the plan's own
    /// state, the DP's next run plans from it (<see cref="Optimizer.DpSteering.RunningInput"/>).</summary>
    /// <param name="now">Current time.</param>
    /// <returns>The state; null before the first simulation.</returns>
    public InverterState? SteeredState(DateTime now)
    {
      if (_simulationResult is null || _simulationResult.Slots.Count == 0) return null;
      var timeline = SteeringTimeline;
      return (timeline.FirstOrDefault(s => s.Time == now.FloorToQuarterHour()) ?? timeline[0]).State;
    }

    /// <summary>
    /// The live rules on the plan's mode, in order: no import price → plain normal (<see cref="WithoutPrices"/>); a hold
    /// for a grid load that isn't drawing → normal (<see cref="LoadSchedulingDecision.LiveLoadHold"/>); last, the
    /// enforced minimum over whatever came out (<see cref="LoadSchedulingDecision.FloorHold"/>, review 2026-12-18 — every
    /// substitute must keep it). The user override comes before, the bug-fix kick after.
    /// </summary>
    /// <param name="planned">The plan's state.</param>
    /// <param name="priceNow">An import price covers now.</param>
    /// <param name="fromGridLoadDrawing">A load whose session runs from the grid draws power.</param>
    /// <param name="enforced">The preferred minimum is enforced.</param>
    /// <param name="socPct">The battery's SoC, %.</param>
    /// <param name="floorPct">The preferred minimum, %.</param>
    /// <param name="deficit">The house (with the loads drawing) takes more than PV gives.</param>
    public static InverterState LiveRules(InverterState planned, bool priceNow, bool fromGridLoadDrawing, bool enforced, int socPct,
      int floorPct, bool deficit) =>
      LoadSchedulingDecision.FloorHold(LoadSchedulingDecision.LiveLoadHold(WithoutPrices(planned, priceNow), fromGridLoadDrawing),
        enforced, socPct, floorPct, deficit);

    /// <summary>The plan's state, or plain normal when no import price covers now (every source without data and nothing
    /// held, <see cref="PriceList.MergeHeld"/>): the plan then priced the grid at 0 € and would charge from it.</summary>
    /// <param name="planned">The plan's state.</param>
    /// <param name="priceNow">Whether an import price covers now.</param>
    public static InverterState WithoutPrices(InverterState planned, bool priceNow) =>
      priceNow ? planned : new InverterState(InverterModes.normal, ForceChargeReasons.NoPrices);

    /// <summary>Inverter command now: the simulation's running slot, or the user override. Neither the override nor
    /// the bug-fix kick below changes the plan's own state (<see cref="_planMode"/>): the simulation always continues
    /// from what it decided itself.</summary>
    /// <param name="now">The cycle's time — never the clock again: read a moment later, at a quarter boundary it took the
    /// next quarter's slot of a plan made for the one before (live 2026-11-22 13:29:59: feedin_priority for 14 s).</param>
    public InverterState ProposedStateAt(DateTime now)
    {
      if (_simulationResult is null || _simulationResult.Slots.Count == 0)
        return _planMode;

      var planned = SteeredState(now) ?? _planMode;

      // ── User override ──────────────────────────────────────────────────────────────────
      // Only affects the command sent to the inverter right now.
      if (OverrideMode != InverterModes.automatic)
        return new InverterState(OverrideMode, ForceChargeReasons.UserMode);

      planned = LiveRules(planned, Prices.HasImportPriceAt(now),
        SchedulableLoads.Any(l => l.IsDrawingPower && l.ExtraLoads.Any(e => e.FromGrid && e.Covers(now))),
        Battery.EnforcePreferredSoC, Battery.BatterySoc, Battery.HardFloorPct,
        deficit: Deficit(_loadRunningAverage.Average, ActiveSchedulableLoadPowerW(), CurrentAveragePVPower));

      // ── Inverter bug fix ──────────────────────────────────────────────────────────────
      // An inverter that fails to switch to the battery in "normal" mode at low house loads
      // (50–300 W) and draws from the grid instead. This can't be predicted or simulated —
      // it's detected live by watching the running-average grid power.
      // After ~1 min of the condition (4 consecutive ticks), briefly force-discharge to
      // kick the inverter back into battery mode.
      if (planned.Mode == InverterModes.normal
          && CurrentAverageGridPower is > 50 and < 300
          && Battery.BatterySoc > Battery.PreferredMinimalSoC)   // already at least the absolute one
      {
        if (_bugFixCounter <= 4)
        {
          _bugFixCounter++;
        }
        else
        {
          _bugFixCounter = 0;
          return new InverterState(InverterModes.force_discharge, ForceChargeReasons.BugFixMode);
        }
      }
      else
      {
        _bugFixCounter = 0;
      }

      return planned;
    }

    /// <summary>Base house load (without active schedulable loads), 5-min average, W.</summary>
    public int CurrentAverageHouseLoad => _loadRunningAverage.GetAverage();

    /// <summary>PV power, 15-min average, W.</summary>
    public int CurrentAveragePVPower => _pvRunningAverage.GetAverage();

    /// <summary>
    /// PV left for the extra loads, W: PV's average less the house load's (which leaves the drawing loads out already —
    /// <see cref="ActiveLoadW"/>). The published <c>net_pv_w</c> took a load's power out a second time and showed a
    /// surplus that big too high (review 2026-12-18).
    /// </summary>
    public int NetPvForLoadsW => CurrentAveragePVPower - CurrentAverageHouseLoad;

    private readonly CounterInterpolator _pvEnergyToday = new(100);

    /// <summary>Adds a PV reading to the average and the PV energy interpolation.</summary>
    /// <param name="watts">PV power, W.</param>
    private void AddPVPower(int watts)
    {
      _pvRunningAverage.AddValue(watts);
      _pvEnergyToday.AddPower(DateTime.Now, watts);
    }

    /// <summary>Today's PV energy (Wh): the inverter counter (0.1 kWh steps) made continuous with
    /// the PV power since its last step (<see cref="CounterInterpolator"/>).</summary>
    private int ActualPVEnergyTodayWh()
    {
      if (PVCC_Config.TodayPVEnergyEntity.TryGetStateValue(out float wh))
        return _pvEnergyToday.Value(DateTime.Now, (int)wh);
      return 0;
    }

    /// <summary>Grid power, 1-min average, W (positive = import).</summary>
    public int CurrentAverageGridPower => _gridRunningAverage.GetAverage() * -1;

    /// <summary>Adds a grid reading to the 1-min average.</summary>
    /// <param name="value">Grid sensor value, W (negative = import).</param>
    public void AddAverageGridPowerValue(int value)
    {
      _gridRunningAverage.AddValue(value);
    }

    /// <summary>The simulation timeline (now → end of tomorrow) from the last RunSimulation() call.</summary>
    public IReadOnlyList<SimulationSlot> SimulationTimeline => _simulationResult?.Slots ?? [];

    /// <summary>Share the planning input's house load is raised by (<see cref="LoadModel.NightForecastTracker.LoadMargin"/>,
    /// else <see cref="PVConfig.LoadMarginPct"/>): a reserve for a load above the forecast, for the greedy simulation and
    /// the DP alike.</summary>
    public double LoadMargin { get; set; }

    /// <summary>The DP plan as slots while it steers (select.pv_control_planner = dp and fresh, Optimizer.DpSteering);
    /// null: the greedy simulation steers.</summary>
    public IReadOnlyList<SimulationSlot>? DpSteering { get; set; }

    /// <summary>The plan's state before a restart (<see cref="InverterCommand.RunningStateFromPublished"/>): the first
    /// simulation continues from it instead of "normal".</summary>
    /// <param name="state">The state that ran.</param>
    public void RestorePlanMode(InverterState state) => _planMode = state;

    /// <summary>The DP's options while its plan steers (set with <see cref="DpSteering"/>): EV and warm-water decisions are
    /// priced by the DP (<see cref="Optimizer.DpLoadPricer"/>); null: by the greedy simulation.</summary>
    public Optimizer.DpOptions? DpPricing { get; set; }

    /// <summary>The mode the steering plan runs now (<see cref="Optimizer.DpSteering.RunningInput"/>): the DP pricer's base plans from it.</summary>
    public InverterState? RunningState { get; set; }

    /// <summary>The plan the inverter command comes from: the DP's while it steers, else the greedy simulation's.</summary>
    public IReadOnlyList<SimulationSlot> SteeringTimeline => DpSteering is { Count: > 0 } dp ? dp : SimulationTimeline;

    /// <summary>Full simulation result including PV windows and derived predicates.</summary>
    public SimulationResult? SimulationState => _simulationResult;

    /// <summary>Same as <see cref="RunSimulation"/>.</summary>
    public void UpdatePredictions(DateTime now) => RunSimulation(now);

    /// <summary>Whether the load prediction's window must be rebuilt for a new day.</summary>
    /// <param name="window">The prediction's 48-h window.</param>
    /// <param name="now">Current time.</param>
    /// <returns>True if it doesn't start today or is empty.</returns>
    public static bool NeedsDayRollover(IReadOnlyDictionary<DateTime, int> window, DateTime now) =>
      window.Count == 0 || window.Keys.Min().Date != now.Date;

    private bool _loadRolloverFailed;
    private DateTime _lastLoadRetry;

    /// <summary>Rebuilds the load prediction for the new day; a failure is logged once until it works again.</summary>
    /// <param name="now">Current time.</param>
    private void RollOverLoadPrediction(DateTime now)
    {
      try
      {
        Prediction_Load.UpdateData(now);
      }
      catch (Exception ex)
      {
        if (!_loadRolloverFailed)
          PVCC_Logger.LogError(ex, "Load prediction for {Date:yyyy-MM-dd} failed — retrying every cycle", now.Date);
        _loadRolloverFailed = true;
        return;
      }
      if (Prediction_Load.DataOK && !NeedsDayRollover(Prediction_Load.TodayAndTomorrow, now))
      {
        PVCC_Logger.LogInformation("New day: load prediction recalculated for {Date:yyyy-MM-dd}", now.Date);
        _loadRolloverFailed = false;
      }
      else if (!_loadRolloverFailed)
      {
        PVCC_Logger.LogError("Load prediction for {Date:yyyy-MM-dd} invalid after recalculation — retrying every cycle", now.Date);
        _loadRolloverFailed = true;
      }
    }

    private readonly LoadDeviationTracker _loadDeviation = new();

    /// <summary>Whether the load's min-on or min-off latch holds (bypasses ignored).</summary>
    /// <param name="load">The load.</param>
    /// <param name="now">Current time.</param>
    private static bool IsLatched(SchedulableLoadRuntime load, DateTime now) =>
      load.ChargeNow
        ? load.SessionStartTime is { } s && (now - s).TotalMinutes < load.Config.MinWindowMinutes
        : SchedulableLoadRuntime.OffLatchUntil(load.SessionStopTime, load.Config.MinOffMinutes, now, true) is not null;

    /// <summary>Makes every schedulable load search its window again on the next cycle, and the DP plan at once
    /// (<see cref="ReplanRequested"/>) — one trigger for every planner (review 2026-12-18: new prices, a tariff switch, the
    /// house load off its forecast replanned only the loads; the DP waited up to its interval).</summary>
    /// <param name="reason">Why (shown as the plan reason).</param>
    public void RequestReplan(string reason)
    {
      foreach (var load in SchedulableLoads)
        load.RequestReplan(reason);
      WarmWater?.RequestReplan(reason);
      ReplanRequested?.Invoke(reason);
    }

    /// <summary>Called on every <see cref="RequestReplan"/> (PVControl: the DP runs right after the cycle).</summary>
    public Action<string>? ReplanRequested { get; set; }
  }
}
