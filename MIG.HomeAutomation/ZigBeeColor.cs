using System;
using System.Collections.Generic;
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
        private double? expectedLevel, lastOnLevel;
        private bool verifyLevelAfterPower, verifyingLevel, settingZeroBrightness;
        private double? powerLevel, lastVerificationAttempt;
        private double? activeHue, activeSaturation, colorBrightness, publishedLevel;
        private string publishedColor;
        private int powerRevision, levelRevision, colorRevision;
        private int controlRevision;
        private ZigBee.Commands? currentControl;
        private readonly ZigBeeEndpoint endpoint;
        private readonly Func<bool> connected;
        private readonly SemaphoreSlim refresh = new SemaphoreSlim(1);
        private readonly bool rgbByDescriptor;

        internal ZigBeeColor(ZigBeeEndpoint endpoint, Func<bool> connected = null)
        {
            this.endpoint = endpoint;
            this.connected = connected;
            ZigBeeDeviceRecognition.Classify(endpoint, null, out var support);
            rgbByDescriptor = support == "Color" || support == "ColorAndTemperature";
        }

        private bool ChangingPower => currentControl == ZigBee.Commands.Control_On ||
            currentControl == ZigBee.Commands.Control_Off || currentControl == ZigBee.Commands.Control_Toggle;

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
            lock (stateLock) return !expectedLevel.HasValue && EffectiveLevel is double level &&
                Math.Round(level * 254) == Math.Round(value * 254);
        }

        internal bool ObserveLevel(ushort cluster, object value, Action<string, object> publish, bool fromRead = false)
        {
            lock (stateLock)
            {
                var previousBrightness = colorBrightness;
                if (cluster == ZclOnOffCluster.CLUSTER_ID && value is bool state)
                {
                    powerRevision++;
                    if (state && on == false && !currentControl.HasValue && connected != null &&
                        endpoint.GetInputCluster(ZclLevelControlCluster.CLUSTER_ID) != null)
                    {
                        // A physical power-on can fade just like a commanded one.
                        int revision = BeginControl(ZigBee.Commands.Control_On, out _, out _);
                        _ = ConfirmPowerChange(revision, publish);
                    }
                    if (state && !on.HasValue && !ChangingPower && !colorBrightness.HasValue)
                    {
                        // Initial attributes can arrive in either order.
                        if (reportedLevel > 0) colorBrightness = reportedLevel;
                        else if (endpoint.GetInputCluster(ZclLevelControlCluster.CLUSTER_ID) == null)
                            colorBrightness = 1d;
                    }
                    if (state && on == false && reportedLevel == 0) reportedLevel = null;
                    on = state;
                    if (!state || expectedLevel == 0 || endpoint.GetInputCluster(ZclLevelControlCluster.CLUSTER_ID) == null)
                        expectedLevel = null;
                }
                else if (cluster == ZclLevelControlCluster.CLUSTER_ID && value is byte brightness && brightness < 255)
                {
                    levelRevision++;
                    var previous = reportedLevel;
                    reportedLevel = brightness / 254d;
                    bool explicitLevel = currentControl == ZigBee.Commands.Control_Level ||
                        currentControl == ZigBee.Commands.Control_ColorHsb;
                    if (!ChangingPower && on != false && EffectiveLevel.HasValue)
                    {
                        // Reports from a power fade may still be in transit after its final read.
                        // Verify a different CurrentLevel before interpreting it as physical dimming.
                        if (verifyLevelAfterPower && fromRead)
                        {
                            lastVerificationAttempt = null;
                            if (!powerLevel.HasValue) powerLevel = reportedLevel;
                            else if (brightness > 0 && reportedLevel != powerLevel)
                            {
                                colorBrightness = reportedLevel;
                                verifyLevelAfterPower = false;
                            }
                        }
                        else if (explicitLevel ? !settingZeroBrightness || brightness == 0 || fromRead :
                            !verifyLevelAfterPower && brightness > 0 && reportedLevel != previous)
                            colorBrightness = reportedLevel;
                    }
                    // CurrentLevel can remain nonzero while the lamp is switching off.
                    if (on != false && expectedLevel != 0) expectedLevel = null;
                }
                else return false;
                PublishLevel(publish);
                if (previousBrightness != colorBrightness) PublishColor(publish);
                return true;
            }
        }

        private void PublishLevel(Action<string, object> publish)
        {
            var level = expectedLevel ?? EffectiveLevel;
            if (level > 0) lastOnLevel = level;
            if (level.HasValue && publishedLevel != level)
            {
                publishedLevel = level;
                publish("Status.Level", level.Value);
            }
        }

        private void PublishColor(Action<string, object> publish)
        {
            if (!activeHue.HasValue || !activeSaturation.HasValue || !colorBrightness.HasValue) return;
            string hsb = ColorHelper.FormatHsb(activeHue.Value, activeSaturation.Value, colorBrightness.Value);
            if (hsb == publishedColor) return;
            publishedColor = hsb;
            publish("Status.ColorHsb", hsb);
        }

        internal int BeginControl(ZigBee.Commands command, out int powerVersion, out int levelVersion, double? brightness = null)
        {
            lock (stateLock)
            {
                powerVersion = powerRevision;
                levelVersion = levelRevision;
                currentControl = command;
                settingZeroBrightness = brightness == 0;
                verifyLevelAfterPower = ChangingPower;
                powerLevel = lastVerificationAttempt = null;
                return ++controlRevision;
            }
        }

        internal void EndControl(int revision)
        {
            lock (stateLock) { if (revision == controlRevision) currentControl = null; }
        }

        internal void PublishExpected(int revision, int powerVersion, int levelVersion, ZigBee.Commands command,
            double? target, ZigBeeNodeData remembered, Action<string, object> publish)
        {
            lock (stateLock)
            {
                // A newer command or a device observation received before the acknowledgement wins.
                if (revision != controlRevision) return;
                if (command == ZigBee.Commands.Control_Level || command == ZigBee.Commands.Control_ColorHsb)
                {
                    if (levelVersion == levelRevision || target == 0)
                        colorBrightness = target;
                    if (command == ZigBee.Commands.Control_ColorHsb) return; // Publish with the confirmed chroma.
                }
                if (powerVersion != powerRevision || levelVersion != levelRevision)
                {
                    if (command == ZigBee.Commands.Control_Level) PublishColor(publish);
                    return;
                }
                bool? wasOn = expectedLevel.HasValue ? expectedLevel.Value > 0 : on;
                if (!wasOn.HasValue && remembered?.LastLevel > 0) wasOn = remembered.Level > 0;
                if (command == ZigBee.Commands.Control_Toggle && !wasOn.HasValue) return;
                if (command == ZigBee.Commands.Control_Off || (command == ZigBee.Commands.Control_Toggle && wasOn == true))
                    target = 0;
                else if (command == ZigBee.Commands.Control_On || command == ZigBee.Commands.Control_Toggle)
                {
                    target = lastOnLevel;
                    if (!target.HasValue && remembered?.LastLevel > 0) target = remembered.LastLevel;
                    if (endpoint.GetInputCluster(ZclLevelControlCluster.CLUSTER_ID) == null) target = 1;
                }
                if (!target.HasValue) return;
                expectedLevel = target;
                // Discard older in-flight reads. Fresh reports and post-command reads still take precedence.
                powerRevision++;
                levelRevision++;
                PublishLevel(publish);
                if (command == ZigBee.Commands.Control_Level) PublishColor(publish);
            }
        }

        // On/Off commands use the lamp's own fade time. An acknowledgement can arrive
        // while CurrentLevel is still near zero, with no subsequent attribute report.
        internal async Task ConfirmPowerChange(int revision, Action<string, object> publish)
        {
            try { await ReadPowerTransition(revision, publish).ConfigureAwait(false); }
            finally { EndControl(revision); }
        }

        private async Task ReadPowerTransition(int revision, Action<string, object> publish)
        {
            int delayMs = 500;
            double? previous = null;
            for (int attempt = 0; attempt < 5; attempt++)
            {
                await Task.Delay(delayMs).ConfigureAwait(false);
                if (revision != Volatile.Read(ref controlRevision) || connected?.Invoke() == false) return;
                int? remaining = null;
                double? sample = null;
                await RefreshLevel(publish, true, false, (level, time) =>
                {
                    sample = level;
                    remaining = time;
                    // The expected level is the fade target. Only reconcile it with a
                    // settled sample, or with the last available read if timing is unknown.
                    return time == 0 || (time == null && previous == level) || attempt == 4;
                }, revision).ConfigureAwait(false);
                if (remaining == 0 || (remaining == null && sample.HasValue && sample == previous)) return;
                lock (stateLock) { if (on == false) return; }
                previous = sample;
                // RemainingTime is optional. If absent, check for a stable level with
                // bounded backoff; never continuously poll an idle light.
                delayMs = remaining > 0 ? remaining.Value * 100 + 100 : 500 << attempt;
            }
        }

        // Read only missing channels on spontaneous reports. A newer report wins over
        // an in-flight read, including when an OFF arrives while reading CurrentLevel.
        private bool NeedsVerification => verifyLevelAfterPower && !ChangingPower && on == true &&
            reportedLevel > 0 && reportedLevel != powerLevel && reportedLevel != lastVerificationAttempt;

        internal async Task<bool> RefreshLevel(Action<string, object> publish, bool force = false, bool fetchMissingColor = false,
            Func<double, int?, bool> transitionSample = null, int? control = null)
        {
            bool verify = false;
            lock (stateLock)
            {
                if (!force && NeedsVerification)
                {
                    if (verifyingLevel) return false;
                    verifyingLevel = verify = true;
                    force = true;
                    control = controlRevision;
                }
            }
            if (force) await refresh.WaitAsync().ConfigureAwait(false);
            else if (!refresh.Wait(0)) return false;
            try
            {
                if (verify)
                {
                    lock (stateLock)
                    {
                        if (!NeedsVerification || control != controlRevision) return false;
                        lastVerificationAttempt = reportedLevel;
                    }
                }
                bool received = false;
                foreach (ushort id in new[] { ZclOnOffCluster.CLUSTER_ID, ZclLevelControlCluster.CLUSTER_ID })
                {
                    var cluster = endpoint.GetInputCluster(id);
                    if (cluster == null) continue;
                    bool power = id == ZclOnOffCluster.CLUSTER_ID;
                    int revision;
                    double? levelAtRead;
                    lock (stateLock)
                    {
                        if (control.HasValue && control != controlRevision) return false;
                        if (!power && on == false) continue;
                        if (!force && (power ? on.HasValue : reportedLevel.HasValue)) continue;
                        revision = power ? powerRevision : levelRevision;
                        levelAtRead = reportedLevel;
                    }
                    object value;
                    int? remaining = null;
                    if (!power && transitionSample != null)
                    {
                        var reply = await cluster.ReadAttributes(new List<ushort> {
                            ZclLevelControlCluster.ATTR_CURRENTLEVEL, ZclLevelControlCluster.ATTR_REMAININGTIME
                        }).ConfigureAwait(false);
                        var records = (reply?.Response as ReadAttributesResponse)?.Records;
                        value = records?.FirstOrDefault(r => r.AttributeIdentifier == ZclLevelControlCluster.ATTR_CURRENTLEVEL &&
                            r.Status == ZclStatus.SUCCESS)?.AttributeValue;
                        if (records?.FirstOrDefault(r => r.AttributeIdentifier == ZclLevelControlCluster.ATTR_REMAININGTIME &&
                            r.Status == ZclStatus.SUCCESS)?.AttributeValue is ushort time && time < ushort.MaxValue)
                            remaining = time;
                        if (!(value is byte)) value = await cluster.ReadAttributeValue(0).ConfigureAwait(false);
                    }
                    else value = await cluster.ReadAttributeValue(0).ConfigureAwait(false);
                    lock (stateLock)
                    {
                        if (control.HasValue && control != controlRevision) return false;
                        if (revision == (power ? powerRevision : levelRevision) ||
                            (verify && !power && reportedLevel == levelAtRead))
                        {
                            bool settled = false;
                            if (!power && transitionSample != null && value is byte level && level < byte.MaxValue)
                            {
                                settled = transitionSample(level / 254d, remaining);
                                if (!settled && expectedLevel.HasValue) continue;
                            }
                            received |= ObserveLevel(id, value, publish, fromRead: true);
                            if (settled && control.HasValue)
                            {
                                powerLevel = reportedLevel;
                                EndControl(control.Value);
                            }
                        }
                    }
                }
                bool missingColor;
                lock (stateLock) missingColor = !ChangingPower && (!mode.HasValue || (mode == 2 ? !mireds.HasValue : !activeHue.HasValue));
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
            finally
            {
                refresh.Release();
                if (verify)
                {
                    lock (stateLock)
                    {
                        verifyingLevel = false;
                        if (NeedsVerification) _ = RefreshLevel(publish, fetchMissingColor: fetchMissingColor);
                    }
                }
            }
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
            ushort? expectedMireds = null, int? control = null)
        {
            var ids = new List<ushort> { Color.ATTR_COLORMODE, Color.ATTR_CURRENTHUE, Color.ATTR_CURRENTSATURATION,
                Color.ATTR_CURRENTX, Color.ATTR_CURRENTY, Color.ATTR_COLORTEMPERATURE, Color.ATTR_ENHANCEDCURRENTHUE };
            if (profile) ids.InsertRange(0, new[] { Color.ATTR_COLORCAPABILITIES, Color.ATTR_COLORTEMPERATUREMIN, Color.ATTR_COLORTEMPERATUREMAX });
            int revision;
            lock (stateLock)
            {
                if (control.HasValue && control != controlRevision) return false;
                revision = colorRevision;
            }
            var result = await cluster.ReadAttributes(ids).ConfigureAwait(false);
            if (!(result?.Response is ReadAttributesResponse response) || response.Records == null) return false;
            var values = response.Records.Where(r => r.Status == ZclStatus.SUCCESS)
                .Select(r => (Id: r.AttributeIdentifier, Value: r.AttributeValue)).ToList();
            lock (stateLock)
            {
                if (control.HasValue && control != controlRevision) return false;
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
                PublishColor(publish);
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
            return ColorHelper.HueSaturation(r, g, b);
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
            return ColorHelper.HueSaturation(r, g, b);
        }
    }
}
