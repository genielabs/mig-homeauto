using System.Linq;
using MIG.Interfaces.HomeAutomation.Commons;
using ZigBeeNet;
using ZigBeeNet.ZCL.Clusters;

namespace MIG.Interfaces.HomeAutomation
{
    internal static class ZigBeeDeviceRecognition
    {
        // Profile and device IDs come from the endpoint's Simple Descriptor.
        internal static ModuleTypes Classify(ZigBeeEndpoint endpoint, ushort? capabilities, out string colorSupport)
        {
            colorSupport = null;
            if (endpoint.EndpointId == 242 || endpoint.ProfileId == 0xA1E0) return ModuleTypes.Generic;
            var inputs = endpoint.GetInputClusterIds();
            bool onOff = inputs.Contains(ZclOnOffCluster.CLUSTER_ID);
            bool level = inputs.Contains(ZclLevelControlCluster.CLUSTER_ID);
            bool ha = endpoint.ProfileId == 0x0104;
            bool zll = endpoint.ProfileId == 0xC05E;
            int device = endpoint.DeviceId;
            if (ha && (device == 0x000C || device == 0x0053 || device == 0x0106 || device == 0x0107 ||
                       device == 0x010E || device == 0x0302 || device == 0x0402))
                return ModuleTypes.Sensor;
            // Some plugs and on/off lamps also expose the level cluster.
            if (onOff && ((ha && (device == 0x0002 || device == 0x0009 || device == 0x0051 || device == 0x010A)) ||
                (zll && device == 0x0010))) return ModuleTypes.Switch;
            if (inputs.Contains(ZclColorControlCluster.CLUSTER_ID))
            {
                bool rgb, temperature;
                bool reported = capabilities.HasValue && capabilities.Value != ushort.MaxValue;
                if (reported)
                {
                    rgb = (capabilities.Value & 0x000B) != 0; // Hue/saturation, enhanced hue, or XY
                    temperature = (capabilities.Value & 0x0010) != 0;
                }
                else
                {
                    bool extended = (ha && device == 0x010D) || (zll && device == 0x0210);
                    rgb = extended || (ha && device == 0x0102) || (zll && device == 0x0200);
                    temperature = extended || (ha && device == 0x010C) || (zll && device == 0x0220);
                }
                colorSupport = rgb ? (temperature ? "ColorAndTemperature" : "Color") :
                    temperature ? "ColorTemperature" : (reported ? "None" : "Unknown");
                if (rgb) return ModuleTypes.Color;
                if (temperature) return level ? ModuleTypes.Dimmer : (onOff ? ModuleTypes.Light : ModuleTypes.Generic);
            }

            if (onOff && ((ha && (device == 0x0100 || device == 0x0108)) || (zll && device == 0x0000)))
                return ModuleTypes.Light;
            if (!ZigBeeBinding.IsLoadEndpoint(endpoint.ProfileId, endpoint.DeviceId) &&
                (inputs.Contains(ZclOccupancySensingCluster.CLUSTER_ID) || inputs.Contains(ZclIasZoneCluster.CLUSTER_ID) ||
                 inputs.Contains(ZclWindowCoveringCluster.CLUSTER_ID))) return ModuleTypes.Sensor;
            if (level) return ModuleTypes.Dimmer;
            if (onOff) return ModuleTypes.Switch;
            if (inputs.Contains(ZclTemperatureMeasurementCluster.CLUSTER_ID) || inputs.Contains(ZclRelativeHumidityMeasurementCluster.CLUSTER_ID) ||
                inputs.Contains(ZclIlluminanceLevelSensingCluster.CLUSTER_ID) || inputs.Contains(ZclIlluminanceMeasurementCluster.CLUSTER_ID) ||
                inputs.Contains(ZclElectricalMeasurementCluster.CLUSTER_ID) || inputs.Contains(ZclMeteringCluster.CLUSTER_ID))
                return ModuleTypes.Sensor;
            return ModuleTypes.Generic;
        }
    }
}
