using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using ZWaveLib;
using ZWaveLib.Values;

namespace MIG.Interfaces.HomeAutomation
{
    internal sealed class ZWaveColor
    {
        internal static readonly ColorComponent[] RgbComponents =
            { ColorComponent.Red, ColorComponent.Green, ColorComponent.Blue };

        private readonly object sync = new object();
        private readonly Dictionary<ColorComponent, byte> channels = new Dictionary<ColorComponent, byte>();
        private HashSet<ColorComponent> supported;
        private double? level, colorBrightness;
        private bool levelInTransition;
        // A switch report may carry either a dimmer setting or a power transition.
        // Keep the restore target until the multilevel report confirms it.
        private double? powerTarget, lastPowerSample;
        private readonly Stopwatch timeSincePowerProgress = new Stopwatch();
        private string publishedColor;
        private (double Hue, double Saturation)? selectedColor;

        internal bool HasRgb
        {
            get { lock (sync) return supported != null && supported.IsSupersetOf(RgbComponents); }
        }

        internal bool HasCapabilities
        {
            get { lock (sync) return supported != null; }
        }

        internal double? Level
        {
            get { lock (sync) return levelInTransition ? null : level; }
        }

        internal void SetSupported(ColorSwitchSupportedReport report)
        {
            lock (sync) supported = new HashSet<ColorComponent>(report.Components);
        }

        internal void SetPower(double effectiveLevel)
        {
            lock (sync)
            {
                lastPowerSample = level;
                powerTarget = effectiveLevel;
                timeSincePowerProgress.Restart();
                level = effectiveLevel;
                levelInTransition = false;
            }
        }

        internal void SetBrightness(double brightness, double effectiveLevel, Action<string> publish)
        {
            lock (sync)
            {
                powerTarget = null;
                level = effectiveLevel;
                levelInTransition = false;
                colorBrightness = brightness;
                Publish(publish);
            }
        }

        internal void ObserveLevel(double current, bool powerOnly, double? target,
            Action<bool> publishLevel, Action<string> publishColor)
        {
            lock (sync)
            {
                var previousBrightness = colorBrightness;
                publishLevel(ApplyLevelReport(current, powerOnly, target));
                if (colorBrightness != previousBrightness) Publish(publishColor);
            }
        }

        private bool ApplyLevelReport(double current, bool powerOnly, double? target)
        {
            // A report carrying a different target is a fade sample. Status.Level
            // follows the sample, but remember the brightness only once it settles.
            levelInTransition = target.HasValue && target != current;
            if (levelInTransition)
            {
                if (target == 0 || level == 0 || (powerTarget > 0 && target > current))
                {
                    // Devices may restore a configured ON level different from our estimate.
                    if (target != powerTarget || current != lastPowerSample) timeSincePowerProgress.Restart();
                    powerTarget = target;
                    lastPowerSample = current;
                }
                return false;
            }

            // V1 reports omit the target. During a local switch operation, levels
            // moving toward its target are the lamp's own power fade. Expire this
            // inference after five seconds without progress toward the target.
            if (!target.HasValue && timeSincePowerProgress.ElapsedMilliseconds > 5000) powerTarget = null;
            if (!powerOnly && !target.HasValue && current != powerTarget && lastPowerSample.HasValue &&
                (powerTarget < lastPowerSample && current >= powerTarget && current <= lastPowerSample ||
                 powerTarget > lastPowerSample && current <= powerTarget && current >= lastPowerSample))
            {
                if (current != lastPowerSample) timeSincePowerProgress.Restart();
                lastPowerSample = current;
                levelInTransition = true;
                return false;
            }

            bool powerChange = current == 0 || powerOnly || level == 0 || powerTarget > 0;
            if (!powerChange && current != level)
                colorBrightness = current;

            // Binary ON can precede the actual restored multilevel value.
            if (powerOnly && current > 0 && (level == 0 || powerTarget > 0))
            {
                if (level == 0 || lastPowerSample.HasValue) timeSincePowerProgress.Restart();
                powerTarget = current;
                lastPowerSample = null;
            }
            else powerTarget = null;
            // An ON flag confirms power without replacing the last numeric level.
            if (!powerOnly || current == 0 || !(level > 0)) level = current;
            return !powerOnly && current > 0;
        }

        internal void ObserveColor(ColorSwitchReport report, Action<string> publish)
        {
            lock (sync)
            {
                if (channels.TryGetValue(report.Component, out byte previous) && previous == report.CurrentValue) return;
                channels[report.Component] = report.CurrentValue;
                if (report.Component == ColorComponent.Red || report.Component == ColorComponent.Green ||
                    report.Component == ColorComponent.Blue) selectedColor = null;
                Publish(publish);
            }
        }

        private void Publish(Action<string> publish)
        {
            if (!colorBrightness.HasValue || (supported != null && !supported.IsSupersetOf(RgbComponents)) ||
                !channels.TryGetValue(ColorComponent.Red, out byte red) ||
                !channels.TryGetValue(ColorComponent.Green, out byte green) ||
                !channels.TryGetValue(ColorComponent.Blue, out byte blue)) return;

            // Keep the requested H/S through byte rounding until a device reports different RGB.
            var (hue, saturation) = selectedColor ?? ColorHelper.HueSaturation(red, green, blue);
            string hsb = ColorHelper.FormatHsb(hue, saturation, colorBrightness.Value);
            if (hsb == publishedColor) return;
            publishedColor = hsb;
            publish(hsb);
        }

        internal Dictionary<ColorComponent, byte> MakeColor(double hue, double saturation)
        {
            var rgb = ColorHelper.HSVToRGB(new ColorHelper.HSV(hue * 360, saturation, 1));
            var values = new Dictionary<ColorComponent, byte>
            {
                [ColorComponent.Red] = rgb.R,
                [ColorComponent.Green] = rgb.G,
                [ColorComponent.Blue] = rgb.B
            };
            lock (sync)
            {
                if (supported == null || !supported.IsSupersetOf(RgbComponents)) return null;
                // Applying an RGB color clears other mixing channels, if the device has them.
                foreach (var channel in supported)
                    if (channel != ColorComponent.IndexedColor && !values.ContainsKey(channel)) values.Add(channel, 0);
            }
            return values;
        }

        internal void SetColor(Dictionary<ColorComponent, byte> values, double hue, double saturation,
            double brightness, double effectiveLevel, Action<bool> send, Action<string> publish)
        {
            // Serialize submission and prediction for this endpoint only. No radio reply is awaited.
            lock (sync)
            {
                send(levelInTransition || level != effectiveLevel);
                foreach (var channel in values) channels[channel.Key] = channel.Value;
                selectedColor = (hue, saturation);
                powerTarget = null;
                level = effectiveLevel;
                levelInTransition = false;
                colorBrightness = brightness;
                Publish(publish);
            }
        }

        internal static bool TryParse(string value, out double hue, out double saturation, out double brightness, out byte duration)
        {
            hue = saturation = brightness = 0;
            duration = 0;
            var parts = value?.Split(',');
            if (parts == null || parts.Length < 3 || parts.Length > 4 ||
                !TryComponent(parts[0], out hue) || !TryComponent(parts[1], out saturation) ||
                !TryComponent(parts[2], out brightness)) return false;
            if (parts.Length == 3) return true;
            if (!double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds) ||
                !(seconds >= 0 && seconds <= 127 * 60)) return false;

            // Z-Wave represents up to 127 seconds, then rounds up to whole minutes.
            duration = seconds <= 127 ? (byte)Math.Ceiling(seconds) : (byte)(0x7f + Math.Ceiling(seconds / 60));
            return true;
        }

        private static bool TryComponent(string value, out double result) =>
            double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out result) && result >= 0 && result <= 1;
    }
}
