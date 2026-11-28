using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ZigBeeNet;
using ZigBeeNet.ZCL;
using ZigBeeNet.ZCL.Clusters;
using ZigBeeNet.ZCL.Clusters.General;
using ZigBeeNet.ZCL.Field;
using Color = ZigBeeNet.ZCL.Clusters.ZclColorControlCluster;

namespace MIG.Interfaces.HomeAutomation
{
    // Color attributes may arrive separately. Keep the channels and mode local to one endpoint.
    internal sealed class ZigBeeColor
    {
        internal ushort? Capabilities, MinMireds, MaxMireds;
        private ushort? x, y, mireds;
        private double? hue, saturation;
        private int? mode;
        private readonly object stateLock = new object();
        private bool? on;
        private double? reportedLevel;
        private double? activeHue, activeSaturation, publishedLevel;
        private string publishedColor;
        private int powerRevision, levelRevision, colorRevision;
        private readonly ZigBeeEndpoint endpoint;
        private readonly SemaphoreSlim refresh = new SemaphoreSlim(1);
        private readonly bool rgbByDescriptor;

        internal ZigBeeColor(ZigBeeEndpoint endpoint)
        {
            this.endpoint = endpoint;
            ZigBeeDeviceRecognition.Classify(endpoint, null, out var support);
            rgbByDescriptor = support == "Color" || support == "ColorAndTemperature";
        }

        private double? EffectiveLevel
        {
            get
            {
                if (on == false) return 0d;
                if (!on.HasValue && endpoint.GetInputCluster(ZclOnOffCluster.CLUSTER_ID) != null) return null;
                if (endpoint.GetInputCluster(ZclLevelControlCluster.CLUSTER_ID) != null) return reportedLevel;
                return on == true ? 1d : (double?)null;
            }
        }

        internal bool MatchesLevel(double value)
        {
            lock (stateLock) return EffectiveLevel is double level && Math.Round(level * 254) == Math.Round(value * 254);
        }

        internal bool ObserveLevel(ushort cluster, object value, Action<string, object> publish)
        {
            lock (stateLock)
            {
                if (cluster == ZclOnOffCluster.CLUSTER_ID && value is bool state)
                {
                    powerRevision++;
                    if (state && on == false && reportedLevel == 0) reportedLevel = null;
                    on = state;
                }
                else if (cluster == ZclLevelControlCluster.CLUSTER_ID && value is byte brightness && brightness < 255)
                {
                    levelRevision++;
                    reportedLevel = brightness / 254d;
                }
                else return false;
                PublishState(publish);
                return true;
            }
        }

        private void PublishState(Action<string, object> publish)
        {
            var level = EffectiveLevel;
            if (!level.HasValue) return;
            if (publishedLevel != level)
            {
                publishedLevel = level;
                publish("Status.Level", level.Value);
            }
            if (!activeHue.HasValue || !activeSaturation.HasValue) return;
            string hsb = string.Format(CultureInfo.InvariantCulture, "{0:0.######},{1:0.######},{2:R}",
                activeHue.Value, activeSaturation.Value, level.Value);
            if (hsb == publishedColor) return;
            publishedColor = hsb;
            publish("Status.ColorHsb", hsb);
        }

        // Read only missing channels on spontaneous reports. A newer report wins over
        // an in-flight read, including when an OFF arrives while reading CurrentLevel.
        internal async Task<bool> RefreshLevel(Action<string, object> publish, bool force = false, bool fetchMissingColor = false)
        {
            if (force) await refresh.WaitAsync().ConfigureAwait(false);
            else if (!refresh.Wait(0)) return false;
            try
            {
                bool received = false;
                foreach (ushort id in new[] { ZclOnOffCluster.CLUSTER_ID, ZclLevelControlCluster.CLUSTER_ID })
                {
                    var cluster = endpoint.GetInputCluster(id);
                    if (cluster == null) continue;
                    bool power = id == ZclOnOffCluster.CLUSTER_ID;
                    int revision;
                    lock (stateLock)
                    {
                        if (!power && on == false) continue;
                        if (!force && (power ? on.HasValue : reportedLevel.HasValue)) continue;
                        revision = power ? powerRevision : levelRevision;
                    }
                    var value = await cluster.ReadAttributeValue(0).ConfigureAwait(false);
                    lock (stateLock)
                    {
                        if (revision == (power ? powerRevision : levelRevision))
                            received |= ObserveLevel(id, value, publish);
                    }
                }
                bool missingColor;
                lock (stateLock) missingColor = !mode.HasValue || (mode == 2 ? !mireds.HasValue : !activeHue.HasValue);
                var color = endpoint.GetInputCluster(Color.CLUSTER_ID);
                if (fetchMissingColor && missingColor && color != null)
                    await Read(color, false, publish).ConfigureAwait(false);
                return received;
            }
            catch (Exception e)
            {
                MigService.Log.Debug($"Could not read ZigBee light state from {endpoint.GetEndpointAddress()}: {e.Message}");
                return false;
            }
            finally { refresh.Release(); }
        }

        internal static int Kelvin(ushort mireds) => (int)Math.Round(1000000d / mireds);
        internal static bool ValidMireds(ushort value) => value > 0 && value <= 0xfeff;

        internal async Task<ResponseStatus> ConfigureReporting(ZclCluster cluster, string support)
        {
            var attributes = new Dictionary<ushort, object>();
            bool rgb = support == "Color" || support == "ColorAndTemperature";
            int caps = Capabilities ?? (ushort)(rgb ? 9 : 0);
            if ((caps & 3) != 0)
            {
                attributes[(caps & 2) != 0 ? Color.ATTR_ENHANCEDCURRENTHUE : Color.ATTR_CURRENTHUE] =
                    (caps & 2) != 0 ? (object)(ushort)1 : (byte)1;
                attributes[Color.ATTR_CURRENTSATURATION] = (byte)1;
            }
            if ((caps & 8) != 0)
            {
                attributes[Color.ATTR_CURRENTX] = (ushort)1;
                attributes[Color.ATTR_CURRENTY] = (ushort)1;
            }
            if (support == "ColorAndTemperature" || support == "ColorTemperature")
                attributes[Color.ATTR_COLORTEMPERATURE] = (ushort)1;
            attributes[Color.ATTR_COLORMODE] = null;
            var failures = new List<string>();
            foreach (var attribute in attributes)
            {
                var result = await cluster.SetReporting(attribute.Key, 1, 300, attribute.Value).ConfigureAwait(false);
                ZclStatus? status = null;
                if (result?.Response is ConfigureReportingResponse response)
                    status = response.Records == null ? response.Status :
                        response.Records.FirstOrDefault(r => !r.Direction && r.AttributeIdentifier == attribute.Key)?.Status;
                else if (result?.Response is DefaultResponse reply && reply.CommandIdentifier == ConfigureReportingCommand.COMMAND_ID)
                    status = reply.StatusCode;
                if (status != ZclStatus.SUCCESS)
                    failures.Add($"0x{attribute.Key:X4}: {status?.ToString() ?? "no acknowledgement"}");
            }
            return failures.Count == 0 ? new ResponseStatus(Status.Ok, "Acknowledged") :
                new ResponseStatus(Status.Error, "Reporting configuration: " + string.Join(", ", failures));
        }

        internal bool TryConvertKelvin(int kelvin, out ushort value)
        {
            value = 0;
            if (kelvin <= 0 || kelvin > 1000000) return false;
            double raw = Math.Round(1000000d / kelvin);
            if (raw < 1 || raw > 0xfeff) return false;
            value = (ushort)raw;
            return !(value < MinMireds || value > MaxMireds);
        }

        internal async Task<bool> Read(ZclCluster cluster, bool profile, Action<string, object> publish,
            ushort? expectedMireds = null)
        {
            var ids = new List<ushort> { Color.ATTR_COLORMODE, Color.ATTR_CURRENTHUE, Color.ATTR_CURRENTSATURATION,
                Color.ATTR_CURRENTX, Color.ATTR_CURRENTY, Color.ATTR_COLORTEMPERATURE, Color.ATTR_ENHANCEDCURRENTHUE };
            if (profile) ids.InsertRange(0, new[] { Color.ATTR_COLORCAPABILITIES, Color.ATTR_COLORTEMPERATUREMIN, Color.ATTR_COLORTEMPERATUREMAX });
            int revision;
            lock (stateLock) revision = colorRevision;
            var result = await cluster.ReadAttributes(ids).ConfigureAwait(false);
            if (!(result?.Response is ReadAttributesResponse response) || response.Records == null) return false;
            var values = response.Records.Where(r => r.Status == ZclStatus.SUCCESS)
                .Select(r => (Id: r.AttributeIdentifier, Value: r.AttributeValue)).ToList();
            lock (stateLock)
            {
                bool current = revision == colorRevision ? Apply(values, publish) : mode.HasValue;
                if (!expectedMireds.HasValue) return current;
                // Confirm a missing command reply only with both fresh attributes, and
                // only while our latest report still agrees with that read.
                return mode == 2 && mireds == expectedMireds &&
                    values.Any(r => r.Id == Color.ATTR_COLORMODE && r.Value is byte cm && cm == 2) &&
                    values.Any(r => r.Id == Color.ATTR_COLORTEMPERATURE && r.Value is ushort t && t == expectedMireds);
            }
        }

        internal bool Apply(IEnumerable<(ushort Id, object Value)> values, Action<string, object> publish)
        {
            lock (stateLock)
            {
                bool hs = false, xy = false, ct = false, modeReported = false;
                var previousMode = mode;
                double? standardHue = null, enhancedHue = null;
                int? enhancedMode = null;
                foreach (var pair in values)
                {
                    switch (pair.Id)
                    {
                        case Color.ATTR_COLORCAPABILITIES when pair.Value is ushort caps && caps != ushort.MaxValue:
                            Capabilities = caps; break;
                        case Color.ATTR_COLORTEMPERATUREMIN when pair.Value is ushort min && ValidMireds(min):
                            MinMireds = min; break;
                        case Color.ATTR_COLORTEMPERATUREMAX when pair.Value is ushort max && ValidMireds(max):
                            MaxMireds = max; break;
                        case Color.ATTR_CURRENTHUE when pair.Value is byte h && h < 255:
                            standardHue = h / 254d; hs = true; break;
                        case Color.ATTR_ENHANCEDCURRENTHUE when pair.Value is ushort eh:
                            enhancedHue = eh / 65536d; hs = true; break;
                        case Color.ATTR_CURRENTSATURATION when pair.Value is byte s && s < 255:
                            saturation = s / 254d; hs = true; break;
                        case Color.ATTR_CURRENTX when pair.Value is ushort cx && cx <= 0xfeff:
                            x = cx; xy = true; break;
                        case Color.ATTR_CURRENTY when pair.Value is ushort cy && cy > 0 && cy <= 0xfeff:
                            y = cy; xy = true; break;
                        case Color.ATTR_COLORTEMPERATURE when pair.Value is ushort t && ValidMireds(t):
                            mireds = t; ct = true; break;
                        case Color.ATTR_COLORMODE when pair.Value is byte cm && cm < 3:
                            mode = cm; modeReported = true; break;
                        case Color.ATTR_ENHANCEDCOLORMODE when pair.Value is byte em && em < 4:
                            enhancedMode = em; modeReported = true; break;
                    }
                }
                if (enhancedMode.HasValue) mode = enhancedMode;
                if (hs || xy || ct || modeReported) colorRevision++;
                hue = (mode == 3 ? enhancedHue ?? standardHue : standardHue ?? enhancedHue) ?? hue;
                // A device omitting ColorMode can still report one unambiguous color space.
                if (!modeReported && (ct ? 1 : 0) + (xy ? 1 : 0) + (hs ? 1 : 0) == 1)
                    mode = ct ? 2 : xy ? 1 : 0;
                var active = mode;
                if (mode != previousMode) activeHue = activeSaturation = null;
                double hValue, sValue;
                if (active == 2 && (ct || modeReported) && mireds.HasValue)
                {
                    int kelvin = Kelvin(mireds.Value);
                    publish("Status.ColorTemperature", kelvin);
                    if (!(Capabilities.HasValue ? (Capabilities.Value & 0x000b) != 0 : rgbByDescriptor))
                    {
                        activeHue = activeSaturation = null;
                        return true;
                    }
                    (hValue, sValue) = WhiteHueSaturation(kelvin);
                }
                else if ((active == 0 || active == 3) && (hs || modeReported) && hue.HasValue && saturation.HasValue)
                {
                    hValue = hue.Value; sValue = saturation.Value;
                }
                else if (active == 1 && (xy || modeReported) && x.HasValue && y.HasValue && x.Value + y.Value <= 65536)
                    (hValue, sValue) = HueSaturationFromXy(x.Value, y.Value);
                else return false;
                activeHue = hValue;
                activeSaturation = sValue;
                PublishState(publish);
                return true;
            }
        }

        // Approximate sRGB white point from the measured temperature (Tanner Helland).
        // The HSB brightness comes from the lamp's level, independently of chromaticity.
        private static (double Hue, double Saturation) WhiteHueSaturation(int kelvin)
        {
            double t = Math.Max(1000, Math.Min(40000, kelvin)) / 100d;
            double Clamp(double v) => Math.Max(0, Math.Min(255, v));
            double r = t <= 66 ? 255 : Clamp(329.698727446 * Math.Pow(t - 60, -0.1332047592));
            double g = Clamp(t <= 66 ? 99.4708025861 * Math.Log(t) - 161.1195681661
                : 288.1221695283 * Math.Pow(t - 60, -0.0755148492));
            double b = t >= 66 ? 255 : t <= 19 ? 0 : Clamp(138.5177312231 * Math.Log(t - 10) - 305.0447927307);
            return HueSaturation(r, g, b);
        }

        // Inverse of the Wide RGB D65 matrix used by ZigBeeNet.ColorConverter.
        private static (double Hue, double Saturation) HueSaturationFromXy(ushort rawX, ushort rawY)
        {
            double xx = (double)rawX / rawY, zz = (65536d - rawX - rawY) / rawY;
            double r = Math.Max(0, 1.656492 * xx - 0.354851 - 0.255038 * zz);
            double g = Math.Max(0, -0.707196 * xx + 1.655397 + 0.036152 * zz);
            double b = Math.Max(0, 0.051713 * xx - 0.121364 + 1.011530 * zz);
            double max = Math.Max(r, Math.Max(g, b));
            if (max == 0) return (0, 0);
            double Gamma(double v) => v <= 0.0031308 ? 12.92 * v : 1.055 * Math.Pow(v, 1 / 2.4) - 0.055;
            r = Gamma(r / max); g = Gamma(g / max); b = Gamma(b / max);
            return HueSaturation(r, g, b);
        }

        private static (double Hue, double Saturation) HueSaturation(double r, double g, double b)
        {
            double max = Math.Max(r, Math.Max(g, b));
            double delta = max - Math.Min(r, Math.Min(g, b));
            if (delta < 0.000001) return (0, 0);
            double h = r >= g && r >= b ? (g - b) / delta : g >= b ? 2 + (b - r) / delta : 4 + (r - g) / delta;
            return ((h + 6) % 6 / 6, delta / max);
        }
    }
}
