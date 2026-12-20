namespace NetDeamon.apps.PVControl.Simulator;

/// <summary>Live decision rules for schedulable loads, free of HA (tested in LoadSchedulingDecisionTests).</summary>
public static class LoadSchedulingDecision
{
  /// <summary>
  /// Live SoC gate of every mode (Optimal, Priority, PriorityPlus) with hysteresis: never below the floor; a stopped load
  /// restarts only once the SoC is <paramref name="hysteresisMarginPct"/> above it, or
  /// <paramref name="pvBypassMinSocBufferPct"/> above it while PV alone covers the charge power.
  /// </summary>
  /// <param name="currentlyActive">The load is running.</param>
  /// <param name="currentSoC">Battery SoC now, %.</param>
  /// <param name="socFloor">SoC floor of the mode, %.</param>
  /// <param name="netPvW">PV minus house load now, W.</param>
  /// <param name="chargeRateW">Power of the load, W.</param>
  /// <param name="hysteresisMarginPct">Restart margin above the floor, %.</param>
  /// <param name="pvBypassMinSocBufferPct">Smaller restart margin when PV covers the load, %.</param>
  /// <returns>True if the load may run.</returns>
  public static bool SoCGateOk(
    bool currentlyActive, int currentSoC, int socFloor, int netPvW, int chargeRateW,
    int hysteresisMarginPct, int pvBypassMinSocBufferPct)
  {
    if (currentSoC < socFloor)
      return false;
    if (currentlyActive)
      return true;
    if (currentSoC >= socFloor + hysteresisMarginPct)
      return true;
    return currentSoC >= socFloor + pvBypassMinSocBufferPct && netPvW >= chargeRateW;
  }

  /// <summary>
  /// The battery hold for a load that never draws it (<see cref="ForceChargeReasons.LoadFromGrid"/>) applies live only
  /// while such a load draws power: the plan holds it for the planned session, but a car that isn't charging (not
  /// plugged in, full, still ramping up) leaves only the house on the grid — the battery covers it in normal mode.
  /// At an enforced minimum <see cref="FloorHold"/> holds it after all.
  /// </summary>
  /// <param name="planned">The plan's mode for the running quarter.</param>
  /// <param name="fromGridLoadDrawing">A load whose session runs from the grid now draws power.</param>
  /// <returns>The mode to run.</returns>
  public static InverterState LiveLoadHold(InverterState planned, bool fromGridLoadDrawing) =>
    planned is { Mode: InverterModes.grid_only, ModeReason: ForceChargeReasons.LoadFromGrid } && !fromGridLoadDrawing
      ? new InverterState(InverterModes.normal, ForceChargeReasons.None, planned.BatteryChargeEnable, planned.ExportAllowed)
      : planned;

  /// <summary>
  /// The last word on the mode at an enforced minimum: a mode the battery delivers in (normal, feedin_priority) at or
  /// under it while the house draws more than PV gives is held instead — in those modes the inverter runs Self Use
  /// down to the absolute minimum, nothing else keeps the enforced one. The planners keep it; every live substitute for
  /// their mode must too, and they forgot it one by one (live 2026-12-18 01:30/03:26: the EV's grid session not drawing,
  /// normal at 24 % under the enforced 25 %; also no prices, the keep-running minute at a quarter change). With a PV
  /// surplus nothing is discharged: the mode stays. A user override and the bug-fix kick are outside it.
  /// </summary>
  /// <param name="state">The mode about to run.</param>
  /// <param name="enforced">The preferred minimum is enforced.</param>
  /// <param name="socPct">The battery's SoC, %.</param>
  /// <param name="floorPct">The enforced minimum, %.</param>
  /// <param name="deficit">The house (with the loads drawing) takes more than PV gives.</param>
  /// <returns>The mode to run.</returns>
  public static InverterState FloorHold(InverterState state, bool enforced, int socPct, int floorPct, bool deficit) =>
    enforced && deficit && socPct <= floorPct && state.Mode is InverterModes.normal or InverterModes.feedin_priority
      ? new InverterState(InverterModes.grid_only, ForceChargeReasons.PreferredMinimum, state.BatteryChargeEnable, state.ExportAllowed)
      : state;
}

