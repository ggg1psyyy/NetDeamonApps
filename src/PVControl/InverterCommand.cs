using System;
using System.Collections.Generic;
using System.Linq;
using NetDeamon.apps.PVControl.Simulator;

namespace NetDeamon.apps.PVControl;

/// <summary>
/// What PVControl asks the inverter to do, versioned: the HA script that applies it stores the
/// <see cref="Seq"/> it applied, and the reconciler automation compares desired, applied and the
/// inverter's actual state. Manufacturer-independent — the register writes live in HA.
/// </summary>
/// <param name="Mode">Inverter mode.</param>
/// <param name="BatteryPowerW">Battery power, W: positive charges, negative discharges, 0 holds (or the inverter's own control in normal).</param>
/// <param name="Bulk">A large grid charge at full power (HA may use a faster path than for small top-ups).</param>
/// <param name="Seq">Version; increases with every change of mode, current, <see cref="Bulk"/> or the two flags.</param>
/// <param name="CurrentA">Battery current the power was made from, A (0 when the battery is held or on its own).</param>
/// <param name="ChargeEnabled">The battery may charge from PV (normal mode; off: feed-in instead, room for later).</param>
/// <param name="ExportAllowed">PV may be exported (off at a negative export price: PV into the battery, then curtailed).</param>
/// <param name="ShaveW">Battery discharge the import cap asks of a direct (fixed-power) command, W, already in
/// <see cref="BatteryPowerW"/> (<see cref="ShavesDirect"/>); 0 otherwise.</param>
public readonly record struct InverterCommand(InverterModes Mode, int BatteryPowerW, bool Bulk, int Seq, double CurrentA = 0,
  bool ChargeEnabled = true, bool ExportAllowed = true, int ShaveW = 0)
{
  /// <summary>Currents closer than this are the same command, A (the cap's limit moves in whole amps).</summary>
  public const double SameCurrentA = 0.5;

  /// <summary>
  /// The command of this cycle: the previous one if mode, bulk, current and the flags are unchanged, else a new
  /// version with the power from the current at the battery voltage now. The voltage is measured and
  /// steps by 5 V with the SoC; it only goes into a command that changes anyway, so a running charge
  /// isn't re-applied with every step.
  /// </summary>
  /// <param name="previous">Command published last; null = none yet.</param>
  /// <param name="mode">Mode now.</param>
  /// <param name="currentA">Battery current the mode runs at, A: the cap's limit or the hardware maximum (<see cref="PowerFor"/>).</param>
  /// <param name="bulk">Bulk charge now.</param>
  /// <param name="voltageV">Battery voltage now, V.</param>
  /// <param name="restoredSeq">Last version before a restart (continues counting from it).</param>
  /// <param name="chargeEnabled">The battery may charge from PV.</param>
  /// <param name="exportAllowed">PV may be exported.</param>
  /// <param name="shaveW">Battery discharge the import cap asks for, W (<see cref="ImportCap.ImportCapGuard.NextShaveW"/>); only a
  /// direct command carries it (<see cref="ShavesDirect"/>) instead of its charge — the loops shave by the import limit themselves.</param>
  /// <returns>The command.</returns>
  public static InverterCommand Next(InverterCommand? previous, InverterModes mode, double currentA, bool bulk, int voltageV, int restoredSeq = 0,
    bool chargeEnabled = true, bool exportAllowed = true, int shaveW = 0)
  {
    int powerW = PowerFor(mode, currentA, voltageV);
    if (powerW == 0) currentA = 0;
    if (!ShavesDirect(mode, bulk, exportAllowed)) shaveW = 0;
    // A shave replaces the charge: while the EV's pause goes through, the guard's room no longer counts it and a charge
    // could still run at full current (live 2026-12-09 11:34: 30 A with the EV paused).
    if (shaveW > 0) (powerW, currentA) = (-shaveW, 0);
    if (previous is { } p && p.Mode == mode && p.Bulk == bulk && Math.Abs(p.CurrentA - currentA) < SameCurrentA
        && p.ChargeEnabled == chargeEnabled && p.ExportAllowed == exportAllowed && p.ShaveW == shaveW) return p;
    return new InverterCommand(mode, powerW, bulk, (previous?.Seq ?? restoredSeq) + 1, currentA, chargeEnabled, exportAllowed, shaveW);
  }

  /// <summary>
  /// The command runs at a fixed battery power (VPP mode 8 direct, the same mapping as HA's ApplyMode) that PVControl turns
  /// into a discharge when the import cap needs the battery: a grid charge (not bulk) and grid_only without export. Not
  /// bulk (Manual Mode — leaving it is an EEPROM write), not force_discharge (discharging anyway), not the loops (grid_only
  /// with export, normal/feedin_priority with a flag off: the inverter shaves above the import limit itself) and not
  /// normal (Self Use covers the house from the battery anyway).
  /// </summary>
  /// <param name="mode">Inverter mode.</param>
  /// <param name="bulk">Bulk charge.</param>
  /// <param name="exportAllowed">PV may be exported.</param>
  public static bool ShavesDirect(InverterModes mode, bool bulk, bool exportAllowed) =>
    mode is InverterModes.force_charge_grid_only || (mode == InverterModes.force_charge && !bulk)
    || (mode == InverterModes.grid_only && !exportAllowed);

  /// <summary>The command as published before a restart (the sensor's state and attributes), so an unchanged
  /// command keeps its version instead of a new one per restart.</summary>
  /// <param name="mode">The sensor's state.</param>
  /// <param name="batteryPowerW">Attribute battery_power_w.</param>
  /// <param name="bulk">Attribute bulk.</param>
  /// <param name="seq">Attribute seq.</param>
  /// <param name="voltageV">Battery voltage now, V (the current behind the power).</param>
  /// <param name="shaveW">Attribute shave_w (in the power; not part of the current); 0 = none.</param>
  /// <returns>The command; null if anything is missing or unparsable.</returns>
  public static InverterCommand? FromPublished(string? mode, int? batteryPowerW, bool? bulk, int? seq, int voltageV, int shaveW = 0) =>
    Enum.TryParse(mode, out InverterModes m) && batteryPowerW is { } p && bulk is { } b && seq is { } s
      ? new InverterCommand(m, p, b, s, voltageV > 0 ? Math.Abs(p + shaveW) / (double)voltageV : 0, ShaveW: shaveW)
      : null;

  /// <summary>
  /// The plan's own state from the published mode sensor: its <c>plan_mode</c>/<c>plan_reason</c> attributes (the plan's
  /// mode before the live rules), else — published before them — the state and <c>charge_Reason</c>. A live substitute
  /// (the floor hold, the grid load's release, no prices, a minimum run) was restored as the plan's mode after a restart
  /// (review 2026-12-18).
  /// </summary>
  /// <param name="planMode">Attribute plan_mode (null: not published).</param>
  /// <param name="planReason">Attribute plan_reason.</param>
  /// <param name="state">The sensor's state.</param>
  /// <param name="reason">Attribute charge_Reason.</param>
  /// <param name="bulk">The command's bulk flag.</param>
  /// <param name="chargeEnabled">Attribute charge_enabled.</param>
  /// <param name="exportAllowed">Attribute export_allowed.</param>
  public static InverterState? PlanStateFromPublished(string? planMode, string? planReason, string? state, string? reason, bool bulk,
    bool chargeEnabled, bool exportAllowed) =>
    planMode is not null
      ? RunningStateFromPublished(planMode, planReason, bulk, chargeEnabled, exportAllowed)
      : RunningStateFromPublished(state, reason, bulk, chargeEnabled, exportAllowed);

  /// <summary>
  /// The plan's own running state as published before a restart (sensor.pv_control_mode: its state, charge_Reason,
  /// bulk and the flags), for the planners to continue from: without it both started from "normal" — the first DP plan
  /// saw no charge running and chose the path anew (live 2026-11-09 23:27: a bulk charge at 25 A went on as VPP at
  /// 3.9 kW). Null where the published mode wasn't the plan's own — the user override (UserMode), the inverter bug-fix
  /// kick (BugFixMode) — or can't be read: the planners then start as before.
  /// </summary>
  /// <param name="mode">The sensor's state.</param>
  /// <param name="reason">Attribute charge_Reason; null or unknown = none.</param>
  /// <param name="bulk">Attribute bulk (only a force_charge has a path).</param>
  /// <param name="chargeEnabled">Attribute charge_enabled.</param>
  /// <param name="exportAllowed">Attribute export_allowed.</param>
  /// <returns>The state; null if it isn't the plan's.</returns>
  public static InverterState? RunningStateFromPublished(string? mode, string? reason, bool bulk, bool chargeEnabled, bool exportAllowed)
  {
    if (!Enum.TryParse(mode, out InverterModes m) || m == InverterModes.automatic) return null;
    var r = Enum.TryParse(reason, out ForceChargeReasons parsed) ? parsed : ForceChargeReasons.None;
    if (r is ForceChargeReasons.UserMode or ForceChargeReasons.BugFixMode) return null;
    return new InverterState(m, r, chargeEnabled, exportAllowed) { Bulk = bulk && m == InverterModes.force_charge };
  }

  /// <summary>Battery power of a mode: charging at the current, discharging at it, otherwise 0.</summary>
  /// <param name="mode">Inverter mode.</param>
  /// <param name="currentA">Battery current, A: the cap's limit or the hardware maximum.</param>
  /// <param name="voltageV">Battery voltage, V.</param>
  /// <returns>W: positive charges, negative discharges.</returns>
  public static int PowerFor(InverterModes mode, double currentA, int voltageV) => mode switch
  {
    InverterModes.force_charge or InverterModes.force_charge_grid_only => (int)Math.Round(currentA * voltageV),
    InverterModes.force_discharge => -(int)Math.Round(currentA * voltageV),
    _ => 0,
  };

  /// <summary>The grid charge the plan runs now, else the next one: contiguous force_charge (or force_charge_grid_only)
  /// slots from the running slot on — its energy, the SoC it reaches and its end.</summary>
  /// <param name="timeline">The plan's slots in time order.</param>
  /// <param name="now">Current time.</param>
  /// <param name="capacityWh">Battery capacity, Wh (the SoC after a charge that ends with the plan).</param>
  /// <returns>The charge; null if none is planned.</returns>
  public static PlannedCharge? NextCharge(IReadOnlyList<SimulationSlot> timeline, DateTime now, int capacityWh)
  {
    var rest = timeline.SkipWhile(s => s.Time.AddMinutes(TimeRange.SlotMinutes) <= now).ToList();
    int first = rest.FindIndex(s => s.State.Mode is InverterModes.force_charge or InverterModes.force_charge_grid_only);
    if (first < 0) return null;
    int end = first;
    while (end < rest.Count && rest[end].State.Mode == rest[first].State.Mode) end++;
    var last = rest[end - 1];
    int targetSoc = end < rest.Count
      ? rest[end].SoC                                                     // SoC at the start of the slot after the charge
      : Math.Min(100, Soc.FromWh(Soc.ToWh(last.SoC, capacityWh) + last.BatteryChargeWh - last.BatteryDischargeWh, capacityWh));
    return new PlannedCharge(rest.Skip(first).Take(end - first).Sum(s => s.BatteryChargeWh), targetSoc,
      rest[first].Time, last.Time.AddMinutes(TimeRange.SlotMinutes), rest[first].State.ModeReason);
  }

  /// <summary>
  /// Whether a grid charge runs on the full-power (bulk) path: as the plan chose it
  /// (<see cref="EnergySimulator.ChargesBulk"/>), always for a force_charge the user forces (the plan
  /// doesn't know about the override). The import cap doesn't change the path: a bulk charge follows it
  /// with its charge current (<see cref="CurrentA"/>) — switching to the remote-controlled path for a cut
  /// of 0.1 A dropped the charge from 7.5 to 4.9 kW, which cleared the cut, and back (live 2026-10-29
  /// 02:15–02:42: 32 path changes, each a work-mode EEPROM write).
  /// </summary>
  /// <param name="mode">Mode now.</param>
  /// <param name="planBulk">Bulk in the plan's running slot.</param>
  /// <param name="forced">The user forces force_charge (mode override).</param>
  /// <param name="shaving">The import cap needs the battery to discharge (<see cref="ShaveW"/>): a bulk charge doesn't start
  /// then — Manual Mode can't discharge, the VPP path can (a refill below the preferred minimum after a shave).</param>
  /// <param name="runningBulk">A bulk charge runs already: it stays (leaving Manual Mode is an EEPROM write; the cap has
  /// throttled its current to 0 A).</param>
  /// <returns>True: bulk.</returns>
  public static bool BulkFor(InverterModes mode, bool planBulk, bool forced, bool shaving = false, bool runningBulk = false) =>
    mode == InverterModes.force_charge && (forced || planBulk) && (!shaving || runningBulk);

  /// <summary>Change of the planned charge's target SoC that's shown at once, % (<see cref="SteadyTarget"/>).</summary>
  public const int TargetStepPct = 2;

  /// <summary>
  /// The target SoC to show for the planned charge: the plan recomputes it every 15 s from live values (SoC,
  /// load average, PV correction, the forecast margin's 2-h steps), so it jittered 56–59 % between cycles
  /// (live 2026-10-28) while the charge itself has a 2 % band. Shown anew only when it moved by
  /// <see cref="TargetStepPct"/> or more, or belongs to another charge (the shown one has ended).
  /// </summary>
  /// <param name="shown">Target shown so far and the end of its charge; null = none.</param>
  /// <param name="charge">The plan's charge now; null = none planned.</param>
  /// <param name="now">Current time.</param>
  /// <returns>The target to show and its charge's end; null without a planned charge.</returns>
  public static (int TargetSocPercent, DateTime End)? SteadyTarget((int TargetSocPercent, DateTime End)? shown, PlannedCharge? charge, DateTime now)
  {
    if (charge is not { } c) return null;
    if (shown is { } s && now < s.End && Math.Abs(c.TargetSocPercent - s.TargetSocPercent) < TargetStepPct)
      return (s.TargetSocPercent, c.End);
    return (c.TargetSocPercent, c.End);
  }

  /// <summary>Shortest run of a grid charge once started.</summary>
  public static readonly TimeSpan MinChargeRun = TimeSpan.FromMinutes(1);

  /// <summary>
  /// Keeps a grid charge running for <see cref="MinChargeRun"/> after it started, unless the user
  /// changes the mode (override): a plan that flips back a moment later shouldn't stop it.
  /// </summary>
  /// <param name="proposed">Mode the plan proposes now.</param>
  /// <param name="running">Mode published last.</param>
  /// <param name="runningSince">When <paramref name="running"/> started.</param>
  /// <param name="now">Current time.</param>
  /// <returns>The mode to publish.</returns>
  public static InverterState HoldMinimumRun(InverterState proposed, InverterState running, DateTime runningSince, DateTime now) =>
    running.Mode is InverterModes.force_charge or InverterModes.force_charge_grid_only
    && proposed.Mode != running.Mode
    && proposed.ModeReason != ForceChargeReasons.UserMode && running.ModeReason != ForceChargeReasons.UserMode
    && now - runningSince < MinChargeRun
      ? running
      : proposed;
}

/// <summary>A grid charge in the plan (<see cref="InverterCommand.NextCharge"/>).</summary>
/// <param name="EnergyWh">Energy into the battery, Wh.</param>
/// <param name="TargetSocPercent">SoC at its end, %.</param>
/// <param name="Start">Start of its first slot.</param>
/// <param name="End">End of its last slot.</param>
/// <param name="Reason">Why it charges (the first slot's reason).</param>
public readonly record struct PlannedCharge(int EnergyWh, int TargetSocPercent, DateTime Start, DateTime End, ForceChargeReasons Reason = ForceChargeReasons.None);
