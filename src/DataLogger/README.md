# DataLogger
Logs energy sensor history to a local SQLite database (`apps/plugins/DataLogger/energy_history.db`, in the plugin's folder next to its YAML) at regular intervals. The data is used by PVControl's load prediction and is intended as a training dataset for future ML-based load forecasting.

One row per hour (`hourly`, stamped hh:59:59 local time with offset; the repeated hour in October gets two rows, +02:00 and +01:00): weather (outside/inside temperature, pressure, clouds, humidity), energies (house, PV, import/export, battery, EV, heat pump, warm water, as counter increases in Wh — resets and glitches handled), SoCs and prices (time-weighted means: every reading held until the next). Also the heat pump's operation and the house's state:

| Column | Source (`DataLogger.yaml`) | Value |
|---|---|---|
| `heatingmode` | `HeatPumpModeEntity` | mode held longest in the period |
| `heatingminutes`, `compressorminutes`, `ecominutes` | `HeatingActiveEntity`, `CompressorActiveEntity`, `EcoModeEntity` | minutes on |
| `hptargettemperature` | `TargetTemperatureEntity` | time-weighted mean of the heat pump's current target temperature (what eco mode lowers) |
| `flowtemperature`, `returntemperature`, `windspeed` | `FlowTemperatureEntity`, `ReturnTemperatureEntity`, `WindSpeedEntity` | time-weighted mean |
| `athomeminutes` | `PresenceEntity` | minutes `home` |
| `roomsheating` | `RoomClimateEntities` (`hvac_action`) | mean number of rooms with an open valve |
| `roomsetpoint` | `RoomClimateEntities` (setpoint) | mean room setpoint |
| `heatenergyheating`, `heatenergywarmwater` | `HeatEnergyHeatingEntity`, `HeatEnergyWarmwaterEntity` | heat output (Wh) per mode, counter increase |
| `heatpumpelecheating`, `heatpumpelecwarmwater` | `ElecEnergyHeatingEntity`, `ElecEnergyWarmwaterEntity` | heat pump electricity (Wh) under the same conditions — COP per mode = heat / electricity |
| `maxquarterimport` | `ImportTotalEntities` (the first that worked in the period: a source a later one counted ≥ 0.2 kWh more than was frozen) | highest 15-min mean grid import of the hour, kW |
| `pvcontrolmode`, `pvmodechanges` | `PVControlModeEntity` | PVControl mode held longest; number of mode changes |
| `feedinminutes`, `forcechargeminutes` | `PVControlModeEntity` | minutes in `feedin_priority`; in `force_charge` / `force_charge_grid_only` |
| `chargedisabledminutes` | `BatteryChargingEnabledEntity` | minutes with battery charging off |
| `priceenergyimport` | `PriceEnergyImportEntities` (PVControl's `sensor.pv_control_current_market_price`) | market (exchange) price, netto, €/kWh — whatever the tariff |
| `priceimportpaid` | `PriceImportPaidEntity` (PVControl's import price brutto) | import price paid, by tariff (VAT, network fee, supplier addition in), €/kWh |
| `priceenergyexport` | `PriceEnergyExportEntities` (PVControl's export price brutto) | feed-in price as paid, €/kWh |
| `importcost`, `exportearnings` | `ImportCostEntity`, `ExportEarningsEntity` (PVControl's cost counters) | € paid for import / earned by export in the period, counter increase |
| `invertereepromwrites` | `InverterEepromEntities` | state changes of the inverter's EEPROM settings (work mode, manual mode, charge current, export limit) = writes |

It runs every 15 min and writes every hour that has ended since the last row. If a run fails (the DB locked, a history request
failed), it logs an error and writes no row for that hour; the next run catches up. No newer hour is written before it —
`sensor.pv_control_health` turns `degraded` once the last row is older than 2 h.

## Build, test, run

A NetDaemon app plugin (`src/AppPlugin.props`), loaded by the host from `apps/plugins/DataLogger/`; its DB lies next to
it. **Data contract:** PVControl reads this DB (`hourly`) — a schema change is a change for PVControl too
(its tests build the DB with this project's SQL).

## Tests

`tests/DataLogger.Tests` (xUnit, no HA needed):

```bash
dotnet test tests/DataLogger.Tests
```

| Test class | What it covers |
|---|---|
| `DataLoggerPeriodTests` | DataLogger hours across both clock changes, backfill of an empty table |
| `DataLoggerRunTests` | A failed run (DB error, failed history request) never throws and leaves no row; the next run writes the hour |
| `DataLoggerOperationTests` | DataLogger operation columns: minutes in a state, state changes, time-weighted means, prevailing heat pump mode, migrations (v6, v7, v9, v10), a € counter's restart glitch |
| `AppFilesTests` | The DB's default location: in the plugin's folder, next to its YAML |
