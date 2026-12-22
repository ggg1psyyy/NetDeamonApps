using System;
using System.Threading.Tasks;
using NetDaemon.HassModel.Entities;
using static NetDeamon.apps.PVControl.PVControlCommon;
using Math = System.Math;

namespace NetDeamon.apps.PVControl;

/// <summary>Tracks energy costs: the import/export sums and the battery's average stored cost (kept in a <see cref="TotalStore"/>, shown in HA sensors).</summary>
public class CostTracker
{
  // Plausible range for battery average cost. Values outside this are floating-point
  // artefacts (underflow → near-zero, bad initial state → sky-high) and are clamped.
  public const float BatteryAvgCostMinEurPerKwh = 0.0001f;
  public const float BatteryAvgCostMaxEurPerKwh = 1.0f;

  // Last readings of the daily energy counters, kWh; NaN until the first reading.
  private readonly CounterReader _batteryInput = new(), _import = new(), _exportCounter = new();

  // ── Cost sums: kept here (RunningTotal, saved by the TotalStore), the sensors only show them ──
  /// <summary>Set by PVControl after entity registration.</summary>
  public Entity? SumExportEarningsEntity { get; set; }
  public Entity? SumImportCostBruttoEntity { get; set; }
  public Entity? SumImportCostEnergyOnlyEntity { get; set; }
  public Entity? SumImportCostNetworkOnlyEntity { get; set; }
  public Entity? SumImportExportNetCostEntity { get; set; }
  /// <summary>The battery's average cost, €/kWh (raw, no unit conversion).</summary>
  public Entity? BatteryAvgCostEntity { get; set; }

  private TotalStore? _store;
  private RunningTotal? _export, _importBrutto, _importEnergyOnly, _importNetworkOnly, _batteryAvg;

  /// <summary>The sums as kept (null until <see cref="UseStore"/>).</summary>
  public RunningTotal? ExportEarnings => _export;
  public RunningTotal? ImportCostBrutto => _importBrutto;

  /// <summary>Tracks the sums and the battery's average in the store (after the entities are set): the file's values, else HA's, else they wait.</summary>
  /// <param name="store">The store.</param>
  public void UseStore(TotalStore store)
  {
    _store = store;
    RunningTotal? Track(Entity? e, double min = double.MinValue, double max = double.MaxValue)
    {
      if (e is null) return null;
      var t = store.Track(new RunningTotal(e.EntityId, min, max));
      store.SeedFromHa(t, e.State);
      return t;
    }
    _export = Track(SumExportEarningsEntity);
    _importBrutto = Track(SumImportCostBruttoEntity);
    _importEnergyOnly = Track(SumImportCostEnergyOnlyEntity);
    _importNetworkOnly = Track(SumImportCostNetworkOnlyEntity);
    // Only plausible values: an artefact (underflow, a corrupt state) or the 0 of a new total is none. Kept in the file
    // like the sums: from HA's state alone an unavailable sensor at the start priced the stored energy at 0 (2026-12-22).
    _batteryAvg = Track(BatteryAvgCostEntity, BatteryAvgCostMinEurPerKwh, BatteryAvgCostMaxEurPerKwh);
  }

  /// <summary>Average cost of the energy in the battery, €/kWh; 0 while unknown (a first start).</summary>
  public float BatteryAvgCostPerKwh => (float)(_batteryAvg?.Value ?? 0);

  /// <summary>Starts from the current daily import, export and battery input counters.</summary>
  /// <exception cref="NullReferenceException">The daily energy entities are not configured.</exception>
  public CostTracker()
  {
    if (PVCC_Config.DailyExportEnergyEntity is null || PVCC_Config.DailyImportEnergyEntity is null)
      throw new NullReferenceException("DailyEnergyEntities not available");
    if (PVCC_Config.DailyExportEnergyEntity.TryGetStateValue(out float exportWh))
      CounterDeltaKwh(_exportCounter, exportWh);
    if (PVCC_Config.DailyImportEnergyEntity.TryGetStateValue(out float importWh))
      CounterDeltaKwh(_import, importWh);
    if (PVCC_Config.BatteryInputEnergyEntity?.TryGetStateValue(out float batteryInputWh) == true)
      CounterDeltaKwh(_batteryInput, batteryInputWh);
  }

  /// <summary>Adds an amount to a sum (it waits on top while the sum's start value isn't known).</summary>
  /// <param name="total">The sum; null = nothing to do.</param>
  /// <param name="entity">Its sensor (HA's state seeds a sum the file didn't have).</param>
  /// <param name="deltaEur">Amount to add in €.</param>
  private void Add(RunningTotal? total, Entity? entity, double deltaEur)
  {
    if (total is null) return;
    total.Add(deltaEur);
    _store?.SeedFromHa(total, entity?.State);
  }

  /// <summary>The net cost: import − export, when both are known.</summary>
  /// <param name="importBrutto">The import sum.</param>
  /// <param name="export">The export sum.</param>
  public static double? NetCost(RunningTotal? importBrutto, RunningTotal? export) =>
    importBrutto?.Value is { } i && export?.Value is { } e ? i - e : null;

  /// <summary>Publishes the known sums and the net cost, and saves them.</summary>
  private async Task PublishAsync()
  {
    foreach (var (total, entity) in new[] { (_export, SumExportEarningsEntity), (_importBrutto, SumImportCostBruttoEntity),
               (_importEnergyOnly, SumImportCostEnergyOnlyEntity), (_importNetworkOnly, SumImportCostNetworkOnlyEntity) })
      if (total?.Value is { } v && entity is not null)
        await PVCC_EntityManager.SetStateAsync(entity.EntityId, TotalStore.Format(v));
    if (NetCost(_importBrutto, _export) is { } net && SumImportExportNetCostEntity is not null)
      await PVCC_EntityManager.SetStateAsync(SumImportExportNetCostEntity.EntityId, TotalStore.Format(net));
    Save();
  }

  private void Save()
  {
    if (_store?.Save() is { } error)
      PVCC_Logger.LogWarning("Totals not saved: {Error}", error);
  }

  /// <summary>Blends the energy charged since the last reading into the battery's average cost.</summary>
  /// <param name="batteryInputWh">Daily battery input counter in Wh (base unit; resets at midnight).</param>
  /// <param name="sources">Sources of the charge (<see cref="SourceShares.ForBatteryCharge"/>); PV is free.</param>
  /// <param name="importPrices">Gross import prices.</param>
  public async Task OnBatteryInputEnergyChangedAsync(float batteryInputWh, SourceShares sources, PriceList importPrices)
  {
    float deltaKwh = CounterDeltaKwh(_batteryInput, batteryInputWh);
    if (deltaKwh <= 0 || _batteryAvg is not { } average || BatteryAvgCostEntity is not { } sensor) return;
    // Not known yet: HA's value, if it has one by now. Until HA's start has settled it may still come — blended from 0 and
    // saved, the file's value would win over it for good.
    _store?.SeedFromHa(average, sensor.State);
    if (!average.Known && _store is { Settled: false }) return;

    // A share the split can't place counts at the battery's own cost (leaves the average as is).
    float sourcePrice = sources.Cost(importPrices.GetPriceOrMean(DateTime.Now), BatteryAvgCostPerKwh);

    // currentStoredKwh from the battery SoC entity is the authoritative stored energy.
    if (!PVCC_Config.BatterySoCEntity.TryGetStateValue(out int socPct) ||
        !PVCC_Config.BatteryCapacityEntity.TryGetStateValue(out int capWh))
      return;
    average.Set(BlendAverageCost(Soc.ToWh(socPct, capWh) / 1000f, BatteryAvgCostPerKwh, deltaKwh, sourcePrice));
    await PVCC_EntityManager.SetStateAsync(sensor.EntityId, TotalStore.Format(BatteryAvgCostPerKwh));
    Save();
  }

  /// <summary>New average cost after a charge, clamped to the plausible range.</summary>
  /// <param name="storedKwh">Energy in the battery by its SoC now, kWh (at least 0.1) — a step of ~0.1 kWh may already be in it: below the SoC's own resolution.</param>
  /// <param name="avgCostPerKwh">Average cost of that energy, €/kWh.</param>
  /// <param name="deltaKwh">Energy charged, kWh.</param>
  /// <param name="pricePerKwh">Cost of the charged energy, €/kWh.</param>
  /// <returns>Weighted mean, €/kWh.</returns>
  public static float BlendAverageCost(float storedKwh, float avgCostPerKwh, float deltaKwh, float pricePerKwh)
  {
    return Math.Clamp((float)Mean.Weighted(avgCostPerKwh, Math.Max(0.1f, storedKwh), pricePerKwh, deltaKwh),
      BatteryAvgCostMinEurPerKwh, BatteryAvgCostMaxEurPerKwh);
  }

  /// <summary>Adds the export since the last reading at the current export price to the earnings sum.</summary>
  /// <param name="export">Daily export counter in Wh.</param>
  /// <param name="exportPrices">Gross export prices.</param>
  public async Task OnExportEnergyChangedAsync(float export, PriceList exportPrices)
  {
    float diff = CounterDeltaKwh(_exportCounter, export);
    if (diff > 0)
    {
      Add(_export, SumExportEarningsEntity, diff * exportPrices.GetPriceOrMean(DateTime.Now));
      await PublishAsync();
    }
  }

  /// <summary>Adds the import since the last reading to the import cost sums (gross, energy only, network only).</summary>
  /// <param name="import">Daily import counter in Wh.</param>
  /// <param name="importPrices">Gross import prices.</param>
  /// <param name="energyOnlyPrice">Current gross price without network fee, €/kWh.</param>
  /// <param name="networkOnlyPrice">Current network fee incl. tax, €/kWh.</param>
  public async Task OnImportEnergyChangedAsync(float import, PriceList importPrices, float energyOnlyPrice, float networkOnlyPrice)
  {
    float diff = CounterDeltaKwh(_import, import);
    if (diff > 0)
    {
      Add(_importBrutto, SumImportCostBruttoEntity, diff * importPrices.GetPriceOrMean(DateTime.Now));
      Add(_importEnergyOnly, SumImportCostEnergyOnlyEntity, diff * energyOnlyPrice);
      Add(_importNetworkOnly, SumImportCostNetworkOnlyEntity, diff * networkOnlyPrice);
      await PublishAsync();
    }
  }

  /// <summary>A counter's increase since its last reading, kWh (<see cref="CounterReader"/>: resets and glitches).</summary>
  /// <param name="counter">The counter's reader.</param>
  /// <param name="counterWh">This reading in Wh (the base unit of <see cref="Extensions.TryGetStateValue{T}"/>).</param>
  /// <returns>kWh since the last reading; 0 for the first reading.</returns>
  public static float CounterDeltaKwh(CounterReader counter, float counterWh) => counter.Next(counterWh / 1000);

  /// <summary>
  /// Booking of a total counter in the cost log (import, export): the total to store and the increase
  /// since the last row. An unreadable counter keeps the last total and books 0 — a 0 total made the
  /// row's export negative and the next row book the whole counter as export. The readings go through a
  /// <see cref="CounterReader"/> (seeded with the last row's total): a "0" blip at a quarter boundary is a number — it
  /// went in as the row's total and the next row booked the lifetime counter (review rerun 2026-12-18); now the drop
  /// waits for a confirming reading and the row keeps the level that counted.
  /// </summary>
  /// <param name="reader">The counter's reader for the cost log (one per counter, kept across rows).</param>
  /// <param name="reading">The counter now; null = unavailable.</param>
  /// <param name="lastTotal">Total of the last row; null = none yet.</param>
  /// <returns>Total and increase (never negative), in the counter's unit.</returns>
  public static (float Total, float Increase) CounterBooking(CounterReader reader, float? reading, float? lastTotal)
  {
    if (reader.Base is null && lastTotal is { } last) reader.Next(last);   // after a start: counts on from the stored total
    if (reading is not { } r) return (reader.Base ?? 0, 0);
    float increase = reader.Next(r);
    return (reader.Base ?? r, increase);
  }
}
