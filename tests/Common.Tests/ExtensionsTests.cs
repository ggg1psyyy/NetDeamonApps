using NetDaemon.HassModel;
using NetDaemon.HassModel.Entities;
using NetDeamon.apps;
using Xunit;

namespace NetDeamonApps.Tests;

/// <summary>
/// Tests for GetUnitMultiplicator's string-parsing overload — the SI-prefix lookup that
/// converts a unit_of_measurement string (kWh, MWh, ct, etc.) to a base-unit multiplier.
/// The (Entity) overload isn't tested here since Entity requires a live IHaContext. TryGetStateValue: with a one-state context.
/// </summary>
public class ExtensionsTests
{
  [Theory]
  [InlineData("kWh", 1000f)]
  [InlineData("kW", 1000f)]
  [InlineData("MWh", 1000000f)]
  [InlineData("MW", 1000000f)]
  [InlineData("mWh", 0.001f)]
  [InlineData("mW", 0.001f)]
  [InlineData("ct", 0.01f)]
  [InlineData("ct/kWh", 0.01f)]
  [InlineData("€", 1f)]
  [InlineData("EUR", 1f)]
  [InlineData("W", 1f)]
  [InlineData("Wh", 1f)]
  [InlineData("%", 1f)]
  [InlineData(null, 1f)]
  // Real HA unit strings that merely start with k/M/m without being SI-prefixed W/Wh —
  // must fall through unscaled (1f), not be treated as kilo/mega/milli.
  [InlineData("min", 1f)]
  [InlineData("mbar", 1f)]
  [InlineData("mA", 1f)]
  [InlineData("Mbit/s", 1f)]
  [InlineData("kB/s", 1f)]
  public void GetUnitMultiplicator_ReturnsExpectedMultiplier(string? unit, float expected)
  {
    Assert.Equal(expected, Extensions.GetUnitMultiplicator(unit));
  }

  [Fact]
  public void GetUnitMultiplicator_DistinguishesKiloMegaMilliByCase()
  {
    // Case sensitivity is the whole point of the fix: 'k' (kilo), 'M' (mega) and 'm' (milli)
    // must not collapse into the same bucket just because a naive check lowercases first.
    Assert.Equal(1000f, Extensions.GetUnitMultiplicator("kWh"));
    Assert.Equal(1000000f, Extensions.GetUnitMultiplicator("MWh"));
    Assert.Equal(0.001f, Extensions.GetUnitMultiplicator("mWh"));
  }
}

/// <summary>Parsing helpers of Extensions.cs: number lists ("3", "5-8") and enums by name.</summary>
public class ParseExtensionsTests
{
  public enum Mode { automatic, force_charge, grid_only }

  // ── TryParseToIntList ─────────────────────────────────────────────────────

  [Fact]
  public void TryParseToIntList_ParsesSingleValuesAndRanges()
  {
    bool ok = new List<string> { "3", "5-8", "1" }.TryParseToIntList(out var numbers);

    Assert.True(ok);
    Assert.Equal([3, 5, 6, 7, 8, 1], numbers);
  }

  [Fact]
  public void TryParseToIntList_ReturnsFalseForEmptyList()
  {
    Assert.False(((List<string>)[]).TryParseToIntList(out var numbers));
    Assert.Empty(numbers);
  }

  [Fact]
  public void TryParseToIntList_ReturnsFalseForNullList()
  {
    List<string>? list = null;
    Assert.False(list!.TryParseToIntList(out var numbers));
    Assert.Empty(numbers);
  }

  [Fact]
  public void TryParseToIntList_SkipsMalformedEntriesWithoutFailing()
  {
    bool ok = new List<string> { "3", "not-a-number", "5" }.TryParseToIntList(out var numbers);

    Assert.True(ok);
    Assert.Equal([3, 5], numbers);
  }

  // TryGetStateValue's enum case: any enum by name (live: PVControl's InverterModes, LoadSchedulingMode).
  [Theory]
  [InlineData("force_charge", true, Mode.force_charge)]
  [InlineData("grid_only", true, Mode.grid_only)]
  [InlineData("Force_Charge", false, Mode.automatic)]   // case-sensitive, as before
  [InlineData("7", false, Mode.automatic)]              // a number isn't a mode name
  [InlineData("reset", false, Mode.automatic)]          // removed mode
  public void TryParseEnum_ByName(string state, bool ok, Mode expected)
  {
    Assert.Equal(ok, Extensions.TryParseEnum(state, out Mode mode));
    Assert.Equal(expected, mode);
  }

  [Theory]
  [InlineData("00:00", 0)]
  [InlineData("13:00", 13)]
  [InlineData("06:30", 6.5)]
  [InlineData("24:00", -1)]
  [InlineData("25:00", -1)]
  [InlineData("later", -1)]
  [InlineData(null, -1)]
  public void TimeOfDayOr_ATimeOfDay_ElseTheFallback(string? text, double hours) =>
    Assert.Equal(hours < 0 ? TimeSpan.FromMinutes(1) : TimeSpan.FromHours(hours), Extensions.TimeOfDayOr(text, TimeSpan.FromMinutes(1)));

  [Theory]
  [InlineData("21.5", true)]
  [InlineData("NaN", false)]       // a sensor's dropout value: no number (review 2026-12-18)
  [InlineData("Infinity", false)]
  [InlineData("unavailable", false)]
  public void TryGetStateValue_Float_FiniteOnly(string state, bool ok)
  {
    var entity = new Entity(new OneState(state), "sensor.x");
    Assert.Equal(ok, entity.TryGetStateValue(out float _, numericalGetBaseValue: false));
  }

  /// <summary>HA's history: a failed request throws in ReadEntityHistoryAsync (the DataLogger must not take it for "no
  /// data", review 2026-12-22), and is "no data" in GetEntityHistoryAsync, as an answer without entries is in both.</summary>
  [Theory]
  [InlineData("throws", null)]      // a timeout, a status code other than 2xx
  [InlineData("nothing", null)]     // no JSON at all
  [InlineData("[]", 0)]             // an entity without history
  [InlineData("[[]]", 0)]
  [InlineData("""[[{"entity_id":"sensor.x","state":"5","last_changed":"2026-12-22T10:00:00+00:00"}]]""", 1)]
  public async Task EntityHistory_AFailedRequestIsNotNoData(string answer, int? entries)
  {
    var api = new HistoryApi(answer);
    var entity = new Entity(new OneState("5"), "sensor.x");
    var start = new DateTime(2026, 12, 22, 10, 0, 0, DateTimeKind.Utc);

    var (ok, history) = await api.GetEntityHistoryAsync(entity, start, CancellationToken.None);
    Assert.Equal(entries > 0, ok);
    Assert.Equal(entries ?? 0, history.Count);

    if (entries is { } n)
      Assert.Equal(n, (await api.ReadEntityHistoryAsync(entity, start, CancellationToken.None)).Count);
    else
      await Assert.ThrowsAnyAsync<Exception>(() => api.ReadEntityHistoryAsync(entity, start, CancellationToken.None));
  }

  /// <summary>HA's REST API with one answer: a JSON text, "throws" or "nothing" (the client's default value).</summary>
  sealed class HistoryApi(string answer) : NetDaemon.Client.IHomeAssistantApiManager
  {
    public Task<T?> GetApiCallAsync<T>(string apiPath, CancellationToken cancelToken) => answer switch
    {
      "throws" => throw new HttpRequestException("timeout"),
      "nothing" => Task.FromResult(default(T)),
      _ => Task.FromResult((T?)(object)System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(answer)),
    };
    public Task<T?> PostApiCallAsync<T>(string apiPath, CancellationToken cancelToken, object? data = null) => throw new NotSupportedException();
  }

  /// <summary>An HA context with one state for every entity (an Entity reads its state through it).</summary>
  sealed class OneState(string state) : IHaContext
  {
    public EntityState? GetState(string entityId) => new() { EntityId = entityId, State = state };
    public IObservable<Event> Events => throw new NotSupportedException();
    public IObservable<StateChange> StateAllChanges() => throw new NotSupportedException();
    public IReadOnlyList<Entity> GetAllEntities() => [];
    public void CallService(string domain, string service, ServiceTarget? target = null, object? data = null) { }
    public Task<System.Text.Json.JsonElement?> CallServiceWithResponseAsync(string domain, string service, ServiceTarget? target = null, object? data = null) => Task.FromResult<System.Text.Json.JsonElement?>(null);
    public Area? GetAreaFromEntityId(string entityId) => null;
    public EntityRegistration? GetEntityRegistration(string entityId) => null;
    public void SendEvent(string eventType, object? data = null) { }
  }
}
