using System.Reactive.Linq;
using System.Text.Json;
using NetDaemon.HassModel;
using NetDaemon.HassModel.Entities;

namespace NetDeamonApps.Tests;

/// <summary>An HA without a connection, linked into every test project: entities read the states set here (none: HA is
/// still starting), nothing is ever sent — the service calls are kept in <see cref="Calls"/>.</summary>
public sealed class FakeHa : IHaContext
{
  /// <summary>The states by entity id; null or missing = no state.</summary>
  public Dictionary<string, string?> States { get; } = [];

  /// <summary>The attributes by entity id, as JSON; missing = none.</summary>
  public Dictionary<string, string> Attributes { get; } = [];

  /// <summary>The services called, in order.</summary>
  public List<(string Domain, string Service, object? Data)> Calls { get; } = [];

  /// <summary>An entity of this HA, with a state from now on.</summary>
  /// <param name="entityId">Its id.</param>
  /// <param name="state">Its state; null = none.</param>
  public Entity Entity(string entityId, string? state = null)
  {
    States[entityId] = state;
    return new Entity(this, entityId);
  }

  public EntityState? GetState(string entityId) =>
    States.GetValueOrDefault(entityId) is { } state ? new EntityState
    {
      EntityId = entityId, State = state,
      AttributesJson = Attributes.TryGetValue(entityId, out var json) ? JsonDocument.Parse(json).RootElement : null,
    } : null;
  public IObservable<Event> Events => Observable.Empty<Event>();
  public IObservable<StateChange> StateAllChanges() => Observable.Empty<StateChange>();
  public IReadOnlyList<Entity> GetAllEntities() => [];
  public void CallService(string domain, string service, ServiceTarget? target = null, object? data = null) => Calls.Add((domain, service, data));
  public Task<JsonElement?> CallServiceWithResponseAsync(string domain, string service, ServiceTarget? target = null, object? data = null) => Task.FromResult<JsonElement?>(null);
  public Area? GetAreaFromEntityId(string entityId) => null;
  public EntityRegistration? GetEntityRegistration(string entityId) => null;
  public void SendEvent(string eventType, object? data = null) { }
}
