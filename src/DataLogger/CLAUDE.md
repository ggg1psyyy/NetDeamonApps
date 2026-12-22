# CLAUDE.md — DataLogger

Guidance for working on `src/DataLogger`; the repository-wide rules (tests for every change, one calculation one
function, documentation, HA config) are in the root `CLAUDE.md`.

**Data contract:** PVControl reads this app's DB (`hourly`, from its plugin folder as
`../DataLogger/energy_history.db`). A schema change is a change for PVControl too: PVControl.Tests reference this
project and build the DB with its SQL — run them as well.

## Tests (`tests/DataLogger.Tests`)

- **`DataLoggerPeriodTests`** — DataLogger periods as UTC instants: both repeated hours in October, no row for the skipped March hour, backfill
- **`DataLoggerRunTests`** — `ScheduleRun` on a temporary DB with a fake HA API: a failed history request or DB error never throws (the cron takes only an Action: async void, an exception would end the host) and leaves no row, the next run writes the hour; a new DB has only `hourly`
- **`DataLoggerOperationTests`** — DataLogger schema v6/v7/v9/v10: the period's value (`PeriodValue`: time-weighted mean, counter increase; `HaState.Number` in Common: the one state parser), the column migrations (`ColumnMigrations`: one loop, in version order), minutes in a state, state changes, time-weighted means, prevailing mode, the v6, v7 (heat and electricity per mode), v9 (PVControl mode, inverter EEPROM writes) and v10 (price paid, import cost, export earnings) migrations; a € counter's restart glitch skipped
- **`AppFilesTests`** — the DB's default location in the plugin folder
