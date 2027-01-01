using NetDeamon.apps.PVControl.Simulator;
using System;
using System.Collections.Generic;
using System.Linq;

namespace NetDeamon.apps.PVControl.Optimizer;

/// <summary>Settings of the DP shadow planner (<see cref="BatteryDpPlanner"/>).</summary>
/// <param name="BandPenaltyPerPctQuarter">Penalty per % below the preferred minimum per quarter, € (without EnforcePreferredSoc).
/// 0.0005 ≈ 1.7 ct per kWh of reserve and hour (11.5 kWh battery): the reserve bridges an expensive time to a clearly
/// cheaper charge (an evening peak at 0.51 before a night at 0.39), but isn't used for fractions of a cent.</param>
/// <param name="FloorPenaltyPerPctQuarter">Penalty per % below the hard floor per quarter, € — practically forbidden.</param>
/// <param name="KeepModeEur">In the current quarter the mode running now (normal, feedin_priority or grid_only) stays
/// while the best action is cheaper by no more than this, € — no switching every minute between near-tied options
/// (2026-11-03: flat 0.50 prices, 9 switches in 1.5 h at 0.1 ct apart; 2026-11-10 21:13–21:25: hold vs normal ±0.8 ct
/// for the whole night as an extra charge quarter came and went — 4 switches at 0.1 ct, none at 1 ct). Not feed-in first
/// once normal is cheaper (2027-01-01: one quarter's small surplus is never worth 1 ct, so it stayed).</param>
/// <param name="ChargeNowWithinQuarters">How far ahead the charge-now rule looks, quarters: a later charge further away
/// than this stays where the plan put it, even within one price block (16 = 4 h) — a block that ends within it is one the
/// rule applies to at all (one price throughout the look-ahead isn't; live 2026-11-17 18:00–19:25 under the fixed tariff a
/// tie charge at tomorrow 23:30 was pulled to now: 40 starts, 45 → 59 % bought at 0.2654).</param>
/// <param name="ChargeStartEur">Cost of starting a grid charge after a quarter without one, €: one long charge beats a
/// block plus top-ups in quarters a fraction of a cent dearer (2026-11-07: 11:00 bulk, then five VPP top-ups at
/// +0.1 ct/kWh). A running charge (the current mode) continues without it. It also drops a whole charge that saves less
/// than this — 1 ct keeps a night charge worth 2 ct (2 ct dropped it), the 7 live snapshots of 2026-11-05…07 gave the same
/// blocks at 1, 2 and 5 ct. 0 = off — the DP then has no charging flag in its state.</param>
/// <param name="DeviationEurPerKwh">Cost of each kWh the battery doesn't deliver (a hold — a grid charge's too) or doesn't
/// store (feed-in first) against normal, €/kWh: such a deviation must be at least this much cheaper per kWh (the user,
/// 2026-11-09: 21:00 held at 0.506 against a battery worth 0.511 — 0.3 ct for the hour, not worth a mode). Not on what a
/// grid charge stores: those kWh replace later charges, and charged at it they raised the battery's value as much as the
/// hold paid — the hold won again (charges have <see cref="ChargeStartEur"/>). 0 = off.</param>
/// <param name="PruneEqualCharges">Skip the charge targets above the first one the quarter's limit caps (same flows, same
/// cost — the lower target wins the tie anyway): the same plan, 3–5× fewer flows. False only to check that in a test.</param>
/// <param name="EnforcedDriftPct">How far a hold or a charge may sit under an enforced preferred minimum without its
/// penalty, % (<see cref="PlanEvaluation.DriftPct"/>). 0 = off.</param>
public sealed record DpOptions(
  float BandPenaltyPerPctQuarter = 0.0005f,
  float FloorPenaltyPerPctQuarter = 1f,
  float KeepModeEur = 0.01f,
  int ChargeNowWithinQuarters = 16,
  float ChargeStartEur = 0.01f,
  float DeviationEurPerKwh = 0.01f,
  bool PruneEqualCharges = true,
  double EnforcedDriftPct = 1)
{
  /// <summary>SoC grid of the program: states per % (4 = 0.25 % steps).</summary>
  public const int StatesPerPercent = 4;   // never changed: a constant (review 2026-12-18)

  /// <summary>Charge targets a grid charge can stop at within a quarter, every this many %.</summary>
  public const int ChargeStepPct = 2;   // never changed: a constant (review 2026-12-18)

  /// <summary>Actions whose rest costs differ by no more than this are a tie, €: the earlier action in the list
  /// wins (normal, feedin_priority, grid_only, then each charge target VPP before bulk) — VPP where it charges as
  /// cheaply, bulk only where it saves something; 0.01 ct covers the interpolation's noise.</summary>
  public const float TieEur = 0.0001f;   // never changed: a constant (review 2026-12-18)

  /// <summary>A grid charge the plan has later in the current price block starts (or keeps running) now
  /// while that costs no more than this, € — within one price block the start is a tie, and the minute's replans moved it
  /// (2026-11-04 12:00–12:08: VPP, normal, bulk, normal). Only a block that ends within <see cref="ChargeNowWithinQuarters"/>:
  /// one price throughout it (a flat or fixed tariff) is no block (live 2026-11-24: a tie charge pulled to now at its round
  /// trip's 0.77 ct, flipping with each 1 %).</summary>
  public const float ChargeNowEur = 0.01f;   // never changed: a constant (review 2026-12-18)
}

/// <summary>A quarter of a DP plan.</summary>
/// <param name="Time">Slot start.</param>
/// <param name="SocPct">SoC at the slot start, % (rounded down, like the simulation's).</param>
/// <param name="Mode">Inverter mode.</param>
/// <param name="Bulk">A grid charge's path: bulk (true) or VPP.</param>
/// <param name="TargetSocPct">Target of a grid charge, %; 0 otherwise.</param>
/// <param name="GridImportWh">Grid import, Wh.</param>
/// <param name="GridExportWh">Grid export, Wh.</param>
/// <param name="BatteryChargeWh">Battery charge, Wh.</param>
/// <param name="BatteryDischargeWh">Battery discharge, Wh.</param>
/// <param name="BatteryValue">What a kWh the battery delivers is worth at the end of the quarter, €/kWh: how much cheaper
/// the rest of the plan gets with it (<see cref="BatteryDpPlanner.BatteryValueOf"/>). Above it the battery covers the
/// house, below it the plan buys from the grid and keeps the battery — the line that explains the plan's holds.</param>
/// <param name="EnergyWh">Battery energy at the slot start, Wh (exact; <paramref name="SocPct"/> is it in whole %).</param>
public sealed record DpSlot(DateTime Time, int SocPct, InverterModes Mode, bool Bulk, int TargetSocPct,
  int GridImportWh, int GridExportWh, int BatteryChargeWh, int BatteryDischargeWh, float BatteryValue = 0, int EnergyWh = 0);

/// <summary>What a plan costs over the horizon, €: <see cref="Total"/> = grid cost + penalties − the value of the energy left at the end.</summary>
/// <param name="GridCost">Import cost − export earnings.</param>
/// <param name="BandPenalty">Quarters below the preferred minimum.</param>
/// <param name="FloorPenalty">Quarters below the hard floor.</param>
/// <param name="EndValue">Energy above the hard floor at the end, at what refilling it would cost (<see cref="PlanEvaluation.EndValue"/>).</param>
/// <param name="EndShortfall">Ending the horizon under the preferred minimum (<see cref="PlanEvaluation.EndShortfall"/>).</param>
/// <param name="TopUpShortfall">Missing the battery top-up's target at its deadline (<see cref="PlanEvaluation.TopUpShortfall"/>).</param>
public sealed record PlanCost(float GridCost, float BandPenalty, float FloorPenalty, float EndValue, float EndShortfall = 0, float TopUpShortfall = 0)
{
  /// <summary>The objective, €.</summary>
  public float Total => GridCost + BandPenalty + FloorPenalty - EndValue + EndShortfall + TopUpShortfall;
}

/// <summary>The battery top-up as the DP pursues it: the energy to have at a quarter's start.</summary>
/// <param name="Deadline">The quarter (the horizon's end at the latest).</param>
/// <param name="TargetWh">Battery energy to have then, Wh — the target SoC, capped at what charging in every quarter at or
/// under the price limit could reach (<see cref="PlanEvaluation.TopUpGoalOf"/>).</param>
public readonly record struct TopUpGoal(DateTime Deadline, int TargetWh);

/// <summary>A DP plan: the quarters from now to the simulation's end and its cost.</summary>
/// <param name="Slots">The quarters.</param>
/// <param name="Cost">What it costs (<see cref="PlanEvaluation"/>).</param>
/// <param name="EndSocPct">SoC at the end, %.</param>
/// <param name="Rest">The DP's cost of the rest from every quarter and battery energy (<see cref="DpRestCost"/>).</param>
/// <param name="EndEnergyWh">Battery energy at the end, Wh (exact; <paramref name="EndSocPct"/> is it in whole %).</param>
public sealed record DpPlan(IReadOnlyList<DpSlot> Slots, PlanCost Cost, int EndSocPct, DpRestCost? Rest = null, int EndEnergyWh = 0);

/// <summary>
/// The DP's table of the cheapest rest: for each quarter of the plan (and the horizon's end) and each battery energy, what
/// the rest of the horizon costs from there, € — grid cost, penalties and the decision costs (charge start, deviation)
/// the DP optimises, less the end value. A difference of two entries is what an energy difference at that quarter is worth:
/// the DP's own answer to "a kWh more or less in the battery here", for small differences and large ones.
/// </summary>
public sealed class DpRestCost
{
  private readonly float[][][] _value;   // [slot][layer][state]
  private readonly double _whPerState;

  internal DpRestCost(DateTime start, float[][][] value, double whPerState)
  {
    Start = start;
    _value = value;
    _whPerState = whPerState;
  }

  /// <summary>The plan's first slot.</summary>
  public DateTime Start { get; }

  /// <summary>Quarters of the plan; <see cref="At"/> takes 0…this (this = the horizon's end).</summary>
  public int Slots => _value.Length - 1;

  /// <summary>The rest's cost from a quarter at an energy, €.</summary>
  /// <param name="slot">The quarter's index in the plan (<see cref="Slots"/>: after the last).</param>
  /// <param name="chargedBefore">The quarter before charged from the grid (a charge continuing pays no start cost).</param>
  /// <param name="energyWh">Battery energy at the quarter's start, Wh.</param>
  public float At(int slot, bool chargedBefore, int energyWh)
  {
    var layers = _value[slot];
    return BatteryDpPlanner.Interpolate(layers[chargedBefore && layers.Length > 1 ? 1 : 0], energyWh, _whPerState);
  }
}

/// <summary>
/// The one cost model of a plan — the DP's objective and the yardstick both plans are compared with: grid cost per slot
/// (<see cref="SimulationInput.GridCostOf"/>), a penalty per % and quarter below the preferred minimum (only without
/// EnforcePreferredSoc: there the band is a reserve the plan keeps; only where the battery delivers,
/// <see cref="PlanEvaluation.BandApplies"/>) and below the hard floor, and the energy left above
/// the hard floor at the end, valued at what refilling it would cost — the cheapest import price of the horizon's last
/// 24 h, for what it delivers after the discharge loss. Without a value a plan would empty the battery at the horizon's end for free; at the mean
/// price (peaks included) it bought energy for after the horizon (live 2026-10-30: 5.5 kWh at 0.41 at the very end).
/// </summary>
public static class PlanEvaluation
{
  /// <summary>Within this of the floor, % (about 1 Wh): at it, not under it (rounding to whole Wh).</summary>
  public const double FloorTolerancePct = 0.01;

  /// <summary>
  /// The drift band under an enforced preferred minimum (<see cref="DpOptions.EnforcedDriftPct"/>): a hold or a charge may
  /// sit that far under it without its penalty — the battery drifts
  /// there (~10 W standby in a hold) and the SoC is read in whole %. Without it, a battery read at exactly the minimum was
  /// topped up by 1 % every time (the end rule aims a quarter % above it) and the top-up spent again in normal: live
  /// 2026-12-16 (fixed tariff, enforced 25 %) six 1–2.5-minute charges at 7 kW in a day, 24–28 %. A quarter in a mode
  /// the battery delivers in still pays the full penalty under the minimum, at its start and its end
  /// (<see cref="DeliveryUnderFloor"/>): the band is for drift, never discharged into. Under an enforced preferred minimum
  /// above the absolute one only, else 0 (the absolute minimum is the inverter's own; nothing changes there).
  /// </summary>
  /// <param name="input">Simulation input.</param>
  /// <param name="floorPct">The floor judged, %.</param>
  /// <param name="o">Options (<see cref="DpOptions.EnforcedDriftPct"/>).</param>
  public static double DriftPct(SimulationInput input, int floorPct, DpOptions o) =>
    input.EnforcePreferredSoc && floorPct > input.AbsoluteMinSocPercent ? o.EnforcedDriftPct : 0;

  /// <summary>
  /// The floor's penalty for a charge that stops in a quarter at or under an enforced minimum plus its drift band, €: a
  /// top-up runs on until it's above the band — the band is for a hold's drift, not a charge's end. With the band alone
  /// the top-up stopped as soon as the reading entered it (live 2026-12-17/18: 23 → 24 % in a minute, every 1.5–3 h);
  /// stopping at the minimum + the band it drifts a whole band before the next one. Only in the quarter the charge stops
  /// in (a later hold drifts in the band as before). 0 where there is no band.
  /// </summary>
  /// <param name="input">Simulation input.</param>
  /// <param name="chargedBefore">The quarter before was a grid charge (for the first quarter: the running mode).</param>
  /// <param name="mode">This quarter's mode.</param>
  /// <param name="socPct">SoC at this quarter's start, % (exact).</param>
  /// <param name="o">Options.</param>
  public static float ChargeStopUnderBand(SimulationInput input, bool chargedBefore, InverterModes mode, double socPct, DpOptions o)
  {
    if (!chargedBefore || mode == InverterModes.force_charge) return 0f;
    int floor = input.GetEffectiveMinSoC();
    double drift = DriftPct(input, floor, o);
    return drift > 0 && socPct < floor + drift - FloorTolerancePct ? (float)(floor + drift - socPct) * o.FloorPenaltyPerPctQuarter : 0f;
  }

  /// <summary>Penalty of a quarter starting at a SoC, €.</summary>
  /// <param name="input">Simulation input (floors).</param>
  /// <param name="socPct">SoC at the slot start, % — exact (fractional), never whole %: the floor's energy lies between two
  /// of the DP's energy steps, and the lower one rounded down to 11 % paid the floor's full 1 € for a battery exactly at
  /// the floor (live 2026-11-04: the DP held or charged at 12–13 % to dodge it).</param>
  /// <param name="o">Options.</param>
  /// <param name="mode">The quarter's mode: the band only costs where the battery delivers (<see cref="BandApplies"/>).</param>
  /// <param name="slot">The quarter's start (the preferred minimum in force then, <see cref="SimulationInput.PreferredMinSocAt"/>).</param>
  public static (float Band, float Floor) Penalty(SimulationInput input, double socPct, DpOptions o, InverterModes mode, DateTime slot)
  {
    int floor = input.GetEffectiveMinSoC();
    int preferred = input.PreferredMinSocAt(slot);
    float band = BandApplies(mode) && !input.EnforcePreferredSoc && socPct < preferred
      ? (float)(preferred - socPct) * o.BandPenaltyPerPctQuarter : 0f;
    // The floor's energy rounds up to whole Wh (12 % of 11520 Wh = 1383) and the DP's energy step at it rounds down
    // (1382): a battery within that rounding is at the floor, not under it.
    double tolerance = FloorTolerancePct + (BandApplies(mode) ? 0 : DriftPct(input, floor, o));
    float under = socPct < floor - tolerance ? (float)(floor - socPct) * o.FloorPenaltyPerPctQuarter : 0f;
    return (band, under);
  }

  /// <summary>
  /// The floor's penalty for a quarter the battery delivers in (<see cref="BandApplies"/>) that ends under an enforced
  /// preferred minimum, €: the drift band (<see cref="DpOptions.EnforcedDriftPct"/>) is free only for holds and charges — without
  /// this, normal would run into it and hold there. 0 where there is no band. Counted in <see cref="PlanCost.FloorPenalty"/>:
  /// a delivering quarter under the minimum pays at its start (<see cref="Penalty"/>) and at its end.
  /// </summary>
  /// <param name="input">Simulation input.</param>
  /// <param name="mode">The quarter's mode.</param>
  /// <param name="endSocPct">SoC at the quarter's end, % (exact).</param>
  /// <param name="o">Options (the floor's rate).</param>
  public static float DeliveryUnderFloor(SimulationInput input, InverterModes mode, double endSocPct, DpOptions o)
  {
    int floor = input.GetEffectiveMinSoC();
    return DriftPct(input, floor, o) > 0 && BandApplies(mode) && endSocPct < floor - FloorTolerancePct
      ? (float)(floor - endSocPct) * o.FloorPenaltyPerPctQuarter : 0f;
  }

  /// <summary>
  /// Whether the preferred minimum's band costs in a quarter: only where the battery delivers (normal, feedin_priority,
  /// force_discharge). The band is a reserve for a load above the forecast; during a hold or a charge the grid covers
  /// such a load and the reserve isn't at risk — charging it there kept the plan at the preferred minimum and buying in
  /// an expensive hour rather than holding below it until a cheaper charge (the user, 2026-11-05: 22:00 at 0.487 held at
  /// 16 % for 20 quarters until the 03:00 charge instead of running to 23:00).
  /// </summary>
  /// <param name="mode">The quarter's mode.</param>
  public static bool BandApplies(InverterModes mode) =>
    mode is InverterModes.normal or InverterModes.feedin_priority or InverterModes.force_discharge or InverterModes.automatic;

  /// <summary>
  /// Penalty for ending the horizon under the preferred minimum, €: per % missing at the end at the hard floor's rate —
  /// practically a rule (the user, 2026-10-31: the horizon ends at least at the preferred minimum; the plan is redone
  /// every few minutes and the horizon moves on at midnight, but the plan up to there doesn't count on an empty
  /// battery), still solvable where it can't be reached. Applies with EnforcePreferredSoc as well. Measured from the
  /// exact SoC, not whole %: rounded down, a plan ending at 19.9 % paid the full 1 € — and the DP, whose states lie
  /// between whole %, expected only part of it (live 2026-11-02: plans a minute apart differed by 1 €).
  /// </summary>
  /// <param name="input">Simulation input.</param>
  /// <param name="endEnergyWh">Energy at the end, Wh.</param>
  /// <param name="o">Options (the floor's rate).</param>
  public static float EndShortfall(SimulationInput input, int endEnergyWh, DpOptions o)
  {
    int preferred = input.PreferredMinSocAt(BatteryDpPlanner.HorizonEnd(input).AddMinutes(-TimeRange.SlotMinutes));
    // Nothing to keep above the absolute floor (the fixed tariff, or a preferred minimum at the floor; not enforced):
    // normal stops there by itself, and the DP's aim half a step above it would cost a battery that ends exactly at
    // the floor ~13 ct.
    if (!input.EnforcePreferredSoc && preferred <= input.AbsoluteMinSocPercent) return 0;
    // An enforced minimum: its drift band too (DpOptions.EnforcedDriftPct) — a hold at it, read at exactly the minimum, needs no top-up.
    return (float)Math.Max(0, preferred - DriftPct(input, preferred, o) - Soc.FromWhExact(endEnergyWh, input.BatteryCapacityWh)) * o.FloorPenaltyPerPctQuarter;
  }

  /// <summary>Value of the energy in the battery at the end, €: above the hard floor, what it delivers (after the discharge
  /// loss — the charge loss is in the flows) at <see cref="RefillPrice"/>.</summary>
  /// <param name="input">Simulation input.</param>
  /// <param name="endEnergyWh">Energy at the end, Wh.</param>
  public static float EndValue(SimulationInput input, int endEnergyWh) => EndValue(input, endEnergyWh, RefillPrice(input));

  /// <summary>Value of the energy in the battery at the end at a given refill price, € (the planner computes the price once).</summary>
  /// <param name="input">Simulation input.</param>
  /// <param name="endEnergyWh">Energy at the end, Wh.</param>
  /// <param name="refillPrice"><see cref="RefillPrice"/>, €/kWh.</param>
  public static float EndValue(SimulationInput input, int endEnergyWh, float refillPrice) =>
    input.DischargeAcForWh(endEnergyWh - input.SocToWh(input.GetEffectiveMinSoC())) / 1000f * refillPrice;

  /// <summary>What refilling the battery after the horizon costs: the cheapest import price of its last 24 h, €/kWh
  /// (<see cref="PriceList.GetPriceOrMean"/>: estimated where no price is published yet).</summary>
  /// <param name="input">Simulation input.</param>
  public static float RefillPrice(SimulationInput input)
  {
    var end = BatteryDpPlanner.HorizonEnd(input);
    float cheapest = float.MaxValue;
    for (var t = end.AddHours(-24); t < end; t = t.AddMinutes(TimeRange.SlotMinutes))
      cheapest = Math.Min(cheapest, input.ImportPrices.GetPriceOrMean(t));
    return cheapest;
  }

  /// <summary>Cost of a planned run (the greedy simulation or a DP plan) under the one model.</summary>
  /// <param name="input">Simulation input.</param>
  /// <param name="slots">(slot start, SoC % at the start, import Wh, export Wh, mode) of each quarter.</param>
  /// <param name="endEnergyWh">Energy at the end, Wh.</param>
  /// <param name="o">Options.</param>
  /// <param name="energyAt">The plan's exact battery energy at a quarter's start, Wh (for the top-up's deadline); null: none.</param>
  public static PlanCost Evaluate(SimulationInput input, IEnumerable<(DateTime Time, double SocPct, int ImportWh, int ExportWh, InverterModes Mode)> slots,
    int endEnergyWh, DpOptions o, Func<DateTime, int?>? energyAt = null)
  {
    float grid = 0, band = 0, floor = 0;
    var list = slots as IReadOnlyList<(DateTime Time, double SocPct, int ImportWh, int ExportWh, InverterModes Mode)> ?? slots.ToList();
    double endSoc = Soc.FromWhExact(endEnergyWh, input.BatteryCapacityWh);
    for (int i = 0; i < list.Count; i++)
    {
      var s = list[i];
      grid += input.GridCostOf(s.Time, s.ImportWh, s.ExportWh);
      var (b, f) = Penalty(input, s.SocPct, o, s.Mode, s.Time);
      band += b;
      bool chargedBefore = (i == 0 ? input.CurrentMode.Mode : list[i - 1].Mode) == InverterModes.force_charge;
      floor += f + DeliveryUnderFloor(input, s.Mode, i + 1 < list.Count ? list[i + 1].SocPct : endSoc, o)
        + ChargeStopUnderBand(input, chargedBefore, s.Mode, s.SocPct, o);
    }
    float topUp = 0;
    if (TopUpGoalOf(input, o) is { } goal
        && (goal.Deadline >= BatteryDpPlanner.HorizonEnd(input) ? endEnergyWh : energyAt?.Invoke(goal.Deadline)) is { } atDeadline)
      topUp = TopUpShortfall(input, goal, atDeadline, o);
    return new PlanCost(grid, band, floor, EndValue(input, endEnergyWh), EndShortfall(input, endEnergyWh, o), topUp);
  }

  /// <summary>
  /// Penalty for missing the battery top-up's target at its deadline, €: per % missing (exact SoC) at the hard floor's
  /// rate — practically a rule. Not a price per kWh: the DP adds what a kWh is worth later to it and would then buy above
  /// the limit (a kWh worth 0.30 in the evening against a 1-ct margin over a 0.40 limit bought at up to 0.58). The limit
  /// holds because the target itself is capped at what the quarters at or under it can deliver (<see cref="TopUpGoalOf"/>).
  /// </summary>
  /// <param name="input">Simulation input.</param>
  /// <param name="goal">The top-up's goal.</param>
  /// <param name="energyWh">Battery energy at the deadline, Wh.</param>
  /// <param name="o">Options (the floor's rate).</param>
  public static float TopUpShortfall(SimulationInput input, TopUpGoal goal, int energyWh, DpOptions o) =>
    (float)Math.Max(0, Soc.FromWhExact(goal.TargetWh, input.BatteryCapacityWh) - Soc.FromWhExact(energyWh, input.BatteryCapacityWh)) * o.FloorPenaltyPerPctQuarter;

  /// <summary>
  /// The top-up's goal (null when not armed, its deadline passed, or the cap leaves no energy): the target SoC at the deadline
  /// (capped at the horizon's end), at most what the battery reaches charging at full power in every quarter at or under
  /// the price limit before it and running normally in the others — the same flows as the plan (PV, loads, the import cap),
  /// one DP state below it so a plan following it with exact energies doesn't miss it by a fraction. Also when the battery
  /// already holds the target: it must still hold it at the deadline (a load running it down meanwhile costs the shortfall).
  /// </summary>
  /// <param name="input">Simulation input (with the DP's losses).</param>
  /// <param name="o">Options (the state grid).</param>
  public static TopUpGoal? TopUpGoalOf(SimulationInput input, DpOptions o)
  {
    var start = input.StartTime.FloorToQuarterHour();
    var end = BatteryDpPlanner.HorizonEnd(input);
    if (input.TopUpDeadline is not { } d || d <= start) return null;
    var deadline = d > end ? end : d;
    int energy = input.SocToWh(input.StartSocPercent);
    int floorWh = input.SocToWh(input.GetEffectiveMinSoC());   // held there, not run through (as the plan): the goal was too low
    for (var t = start; t < deadline; t = t.AddMinutes(TimeRange.SlotMinutes))
    {
      var (pv, load, extra) = input.SlotEnergyWh(t);
      bool cheap = input.PaidPriceOrMean(t) <= input.ForceChargeMaxPrice;   // the price paid (review 2026-12-18: the market's on a load-planning input)
      double fraction = input.SlotFraction(t);
      var (ch, dis, _, _) = BatteryDpPlanner.Flows(input, InverterModes.normal, false, 0, pv, load + extra, energy, fraction);
      if (cheap)
        foreach (bool bulk in new[] { false, true })   // the faster path at this SoC (VPP follows its curve, bulk the current)
        {
          var c = BatteryDpPlanner.Flows(input, InverterModes.force_charge, bulk, 100, pv, load + extra, energy, fraction);
          if (c.ch - c.dis > ch - dis) (ch, dis) = (c.ch, c.dis);
        }
      energy = Math.Max(input.NextEnergyWh(energy, ch, dis), Math.Min(energy, floorWh));
    }
    int target = Math.Min(input.SocToWh(Math.Min(100, input.ForceChargeTargetSocPercent)), energy - (int)Math.Ceiling(BatteryDpPlanner.WhPerState(input, o)));
    return target > 0 ? new TopUpGoal(deadline, target) : null;
  }

  /// <summary>Cost of the greedy simulation's plan under the one model: its flows against a battery with the conversion
  /// losses (<see cref="SimulationInput.WithBatteryLosses"/>; the simulation's own unless a test ran it lossless) — the SoC
  /// path and the end those decisions lead to, so both plans are judged alike.</summary>
  /// <param name="result">The simulation.</param>
  /// <param name="o">Options.</param>
  /// <param name="running">The mode running now (the DP's input's, <see cref="DpSteering.RunningInput"/>); null = the
  /// simulation's own. The first quarter's rules (a running charge's stop, <see cref="ChargeStopUnderBand"/>) judge both
  /// plans from what runs — the greedy plan was judged from its own mode, the DP's from the steered one (review 2026-12-18).</param>
  public static PlanCost Evaluate(SimulationResult result, DpOptions o, InverterState? running = null)
  {
    var input = DpSteering.RunningInput(result.Input, running).WithBatteryLosses();
    var path = result.EnergyPathWh(input);
    var slots = result.Slots.Select((s, i) => (s.Time, Soc.FromWhExact(path[i], input.BatteryCapacityWh), s.GridImportWh, s.GridExportWh, s.State.Mode));
    var index = result.Slots.Select((s, i) => (s.Time, i)).ToDictionary(x => x.Time, x => x.i);
    return Evaluate(input, slots, path[^1], o, t => index.TryGetValue(t, out int i) ? path[i] : null);
  }
}

/// <summary>
/// Global battery plan by dynamic programming (it steers while select.pv_control_planner is dp, else it is computed and
/// published next to the greedy simulation). States: the battery's energy on a grid of <see cref="DpOptions.StatesPerPercent"/> per %; per quarter
/// the actions normal, feedin_priority, grid_only and grid charges to targets every <see cref="DpOptions.ChargeStepPct"/> % on the VPP and
/// the bulk path. Each transition's flows come from the simulation's own <see cref="EnergySimulator.ComputeEnergyFlows"/>
/// (same limits, efficiency, import cap); a quarter with a load that never draws the battery holds it as the simulation
/// does. Backwards from the end (<see cref="PlanEvaluation.EndValue"/>) the cheapest rest is computed for every state,
/// then the plan is followed forwards from the real SoC with exact energies.
/// </summary>
public static class BatteryDpPlanner
{
  private const int SlotMinutes = TimeRange.SlotMinutes;

  /// <summary>End of the plan's horizon: the simulation's (tomorrow's midnight).</summary>
  /// <param name="input">Simulation input.</param>
  public static DateTime HorizonEnd(SimulationInput input) => input.StartTime.FloorToQuarterHour().Date.AddDays(2);

  /// <summary>Wh between two states of the program's grid.</summary>
  /// <param name="input">Simulation input (the capacity).</param>
  /// <param name="o">Options (states per %).</param>
  public static double WhPerState(SimulationInput input, DpOptions o) => input.BatteryCapacityWh / (double)(100 * DpOptions.StatesPerPercent);

  /// <summary>Plans the battery over the simulation's horizon (the running quarter through the end of tomorrow).</summary>
  /// <param name="input">The simulation input (the greedy run's: same forecasts, prices, extra loads).</param>
  /// <param name="options">Settings; defaults if null.</param>
  /// <returns>The plan.</returns>
  public static DpPlan Plan(SimulationInput input, DpOptions? options = null)
  {
    var o = options ?? new DpOptions();
    input = input.WithBatteryLosses();   // the DP plans with the battery's conversion losses
    var start = input.StartTime.FloorToQuarterHour();
    var end = HorizonEnd(input);
    var times = new List<DateTime>();
    for (var t = start; t < end; t = t.AddMinutes(SlotMinutes)) times.Add(t);
    int n = times.Count;
    int states = 100 * DpOptions.StatesPerPercent + 1;
    double whPerState = WhPerState(input, o);
    // Rounded up, like the floor's energy (SocToWh): a step's whole Wh never lie under its exact position, so its value
    // never blends the step below — at the floor that one carries the floor penalty of every quarter after, and step 48
    // at 1382 Wh (exactly 1382.4) took 0.35 ct per quarter from it (live 2026-11-04 under a fixed price).
    int WhOf(int state) => (int)Math.Ceiling(state * whPerState - 1e-9);
    float ValueAt(float[] v, int wh) => Interpolate(v, wh, whPerState);

    var energies = times.Select(t => input.SlotEnergyWh(t)).ToArray();
    var fractions = times.Select(t => input.SlotFraction(t)).ToArray();
    var holdOks = times.Select(t => HoldAllowed(input, t)).ToArray();   // per whole quarter, the running one too
    var floorOnly = times.Select(t => HoldOnlyAtFloor(input, t)).ToArray();
    var feedInTies = times.Select(t => FeedInTieEur(input, t)).ToArray();

    // value[i][c][s]: cheapest cost from slot i in state s to the end, c = 1 if the quarter before charged from the grid
    // (only with a ChargeStartEur or a drift band — PlanEvaluation.ChargeStopUnderBand; else one layer)
    int layers = o.ChargeStartEur > 0 || PlanEvaluation.DriftPct(input, input.GetEffectiveMinSoC(), o) > 0 ? 2 : 1;
    int LayerAfter(Action a) => layers > 1 && a.Mode == InverterModes.force_charge ? 1 : 0;
    float StartCost(Action a, int c) => a.Mode == InverterModes.force_charge && c == 0 ? o.ChargeStartEur : 0;
    var value = new float[n + 1][][];
    value[n] = new float[layers][];
    float refill = PlanEvaluation.RefillPrice(input);
    // The end rule aimed half a state above the preferred minimum: the plan followed the nearest state's policy (until
    // 2026-12-18; the rest is still read between two states) and drifted by up to half a step — aimed at exactly 20 % it ended at 19.9x % and paid the
    // rule's 1 €/% (live 2026-11-07: 5 of 119 quarters, 1.7–9.5 ct). PlanEvaluation judges at exactly the minimum.
    // Under an enforced minimum's drift band the band is the margin: the aim above its edge held a top-up in every plan
    // read at exactly the edge (live 2026-12-16 at 25 %, without the band); a few Wh under it cost a few Wh's share of 1 €/%.
    int stateMarginWh = (int)Math.Ceiling(whPerState / 2);
    int endMarginWh = PlanEvaluation.DriftPct(input, input.PreferredMinSocAt(HorizonEnd(input).AddMinutes(-SlotMinutes)), o) > 0
      ? 0 : stateMarginWh;
    // The top-up's target at its deadline's quarter, aimed half a state higher — always: the drift band is only the
    // minimum's margin, not a top-up target's (restored as before the band; no shortfall was reproduced without it).
    var goal = PlanEvaluation.TopUpGoalOf(input, o);
    int goalSlot = goal is { } g0 ? (int)((g0.Deadline - start).TotalMinutes / SlotMinutes) : -1;
    void AddTopUp(int slot)
    {
      if (goal is not { } g || slot != goalSlot) return;
      for (int c = 0; c < layers; c++)
        for (int s = 0; s < states; s++)
          value[slot][c][s] += PlanEvaluation.TopUpShortfall(input, g, WhOf(s) - stateMarginWh, o);
    }
    for (int c = 0; c < layers; c++)
    {
      value[n][c] = new float[states];
      for (int s = 0; s < states; s++)
        value[n][c][s] = -PlanEvaluation.EndValue(input, WhOf(s), refill) + PlanEvaluation.EndShortfall(input, WhOf(s) - endMarginWh, o);
    }
    AddTopUp(n);

    // The quarter's actions (and whether a grid-fed load holds the battery), once per quarter
    var heldAt = new bool[n];
    var actionsAt = new List<Action>[n];
    for (int i = 0; i < n; i++)
    {
      var (pv, load, extra) = energies[i];
      heldAt[i] = input.BatteryHeldForLoad(times[i], pv, load + extra);
      actionsAt[i] = Actions(input, o, heldAt[i], holdOks[i] || input.EnforcePreferredSoc);   // at the floor below (per energy)
    }
    // The best action of quarter i at an energy and its rest cost, per layer — the backward pass at each state's energy,
    // the forward pass at the exact energy (review 2026-12-18: the forward pass took the nearest state's policy, and an
    // action right for the state ended the quarter under the floor from the exact energy — live 2026-11-21 10:30, 0.625 €
    // floor penalty; a fix-up then turned such a normal into a hold — removed: the same plans with and without it on the snapshots, and
    // NoPhantomFloorPenalty pins the case).
    void Choose(int i, int wh, float[] restOut, Action[] actionOut)
    {
      var (pv, load, extra) = energies[i];
      int totalLoad = load + extra;
      bool held = heldAt[i];
      var actions = actionsAt[i];
      int pct = input.WhToSoc(wh);   // whole %: only to skip charge targets at or below it (penalties: the exact SoC)
      double socExact = Soc.FromWhExact(wh, input.BatteryCapacityWh);
      var (band, floor) = PlanEvaluation.Penalty(input, socExact, o, InverterModes.normal, times[i]);
      float floorHeld = PlanEvaluation.Penalty(input, socExact, o, InverterModes.grid_only, times[i]).Floor;   // the drift band
      float stopPenalty = PlanEvaluation.ChargeStopUnderBand(input, true, InverterModes.grid_only, socExact, o);   // after a charge
      restOut[0] = restOut[1] = float.MaxValue;
      actionOut[0] = actionOut[1] = actions[0];
      var normalFlows = Flows(input, actions[0], pv, totalLoad, wh, fractions[i]);
      bool holdHere = HoldHere(input, times[i], wh, holdOks[i], floorOnly[i], i == 0 ? null : normalFlows);
      // Per path (VPP, bulk): the last charge target's flows, and whether the targets above give the same (see below)
      var lastCharge = new (int, int, int, int)?[2];
      var capped = new bool[2];
      foreach (var a in actions)
      {
        if (a.Mode == InverterModes.force_charge && a.TargetSocPct <= pct) continue;   // nothing to charge
        int path = a.Bulk ? 1 : 0;
        if (a.Mode == InverterModes.force_charge && capped[path]) continue;
        var flows = Flows(input, a, pv, totalLoad, wh, fractions[i]);
        if (a.Mode == InverterModes.force_charge && o.PruneEqualCharges)
        {
          // A target only caps the charge: once the quarter's limit (power, VPP curve, import cap, capacity) caps it
          // instead, every higher target has the same flows — and loses the tie to the lower one, which comes first.
          if (lastCharge[path] == flows) { capped[path] = true; continue; }
          lastCharge[path] = flows;
        }
        var (ch, dis, _, _) = flows;
        // A "charge" that stores under 1 % is a hold under another name (the battery doesn't discharge): the hold rule
        // applies to it (2026-11-03: 1–34 Wh force_charge quarters in daylight where the hold was ruled out).
        if (a.Mode == InverterModes.force_charge && !holdHere && StoresUnderOnePercent(input, ch, fractions[i])) continue;
        if (a.Mode == InverterModes.grid_only && !held && !holdHere) continue;
        int next = input.NextEnergyWh(wh, ch, dis);
        float rest = StepCost(input, o, times[i], a, flows, next, PlanEvaluation.BandApplies(a.Mode) ? band + floor : floorHeld, normalFlows)
          + ValueAt(value[i + 1][LayerAfter(a)], next);
        for (int c = 0; c < layers; c++)
        {
          float total = rest + StartCost(a, c) + (c == 1 && a.Mode != InverterModes.force_charge ? stopPenalty : 0);
          float tie = a.Mode == InverterModes.feedin_priority ? feedInTies[i] : DpOptions.TieEur;
          if (total < restOut[c] - tie) { restOut[c] = total; actionOut[c] = a; }   // a tie goes to the earlier action
        }
      }
    }

    var bestRestOf = new float[2];
    var bestActionOf = new Action[2];
    for (int i = n - 1; i >= 0; i--)
    {
      value[i] = new float[layers][];
      for (int c = 0; c < layers; c++) value[i][c] = new float[states];
      for (int s = 0; s < states; s++)
      {
        Choose(i, WhOf(s), bestRestOf, bestActionOf);
        for (int c = 0; c < layers; c++) value[i][c][s] = bestRestOf[c];
      }
      AddTopUp(i);
    }
    Action ExactAction(int i, int wh, int layer)
    {
      var rest = new float[2];
      var action = new Action[2];
      Choose(i, wh, rest, action);
      return action[layer];
    }

    // Forwards from the real SoC, each quarter decided at its exact energy (Choose)
    int startEnergy = input.SocToWh(input.StartSocPercent);
    var (pv0, load0, extra0) = energies[0];
    // A charge running now continues without a start cost.
    int layer0 = layers > 1 && input.CurrentMode.Mode == InverterModes.force_charge ? 1 : 0;
    float stopPenalty0 = PlanEvaluation.ChargeStopUnderBand(input, layer0 == 1, InverterModes.grid_only, Soc.FromWhExact(startEnergy, input.BatteryCapacityWh), o);
    float RestAt(int i, Action a, int energyAfter) => StartCost(a, i == 0 ? layer0 : 0)
      + (i == 0 && a.Mode != InverterModes.force_charge ? stopPenalty0 : 0) + ValueAt(value[i + 1][LayerAfter(a)], energyAfter);
    (List<DpSlot> Slots, int End) Forward(Action? first)
    {
      var list = new List<DpSlot>(n);
      int energy = startEnergy, layer = layer0;
      for (int i = 0; i < n; i++)
      {
        var (pv, load, extra) = energies[i];
        var a = i == 0 ? first ?? FirstAction(input, o, ExactAction(0, energy, layer0), times[0], pv, load + extra, energy, fractions[0], (act, e) => RestAt(0, act, e))
          : ExactAction(i, energy, layer);
        var (ch, dis, imp, exp) = Flows(input, a, pv, load + extra, energy, fractions[i]);
        int next = input.NextEnergyWh(energy, ch, dis);
        list.Add(new DpSlot(times[i], input.WhToSoc(energy), a.Mode, a.Bulk, a.Mode == InverterModes.force_charge ? a.TargetSocPct : 0, imp, exp, ch, dis,
          BatteryValueOf(input, value[i + 1][LayerAfter(a)], next, ValueAt), energy));
        energy = next;
        layer = LayerAfter(a);
      }
      return (list, energy);
    }
    PlanCost CostOf((List<DpSlot> Slots, int End) f) =>
      PlanEvaluation.Evaluate(input, f.Slots.Select(s => (s.Time, Soc.FromWhExact(s.EnergyWh, input.BatteryCapacityWh), s.GridImportWh, s.GridExportWh, s.Mode)), f.End, o,
        t => f.Slots.FirstOrDefault(s => s.Time == t)?.EnergyWh);

    var plan = Forward(null);
    var cost = CostOf(plan);
    // A charge the plan has later in the current price block (within ChargeNowWithinQuarters) starts — or keeps running —
    // now: within one block its start is a tie the minute's replans kept moving (2026-11-04 12:00–12:08: VPP, normal, bulk, normal).
    if (plan.Slots[0].Mode != InverterModes.force_charge)
    {
      float price0 = input.ImportPrices.GetPriceOrMean(times[0]);
      int blockEnd = 1;
      int lookEnd = Math.Min(n, o.ChargeNowWithinQuarters);
      while (blockEnd < lookEnd && input.ImportPrices.GetPriceOrMean(times[blockEnd]) == price0) blockEnd++;
      // Only a block that ends within the look-ahead: one price throughout it (a flat or fixed tariff) is no block — a
      // later charge there is a tie of the whole day, and pulled to now it cost its round trip and flipped with each
      // 1 % (live 2026-11-24 14:27–16:07: force_charge ↔ normal ~20 times, 22 → 36 % bought at the flat 0.2654).
      bool blockEnds = blockEnd < lookEnd || (blockEnd < n && input.ImportPrices.GetPriceOrMean(times[blockEnd]) != price0);
      if (blockEnds && plan.Slots.Take(blockEnd).Skip(1).Any(s => s.Mode == InverterModes.force_charge))
      {
        bool bulk = input.CurrentMode is { Mode: InverterModes.force_charge, Bulk: true };
        Action? best = null;
        float bestRest = float.MaxValue;
        var actions0 = Actions(input, o, input.BatteryHeldForLoad(times[0], pv0, load0 + extra0), holdOks[0] || input.EnforcePreferredSoc);
        var normalFlows0 = Flows(input, actions0[0], pv0, load0 + extra0, startEnergy, fractions[0]);
        bool holdOk = HoldHere(input, times[0], startEnergy, holdOks[0], floorOnly[0]);
        foreach (var a in actions0)
        {
          if (a.Mode != InverterModes.force_charge || a.Bulk != bulk || a.TargetSocPct <= input.WhToSoc(startEnergy)) continue;
          var flows = Flows(input, a, pv0, load0 + extra0, startEnergy, fractions[0]);
          if (!holdOk && StoresUnderOnePercent(input, flows.ch, fractions[0])) continue;
          float rest = CostFrom(input, o, times[0], a, flows, startEnergy, normalFlows0, (act, e) => RestAt(0, act, e));
          if (rest < bestRest - DpOptions.TieEur) (best, bestRest) = (a, rest);
        }
        if (best is { } charge)
        {
          var now = Forward(charge);
          var nowCost = CostOf(now);
          // Accepted in the one cost model's money (PlanEvaluation: grid, penalties, end value) — the start cost and the
          // deviation aren't counted here (the pick above uses the DP's objective), so a pulled charge that adds a start
          // or holds the house's kWh may pass by more than ChargeNowEur (review 2026-12-18).
          if (nowCost.Total <= cost.Total + DpOptions.ChargeNowEur) (plan, cost) = (now, nowCost);
        }
      }
    }
    return new DpPlan(plan.Slots, cost, input.WhToSoc(plan.End), new DpRestCost(start, value, whPerState), plan.End);
  }

  /// <summary>
  /// The rest's cost at an exact energy: linear between the two grid states around it. Rounding to the nearest state
  /// instead biased every quarter's small flow (100 Wh = 3.47 steps → 3) and the plan was dearer than it believed.
  /// </summary>
  /// <param name="v">The rest's cost by state.</param>
  /// <param name="wh">Energy, Wh.</param>
  /// <param name="whPerState">Wh between two states.</param>
  internal static float Interpolate(float[] v, int wh, double whPerState)
  {
    double x = Math.Clamp(wh / whPerState, 0, v.Length - 1);
    int lo = (int)Math.Floor(x), hi = Math.Min(lo + 1, v.Length - 1);
    double w = x - lo;
    return (float)(v[lo] * (1 - w) + v[hi] * w);
  }

  /// <summary>The modes the running quarter's keep-mode hysteresis keeps (<see cref="DpOptions.KeepModeEur"/>; also
  /// <see cref="DpSteering.KeepRunningUntilReplanned"/>).</summary>
  /// <param name="mode">A mode.</param>
  internal static bool KeepsMode(InverterModes mode) => mode is InverterModes.normal or InverterModes.feedin_priority or InverterModes.grid_only;

  /// <summary>
  /// The current quarter's action at the exact energy now: the best one, except that the mode running now (normal,
  /// feedin_priority, grid_only) stays while the best is cheaper by no more than <see cref="DpOptions.KeepModeEur"/> — a
  /// hysteresis on the current quarter only, the rest of the plan stays free. Feed-in first gives way to a normal cheaper
  /// by more than <see cref="FeedInTieEur"/>: storing a small surplus is never worth the 1 ct in one quarter, so it kept exporting at 17.8 ct what was worth
  /// 24 (live 2027-01-01 10:45). No flip-flop: the way back to feed-in still needs the full amount.
  /// </summary>
  private static Action FirstAction(SimulationInput input, DpOptions o, Action planned, DateTime time, int pv, int totalLoad,
    int energy, double fraction, Func<Action, int, float> restValue)
  {
    var current = input.CurrentMode.Mode;
    if (!KeepsMode(current) || planned.Mode == current)
      return planned;
    var keep = new Action(current, false, 0);
    bool held = input.BatteryHeldForLoad(time, pv, totalLoad);
    bool floorOnly = HoldOnlyAtFloor(input, time);
    var actions = Actions(input, o, held, HoldAllowed(input, time) || input.EnforcePreferredSoc);
    if (!actions.Contains(keep))
      return planned;
    var normalFlows = Flows(input, actions[0], pv, totalLoad, energy, fraction);
    if (keep.Mode == InverterModes.grid_only && !held && !HoldHere(input, time, energy, HoldAllowed(input, time), floorOnly))
      return planned;
    float Rest(Action a) => CostFrom(input, o, time, a, Flows(input, a, pv, totalLoad, energy, fraction), energy, normalFlows, restValue);
    float keepEur = keep.Mode == InverterModes.feedin_priority && planned.Mode == InverterModes.normal ? FeedInTieEur(input, time) : o.KeepModeEur;
    return Rest(keep) <= Rest(planned) + keepEur ? keep : planned;
  }

  /// <summary>
  /// Feed-in first and normal within this are a tie, €: 1 Wh at the dearer price — what a charge loses to rounding
  /// (<see cref="SimulationInput.StoredWh"/>; at PV ≈ load feed-in "won" by it, live 2027-01-01). Feed-in must beat normal
  /// by more, and a running one gives way to a normal cheaper by more.
  /// </summary>
  /// <param name="input">Simulation input (prices).</param>
  /// <param name="time">The quarter.</param>
  private static float FeedInTieEur(SimulationInput input, DateTime time) =>
    Math.Max(DpOptions.TieEur, Math.Max(input.ImportPrices.GetPriceOrMean(time), input.ExportPrices.GetPriceOrMean(time)) / 1000f);

  /// <summary>
  /// One quarter's cost in the DP's objective, without the rest of the plan: the grid, the deviation from normal, the
  /// penalty at its start and a delivery that ends under the floor — the backward pass, the charge-now pick and the
  /// keep-mode hysteresis price a quarter by it (review 2026-12-18: three copies).
  /// </summary>
  /// <param name="input">Simulation input.</param>
  /// <param name="o">Options.</param>
  /// <param name="time">The quarter.</param>
  /// <param name="a">The action.</param>
  /// <param name="flows">Its flows, Wh.</param>
  /// <param name="next">Energy at its end, Wh.</param>
  /// <param name="penalty">Band and floor penalty at its start (<see cref="PenaltyOf"/>).</param>
  /// <param name="normalFlows">Normal's flows in the quarter (the deviation's reference).</param>
  private static float StepCost(SimulationInput input, DpOptions o, DateTime time, Action a, (int ch, int dis, int imp, int exp) flows,
    int next, float penalty, (int ch, int dis, int imp, int exp) normalFlows) =>
    input.GridCostOf(time, flows.imp, flows.exp) + DeviationEur(o, flows.ch, flows.dis, normalFlows) + penalty
    + PlanEvaluation.DeliveryUnderFloor(input, a.Mode, Soc.FromWhExact(next, input.BatteryCapacityWh), o);

  /// <summary>The band and floor penalty of a mode at an energy (<see cref="PlanEvaluation.Penalty"/>), €.</summary>
  private static float PenaltyOf(SimulationInput input, DpOptions o, int energyWh, InverterModes mode, DateTime time)
  {
    var (band, floor) = PlanEvaluation.Penalty(input, Soc.FromWhExact(energyWh, input.BatteryCapacityWh), o, mode, time);
    return band + floor;
  }

  /// <summary>An action's cost from an exact energy on, €: its quarter (<see cref="StepCost"/>) and the rest of the plan —
  /// what the charge-now pick and the keep-mode hysteresis compare.</summary>
  private static float CostFrom(SimulationInput input, DpOptions o, DateTime time, Action a, (int ch, int dis, int imp, int exp) flows,
    int energyWh, (int ch, int dis, int imp, int exp) normalFlows, Func<Action, int, float> restValue)
  {
    int next = input.NextEnergyWh(energyWh, flows.ch, flows.dis);
    return StepCost(input, o, time, a, flows, next, PenaltyOf(input, o, energyWh, a.Mode, time), normalFlows) + restValue(a, next);
  }

  /// <summary>
  /// What a delivered kWh from the battery is worth at an energy, €/kWh: the slope of the rest's cost over ±1 % SoC
  /// (the DP's table: one kWh more in the battery makes the rest of the plan that much cheaper — a shadow price), per
  /// stored kWh and then per delivered kWh (÷ the discharge efficiency), so it compares with the import price. Near the
  /// floor the floor's penalty makes it huge: limited to 0…1 €/kWh.
  /// </summary>
  /// <param name="input">Simulation input (with the DP's losses).</param>
  /// <param name="rest">Cost of the rest by state (the DP's table for the next quarter).</param>
  /// <param name="energyWh">Energy at the end of the quarter, Wh.</param>
  /// <param name="valueAt">The table's interpolation.</param>
  internal static float BatteryValueOf(SimulationInput input, float[] rest, int energyWh, Func<float[], int, float> valueAt)
  {
    int step = input.SocToWh(1);
    int lo = Math.Max(0, energyWh - step), hi = Math.Min(input.BatteryCapacityWh, energyWh + step);
    if (hi <= lo) return 0;
    double perStoredKwh = (valueAt(rest, lo) - valueAt(rest, hi)) / ((hi - lo) / 1000.0);
    double perDeliveredKwh = perStoredKwh * input.DrawnWh(1000) / 1000.0;
    return (float)Math.Round(Math.Clamp(perDeliveredKwh, 0, 1), 4);
  }

  /// <summary>An action of a quarter: a mode, and for a grid charge its path and target.</summary>
  private readonly record struct Action(InverterModes Mode, bool Bulk, int TargetSocPct);

  /// <summary>
  /// The actions of a quarter: normal (grid_only where a load never draws the battery), feedin_priority, grid_only (only
  /// where <see cref="HoldAllowed"/>),
  /// and grid charges to every <see cref="DpOptions.ChargeStepPct"/> % target on both paths. The order breaks ties
  /// (the first of equally cheap actions wins): with PV covering the house, feedin_priority and grid_only have the same
  /// quarter flows (the surplus exported, nothing from the battery), but feedin_priority lets the battery cover the
  /// dips within the quarter that grid_only buys from the grid (live 2026-11-02 08:45/14:00: grid_only held the battery
  /// at 0.51 for 0.1 ct); with PV under the house load feedin_priority is normal, which comes first.
  /// </summary>
  private static List<Action> Actions(SimulationInput input, DpOptions o, bool held, bool holdAllowed)
  {
    var list = new List<Action> { new(held ? InverterModes.grid_only : InverterModes.normal, false, 0) };
    if (!held)
    {
      list.Add(new(InverterModes.feedin_priority, false, 0));
      if (holdAllowed) list.Add(new(InverterModes.grid_only, false, 0));
    }
    for (int target = DpOptions.ChargeStepPct; target <= 100; target += DpOptions.ChargeStepPct)
    {
      list.Add(new(InverterModes.force_charge, false, target));
      list.Add(new(InverterModes.force_charge, true, target));
    }
    return list;
  }

  /// <summary>
  /// Whether the DP may hold the battery (grid_only) in a quarter: without PV always (everything comes from the grid or
  /// the battery anyway); with any PV forecast only where the house's deficit under PV would take at least 1 % SoC out of
  /// the battery in the quarter (the user, 2026-11-02). Where PV covers the house or nearly does, a hold only buys PV's
  /// dips within the quarter from the grid (live 2026-11-02 08:30/14:15: PV 2 Wh short of the load, held at 0.53);
  /// feedin_priority exports the same surplus and lets the battery cover the dips. "Any PV", not the PV period
  /// (<see cref="SimulationInput.IsInPVPeriod"/>: PV above the load): on a dull day there is none, yet PV produces and
  /// dips (2026-11-03: forecast 330 W against a 700-W load, real 570 W against 515 W).
  /// </summary>
  /// <param name="input">Simulation input (capacity, losses).</param>
  /// <param name="pvWh">PV of the quarter, Wh.</param>
  /// <param name="totalLoadWh">Load incl. extra loads, Wh.</param>
  public static bool HoldAllowed(SimulationInput input, int pvWh, int totalLoadWh) =>
    pvWh <= 0 || input.DrawnWh(Math.Max(0, totalLoadWh - pvWh)) >= input.SocToWh(1);

  /// <summary>
  /// <see cref="HoldAllowed(SimulationInput, int, int)"/> of a whole quarter, the running one too: the rule is per quarter.
  /// On the running quarter's rest it fell under 1 % a few minutes in and the minute's replan dropped the hold for the
  /// rest of the quarter (live 2026-11-08 07:15–08:45, 14:15–14:45: grid_only at :00, normal 3–7 minutes later, every quarter).
  /// Never where the fixed import tariff is in force to the horizon's end (<see cref="SimulationInput.FixedImportUntilEnd"/>)
  /// unless the preferred minimum is enforced: the grid costs the same later, so keeping the battery for then only loses —
  /// normal, the battery stops at its floor by itself. Before a switch to the market a hold may pay (a dearer morning).
  /// </summary>
  /// <param name="input">Simulation input (forecasts, capacity, losses, the fixed tariff's quarters).</param>
  /// <param name="slot">Start of the quarter.</param>
  public static bool HoldAllowed(SimulationInput input, DateTime slot)
  {
    // The same price later: holding the battery can't pay — unless the preferred minimum is enforced (normal runs down to
    // the absolute minimum, the hold is what keeps the enforced reserve), or the market follows within the horizon (a
    // switch: its quarters may be dearer than the fixed price now).
    if (!input.EnforcePreferredSoc && input.FixedImportUntilEnd(slot, HorizonEnd(input))) return false;
    var (pv, load, extra) = input.QuarterEnergyWh(slot);
    return HoldAllowed(input, pv, load + extra);
  }

  /// <summary>
  /// Where a hold may only keep the floor: the fixed import tariff in force to the horizon's end with the preferred minimum
  /// enforced. At the same price later a hold above the floor only moves when the grid is used — a tie the DP broke by
  /// its state grid (live 2026-11-17 07:30, enforced 20 %: grid_only at 61 %, 58 %, 34 %, 30 %, normal in between). There
  /// a hold is allowed exactly in the quarters where normal would take the battery under the floor
  /// (<see cref="NormalCrossesFloor"/>) — also with weak PV (the 1-% rule of <see cref="HoldAllowed(SimulationInput, int, int)"/>
  /// would leave a grid charge to keep the floor, which the price-block rule then started at once): normal down to the
  /// floor, then held. In normal the inverter runs Self Use down to its own minimum (the absolute one), so the hold is
  /// what keeps the enforced floor.
  /// </summary>
  /// <param name="input">Simulation input.</param>
  /// <param name="slot">Start of the quarter.</param>
  public static bool HoldOnlyAtFloor(SimulationInput input, DateTime slot) =>
    input.EnforcePreferredSoc && input.FixedImportUntilEnd(slot, HorizonEnd(input));

  /// <summary>
  /// Whether a hold (and a charge storing under 1 %) is allowed at an energy: at an enforced minimum normal would cross
  /// always — it is what keeps it; without it the plan's only way was a grid charge, with weak PV under the market tariff
  /// too (review 2026-12-22) —, elsewhere the quarter's rule (<see cref="HoldAllowed(SimulationInput, DateTime)"/>), unless a
  /// hold may only keep the floor (<see cref="HoldOnlyAtFloor"/>). One predicate for the backward pass, the charge-now pick
  /// and the keep-mode hysteresis (review 2026-12-18: written three times).
  /// </summary>
  /// <param name="input">Simulation input.</param>
  /// <param name="slot">Start of the quarter.</param>
  /// <param name="energyWh">Energy, Wh.</param>
  /// <param name="holdAllowed">The quarter's hold rule.</param>
  /// <param name="floorOnly">Holds only at the floor.</param>
  /// <param name="quarterFlows">Normal's whole-quarter flows when the caller has them (<see cref="NormalCrossesFloor"/>).</param>
  internal static bool HoldHere(SimulationInput input, DateTime slot, int energyWh, bool holdAllowed, bool floorOnly,
    (int Charge, int Discharge, int Import, int Export)? quarterFlows = null) =>
    (holdAllowed && !floorOnly) || (input.EnforcePreferredSoc && NormalCrossesFloor(input, slot, energyWh, quarterFlows));

  /// <summary>
  /// Whether normal would be under the effective floor (<see cref="SimulationInput.GetEffectiveMinSoC"/>) at the quarter's
  /// start or end — under it with a PV surplus too: normal is what the floor's penalty counts, and with no hold offered
  /// the plan bought the last percent from the grid while PV was filling it (review 2026-12-22) —
  /// judged on the whole quarter's forecast (<see cref="SimulationInput.QuarterEnergyWh"/>) from the energy given — also
  /// in the running quarter, never on its rest: the minute's replans judged the rest, at :00 the quarter's load crossed
  /// the floor (hold), 6–7 minutes in the rest's didn't (normal), and again every quarter while ~1 % above the floor was
  /// used up in slices (live 2026-11-19 19:28–20:24: 9 switches). Like the hold rule's and the charge rule's (2026-11-08).
  /// </summary>
  /// <param name="input">Simulation input.</param>
  /// <param name="slot">Start of the quarter.</param>
  /// <param name="energyWh">Energy now (the quarter's start, or now in the running quarter), Wh.</param>
  /// <param name="quarterFlows">The whole quarter's flows in normal from <paramref name="energyWh"/> when the caller has
  /// them (a later quarter: its flows are the whole quarter's); null: computed.</param>
  internal static bool NormalCrossesFloor(SimulationInput input, DateTime slot, int energyWh,
    (int Charge, int Discharge, int Import, int Export)? quarterFlows = null)
  {
    var (ch, dis, _, _) = quarterFlows ?? QuarterNormalFlows(input, slot, energyWh);
    return Math.Min(energyWh, input.NextEnergyWh(energyWh, ch, dis)) < input.SocToWh(input.GetEffectiveMinSoC());
  }

  private static (int ch, int dis, int imp, int exp) QuarterNormalFlows(SimulationInput input, DateTime slot, int energyWh)
  {
    var (pv, load, extra) = input.QuarterEnergyWh(slot);
    return Flows(input, InverterModes.normal, false, 0, pv, load + extra, energyWh, 1);
  }

  /// <summary>
  /// Whether a grid charge stores under 1 % SoC per quarter — a hold under another name where holds are ruled out
  /// (2026-11-03). On the running quarter's rest the 1 % shrinks with it: the charge's rate decides, not how many minutes
  /// are left (live 2026-11-08 10:13, 10:44, 12:29, 13:14: a charge to 99 % stopped late in its quarters).
  /// </summary>
  /// <param name="input">Simulation input (capacity, losses).</param>
  /// <param name="chargeWh">The charge into the battery in the slot (or its rest), Wh.</param>
  /// <param name="fraction">Share of the quarter the charge runs (<see cref="SimulationInput.SlotFraction"/>).</param>
  internal static bool StoresUnderOnePercent(SimulationInput input, int chargeWh, double fraction) =>
    input.StoredWh(chargeWh) < input.SocToWh(1) * fraction;

  /// <summary>
  /// The DP's cost of deviating from normal in a quarter, €: <see cref="DpOptions.DeviationEurPerKwh"/> per kWh the
  /// battery doesn't deliver (a hold, a grid charge's hold of the house) or doesn't store (feed-in first's surplus
  /// exported) against normal — the quarter's first action, grid_only where a load never draws the battery (no deviation
  /// then). What a charge stores costs nothing here (<see cref="DpOptions.DeviationEurPerKwh"/>); without that, a
  /// "charge" storing nothing was a hold without the cost. A decision cost like the charge start: it steers the choice,
  /// the plan's cost (<see cref="PlanEvaluation"/>) stays the grid's.
  /// </summary>
  /// <param name="o">Options.</param>
  /// <param name="chargeWh">The action's battery charge, Wh.</param>
  /// <param name="dischargeWh">The action's battery discharge, Wh.</param>
  /// <param name="normal">Normal's flows in the same quarter and state.</param>
  public static float DeviationEur(DpOptions o, int chargeWh, int dischargeWh, (int ch, int dis, int imp, int exp) normal) =>
    (Math.Max(0, normal.dis - dischargeWh) + Math.Max(0, normal.ch - chargeWh)) / 1000f * o.DeviationEurPerKwh;

  /// <summary>The flows of an action, by the simulation's own function.</summary>
  private static (int ch, int dis, int imp, int exp) Flows(SimulationInput input, Action a, int pv, int totalLoad, int wh, double fraction) =>
    Flows(input, a.Mode, a.Bulk, a.TargetSocPct, pv, totalLoad, wh, fraction);

  /// <summary>The flows of a mode in a quarter (<see cref="EnergySimulator.ComputeEnergyFlows"/>) — the DP's and its replays' one source.</summary>
  /// <param name="input">Simulation input (with the DP's losses).</param>
  /// <param name="mode">Inverter mode.</param>
  /// <param name="bulk">A grid charge's path.</param>
  /// <param name="targetSocPct">A grid charge's target, %.</param>
  /// <param name="pv">PV, Wh.</param>
  /// <param name="totalLoad">Load incl. extra loads, Wh.</param>
  /// <param name="wh">Battery energy at the start, Wh.</param>
  /// <param name="fraction">Share of the quarter (<see cref="SimulationInput.SlotFraction"/>).</param>
  internal static (int ch, int dis, int imp, int exp) Flows(SimulationInput input, InverterModes mode, bool bulk, int targetSocPct,
    int pv, int totalLoad, int wh, double fraction) =>
    EnergySimulator.ComputeEnergyFlows(new InverterState(mode) { Bulk = bulk }, pv, totalLoad, wh, input, targetSocPct, fraction);
}
