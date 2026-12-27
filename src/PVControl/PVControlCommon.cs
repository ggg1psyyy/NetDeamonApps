using System;
using NetDaemon.Extensions.MqttEntityManager;
using NetDaemon.Extensions.Scheduler;
using NetDaemon.HassModel.Entities;
using System.Collections.Generic;
using System.Linq;
using System.Dynamic;
using System.Reflection;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using NetDaemon.AppModel;
using NetDaemon.HassModel;
using NetDaemon.Client;

namespace NetDeamon.apps.PVControl
{
  /// <summary>Shared dependencies of PVControl (HA context, MQTT, logger, config, scheduler, API), set once by the app.</summary>
  public class PVControlCommon
  {
    /// <summary>Single instance (<see cref="PVCCInstance"/>).</summary>
    private PVControlCommon() { }
    private static readonly PVControlCommon _instance = new();
    public static PVControlCommon PVCCInstance => _instance;
    /// <summary>The MQTT state payload HA reads as "unknown" (<c>None</c>): a numeric sensor (a unit or a device class)
    /// rejects the text "unknown" — HA logs a value error, keeps the last number and drops the attributes sent with it
    /// (live 2026-11-20: sensor.pv_control_pv_forecast stuck at 09:33).</summary>
    public const string UnknownState = "None";
    public static IHaContext PVCC_HaContext { get; private set; } = null!;
    /// <summary>The settled context behind <see cref="PVCC_HaContext"/> (its <see cref="SettledHaContext.Settle"/>).</summary>
    public static SettledHaContext PVCC_States { get; private set; } = null!;
    public static IMqttEntityManager PVCC_EntityManager { get; private set; } = null!;
    public static ILogger<PVControl> PVCC_Logger { get; private set; } = null!;
    public static PVConfig PVCC_Config { get; private set; } = null!;
    public static DisposableScheduler PVCC_Scheduler { get; private set; } = null!;
    public static IHomeAssistantApiManager PVCC_ApiManager { get; private set; } = null!;

    /// <summary>Sets the shared dependencies.</summary>
    /// <param name="haContext">HA context.</param>
    /// <param name="mqttEntityManager">MQTT entity manager.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="pVConfig">App configuration.</param>
    /// <param name="scheduler">Scheduler.</param>
    /// <param name="apiManager">HA REST API.</param>
    public void Initialize(IHaContext haContext, IMqttEntityManager mqttEntityManager, ILogger<PVControl> logger, IAppConfig<PVConfig> pVConfig, DisposableScheduler scheduler, IHomeAssistantApiManager apiManager)
    {
      // Every read through the settled context: NetDaemon's cache, corrected where a re-read from HA is newer
      // (SettledHaContext). The configuration's entities are bound to NetDaemon's own context — pointed at it here.
      PVCC_States = new SettledHaContext(haContext);
      PVCC_HaContext = PVCC_States;
      PVCC_EntityManager = mqttEntityManager;
      PVCC_Logger = logger;
      PVCC_Config = pVConfig.Value;
      try { EntityRebinder.Rebind(PVCC_Config, PVCC_States); }
      catch (Exception ex) { logger.LogWarning(ex, "Configuration entities not rebound: they read NetDaemon's cache only"); }   // degraded, not dead
      PVCC_Scheduler = scheduler;
      PVCC_ApiManager = apiManager;
    }
    ~PVControlCommon()
    {
      PVCC_HaContext = null!;
      PVCC_States = null!;
      PVCC_EntityManager = null!;
      PVCC_Logger = null!;
      PVCC_Config = null!;
      PVCC_Scheduler = null!;
      PVCC_ApiManager = null!;
    }
    /// <summary>What registering an entity does: publish its discovery config, and set the default state.</summary>
    /// <param name="exists">The entity exists in HA.</param>
    /// <param name="republish">Publish the config although it exists.</param>
    /// <param name="hasOptions">The config has an option list (select/enum): published on every start, so HA's
    /// list follows the code (a retired option left in it is selectable but unknown to PVControl).</param>
    /// <returns>(publish the config, set the default state — only for a new entity, a republish keeps the state).</returns>
    public static (bool Publish, bool SetDefault) Registration(bool exists, bool republish, bool hasOptions) =>
      (!exists || republish || hasOptions, !exists);

    /// <summary>Creates a PVControl entity via MQTT discovery (device "PV Control") unless it exists.</summary>
    /// <param name="id">Entity id, e.g. "sensor.pv_control_version".</param>
    /// <param name="name">Display name.</param>
    /// <param name="deviceClass">HA device class; null = none.</param>
    /// <param name="icon">mdi icon.</param>
    /// <param name="addConfig">Extra discovery config (unit, options, min/max, …).</param>
    /// <param name="defaultValue">State set after (re)creating; "" = none.</param>
    /// <param name="republish">Publish the config although the entity exists (HA takes device info, e.g. the firmware version, only from it).</param>
    /// <returns>The entity.</returns>
    public static async Task<Entity> RegisterSensor(string id, string name, string? deviceClass, string icon, object? addConfig = null, string defaultValue = "", bool republish = false)
    {
      var identifiers = new[] { "pv_control" };
      var device = new { identifiers, name = "PV Control", model = "PV Control", manufacturer = "AH", sw_version = AppVersion.Of(typeof(PVControlCommon).Assembly) };
      Entity entity = new(PVCC_HaContext, id);
      bool hasOptions = addConfig?.GetType().GetProperty("options") is not null;
      var (publish, setDefault) = Registration(entity.State != null, republish, hasOptions);
      if (publish)
      {
        dynamic dynamicConfig = new ExpandoObject();
        if (addConfig != null)
        {
          foreach (var property in addConfig.GetType().GetProperties())
          {
            ((IDictionary<string, object>)dynamicConfig)[property.Name] = property.GetValue(addConfig)!;
          }
        }
        dynamicConfig.device = device;
        dynamicConfig.icon = icon;
        await PVCC_EntityManager.CreateAsync(id, new EntityCreationOptions
        {
          Name = name,
          DeviceClass = deviceClass,
        },
        dynamicConfig
        ).ConfigureAwait(false);
        entity = new Entity(PVCC_HaContext, id);
        if (setDefault && !string.IsNullOrEmpty(defaultValue))
          await PVCC_EntityManager.SetStateAsync(entity.EntityId, defaultValue);
      }
      return entity;
    }

    /// <summary>What the MQTT broker keeps of an entity created by <see cref="RegisterSensor"/> (retained messages;
    /// NetDaemon's default discovery prefix), the discovery config first: with it HA drops the entity.</summary>
    /// <param name="entityId">Entity id, e.g. "sensor.pv_control_version".</param>
    public static string[] RetainedTopics(string entityId)
    {
      string topic = $"homeassistant/{entityId.Replace('.', '/')}";
      return [$"{topic}/config", $"{topic}/state", $"{topic}/attributes"];
    }

    /// <summary>Removes an entity of an earlier version from HA and from the broker: an empty retained message deletes the
    /// one kept there. Not by IMqttEntityManager.RemoveAsync: it sends the empty config without the retain flag, so the
    /// broker keeps the old one and HA creates the entity again at its next start. A no-op once it's gone; not conditional
    /// on the entity's state in HA, which says nothing about the broker.</summary>
    /// <param name="ha">HA (its MQTT integration publishes).</param>
    /// <param name="entityId">The entity.</param>
    public static void RemoveEntity(IHaContext ha, string entityId)
    {
      foreach (string topic in RetainedTopics(entityId))
        ha.CallService("mqtt", "publish", data: new { topic, payload = "", retain = true });
    }
  }
  public partial class PVConfig
  {
    /// <summary>The DataLogger's history DB (the load forecast's source); relative = from this plugin's folder
    /// (<see cref="NetDeamon.AppFiles.PathOf"/>).</summary>
    public string DBLocation { get; set; } = default!;
    /// <summary>The DataLogger plugin's DB, seen from this plugin's folder (both lie in <c>apps/plugins/</c>).</summary>
    public const string DefaultDBLocation = "../DataLogger/energy_history.db";

    public string DBFullLocation
    {
      get
      {
        return NetDeamon.AppFiles.PathOf(DBLocation, typeof(PVConfig).Assembly);
      }
    }
    public List<Entity> CurrentImportPriceEntities { get; set; } = null!;
    public float ImportPriceMultiplier { get; set; } = default;
    public float ImportPriceAddition { get; set; } = default;
    public float ImportPriceNetwork { get; set; } = default;
    public List<NetworkPricePeriod>? ImportPriceNetworkPeriods { get; set; }
    public float ImportPriceTax { get; set; } = default;
    public PriceResolution ImportPriceResolution { get; set; } = PriceResolution.Hourly;
    /// <summary>The import tariff's start value (<c>select.pv_control_import_tariff</c> keeps the user's choice after
    /// that): <see cref="ImportTariff.Fixed"/> = the energy price is <see cref="ImportPriceFixedEntity"/> (else
    /// <see cref="ImportPriceFixedValue"/>) instead of the market price × multiplier + addition; network fee and tax stay.</summary>
    public ImportTariff ImportTariffDefault { get; set; } = ImportTariff.Market;
    /// <summary>Time of day ("HH:mm") a tariff chosen in HA takes effect (the supplier switches the contract then).</summary>
    public string TariffSwitchTime { get; set; } = "00:00";
    /// <summary><see cref="TariffSwitchTime"/> parsed; midnight if it can't be read.</summary>
    public TimeSpan TariffSwitchTimeOfDay => Extensions.TimeOfDayOr(TariffSwitchTime, TimeSpan.Zero);
    /// <summary>Entity with the fixed energy price, netto (without tax and network fee), €/kWh; takes priority over the value.</summary>
    public Entity? ImportPriceFixedEntity { get; set; }
    /// <summary>Fixed energy price, netto (without tax and network fee), €/kWh.</summary>
    public float ImportPriceFixedValue { get; set; } = default;
    /// <summary>Risk premium on estimated (not yet published) prices in the simulation: import
    /// × (1 + premium), export × (1 − premium) — an estimated slot must be clearly better to win.</summary>
    public float EstimatedPricePremium { get; set; } = 0.05f;
    /// <summary>Load margin of the planning (greedy and DP) while the night forecast has too few scored nights
    /// (<see cref="LoadModel.NightForecastTracker.MinNightsForMargin"/>), %.</summary>
    public double LoadMarginPct { get; set; } = 15;
    /// <summary>The export tariff's start value (<c>select.pv_control_export_tariff</c> keeps the user's choice after that).</summary>
    public ExportTariff ExportTariffDefault { get; set; } = ExportTariff.SameAsImport;
    public Entity? ExportPriceFixedEntity { get; set; }
    public float ExportPriceFixedValue { get; set; } = default;
    /// <summary>Added to the fixed feed-in price (<see cref="ExportPriceFixedEntity"/> or <see cref="ExportPriceFixedValue"/>),
    /// €/kWh; negative = a deduction (the source gives a reference value, the contract pays less).</summary>
    public float ExportPriceFixedAddition { get; set; } = default;
    public List<Entity>? CurrentExportPriceEntities { get; set; }
    public float ExportPriceMultiplier { get; set; } = default;
    public float ExportPriceAddition { get; set; } = default;
    public float ExportPriceNetwork { get; set; } = default;
    public float ExportPriceTax { get; set; } = default;
    public PriceResolution ExportPriceResolution { get; set; } = PriceResolution.Hourly;
    public Entity InverterStatusEntity { get; set; } = null!;
    public Entity DailyImportEnergyEntity { get; set; } = null!;
    public Entity DailyExportEnergyEntity { get; set; } = null!;
    public Entity? BatteryInputEnergyEntity { get; set; }
    public Entity CurrentHouseLoadEntity { get; set; } = null!;
    public Entity CurrentPVPowerEntity { get; set; } = null!;
    public Entity CurrentBatteryPowerEntity { get; set; } = null!;
    public float InverterEfficiency { get; set; } = default;
    public Entity TodayPVEnergyEntity { get; set; } = null!;
    public Entity CurrentGridPowerEntity { get; set; } = null!;
    public List<Entity> ForecastPVEnergyTodayEntities { get; set; } = [];
    public List<Entity> ForecastPVEnergyTomorrowEntities { get; set; } =[];
    public Entity BatterySoCEntity { get; set; } = null!;
    public Entity BatteryCapacityEntity { get; set; } = null!;
    public float BatteryCapacityValue { get; set; } = default;
    public Entity MaxBatteryChargeCurrrentEntity { get; set; } = null!;
    public int MaxBatteryChargeCurrrentValue { get; set; }
    public Entity MinBatterySoCEntity { get; set; } = null!;
    public int MinBatterySoCValue { get; set; } = default;
    /// <summary>The entity in <see cref="CurrentImportPriceEntities"/> whose price data reaches
    /// furthest — all sources are equal, the first to publish tomorrow wins (see
    /// <see cref="PriceManager.FurthestSource"/>).</summary>
    public Entity? CurrentImportPriceEntity => FurthestPriceEntity(CurrentImportPriceEntities);
    /// <summary>Same as <see cref="CurrentImportPriceEntity"/> for <see cref="CurrentExportPriceEntities"/>.
    /// Only used for the export tariff <see cref="ExportTariff.Market"/>.</summary>
    public Entity? CurrentExportPriceEntity => FurthestPriceEntity(CurrentExportPriceEntities);

    static Entity? FurthestPriceEntity(List<Entity>? entities) =>
      entities is null ? null
      : PriceManager.FurthestSource(entities.Select(PriceManager.DataEnd).ToList()) is { } i ? entities[i] : null;
    /// <summary>The battery's highest charge current, A: the entity's state, else <see cref="MaxBatteryChargeCurrrentValue"/>,
    /// else 10 A (the config keys keep their spelling — a renamed key would fall back silently).</summary>
    public int MaxBatteryChargeA
    {
      get
      {
        int maxA = MaxBatteryChargeCurrrentValue != default ? MaxBatteryChargeCurrrentValue : 10;
        if (MaxBatteryChargeCurrrentEntity is not null && MaxBatteryChargeCurrrentEntity.TryGetStateValue(out int max))
          maxA = max;
        return maxA;
      }
    }
    public string EnergyCostDBLocation { get; set; } = default!;
    public string EnergyCostDBFullLocation
    {
      get
      {
        return NetDeamon.AppFiles.PathOf(EnergyCostDBLocation, typeof(PVConfig).Assembly);
      }
    }
    /// <summary>Grid import counters (kWh, never resetting), in priority order: the first is used while it
    /// works, the next ones only while it fails (<see cref="ImportCap.PriorityCounter"/>).</summary>
    public List<Entity> TotalImportEnergyEntities { get; set; } = [];
    public Entity TotalExportEnergyEntity { get; set; } = null!;

    /// <summary>Highest mean grid import of any 15-min block, W (the network power price counts the month's
    /// highest quarter-hour); 0 = no limit.</summary>
    public int MaxGridImportW { get; set; }
    /// <summary>A finished quarter above this mean grid import, W, is logged as a warning and degrades health;
    /// the cap is the guard's aim, this the line that matters (the network's 10 kW).</summary>
    public int ImportCapWarnW { get; set; } = 9950;
    /// <summary>How long a requested change takes to show at the meter, s (automation delays, ramps);
    /// the import cap guard assumes the current power continues that long.</summary>
    public int ImportCapReactionSeconds { get; set; } = 90;
    /// <summary>The battery helps keep the import cap: it discharges what the quarter's mean needs above the cap (after the
    /// grid charge is throttled; the extra loads are still paused, the battery bridges until that goes through), down to
    /// the absolute minimum. Off: the loops shave above the cap as before, a direct command doesn't.</summary>
    public bool ImportCapBatteryShave { get; set; } = true;
    /// <summary>VPP (remote-controlled) grid charge power at 0 % SoC, W — the default line until the curve is
    /// learned (<see cref="Managers.VppChargeCurve"/>).</summary>
    public double VppChargePowerAt0PctW { get; set; } = 5950;
    /// <summary>Change of the VPP grid charge power per % SoC, W (negative: falls with the SoC).</summary>
    public double VppChargePowerSlopeWPerPct { get; set; } = -41;
    /// <summary>HA's feedback whether the inverter runs the published inverter command (on = in sync; attribute
    /// <c>blocked</c> = the reconciler gave up); null = not checked.</summary>
    public Entity? InverterSyncEntity { get; set; }
    /// <summary>The inverter's grid status (e.g. <c>sensor.solax_grid_status</c>); null: off-grid phases aren't watched.</summary>
    public Entity? GridStatusEntity { get; set; }
    /// <summary>States of <see cref="GridStatusEntity"/> that mean off-grid (the house on the battery via EPS).</summary>
    public List<string> OffGridStates { get; set; } = ["OffGrid"];
    /// <summary>Off-grid this long → the EV and planned warm-water runs pause; on-grid this long again → they resume, minutes.</summary>
    public int OffGridLoadPauseMinutes { get; set; } = 5;
    /// <summary>Battery voltage while charging (W per A of the charge current); 230 V without it.</summary>
    public Entity? BatteryVoltageEntity { get; set; }
    /// <summary>Battery voltage, V: <see cref="BatteryVoltageEntity"/> in 5-V steps (the plan shouldn't follow every fluctuation), else 230.</summary>
    public int BatteryVoltageV => BatteryVoltageEntity is not null && BatteryVoltageEntity.TryGetStateValue(out float v) && v > 100 ? (int)Math.Round(v / 5) * 5 : 230;
  }

  /// <summary>
  /// A time-bounded override for the network import price.
  /// Active when the current month is in [StartMonth, EndMonth] and hour in [StartHour, EndHour).
  /// Both ranges wrap around their boundary when Start &gt; End — e.g. StartMonth=10,
  /// EndMonth=3 covers Oct-Mar across the year boundary (WiNAP); StartHour=22, EndHour=4
  /// covers 22:00-04:00 across midnight.
  /// </summary>
  public class NetworkPricePeriod
  {
    public string Name { get; set; } = string.Empty;
    public int StartMonth { get; set; }
    public int EndMonth { get; set; }
    public int StartHour { get; set; }
    public int EndHour { get; set; }
    /// <summary>First year the tariff applies, from <see cref="StartMonth"/> of it on; 0 = always (e.g. WiNAP from October 2027).</summary>
    public int StartYear { get; set; }
    /// <summary>Last year the tariff applies, up to <see cref="EndMonth"/> of it; 0 = no end (ended by hand when the tariff goes).</summary>
    public int EndYear { get; set; }
    public float Price { get; set; }

    /// <summary>Whether the period is active at a time.</summary>
    /// <param name="t">Time to check.</param>
    /// <returns>True if it lies between the first and last year's months, and its month and hour lie in the period's ranges.</returns>
    public bool IsActiveAt(DateTime t) =>
      (StartYear <= 0 || t >= new DateTime(StartYear, StartMonth, 1))
      && (EndYear <= 0 || t < new DateTime(EndYear, EndMonth, 1).AddMonths(1))
      && InRange(t.Month, StartMonth, EndMonth, inclusiveEnd: true)
      && InRange(t.Hour, StartHour, EndHour, inclusiveEnd: false);

    /// <summary>Whether a value lies in a range that wraps around when start &gt; end.</summary>
    /// <param name="value">Value (month or hour).</param>
    /// <param name="start">Range start (inclusive).</param>
    /// <param name="end">Range end.</param>
    /// <param name="inclusiveEnd">Whether the end is included.</param>
    private static bool InRange(int value, int start, int end, bool inclusiveEnd) =>
      start <= end
        ? value >= start && (inclusiveEnd ? value <= end : value < end)
        : value >= start || (inclusiveEnd ? value <= end : value < end);
  }
}
