using NetDeamon.apps.PVControl;
using Xunit;

namespace NetDeamonApps.Tests;

/// <summary>
/// When PVControl publishes an entity's MQTT discovery config (<c>PVControlCommon.RegisterSensor</c>; the
/// publishing itself needs HA) and how it removes a retired one (<c>RemoveEntity</c>). Option lists follow the code: a mode retired from <c>InverterModes</c>
/// (house_only, 2026-09) stayed selectable in HA and the override fell back to automatic.
/// </summary>
public class EntityRegistrationTests
{
  [Fact]
  public void NewEntity_PublishedWithItsDefault()
    => Assert.Equal((true, true), PVControlCommon.Registration(exists: false, republish: false, hasOptions: false));

  [Fact]
  public void ExistingEntity_LeftAlone()
    => Assert.Equal((false, false), PVControlCommon.Registration(exists: true, republish: false, hasOptions: false));

  [Fact]
  public void ExistingSelect_OptionsRepublished_StateKept()
    // The override select keeps the user's choice across a restart.
    => Assert.Equal((true, false), PVControlCommon.Registration(exists: true, republish: false, hasOptions: true));

  [Fact]
  public void Republish_KeepsTheState()
    => Assert.Equal((true, false), PVControlCommon.Registration(exists: true, republish: true, hasOptions: false));

  /// <summary>Live 2026-12-27 10:37 (and at every HA start before): the retired inverter command sensor was back until
  /// PVControl removed it again — the broker still kept its config, as the removal wasn't a retained message.</summary>
  [Fact]
  public void RemoveEntity_DeletesWhatTheBrokerKeeps_AlsoWhenHaDoesntKnowTheEntity()
  {
    var ha = new FakeHa();
    PVControlCommon.RemoveEntity(ha, "sensor.pv_control_inverter_command");
    Assert.All(ha.Calls, c => Assert.Equal(("mqtt", "publish"), (c.Domain, c.Service)));
    Assert.Equal(
      [
        """{"topic":"homeassistant/sensor/pv_control_inverter_command/config","payload":"","retain":true}""",
        """{"topic":"homeassistant/sensor/pv_control_inverter_command/state","payload":"","retain":true}""",
        """{"topic":"homeassistant/sensor/pv_control_inverter_command/attributes","payload":"","retain":true}""",
      ],
      ha.Calls.Select(c => System.Text.Json.JsonSerializer.Serialize(c.Data)));
  }
}
