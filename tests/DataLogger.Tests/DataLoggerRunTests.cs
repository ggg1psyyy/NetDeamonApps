using System.Reactive.Concurrency;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using NetDaemon.AppModel;
using NetDaemon.Client;
using NetDaemon.HassModel;
using NetDaemon.HassModel.Entities;
using PVControl;
using Xunit;

namespace NetDeamonApps.Tests;

/// <summary>
/// A DataLogger run that fails (review 2026-12-22): it never throws — the scheduler takes only an Action (async void), so
/// an exception ended the whole host, PVControl with it — and it leaves no row for the hour, which the next run writes
/// (a failed history request wrote the row with its columns empty, for good). On a temporary DB with a fake HA API.
/// </summary>
public sealed class DataLoggerRunTests : IDisposable
{
  readonly string _db = Path.Combine(Path.GetTempPath(), $"datalogger-{Guid.NewGuid():N}.db");
  readonly Api _api = new();

  public void Dispose()
  {
    SqliteConnection.ClearAllPools();
    File.Delete(_db);
  }

  [Fact]
  public async Task AFailedHistoryRequest_NoRow_TheNextRunWritesTheHour()
  {
    var logger = await StartedAsync();
    Execute("DELETE FROM hourly WHERE rowid > 1");   // the hours after the first are due again
    _api.Fails = true;
    await logger.ScheduleRun();
    Assert.Equal(1L, Execute("SELECT count(*) FROM hourly"));

    _api.Fails = false;
    await logger.ScheduleRun();
    Assert.True((long)Execute("SELECT count(*) FROM hourly")! > 7 * 24 - 2);
    Assert.Equal(0L, Execute("SELECT count(*) FROM hourly WHERE batterysoc IS NULL"));
  }

  [Fact]
  public async Task ADbError_DoesNotThrow()
  {
    var logger = await StartedAsync();
    Execute("DROP TABLE hourly");
    await logger.ScheduleRun();   // "no such table": as a locked DB or a full disk, an SqliteException
  }

  [Fact]
  public async Task ANewDb_HasOnlyTheHourlyTable()
  {
    await StartedAsync();
    Assert.Equal("hourly", Execute("SELECT group_concat(name) FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%'"));
  }

  /// <summary>A DataLogger with its DB created and backfilled (SoC only).</summary>
  async Task<DataLogger> StartedAsync()
  {
    var logger = new DataLogger(_api, NullLogger<DataLogger>.Instance,
      new Config(new DataLoggerConfig { DBLocation = _db, BatterySoCEntity = new Entity(new NoStates(), "sensor.soc") }),
      new HistoricalScheduler(DateTimeOffset.Now));
    await ((IAsyncInitializable)logger).InitializeAsync(CancellationToken.None);
    await logger.ScheduleRun();
    return logger;
  }

  object? Execute(string sql)
  {
    using var con = new SqliteConnection($"Data Source={_db}");
    con.Open();
    using var c = con.CreateCommand();
    c.CommandText = sql;
    return c.ExecuteScalar();
  }

  sealed class Config(DataLoggerConfig value) : IAppConfig<DataLoggerConfig>
  {
    public DataLoggerConfig Value => value;
  }

  /// <summary>HA's history API: one SoC reading at each period's start, or a timeout.</summary>
  sealed class Api : IHomeAssistantApiManager
  {
    public bool Fails { get; set; }

    public Task<T?> GetApiCallAsync<T>(string apiPath, CancellationToken cancelToken)
    {
      if (Fails) throw new HttpRequestException("timeout");
      string start = apiPath.Split('/')[2].Split('?')[0];
      return Task.FromResult((T?)(object)JsonSerializer.Deserialize<JsonElement>(
        $$"""[[{"entity_id":"sensor.soc","state":"50","last_changed":"{{start}}","last_updated":"{{start}}"}]]"""));
    }

    public Task<T?> PostApiCallAsync<T>(string apiPath, CancellationToken cancelToken, object? data = null) => throw new NotSupportedException();
  }

  sealed class NoStates : IHaContext
  {
    public EntityState? GetState(string entityId) => null;
    public IObservable<Event> Events => throw new NotSupportedException();
    public IObservable<StateChange> StateAllChanges() => throw new NotSupportedException();
    public IReadOnlyList<Entity> GetAllEntities() => [];
    public void CallService(string domain, string service, ServiceTarget? target = null, object? data = null) { }
    public Task<JsonElement?> CallServiceWithResponseAsync(string domain, string service, ServiceTarget? target = null, object? data = null) => Task.FromResult<JsonElement?>(null);
    public Area? GetAreaFromEntityId(string entityId) => null;
    public EntityRegistration? GetEntityRegistration(string entityId) => null;
    public void SendEvent(string eventType, object? data = null) { }
  }
}
