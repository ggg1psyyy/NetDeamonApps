using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using NetDeamon.apps;
using NetDeamon.apps.PVControl.Simulator;
using NetDaemon.HassModel.Entities;
using static NetDeamon.apps.PVControl.PVControlCommon;

namespace NetDeamon.apps.PVControl.Managers
{
  /// <summary>
  /// Snapshot of the live, user-tunable settings that actually feed a scheduling decision,
  /// taken when a session starts. Compared against their CURRENT values each cycle by
  /// FindLoadWindow's minimum on-time latch (value-equality via record struct) so that a manual
  /// change to any of them — not just a mode switch — bypasses the latch and takes effect on
  /// the very next cycle, instead of silently waiting out up to MinWindowMinutes on a decision
  /// made under settings that no longer apply.
  /// </summary>
  public readonly record struct SessionStartSettings(
    int PreferredMinSocPercent, int AbsoluteMinSocPercent, bool EnforcePreferredSoc,
    float ForceChargeMaxPrice, float TargetLevel, TimeOnly? ReadyBy)
  {
    /// <summary>The settings a load's decision is made under: the planning input's floors and limit, the load's target.</summary>
    /// <param name="input">The planning input.</param>
    /// <param name="targetLevel">The load's target level.</param>
    /// <param name="readyBy">The load's ready-by time.</param>
    public static SessionStartSettings Of(NetDeamon.apps.PVControl.Simulator.SimulationInput input, float targetLevel, TimeOnly? readyBy) =>
      new(input.PreferredMinSocPercent, input.AbsoluteMinSocPercent, input.EnforcePreferredSoc, input.ForceChargeMaxPrice, targetLevel, readyBy);
  }

  /// <summary>
  /// Runtime state of a schedulable extra load (EV charger, warm-water heat pump, etc.).
  /// Wraps <see cref="SchedulableLoadConfig"/> with live HA entity state, a power
  /// running-average, and the result of the last simulation window search.
  /// </summary>
  public class SchedulableLoadRuntime
  {
    public SchedulableLoadConfig Config { get; }

    // ── HA entity references — set by PVControl during RegisterControlSensors ──────────────
    /// <summary>Mode select entity. Null when Mode is defined statically in YAML config.</summary>
    public Entity? ModeEntity { get; set; }

    /// <summary>Target-level number entity. Null when TargetLevel is defined statically in YAML config.</summary>
    public Entity? TargetLevelEntity { get; set; }

    /// <summary>Charge-now binary sensor — always auto-created in HA.</summary>
    public Entity ChargeNowEntity { get; set; } = null!;

    /// <summary>Accumulating total energy consumed by this load (kWh). Null when ActualPowerEntity is not configured.</summary>
    public Entity? TotalEnergyKwhEntity { get; set; }

    /// <summary>Accumulating total import cost for this load (€ brutto). Null when ActualPowerEntity is not configured.</summary>
    public Entity? TotalCostEurEntity { get; set; }

    /// <summary>The load's energy counter, read one reading at a time (<see cref="CounterReader"/>: resets and glitches as every counter).</summary>
    public CounterReader EnergyCounter { get; } = new();

    /// <summary>Running power average. Set by HouseEnergy when ActualPowerEntity is configured.</summary>
    public RunningIntAverage? PowerAverage { get; set; }

    // ── Live derived properties ────────────────────────────────────────────────────────────
    /// <summary>Current scheduling mode: from YAML config or the auto-created HA select entity.</summary>
    public LoadSchedulingMode Mode
    {
      get
      {
        if (Config.Mode.HasValue) return Config.Mode.Value;
        if (ModeEntity is not null
            && ModeEntity.TryGetStateValue(out string s)
            && Enum.TryParse(s, ignoreCase: true, out LoadSchedulingMode m))
          return m;
        return LoadSchedulingMode.Off;
      }
    }

    /// <summary>Target level: from YAML config or the auto-created HA number entity.</summary>
    public float TargetLevel
    {
      get
      {
        if (Config.TargetLevel.HasValue) return Config.TargetLevel.Value;
        if (TargetLevelEntity is not null && TargetLevelEntity.TryGetStateValue(out float v)) return v;
        return Config.TargetLevelDefault;
      }
    }

    /// <summary>"Ready by" time-of-day entity (HA MQTT time). Always auto-created in HA.</summary>
    public Entity? ReadyByEntity { get; set; }

    /// <summary>Switch that turns the ready-by deadline on. Always auto-created in HA.</summary>
    public Entity? EnforceReadyByEntity { get; set; }

    /// <summary>Ready-by time of day, or null when not enforced / not a valid time.</summary>
    public TimeOnly? ReadyByTime =>
      ReadyByEntity is not null && EnforceReadyByEntity is not null
      && EnforceReadyByEntity.TryGetStateValue(out bool enforced) && enforced
      && HaState.TryParseTime(ReadyByEntity.State, out var t) ? t : null;

    /// <summary>The settings a plan is made with, as HA has them now (<see cref="ReplanSnapshot.Settings"/>).</summary>
    public LoadSettings Settings => new(Mode, TargetLevel, ReadyByTime);

    /// <summary>How long the level's last reading is used while its sensor is unavailable. Longer than the battery SoC's:
    /// the level moves only while the load runs (15 min of an 11-kW charge are 3–4 % of a car), and an HA restart left it
    /// unavailable for 251 s (2026-12-22 09:08).</summary>
    public static readonly TimeSpan LevelHold = TimeSpan.FromMinutes(15);
    private readonly HeldReading<float> _level = new(LevelHold);

    /// <summary>The level now, from the HA sensor entity (SoC %, temperature °C, …), held through a dropout
    /// (<see cref="LevelHold"/>); null = unknown. It read as 0 — an empty car, charged for its whole capacity.</summary>
    /// <param name="now">Current time.</param>
    public float? LevelAt(DateTime now)
    {
      _level.Update(now, Config.CurrentLevelEntity is not null && Config.CurrentLevelEntity.TryGetStateValue(out float v) ? v : null);
      return _level.IsStale(now) ? null : _level.Value;
    }

    /// <summary>The last level read; null if none yet.</summary>
    public float? LastLevel => _level.Value;
    /// <summary>When it was read.</summary>
    public DateTime? LastLevelAt => _level.LastGood;

    /// <summary>Takes the last level known before a restart, unless one was read since.</summary>
    /// <param name="level">The level.</param>
    /// <param name="at">When it was read.</param>
    public void RestoreLevel(float level, DateTime at)
    {
      if (_level.LastGood is null) _level.Update(at, level);
    }

    /// <summary>The last known level, however old (0 if there never was one): <see cref="LevelAt"/> tells whether it's known.</summary>
    public float CurrentLevel => LevelAt(DateTime.Now) ?? _level.Value ?? 0;

    // ── Learned characteristics (start from config, persisted in HA, editable there) ────────
    /// <summary>Number entity holding <see cref="EnergyPerLevelKwh"/>. Always auto-created in HA.</summary>
    public Entity? EnergyPerLevelEntity { get; set; }

    /// <summary>Number entity holding <see cref="LearnedPowerW"/>. Always auto-created in HA.</summary>
    public Entity? ChargePowerEntity { get; set; }

    /// <summary>
    /// Measured energy per level unit (kWh, e.g. per % SoC), on the meter's side — charger
    /// losses included. Starts at Config.EnergyPerLevelUnitKwhDefault; learned while running.
    /// </summary>
    public float EnergyPerLevelKwh { get; set; }

    /// <summary>Typical measured power while running (W). Starts at Config.AvgPowerWDefault; learned while running.</summary>
    public double LearnedPower { get; set; }
    public int LearnedPowerW => (int)Math.Round(LearnedPower);

    public LevelEnergyLearner EnergyLearner { get; } = new();
    public ChargePowerLearner PowerLearner { get; } = new();

    /// <summary>
    /// Effective power draw in W: the latest actual power reading if above MinActivePowerW,
    /// otherwise the learned typical power.
    /// </summary>
    public int EffectivePowerW
    {
      get
      {
        if (PowerAverage is not null)
        {
          // its latest reading: the time-weighted average ramps for 2 minutes after a start
          if (PowerAverage.Latest is { } w && w > Config.MinActivePowerW) return w;
        }
        return LearnedPowerW;
      }
    }

    /// <summary>True while the load measurably draws power.</summary>
    public bool IsDrawingPower => PowerAverage?.Average is { } avg && avg > Config.MinActivePowerW;

    /// <summary>The load's power, W, as it is taken out of the house load, put back into it and counted by the import cap:
    /// measured, or while its sensor is unavailable its usual power if its switch is on (0 W read as "not drawing": the
    /// car's 11 kW became the house's). 0 without a power sensor: its draw stays in the house load.</summary>
    /// <param name="latest">The latest reading instead of the 2-min average.</param>
    public int PowerW(bool latest) => PowerAverage is null ? 0
      : (latest ? PowerAverage.Latest : PowerAverage.Average) ?? (SwitchedOnAt is not null ? LearnedPowerW : 0);

    /// <summary>Whether the load may be drawing: measured (<see cref="IsDrawingPower"/>), or not measured now (its power
    /// sensor unavailable, or none configured) — then the plan's word counts.</summary>
    public bool MayBeDrawing => PowerAverage?.Average is null || IsDrawingPower;

    /// <summary>Energy still needed to reach TargetLevel, in Wh.</summary>
    public int EnergyNeededWh => NeededWh(TargetLevel, CurrentLevel, EnergyPerLevelKwh);

    /// <summary>Energy from a level to a target, Wh — rounded, not truncated (57.3 − 57 levels at 1 kWh is 0.29999… in float: 299 Wh).</summary>
    /// <param name="target">Target level.</param>
    /// <param name="current">Current level.</param>
    /// <param name="kwhPerLevel">Energy per level unit, kWh.</param>
    public static int NeededWh(float target, float current, float kwhPerLevel) =>
      (int)Math.Round(Math.Max(0, (target - current) * kwhPerLevel * 1000.0));

    /// <summary>Estimated duration to reach TargetLevel at EffectivePowerW, in minutes.</summary>
    public int DurationMinutes
    {
      get
      {
        int pw = EffectivePowerW;
        return pw > 0 ? Energy.Minutes(EnergyNeededWh, pw) : 0;
      }
    }

    // ── Energy/cost running totals (RunningTotal: kept in memory, saved by the TotalStore, shown in HA) ───
    /// <summary>Accumulated kWh delivered to this load.</summary>
    public RunningTotal EnergyTotal => _energyTotal ??= new($"sensor.pv_control_{Slug}_total_energy", 0, 100_000);
    private RunningTotal? _energyTotal;
    /// <summary>Accumulated cost (€) for energy delivered to this load.</summary>
    public RunningTotal CostTotal => _costTotal ??= new($"sensor.pv_control_{Slug}_total_cost", 0, 1_000_000);
    private RunningTotal? _costTotal;
    /// <summary>Accumulated kWh (what was added so far while the start value isn't known).</summary>
    public float TotalEnergyKwh => (float)EnergyTotal.Current;

    // ── Simulation output — written by HouseEnergy.FindLoadWindow ──────────────────────────
    /// <summary>True when this load should be running now according to the simulation oracle.</summary>
    public bool ChargeNow { get; internal set; }

    /// <summary>Human-readable explanation of the current ChargeNow decision.</summary>
    public string ChargeReason { get; internal set; } = "Not initialized";

    /// <summary><see cref="ChargeReason"/> for display, with the latch minutes counted live.</summary>
    /// <param name="now">Current time.</param>
    public string ChargeReasonAt(DateTime now) => WithLiveLatchMinutes(ChargeReason, now, SessionStartTime, SessionStopTime);

    static readonly System.Text.RegularExpressions.Regex LatchMinutes =
      new(@"(\d+)/(\d+) min min-(on|off)", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>Replaces "x/y min min-on|off" in a reason with the live minutes (the reason is built only when the search runs).</summary>
    /// <param name="reason">Reason text.</param>
    /// <param name="now">Current time.</param>
    /// <param name="sessionStart">Session start (min-on counts from here).</param>
    /// <param name="sessionStop">Session stop (min-off counts from here).</param>
    /// <returns>The reason, x at most y; unchanged without a latch or the time it counts from.</returns>
    public static string WithLiveLatchMinutes(string reason, DateTime now, DateTime? sessionStart, DateTime? sessionStop) =>
      LatchMinutes.Replace(reason, m =>
      {
        var since = m.Groups[3].Value == "on" ? sessionStart : sessionStop;
        if (since is not { } t) return m.Value;
        int length = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
        double elapsed = Math.Clamp((now - t).TotalMinutes, 0, length);
        return $"{elapsed.ToString("F0", CultureInfo.InvariantCulture)}/{length} min min-{m.Groups[3].Value}";
      });

    /// <summary>Predicted end of the current active session. Null when not running.</summary>
    public DateTime? PredictedEnd { get; internal set; }
    /// <summary>The PriorityPlus scan's candidates of the last search (<see cref="Simulator.PlannedStart.Scan"/>); "n/a" when it didn't run.</summary>
    public string PriceScan { get; internal set; } = "n/a";

    /// <summary>
    /// Wall-clock time when the current session started (ChargeNow transitioned false→true).
    /// Used by FindLoadWindow to enforce the minimum on-time latch (MinWindowMinutes).
    /// Null when not active.
    /// </summary>
    public DateTime? SessionStartTime { get; internal set; }

    /// <summary>When the published charge_now last went on (a session's start, or its resume after an import-cap or
    /// off-grid pause); null while it is off. The import cap reserves the load's power from here while it starts up.</summary>
    public DateTime? SwitchedOnAt { get; private set; }

    /// <summary>Records the published charge_now (<see cref="SwitchedOnAt"/>).</summary>
    /// <param name="on">Published on.</param>
    /// <param name="now">Now.</param>
    public void ObserveSwitch(bool on, DateTime now) => SwitchedOnAt = on ? SwitchedOnAt ?? now : null;

    /// <summary>
    /// The scheduling mode that was active when the current session started. Used by
    /// FindLoadWindow to bypass the minimum on-time latch when the user changes Mode mid-session
    /// — otherwise a manual mode switch would silently keep echoing the PREVIOUS mode's schedule
    /// for up to MinWindowMinutes, since the latch itself only checks whether the load was
    /// already active, not which mode produced that session. Null when not active.
    /// </summary>
    public LoadSchedulingMode? SessionStartMode { get; internal set; }

    /// <summary>
    /// Snapshot of the live settings that fed the decision when the current session started
    /// (see <see cref="SessionStartSettings"/>). Used by FindLoadWindow to ALSO bypass the
    /// minimum on-time latch when the user changes one of them mid-session — a manual setting
    /// change should take effect on the next cycle, not silently wait out up to
    /// MinWindowMinutes of a decision made under settings that no longer apply, same principle
    /// as the mode-switch bypass above. Null when not active.
    /// </summary>
    public SessionStartSettings? SessionStartSettings { get; internal set; }

    /// <summary>When the last session stopped (for the min-off latch). Null when running or cleared.</summary>
    public DateTime? SessionStopTime { get; internal set; }
    public LoadSchedulingMode? SessionStopMode { get; internal set; }
    public SessionStartSettings? SessionStopSettings { get; internal set; }

    private bool _settingsRestore;

    /// <summary>The session state was restored after a restart (<see cref="LoadSessionState.ApplyTo"/>): the latches'
    /// settings are taken at the first plan.</summary>
    internal void MarkSettingsRestore() => _settingsRestore = true;

    /// <summary>Whether the latches' settings are still to be set after a restore; clears it.</summary>
    public bool TakeSettingsRestore()
    {
      bool r = _settingsRestore;
      _settingsRestore = false;
      return r;
    }

    /// <summary>Clears the min-off latch (e.g. the load became available again).</summary>
    public void ClearOffLatch() => SessionStopTime = null;

    /// <summary>End of the min-off latch.</summary>
    /// <param name="stopTime">When the load stopped; null = no recorded stop.</param>
    /// <param name="minOffMinutes">Minimum off time; 0 = disabled.</param>
    /// <param name="now">Current time.</param>
    /// <param name="sameModeAndSettings">False: mode or settings changed since the stop, the latch is bypassed.</param>
    /// <returns>The end; null when the latch doesn't hold.</returns>
    public static DateTime? OffLatchUntil(DateTime? stopTime, int minOffMinutes, DateTime now, bool sameModeAndSettings)
    {
      if (stopTime is null || minOffMinutes <= 0 || !sameModeAndSettings) return null;
      var until = stopTime.Value.AddMinutes(minOffMinutes);
      return now < until ? until : null;
    }

    /// <summary>Moves sessions so none starts before a time; each still delivers its energy (<see cref="SessionPlanner.EndForEnergy"/>:
    /// one that began in the running slot has its end counted from now, not from its start) and keeps its supply (<see cref="ExtraLoad.FromGrid"/>).</summary>
    /// <param name="sessions">Sessions.</param>
    /// <param name="notBefore">Earliest start.</param>
    /// <param name="now">Current time.</param>
    /// <returns>The sessions; unchanged ones are the same objects.</returns>
    public static List<ExtraLoad> DelayUntil(IEnumerable<ExtraLoad> sessions, DateTime notBefore, DateTime now) =>
      sessions.Select(e => e.StartTime >= notBefore ? e
        : e.Between(notBefore, SessionPlanner.EndForEnergy(notBefore, (int)Math.Round(e.EnergyFromWh(now)), e.PowerW, now))).ToList();

    // ── Replanning (see ReplanPolicy) ──────────────────────────────────────────────────────
    /// <summary>The inputs of the last FindLoadWindow run. Null until the first plan.</summary>
    public ReplanSnapshot? LastPlan { get; set; }

    /// <summary>Why the last FindLoadWindow run happened (published as an attribute).</summary>
    public string LastPlanReason { get; set; } = "";

    private string? _replanRequest;

    /// <summary>Forces a replan on the next cycle; the first reason wins.</summary>
    /// <param name="reason">Why (shown as the plan reason).</param>
    public void RequestReplan(string reason) => _replanRequest ??= reason;

    /// <summary>Returns and clears a pending replan request.</summary>
    /// <returns>The reason; null if none.</returns>
    public string? TakeReplanRequest()
    {
      var r = _replanRequest;
      _replanRequest = null;
      return r;
    }

    /// <summary>ExtraLoad windows found by the last FindLoadWindow call.</summary>
    public List<ExtraLoad> ExtraLoads { get; internal set; } = [];

    /// <summary>
    /// Follow-up sessions planned after <see cref="ExtraLoads"/> until the target level is
    /// reached (PriorityPlus only). Preview for HA attributes — not part of the control
    /// simulation; each cycle re-decides ChargeNow on its own.
    /// </summary>
    public List<ExtraLoad> PlannedSessions { get; internal set; } = [];

    /// <summary>Live state of a load, starting from its configuration.</summary>
    /// <param name="config">The load's YAML configuration.</param>
    public SchedulableLoadRuntime(SchedulableLoadConfig config)
    {
      Config = config;
      EnergyPerLevelKwh = config.EnergyPerLevelUnitKwhDefault;
      LearnedPower = config.AvgPowerWDefault;
    }

    /// <summary>HA entity-ID slug: lowercase Name with spaces replaced by underscores.</summary>
    public string Slug => Config.Name.ToSlug();
  }
}
