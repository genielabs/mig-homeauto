using System;
using System.Collections.Generic;
using System.Linq;
using MIG.Interfaces.HomeAutomation.Commons;
using ZigBeeNet.ZCL.Clusters.IasZone;

namespace MIG.Interfaces.HomeAutomation
{
    internal sealed class ZigBeeIasZones
    {
        private readonly Dictionary<byte, (string Path, int Alarm)> readings = new Dictionary<byte, (string, int)>();
        private readonly Dictionary<byte, DateTime> typeRequests = new Dictionary<byte, DateTime>();

        internal bool CanRequestType(byte endpoint)
        {
            lock (typeRequests)
            {
                var now = DateTime.UtcNow;
                if (typeRequests.TryGetValue(endpoint, out var last) && now - last < TimeSpan.FromMinutes(5))
                    return false;
                typeRequests[endpoint] = now;
                return true;
            }
        }

        internal static string Property(ushort? zoneType, ZigBeeNodeData device, byte endpoint)
        {
            if (zoneType is ushort type && type != ushort.MaxValue)
            {
                switch ((IasZoneTypeEnum)type)
                {
                    case IasZoneTypeEnum.MOTION_SENSOR: return ModuleEvents.Sensor_MotionDetect;
                    case IasZoneTypeEnum.CONTACT_SWITCH: return ModuleEvents.Sensor_DoorWindow;
                    case IasZoneTypeEnum.WATER_SENSOR: return ModuleEvents.Sensor_Flood;
                    default: return ModuleEvents.Sensor_Alarm;
                }
            }
            // Verified model fallback for endpoints which omit their IAS cluster.
            if (endpoint == 1 && device?.ManufacturerName == "LUMI" && device.ModelIdentifier == "lumi.sensor_wleak.aq1")
                return ModuleEvents.Sensor_Flood;
            return ModuleEvents.Sensor_Alarm;
        }

        internal void Update(byte endpoint, string path, int? alarm, Action<string, int> publish)
        {
            lock (readings)
            {
                bool known = readings.TryGetValue(endpoint, out var previous);
                if (!alarm.HasValue && (!known || previous.Path == path)) return;
                readings[endpoint] = (path, alarm ?? previous.Alarm);
                // A module can have several endpoints publishing the same property.
                int Level(string key) => readings.Values.Any(r => r.Path == key && r.Alarm != 0) ? 1 : 0;
                if (known && previous.Path != path && previous.Alarm != 0)
                    publish(previous.Path, Level(previous.Path));
                publish(path, Level(path));
            }
        }
    }
}
