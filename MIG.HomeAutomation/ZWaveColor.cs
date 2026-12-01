using System;
using System.Collections.Generic;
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
        private double? level;
        private string publishedColor;
        private int controlRevision;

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
            get { lock (sync) return level; }
        }

        internal void SetSupported(ColorSwitchSupportedReport report)
        {
            lock (sync) supported = new HashSet<ColorComponent>(report.Components);
        }

        internal void ObserveLevel(double brightness, Action<string> publish)
        {
            lock (sync)
            {
                level = brightness;
                Publish(publish);
            }
        }

        internal void ObserveColor(ColorSwitchReport report, Action<string> publish)
        {
            lock (sync)
            {
                channels[report.Component] = report.CurrentValue;
                Publish(publish);
            }
        }

        private void Publish(Action<string> publish)
        {
            if (!level.HasValue || (supported != null && !supported.IsSupersetOf(RgbComponents)) ||
                !channels.TryGetValue(ColorComponent.Red, out byte red) ||
                !channels.TryGetValue(ColorComponent.Green, out byte green) ||
                !channels.TryGetValue(ColorComponent.Blue, out byte blue)) return;

            var (hue, saturation) = ColorHelper.HueSaturation(red, green, blue);
            string hsb = ColorHelper.FormatHsb(hue, saturation, level.Value);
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

        internal int BeginControl()
        {
            lock (sync) return ++controlRevision;
        }

        internal bool IsCurrent(int revision)
        {
            lock (sync) return controlRevision == revision;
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
