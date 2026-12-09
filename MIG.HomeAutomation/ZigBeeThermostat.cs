using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ZigBeeNet.ZCL;
using ZigBeeNet.ZCL.Clusters.General;
using ZigBeeNet.ZCL.Field;
using T = ZigBeeNet.ZCL.Clusters.ZclThermostatCluster;

namespace MIG.Interfaces.HomeAutomation
{
    internal sealed class ZigBeeThermostat
    {
        private static readonly ushort[] StateAttributes = {
            T.ATTR_THERMOSTATRUNNINGSTATE, T.ATTR_THERMOSTATRUNNINGMODE, T.ATTR_PIHEATINGDEMAND
        };
        private static readonly ushort[] SnapshotAttributes = {
            T.ATTR_LOCALTEMPERATURE, T.ATTR_OCCUPIEDHEATINGSETPOINT, T.ATTR_SYSTEMMODE,
            T.ATTR_THERMOSTATRUNNINGSTATE, T.ATTR_THERMOSTATRUNNINGMODE, T.ATTR_PIHEATINGDEMAND
        };
        private readonly ZclCluster cluster;
        private readonly Action<string, object> publish;
        private readonly SemaphoreSlim requests = new SemaphoreSlim(1);
        private readonly Dictionary<ushort, int> revisions = new Dictionary<ushort, int>();
        private readonly Dictionary<string, bool> controls = new Dictionary<string, bool>();
        private readonly Dictionary<ushort, object> confirmed = new Dictionary<ushort, object>();
        private bool hasRunningState;
        private bool hasRunningMode;

        internal ZigBeeThermostat(ZclCluster cluster, Action<string, object> publish)
        {
            this.cluster = cluster;
            this.publish = publish;
        }

        // SystemMode reports one current mode, not an enumeration of supported modes.
        // Publish independent fields so HG retains observed modes across restarts.
        private void ControlSupport(string control, bool supported)
        {
            lock (revisions)
            {
                if (controls.TryGetValue(control, out bool previous) && previous == supported) return;
                controls[control] = supported;
                publish("ZigBeeNode.Thermostat." + control, supported ? "1" : "0");
            }
        }

        private bool Apply(ushort id, object value, bool predicted = false)
        {
            string property;
            object result;
            switch (id)
            {
                case T.ATTR_LOCALTEMPERATURE:
                case T.ATTR_OCCUPIEDHEATINGSETPOINT:
                    if (!(value is short raw) || raw < -27315) return false;
                    property = id == T.ATTR_LOCALTEMPERATURE ? "Sensor.Temperature" : "Thermostat.SetPoint.Heating";
                    result = raw / 100d;
                    break;
                case T.ATTR_SYSTEMMODE when value is byte mode:
                    property = "Thermostat.Mode";
                    switch (mode)
                    {
                        case 0: result = "Off"; break;
                        case 1: result = "Auto"; break;
                        case 3: result = "Cool"; break;
                        case 4: result = "Heat"; break;
                        default: return false;
                    }
                    if (!predicted && mode != 3 && !controls.ContainsKey("Mode." + result))
                        ControlSupport("Mode." + result, true);
                    break;
                case T.ATTR_THERMOSTATRUNNINGSTATE when value is ushort bits && bits != ushort.MaxValue:
                    hasRunningState = true;
                    property = "Thermostat.OperatingState";
                    // Heat and cool each have a first and a second stage.
                    result = (bits & 0x09) != 0 ? "Heating" : (bits & 0x12) != 0 ? "Cooling" : "Idle";
                    break;
                case T.ATTR_THERMOSTATRUNNINGMODE when value is byte running && !hasRunningState &&
                    (running == 0 || running == 3 || running == 4):
                    hasRunningMode = true;
                    property = "Thermostat.OperatingState";
                    result = running == 4 ? "Heating" : running == 3 ? "Cooling" : "Idle";
                    break;
                case T.ATTR_PIHEATINGDEMAND when value is byte demand && demand <= 100 && !hasRunningState && !hasRunningMode:
                    property = "Thermostat.OperatingState";
                    result = demand > 0 ? "Heating" : "Idle";
                    break;
                default: return false;
            }
            if (!predicted) confirmed[id] = value;
            revisions.TryGetValue(id, out var version);
            revisions[id] = version + 1;
            publish(property, result);
            return true;
        }

        internal void Report(IEnumerable<AttributeReport> reports)
        {
            lock (revisions)
                foreach (var report in reports) Apply(report.AttributeIdentifier, report.AttributeValue);
        }

        internal ResponseStatus Set(ZigBee.Commands command, MigInterfaceCommand request)
        {
            ushort id;
            object value;
            string mode = null;
            if (command == ZigBee.Commands.Thermostat_ModeSet)
            {
                id = T.ATTR_SYSTEMMODE;
                mode = request.GetOption(0);
                switch (mode)
                {
                    case "Off": value = (byte)0; break;
                    case "Auto": value = (byte)1; break;
                    case "Heat": value = (byte)4; break;
                    default: return new ResponseStatus(Status.Error, "Expected Off, Heat or Auto.");
                }
            }
            else
            {
                if (request.GetOption(0) != "Heating")
                    return new ResponseStatus(Status.Error, "Expected Heating setpoint.");
                if (!decimal.TryParse(request.GetOption(1), NumberStyles.Float, CultureInfo.InvariantCulture,
                        out decimal celsius) || celsius < -273.15m || celsius > 327.67m)
                    return new ResponseStatus(Status.Error, "Invalid heating setpoint in degrees Celsius.");
                id = T.ATTR_OCCUPIEDHEATINGSETPOINT;
                value = (short)Math.Round(celsius * 100m, MidpointRounding.AwayFromZero);
            }
            try
            {
                lock (revisions)
                {
                    var pending = cluster.GetAttribute(id).WriteValue(value);
                    Apply(id, value, predicted: true);
                    _ = ObserveWrite(pending, id, revisions[id], mode);
                }
                return new ResponseStatus(Status.Ok);
            }
            catch (Exception e) { return new ResponseStatus(Status.Error, e.Message); }
        }

        private async Task ObserveWrite(Task<ZigBeeNet.CommandResult> pending, ushort id, int version, string mode)
        {
            try
            {
                var ack = await pending.ConfigureAwait(false);
                if (!(ack?.Response is WriteAttributesResponse response) || response.Records == null || response.Records.Count == 0)
                {
                    MigService.Log.Debug($"ZigBee thermostat write 0x{id:X4} unacknowledged.");
                    return;
                }
                var failure = response.Records.FirstOrDefault(r => r.Status != 0);
                string writable = mode != null ? "ModeWritable" : "HeatingSetPointWritable";
                lock (revisions)
                {
                    if (version != revisions[id]) return;
                    if (failure == null)
                    {
                        ControlSupport(writable, true);
                        if (mode != null) ControlSupport("Mode." + mode, true);
                        return;
                    }
                    MigService.Log.Debug($"ZigBee thermostat rejected 0x{id:X4} (ZCL 0x{failure.Status:X2}).");
                    if (confirmed.TryGetValue(id, out var previous)) Apply(id, previous);
                    if (failure.Status == 0x88 || failure.Status == 0x86) ControlSupport(writable, false);
                    else if (failure.Status == 0x87 && mode != null) ControlSupport("Mode." + mode, false);
                }
            }
            catch (Exception e) { MigService.Log.Debug($"ZigBee thermostat write 0x{id:X4}: {e.Message}"); }
        }

        internal async Task<ResponseStatus> Read(ZigBee.Commands command, MigInterfaceCommand request = null)
        {
            ushort[] attributes;
            switch (command)
            {
                case ZigBee.Commands.Basic_Get: attributes = SnapshotAttributes; break;
                case ZigBee.Commands.Thermostat_OperatingStateGet: attributes = StateAttributes; break;
                case ZigBee.Commands.Thermostat_ModeGet: attributes = new[] { T.ATTR_SYSTEMMODE }; break;
                case ZigBee.Commands.Thermostat_SetPointGet:
                    if (request.GetOption(0) != "Heating")
                        return new ResponseStatus(Status.Error, "Expected Heating setpoint.");
                    attributes = new[] { T.ATTR_OCCUPIEDHEATINGSETPOINT };
                    break;
                default: return new ResponseStatus(Status.Error, "Unsupported thermostat command.");
            }

            await requests.WaitAsync().ConfigureAwait(false);
            try
            {
                Dictionary<ushort, int> before;
                lock (revisions) before = new Dictionary<ushort, int>(revisions);
                var reply = await cluster.ReadAttributes(attributes.ToList()).ConfigureAwait(false);
                var records = (reply?.Response as ReadAttributesResponse)?.Records;
                bool received = false;
                lock (revisions)
                {
                    foreach (var id in attributes)
                    {
                        before.TryGetValue(id, out int old);
                        revisions.TryGetValue(id, out int current);
                        // Prefer an unsolicited report received while the read was in flight.
                        if (current != old) { received = true; continue; }
                        var record = records?.FirstOrDefault(r => r.AttributeIdentifier == id && r.Status == ZclStatus.SUCCESS);
                        if (record != null) received |= Apply(id, record.AttributeValue);
                    }
                }
                return received ? new ResponseStatus(Status.Ok) : new ResponseStatus(Status.Error,
                    "No thermostat value available.");
            }
            catch (Exception e) { return new ResponseStatus(Status.Error, e.Message); }
            finally { requests.Release(); }
        }
    }
}
