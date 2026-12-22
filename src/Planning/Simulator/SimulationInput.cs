using System;
using System.Collections.Generic;
using System.Linq;
using NetDeamon.apps.PVControl;
using NetDeamon.apps.PVControl.Optimizer;

namespace NetDeamon.apps.PVControl.Simulator;

/// <summary>Quarters priced at a fixed import tariff, [Start, End).</summary>
/// <param name="Start">First quarter.</param>
/// <param name="End">End (exclusive).</param>
public sealed record FixedImportPeriod(DateTime Start, DateTime End);

/// <summary>Everything <see cref="EnergySimulator.Simulate"/> needs, free of HA types (filled by HouseEnergy.RunSimulation, or by tests).</summary>
public class SimulationInput
{
  /// <summary>Start of the simulation (now); the first slot is the quarter it lies in, simulated only from here.</summary>
  public required DateTime StartTime { get; init; }

  /// <summary>Battery state of charge at <see cref="StartTime"/>, %.</summary>
  public required int StartSocPercent { get; init; }

  /// <summary>Usable battery capacity, Wh.</summary>
  public required int BatteryCapacityWh { get; init; }

  /// <summary>Hard SoC floor the battery never discharges below, %.</summary>
  public required int AbsoluteMinSocPercent { get; init; }

  /// <summary>Preferred SoC floor, %; a hard floor only with <see cref="EnforcePreferredSoc"/>.</summary>
  public required int PreferredMinSocPercent { get; init; }

  /// <summary>True: <see cref="PreferredMinSocPercent"/> is the floor; false: <see cref="AbsoluteMinSocPercent"/>.</summary>
  public required bool EnforcePreferredSoc { get; init; }

  /// <summary>Maximum battery charge/discharge current, A (× 230 V = <see cref="MaxChargePowerW"/>).</summary>
  public required int MaxChargePowerAmps { get; init; }

  /// <summary>Inverter efficiency one way, 0…1 (round trip = squared).</summary>
  public required float InverterEfficiency { get; init; }

  /// <summary>Gross import prices, €/kWh; unpublished slots up to the end of tomorrow estimated (<see cref="PriceList.WithEstimatedPrices"/>).</summary>
  public required PriceList ImportPrices { get; init; }

  /// <summary>End of the published prices (later ones are estimates); null = all published (tests).</summary>
  public DateTime? PublishedPricesUntil { get; init; }

  /// <summary>
  /// Where a fixed import tariff is in force (its price is the same in every quarter): there a grid charge or a hold
  /// can't pay, so the DP doesn't hold the battery (<see cref="Optimizer.BatteryDpPlanner.HoldAllowed(SimulationInput, DateTime)"/>)
  /// and keeps no preferred reserve unless it's enforced (<see cref="PreferredMinSocAt"/>). Empty: the market everywhere.
  /// </summary>
  public IReadOnlyList<FixedImportPeriod> FixedImportPeriods { get; init; } = [];

  /// <summary>The import prices of the tariff in force where they differ from <see cref="ImportPrices"/> (the loads planned
  /// on the market's prices under the fixed tariff, <see cref="ForLoadPlanning"/>): the price limit
  /// (<see cref="ForceChargeMaxPrice"/>) is checked against what is paid. Null: <see cref="ImportPrices"/>.</summary>
  public PriceList? PaidImportPrices { get; init; }

  /// <summary>The price paid in a quarter (<see cref="PaidImportPrices"/>, else <see cref="ImportPrices"/>).</summary>
  /// <param name="t">The quarter's start.</param>
  /// <param name="price">The price, €/kWh.</param>
  /// <returns>Whether there is one.</returns>
  public bool TryGetPaidPrice(DateTime t, out float price) => (PaidImportPrices ?? ImportPrices).TryGetPrice(t, out price);

  /// <summary>The price paid in a quarter, the list's mean where it has none — what the price limit
  /// (<see cref="ForceChargeMaxPrice"/>) is checked against, like <see cref="SimulationResult.IsGridCheapVs"/>.</summary>
  /// <param name="t">The quarter's start.</param>
  public float PaidPriceOrMean(DateTime t) => (PaidImportPrices ?? ImportPrices).GetPriceOrMean(t);

  /// <summary>The input the loads are placed on under the fixed tariff: the market's import prices (their timing costs
  /// nothing at a fixed price, so they sit where the market is cheap — where a switch wants them), without the fixed
  /// tariff's rules; the price limit still checked against the fixed price paid (<see cref="PaidImportPrices"/>).</summary>
  /// <param name="marketImport">The market's planning prices.</param>
  /// <returns>The copy.</returns>
  public SimulationInput ForLoadPlanning(PriceList marketImport) =>
    Copy(ExtraLoads, marketImport, ExportPrices, PublishedPricesUntil, fixedPeriods: [], paid: PaidImportPrices ?? ImportPrices);

  /// <summary>Whether a fixed import tariff is in force in a quarter (<see cref="FixedImportPeriods"/>).</summary>
  /// <param name="t">The quarter's start.</param>
  public bool FixedImportAt(DateTime t)
  {
    foreach (var p in FixedImportPeriods)
      if (t >= p.Start && t < p.End) return true;
    return false;
  }

  /// <summary>How far price-driven plans that commit to a slot (EV sessions) may look.</summary>
  /// <param name="fallback">Used when there are no prices at all.</param>
  /// <returns><see cref="PublishedPricesUntil"/>, else the end of <see cref="ImportPrices"/>, else <paramref name="fallback"/>.</returns>
  public DateTime PriceHorizonEnd(DateTime fallback) =>
    PublishedPricesUntil ?? ImportPrices.End ?? fallback;

  /// <summary>Share of a slot that is still ahead: the running slot only from <see cref="StartTime"/> on.</summary>
  /// <param name="slotStart">Start of the slot.</param>
  /// <returns>0…1; 1 for every later slot.</returns>
  internal double SlotFraction(DateTime slotStart) => TimeRange.SlotFraction(slotStart, StartTime, DateTime.MaxValue);

  /// <summary>Energies of a slot, the running slot only its rest (<see cref="SlotFraction"/>).</summary>
  /// <param name="slotStart">Start of the slot.</param>
  /// <returns>PV, base load and extra loads, Wh.</returns>
  internal (int PvWh, int LoadWh, int ExtraWh) SlotEnergyWh(DateTime slotStart) => Energies(slotStart, whole: false);

  /// <summary>Energies of a whole slot, the running one too — for rules set per quarter (<c>BatteryDpPlanner.HoldAllowed</c>,
  /// <c>NormalCrossesFloor</c>): a load running now counts over the whole quarter.</summary>
  /// <param name="slotStart">Start of the slot.</param>
  /// <returns>PV, base load and extra loads, Wh.</returns>
  internal (int PvWh, int LoadWh, int ExtraWh) QuarterEnergyWh(DateTime slotStart) => Energies(slotStart, whole: true);

  private (int PvWh, int LoadWh, int ExtraWh) Energies(DateTime slotStart, bool whole)
  {
    double fraction = whole ? 1 : SlotFraction(slotStart);
    return ((int)(PVPredictionWh.GetValueOrDefault(slotStart, 0) * fraction),
            (int)(LoadPredictionWh.GetValueOrDefault(slotStart, 0) * fraction),
            ExtraWh(slotStart, whole));
  }

  /// <summary>
  /// The extra loads' energy in a slot, Wh. A later slot: each load's overlap with it. The running slot: its rest — each
  /// load from <see cref="StartTime"/> on, not the slot's overlap × the rest's fraction (a session the load search starts
  /// "now" already lies in the rest only: it was shortened twice, 6 minutes of a 1.8-kW EV counted as 2.4); whole: a load
  /// running now counts from the slot's start (its start moves with the load search; a whole-quarter rule then saw only
  /// its last minutes — live 2026-11-21 10:30, EV at the floor: hold at the quarter's start, normal 9–11 minutes in, the
  /// EV drained the battery under the floor, four grid top-ups in 2 h); a load that already ended counts nothing.
  /// </summary>
  /// <param name="slotStart">Start of the slot.</param>
  /// <param name="whole">The whole quarter (rules per quarter), else the rest from <see cref="StartTime"/>.</param>
  private int ExtraWh(DateTime slotStart, bool whole)
  {
    var slotEnd = slotStart + TimeRange.Slot;
    if (!(slotStart <= StartTime && StartTime < slotEnd)) return ExtraLoadWh(slotStart);
    double wh = 0;
    foreach (var e in ExtraLoads)
    {
      if (e.EndTime <= StartTime) continue;
      var from = whole ? slotStart : StartTime;
      var start = whole && e.StartTime <= StartTime ? slotStart : e.StartTime;
      wh += Energy.Wh(e.PowerW, TimeRange.Overlap(from, slotEnd, start, e.EndTime));
    }
    return (int)wh;
  }

  /// <summary>Simulates with additional loads.</summary>
  /// <param name="loads">Loads added to <see cref="ExtraLoads"/>.</param>
  /// <returns>The simulation result.</returns>
  public SimulationResult SimulateWith(params IEnumerable<ExtraLoad> loads) =>
    EnergySimulator.Simulate(WithExtraLoads([.. ExtraLoads, .. loads]));

  private Dictionary<DateTime, int>? _extraLoadWhBySlot, _fromGridLoadWhBySlot;
  /// <summary>Energy of all <see cref="ExtraLoads"/> in a slot (indexed once per input).</summary>
  /// <param name="slotStart">Start of the slot.</param>
  /// <returns>Wh.</returns>
  internal int ExtraLoadWh(DateTime slotStart) =>
    (_extraLoadWhBySlot ??= BuildExtraLoadWhBySlot(_ => true)).GetValueOrDefault(slotStart);

  /// <summary>Whether a load that never draws the battery (<see cref="ExtraLoad.FromGrid"/>) runs in a slot.</summary>
  /// <param name="slotStart">Start of the slot.</param>
  internal bool FromGridLoadRuns(DateTime slotStart) =>
    (_fromGridLoadWhBySlot ??= BuildExtraLoadWhBySlot(e => e.FromGrid)).GetValueOrDefault(slotStart) > 0;

  /// <summary>Whether the battery is held in a slot: a <see cref="ExtraLoad.FromGrid"/> load runs and PV doesn't
  /// cover all loads, so the battery neither feeds it nor the house (grid_only) — the inverter can't feed one
  /// load and not the other.</summary>
  /// <param name="slotStart">Start of the slot.</param>
  /// <param name="pvWh">PV of the slot, Wh.</param>
  /// <param name="totalLoadWh">Load incl. extra loads of the slot, Wh.</param>
  internal bool BatteryHeldForLoad(DateTime slotStart, int pvWh, int totalLoadWh) => pvWh < totalLoadWh && FromGridLoadRuns(slotStart);

  /// <summary>Energy of the <see cref="ExtraLoads"/> by slot start, Wh.</summary>
  /// <param name="include">Which loads count.</param>
  private Dictionary<DateTime, int> BuildExtraLoadWhBySlot(Func<ExtraLoad, bool> include)
  {
    var bySlot = new Dictionary<DateTime, int>();
    foreach (var e in ExtraLoads.Where(include))
      for (var t = e.StartTime.FloorToQuarterHour(); t < e.EndTime; t = t.AddMinutes(15))
        bySlot[t] = bySlot.GetValueOrDefault(t) + e.GetWhForSlot(t);
    return bySlot;
  }

  /// <summary>Share of energy left after a round trip through the battery (charge and discharge each through the inverter).</summary>
  public float RoundTripEfficiency => RoundTrip(InverterEfficiency);

  /// <summary>Share left after a round trip through the battery for an efficiency per direction.</summary>
  /// <param name="perDirection">Inverter efficiency of one direction.</param>
  public static float RoundTrip(float perDirection) => perDirection * perDirection;

  /// <summary>
  /// What a kWh the battery delivers costs when a kWh charged costs <paramref name="chargePrice"/>, €/kWh: only the round
  /// trip comes back out (measured 2026-11-02: 0.86–0.89). The one loss price — the loads' battery share (average
  /// cost per kWh charged), the greedy charge-vs-hold comparison and, for one direction, <see cref="StoredPrice"/>
  /// (<see cref="SimulationResult.NetGridCostVs"/>'s refill). A negative price stays negative (paid per kWh charged, more per kWh delivered).
  /// </summary>
  /// <param name="chargePrice">Cost of a kWh charged, €/kWh.</param>
  /// <param name="roundTripEfficiency">Share left after charge and discharge (<see cref="RoundTrip"/>); ≤ 0 = unknown, the price as is.</param>
  public static float DeliveredPrice(float chargePrice, float roundTripEfficiency) =>
    roundTripEfficiency > 0 ? chargePrice / roundTripEfficiency : chargePrice;

  /// <summary><see cref="DeliveredPrice(float, float)"/> at this input's <see cref="RoundTripEfficiency"/>.</summary>
  /// <param name="chargePrice">Cost of a kWh charged, €/kWh.</param>
  public float DeliveredPrice(float chargePrice) => DeliveredPrice(chargePrice, RoundTripEfficiency);

  private float? _refillPrice;
  /// <summary><see cref="PlanEvaluation.RefillPrice"/> of this input, €/kWh (computed once per input).</summary>
  public float RefillPrice => _refillPrice ??= PlanEvaluation.RefillPrice(this);

  // The battery's conversion losses (InverterEfficiency per direction, measured 2026-11-02: ~88 % round trip): the flows
  // are AC energies (what the battery path takes from or gives to the house/grid side); the battery's own energy changes
  // by what is stored or drawn. The greedy simulation (its flows, look-ahead and charge sizing) and the DP both run with
  // them; lossless (BatteryLosses false) is left for tests that check a rule on round numbers.

  /// <summary>The flows lose <see cref="InverterEfficiency"/> per direction (default); false: lossless.</summary>
  public bool BatteryLosses { get; init; } = true;

  /// <summary>Efficiency of one direction in the flows: <see cref="InverterEfficiency"/> with <see cref="BatteryLosses"/>, else 1.</summary>
  private double FlowEfficiency => BatteryLosses ? Math.Round(InverterEfficiency, 4) : 1.0;   // 0.95f is 0.9499999881

  /// <summary>What a kWh stored in the battery costs when a kWh charged costs <paramref name="chargePrice"/>, €/kWh: the
  /// charge loss of one direction (<see cref="DeliveredPrice(float, float)"/> at the flow efficiency; lossless: the price).</summary>
  /// <param name="chargePrice">Cost of a kWh charged, €/kWh.</param>
  public float StoredPrice(float chargePrice) => DeliveredPrice(chargePrice, (float)FlowEfficiency);

  /// <summary>Copy whose house load forecast is raised by a margin (the DP plans for a load above the forecast: an
  /// unforeseen load then still finds the battery, not the expensive hours). Extra loads stay as planned.</summary>
  /// <param name="margin">Share, e.g. 0.15; 0 returns this input.</param>
  public SimulationInput WithLoadMargin(double margin)
  {
    if (margin <= 0) return this;
    var copy = Copy(ExtraLoads, ImportPrices, ExportPrices, PublishedPricesUntil,
      load: LoadPredictionWh.ToDictionary(kv => kv.Key, kv => (int)Math.Round(kv.Value * (1 + margin))));
    return copy;
  }

  /// <summary>Copy whose flows lose energy or not (<see cref="BatteryLosses"/>); this input if it already does.</summary>
  /// <param name="losses">False: lossless (tests of a rule on round numbers).</param>
  public SimulationInput WithBatteryLosses(bool losses = true) =>
    BatteryLosses == losses ? this : Copy(ExtraLoads, ImportPrices, ExportPrices, PublishedPricesUntil, losses: losses);

  /// <summary>Energy stored in the battery by an AC charge, Wh (× the flow efficiency, rounded down).</summary>
  /// <param name="chargeAcWh">AC energy into the battery path, Wh.</param>
  public int StoredWh(int chargeAcWh) => (int)(chargeAcWh * FlowEfficiency + 1e-6);

  /// <summary>Energy drawn from the battery for an AC discharge, Wh (÷ the flow efficiency, rounded up).</summary>
  /// <param name="dischargeAcWh">AC energy out of the battery path, Wh.</param>
  public int DrawnWh(int dischargeAcWh) => (int)Math.Ceiling(dischargeAcWh / FlowEfficiency - 1e-9);

  /// <summary>AC charge that stores at most an amount of energy, Wh (the inverse of <see cref="StoredWh"/>).</summary>
  /// <param name="storedWh">Energy to store, Wh.</param>
  public int ChargeAcForWh(int storedWh) => storedWh <= 0 ? 0 : (int)(storedWh / FlowEfficiency + 1e-9);

  /// <summary>AC discharge an amount of stored energy delivers, Wh (the inverse of <see cref="DrawnWh"/>).</summary>
  /// <param name="storedWh">Energy available in the battery, Wh.</param>
  public int DischargeAcForWh(int storedWh) => storedWh <= 0 ? 0 : (int)(storedWh * FlowEfficiency + 1e-9);

  /// <summary>
  /// Battery energy after a slot's flows, Wh (clamped to 0…capacity). A discharge down to the absolute minimum ends at it,
  /// not 1 Wh under: the flows discharge down to it (<see cref="DischargeAcForWh"/>), only the loss's rounding up
  /// (<see cref="DrawnWh"/>) took the last Wh — and under the floor the DP's interpolation drew from the energy step below
  /// it, which carries the floor penalty of every quarter after. Only that rounding: a replay of other flows (lossless)
  /// still runs under the floor as the real battery would.
  /// </summary>
  /// <param name="energyWh">Energy in the battery, Wh.</param>
  /// <param name="chargeAcWh">AC charge of the slot, Wh.</param>
  /// <param name="dischargeAcWh">AC discharge of the slot, Wh.</param>
  public int NextEnergyWh(int energyWh, int chargeAcWh, int dischargeAcWh)
  {
    int next = energyWh + StoredWh(chargeAcWh) - DrawnWh(dischargeAcWh);
    int floor = SocToWh(AbsoluteMinSocPercent);
    if (energyWh >= floor && next < floor && floor - next <= 1) next = floor;   // the loss's rounding, not a deficit
    return Math.Clamp(next, 0, BatteryCapacityWh);
  }

  private PriceList? _quarterHourlyImportPrices;
  /// <summary><see cref="ImportPrices"/> as 15-min entries (built once per input).</summary>
  internal PriceList QuarterHourlyImportPrices => _quarterHourlyImportPrices ??= ImportPrices.NormalizeToQuarterHourly();

  /// <summary>Gross export prices, €/kWh (fixed tariff, scaled import prices or their own series); estimated like <see cref="ImportPrices"/>.</summary>
  public required PriceList ExportPrices { get; init; }

  /// <summary>Base house load forecast per 15-min slot start, Wh.</summary>
  public required Dictionary<DateTime, int> LoadPredictionWh { get; init; }

  /// <summary>PV forecast per 15-min slot start, Wh.</summary>
  public required Dictionary<DateTime, int> PVPredictionWh { get; init; }

  /// <summary>Loads on top of <see cref="LoadPredictionWh"/> (EV sessions, warm-water heatings).</summary>
  public List<ExtraLoad> ExtraLoads { get; init; } = [];

  /// <summary>User switch (battery top-up, one-shot): charge to <see cref="ForceChargeTargetSocPercent"/> by
  /// <see cref="TopUpDeadline"/> in the cheapest quarters at or under <see cref="ForceChargeMaxPrice"/>.</summary>
  public required bool EnableCheapForceCharge { get; init; }

  /// <summary>Allows discharging to the grid at the day's price peaks when the SoC forecast allows it.</summary>
  public required bool OpportunisticDischarge { get; init; }

  /// <summary>Import price limit, €/kWh: grid charging only at or below it; opportunistic discharge at or above it.</summary>
  public required float ForceChargeMaxPrice { get; init; }

  /// <summary>Target SoC of the user force charge, %.</summary>
  public required int ForceChargeTargetSocPercent { get; init; }

  /// <summary>Inverter mode at the start (continues hysteresis, e.g. an ongoing force_charge).</summary>
  public required InverterState CurrentMode { get; init; }

  /// <summary>Battery voltage while charging, V (W per A of <see cref="MaxChargePowerAmps"/>).</summary>
  public int ChargeVoltageV { get; init; } = 230;

  /// <summary>Highest grid import allowed in a 15-min slot (mean power), W; 0 = no limit. Grid charging yields to the load.</summary>
  public int MaxGridImportW { get; init; }

  /// <summary>Battery charge power of a remote-controlled (VPP) grid charge by SoC, W (<see cref="Managers.VppChargeCurve"/>);
  /// null = no such limit (every charge at <see cref="MaxChargePowerW"/>).</summary>
  public Func<int, int>? VppChargePowerW { get; init; }

  // ── Derived helpers ─────────────────────────────────────────────────────────────────────

  /// <summary>Maximum battery charge/discharge power, W.</summary>
  public int MaxChargePowerW => MaxChargePowerAmps * ChargeVoltageV;

  /// <summary>Maximum battery charge/discharge energy in a slot.</summary>
  /// <param name="fraction">Simulated share of the slot (<see cref="SlotFraction"/>).</param>
  /// <returns>Wh.</returns>
  public int MaxChargeWhPerSlot(double fraction = 1.0) => (int)(Energy.SlotWh(MaxChargePowerW) * fraction);

  /// <summary>Grid energy the battery may charge in a slot: the charge limit, less what the load already
  /// takes from the grid under <see cref="MaxGridImportW"/>.</summary>
  /// <param name="pvWh">PV of the slot, Wh.</param>
  /// <param name="loadWh">Load incl. extra loads of the slot, Wh.</param>
  /// <param name="fraction">Simulated share of the slot (<see cref="SlotFraction"/>).</param>
  /// <returns>Wh ≥ 0.</returns>
  /// <param name="maxWh">Charge limit of the path (<see cref="ChargeLimitWh"/>); null = <see cref="MaxChargeWhPerSlot"/>.</param>
  public int GridChargeWhPerSlot(int pvWh, int loadWh, double fraction = 1.0, int? maxWh = null)
  {
    int max = maxWh ?? MaxChargeWhPerSlot(fraction);
    if (MaxGridImportW <= 0) return max;
    int capWh = (int)(Energy.SlotWh(MaxGridImportW) * fraction);
    return Math.Clamp(capWh - Math.Max(0, loadWh - pvWh), 0, max);
  }

  /// <summary>Battery charge limit of a grid charge in a slot: the maximum for a bulk charge, the VPP curve
  /// at the SoC otherwise (PV included — the inverter limits the battery power, not the grid's share).</summary>
  /// <param name="bulk">Full-power path (<see cref="InverterState.Bulk"/>).</param>
  /// <param name="socPercent">SoC, %.</param>
  /// <param name="fraction">Simulated share of the slot (<see cref="SlotFraction"/>).</param>
  /// <returns>Wh.</returns>
  public int ChargeLimitWh(bool bulk, int socPercent, double fraction = 1.0) =>
    bulk || VppChargePowerW is null
      ? MaxChargeWhPerSlot(fraction)
      : Math.Min(MaxChargeWhPerSlot(fraction), (int)(Energy.SlotWh(VppChargePowerW(socPercent)) * fraction));

  /// <summary>Energy of a SoC with this battery (<see cref="Soc.ToWh"/>).</summary>
  /// <param name="socPercent">SoC or SoC difference, %.</param>
  /// <returns>Wh.</returns>
  public int SocToWh(int socPercent) => Soc.ToWh(socPercent, BatteryCapacityWh);

  /// <summary>Grid cost of a slot: import cost − export earnings (lost export counts), €; the one cost of a planned
  /// slot (the simulation's NetGridCostVs, the DP shadow and its comparison).</summary>
  /// <param name="slotStart">Slot start (its prices, <see cref="PriceList.GetPriceOrMean"/>).</param>
  /// <param name="importWh">Grid import, Wh.</param>
  /// <param name="exportWh">Grid export, Wh.</param>
  public float GridCostOf(DateTime slotStart, int importWh, int exportWh) =>
    new SourceShares(Pv: -exportWh / 1000f, Grid: importWh / 1000f, Battery: 0)
      .Cost(ImportPrices.GetPriceOrMean(slotStart), batteryPrice: 0, pvPrice: ExportPrices.GetPriceOrMean(slotStart));
  /// <summary>SoC of an energy with this battery (<see cref="Soc.FromWh"/>).</summary>
  /// <param name="wh">Energy, Wh.</param>
  /// <returns>%.</returns>
  public int WhToSoc(int wh) => Soc.FromWh(wh, BatteryCapacityWh);

  /// <summary>Preferred floor, at least the absolute one, %.</summary>
  public int GetPreferredMinSoC() =>
    Math.Max(PreferredMinSocPercent, AbsoluteMinSocPercent);

  /// <summary>Whether the fixed import tariff is in force from a quarter to an end (no market quarter follows before it).</summary>
  /// <param name="t">The quarter's start.</param>
  /// <param name="end">The end (the plan's horizon).</param>
  public bool FixedImportUntilEnd(DateTime t, DateTime end)
  {
    foreach (var p in FixedImportPeriods)
      if (t >= p.Start && t < p.End) return p.End >= end || FixedImportUntilEnd(p.End, end);
    return false;
  }

  /// <summary>The preferred minimum the DP keeps in a quarter, %: <see cref="GetPreferredMinSoC"/>, except under a fixed
  /// import tariff (<see cref="FixedImportAt"/>) the absolute minimum — a reserve bought at the same price as the energy
  /// it replaces only costs the round trip — unless it's enforced (<see cref="EnforcePreferredSoc"/>: the outage reserve,
  /// the hard floor then).</summary>
  /// <param name="t">The quarter's start.</param>
  public int PreferredMinSocAt(DateTime t) =>
    !EnforcePreferredSoc && FixedImportAt(t) ? AbsoluteMinSocPercent : GetPreferredMinSoC();

  /// <summary>The floor in force, %: with <see cref="EnforcePreferredSoc"/> the preferred minimum (at least the absolute
  /// one, <see cref="GetPreferredMinSoC"/>), else the absolute one. The one hard floor of the planners (PVControl's live
  /// side: <c>BatteryState.HardFloorPct</c>, the same rule).</summary>
  public int GetEffectiveMinSoC() =>
    EnforcePreferredSoc ? GetPreferredMinSoC() : AbsoluteMinSocPercent;

  /// <summary>Whether a time lies in the day's PV window (<see cref="PVPeriodAt"/>).</summary>
  /// <param name="now">Time to check.</param>
  /// <returns>True between the day's first and last relevant PV slot.</returns>
  public bool IsInPVPeriod(DateTime now) => PVPeriodAt(now) == PVPeriods.InPVPeriod;

  /// <summary>Before, inside or after the day's PV window: between the first and last <see cref="RelevantPVEdge"/> (cloudy slots in between are inside).</summary>
  /// <param name="time">Time to check.</param>
  /// <returns>BeforePV also if the day has no relevant PV.</returns>
  public PVPeriods PVPeriodAt(DateTime time)
  {
    var first = RelevantPVEdge(time.Date, first: true);
    var last = RelevantPVEdge(time.Date, first: false);
    return first is null || time < first ? PVPeriods.BeforePV
      : last is null || time > last ? PVPeriods.AfterPV
      : PVPeriods.InPVPeriod;
  }

  /// <summary>Net PV (PV − load) per slot above which PV is relevant, Wh.</summary>
  public const int RelevantPVNetWh = 50;

  /// <summary>First or last slot of a day with net PV above <see cref="RelevantPVNetWh"/> (whole-day forecasts).</summary>
  /// <param name="date">Day.</param>
  /// <param name="first">True = first slot, false = last.</param>
  /// <param name="from">Only slots from here on; default = the whole day.</param>
  /// <returns>Slot start; null if none.</returns>
  public DateTime? RelevantPVEdge(DateTime date, bool first, DateTime from = default)
  {
    var candidates = PVPredictionWh
      .Where(k => k.Key.Date == date && k.Key >= from
                  && k.Value - LoadPredictionWh.GetValueOrDefault(k.Key, 0) > RelevantPVNetWh)
      .Select(k => (DateTime?)k.Key);
    return first ? candidates.FirstOrDefault() : candidates.LastOrDefault();
  }

  /// <summary>Next start of relevant PV (<see cref="RelevantPVEdge"/>, first).</summary>
  /// <param name="date">Day.</param>
  /// <param name="from">Only slots from here on.</param>
  /// <returns>Slot start; far future (date + 2 days − 1 min) if none.</returns>
  public DateTime GetFirstRelevantPVTime(DateTime date, DateTime from) =>
    RelevantPVEdge(date, first: true, from) ?? date.AddDays(2).AddMinutes(-1);

  /// <summary>
  /// Deadline of the battery top-up (<see cref="EnergySimulator.DailyTargetChargeSoc"/>, the DP's
  /// <see cref="Optimizer.PlanEvaluation.TopUpShortfall"/>): the first time after it was armed that the ready-by time comes
  /// round (set 07:00 at 15:00: tomorrow 07:00); without a ready-by time the next start of relevant PV after arming (armed
  /// at 03:00: that morning's). Fixed by the arming time, so it passes once and the one-shot switch turns off.
  /// </summary>
  /// <param name="now">Current slot.</param>
  /// <returns>The deadline; null when not armed or already passed.</returns>
  public DateTime? DailyTargetDeadline(DateTime now) => TopUpDeadline is { } d && d > now ? d : null;

  /// <summary>When the top-up was armed (the switch's last change); null = not armed.</summary>
  public DateTime? TopUpArmedAt { get; init; }

  /// <summary>The top-up's ready-by time of day; null = the next start of PV.</summary>
  public TimeOnly? TopUpReadyBy { get; init; }

  /// <summary>The top-up's deadline (see <see cref="DailyTargetDeadline"/>), whether passed or not; null when not armed.</summary>
  public DateTime? TopUpDeadline => EnableCheapForceCharge && TopUpArmedAt is { } armed ? TopUp.Deadline(armed, TopUpReadyBy, NextPVStart) : null;

  /// <summary>The next start of relevant PV after a time: that day's first relevant slot if it lies later, else the next day's.</summary>
  /// <param name="from">Time.</param>
  /// <returns>Slot start; null if the forecast has none.</returns>
  public DateTime? NextPVStart(DateTime from) =>
    RelevantPVEdge(from.Date, first: true) is { } t && t > from ? t : RelevantPVEdge(from.Date.AddDays(1), first: true);

  /// <summary>End of the day's relevant PV (<see cref="RelevantPVEdge"/>, last).</summary>
  /// <param name="date">Day.</param>
  /// <returns>Slot start; far future (date + 2 days − 1 min) if none.</returns>
  public DateTime GetLastRelevantPVTime(DateTime date) =>
    RelevantPVEdge(date, first: false) ?? date.AddDays(2).AddMinutes(-1);

  /// <summary>Copy with another PV forecast (Optimal judges a running session on the forecast without the short-term
  /// live correction — HouseEnergy.PvPredictionWh).</summary>
  /// <param name="pv">PV forecast by slot start, Wh.</param>
  public SimulationInput WithPvPrediction(Dictionary<DateTime, int> pv) =>
    Copy(ExtraLoads, ImportPrices, ExportPrices, PublishedPricesUntil, pv: pv);

  /// <summary>Copy with other extra loads.</summary>
  /// <param name="loads">Replaces <see cref="ExtraLoads"/>.</param>
  /// <returns>The copy.</returns>
  public SimulationInput WithExtraLoads(List<ExtraLoad> loads) => Copy(loads, ImportPrices, ExportPrices, PublishedPricesUntil);

  /// <summary>Copy with another mode running now (the DP plans from the mode it steers, not the greedy plan's).</summary>
  /// <param name="mode">The mode running now.</param>
  /// <returns>The copy.</returns>
  public SimulationInput WithCurrentMode(InverterState mode) =>
    Copy(ExtraLoads, ImportPrices, ExportPrices, PublishedPricesUntil, mode: mode);

  /// <summary>Copy with other prices.</summary>
  /// <param name="import">Replaces <see cref="ImportPrices"/>.</param>
  /// <param name="export">Replaces <see cref="ExportPrices"/>.</param>
  /// <param name="publishedUntil">Replaces <see cref="PublishedPricesUntil"/>.</param>
  /// <returns>The copy.</returns>
  public SimulationInput WithPrices(PriceList import, PriceList export, DateTime? publishedUntil = null) =>
    Copy(ExtraLoads, import, export, publishedUntil);

  /// <summary>Copy with other import prices and where a fixed tariff is in force (another tariff's plan).</summary>
  /// <param name="import">Replaces <see cref="ImportPrices"/>.</param>
  /// <param name="fixedPeriods">Replaces <see cref="FixedImportPeriods"/>.</param>
  /// <returns>The copy.</returns>
  public SimulationInput WithImportTariff(PriceList import, IReadOnlyList<FixedImportPeriod> fixedPeriods) =>
    Copy(ExtraLoads, import, ExportPrices, PublishedPricesUntil, fixedPeriods: fixedPeriods);

  /// <summary>Copy with the given loads and prices, everything else the same.</summary>
  /// <param name="loads">Extra loads.</param>
  /// <param name="import">Import prices.</param>
  /// <param name="export">Export prices.</param>
  /// <param name="publishedUntil">End of the published prices.</param>
  /// <returns>The copy.</returns>
  /// <param name="losses">Replaces <see cref="BatteryLosses"/>; null keeps it.</param>
  /// <param name="load">Replaces <see cref="LoadPredictionWh"/>; null keeps it.</param>
  /// <param name="mode">Replaces <see cref="CurrentMode"/>; null keeps it.</param>
  /// <param name="fixedPeriods">Replaces <see cref="FixedImportPeriods"/>; null keeps it.</param>
  /// <param name="paid">Replaces <see cref="PaidImportPrices"/>; null keeps it.</param>
  /// <param name="pv">Replaces <see cref="PVPredictionWh"/>; null keeps it.</param>
  private SimulationInput Copy(List<ExtraLoad> loads, PriceList import, PriceList export, DateTime? publishedUntil, bool? losses = null,
    Dictionary<DateTime, int>? load = null, InverterState? mode = null, IReadOnlyList<FixedImportPeriod>? fixedPeriods = null,
    PriceList? paid = null, Dictionary<DateTime, int>? pv = null) => new()
  {
    FixedImportPeriods = fixedPeriods ?? FixedImportPeriods,
    PaidImportPrices = paid ?? PaidImportPrices,
    BatteryLosses = losses ?? BatteryLosses,
    StartTime = StartTime,
    StartSocPercent = StartSocPercent,
    BatteryCapacityWh = BatteryCapacityWh,
    AbsoluteMinSocPercent = AbsoluteMinSocPercent,
    PreferredMinSocPercent = PreferredMinSocPercent,
    EnforcePreferredSoc = EnforcePreferredSoc,
    MaxChargePowerAmps = MaxChargePowerAmps,
    InverterEfficiency = InverterEfficiency,
    ImportPrices = import,
    ExportPrices = export,
    PublishedPricesUntil = publishedUntil,
    LoadPredictionWh = load ?? LoadPredictionWh,
    PVPredictionWh = pv ?? PVPredictionWh,
    ExtraLoads = loads,
    EnableCheapForceCharge = EnableCheapForceCharge,
    OpportunisticDischarge = OpportunisticDischarge,
    ForceChargeMaxPrice = ForceChargeMaxPrice,
    ForceChargeTargetSocPercent = ForceChargeTargetSocPercent,
    TopUpArmedAt = TopUpArmedAt,
    TopUpReadyBy = TopUpReadyBy,
    CurrentMode = mode ?? CurrentMode,
    ChargeVoltageV = ChargeVoltageV,
    MaxGridImportW = MaxGridImportW,
    VppChargePowerW = VppChargePowerW,
  };
}
