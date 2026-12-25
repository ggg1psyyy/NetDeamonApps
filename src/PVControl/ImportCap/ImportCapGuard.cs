using System;

namespace NetDeamon.apps.PVControl.ImportCap;

/// <summary>Live inputs of one import cap decision.</summary>
/// <param name="CapW">Highest mean import of a 15-min block, W.</param>
/// <param name="ElapsedSeconds">Seconds of the running quarter that have passed.</param>
/// <param name="ImportedWh">Energy imported in the running quarter so far; null = unknown (not tracked from its start).</param>
/// <param name="GridImportW">Grid import now, W ≥ 0.</param>
/// <param name="HouseLoadW">House load now, W — everything except the battery, extra loads included.</param>
/// <param name="PvW">PV power now, W.</param>
/// <param name="ExtraLoadsW">Measured power of the extra loads now (EV), W — also one that runs outside PVControl's switch.</param>
/// <param name="ExtraLoadsOn">Extra loads asked to run (charge_now), whether or not they draw yet.</param>
/// <param name="ExtraLoadsNominalW">Their usual power, W (to decide a resume).</param>
/// <param name="ExtraLoadsStartingW">Usual power of the asked loads still starting up (<see cref="ImportCapGuard.IsStartingUp"/>), W:
/// counted before they draw. Any other asked load counts what it measures — a full car on charge_now reserves nothing.</param>
/// <param name="ExtraLoadsPaused">The guard paused them last cycle.</param>
/// <param name="MaxChargeA">Hardware charge current limit, A.</param>
/// <param name="VoltageV">Battery voltage, V (W per A).</param>
/// <param name="ReactionSeconds">How long a requested change takes to show at the meter, s.</param>
/// <param name="Now">Now (how long the room for a resume has lasted).</param>
/// <param name="Memory">What the last decision left (<see cref="GuardDecision.Memory"/>).</param>
public readonly record struct GuardInput(
  int CapW, double ElapsedSeconds, double? ImportedWh, int GridImportW, int HouseLoadW, int PvW,
  int ExtraLoadsW, bool ExtraLoadsOn, int ExtraLoadsNominalW, bool ExtraLoadsPaused,
  double MaxChargeA, int VoltageV, int ReactionSeconds, int ExtraLoadsStartingW = 0, DateTime Now = default, GuardMemory Memory = default);

/// <summary>What the guard carries from one cycle to the next.</summary>
/// <param name="Base1">The house's net draw without the extra loads as measured last cycle, W; null = none yet.</param>
/// <param name="Base2">The same, the cycle before.</param>
/// <param name="PeakDrawW">The most the extra loads drew since they were asked to run, W.</param>
/// <param name="RoomSince">Since when there has been room to resume the paused loads without a break; null = none.</param>
public readonly record struct GuardMemory(int? Base1 = null, int? Base2 = null, int PeakDrawW = 0, DateTime? RoomSince = null);

/// <summary>Result of <see cref="ImportCapGuard.Decide"/>.</summary>
/// <param name="ChargeLimitA">Battery charge current limit, A.</param>
/// <param name="PauseExtraLoads">Pause the extra loads (the battery alone can't keep the cap).</param>
/// <param name="HeadroomW">Import left for a new load (e.g. a warm-water heating) with the battery yielding, W.</param>
/// <param name="AllowedW">Mean import allowed for the rest of the quarter after the reaction time, W.</param>
/// <param name="ProjectedKw">The quarter's mean import if the current power continues, kW.</param>
/// <param name="Reason">Explanation for the sensor.</param>
/// <param name="RoomA">Battery charge current the cap leaves, A — not clamped to the hardware maximum, so a raise can
/// see how much headroom there is (<see cref="ImportCapGuard.NextLimit"/>).</param>
/// <param name="ShaveLimitW">Mean import the rest of the quarter may still have, W, for the battery's shaving: the unused
/// budget spread over the time left after the battery's short reaction — above the cap while the quarter so far stayed
/// under it, so a short spike costs no battery energy (<see cref="AllowedW"/> stays the cap at most).</param>
/// <param name="ShaveNeedW">Battery discharge that keeps the quarter at <see cref="ShaveLimitW"/>, W: the grid's net demand
/// without the battery (house load less PV — an extra load still drawing while its pause goes through included) above it.</param>
/// <param name="NetDemandW">That net demand, W (house load less PV).</param>
/// <param name="Memory">For the next cycle's decision.</param>
public readonly record struct GuardDecision(double ChargeLimitA, bool PauseExtraLoads, int HeadroomW, int AllowedW, double ProjectedKw, string Reason,
  double RoomA = double.MaxValue, int ShaveLimitW = int.MaxValue, int ShaveNeedW = 0, int NetDemandW = 0, GuardMemory Memory = default);

/// <summary>
/// Keeps the mean grid import of every 15-min block under the cap: throttles the battery's grid
/// charging first, then pauses the extra loads. Nothing reacts instantly (automation delays, ramps),
/// so the current power counts as continuing for the reaction time; a limit set late in a quarter
/// takes effect in the next one, which starts with the full cap.
/// </summary>
public static class ImportCapGuard
{
  /// <summary>Length of a block, s.</summary>
  const double QuarterSeconds = TimeRange.SlotMinutes * 60;

  /// <summary>Margin before a paused extra load resumes, W (no flapping at the edge).</summary>
  public const int ResumeMarginW = 500;

  /// <summary>How long the room for a paused extra load must have lasted before it resumes: every resume starts the car over its
  /// cloud, which needs minutes to report it — an oven's thermostat must not switch the car.</summary>
  public static readonly TimeSpan ResumeAfter = TimeSpan.FromMinutes(3);

  /// <summary>
  /// The house's net draw without the extra loads from the last three cycles, W: the middle one. The house load and a
  /// load's own meter are two devices, the meter 2–10 s behind (56 switches, 2026-12-25): a cycle in between sees the
  /// house already without the car and the car still drawing (−10 kW), or the car's start as the house's. That is one
  /// cycle at most, and the middle value leaves it out. With two values the higher one (less room).
  /// </summary>
  /// <param name="now">This cycle's, W.</param>
  /// <param name="last">The last cycle's; null = none.</param>
  /// <param name="before">The one before; null = none.</param>
  public static int SettledBaseW(int now, int? last, int? before) =>
    last is not { } a ? now
    : before is not { } b ? Math.Max(now, a)
    : Math.Max(Math.Min(now, a), Math.Min(Math.Max(now, a), b));

  /// <summary>More than this mean import is impossible for a house connection, W: a counter reading above it is wrong
  /// (e.g. a unit error), and the quarter is estimated from the power instead.</summary>
  public const int MaxPlausibleW = 45_000;

  /// <summary>How long an asked load counts its usual power before it draws (the HA side waits 90 s for the car).</summary>
  public static readonly TimeSpan StartUp = TimeSpan.FromMinutes(3);

  /// <summary>
  /// An asked load that may still start drawing: its session began less than <see cref="StartUp"/> ago and it doesn't draw
  /// yet. Only such a load reserves its usual power; later, one that doesn't draw (a full car, nothing plugged in) reserves
  /// nothing — live 2026-12-09: the EV on charge_now at 99 %, counted at its 6.9 kW, left a force charge 1.6 kW.
  /// </summary>
  /// <param name="now">Now.</param>
  /// <param name="sessionStart">When the load was switched on (or resumed after a pause); null = off.</param>
  /// <param name="drawing">It draws power.</param>
  public static bool IsStartingUp(DateTime now, DateTime? sessionStart, bool drawing) =>
    !drawing && sessionStart is { } s && now - s < StartUp;

  /// <summary>
  /// What a starting load reserves: its usual power less what it already draws. The house load shows the draw at once,
  /// the load's own 2-min average only later — reserving the whole usual power on top would count the ramp twice.
  /// </summary>
  /// <param name="usualW">Its usual power, W.</param>
  /// <param name="liveW">Its reading now, W.</param>
  public static int StartingReserveW(int usualW, int liveW) => Math.Max(0, usualW - Math.Max(0, liveW));

  /// <summary>How long a battery setpoint takes to act, s: one 15-s cycle plus HA's apply — also on the loop path, whose
  /// limit is parked far above the load until a cycle sees it come near (<see cref="NextImportLimitW"/>). Much shorter than
  /// <see cref="GuardInput.ReactionSeconds"/>, which covers the EV.</summary>
  public const int ShaveReactionSeconds = 30;

  /// <summary>Highest import limit handed to the inverter, W (its number's range; early in a quiet quarter the spread
  /// budget is far above anything the house draws).</summary>
  public const int MaxShaveLimitW = 30_000;

  /// <summary>A shave setpoint is only lowered by at least this, W (each change of a direct command is a block write).</summary>
  public const int ShaveLowerStepW = 300;

  /// <summary>The import limit handed to the inverter changes by at least this, W.</summary>
  public const int ImportLimitStepW = 200;

  /// <summary>The loops' import limit follows the budget only while the net demand is within this of it, W; otherwise it
  /// stays parked at <see cref="MaxShaveLimitW"/> (no writes while nothing is near — it moved every 10–20 s in a quiet quarter).</summary>
  public const int ImportLimitNearW = 2000;

  /// <summary>Extra distance before a followed limit is parked again, W (no flapping at the edge).</summary>
  public const int ImportLimitParkHysteresisW = 1000;

  /// <summary>Remaining time after the reaction below which a change only matters for the next quarter, s.</summary>
  public const double MinEffectSeconds = 30;

  /// <summary>The live readings the decision needs that are missing (unavailable), named; null = all there.</summary>
  /// <param name="readings">(name, W or null).</param>
  public static string? MissingReadings(params (string Name, int? W)[] readings)
  {
    var missing = System.Linq.Enumerable.ToList(System.Linq.Enumerable.Select(
      System.Linq.Enumerable.Where(readings, r => r.W is null), r => r.Name));
    return missing.Count == 0 ? null : string.Join(", ", missing);
  }

  /// <summary>How long a live reading (grid, house load, PV) is bridged with its last good value: dropouts were up to 72 s
  /// (14 days to 2026-12-18: 16 each, mostly 1–20 s); longer, the guard is blind (<see cref="Blind"/>).</summary>
  public static readonly TimeSpan ReadingHold = TimeSpan.FromMinutes(2);

  /// <summary>
  /// The decision while a reading it needs is missing longer than <see cref="ReadingHold"/>: the extra loads paused
  /// (they're what the cap can switch), the battery's charge limit as last decided, no shave (no discharge and no low
  /// import limit from an old picture: no shave either way: where shaving is
  /// allowed <see cref="NextImportLimitW"/> parks the inverter's import limit at <see cref="MaxShaveLimitW"/> for this
  /// decision's limit, where it isn't at the cap). Read as 0 W, a missing house load or grid
  /// reading gave the battery the most room and never paused the EV — exactly when the guard couldn't see (review
  /// 2026-12-18).
  /// </summary>
  /// <param name="last">The last decision (default: none yet).</param>
  /// <param name="missing">What is missing (<see cref="MissingReadings"/>).</param>
  /// <param name="maxA">The battery's highest charge current (no decision yet: no limit).</param>
  public static GuardDecision Blind(GuardDecision last, string missing, double maxA)
  {
    string reason = $"{missing} unavailable — extra loads paused";
    return last.Reason is null
      ? Unlimited(maxA, reason, pause: true)
      : last with { PauseExtraLoads = true, Reason = reason, ShaveNeedW = 0, ShaveLimitW = int.MaxValue, NetDemandW = 0,
          Memory = last.Memory with { RoomSince = null } };   // no shave from an old picture, no room seen
  }

  /// <summary>A decision without a limit: the battery's highest current, no headroom bound, no shaving (the cap off, no
  /// counter, blind before any decision).</summary>
  /// <param name="maxA">The battery's highest charge current.</param>
  /// <param name="reason">Why.</param>
  /// <param name="pause">Whether the extra loads pause.</param>
  public static GuardDecision Unlimited(double maxA, string reason, bool pause = false) =>
    new(maxA, pause, int.MaxValue, int.MaxValue, 0, reason);

  /// <summary>The decision of this cycle.</summary>
  /// <param name="g">Live inputs.</param>
  /// <returns>Charge limit, pause, headroom and reason.</returns>
  public static GuardDecision Decide(GuardInput g)
  {
    double remaining = Math.Max(0, QuarterSeconds - g.ElapsedSeconds);
    double estimate = Energy.Wh(g.GridImportW, TimeSpan.FromSeconds(g.ElapsedSeconds));
    bool plausible = g.ImportedWh is { } measured && measured <= Energy.Wh(MaxPlausibleW, TimeSpan.FromSeconds(g.ElapsedSeconds + 60));
    double imported = plausible ? g.ImportedWh!.Value : estimate;
    double projectedKw = Energy.SlotW(imported + Energy.Wh(g.GridImportW, TimeSpan.FromSeconds(remaining))) / 1000;

    // The quarter's import still allowed once a change takes effect after the reaction time, Wh — one budget for the
    // charge limit (the inverter's reaction) and the shaving (the battery's).
    double BudgetWh(double reactionSeconds) =>
      Energy.Wh(g.CapW, TimeSpan.FromMinutes(TimeRange.SlotMinutes)) - imported - Energy.Wh(g.GridImportW, TimeSpan.FromSeconds(reactionSeconds));

    // Mean import allowed once a change takes effect.
    double reaction = Math.Min(g.ReactionSeconds, remaining);
    double effective = remaining - reaction;
    double budgetWh = BudgetWh(reaction);
    double allowedW = effective >= MinEffectSeconds ? Math.Min(g.CapW, budgetWh * 3600 / effective) : g.CapW;

    // What the battery may take: the cap less the net demand — the house and the extra loads as they draw (asked or not:
    // the charger switched on outside PVControl is import all the same). One asked that is still starting up counts its
    // usual power on top of the house until it draws; the demand is never less than what is measured.
    int netDemandW = g.HouseLoadW - g.PvW;
    int measuredBaseW = netDemandW - g.ExtraLoadsW;
    int baseW = SettledBaseW(measuredBaseW, g.Memory.Base1, g.Memory.Base2);
    bool starting = g.ExtraLoadsOn && !g.ExtraLoadsPaused && g.ExtraLoadsStartingW > 0;
    int demandW = starting ? Math.Max(netDemandW, baseW + g.ExtraLoadsW + g.ExtraLoadsStartingW) : netDemandW;
    double batteryW = allowedW - demandW;
    // Battery power → charge current, 0.1 A steps rounded down; the room unclamped, the limit within the hardware maximum.
    double RoomFor(double w) => Math.Max(0, Math.Floor(w / Math.Max(1, g.VoltageV) * 10) / 10);
    double roomA = RoomFor(batteryW);

    // A resume needs room for what the loads take: their usual power, or what they drew this time if that was more (the wall
    // box set from 10 to 16 A: 10.5 kW drawn, 6 kW learned — resumed every 15 s, live 2026-12-25), with a margin, for a while.
    int peakDrawW = g.ExtraLoadsOn ? Math.Max(g.Memory.PeakDrawW, g.ExtraLoadsW) : 0;
    int resumeNeedW = Math.Max(g.ExtraLoadsNominalW, peakDrawW) + ResumeMarginW;
    DateTime? roomSince = g.ExtraLoadsOn && g.ExtraLoadsPaused && allowedW - baseW >= resumeNeedW ? g.Memory.RoomSince ?? g.Now : null;
    bool pause = g.ExtraLoadsOn && (g.ExtraLoadsPaused
      ? roomSince is not { } since || g.Now - since < ResumeAfter
      : batteryW < 0);                                            // battery at 0 A and still over
    if (pause) roomA = RoomFor(allowedW - baseW);
    double limitA = Math.Min(roomA, g.MaxChargeA);

    int headroom = (int)(Math.Min(allowedW, g.CapW) - (pause ? baseW : demandW));

    // The battery's shaving works on the unused budget, not the cap: it reacts within a cycle, so only what the quarter's
    // mean really needs is discharged. At the end of the quarter the next one starts with the full cap.
    double shaveReaction = Math.Min(ShaveReactionSeconds, remaining);
    double shaveEffective = remaining - shaveReaction;
    double shaveBudgetWh = BudgetWh(shaveReaction);
    int shaveLimitW = shaveEffective >= MinEffectSeconds
      ? (int)Math.Clamp(shaveBudgetWh * 3600 / shaveEffective, 0, MaxShaveLimitW)
      : g.CapW;
    int shaveNeedW = Math.Max(0, netDemandW - shaveLimitW);
    string reason = pause ? $"extra loads paused: {allowedW / 1000:F1} kW allowed, house {baseW / 1000.0:F1} kW, {resumeNeedW / 1000.0:F1} kW needed to resume"
      : limitA < g.MaxChargeA ? $"charge limited to {limitA:F1} A: {allowedW / 1000:F1} kW allowed for the rest of the quarter"
      : "no limit needed";
    if (g.ImportedWh is not null && !plausible) reason += $" (counter implausible: {g.ImportedWh / 1000:F1} kWh, estimated)";
    return new GuardDecision(limitA, pause, headroom, (int)allowedW, Math.Round(projectedKw, 2), reason, roomA, shaveLimitW, shaveNeedW, netDemandW,
      new GuardMemory(measuredBaseW, g.Memory.Base1, peakDrawW, pause ? roomSince : null));
  }

  /// <summary>
  /// The battery's shave setpoint, W, in 100-W steps: raised at once to what's needed (the cap wins), lowered only by
  /// <see cref="ShaveLowerStepW"/> or to 0 — every change of a direct command rewrites the inverter's mode-8 block.
  /// </summary>
  /// <param name="previousW">Setpoint of the last cycle, W.</param>
  /// <param name="needW">What the quarter needs now (<see cref="GuardDecision.ShaveNeedW"/>), W.</param>
  /// <param name="allowed">Shaving allowed (enabled, the SoC above the floor).</param>
  public static int NextShaveW(int previousW, int needW, bool allowed)
  {
    if (!allowed || needW <= 0) return 0;
    int target = (needW + 99) / 100 * 100;
    return target > previousW || target <= previousW - ShaveLowerStepW ? target : previousW;
  }

  /// <summary>
  /// The battery may shave: the SoC above the floor — starting only 2 % above it, so a battery at the floor doesn't start
  /// and stop with every percent.
  /// </summary>
  /// <param name="socPct">SoC now, %.</param>
  /// <param name="floorPct">The absolute minimum (the cap matters more than the preferred minimum), %.</param>
  /// <param name="shaving">It shaves already.</param>
  public static bool ShaveAboveFloor(double socPct, double floorPct, bool shaving) => socPct > floorPct + (shaving ? 0 : 1);

  /// <summary>
  /// The import limit handed to the inverter's loops (they discharge the battery above it), W. Only written when it matters:
  /// while the net demand is within <see cref="ImportLimitNearW"/> of the spread budget the limit follows the budget (rounded
  /// down to 100 W, a change of less than <see cref="ImportLimitStepW"/> keeps the last one); otherwise it is parked at
  /// <see cref="MaxShaveLimitW"/>, parked again only <see cref="ImportLimitParkHysteresisW"/> further away. A jump from far
  /// below is seen in the next cycle — within the battery's reaction time the budget already allows for. Without shaving:
  /// the cap, as the loop always had.
  /// </summary>
  /// <param name="previousW">Limit published last; null = none yet.</param>
  /// <param name="shaveLimitW">The spread budget (<see cref="GuardDecision.ShaveLimitW"/>), W.</param>
  /// <param name="netDemandW">House load less PV now (<see cref="GuardDecision.NetDemandW"/>), W.</param>
  /// <param name="capW">The cap, W.</param>
  /// <param name="shaving">Shaving allowed (enabled, the SoC above the floor).</param>
  public static int NextImportLimitW(int? previousW, int shaveLimitW, int netDemandW, int capW, bool shaving)
  {
    if (!shaving) return capW;
    int budget = Math.Min(shaveLimitW, MaxShaveLimitW) / 100 * 100;
    bool following = previousW is { } prev && prev < MaxShaveLimitW;
    bool near = netDemandW >= budget - ImportLimitNearW - (following ? ImportLimitParkHysteresisW : 0);
    int target = near ? budget : MaxShaveLimitW;
    return previousW is { } p && near && following && Math.Abs(target - p) < ImportLimitStepW ? p : target;
  }

  /// <summary>
  /// Charge current the plan's room leaves a grid charge from its start (<see cref="Simulator.SimulationResult.GridChargeRoomW"/>),
  /// less <see cref="ResumeMarginW"/>: the plan is optimistic — the "30 A" setting drew 7.52 kW, not 30 × 245 V = 7.35 kW,
  /// and the live house load runs above its hourly-average forecast. Without it the 2026-10-29 night charge
  /// (9800 − house 450 − EV 1930 W = 30.3 A) would have started at 30 A and still been cut a moment later.
  /// </summary>
  /// <param name="roomW">Battery power the plan's cap leaves, W.</param>
  /// <param name="voltageV">Battery voltage, V.</param>
  /// <returns>A, ≥ 0.</returns>
  public static double PlanRoomA(int roomW, int voltageV) => Math.Max(0, roomW - ResumeMarginW) / (double)Math.Max(1, voltageV);

  /// <summary>Smallest raise of the published limit below the maximum, A (a lower limit follows in whole amps).</summary>
  public const double RaiseStepA = 2;

  /// <summary>Margin a free raise keeps below the room, A: a room hovering at a whole amp (2026-11-09 23:43–23:45: 28.0 A,
  /// 27 → 28 → 27 → 28 → 27 A) raised to it and was cut again within a minute, every quarter.</summary>
  public const double FreeRaiseMarginA = 0.5;

  /// <summary>
  /// The charge current to publish, in whole amps: each change is an EEPROM write on the inverter (the
  /// SolaX charge current register a bulk charge runs at), so it is lowered at once, by whole amps, as far
  /// as the room needs — the cap is the cap — but raised only with twice the headroom: from L to R only
  /// while the room is at least R + (R − L), at least by <see cref="RaiseStepA"/> or straight to the maximum.
  /// A load that brought the import near the cap (the EV) usually keeps running, and a raise into the same
  /// edge was lowered again a moment later. Once per quarter (<paramref name="freeRaise"/>) a raise goes straight
  /// to the whole amps of the room less <see cref="FreeRaiseMarginA"/>, without that headroom: a long charge next to a load that stays (2026-11-09 23:01: cut
  /// to 25 A, the plan's room 27.9 A with the EV running until 01:42 — never twice covered) follows its room quarter by
  /// quarter, for at most one raise (and a cut) per quarter. No grid charging: the maximum (the battery then only
  /// charges from PV surplus, which never imports).
  /// </summary>
  /// <param name="previousA">Limit published last, A; null = none yet.</param>
  /// <param name="roomA">Charge current the cap leaves (<see cref="GuardDecision.RoomA"/>, or the plan's room if lower), A.</param>
  /// <param name="maxA">Hardware maximum, A.</param>
  /// <param name="gridCharging">The battery charges from the grid (force_charge, force_charge_grid_only).</param>
  /// <param name="freeRaise">No raise yet in this quarter: a raise needs no headroom beyond the room.</param>
  /// <returns>The limit, A.</returns>
  public static double NextLimit(double? previousA, double roomA, double maxA, bool gridCharging, bool freeRaise = false)
  {
    if (!gridCharging) return maxA;
    double level = Math.Clamp(Math.Floor(roomA), 0, maxA);
    if (previousA is not { } p || level < p) return level;
    if (freeRaise) return Math.Max(p, Math.Clamp(Math.Floor(roomA - FreeRaiseMarginA), 0, maxA));
    double raise = Math.Min(maxA, Math.Floor((roomA + p) / 2));    // the highest R with room ≥ R + (R − p)
    return raise >= maxA || raise >= p + RaiseStepA ? raise : p;
  }
}
