[![Build status](https://ci.appveyor.com/api/projects/status/m9gpdbs7toa1348y?svg=true)](https://ci.appveyor.com/project/genemars/mig-homeauto)
[![NuGet](https://img.shields.io/nuget/v/MIG.HomeAutomation.svg)](https://www.nuget.org/packages/MIG.HomeAutomation/)
![License](https://img.shields.io/github/license/genielabs/mig-homeauto.svg)

# MIG.HomeAutomation

*[MIG](https://github.com/genielabs/mig-service-dotnet)* Interface for controlling home automation devices.

Implemented API domains:

- HomeAutomation.X10
- HomeAutomation.ZWave
- HomeAutomation.ZigBee

[![Ask DeepWiki](https://deepwiki.com/badge.svg)](https://deepwiki.com/genielabs/mig-homeauto)


## Supported Hardware

- **X10**: CM11, CM15, CM19
- **Z-Wave**: most Z-Wave serial controllers
- **Zigbee**: For a list of supported controllers, see [ZigbeeNet](https://github.com/Mr-Markus/ZigbeeNet)

## ZigBee device recognition

Discovery classifies each endpoint using its Home Automation or Light Link device ID and input clusters. An on/off metering plug is a Switch, a standalone meter is a Sensor, and a dimmable lamp is a Dimmer. For lamps with Color Control, MIG reads the standard ColorCapabilities bitmap (0x400A). When the bitmap is unavailable it uses the lighting device ID where possible. Tunable-white lamps with level control use the Dimmer module type. Lamps with hue/saturation or XY color use Color.

`ZigBeeNode.DetectedType` exposes the suggested HG type. For color endpoints, `ZigBeeNode.Endpoints.<index>.ColorSupport` describes the capability as `Color`, `ColorAndTemperature`, `ColorTemperature`, `None` or `Unknown`. The endpoint number is in the sibling `.ID` field. Devices with multiple endpoints prefer a declared load over auxiliary sensors. A previous non-generic assignment is preserved on upgrade. `NodeInfo.Get` can refresh discovery information for an already paired device.

### Light color and white temperature

| Device command | Effect |
| --- | --- |
| `Control.ColorTemperature/<kelvin>[/<endpoint>]` | Moves a tunable-white light to the requested temperature with a 400 ms transition, then reads its actual color once. |
| `Color.Get[/<endpoint>]` | Reads the current color and the endpoint's advertised capabilities. |
| `Color.Reporting[/<endpoint>]` | Ensures a unicast Color Control binding to the coordinator and requests reporting for supported color channels and ColorMode. |

Run these commands under `HomeAutomation.ZigBee/<ieee>/`. Omitting the endpoint selects the lowest compatible endpoint number. Temperature is expressed in kelvin throughout the HG API. The physical range, when supplied, appears in `ZigBeeNode.Endpoints.<index>.MinKelvin` and `.MaxKelvin`. Values outside that range are rejected.

Color reads and unsolicited reports update `Status.ColorTemperature` (kelvin) in white mode. On RGB-capable endpoints the reported white point is also represented as an approximate `Status.ColorHsb` for color widgets, using the current brightness. In hue/saturation or XY mode this property comes from the reported color channels. Additional color endpoints append their endpoint number to the property name. A color report alone does not change the output's on/off state or level. If the command reply is missing, a fresh read of the requested temperature in white mode can confirm the change.

For color lights, the brightness in `Status.ColorHsb` follows the same endpoint's `Status.Level`. OFF sets both to zero even if the lamp reports its remembered dim level afterwards. Changing brightness preserves hue and saturation. A white temperature change preserves brightness unless the lamp reports a different level. MIG reads missing state from the endpoint after restart and reads back the actual state after a control command. Temperature in kelvin remains the last reported white setting when switching to RGB.

Explicit inclusion also requests color reporting on supported lights. For an existing device, use `Color.Reporting` to enable updates from a remote or scene. The requested intervals are 1–300 seconds, with a threshold of one raw unit for continuous values. A device may decline individual attributes. The command identifies those attributes, and any reports the device does send are processed.

## ZigBee remote controls

MIG publishes one `Receiver.Action` on the sending remote's module for each supported command it receives. Automations can match the following string values.

| Command from the remote | `Receiver.Action` |
| --- | --- |
| On, Off (including Off with Effect), Toggle | `On`, `Off`, `Toggle` |
| Step up or down | `BrightnessUp`, `BrightnessDown` |
| Start moving up or down continuously | `BrightnessMoveUp`, `BrightnessMoveDown` |
| Stop moving | `BrightnessStop` |
| Recall Scene | `RecallScene/<group>/<scene>` |

Step, Move and Stop also accept their ZigBee *With On/Off* variants. Some remotes send repeated Step commands during a long press. Each step keeps its original action. For Recall Scene, the group and scene IDs are decimal values from the command payload. For example, group `0x3BAC` and scene `7` produce `RecallScene/15276/7`.

## ZigBee reporting bindings

Use `HomeAutomation.ZigBee/<ieee>/Binding.List` to read the whole device binding table, including groups and clusters that MIG does not control. The result contains the current coordinator IEEE address and an `Entries` array. Each row identifies the source IEEE address, source endpoint and cluster. Group destinations (mode 1) have a numeric `DestinationGroup`. Device destinations (mode 3) have a `Destination` IEEE address and a `DestinationEndpoint`. An empty array means the device returned an empty table. An incomplete or rejected read returns an error.

To remove a specific record, use its fields from `Binding.List`:

```text
HomeAutomation.ZigBee/<ieee>/Binding.Remove/<source-ieee>/<source-ep>/<cluster>/3/<destination-ieee>/<destination-ep>
HomeAutomation.ZigBee/<ieee>/Binding.Remove/<source-ieee>/<source-ep>/<cluster>/1/<group-id>
```

MIG reads the table, unbinds the exact matching record if present, and returns the verified remaining entries. A failed verification returns an error. Removing the coordinator binding also updates the saved binding state for that endpoint and cluster.

Use these device commands with a 16-digit IEEE address, a device endpoint and a cluster (`0x0001` for battery percentage, `0x0005` for scene commands, `0x0006` for On/Off, `0x0008` for Level Control or `0x0B04` for Electrical Measurement).

```text
HomeAutomation.ZigBee/<ieee>/Binding.Get/<endpoint>/<cluster>
HomeAutomation.ZigBee/<ieee>/Binding.Ensure/<endpoint>/<cluster>
```

`Get` reads the device binding table. `Ensure` adds the unicast binding to the current coordinator only when missing and verifies it on the device. On success, `Bound` gives the binding state and `Outcome` is `Present`, `Absent`, `Added` or `AlreadyPresent`. A failed table read returns `Status: Error`.

`Reporting` describes the device's reporting configuration for OnOff or CurrentLevel (attribute zero) or ActivePower (`0x050B`). Successful readback includes `MinimumInterval` and `MaximumInterval` in seconds and, for ActivePower, the raw `ReportableChange`. Both binding commands preserve the device's reporting intervals and existing group bindings.

After explicit inclusion, HomeGenie attempts On/Off and Level Control bindings on the supported input clusters of standard ZigBee Home Automation and Light Link load endpoints. A node reannouncement does not initiate binding. An unsuccessful bind can be retried with `Binding.Ensure`.

For remote controls, explicit inclusion uses each HA or Light Link endpoint's advertised output clusters. It binds On/Off, Level Control and Scenes to the coordinator when present, preserving direct device and group bindings. For a command output, `Reporting` is `NotApplicable`. Use `Binding.Ensure` to add a missing binding to an already paired remote.

During explicit inclusion, each new endpoint advertising the Electrical Measurement input cluster is also bound to the coordinator and asked to report ActivePower. The default is a minimum of 5 seconds between changes and a maximum of 30 seconds between periodic reports. A device may decline the request. The result is published in `ZigBeeNode.Reporting.<endpoint>.0B04.050B.Configuration`.

For an already paired device, establish the Electrical Measurement binding with `Binding.Ensure/<endpoint>/0x0B04` if needed and use YoT or the following command:

```text
HomeAutomation.ZigBee/<ieee>/Reporting.Configure/<endpoint>/0x0B04/0x050B/5/30/1
```

The last three arguments are minimum interval, maximum interval (seconds), and change in raw attribute units. The default threshold is one raw unit. Its watt equivalent depends on the endpoint's scale. Configuration returns the device's readback when available. `Acknowledged` means it accepted the write but the configuration could not be verified. `Unsupported` may be returned for devices that decline reporting. Manual `Meter.Get` remains available. Only valid unsolicited ActivePower reports update `ZigBeeNode.Reporting.<endpoint>.0B04.050B.LastReport` (UTC).

## ZigBee meter and battery readings

On explicit inclusion, MIG checks BatteryPercentageRemaining (`0x0021`) on each endpoint that exposes the Power Configuration input cluster. For a supported attribute it ensures the coordinator binding and requests reporting every 60–3600 seconds with a change of two raw units (one percentage point). For an existing device, wake it if necessary, then use `Binding.Ensure/<endpoint>/0x0001` followed by `Reporting.Configure/<endpoint>/0x0001/0x0021/60/3600/2`. A device can decline reporting or return different intervals. `ZigBeeNode.Reporting.<endpoint>.0001.0021.LastReport` records the UTC time of the last valid unsolicited percentage report. A manual read updates the battery value separately.

| Device command | Module properties updated when available |
| --- | --- |
| `HomeAutomation.ZigBee/<ieee>/Meter.Get` | `Meter.Watts` (W), `Meter.KilowattHour` (cumulative kWh) |
| `HomeAutomation.ZigBee/<ieee>/Battery.Get` | `Status.Battery` (%), `ZigBeeNode.BatteryVoltage` (V) |

Spontaneous reports update the same properties. Meter values use the endpoint's scale and unit. The first endpoint for each cluster uses the standard property names, and additional endpoints append their endpoint number. Both commands return OK when at least one valid reading is published.

`Battery.Get` requests percentage and voltage together. For a sleeping sensor, start the read and wake the device with a short press if the model supports it. A timeout preserves the last known readings.

For Electrical Measurement active power, MIG resolves the multiplier and divisor independently. Each uses the AC attribute first, then the generic power attribute if the device explicitly reports the AC attribute as unsupported. If both are unsupported, that factor defaults to one. Timeouts preserve previously read factors. If the scale is still unknown or the divisor is zero, the sample is held until a usable scale arrives.

## Related Projects

- https://github.com/genielabs/mig-service-dotnet
- https://github.com/genielabs/x10-lib-dotnet
- https://github.com/genielabs/cm19-lib-dotnet
- https://github.com/genielabs/zwave-lib-dotnet
- https://github.com/genielabs/homegenie

## License

This project is open source software, licensed under the terms of Apache license 2.0. See the [LICENSE](LICENSE) file for details.
